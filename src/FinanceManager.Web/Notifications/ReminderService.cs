using System.Globalization;
using FinanceManager.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace FinanceManager.Web.Notifications;

/// <summary>Reminds of what needs the user: the bank consent running out, and a sync that keeps failing. Each reminder is
/// sent once (see <see cref="Notification.Key"/>); the sync worker checks after every run, also pushing again
/// what failed to go out before.</summary>
public sealed class ReminderService(IDbContextFactory<AppDbContext> dbFactory, NotificationService notifications, TimeProvider time)
{
    /// <summary>Days before the consent ends at which to remind; each stage once, only the latest one due.</summary>
    internal static readonly int[] ConsentStages = [14, 7, 3, 1];

    /// <summary>Failures for this long (about four sync attempts) are no passing hiccup.</summary>
    internal static readonly TimeSpan FailureGrace = TimeSpan.FromDays(1);

    private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("de-DE");

    public async Task CheckAsync(CancellationToken ct = default)
    {
        await notifications.RetryPendingAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var connection = await db.Connections.AsNoTracking()
            .Where(c => c.Status != ConnectionStatus.Pending && c.Status != ConnectionStatus.Failed)
            .OrderByDescending(c => c.Id)
            .FirstOrDefaultAsync(ct);
        if (connection is null) return;
        var now = time.GetUtcNow();

        if (connection.Status == ConnectionStatus.Expired)
        {
            await notifications.NotifyAsync($"consent-expired:{connection.Id}", "Kontozugriff abgelaufen",
                "Es werden keine Umsätze mehr abgerufen. Verbinde das Konto in den Einstellungen neu.", "/settings", ct);
            return;
        }
        if (connection.Status != ConnectionStatus.Active) return;

        if (connection.ValidUntil is { } validUntil && validUntil > now)
        {
            var left = validUntil - now;
            // The smallest stage already reached: a late first check does not send the earlier ones as well.
            var stage = ConsentStages.Where(days => left <= TimeSpan.FromDays(days)).DefaultIfEmpty().Min();
            if (stage > 0)
            {
                // Only the absolute date: a push sent again later (see NotificationService.RetryPendingAsync) stays true.
                var date = TimeZoneInfo.ConvertTime(validUntil, time.LocalTimeZone).ToString("dddd, d. MMMM", Culture);
                await notifications.NotifyAsync($"consent-expiring:{connection.Id}:{stage}", "Kontozugriff läuft ab",
                    $"Der Zugriff auf {connection.AspspName} endet am {date}. " +
                    "Erneuere die Verbindung in den Einstellungen.", "/settings", ct);
            }
        }

        if (connection.FailingSince is { } since && now - since >= FailureGrace)
        {
            var at = TimeZoneInfo.ConvertTime(since, time.LocalTimeZone).ToString("d. MMMM, HH:mm", Culture);
            await notifications.NotifyAsync($"sync-failing:{connection.Id}:{since.UtcTicks}", "Abruf schlägt fehl",
                $"Seit {at} Uhr konnten keine Umsätze abgerufen werden. {connection.LastSyncError}".Trim(), "/settings", ct);
        }
    }
}
