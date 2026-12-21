using FinanceManager.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace FinanceManager.Web.Services;

/// <summary>Finds the transfers between own accounts (pockets, Tagesgeld) and links each to the other account, so
/// they count neither as income nor as expenses. Recomputed over all transactions after every sync and every change
/// of an account; a few thousand rows are no work.</summary>
/// <remarks>
/// Two rules:
/// <list type="number">
/// <item>The counterparty's IBAN is that of another own account (from the bank or entered by the user), or a German
/// IBAN at the bank of the own accounts that ends in the account number of an own account the bank gives without
/// IBAN.</item>
/// <item>Pairs, for the Tagesgeld that C24 gives without IBAN: a debit on one own account and a credit of the same
/// amount on another within <see cref="PairWindowDays"/> days, the closest dates first, each transaction in one pair
/// at most, complete pairs found by IBAN first. Only where a missing IBAN explains why rule 1 did not find it: one
/// side already points to the other account, or one of the two accounts has no IBAN from the bank. A side naming a
/// foreign IBAN is a payment with somebody else, unless the partner has no known IBAN and the one named is at the
/// own accounts' bank.</item>
/// </list>
/// </remarks>
public sealed class TransferDetector(IDbContextFactory<AppDbContext> dbFactory, ILogger<TransferDetector> log)
{
    /// <summary>Bookings of the two sides may be a day or two apart (weekends, value dates).</summary>
    internal const int PairWindowDays = 3;

    /// <summary>Shorter numbers match too many foreign IBANs.</summary>
    private const int MinAccountNumberDigits = 5;

    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>Returns the number of transactions whose link changed.</summary>
    public async Task<int> DetectAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var accounts = await db.Accounts.AsNoTracking().ToListAsync(ct);
            // Only the columns the rules need, not the raw JSON of every booking.
            var transactions = await db.Transactions.AsNoTracking()
                .Select(t => new Transaction
                {
                    Id = t.Id, AccountId = t.AccountId, ExternalId = t.ExternalId, AmountMinor = t.AmountMinor, Currency = t.Currency,
                    BookingDate = t.BookingDate, CounterpartyIban = t.CounterpartyIban, TransferAccountId = t.TransferAccountId,
                })
                .ToListAsync(ct);
            var links = Assign(accounts, transactions);
            var changes = transactions.Where(t => t.TransferAccountId != links.GetValueOrDefault(t.Id)).ToList();
            if (changes.Count == 0) return 0;

