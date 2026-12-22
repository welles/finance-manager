using FinanceManager.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace FinanceManager.Web.Services;

public sealed record BalancePoint(DateOnly Date, decimal Balance);

public sealed record MonthFigures(DateOnly Month, decimal Income, decimal Expenses)
{
    /// <summary>Expenses are negative.</summary>
    public decimal Net => Income + Expenses;
}

/// <summary>What went out in a category in the month (refunds subtracted), with its budget and the average of the
/// months before (up to three, as far as there is history; none without any).</summary>
public sealed record CategorySpending(int? CategoryId, string Name, decimal Amount, decimal? Budget, decimal? Average);

/// <param name="HasPrevious">False when the month before lies (partly) before the start date: nothing to compare with.</param>
public sealed record Dashboard(
    DateOnly Month,
    decimal? Total,
    MonthFigures Current,
    MonthFigures Previous,
    IReadOnlyList<BalancePoint> Balance,
    IReadOnlyList<MonthFigures> Months,
    IReadOnlyList<CategorySpending> Spending,
    int AccountsInTotal,
    bool HasPrevious)
{
    public IEnumerable<CategorySpending> Budgets => Spending.Where(s => s.Budget is > 0);
}

/// <summary>The figures of the dashboard for one month. Transfers between own accounts are left out everywhere; the
/// balance history is worked back from today's balances through the bookings since.</summary>
public sealed class DashboardQueries(IDbContextFactory<AppDbContext> dbFactory, TimeProvider time)
{
    public const int MonthsShown = 12;
    private const int AverageMonths = 3;

