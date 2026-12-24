using FinanceManager.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace FinanceManager.Web.Services;

public enum Interval
{
    /// <summary>Every 28 days (prepaid tariffs): 13 times a year.</summary>
    FourWeekly,
    Monthly,
    Quarterly,
    HalfYearly,
    Yearly,
}

/// <summary>A payment that comes back at a steady interval: rent, insurance, subscriptions.</summary>
/// <param name="BankName">The counterparty as the bank wrote it at the last payment.</param>
/// <param name="LabelUnsure">Claude guessed the counterparty's name in <paramref name="Label"/>.</param>
public sealed record RecurringPayment(
    string Label,
    string? Category,
    Interval Interval,
    decimal LastAmount,
    DateOnly LastDate,
    DateOnly NextDate,
    int Count,
    decimal? PreviousAmount,
    string? Counterparty = null,
    DateOnly? PriceSince = null,
    string? Title = null,
    IReadOnlyList<int>? Bookings = null,
    bool Recognised = false,
    string? Guess = null,
    string? BankName = null,
    bool LabelUnsure = false)
{
    /// <summary>Known only by its IBAN, which stays on the server.</summary>
    public bool OnlyIban => !Recognised && Counterparty?.StartsWith("iban:", StringComparison.Ordinal) == true;

    /// <summary>What is paid for ("Claude-Abo") if known, else to whom.</summary>
    public string ShownTitle => Title ?? Label;

    /// <summary>Names it in links: its latest booking, which stays part of it when further ones follow (see
    /// <see cref="RecurringPayments.GetAsync"/>).</summary>
    public int? LinkId => Bookings is { Count: > 0 } bookings ? bookings[^1] : null;

    public long LastMinor => (long)Math.Round(LastAmount * 100);

    /// <summary>What it costs a year at the last amount.</summary>
    public decimal YearlyCost => LastAmount * Interval switch
    {
        Interval.FourWeekly => 13, Interval.Monthly => 12, Interval.Quarterly => 4, Interval.HalfYearly => 2, _ => 1,
    };

    public decimal MonthlyCost => YearlyCost / 12;

    /// <summary>A recent change from a stable price to a higher one (see <see cref="RecurringPayments"/>).</summary>
    public bool Increased => PreviousAmount is { } previous && LastAmount > previous;
}

/// <summary>A recurring payment with its bookings.</summary>
/// <param name="Bookings">Newest first, from the start date on.</param>
/// <param name="Earlier">Number of its bookings before the start date.</param>
/// <param name="CounterpartyId">Null while not recognised, or without bookings to show.</param>
public sealed record RecurringDetail(RecurringPayment Payment, IReadOnlyList<Transaction> Bookings, int Earlier, int? CounterpartyId)
{
    /// <summary>What the bookings shown add up to, as a cost.</summary>
    public decimal Paid => -Bookings.Sum(t => t.Amount);
}

/// <summary>Finds recurring payments in the outgoing bookings of the last three years: at least three payments (two if
/// yearly) to the same counterparty at steady intervals and similar amounts, the last one not overdue. No AI involved.</summary>
public sealed class RecurringPayments(IDbContextFactory<AppDbContext> dbFactory, TimeProvider time)
{
    private static readonly (Interval Interval, int Days, int Tolerance)[] Intervals =
        // Four-weekly first: its exact 28 days also lie within the monthly tolerance.
        [(Interval.FourWeekly, 28, 1), (Interval.Monthly, 30, 5), (Interval.Quarterly, 91, 10), (Interval.HalfYearly, 182, 15), (Interval.Yearly, 365, 20)];

    /// <summary>Amounts may vary this much around their median (electricity installments, price increases).</summary>
    private const decimal AmountTolerance = 0.25m;

