using FinanceManager.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace FinanceManager.Web.Services;

public sealed record AccountSummary(int Id, string Label, AccountKind Kind, string? Iban, decimal? Balance, string Currency, DateTimeOffset? BalanceAt);

public sealed record MonthSummary(decimal Income, decimal Expenses)
{
    public decimal Net => Income + Expenses;
}

public sealed record Overview(
    IReadOnlyList<AccountSummary> Accounts, MonthSummary Month, IReadOnlyList<Transaction> Latest, DateTimeOffset? LastSyncAt, bool Connected,
    DateOnly? Start = null)
{
    /// <summary>Sum of the balances in euros; null while no account has one.</summary>
    public decimal? Total => Accounts.Any(a => a.Balance is not null && a.Currency == "EUR")
        ? Accounts.Where(a => a.Currency == "EUR").Sum(a => a.Balance ?? 0)
        : null;
}

/// <summary>Read side of the transactions for the pages.</summary>
public sealed class TransactionQueries(IDbContextFactory<AppDbContext> dbFactory, TimeProvider time)
{
    public const int WithoutCategory = -1;

    public async Task<Overview> GetOverviewAsync(int latest = 8, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var accounts = (await db.Accounts.AsNoTracking().ToListAsync(ct)).OrderBy(a => a.Kind).ThenBy(a => a.Id)
            .Select(a => new AccountSummary(a.Id, a.Label, a.Kind, a.OwnIban, a.Balance, a.Currency, a.BalanceAt))
            .ToList();

        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), time.LocalTimeZone).DateTime);
        var monthStart = new DateOnly(today.Year, today.Month, 1);
        // Transfers between own accounts are neither income nor expenses.
        var start = await db.GetStartDateAsync(ct);
        var month = db.Transactions.From(start).Where(t => t.BookingDate >= monthStart && t.TransferAccountId == null);
        var income = await month.Where(t => t.AmountMinor > 0).SumAsync(t => t.AmountMinor, ct);
        var expenses = await month.Where(t => t.AmountMinor < 0).SumAsync(t => t.AmountMinor, ct);

        var connection = await db.Connections.AsNoTracking()
            .Where(c => c.Status == ConnectionStatus.Active)
            .OrderByDescending(c => c.Id)
            .FirstOrDefaultAsync(ct);
        return new Overview(accounts, new MonthSummary(income / 100m, expenses / 100m), await Latest(db.Transactions.From(start)).Take(latest).ToListAsync(ct),
            connection?.LastSyncAt, connection is not null, start);
    }

    /// <summary>Newest first; <paramref name="search"/> matches counterparty and purpose, as shown and as the bank wrote them.</summary>
    /// <param name="categoryId">A category, or <see cref="WithoutCategory"/> for bookings without one (transfers aside).</param>
    public async Task<IReadOnlyList<Transaction>> SearchAsync(string? search, int skip, int take, int? accountId = null,
        int? categoryId = null, int? counterpartyId = null, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var query = Latest(db.Transactions.From(await db.GetStartDateAsync(ct)));
        if (accountId is { } id) query = query.Where(t => t.AccountId == id);
        if (counterpartyId is { } counterparty) query = query.Where(t => t.CounterpartyId == counterparty && t.TransferAccountId == null);
        if (categoryId == WithoutCategory) query = query.Where(t => t.CategoryId == null && t.TransferAccountId == null);
        else if (categoryId is { } category) query = query.Where(t => t.CategoryId == category && t.TransferAccountId == null);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var text = search.Trim().ToLowerInvariant();
            // Something shaped like an IBAN (with or without spaces) also finds that counterparty's IBAN: counterparties
            // without a name, links from alerts about them. Other searches do not look into IBANs, so "4711" finds the
            // invoice number, not account numbers; IBAN-shaped references (creditor ids, order numbers) still find
            // the purpose.
            var iban = TransferDetector.Normalize(search).ToLowerInvariant();
            var looksLikeIban = System.Text.RegularExpressions.Regex.IsMatch(iban, "^[a-z]{2}[0-9]{2}[a-z0-9]{11,30}$");
            query = query.Where(t => AppDbContext.Lower(t.CounterpartyName)!.Contains(text)
                || AppDbContext.Lower(t.RemittanceInformation)!.Contains(text)
                || AppDbContext.Lower(t.Counterparty!.Name)!.Contains(text)
                || AppDbContext.Lower(t.DisplayPurpose)!.Contains(text)
                || (looksLikeIban && AppDbContext.Lower(t.CounterpartyIban!.Replace(" ", "").Replace("-", "").Replace("\u00A0", "")) == iban));
        }
        return await query.Skip(skip).Take(take).ToListAsync(ct);
    }

    /// <summary>Newest first, with all the list of bookings shows.</summary>
    internal static IQueryable<Transaction> Latest(IQueryable<Transaction> transactions) =>
        transactions.AsNoTracking().Include(t => t.Account).Include(t => t.TransferAccount).Include(t => t.Category).Include(t => t.Counterparty)
            .OrderByDescending(t => t.Status == TransactionStatus.Pending)
            .ThenByDescending(t => t.BookingDate)
            .ThenByDescending(t => t.Id);
}