            // Row by row by id: a pending transaction the sync replaced meanwhile is simply no longer there.
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            foreach (var t in changes)
            {
                var link = links.GetValueOrDefault(t.Id);
                var row = db.Transactions.Where(x => x.Id == t.Id);
                await row.ExecuteUpdateAsync(s => s.SetProperty(x => x.TransferAccountId, link), ct);
                // A transfer has no category (the pages hide it); one sorted automatically is dropped, so that the
                // booking is sorted again should it stop being a transfer. The user's own choice stays.
                if (link is not null)
                    await row.Where(x => x.CategorySource != CategorySource.User)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.CategoryId, (int?)null).SetProperty(x => x.CategorySource, CategorySource.None), ct);
            }
            await tx.CommitAsync(ct);
            log.LogInformation("Transfers between own accounts: {Changed} transactions relinked", changes.Count);
            return changes.Count;
        }
        finally
        {
            _lock.Release();
        }
    }

    internal static Dictionary<int, int?> Assign(IReadOnlyList<Account> accounts, IReadOnlyList<Transaction> transactions)
    {
        var links = new Dictionary<int, int?>();
        if (accounts.Count < 2) return links;

        var accountById = accounts.ToDictionary(a => a.Id);
        var accountByIban = accounts.Where(a => a.OwnIban is not null)
            .GroupBy(a => Normalize(a.OwnIban!)).ToDictionary(g => g.Key, g => g.First().Id);
        // German IBAN: DEkk + 8-digit bank code + 10-digit account number. Account numbers only count at the bank
        // of the own accounts with IBAN.
        var bankCodes = accountByIban.Keys.Where(IsGerman).Select(i => i[4..12]).ToHashSet();
        var byNumber = accounts.Where(a => a.OwnIban is null && Digits(a.AccountNumber) is { Length: >= MinAccountNumberDigits and <= 10 })
            .GroupBy(a => Digits(a.AccountNumber)!.PadLeft(10, '0')).ToDictionary(g => g.Key, g => g.First().Id);

        int? Resolve(Transaction t)
        {
            if (t.CounterpartyIban is not { } raw) return null;
            var iban = Normalize(raw);
            if (accountByIban.TryGetValue(iban, out var id) && id != t.AccountId) return id;
            if (IsGerman(iban) && bankCodes.Contains(iban[4..12]) && byNumber.TryGetValue(iban[12..], out id) && id != t.AccountId) return id;
            return null;
        }

        var byIban = transactions.ToDictionary(t => t.Id, Resolve);
        foreach (var (id, other) in byIban) if (other is not null) links[id] = other;

        // A side fits a partner on account `partner` if rule 1 points there, or it names no IBAN, or the partner has
        // no IBAN we know and the one named is at the bank of the own accounts (so it may well be the partner's; a
        // payment to the landlord is not).
        bool Fits(Transaction side, int partner) =>
            byIban[side.Id] is { } known ? known == partner
            : side.CounterpartyIban is not { } named || (accountById[partner].OwnIban is null && AtOwnBank(Normalize(named)));

        // Without any own IBAN there is no bank code to compare with.
        bool AtOwnBank(string iban) => bankCodes.Count == 0 || (IsGerman(iban) && bankCodes.Contains(iban[4..12]));

        var taken = new HashSet<int>();
        foreach (var group in transactions.Where(t => t.AmountMinor != 0).GroupBy(t => (t.Currency, Math.Abs(t.AmountMinor))))
        {
            var debits = group.Where(t => t.AmountMinor < 0).ToList();
            var credits = group.Where(t => t.AmountMinor > 0).ToList();
            if (debits.Count == 0 || credits.Count == 0) continue;
            var candidates =
                from d in debits
                from c in credits
                where d.AccountId != c.AccountId
                    && Fits(d, c.AccountId) && Fits(c, d.AccountId)
                    // A missing IBAN must explain why rule 1 did not find both: else two Girokonto/pocket bookings
                    // without IBAN (card payment, cash) would pair by chance. The bank's IBAN counts here, not one the
                    // user entered: the bank still books the Tagesgeld's transfers without one.
                    && (byIban[d.Id] is not null || byIban[c.Id] is not null
                        || accountById[d.AccountId].Iban is null || accountById[c.AccountId].Iban is null)
                let distance = Math.Abs(d.BookingDate.DayNumber - c.BookingDate.DayNumber)
                where distance <= PairWindowDays
                // Sides found by IBAN pointing at each other first: such a complete transfer must not lend one of
                // its sides to an unrelated booking of the same amount.
                let mutual = byIban[d.Id] == c.AccountId && byIban[c.Id] == d.AccountId
                orderby mutual descending, distance, d.BookingDate, d.Id, c.Id
                select (Debit: d, Credit: c);
            foreach (var (debit, credit) in candidates)
            {
                if (taken.Contains(debit.Id) || taken.Contains(credit.Id)) continue;
                taken.Add(debit.Id);
                taken.Add(credit.Id);
                links[debit.Id] = credit.AccountId;
                links[credit.Id] = debit.AccountId;
            }
        }
        return links;
    }

    internal static string Normalize(string iban) => new string(iban.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();

    private static bool IsGerman(string iban) => iban.Length == 22 && iban.StartsWith("DE", StringComparison.Ordinal);

    private static string? Digits(string? text) => text is null ? null : new string(text.Where(char.IsAsciiDigit).ToArray());
}
