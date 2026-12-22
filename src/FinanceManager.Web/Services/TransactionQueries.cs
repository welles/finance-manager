using FinanceManager.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace FinanceManager.Web.Services;

public sealed record AccountSummary(int Id, string Label, AccountKind Kind, string? Iban, decimal? Balance, string Currency, DateTimeOffset? BalanceAt);

public sealed record MonthSummary(decimal Income, decimal Expenses)
{
    public decimal Net => Income + Expenses;
}

public sealed record Overview(
    IReadOnlyList<AccountSummary> Accounts, MonthSummary Month, IReadOnlyList<Transaction> Latest, DateTimeOffset? LastSyncAt, bool Connected)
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
        var month = db.Transactions.Where(t => t.BookingDate >= monthStart && t.TransferAccountId == null);
        var income = await month.Where(t => t.AmountMinor > 0).SumAsync(t => t.AmountMinor, ct);
        var expenses = await month.Where(t => t.AmountMinor < 0).SumAsync(t => t.AmountMinor, ct);

        var connection = await db.Connections.AsNoTracking()
            .Where(c => c.Status == ConnectionStatus.Active)
            .OrderByDescending(c => c.Id)
            .FirstOrDefaultAsync(ct);
        return new Overview(accounts, new MonthSummary(income / 100m, expenses / 100m), await Latest(db).Take(latest).ToListAsync(ct),
            connection?.LastSyncAt, connection is not null);
    }

    /// <summary>Newest first; <paramref name="search"/> matches counterparty and purpose.</summary>
    /// <param name="categoryId">A category, or <see cref="WithoutCategory"/> for bookings without one (transfers aside).</param>
    public async Task<IReadOnlyList<Transaction>> SearchAsync(string? search, int skip, int take, int? accountId = null,
        int? categoryId = null, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var query = Latest(db);
        if (accountId is { } id) query = query.Where(t => t.AccountId == id);
        if (categoryId == WithoutCategory) query = query.Where(t => t.CategoryId == null && t.TransferAccountId == null);
        else if (categoryId is { } category) query = query.Where(t => t.CategoryId == category && t.TransferAccountId == null);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var text = search.Trim().ToLowerInvariant();
            // The IBAN too: counterparties without a name (and links from alerts about them) are found by it.
            query = query.Where(t => AppDbContext.Lower(t.CounterpartyName)!.Contains(text)
                || AppDbContext.Lower(t.RemittanceInformation)!.Contains(text)
                || AppDbContext.Lower(t.CounterpartyIban)!.Contains(text));
        }
        return await query.Skip(skip).Take(take).ToListAsync(ct);
    }

    private static IQueryable<Transaction> Latest(AppDbContext db) =>
        db.Transactions.AsNoTracking().Include(t => t.Account).Include(t => t.TransferAccount).Include(t => t.Category)
            .OrderByDescending(t => t.Status == TransactionStatus.Pending)
            .ThenByDescending(t => t.BookingDate)
            .ThenByDescending(t => t.Id);
}
