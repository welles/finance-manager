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
        return await Open(db, await db.GetStartDateAsync(ct)).CountAsync(ct);
    }

    /// <param name="wait">False: return at once (with an error) when a run is going on, instead of waiting for it.</param>
    public async Task<CategorizeResult> RunAsync(CancellationToken ct = default, bool wait = true)
    {
        if (!wait && !await _lock.WaitAsync(0, ct)) return new CategorizeResult(0, 0, 0, await CountOpenAsync(ct), RunningError);
        if (wait) await _lock.WaitAsync(ct);
        int byRule = 0, byClaude = 0, unclear = 0;
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var start = await db.GetStartDateAsync(ct);
            byRule = await CategoryService.ApplyRulesAsync(db, ct);
            string? error = null;
            if (classifier.IsConfigured)
            {
                var all = await db.Categories.AsNoTracking().OrderBy(c => c.SortOrder).ToListAsync(ct);
                var infos = all.Select(c => new CategoryInfo(c.Name, c.Description)).ToList();
                // Read only: a request takes seconds, and the user may choose a category for one of these meanwhile.
                var open = await Open(db, start).AsNoTracking().OrderByDescending(t => t.BookingDate).Take(options.Value.MaxPerRun)
                    .Select(t => new ClassificationItem(t.Id, t.AmountMinor / 100m, t.CounterpartyName, t.RemittanceInformation, t.BankTransactionCode))
                    .ToListAsync(ct);
                var batches = new Stack<ClassificationItem[]>(open.Chunk(Math.Max(1, options.Value.BatchSize)).Reverse());
                var retried = new HashSet<int>();
                var failed = new List<int>();
                // Whether the setup works is judged per run: several single bookings failing without one usable answer
                // in this run is a setup error. That this model answered in an earlier run only lets a few isolated
                // failures (a small run after a sync) count as the bookings' problem.
                var answered = false;
                var answeredBefore = await db.Settings.AnyAsync(s => s.Key == AnsweredKey && s.Value == options.Value.Model, ct);
                while (infos.Count > 0 && batches.TryPop(out var batch))
                {
                    Dictionary<int, CategoryAnswer> answers;
                    try
                    {
                        answers = new(await classifier.ClassifyAsync(infos, batch, ct));
                        answered = true;
                    }
                    catch (ClassifierAnswerException e)
                    {
                        // A refusal, a cut-off or unreadable answer: the same batch would fail every run and hold up
                        // everything behind it. Halves are tried again; single bookings that still fail are unclear,
                        // unless nothing works at all (see below).
                        log.LogWarning(e, "Claude could not sort a batch of {Count} bookings", batch.Length);
                        if (batch.Length > 1)
                        {
                            batches.Push(batch[(batch.Length / 2)..]);
                            batches.Push(batch[..(batch.Length / 2)]);
                        }
                        else
                        {
                            failed.Add(batch[0].Id);
                            // Not one usable answer yet: the setup is wrong (model, limits), not these bookings.
                            if (!answered && failed.Count >= MaxFailuresWithoutAnswer)
                            {
                                error = "Claude gibt keine verwertbaren Antworten: " + e.Message;
                                break;
                            }
                        }
                        continue;
                    }
                    catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        // Network, API key, overload: the rest stays open for the next run.
                        log.LogWarning(e, "Categorising with Claude failed");
                        error = e.Message;
                        break;
                    }
                    // Left out of the answer: asked once more in this run, then unclear (else asked at every sync).
                    var again = batch.Where(i => !answers.ContainsKey(i.Id) && retried.Add(i.Id)).ToArray();
                    if (again.Length > 0) batches.Push(again);
                    foreach (var i in batch.Where(i => !answers.ContainsKey(i.Id) && !again.Contains(i))) answers[i.Id] = ICategoryClassifier.Unclear;

                    // Categories as they are now: one may have been renamed or deleted during the request.
                    var byName = await db.Categories.AsNoTracking().ToDictionaryAsync(c => c.Name, c => c.Id, ct);
                    foreach (var (id, (name, sure)) in answers)
                    {
                        var source = sure ? CategorySource.Ai : CategorySource.Guess;
                        if (name == ICategoryClassifier.Unclear) unclear += await MarkUnclearAsync(db, id, ct);
                        else if (byName.TryGetValue(name, out var category))
                        {
                            try
                            {
                                byClaude += await Still(db, id).ExecuteUpdateAsync(
                                    s => s.SetProperty(t => t.CategoryId, category).SetProperty(t => t.CategorySource, source), ct);
                            }
                            catch (Microsoft.Data.Sqlite.SqliteException e) when (e.SqliteErrorCode == 19)
                            {
                                // The category was deleted this very moment: the booking stays open.
                            }
                        }
                        // A name that no longer exists: asked again next run.
                    }
                }
                if (answered || (answeredBefore && error is null && failed.Count < MaxFailuresWithoutAnswer))
                {
                    foreach (var id in failed) unclear += await MarkUnclearAsync(db, id, ct);
                    if (answered && !answeredBefore)
                    {
                        await db.Settings.Where(s => s.Key == AnsweredKey).ExecuteDeleteAsync(ct);
                        db.Settings.Add(new AppSetting { Key = AnsweredKey, Value = options.Value.Model });
                        await db.SaveChangesAsync(ct);
                    }
                }
                else if (failed.Count > 0)
                {
                    error ??= "Claude gibt keine verwertbaren Antworten.";
                }
            }
            var left = await Open(db, start).CountAsync(ct);
            log.LogInformation("Categorised {Rule} by rule, {Claude} by Claude, {Unclear} unclear, {Left} open", byRule, byClaude, unclear, left);
            return new CategorizeResult(byRule, byClaude, unclear, left, error);
        }
        finally
        {
            _lock.Release();
            // Also after a run cut off part way (time limit, a sync asked for): what was written shows at once.
            if (byRule + byClaude + unclear > 0) categories.NotifyChanged();
        }
    }

    /// <summary>Single bookings Claude could not answer before the run counts as failing for its setup.</summary>
    private const int MaxFailuresWithoutAnswer = 3;

    public const string RunningError = "Die Zuordnung läuft gerade schon; neue Buchungen folgen danach.";

    /// <summary>Setting: the model that gave usable answers before.</summary>
    internal const string AnsweredKey = "claude-answered-model";

    /// <summary>Written only where the booking is still open: not chosen by the user, no transfer meanwhile.</summary>
    private static IQueryable<Transaction> Still(AppDbContext db, int id) =>
        db.Transactions.Where(t => t.Id == id && t.CategorySource == CategorySource.None && t.TransferAccountId == null);

    private static Task<int> MarkUnclearAsync(AppDbContext db, int id, CancellationToken ct) =>
        Still(db, id).ExecuteUpdateAsync(s => s.SetProperty(t => t.CategorySource, CategorySource.Unclear), ct);

    /// <summary>Not before the start date: nobody sees those, so Claude is not paid to sort them.</summary>
    private static IQueryable<Transaction> Open(AppDbContext db, DateOnly? start) =>
        db.Transactions.From(start).Where(t => t.CategorySource == CategorySource.None && t.TransferAccountId == null && t.Status == TransactionStatus.Booked);
}
