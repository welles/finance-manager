using FinanceManager.Web.Data;
using FinanceManager.Web.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace FinanceManager.Web.Banking;

/// <summary>Runs the sync every <see cref="SyncOptions.Interval"/> after the last one, and right away when asked;
/// sorts new bookings, checks reminders and alerts and writes the monthly report at start and after every sync.</summary>
public sealed class SyncWorker(
    SyncService sync,
    SyncTrigger trigger,
    ReminderService reminders,
    AlertService alerts,
    ReportService reports,
    FinanceManager.Web.Services.Categorizer categorizer,
    IDbContextFactory<AppDbContext> dbFactory,
    IOptions<SyncOptions> options,
    TimeProvider time,
    ILogger<SyncWorker> log) : BackgroundService
{
    // Failed attempts leave LastSyncAt alone; without this a lasting error (daily limit) would retry at once.
    private DateTimeOffset _lastAttempt = DateTimeOffset.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            // Reminders first: they are quick, sorting the history with Claude may take minutes.
            await CheckRemindersAsync(stoppingToken);
            var syncRequested = await CategorizeAsync(stoppingToken);
            // After sorting: budget alerts need the categories of the new bookings.
            await CheckAlertsAsync(stoppingToken);
            // Also after sorting: the report sums up by category.
            await WriteReportAsync(stoppingToken);
            var delay = syncRequested ? TimeSpan.Zero : await TimeUntilDueAsync(stoppingToken);
            if (delay > TimeSpan.Zero)
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                var requested = trigger.WaitAsync(wait.Token).AsTask();
                await Task.WhenAny(Task.Delay(delay, time, wait.Token), requested);
                await wait.CancelAsync();
                stoppingToken.ThrowIfCancellationRequested();
            }
            _lastAttempt = time.GetUtcNow();
            try
            {
                await sync.SyncAsync(stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogError(e, "Sync crashed");
            }
        }
    }

    /// <summary>New bookings get their category (rules, then Claude); failures wait for the next run. A sync the user
    /// asks for meanwhile stops it (returns true: sync now), as does a time limit, so a long first run or a hanging
    /// request does not hold up the sync; what is left is sorted after it.</summary>
    private async Task<bool> CategorizeAsync(CancellationToken stoppingToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        limit.CancelAfter(CategorizeTimeLimit);
        var run = categorizer.RunAsync(limit.Token);
        var requested = trigger.WaitAsync(limit.Token).AsTask();
        var syncRequested = await Task.WhenAny(run, requested) == requested && requested.IsCompletedSuccessfully;
        // Stops the run after a request, or the wait for a request after the run.
        await limit.CancelAsync();
        try
        {
            await run;
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            if (syncRequested) log.LogInformation("Categorising paused for a requested sync");
            else log.LogWarning("Categorising took longer than {Limit}; the rest follows after the next sync", CategorizeTimeLimit);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogError(e, "Categorising failed");
        }
        try
        {
            await requested;
        }
        catch (OperationCanceledException)
        {
            // No request came.
        }
        // Also a request that came just as the run ended (taken from the channel before the wait was cancelled).
        return requested.IsCompletedSuccessfully;
    }

    private static readonly TimeSpan CategorizeTimeLimit = TimeSpan.FromMinutes(15);

    private async Task CheckAlertsAsync(CancellationToken ct)
    {
        try
        {
            await alerts.CheckAsync(ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogError(e, "Checking the alerts failed");
        }
    }

    private async Task WriteReportAsync(CancellationToken ct)
    {
        try
        {
            await reports.CheckAsync(ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogError(e, "Writing the monthly report failed");
        }
    }

    private async Task CheckRemindersAsync(CancellationToken ct)
    {
        try
        {
            await reminders.CheckAsync(ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogError(e, "Checking the reminders failed");
        }
    }

    private async Task<TimeSpan> TimeUntilDueAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var connection = await db.Connections.AsNoTracking()
            .Where(c => c.Status == ConnectionStatus.Active)
            .OrderByDescending(c => c.Id)
            .FirstOrDefaultAsync(ct);
        // Nothing connected: wait for the connection's request (or check again after an interval).
        if (connection is null) return options.Value.Interval;
        var last = connection.LastSyncAt > _lastAttempt ? connection.LastSyncAt.Value : _lastAttempt;
        return last == DateTimeOffset.MinValue ? TimeSpan.Zero : last + options.Value.Interval - time.GetUtcNow();
    }
}
