using FinanceManager.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace FinanceManager.Web.Services;

public enum CounterpartyPeriod
{
    All,
    /// <summary>This month and the eleven before.</summary>
    TwelveMonths,
    ThisYear,
    ThisMonth,
}

public enum CounterpartyOrder
{
    Expenses,
    Income,
    Count,
    Latest,
    Name,
}

/// <summary>A counterparty with what was paid to it and what came from it.</summary>
/// <param name="Expenses">Negative, as everywhere.</param>
/// <param name="Spellings">As the bank writes it: the search finds it by these, too.</param>
public sealed record CounterpartyFigures(int Id, string Name, bool IsPerson, decimal Income, decimal Expenses, int Count, DateOnly Last,
    IReadOnlyList<string> Spellings);

/// <param name="Unnamed">Bookings of the period whose counterparty is not recognised: in none of the figures.</param>
public sealed record CounterpartyList(IReadOnlyList<CounterpartyFigures> Items, int Unnamed)
{
    public IEnumerable<CounterpartyFigures> Find(string? search, bool? persons, CounterpartyOrder order)
    {
        var text = search?.Trim() ?? "";
        var found = Items.Where(c => (persons is null || c.IsPerson == persons)
            && (text.Length == 0 || c.Name.Contains(text, StringComparison.OrdinalIgnoreCase)
                || c.Spellings.Any(s => s.Contains(text, StringComparison.OrdinalIgnoreCase))));
        var byName = StringComparer.Create(System.Globalization.CultureInfo.GetCultureInfo("de-DE"), ignoreCase: true);
        return (order switch
        {
            CounterpartyOrder.Expenses => found.OrderBy(c => c.Expenses),
            CounterpartyOrder.Income => found.OrderByDescending(c => c.Income),
            CounterpartyOrder.Count => found.OrderByDescending(c => c.Count),
            CounterpartyOrder.Latest => found.OrderByDescending(c => c.Last),
            _ => found.OrderBy(c => c.Name, byName),
        }).ThenBy(c => c.Name, byName);
    }
}

/// <summary>Bookings the bank writes alike (see <see cref="CounterpartyKey"/>): a market, a second IBAN without a name.</summary>
/// <param name="Key">Null when the bank names nobody.</param>
/// <param name="GoesForAll">Kept apart, future bookings follow (not behind payment services).</param>
public sealed record CounterpartySpelling(string? Key, string? Name, string? Iban, int Count, DateOnly Last, bool GoesForAll);

/// <param name="MonthlyExpenses">Average since the month of the first booking; null within that month.</param>
/// <param name="BookingAverage">Of the expenses, or of the income where nothing was paid.</param>
public sealed record CounterpartyDetail(
    CounterpartyFigures Figures,
    DateOnly First,
    decimal? MonthlyExpenses,
    decimal BookingAverage,
    IReadOnlyList<MonthFigures> Months,
    IReadOnlyList<CategorySpending> Spending,
    IReadOnlyList<RecurringPayment> Recurring,
    IReadOnlyList<CounterpartySpelling> Spellings,
    IReadOnlyList<string> Ibans);

