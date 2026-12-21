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
/// IBAN that ends in the account number of an own account the bank gives without IBAN.</item>
/// <item>Pairs (C24 gives the Tagesgeld no IBAN): a debit on one own account and a credit of the same amount on
/// another within <see cref="PairWindowDays"/> days, the closest dates first, each transaction in one pair at most.</item>
/// </list>
/// </remarks>
public sealed class TransferDetector(IDbContextFactory<AppDbContext> dbFactory, ILogger<TransferDetector> log)
{
    /// <summary>Bookings of the two sides may be a day or two apart (weekends, value dates).</summary>
    internal const int PairWindowDays = 3;

    /// <summary>Returns the number of transactions whose link changed.</summary>
    public async Task<int> DetectAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var accounts = await db.Accounts.AsNoTracking().ToListAsync(ct);
        var transactions = await db.Transactions.ToListAsync(ct);
        var links = Assign(accounts, transactions);

        var changed = 0;
        foreach (var t in transactions)
        {
            var link = links.GetValueOrDefault(t.Id);
            if (t.TransferAccountId == link) continue;
            t.TransferAccountId = link;
            changed++;
        }
        if (changed > 0)
        {
            await db.SaveChangesAsync(ct);
            log.LogInformation("Transfers between own accounts: {Changed} transactions relinked", changed);
        }
        return changed;
    }

    internal static Dictionary<int, int?> Assign(IReadOnlyList<Account> accounts, IReadOnlyList<Transaction> transactions)
    {
        var links = new Dictionary<int, int?>();
        if (accounts.Count < 2) return links;

        var accountByIban = accounts.Where(a => a.OwnIban is not null)
            .GroupBy(a => Normalize(a.OwnIban!)).ToDictionary(g => g.Key, g => g.First().Id);
        var byNumber = accounts.Where(a => a.OwnIban is null && Digits(a.AccountNumber) is { Length: > 0 and <= 10 })
            .GroupBy(a => Digits(a.AccountNumber)!.PadLeft(10, '0')).ToDictionary(g => g.Key, g => g.First().Id);

        int? Resolve(Transaction t)
        {
            if (t.CounterpartyIban is not { } raw) return null;
            var iban = Normalize(raw);
            if (accountByIban.TryGetValue(iban, out var id) && id != t.AccountId) return id;
            // German IBAN: DEkk + 8-digit bank code + 10-digit account number.
            if (iban.Length == 22 && iban.StartsWith("DE", StringComparison.Ordinal)
                && byNumber.TryGetValue(iban[12..], out id) && id != t.AccountId) return id;
            return null;
        }

        var byIban = transactions.ToDictionary(t => t.Id, Resolve);
        foreach (var (id, other) in byIban) if (other is not null) links[id] = other;

        // Rule 2: pairs of debit and credit of the same amount on two own accounts. Also over transactions rule 1
        // linked already: the credit on the Tagesgeld names the Girokonto's IBAN, the debit on the Girokonto an IBAN
        // of the Tagesgeld the bank does not tell us; it finds its account through its partner. A side whose account
        // is known from rule 1 only pairs with a transaction on that account.
        var taken = new HashSet<int>();
        foreach (var group in transactions.Where(t => t.AmountMinor != 0).GroupBy(t => Math.Abs(t.AmountMinor)))
        {
            var debits = group.Where(t => t.AmountMinor < 0).ToList();
            var credits = group.Where(t => t.AmountMinor > 0).ToList();
            if (debits.Count == 0 || credits.Count == 0) continue;
            var candidates =
                from d in debits
                from c in credits
                where d.AccountId != c.AccountId
                    && (byIban[d.Id] is null || byIban[d.Id] == c.AccountId)
                    && (byIban[c.Id] is null || byIban[c.Id] == d.AccountId)
                    // Two sides both found by IBAN need no pairing.
                    && (byIban[d.Id] is null || byIban[c.Id] is null)
                    // Both naming a foreign IBAN: two payments with other people that happen to match.
                    && (byIban[d.Id] is not null || d.CounterpartyIban is null || byIban[c.Id] is not null || c.CounterpartyIban is null)
                let distance = Math.Abs(d.BookingDate.DayNumber - c.BookingDate.DayNumber)
                where distance <= PairWindowDays
                orderby distance, d.BookingDate, d.Id, c.Id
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

    private static string? Digits(string? text) => text is null ? null : new string(text.Where(char.IsAsciiDigit).ToArray());
}
