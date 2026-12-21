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
                var byName = all.ToDictionary(c => c.Name, c => c.Id);
                var infos = all.Select(c => new CategoryInfo(c.Name, c.Description)).ToList();
                var open = await Open(db).OrderByDescending(t => t.BookingDate).Take(options.Value.MaxPerRun).ToListAsync(ct);
                foreach (var batch in open.Chunk(Math.Max(1, options.Value.BatchSize)))
                {
                    if (infos.Count == 0) break;
                    IReadOnlyDictionary<int, string> answers;
                    try
                    {
                        answers = await classifier.ClassifyAsync(infos, batch.Select(Item).ToList(), ct);
                    }
                    catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        // The rest stays open for the next run.
                        log.LogWarning(e, "Categorising with Claude failed");
                        error = e.Message;
                        break;
                    }
                    foreach (var t in batch)
                    {
                        if (!answers.TryGetValue(t.Id, out var name)) continue;
                        if (name == ICategoryClassifier.Unclear)
                        {
                            t.CategorySource = CategorySource.Unclear;
                            unclear++;
                        }
                        else if (byName.TryGetValue(name, out var id))
                        {
                            t.CategoryId = id;
                            t.CategorySource = CategorySource.Ai;
                            byClaude++;
                        }
                        // A name that does not exist (renamed meanwhile): asked again next run.
                    }
                    await db.SaveChangesAsync(ct);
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

    private static IQueryable<Transaction> Open(AppDbContext db) =>
        db.Transactions.Where(t => t.CategorySource == CategorySource.None && t.TransferAccountId == null && t.Status == TransactionStatus.Booked);

    private static ClassificationItem Item(Transaction t) =>
        new(t.Id, t.Amount, t.CounterpartyName, t.RemittanceInformation, t.BankTransactionCode);
}
