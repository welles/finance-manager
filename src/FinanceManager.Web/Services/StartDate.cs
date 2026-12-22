using System.Globalization;
using FinanceManager.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace FinanceManager.Web.Services;

/// <summary>The day the app's view begins, chosen by the user: earlier bookings are neither shown nor summed up nor sorted
/// by Claude. They stay stored, because finding transfers, recurring payments and unusual amounts needs the history.</summary>
public sealed class StartDateService(IDbContextFactory<AppDbContext> dbFactory, CategoryService categories, TimeProvider time)
{
    public DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), time.LocalTimeZone).DateTime);

    public async Task<DateOnly?> GetAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.GetStartDateAsync(ct);
    }

    /// <param name="date">Null shows everything again.</param>
    public async Task SetAsync(DateOnly? date, CancellationToken ct = default)
    {
        if (date > Today) throw new ArgumentOutOfRangeException(nameof(date), "The start date lies in the future.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await db.GetStartDateAsync(ct) == date) return;
        var setting = await db.Settings.SingleOrDefaultAsync(s => s.Key == StartDate.Key, ct);
        if (date is not { } d) db.Settings.Remove(setting!);
        else if (setting is null) db.Settings.Add(new AppSetting { Key = StartDate.Key, Value = StartDate.Text(d) });
        else setting.Value = StartDate.Text(d);
        await db.SaveChangesAsync(ct);
        // Open pages load again.
        categories.NotifyChanged();
    }
}

/// <summary>Reading side of the start date, for queries.</summary>
public static class StartDate
{
    internal const string Key = "start-date";

    internal static string Text(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static async Task<DateOnly?> GetStartDateAsync(this AppDbContext db, CancellationToken ct = default)
    {
        var value = await db.Settings.AsNoTracking().Where(s => s.Key == Key).Select(s => s.Value).SingleOrDefaultAsync(ct);
        return DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;
    }

    /// <summary>Only the bookings from the start date on (all without one).</summary>
    public static IQueryable<Transaction> From(this IQueryable<Transaction> transactions, DateOnly? start) =>
        start is { } s ? transactions.Where(t => t.BookingDate >= s) : transactions;

    /// <summary>Whether the month has bookings to show: the start date lies in it or before.</summary>
    public static bool Covers(this DateOnly? start, DateOnly month) => start is not { } s || month >= new DateOnly(s.Year, s.Month, 1);

    /// <summary>Whether all of the month is shown: one the start date cuts into is no fair comparison.</summary>
    public static bool CoversAll(this DateOnly? start, DateOnly month) => start is not { } s || month >= s;
}
