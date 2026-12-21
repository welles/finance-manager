using FinanceManager.Web.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace FinanceManager.Web.Services;

public sealed record CategorizeResult(int ByRule, int ByClaude, int Unclear, int Left, string? Error);

/// <summary>Sorts the new bookings: first by the user's rules, then the rest by Claude. Runs at start and after every
/// sync (see <see cref="Banking.SyncWorker"/>); transfers between own accounts and pending bookings are left out.</summary>
public sealed class Categorizer(
    IDbContextFactory<AppDbContext> dbFactory,
    ICategoryClassifier classifier,
    CategoryService categories,
    IOptions<ClaudeOptions> options,
    ILogger<Categorizer> log)
{
    private readonly SemaphoreSlim _lock = new(1, 1);

    public bool ClaudeConfigured => classifier.IsConfigured;

    public async Task<int> CountOpenAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await Open(db).CountAsync(ct);
    }

    public async Task<CategorizeResult> RunAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var byRule = await CategoryService.ApplyRulesAsync(db, ct);
            int byClaude = 0, unclear = 0;
            string? error = null;
            if (classifier.IsConfigured)
            {
                var all = await db.Categories.AsNoTracking().OrderBy(c => c.SortOrder).ToListAsync(ct);
                var infos = all.Select(c => new CategoryInfo(c.Name, c.Description)).ToList();
                // Read only: a request takes seconds, and the user may choose a category for one of these meanwhile.
                var open = await Open(db).AsNoTracking().OrderByDescending(t => t.BookingDate).Take(options.Value.MaxPerRun)
                    .Select(t => new ClassificationItem(t.Id, t.AmountMinor / 100m, t.CounterpartyName, t.RemittanceInformation, t.BankTransactionCode))
                    .ToListAsync(ct);
                var batches = new Stack<ClassificationItem[]>(open.Chunk(Math.Max(1, options.Value.BatchSize)).Reverse());
                while (infos.Count > 0 && batches.TryPop(out var batch))
                {
                    IReadOnlyDictionary<int, string> answers;
                    try
                    {
                        answers = await classifier.ClassifyAsync(infos, batch, ct);
                    }
                    catch (Exception e) when (IsAboutTheContent(e))
                    {
                        // A refusal, a cut-off or unreadable answer: the same batch would fail every run and hold up
                        // everything behind it. Halves are tried again; a single booking that still fails is unclear.
                        log.LogWarning(e, "Claude could not sort a batch of {Count} bookings", batch.Length);
                        if (batch.Length > 1)
                        {
                            batches.Push(batch[(batch.Length / 2)..]);
                            batches.Push(batch[..(batch.Length / 2)]);
                            continue;
                        }
                        answers = new Dictionary<int, string> { [batch[0].Id] = ICategoryClassifier.Unclear };
                    }
                    catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        // Network, API key, overload: the rest stays open for the next run.
                        log.LogWarning(e, "Categorising with Claude failed");
                        error = e.Message;
                        break;
                    }
                    // Categories as they are now: one may have been renamed or deleted during the request.
                    var byName = await db.Categories.AsNoTracking().ToDictionaryAsync(c => c.Name, c => c.Id, ct);
                    foreach (var (id, name) in answers)
                    {
                        // Written only where the booking is still open: not chosen by the user, no transfer meanwhile.
                        var still = db.Transactions.Where(t => t.Id == id && t.CategorySource == CategorySource.None && t.TransferAccountId == null);
                        if (name == ICategoryClassifier.Unclear)
                            unclear += await still.ExecuteUpdateAsync(s => s.SetProperty(t => t.CategorySource, CategorySource.Unclear), ct);
                        else if (byName.TryGetValue(name, out var category))
                        {
                            try
                            {
                                byClaude += await still.ExecuteUpdateAsync(
                                    s => s.SetProperty(t => t.CategoryId, category).SetProperty(t => t.CategorySource, CategorySource.Ai), ct);
                            }
                            catch (Microsoft.Data.Sqlite.SqliteException e) when (e.SqliteErrorCode == 19)
                            {
                                // The category was deleted this very moment: the booking stays open.
                            }
                        }
                        // A name that no longer exists: asked again next run.
                    }
                }
            }
            var left = await Open(db).CountAsync(ct);
            if (byRule + byClaude + unclear > 0)
            {
                log.LogInformation("Categorised {Rule} by rule, {Claude} by Claude, {Unclear} unclear, {Left} open", byRule, byClaude, unclear, left);
                categories.NotifyChanged();
            }
            return new CategorizeResult(byRule, byClaude, unclear, left, error);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>The request went through, but Claude's answer for this batch is no use (see
    /// <see cref="ClaudeCategoryClassifier"/>); anything else is a problem of the connection or the account.</summary>
    private static bool IsAboutTheContent(Exception e) =>
        e is InvalidOperationException or System.Text.Json.JsonException or KeyNotFoundException;

    private static IQueryable<Transaction> Open(AppDbContext db) =>
        db.Transactions.Where(t => t.CategorySource == CategorySource.None && t.TransferAccountId == null && t.Status == TransactionStatus.Booked);
}
