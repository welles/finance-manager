using FinanceManager.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace FinanceManager.Web.Services;

/// <summary>Where money went to or came from in the month: one counterparty, all its bookings.</summary>
/// <param name="Searchable">The name finds its bookings (not a stand-in for a counterparty without one).</param>
public sealed record CounterpartyTotal(string Name, decimal Amount, int Count, string? Category, bool Searchable = true);

public sealed record LargeExpense(string Name, decimal Amount, DateOnly Date, string? Category);

public sealed record PriceChange(string Name, decimal Before, decimal Now);

/// <summary>The figures of a monthly report. Transfers between own accounts are left out; amounts going out are
/// positive here.</summary>
/// <param name="PartialFrom">The start date when it cuts into the month: the figures count from that day only.</param>
public sealed record ReportFacts(
    DateOnly Month,
    MonthFigures Current,
    MonthFigures Previous,
    IReadOnlyList<MonthFigures> MonthsBefore,
    IReadOnlyList<CategorySpending> Categories,
    IReadOnlyList<CounterpartyTotal> TopExpenses,
    IReadOnlyList<CounterpartyTotal> TopIncome,
    IReadOnlyList<LargeExpense> LargestExpenses,
    IReadOnlyList<PriceChange> PriceIncreases,
    int Bookings,
    bool HasPrevious,
    DateOnly? PartialFrom = null)
{
    /// <summary>Share of the income left over; null without income.</summary>
    public decimal? SavingsRate => Current.Income > 0 ? Math.Round(Current.Net / Current.Income, 3) : null;
}

/// <summary>Works out the figures of a month for its report: the dashboard's figures, and who got and paid the most.</summary>
public sealed class ReportQueries(IDbContextFactory<AppDbContext> dbFactory, DashboardQueries dashboard, RecurringPayments recurring)
{
    internal const int TopCount = 8;
    internal const int LargestCount = 5;

    /// <summary>Months before the reported one, for the trend.</summary>
    internal const int TrendMonths = 6;

    private const string Unknown = "Unbekannt";
    private const string WithoutName = "Überweisung ohne Namen";

    /// <summary>A name that is itself an IBAN (some banks put it there) is no name; an IBAN inside one is masked.</summary>
    private static string NoIban(string name) => IbanMask.IsOnlyIban(name) ? WithoutName : IbanMask.Mask(name);

    public async Task<ReportFacts> GetFactsAsync(DateOnly month, CancellationToken ct = default)
    {
        month = new DateOnly(month.Year, month.Month, 1);
        var end = month.AddMonths(1);
        var d = await dashboard.GetAsync(month, ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        // Worked out here: the dashboard's window ends with the current month, so it cuts the months before older ones.
        var trendFrom = month.AddMonths(-TrendMonths);
        var start = await db.GetStartDateAsync(ct);
        var firstBooking = await db.Transactions.From(start).Where(t => t.TransferAccountId == null).MinAsync(t => (DateOnly?)t.BookingDate, ct);
        var earlier = await db.Transactions.From(start).AsNoTracking()
            .Where(t => t.TransferAccountId == null && t.BookingDate >= trendFrom && t.BookingDate < month)
            .Select(t => new { t.BookingDate, t.AmountMinor }).ToListAsync(ct);
        var before = Enumerable.Range(0, TrendMonths).Select(i => trendFrom.AddMonths(i))
            .Where(m => firstBooking is { } f && m >= new DateOnly(f.Year, f.Month, 1) && start.CoversAll(m))
            .Select(m =>
            {
                var inMonth = earlier.Where(b => b.BookingDate >= m && b.BookingDate < m.AddMonths(1)).ToList();
                return new MonthFigures(m, inMonth.Where(b => b.AmountMinor > 0).Sum(b => b.AmountMinor) / 100m,
                    inMonth.Where(b => b.AmountMinor < 0).Sum(b => b.AmountMinor) / 100m);
            })
            .ToList();
        var bookings = await db.Transactions.From(start).AsNoTracking()
            .Where(t => t.TransferAccountId == null && t.BookingDate >= month && t.BookingDate < end)
            .Select(t => new { t.AmountMinor, t.BookingDate, t.CounterpartyName, t.CounterpartyIban, Shown = t.Counterparty!.Name, Category = t.Category!.Name })
            .ToListAsync(ct);

        // IBANs stay on the server: a counterparty known only by its IBAN (or named by one) goes by what it was.
        static string Name(string? shown, string? name, string? iban) => shown is not null ? NoIban(shown) : CounterpartyKey.For(name, iban) switch
        {
            null => Unknown,
            var key when key.StartsWith("iban:", StringComparison.Ordinal) => WithoutName,
            // Shortened first (trailing numbers, a trailing IBAN with them), then what is left masked.
            _ => NoIban(name!) is WithoutName ? WithoutName : IbanMask.Mask(CounterpartyKey.Readable(name!)),
        };
        List<CounterpartyTotal> Top(bool outgoing) => bookings
            .Where(b => outgoing ? b.AmountMinor < 0 : b.AmountMinor > 0)
            .GroupBy(b => b.Shown is { } shown ? "name:" + shown : CounterpartyKey.For(b.CounterpartyName, b.CounterpartyIban) ?? "")
            .Select(g =>
            {
                var latest = g.OrderByDescending(b => b.BookingDate).First();
                return new CounterpartyTotal(Name(latest.Shown, latest.CounterpartyName, latest.CounterpartyIban), Math.Abs(g.Sum(b => b.AmountMinor)) / 100m,
                    g.Count(), g.Select(b => b.Category).FirstOrDefault(c => c is not null),
                    Searchable: Name(latest.Shown, latest.CounterpartyName, latest.CounterpartyIban) is var shown && shown is not (Unknown or WithoutName)
                        && !shown.Contains(IbanMask.Placeholder, StringComparison.Ordinal));
            })
            .OrderByDescending(t => t.Amount).ThenBy(t => t.Name).Take(TopCount).ToList();

        var largest = bookings.Where(b => b.AmountMinor < 0).OrderBy(b => b.AmountMinor).ThenBy(b => b.BookingDate).Take(LargestCount)
            .Select(b => new LargeExpense(Name(b.Shown, b.CounterpartyName, b.CounterpartyIban), -b.AmountMinor / 100m, b.BookingDate, b.Category))
            .ToList();

        // As at the end of the month (later payments, already booked in the following month, do not hide it), and only
        // where the new price started in this month: the next payments at that price are no news.
        var prices = (await recurring.FindAsync(ct, asOf: end.AddDays(-1)))
            .Where(p => p.Increased && p.PriceSince >= month && p.PriceSince < end)
            .Select(p => new PriceChange(p.Title is null && p.OnlyIban ? WithoutName : NoIban(p.ShownTitle),
                p.PreviousAmount!.Value, p.LastAmount))
            .ToList();

        return new ReportFacts(month, d.Current, d.Previous, before, d.Spending, Top(outgoing: true), Top(outgoing: false), largest, prices,
            bookings.Count, d.HasPrevious, start > month && start < end ? start : null);
    }
}