    public DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), time.LocalTimeZone).DateTime);

    public async Task<Dashboard> GetAsync(DateOnly month, CancellationToken ct = default)
    {
        month = new DateOnly(month.Year, month.Month, 1);
        var end = month.AddMonths(1); // exclusive
        var today = Today;
        // The 12 months shown end with the current month while it is among them, so choosing a month does not shift
        // the charts; only a month further back moves the window (it then ends there).
        var thisMonth = new DateOnly(today.Year, today.Month, 1);
        var last = month > thisMonth.AddMonths(-MonthsShown) ? thisMonth : month;
        var first = last.AddMonths(-(MonthsShown - 1));
        var windowEnd = last.AddMonths(1);
        await using var db = await dbFactory.CreateDbContextAsync(ct);

        var start = await db.GetStartDateAsync(ct);
        var since = first.AddMonths(-AverageMonths);
        var bookings = await db.Transactions.From(start).AsNoTracking()
            .Where(t => t.TransferAccountId == null && t.BookingDate >= since && t.BookingDate < windowEnd)
            .Select(t => new { t.BookingDate, t.AmountMinor, t.CategoryId })
            .ToListAsync(ct);

        MonthFigures Figures(DateOnly m)
        {
            var inMonth = bookings.Where(b => b.BookingDate >= m && b.BookingDate < m.AddMonths(1)).ToList();
            return new MonthFigures(m, inMonth.Where(b => b.AmountMinor > 0).Sum(b => b.AmountMinor) / 100m,
                inMonth.Where(b => b.AmountMinor < 0).Sum(b => b.AmountMinor) / 100m);
        }
        var months = Enumerable.Range(0, MonthsShown).Select(i => first.AddMonths(i))
            // No empty months before the start date.
            .Where(m => start.Covers(m) || m == last).Select(Figures).ToList();

        // The average covers only months with history: from the month of the first booking on.
        var firstBooking = await db.Transactions.From(start).Where(t => t.TransferAccountId == null).MinAsync(t => (DateOnly?)t.BookingDate, ct);
        var historyMonths = firstBooking is { } fb
            ? Enumerable.Range(1, AverageMonths).Count(i => month.AddMonths(-i) >= new DateOnly(fb.Year, fb.Month, 1) && start.CoversAll(month.AddMonths(-i)))
            : 0;

        // Spending per category: net of refunds; only what went out on balance.
        var categories = await db.Categories.AsNoTracking().ToDictionaryAsync(c => c.Id, ct);
        // Without a category, credits are income (salary) rather than refunds: only debits count there.
        long Spent(int? category, DateOnly from, DateOnly to) =>
            -bookings.Where(b => b.CategoryId == category && b.BookingDate >= from && b.BookingDate < to && (category is not null || b.AmountMinor < 0))
                .Sum(b => b.AmountMinor);
        var spending = bookings.Select(b => b.CategoryId).Distinct()
            .Select(id => new CategorySpending(id,
                id is { } c && categories.TryGetValue(c, out var category) ? category.Name : "Ohne Kategorie",
                Spent(id, month, end) / 100m,
                id is { } b && categories.TryGetValue(b, out var withBudget) ? withBudget.Budget : null,
                historyMonths == 0 ? null : Spent(id, month.AddMonths(-historyMonths), month) / 100m / historyMonths))
            .Where(s => s.Amount > 0 || s.Budget is not null)
            .ToList();
        // Budgets of categories without bookings in the window.
        spending.AddRange(categories.Values.Where(c => c.Budget is not null && spending.All(s => s.CategoryId != c.Id))
            .Select(c => new CategorySpending(c.Id, c.Name, 0, c.Budget, historyMonths == 0 ? null : 0)));
        spending = spending.OrderByDescending(s => s.Amount).ThenBy(s => s.Name).ToList();

        var (total, counted, balance) = await BalanceAsync(db, start > first ? start.Value : first, windowEnd.AddDays(-1) < today ? windowEnd.AddDays(-1) : today, ct);
        return new Dashboard(month, total, Figures(month), Figures(month.AddMonths(-1)), balance, months, spending, counted,
            start.CoversAll(month.AddMonths(-1)));
    }

    /// <summary>The sum of today's balances (accounts in euros that have one) and, per day from <paramref name="from"/>
    /// to <paramref name="to"/>, the balance at the end of that day: today's minus the bookings after it.</summary>
    private static async Task<(decimal? Total, int Accounts, List<BalancePoint> Points)> BalanceAsync(AppDbContext db, DateOnly from, DateOnly to,
        CancellationToken ct)
    {
        var accounts = await db.Accounts.AsNoTracking().Where(a => a.BalanceMinor != null && a.Currency == "EUR")
            .Select(a => new { a.Id, a.BalanceMinor }).ToListAsync(ct);
        if (accounts.Count == 0) return (null, 0, []);
        var total = accounts.Sum(a => a.BalanceMinor!.Value);
        var ids = accounts.Select(a => a.Id).ToList();
        // Booked only: today's balance may or may not include pending ones, booked ones it surely does.
        var after = await db.Transactions.AsNoTracking()
            .Where(t => ids.Contains(t.AccountId) && t.Status == TransactionStatus.Booked && t.BookingDate > from)
            .GroupBy(t => t.BookingDate).Select(g => new { Date = g.Key, Sum = g.Sum(t => t.AmountMinor) })
            .ToListAsync(ct);
        var byDay = after.ToDictionary(d => d.Date, d => d.Sum);
        var firstBooking = await db.Transactions.Where(t => ids.Contains(t.AccountId)).MinAsync(t => (DateOnly?)t.BookingDate, ct);

        // Walk back from today.
        var points = new List<BalancePoint>();
        var running = total;
        foreach (var d in byDay.Keys.Where(d => d > to)) running -= byDay[d];
        for (var day = to; day >= from; day = day.AddDays(-1))
        {
            // Before the first booking there is no history to tell.
            if (firstBooking is { } start && day < start.AddDays(-1)) break;
            points.Add(new BalancePoint(day, running / 100m));
            running -= byDay.GetValueOrDefault(day);
        }
        points.Reverse();
        return (total / 100m, accounts.Count, points);
    }
}
