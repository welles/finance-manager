using FinanceManager.Web.Data;
using FinanceManager.Web.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace FinanceManager.Web.Banking;

/// <summary>Runs the sync every <see cref="SyncOptions.Interval"/> after the last one, and right away when asked;
/// names and sorts new bookings, checks reminders and alerts and writes the monthly report at start and after every sync.</summary>
public sealed class SyncWorker(
    SyncService sync,
    SyncTrigger trigger,
    ReminderService reminders,
    AlertService alerts,
    ReportService reports,
    FinanceManager.Web.Services.Namer namer,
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
            var syncRequested = await RunInterruptibleAsync("Naming", namer.RunAsync, CategorizeTimeLimit, stoppingToken);
            if (!syncRequested) syncRequested = await CategorizeAsync(stoppingToken);
            // After sorting: budget alerts need the categories of the new bookings.
            await CheckAlertsAsync(stoppingToken);
            // Also after sorting: the report sums up by category. Not while a requested sync waits.
            if (!syncRequested) syncRequested = await WriteReportAsync(stoppingToken);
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

    /// <summary>New bookings get their category (rules, then Claude); failures wait for the next run. Returns true when
    /// a sync was asked for meanwhile.</summary>
    private Task<bool> CategorizeAsync(CancellationToken stoppingToken) =>
        RunInterruptibleAsync("Categorising", ct => categorizer.RunAsync(ct), CategorizeTimeLimit, stoppingToken);

    /// <summary>The report on the past month, when due (a request to Claude).</summary>
    private Task<bool> WriteReportAsync(CancellationToken stoppingToken) =>
        RunInterruptibleAsync("Writing the monthly report", reports.CheckAsync, ReportTimeLimit, stoppingToken);

    /// <summary>Runs work that may wait long for Claude. A sync the user asks for meanwhile stops it (returns true: sync
    /// now), as does a time limit, so a long first run or a hanging request does not hold up the sync; what is left
    /// follows after it.</summary>
    private async Task<bool> RunInterruptibleAsync(string what, Func<CancellationToken, Task> work, TimeSpan timeLimit,
        CancellationToken stoppingToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        limit.CancelAfter(timeLimit);
        var run = work(limit.Token);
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
            if (syncRequested) log.LogInformation("{What} paused for a requested sync", what);
            else log.LogWarning("{What} took longer than {Limit}; the rest follows after the next sync", what, timeLimit);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogError(e, "{What} failed", what);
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
    private static readonly TimeSpan ReportTimeLimit = TimeSpan.FromMinutes(5);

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