/// <summary>The figures per counterparty, from the start date on, transfers between own accounts aside.</summary>
public sealed class CounterpartyQueries(IDbContextFactory<AppDbContext> dbFactory, RecurringPayments recurring, TimeProvider time)
{
    private DateOnly ThisMonth
    {
        get
        {
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), time.LocalTimeZone).DateTime);
            return new DateOnly(today.Year, today.Month, 1);
        }
    }

    public async Task<CounterpartyList> ListAsync(CounterpartyPeriod period = CounterpartyPeriod.All, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var query = db.Transactions.From(await db.GetStartDateAsync(ct)).AsNoTracking().Where(t => t.TransferAccountId == null);
        DateOnly? since = period switch
        {
            CounterpartyPeriod.TwelveMonths => ThisMonth.AddMonths(-(DashboardQueries.MonthsShown - 1)),
            CounterpartyPeriod.ThisYear => new DateOnly(ThisMonth.Year, 1, 1),
            CounterpartyPeriod.ThisMonth => ThisMonth,
            _ => null,
        };
        if (since is { } from) query = query.Where(t => t.BookingDate >= from);
        var bookings = await query.Where(t => t.CounterpartyId != null)
            .Select(t => new { Id = t.CounterpartyId!.Value, t.AmountMinor, t.BookingDate, t.CounterpartyName }).ToListAsync(ct);
        var names = await db.Counterparties.AsNoTracking().ToDictionaryAsync(c => c.Id, ct);
        var items = bookings.GroupBy(b => b.Id).Where(g => names.ContainsKey(g.Key)).Select(g => new CounterpartyFigures(
            g.Key, names[g.Key].Name, names[g.Key].IsPerson,
            g.Where(b => b.AmountMinor > 0).Sum(b => b.AmountMinor) / 100m, g.Where(b => b.AmountMinor < 0).Sum(b => b.AmountMinor) / 100m,
            g.Count(), g.Max(b => b.BookingDate), g.Select(b => b.CounterpartyName).OfType<string>().Distinct().ToList())).ToList();
        return new CounterpartyList(items, await query.CountAsync(t => t.CounterpartyId == null, ct));
    }

    /// <summary>The names of all others, also of those without bookings to show: names a new one would join.</summary>
    public async Task<IReadOnlyList<string>> OtherNamesAsync(int id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Counterparties.AsNoTracking().Where(c => c.Id != id).Select(c => c.Name).ToListAsync(ct);
    }

    /// <summary>Null when there is none (any more), or none with bookings to show.</summary>
    public async Task<CounterpartyDetail?> GetAsync(int id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await db.Counterparties.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct) is not { } counterparty) return null;
        var start = await db.GetStartDateAsync(ct);
        var bookings = await db.Transactions.From(start).AsNoTracking().Where(t => t.CounterpartyId == id && t.TransferAccountId == null)
            .OrderByDescending(t => t.BookingDate).ThenByDescending(t => t.Id)
            .Select(t => new { t.Id, t.AmountMinor, t.BookingDate, t.CounterpartyName, t.CounterpartyIban, t.CategoryId, Category = t.Category!.Name })
            .ToListAsync(ct);
        if (bookings.Count == 0) return null;

        var debits = bookings.Where(b => b.AmountMinor < 0).ToList();
        var credits = bookings.Where(b => b.AmountMinor > 0).ToList();
        var figures = new CounterpartyFigures(id, counterparty.Name, counterparty.IsPerson, credits.Sum(b => b.AmountMinor) / 100m,
            debits.Sum(b => b.AmountMinor) / 100m, bookings.Count, bookings[0].BookingDate, bookings.Select(b => b.CounterpartyName).OfType<string>().Distinct().ToList());

        var first = bookings[^1].BookingDate;
        var month = ThisMonth;
        var monthCount = (month.Year - first.Year) * 12 + month.Month - first.Month + 1;
        var average = debits.Count > 0 ? debits : credits;

        var months = Enumerable.Range(0, DashboardQueries.MonthsShown).Select(i => month.AddMonths(i - (DashboardQueries.MonthsShown - 1)))
            .Where(m => start.Covers(m) || m == month)
            .Select(m =>
            {
                var inMonth = bookings.Where(b => b.BookingDate >= m && b.BookingDate < m.AddMonths(1)).ToList();
                return new MonthFigures(m, inMonth.Where(b => b.AmountMinor > 0).Sum(b => b.AmountMinor) / 100m,
                    inMonth.Where(b => b.AmountMinor < 0).Sum(b => b.AmountMinor) / 100m);
            }).ToList();

        // As on the dashboard: net of refunds, without a category only what went out.
        var spending = bookings.Where(b => b.CategoryId is not null || b.AmountMinor < 0).GroupBy(b => (b.CategoryId, b.Category))
            .Select(g => new CategorySpending(g.Key.CategoryId, g.Key.Category ?? "Ohne Kategorie", -g.Sum(b => b.AmountMinor) / 100m, null, null))
            .Where(s => s.Amount > 0).OrderByDescending(s => s.Amount).ThenBy(s => s.Name).ToList();

        var services = (await db.CounterpartyAliases.AsNoTracking().Where(a => a.CounterpartyId == null).Select(a => a.Key).ToListAsync(ct)).ToHashSet();
        var spellings = bookings.GroupBy(b => CounterpartyKey.For(b.CounterpartyName, b.CounterpartyIban))
            .Select(g => new CounterpartySpelling(g.Key, g.First().CounterpartyName is { } name && !string.IsNullOrWhiteSpace(name) ? CounterpartyKey.Readable(name) : null,
                g.First().CounterpartyIban, g.Count(), g.First().BookingDate, g.Key is not null && CounterpartyKey.SuggestRule(g.Key) && !services.Contains(g.Key)))
            .OrderByDescending(s => s.Count).ThenBy(s => s.Name).ToList();

        return new CounterpartyDetail(figures, first,
            monthCount > 1 && debits.Count > 0 ? figures.Expenses / monthCount : null,
            average.Count == 0 ? 0 : average.Sum(b => b.AmountMinor) / 100m / average.Count,
            months, spending,
            (await recurring.FindAsync(ct)).Where(p => p.Recognised && p.Label == counterparty.Name).ToList(),
            spellings,
            bookings.Select(b => b.CounterpartyIban).Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => TransferDetector.Normalize(i!)).Distinct().ToList());
    }
}
