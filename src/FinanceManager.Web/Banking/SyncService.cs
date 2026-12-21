using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using FinanceManager.Web.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace FinanceManager.Web.Banking;

public sealed record SyncResult(bool Ran, int Added, int Updated, int Pending, string? Error)
{
    public static readonly SyncResult Skipped = new(false, 0, 0, 0, null);
}

/// <summary>Fetches balances and transactions of the connected accounts and stores them without duplicates.</summary>
public sealed class SyncService(
    IDbContextFactory<AppDbContext> dbFactory,
    IEnableBankingApi api,
    IOptions<SyncOptions> options,
    TimeProvider time,
    ILogger<SyncService> log)
{
    /// <summary>Preferred balance types: available before booked, interim before closing.</summary>
    private static readonly string[] BalancePreference = ["ITAV", "CLAV", "XPCD", "ITBD", "CLBD", "OPBD"];

    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>Raised after every sync attempt, so open pages can reload.</summary>
    public event Action? Completed;

    public async Task<SyncResult> SyncAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            return await RunAsync(ct);
        }
        finally
        {
            _lock.Release();
            Completed?.Invoke();
        }
    }

    private async Task<SyncResult> RunAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var connection = await db.Connections.Include(c => c.Accounts)
            .Where(c => c.Status == ConnectionStatus.Active)
            .OrderByDescending(c => c.Id)
            .FirstOrDefaultAsync(ct);
        if (connection is null) return SyncResult.Skipped;

        var now = time.GetUtcNow();
        if (connection.ValidUntil is { } validUntil && validUntil <= now)
        {
            connection.Status = ConnectionStatus.Expired;
            connection.LastSyncError = "Der Zugriff auf das Konto ist abgelaufen. Bitte neu verbinden.";
            await db.SaveChangesAsync(ct);
            return new SyncResult(false, 0, 0, 0, connection.LastSyncError);
        }

        int added = 0, updated = 0, pending = 0;
        try
        {
            foreach (var account in connection.Accounts.Where(a => a.Uid is not null))
            {
                var (a, u, p) = await SyncAccountAsync(db, account, now, ct);
                added += a;
                updated += u;
                pending += p;
            }
            connection.LastSyncAt = now;
            connection.LastSyncError = null;
            await db.SaveChangesAsync(ct);
            log.LogInformation("Sync done: {Added} new, {Updated} updated, {Pending} pending", added, updated, pending);
            return new SyncResult(true, added, updated, pending, null);
        }
        catch (Exception e) when (e is EnableBankingException or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            log.LogWarning(e, "Sync failed");
            db.ChangeTracker.Clear();
            var stored = await db.Connections.SingleAsync(c => c.Id == connection.Id, ct);
            stored.LastSyncError = Describe(e);
            if (e is EnableBankingException { SessionGone: true }) stored.Status = ConnectionStatus.Expired;
            await db.SaveChangesAsync(ct);
            return new SyncResult(true, 0, 0, 0, stored.LastSyncError);
        }
    }

    private async Task<(int Added, int Updated, int Pending)> SyncAccountAsync(AppDbContext db, Account account, DateTimeOffset now, CancellationToken ct)
    {
        var o = options.Value;
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var newest = await db.Transactions
            .Where(t => t.AccountId == account.Id && t.Status == TransactionStatus.Booked)
            .MaxAsync(t => (DateOnly?)t.BookingDate, ct);
        var from = newest is { } n ? n.AddDays(-o.OverlapDays) : today.AddDays(-o.InitialDays);

        var balances = await api.GetBalancesAsync(account.Uid!, ct);
        var balance = balances
            .OrderBy(b => Array.IndexOf(BalancePreference, b.BalanceType) is var i and >= 0 ? i : int.MaxValue)
            .FirstOrDefault();
        if (balance is not null)
        {
            account.BalanceMinor = balance.BalanceAmount.ToMinor();
            account.BalanceType = balance.BalanceType;
            account.BalanceAt = now;
        }

        var fetched = await api.GetTransactionsAsync(account.Uid!, from, ct);
        var existing = await db.Transactions
            .Where(t => t.AccountId == account.Id && (t.BookingDate >= from || t.Status == TransactionStatus.Pending))
            .ToDictionaryAsync(t => t.ExternalId, ct);

        // Pending transactions have no stable identity: the current set replaces the stored one.
        foreach (var old in existing.Values.Where(t => t.Status == TransactionStatus.Pending)) db.Transactions.Remove(old);

        int added = 0, updated = 0, pending = 0;
        var seen = new Dictionary<string, int>();
        foreach (var t in fetched)
        {
            var status = t.Status?.ToUpperInvariant() switch
            {
                "BOOK" or null => TransactionStatus.Booked,
                "PDNG" => TransactionStatus.Pending,
                _ => (TransactionStatus?)null, // cancelled, rejected, scheduled, ...
            };
            if (status is null) continue;

            var mapped = Map(t, account, status.Value, today, now);
            mapped.ExternalId = ExternalId(t, mapped, seen);

            if (status == TransactionStatus.Pending)
            {
                db.Transactions.Add(mapped);
                pending++;
            }
            else if (existing.TryGetValue(mapped.ExternalId, out var stored) && stored.Status == TransactionStatus.Booked)
            {
                if (Apply(stored, mapped)) { stored.UpdatedAt = now; updated++; }
            }
            else
            {
                db.Transactions.Add(mapped);
                added++;
            }
        }
        return (added, updated, pending);
    }

    private static Transaction Map(BankTransaction t, Account account, TransactionStatus status, DateOnly today, DateTimeOffset now)
    {
        var value = decimal.Parse(t.TransactionAmount.Value, NumberStyles.Number, CultureInfo.InvariantCulture);
        var minor = (long)Math.Round(Math.Abs(value) * 100m);
        var negative = t.CreditDebitIndicator is null ? value < 0 : t.IsDebit;
        var counterparty = t.IsDebit ? t.Creditor : t.Debtor;
        var counterpartyAccount = t.IsDebit ? t.CreditorAccount : t.DebtorAccount;
        var remittance = t.RemittanceInformation is { Count: > 0 } r ? string.Join(" ", r.Select(s => s.Trim())).Trim() : null;
        return new Transaction
        {
            AccountId = account.Id,
            Account = account,
            ExternalId = "",
            Status = status,
            AmountMinor = negative ? -minor : minor,
            Currency = t.TransactionAmount.Currency,
            BookingDate = t.BookingDate ?? t.ValueDate ?? t.TransactionDate ?? today,
            ValueDate = t.ValueDate,
            CounterpartyName = counterparty?.Name?.Trim(),
            CounterpartyIban = counterpartyAccount?.Iban,
            RemittanceInformation = string.IsNullOrEmpty(remittance) ? null : remittance,
            BankTransactionCode = t.BankTransactionCode?.Description ?? t.BankTransactionCode?.Code,
            RawJson = t.Raw,
            ImportedAt = now,
            UpdatedAt = now,
        };
    }

    /// <summary>The bank's entry reference for booked transactions; otherwise a hash of the content, numbered for
    /// identical transactions within one fetch.</summary>
    private static string ExternalId(BankTransaction t, Transaction mapped, Dictionary<string, int> seen)
    {
        if (mapped.Status == TransactionStatus.Booked && !string.IsNullOrWhiteSpace(t.EntryReference)) return "ref:" + t.EntryReference;

        var content = string.Join('|', mapped.Status, mapped.BookingDate.ToString("O"), mapped.AmountMinor, mapped.Currency,
            mapped.CounterpartyName, mapped.CounterpartyIban, mapped.RemittanceInformation);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)))[..32];
        var n = seen[hash] = seen.GetValueOrDefault(hash) + 1;
        return $"hash:{hash}:{n}";
    }

    private static bool Apply(Transaction stored, Transaction fresh)
    {
        var changed = stored.AmountMinor != fresh.AmountMinor || stored.BookingDate != fresh.BookingDate
            || stored.ValueDate != fresh.ValueDate || stored.CounterpartyName != fresh.CounterpartyName
            || stored.CounterpartyIban != fresh.CounterpartyIban || stored.RemittanceInformation != fresh.RemittanceInformation
            || stored.BankTransactionCode != fresh.BankTransactionCode || stored.Currency != fresh.Currency;
        if (!changed) return false;
        stored.AmountMinor = fresh.AmountMinor;
        stored.Currency = fresh.Currency;
        stored.BookingDate = fresh.BookingDate;
        stored.ValueDate = fresh.ValueDate;
        stored.CounterpartyName = fresh.CounterpartyName;
        stored.CounterpartyIban = fresh.CounterpartyIban;
        stored.RemittanceInformation = fresh.RemittanceInformation;
        stored.BankTransactionCode = fresh.BankTransactionCode;
        stored.RawJson = fresh.RawJson;
        return true;
    }

    private static string Describe(Exception e) => e switch
    {
        EnableBankingException { SessionGone: true } => "Der Zugriff auf das Konto ist abgelaufen oder wurde widerrufen. Bitte neu verbinden.",
        EnableBankingException { Code: "ASPSP_RATE_LIMIT_EXCEEDED" } => "Die Bank lässt gerade keine weiteren Abrufe zu (Tageslimit). Der nächste Abruf folgt automatisch.",
        EnableBankingException b => "Abruf fehlgeschlagen: " + b.Message,
        _ => "Abruf fehlgeschlagen: Enable Banking ist nicht erreichbar.",
    };
}
