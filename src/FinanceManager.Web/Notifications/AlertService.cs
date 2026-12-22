using System.Globalization;
using FinanceManager.Web.Components.Shared;
using FinanceManager.Web.Data;
using FinanceManager.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace FinanceManager.Web.Notifications;

public enum AlertKind
{
    /// <summary>A debit well above what usually goes to that counterparty, or a large one to a new counterparty.</summary>
    Unusual,

    /// <summary>A monthly budget 80 % or fully used.</summary>
    Budget,

    /// <summary>A recurring payment that got more expensive.</summary>
    PriceIncrease,

    /// <summary>The same amount debited twice by the same counterparty within a few days.</summary>
    Duplicate,

    /// <summary>The report on the past month is ready (see <see cref="ReportService"/>).</summary>
    MonthlyReport,
}

/// <summary>Watches the bookings and sends a push for what deserves a look. Runs after every sync (once the new bookings
/// are categorised). Only new bookings count: booked in the last <see cref="RecentDays"/> days and fetched in the last
/// <see cref="NewWithin"/>, so neither the first sync of two years nor an update floods the phone. Each alert once
/// (<see cref="Notification.Key"/>).</summary>
public sealed class AlertService(
    IDbContextFactory<AppDbContext> dbFactory,
    NotificationService notifications,
    RecurringPayments recurring,
    TimeProvider time)
{
    internal const int RecentDays = 14;
    internal static readonly TimeSpan NewWithin = TimeSpan.FromDays(3);

    /// <summary>Unusual: at least twice the usual amount and at least this much more (no alert for 3 € instead of 1 €).</summary>
    internal const long UnusualExtraMinor = 50_00;

    /// <summary>A first payment to a counterparty from this amount on.</summary>
    internal const long LargeNewMinor = 500_00;

    /// <summary>Duplicates below this are likely two coffees.</summary>
    internal const long DuplicateMinMinor = 20_00;

    internal const int DuplicateWindowDays = 3;

    /// <summary>A growing group is reported again up to this count.</summary>
    internal const int MaxReportedCount = 3;

    /// <summary>How far back new bookings of an account that had bookings before are checked (a sync catching up).</summary>
    internal const int CatchUpDays = 90;

    /// <summary>That amount came there this often within a few days before (pairs, not reported): a habit (day
    /// tickets), not a double debit. A monthly payment that comes twice is never a habit.</summary>
    internal const int HabitPairs = 2;

    /// <summary>Pairs of that amount there, reported or not, from which on it is a habit anyway.</summary>
    internal const int ReportedHabitPairs = 3;

    private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("de-DE");

    public async Task CheckAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var enabled = await AlertSettings.GetAsync(db, ct);
        if (enabled.Count == 0) return;

        var now = time.GetUtcNow();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, time.LocalTimeZone).DateTime);
        var newSince = now - NewWithin;
        var recentFrom = today.AddDays(-RecentDays);
        var historyFrom = recentFrom.AddDays(-365);

        // Debits of the last year and a bit; the new ones among them are what alerts look at.
        var debits = await db.Transactions.AsNoTracking()
            .Where(t => t.AmountMinor < 0 && t.TransferAccountId == null && t.Status == TransactionStatus.Booked && t.BookingDate >= historyFrom)
            .Select(t => new Debit(t.Id, t.AccountId, -t.AmountMinor, t.BookingDate, t.ImportedAt, t.CounterpartyName, t.CounterpartyIban, t.CategoryId, t.Counterparty!.Name))
            .ToListAsync(ct);
        // New: fetched in the last days and booked in the last two weeks. For an account that had bookings before (not
        // its first sync), also older ones fetched now: a sync that failed for weeks (consent expired, bank limits)
        // catches up, and what came in meanwhile is checked too.
        var settled = (await db.Transactions.AsNoTracking().GroupBy(t => t.AccountId)
                .Select(g => new { Account = g.Key, First = g.Min(t => t.ImportedAt) }).ToListAsync(ct))
            .Where(a => a.First < newSince).Select(a => a.Account).ToHashSet();
        // Earlier bookings are no reason for an alert, but serve for comparison (also as the other half of a double debit).
        var start = await db.GetStartDateAsync(ct);
        var catchUpFrom = today.AddDays(-CatchUpDays);
        var fresh = debits.Where(d => d.ImportedAt >= newSince && (start is null || d.BookingDate >= start)
            && (d.BookingDate >= recentFrom || (settled.Contains(d.AccountId) && d.BookingDate >= catchUpFrom))).ToList();
        // Counterparties that are own accounts: a transfer whose other side is not fetched yet is not linked yet, but
        // is no payment to anybody. Only where transfers from the same account to that counterparty were linked at
        // least twice in the last year: one card payment paired with a Tagesgeld credit by chance does not silence a
        // shop for good.
        var transferPartners = (await db.Transactions.AsNoTracking()
                .Where(t => t.TransferAccountId != null && t.AmountMinor < 0 && t.BookingDate >= historyFrom)
                .Select(t => new { t.AccountId, t.CounterpartyName, t.CounterpartyIban }).ToListAsync(ct))
            .Select(t => (t.AccountId, Key: CounterpartyKey.For(t.CounterpartyName, t.CounterpartyIban)))
            .Where(t => t.Key is not null)
            .GroupBy(t => t).Where(g => g.Count() >= 2).Select(g => g.Key).ToHashSet();
        fresh = fresh.Where(d => d.Key is null || !transferPartners.Contains((d.AccountId, d.Key))).ToList();

        // Payment services and general texts Claude recognised, see CounterpartyAlias.
        var services = await db.CounterpartyAliases.Where(a => a.CounterpartyId == null).Select(a => a.Key).ToHashSetAsync(ct);
        if (enabled.Contains(AlertKind.Unusual))
        {
            // Counterparties paid before the window (a yearly premium a little over a year ago is not a first payment).
            var older = (await db.Transactions.AsNoTracking()
                    .Where(t => t.AmountMinor < 0 && t.TransferAccountId == null && t.BookingDate < historyFrom)
                    .Select(t => new { t.CounterpartyName, t.CounterpartyIban }).Distinct().ToListAsync(ct))
                .Select(t => CounterpartyKey.For(t.CounterpartyName, t.CounterpartyIban)).OfType<string>().ToHashSet();
            await UnusualAsync(debits, fresh, older, services, ct);
        }
        if (enabled.Contains(AlertKind.Duplicate)) await DuplicatesAsync(db, debits, fresh, services, settled, recentFrom, ct);
        if (enabled.Contains(AlertKind.Budget)) await BudgetsAsync(db, today, fresh, start, ct);
        if (enabled.Contains(AlertKind.PriceIncrease) && fresh.Count > 0) await PricesAsync(debits, fresh, fresh.Min(d => d.BookingDate), ct);
    }

    private sealed record Debit(int Id, int AccountId, long Minor, DateOnly BookingDate, DateTimeOffset ImportedAt, string? Name, string? Iban,
        int? CategoryId, string? Shown)
    {
        public string? Key => CounterpartyKey.For(Name, Iban);
        /// <summary>What the key goes by: the name, or the IBAN where the name has no letters (as in the key).</summary>
        public string Label => Shown ?? (Key is { } key ? (key.StartsWith("iban:", StringComparison.Ordinal) ? Iban! : CounterpartyKey.Readable(Name!)) : "Unbekannt");
    }

    private static bool IsService(string key, HashSet<string> services) => services.Contains(key) || !CounterpartyKey.SuggestRule(key);

    private async Task UnusualAsync(List<Debit> debits, List<Debit> fresh, HashSet<string> paidBefore, HashSet<string> services,
        CancellationToken ct)
    {
        var known = debits.Where(d => d.Key is not null).ToList();
        // Not for payment services (PayPal, Klarna, ...): behind them are many merchants, their amounts say nothing
        // about each other.
        foreach (var d in fresh.Where(d => d.Key is not null && !IsService(d.Key, services)))
        {
            // All spellings of the counterparty: the first payment at another EDEKA market is not the first to Edeka.
            var keys = known.Where(h => d.Shown is not null && h.Shown == d.Shown && !IsService(h.Key!, services)).Select(h => h.Key!).Append(d.Key!).ToHashSet();
            var history = known.Where(h => keys.Contains(h.Key!) || (d.Shown is not null && h.Shown == d.Shown)).ToList();
            var before = history.Where(h => Earlier(h, d) && h.BookingDate >= d.BookingDate.AddDays(-365))
                .Select(h => h.Minor).Order().ToList();
            if (before.Count >= 3)
            {
                var usual = before[before.Count / 2];
                if (d.Minor < 2 * usual || d.Minor - usual < UnusualExtraMinor) continue;
                await notifications.NotifyAsync($"unusual:{d.Id}", "Ungewöhnliche Ausgabe",
                    $"{Money(d.Minor)} an {d.Label} am {Day(d.BookingDate)}, sonst meist um {Money(usual)}.", Search(d.Label), ct);
            }
            else if (before.Count > 0)
            {
                // Too few for a usual amount: against the largest so far.
                var most = before[^1];
                if (d.Minor < 2 * most || d.Minor - most < UnusualExtraMinor) continue;
                await notifications.NotifyAsync($"unusual:{d.Id}", "Ungewöhnliche Ausgabe",
                    $"{Money(d.Minor)} an {d.Label} am {Day(d.BookingDate)}, bisher höchstens {Money(most)}.", Search(d.Label), ct);
            }
            // No earlier payment at all: neither in the loaded history (also beyond the year, e.g. 370 days before)
            // nor before it.
            else if (d.Minor >= LargeNewMinor && !paidBefore.Overlaps(keys)
                && !history.Any(h => Earlier(h, d)))
            {
                await notifications.NotifyAsync($"unusual:{d.Id}", "Große Ausgabe",
                    $"{Money(d.Minor)} an {d.Label} am {Day(d.BookingDate)}, zum ersten Mal an diese Gegenpartei.", Search(d.Label), ct);
            }
        }
    }

    private async Task DuplicatesAsync(AppDbContext db, List<Debit> debits, List<Debit> fresh, HashSet<string> services, HashSet<int> settled, DateOnly recentFrom,
        CancellationToken ct)
    {
        // Keys are duplicate:{first id}:{count}; a group counts as reported by its first booking.
        var reported = (await db.Notifications.AsNoTracking().Where(n => n.Key != null && n.Key.StartsWith("duplicate:"))
            .Select(n => n.Key!).ToListAsync(ct)).Select(k => k.Split(':')[1]).ToHashSet();
        foreach (var d in fresh.Where(d => d.Key is not null && d.Minor >= DuplicateMinMinor))
        {
            var service = IsService(d.Key!, services);
            var all = debits.Where(o => o.AccountId == d.AccountId && o.Key == d.Key && o.Minor == d.Minor
                // Two merchants behind one payment service are no double debit.
                && (!service || o.Shown is null || d.Shown is null || o.Shown == d.Shown)).ToList();
            // Not recognised itself: which of several merchants it belongs to is open.
            if (service && d.Shown is null && all.Select(o => o.Shown).OfType<string>().Distinct().Count() > 1) all = all.Where(o => o.Shown is null).ToList();
            // A habit (day tickets, daily or twice a week) is no double debit. Counted in pairs of that amount there at
            // most a few days apart, among the bookings known before this one was fetched (what a sync catches up on
            // all at once is no habit of itself): a run of daily tickets is many pairs. Pairs of groups that were
            // reported (a merchant that double-charged) only count from a few on, so a habit that began while alerts
            // were on goes quiet after some days.
            // On an account's first sync all of it comes at once: there the history before the recent days is known before.
            var groups = Groups(all.Where(o => o.ImportedAt < d.ImportedAt || (!settled.Contains(d.AccountId) && o.BookingDate < recentFrom)));
            var pairs = groups.Sum(g => g.Count - 1);
            var unreportedPairs = groups.Where(g => !reported.Contains(g.Min(o => o.Id).ToString(CultureInfo.InvariantCulture))).Sum(g => g.Count - 1);
            if (unreportedPairs >= HabitPairs || pairs >= ReportedHabitPairs) continue;
            // The debits of that amount there, chained within the window (day 1, 3 and 6 are one group) over all the
            // history, so the key (its first booking) stays the same from day to day: one alert per group, with the
            // real count.
            var same = Groups(all).Single(g => g.Contains(d));
            if (same.Count < 2) continue;
            var days = same.Select(o => o.BookingDate).Distinct().Select(Day).ToList();
            var when = days.Count switch
            {
                1 => $"am {days[0]}",
                <= 5 => $"am {string.Join(", ", days[..^1])} und {days[^1]}",
                _ => $"vom {days[0]} bis {days[^1]}",
            };
            // Named and linked by what all the group's names share ("REWE 4711 Markt", "REWE 4712 Markt": "REWE").
            var label = SharedName(same) ?? d.Label;
            // The count in the key: a group that grows by another debit is reported again, with the new count.
            // Reported again while it grows to three; beyond that a new habit is forming, not news every day.
            await notifications.NotifyAsync($"duplicate:{same.Min(o => o.Id)}:{Math.Min(same.Count, MaxReportedCount)}", same.Count == 2 ? "Doppelte Abbuchung?" : "Mehrfache Abbuchung?",
                $"{same.Count} × {Money(d.Minor)} an {label} {when}. Bitte prüfen.", Search(label), ct);
        }
    }

    /// <summary>The current month, and the month before while new bookings still land in it (fetched on the 1st,
    /// booked on the 30th): for a past month only the exceeded budget, "still 20 € left" is no news any more.</summary>
    private async Task BudgetsAsync(AppDbContext db, DateOnly today, List<Debit> fresh, DateOnly? start, CancellationToken ct)
    {
        var current = new DateOnly(today.Year, today.Month, 1);
        static DateOnly MonthOf(DateOnly d) => new(d.Year, d.Month, 1);
        var budgets = await db.Categories.AsNoTracking().Where(c => c.BudgetMinor > 0).ToListAsync(ct);
        // A past month only for the categories a new booking landed in: nothing else changed there.
        var months = fresh.Select(d => MonthOf(d.BookingDate)).Append(current).Distinct();
        foreach (var month in months)
        {
            var spentBy = await db.Transactions.From(start)
                .Where(t => t.CategoryId != null && t.TransferAccountId == null && t.BookingDate >= month && t.BookingDate < month.AddMonths(1))
                .GroupBy(t => t.CategoryId!.Value).Select(g => new { Category = g.Key, Sum = g.Sum(t => t.AmountMinor) })
                .ToDictionaryAsync(g => g.Category, g => -g.Sum, ct);
            var touched = fresh.Where(d => MonthOf(d.BookingDate) == month).Select(d => d.CategoryId).ToHashSet();
            foreach (var category in budgets.Where(c => month == current || touched.Contains(c.Id)))
                await BudgetAsync(db, category, month, month == current, spentBy.GetValueOrDefault(category.Id), ct);
        }
    }

    private async Task BudgetAsync(AppDbContext db, Category category, DateOnly month, bool isCurrent, long spent, CancellationToken ct)
    {
        var budget = category.BudgetMinor!.Value;
        var share = spent * 100 / budget;
        var monthName = month.ToString("MMMM", Culture);
        // Exceeded means more than the budget: a rent of exactly the budget is no news.
        if (spent > budget)
            await notifications.NotifyAsync($"budget:{category.Id}:{month:yyyy-MM}:100", $"Budget überschritten: {category.Name}",
                $"{Money(spent)} von {Money(budget)} im {monthName}, {Money(spent - budget)} darüber.", "/", ct);
        else if (share >= 80 && isCurrent && !await db.Notifications.AnyAsync(n => n.Key == $"budget:{category.Id}:{month:yyyy-MM}:100", ct))
            await notifications.NotifyAsync($"budget:{category.Id}:{month:yyyy-MM}:80", $"Budget fast ausgeschöpft: {category.Name}",
                spent == budget
                    ? $"{Money(spent)} von {Money(budget)} im {monthName}: ganz ausgeschöpft."
                    : $"{Money(spent)} von {Money(budget)} im {monthName} ({share} %), noch {Money(budget - spent)}.", "/", ct);
    }

    /// <summary>The beginning all names of a group share, up to a whole word; null where they share less than two
    /// letters or go by IBAN.</summary>
    private static string? SharedName(List<Debit> group)
    {
        var shown = group.Select(d => d.Shown).Distinct().ToList();
        if (shown is [not null]) return null; // recognised as one: the label already fits
        if (group[0].Key is not { } key || key.StartsWith("iban:", StringComparison.Ordinal)) return null;
        var names = group.Select(d => d.Name!.Trim()).ToList();
        // One name: the label already fits, unless only some are recognised.
        if (names.Distinct().Count() == 1) return shown.Count == 1 ? null : CounterpartyKey.Readable(names[0]);
        var length = 0;
        while (names.All(n => n.Length > length) && names.All(n => n[length] == names[0][length])) length++;
        var prefix = names[0][..length];
        // Cut back to a whole word unless every name ends or continues with a space there.
        if (!names.All(n => n.Length == length || char.IsWhiteSpace(n[length])))
            prefix = prefix[..Math.Max(0, prefix.LastIndexOf(' '))];
        prefix = prefix.TrimEnd();
        return prefix.Count(char.IsLetter) >= 2 ? prefix : null;
    }

    /// <summary>Booked before, or the same day and stored before (a deposit and the first instalment on one day).</summary>
    private static bool Earlier(Debit h, Debit d) =>
        h.Id != d.Id && (h.BookingDate < d.BookingDate || (h.BookingDate == d.BookingDate && h.Id < d.Id));

    /// <summary>Debits split into groups whose neighbours are at most <see cref="DuplicateWindowDays"/> apart.</summary>
    private static List<List<Debit>> Groups(IEnumerable<Debit> debits)
    {
        var groups = new List<List<Debit>>();
        foreach (var d in debits.OrderBy(o => o.BookingDate).ThenBy(o => o.Id))
        {
            if (groups.Count > 0 && d.BookingDate.DayNumber - groups[^1][^1].BookingDate.DayNumber <= DuplicateWindowDays) groups[^1].Add(d);
            else groups.Add([d]);
        }
        return groups;
    }

    private async Task PricesAsync(List<Debit> debits, List<Debit> fresh, DateOnly recentFrom, CancellationToken ct)
    {
        var freshIds = fresh.Select(d => d.Id).ToHashSet();
        foreach (var p in (await recurring.FindAsync(ct)).Where(p => p.Increased && p.LastDate >= recentFrom))
        {
            if (p.Counterparty is null) continue;
            // Only when the first payment at the new price came with this sync: a later payment at that price, or another
            // payment to the same counterparty, is no news. Keyed by the new amount as well.
            var minor = (long)Math.Round(p.LastAmount * 100);
            var first = debits.Where(d => d.Key == p.Counterparty && d.Minor == minor)
                .OrderBy(d => d.BookingDate).ThenBy(d => d.Id).FirstOrDefault();
            if (first is null || !freshIds.Contains(first.Id)) continue;
            await notifications.NotifyAsync($"price:{p.Counterparty}:{minor}", "Preiserhöhung",
                $"{p.ShownTitle} kostet jetzt {Format.Money(p.LastAmount)} statt {Format.Money(p.PreviousAmount!.Value)}.", "/recurring", ct);
        }
    }

    private static string Money(long minor) => Format.Money(minor / 100m);

    private static string Day(DateOnly date) => date.ToString("d. MMMM", Culture);

    private static string Search(string text) => "/transactions?q=" + Uri.EscapeDataString(text);
}

/// <summary>Which alerts are on (all by default), kept in the settings table.</summary>
public static class AlertSettings
{
    private static string Key(AlertKind kind) => "alert-off:" + kind;

    public static async Task<HashSet<AlertKind>> GetAsync(AppDbContext db, CancellationToken ct = default)
    {
        var off = await db.Settings.AsNoTracking().Where(s => s.Key.StartsWith("alert-off:")).Select(s => s.Key).ToListAsync(ct);
        return Enum.GetValues<AlertKind>().Where(k => !off.Contains(Key(k))).ToHashSet();
    }

    public static async Task SetAsync(AppDbContext db, AlertKind kind, bool on, CancellationToken ct = default)
    {
        await db.Settings.Where(s => s.Key == Key(kind)).ExecuteDeleteAsync(ct);
        if (!on)
        {
            db.Settings.Add(new AppSetting { Key = Key(kind), Value = "1" });
            await db.SaveChangesAsync(ct);
        }
    }
}
