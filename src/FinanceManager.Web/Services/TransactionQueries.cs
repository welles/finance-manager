using FinanceManager.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace FinanceManager.Web.Services;

public sealed record AccountSummary(string? Name, string? Iban, decimal? Balance, string Currency, DateTimeOffset? BalanceAt);

public sealed record MonthSummary(decimal Income, decimal Expenses)
{
    public decimal Net => Income + Expenses;
}

public sealed record Overview(
    IReadOnlyList<AccountSummary> Accounts, MonthSummary Month, IReadOnlyList<Transaction> Latest, DateTimeOffset? LastSyncAt, bool Connected);

/// <summary>Read side of the transactions for the pages.</summary>
public sealed class TransactionQueries(IDbContextFactory<AppDbContext> dbFactory, TimeProvider time)
{
    public async Task<Overview> GetOverviewAsync(int latest = 8, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var accounts = await db.Accounts.AsNoTracking().OrderBy(a => a.Id)
            .Select(a => new AccountSummary(a.Name, a.Iban, a.BalanceMinor / 100m, a.Currency, a.BalanceAt))
            .ToListAsync(ct);

        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), time.LocalTimeZone).DateTime);
        var monthStart = new DateOnly(today.Year, today.Month, 1);
        var month = db.Transactions.Where(t => t.BookingDate >= monthStart);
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
    public async Task<IReadOnlyList<Transaction>> SearchAsync(string? search, int skip, int take, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var query = Latest(db);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = "%" + search.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            query = query.Where(t => EF.Functions.Like(t.CounterpartyName, pattern, "\\")
                || EF.Functions.Like(t.RemittanceInformation, pattern, "\\"));
        }
        return await query.Skip(skip).Take(take).ToListAsync(ct);
    }

    private static IQueryable<Transaction> Latest(AppDbContext db) =>
        db.Transactions.AsNoTracking()
            .OrderByDescending(t => t.Status == TransactionStatus.Pending)
            .ThenByDescending(t => t.BookingDate)
            .ThenByDescending(t => t.Id);
}
