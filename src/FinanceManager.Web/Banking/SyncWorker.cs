using FinanceManager.Web.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace FinanceManager.Web.Banking;

/// <summary>Runs the sync every <see cref="SyncOptions.Interval"/> after the last one, and right away when asked.</summary>
public sealed class SyncWorker(
    SyncService sync,
    SyncTrigger trigger,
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
            var delay = await TimeUntilDueAsync(stoppingToken);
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
