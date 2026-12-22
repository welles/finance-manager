using System.Globalization;
using FinanceManager.Web.Components.Shared;
using FinanceManager.Web.Data;
using FinanceManager.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace FinanceManager.Web.Notifications;

/// <summary>Writes the report on the past month once its bookings are in: from the <see cref="ReportDay"/>th on, after
/// a sync on that day or later (bookings of the last days of a month are often booked a day or two later). Only the
/// month just past; older months on request from the reports page. With a push unless switched off
/// (<see cref="AlertKind.MonthlyReport"/>).</summary>
public sealed class ReportService(
    IDbContextFactory<AppDbContext> dbFactory,
    ReportQueries queries,
    IReportWriter writer,
    ICategoryClassifier classifier,
    NotificationService notifications,
    TimeProvider time,
    ILogger<ReportService> log)
{
    internal const int ReportDay = 3;

    /// <summary>Claude keeps failing until this day: the report comes with the figures alone.</summary>
    internal const int GiveUpDay = 7;

    private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("de-DE");
    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>Raised when a report was written or rewritten.</summary>
    public event Action? Changed;

    public DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), time.LocalTimeZone).DateTime);

    /// <summary>The latest month that is over.</summary>
    public DateOnly LastMonth => new DateOnly(Today.Year, Today.Month, 1).AddMonths(-1);

    public async Task CheckAsync(CancellationToken ct = default)
    {
        var today = Today;
        if (today.Day < ReportDay) return;
        var month = LastMonth;
        var end = month.AddMonths(1);
        var key = $"report:{month:yyyy-MM}";
        await using var db = await dbFactory.CreateDbContextAsync(ct);

        // The month's bookings are in once a sync ran on the report day or later.
        var reportDay = new DateOnly(today.Year, today.Month, ReportDay).ToDateTime(TimeOnly.MinValue);
        var due = new DateTimeOffset(reportDay, time.LocalTimeZone.GetUtcOffset(reportDay));
        var report = await db.Reports.AsNoTracking().SingleOrDefaultAsync(r => r.Month == month, ct);
        // Written by hand before the month's last bookings were in: written again with them.
        if (report is null || report.CreatedAt < due)
        {
            var synced = await db.Connections.AsNoTracking().Where(c => c.Status == ConnectionStatus.Active)
                .AnyAsync(c => c.LastSyncAt >= due, ct);
            if (!synced) return;
            if (!await db.Transactions.AnyAsync(t => t.TransferAccountId == null && t.BookingDate >= month && t.BookingDate < end, ct)) return;
            // Sorting the bookings may have stopped for a sync; the figures by category wait for it, but not forever.
            if (classifier.IsConfigured && today.Day < GiveUpDay && await db.Transactions.AnyAsync(t => t.CategorySource == CategorySource.None
                    && t.TransferAccountId == null && t.Status == TransactionStatus.Booked && t.BookingDate >= month && t.BookingDate < end, ct))
                return;
            report = await WriteAsync(month, allowWithoutText: today.Day >= GiveUpDay, ct);
            if (report is null) return;
        }

        // By the message rather than the report: a push that did not go out (stopped, failed) goes out on the next run.
        if (await db.Notifications.AnyAsync(n => n.Key == key, ct)) return;
        if (!(await AlertSettings.GetAsync(db, ct)).Contains(AlertKind.MonthlyReport)) return;
        var facts = await queries.GetFactsAsync(month, ct);
        var body = report.Headline ?? $"Einnahmen {Format.Money(facts.Current.Income)}, Ausgaben {Format.Money(-facts.Current.Expenses)}.";
        await notifications.NotifyAsync(key, $"Monatsbericht {month.ToString("MMMM", Culture)}", body, Url(month), ct);
    }

    public static string Url(DateOnly month) => $"/reports/{month:yyyy-MM}";

    /// <summary>Months that are over and have bookings, newest first: what a report can be written for.</summary>
    public async Task<List<DateOnly>> GetMonthsAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var first = await db.Transactions.Where(t => t.TransferAccountId == null).MinAsync(t => (DateOnly?)t.BookingDate, ct);
        if (first is not { } f) return [];
        var months = new List<DateOnly>();
        for (var m = LastMonth; m >= new DateOnly(f.Year, f.Month, 1); m = m.AddMonths(-1)) months.Add(m);
        return months;
    }

    public async Task<MonthlyReport?> GetAsync(DateOnly month, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Reports.AsNoTracking().SingleOrDefaultAsync(r => r.Month == month, ct);
    }

    /// <summary>Writes the report for a month that is over (again, if there is one), without a push. Null when Claude
    /// failed; the error is logged.</summary>
    public Task<MonthlyReport?> RewriteAsync(DateOnly month, CancellationToken ct = default)
    {
        month = new DateOnly(month.Year, month.Month, 1);
        if (month > LastMonth) throw new ArgumentOutOfRangeException(nameof(month), "The month is not over yet.");
        return WriteAsync(month, allowWithoutText: !writer.IsConfigured, ct);
    }

    private async Task<MonthlyReport?> WriteAsync(DateOnly month, bool allowWithoutText, CancellationToken ct)
    {
        // The worker and the page may write the same month at once.
        await _lock.WaitAsync(ct);
        try
        {
            ReportText? text = null;
            if (writer.IsConfigured)
            {
                try
                {
                    text = await writer.WriteAsync(await queries.GetFactsAsync(month, ct), ct);
                }
                catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    log.LogError(e, "Writing the report for {Month:yyyy-MM} failed", month);
                    if (!allowWithoutText) return null;
                }
            }

            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var report = await db.Reports.SingleOrDefaultAsync(r => r.Month == month, ct);
            if (report is null)
            {
                report = new MonthlyReport { Month = month };
                db.Reports.Add(report);
            }
            report.CreatedAt = time.GetUtcNow();
            // Without a new text (Claude failed or is not set up) the text there is stays; the figures are worked out when shown.
            if (text is not null)
            {
                report.Headline = text.Headline;
                report.Summary = string.Join("\n\n", text.Paragraphs);
            }
            await db.SaveChangesAsync(ct);
            Changed?.Invoke();
            return report;
        }
        finally
        {
            _lock.Release();
        }
    }
}