    /// <param name="asOf">Find them as they were at the end of that day (a report on a past month); today without.</param>
    public async Task<List<RecurringPayment>> FindAsync(CancellationToken ct = default, DateOnly? asOf = null)
    {
        var today = asOf ?? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), time.LocalTimeZone).DateTime);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        // Three yearly payments reach back up to three years while the fourth is not yet due; a little more for late ones.
        var since = today.AddDays(-(3 * 365 + 45));
        var until = asOf ?? DateOnly.MaxValue;
        // Only the columns the detection needs, not the raw JSON of every booking.
        var debits = await db.Transactions.AsNoTracking()
            .Where(t => t.AmountMinor < 0 && t.TransferAccountId == null && t.Status == TransactionStatus.Booked && t.BookingDate >= since && t.BookingDate <= until)
            .Select(t => new Transaction
            {
                Id = t.Id, ExternalId = t.ExternalId, Currency = t.Currency, AmountMinor = t.AmountMinor, BookingDate = t.BookingDate,
                CounterpartyName = t.CounterpartyName, CounterpartyIban = t.CounterpartyIban, RemittanceInformation = t.RemittanceInformation,
                Counterparty = t.CounterpartyId == null ? null : new Counterparty { Name = t.Counterparty!.Name },
                NamingUnsure = t.NamingUnsure,
                Category = t.CategoryId == null ? null : new Category { Name = t.Category!.Name },
            })
            .ToListAsync(ct);
        var names = await db.SubscriptionNames.AsNoTracking().ToListAsync(ct);
        var found = Find(debits, today);
        var titles = Match(found, names);
        return found.Select(p => titles.TryGetValue(p, out var name) && name.Name.Length > 0 ? p with { Title = name.Name, Guess = name.Guess } : p).ToList();
    }

    /// <summary>The recurring payment a booking belongs to; null when there is none (any more).</summary>
    public async Task<RecurringDetail?> GetAsync(int bookingId, CancellationToken ct = default)
    {
        if ((await FindAsync(ct)).FirstOrDefault(p => p.Bookings?.Contains(bookingId) == true) is not { } payment) return null;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var ids = payment.Bookings!;
        var own = db.Transactions.Where(t => ids.Contains(t.Id));
        var bookings = await TransactionQueries.Latest(own.From(await db.GetStartDateAsync(ct))).ToListAsync(ct);
        return new RecurringDetail(payment, bookings, await own.CountAsync(ct) - bookings.Count,
            bookings.FirstOrDefault(t => t.CounterpartyId is not null)?.CounterpartyId);
    }

    /// <summary>Which stored name belongs to which payment: the same counterparty and a similar amount, the closest pairs
    /// first, each name once.</summary>
    internal static Dictionary<RecurringPayment, SubscriptionName> Match(IEnumerable<RecurringPayment> payments, IReadOnlyCollection<SubscriptionName> names)
    {
        var pairs = from p in payments
                    from n in names
                    where n.CounterpartyKey == p.Counterparty && Similar(n.AmountMinor, p.LastMinor)
                    orderby Math.Abs(n.AmountMinor - p.LastMinor), n.ByUser descending, n.Id
                    select (Payment: p, Name: n);
        var result = new Dictionary<RecurringPayment, SubscriptionName>(ReferenceEqualityComparer.Instance);
        var used = new HashSet<int>();
        foreach (var (payment, name) in pairs)
            if (!result.ContainsKey(payment) && !used.Contains(name.Id))
            {
                result[payment] = name;
                used.Add(name.Id);
            }
        return result;
    }

    internal static List<RecurringPayment> Find(IEnumerable<Transaction> debits, DateOnly today)
    {
        var found = new List<RecurringPayment>();
        foreach (var group in debits.GroupBy(t => CounterpartyKey.For(t)).Where(g => g.Key is not null))
        {
            foreach (var stream in Split(group.OrderBy(t => t.BookingDate).ToList()))
            {
                if (Recurring(stream, today) is { } payment) found.Add(payment);
                // Two contracts of similar amounts merge into a stream of no interval: apart by exact amount they may.
                // Only where few exact amounts make up nearly the whole stream (not a shop where two purchases happen
                // to cost the same), and with three payments each.
                else
                {
                    var exact = stream.GroupBy(t => t.AmountMinor).Where(g => g.Count() >= 3 && g.Count() < stream.Count).ToList();
                    if (exact.Sum(g => g.Count()) * 4 >= stream.Count * 3)
                        found.AddRange(exact.Select(g => Recurring(g.ToList(), today, minimum: 3)).OfType<RecurringPayment>());
                }
            }
        }
        return found.OrderByDescending(p => p.MonthlyCost).ToList();
    }

    /// <summary>Several streams to one counterparty (two insurance contracts) are told apart by amount. Behind one payment
    /// service are many merchants: each recognised one has streams of its own, first of all, so that no other's amounts get
    /// in between. Bookings without a recognised one (before the start date none has) go to the stream of the closest
    /// recognised amount.</summary>
    private static IEnumerable<List<Transaction>> Split(List<Transaction> bookings)
    {
        var merchants = bookings.Where(t => t.Counterparty is not null).GroupBy(t => t.Counterparty!.Name).ToList();
        if (merchants.Count < 2) return SplitByAmount(bookings);
        var streams = merchants.SelectMany(m => SplitByAmount(m.ToList())).ToList();
        var unrecognised = bookings.Where(t => t.Counterparty is null).ToLookup(t => streams
            .Where(s => s.Any(r => Similar(r.AmountMinor, t.AmountMinor)))
            .OrderBy(s => s.Min(r => Math.Abs(r.AmountMinor - t.AmountMinor))).ThenByDescending(s => s.Count).FirstOrDefault());
        return streams.Select(s => s.Concat(unrecognised[s]).OrderBy(t => t.BookingDate).ToList())
            .Concat(SplitByAmount(unrecognised[null].ToList()));
    }

    private static IEnumerable<List<Transaction>> SplitByAmount(List<Transaction> bookings)
    {
        var streams = new List<List<Transaction>>();
        foreach (var t in bookings)
        {
            var stream = streams.FirstOrDefault(s => Similar(s[^1].AmountMinor, t.AmountMinor));
            if (stream is null) streams.Add([t]);
            else stream.Add(t);
        }
        return streams;
    }

    /// <param name="stream">Of one merchant (see <see cref="Split"/>).</param>
    /// <param name="minimum">Payments needed; by default three, two for yearly ones.</param>
    private static RecurringPayment? Recurring(List<Transaction> stream, DateOnly today, int? minimum = null)
    {
        if (stream.Count < 2) return null;
        var gaps = stream.Zip(stream.Skip(1), (a, b) => b.BookingDate.DayNumber - a.BookingDate.DayNumber).Order().ToList();
        var median = gaps[gaps.Count / 2];
        var match = Intervals.FirstOrDefault(i => Math.Abs(median - i.Days) <= i.Tolerance && Fits(i, stream.Count, gaps, minimum));
        if (match.Days == 0) return null;

        var last = stream[^1];
        var next = last.BookingDate.AddDays(match.Days);
        // Ended: the next payment is overdue by more than half an interval.
        if (today.DayNumber > next.DayNumber + match.Days / 2) return null;
        var recognised = stream.Where(t => t.Counterparty is not null).ToList();
        var label = recognised.FirstOrDefault()?.Counterparty!.Name
            ?? stream.GroupBy(t => t.CounterpartyName).OrderByDescending(g => g.Count()).First().Key ?? last.CounterpartyIban ?? "Unbekannt";
        var price = PriceBefore(stream, match.Days);
        return new RecurringPayment(label, last.Category?.Name, match.Interval, -last.Amount, last.BookingDate, next, stream.Count,
            price is { } before ? -before.Amount / 100m : null, CounterpartyKey.For(last), price?.Since,
            Bookings: Own(stream, match.Days).Select(t => t.Id).ToList(), Recognised: recognised.Count > 0,
            BankName: last.CounterpartyName, LabelUnsure: recognised.Any(t => t.NamingUnsure));
    }

    /// <summary>Without single purchases of a similar amount: an amount there only once, with a payment of the repeated
    /// amount less than half an interval away. A new price stands alone in its interval and belongs to it.</summary>
    private static IEnumerable<Transaction> Own(List<Transaction> stream, int intervalDays)
    {
        var repeated = stream.GroupBy(t => t.AmountMinor).Where(g => g.Count() > 1).SelectMany(g => g).ToList();
        return stream.Where(t => repeated.Contains(t)
            || !repeated.Any(r => Math.Abs(r.BookingDate.DayNumber - t.BookingDate.DayNumber) * 2 < intervalDays));
    }

    private static bool Fits((Interval Interval, int Days, int Tolerance) i, int count, List<int> gaps, int? minimum)
    {
        // Three payments, but two for yearly ones: the bank gives two years of history at first.
        if (count < (minimum ?? (i.Interval == Interval.Yearly ? 2 : 3))) return false;
        var fitting = gaps.Count(g => Math.Abs(g - i.Days) <= i.Tolerance);
        // Four-weekly only when every gap is 28 days and there are four payments: a monthly payment around February
        // has 28-day gaps too, but never three in a row. Otherwise the monthly interval is tried.
        if (i.Interval == Interval.FourWeekly) return count >= 4 && fitting == gaps.Count;
        // Most gaps must fit, a missed or doubled month aside.
        return fitting * 4 >= gaps.Count * 3;
    }

    /// <summary>The amount before a recent price change: the new amount started within the last two intervals, and
    /// the two payments before it were equal (a stable price, not a bill that varies every time).</summary>
    private static (long Amount, DateOnly Since)? PriceBefore(List<Transaction> stream, int intervalDays)
    {
        var last = stream[^1];
        var start = stream.Count - 1;
        while (start > 0 && stream[start - 1].AmountMinor == last.AmountMinor) start--;
        if (start < 2) return null;
        if (last.BookingDate.DayNumber - stream[start].BookingDate.DayNumber > 2 * intervalDays) return null;
        var (before, earlier) = (stream[start - 1].AmountMinor, stream[start - 2].AmountMinor);
        return before == earlier ? (before, stream[start].BookingDate) : null;
    }

    private static bool Similar(long a, long b)
    {
        var (x, y) = (Math.Abs(a), Math.Abs(b));
        return Math.Abs(x - y) <= Math.Max(x, y) * AmountTolerance;
    }
}
