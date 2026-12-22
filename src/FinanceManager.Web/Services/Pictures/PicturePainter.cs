using System.Globalization;
using FinanceManager.Web.Banking;
using FinanceManager.Web.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace FinanceManager.Web.Services.Pictures;

/// <summary>Has Claude draw what is missing, one after the other: first what the user wants drawn anew, then categories,
/// companies and motifs, those with the most bookings first. At most <see cref="ClaudeOptions.PicturesPerDay"/> a day. A
/// drawing that fails waits longer each time and after <see cref="MaxAttempts"/> is left alone for <see cref="GiveUpFor"/>.</summary>
public sealed class PicturePainter(IDbContextFactory<AppDbContext> dbFactory, IPictureModel model, PictureService pictures,
    IOptions<ClaudeOptions> options, TimeProvider time, ILogger<PicturePainter> log)
{
    public const int MaxAttempts = 4;

    /// <summary>After a failed drawing, doubled each time; also the pause when Claude cannot be reached.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromHours(1);

    /// <summary>Then another try: the model or the prompt may be a better one.</summary>
    public static readonly TimeSpan GiveUpFor = TimeSpan.FromDays(30);

    /// <summary>Known motifs Claude is told, the most recent ones.</summary>
    private const int MaxKnown = 300;
    private const int MaxMotif = 60;

    /// <summary>Purposes without a usable answer before the setup, not the purposes, is taken to be the problem.</summary>
    private const int MaxFailures = 3;

    /// <summary>The day (UTC) and its drawings: a restart must not start the count anew.</summary>
    internal const string DrawnKey = "pictures-drawn";

    private readonly SemaphoreSlim _lock = new(1, 1);
    private DateTimeOffset _pausedUntil = DateTimeOffset.MinValue;

    /// <summary>Requests for motifs are not among the drawings of the day: when none is answered they wait, twice as long each time.</summary>
    private DateTimeOffset _motifsPausedUntil = DateTimeOffset.MinValue;
    private int _motifFailures;

    private sealed record Wanted(PictureKind Kind, string Name, string? Hint);

    /// <summary>Returns how many were drawn.</summary>
    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (!model.IsConfigured || options.Value.PicturesPerDay <= 0 || time.GetUtcNow() < _pausedUntil) return 0;
            try
            {
                if (time.GetUtcNow() >= _motifsPausedUntil) await FindMotifsAsync(ct);
                var drawn = 0;
                var tried = new HashSet<(PictureKind, string)>();
                // Looked up anew after each drawing, which takes a while: what the user asks for meanwhile goes first.
                while (await NextAsync(tried, ct) is var (wanted, again) && await CountAsync(1, ct))
                {
                    tried.Add((wanted.Kind, PictureService.Subject(wanted.Name)));
                    if (await DrawAsync(wanted, again, ct)) drawn++;
                }
                return drawn;
            }
            catch (Exception e) when ((e is not OperationCanceledException || !ct.IsCancellationRequested) && e is not DbUpdateException && e is not Microsoft.Data.Sqlite.SqliteException)
            {
                // Network, API key, overload, a timeout (also an OperationCanceledException): nobody's drawing failed.
                log.LogWarning(e, "Claude could not be asked for pictograms, next try in {Pause}", RetryAfter);
                _pausedUntil = time.GetUtcNow() + RetryAfter;
                return 0;
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<bool> DrawAsync(Wanted wanted, bool again, CancellationToken ct)
    {
        string? svg = null;
        try
        {
            svg = IconSvg.Sanitize(await model.DrawAsync(new DrawingRequest(wanted.Kind, wanted.Name, wanted.Hint, again), ct));
            if (svg is null) log.LogWarning("The pictogram for a {Kind} was no usable SVG", wanted.Kind);
        }
        catch (ClassifierAnswerException e)
        {
            log.LogWarning(e, "Claude gave no pictogram for a {Kind}", wanted.Kind);
        }
        catch
        {
            await CountAsync(-1, CancellationToken.None); // nothing drawn, nothing paid
            throw;
        }
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var subject = PictureService.Subject(wanted.Name);
        var picture = await db.Pictures.SingleOrDefaultAsync(p => p.Kind == wanted.Kind && p.Subject == subject, ct);
        if (picture is null) db.Pictures.Add(picture = new Picture { Kind = wanted.Kind, Subject = subject });
        picture.TriedAt = time.GetUtcNow();
        if (svg is null) picture.Attempts++;
        else (picture.Svg, picture.Version, picture.Redraw, picture.Attempts) = (svg, picture.Version + 1, false, 0);
        // Given up: the present one stays.
        if (picture.Attempts >= MaxAttempts) picture.Redraw = false;
        await db.SaveChangesAsync(ct);
        await pictures.ReloadAsync(ct);
        return svg is not null;
    }

    private async Task<(Wanted Wanted, bool Again)?> NextAsync(HashSet<(PictureKind, string)> tried, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var wanted = await WantedAsync(db, ct);
        var known = await db.Pictures.AsNoTracking()
            .Select(p => new { p.Kind, p.Subject, HasSvg = p.Svg != null, p.Redraw, p.Attempts, p.TriedAt }).ToDictionaryAsync(p => (p.Kind, p.Subject), ct);
        var now = time.GetUtcNow();
        // First what the user asked for, also when no booking shows it any more.
        var redraw = known.Values.Where(p => p.Redraw && !tried.Contains((p.Kind, p.Subject)) && !Waits(p.Attempts, p.TriedAt)).OrderBy(p => p.TriedAt).FirstOrDefault();
        if (redraw is not null)
            return (wanted.FirstOrDefault(w => w.Kind == redraw.Kind && PictureService.Subject(w.Name) == redraw.Subject) ?? new Wanted(redraw.Kind, redraw.Subject, null), true);
        foreach (var w in wanted)
        {
            var key = (w.Kind, PictureService.Subject(w.Name));
            if (tried.Contains(key)) continue;
            if (!known.TryGetValue(key, out var picture) || (!picture.HasSvg && !Waits(picture.Attempts, picture.TriedAt))) return (w, false);
        }
        return null;

        bool Waits(int attempts, DateTimeOffset? triedAt) => attempts > 0
            && now - triedAt < (attempts >= MaxAttempts ? GiveUpFor : RetryAfter * Math.Pow(2, attempts - 1));
    }

    private static async Task<List<Wanted>> WantedAsync(AppDbContext db, CancellationToken ct)
    {
        var wanted = (await db.Categories.AsNoTracking().OrderBy(c => c.SortOrder).ThenBy(c => c.Name).ToListAsync(ct))
            .Select(c => new Wanted(PictureKind.Category, c.Name, c.Description)).ToList();
        var bookings = await Bookings(db, await db.GetStartDateAsync(ct))
            .GroupBy(t => new { t.Counterparty!.Name, IsPerson = t.Counterparty != null && t.Counterparty.IsPerson, Category = t.Category!.Name, t.DisplayPurpose })
            .Select(g => new { g.Key.Name, g.Key.IsPerson, g.Key.Category, g.Key.DisplayPurpose, Count = g.Count() }).ToListAsync(ct);
        wanted.AddRange(bookings.Where(b => b.Name is not null && !b.IsPerson).GroupBy(b => b.Name).OrderByDescending(g => g.Sum(b => b.Count)).ThenBy(g => g.Key)
            .Select(g => new Wanted(PictureKind.Counterparty, g.Key,
                g.Where(b => b.Category is not null).GroupBy(b => b.Category).OrderByDescending(c => c.Sum(b => b.Count)).FirstOrDefault()?.Key)));
        var motifs = await db.PurposeMotifs.AsNoTracking().Where(m => m.Motif != "").ToDictionaryAsync(m => (m.Purpose, m.Counterparty), m => m.Motif, ct);
        wanted.AddRange(bookings.Where(b => b.DisplayPurpose is not null)
            .Select(b => (Motif: motifs.GetValueOrDefault((PictureService.Subject(b.DisplayPurpose!), PictureService.Subject(b.Name ?? ""))), b.Count))
            .Where(b => b.Motif is not null).GroupBy(b => PictureService.Subject(b.Motif!)).OrderByDescending(g => g.Sum(b => b.Count)).ThenBy(g => g.Key)
            .Select(g => new Wanted(PictureKind.Motif, g.First().Motif!, null)));
        return wanted;
    }

    private static IQueryable<Transaction> Bookings(AppDbContext db, DateOnly? start) =>
        db.Transactions.From(start).AsNoTracking().Where(t => t.TransferAccountId == null && t.Status == TransactionStatus.Booked);

    /// <summary>Asks once for each purpose at a counterparty.</summary>
    private async Task FindMotifsAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var asked = (await db.PurposeMotifs.AsNoTracking().Select(m => new { m.Purpose, m.Counterparty }).ToListAsync(ct))
            .Select(m => (m.Purpose, m.Counterparty)).ToHashSet();
        var open = (await Bookings(db, await db.GetStartDateAsync(ct)).Where(t => t.DisplayPurpose != null)
                .OrderByDescending(t => t.BookingDate)
                .Select(t => new { t.DisplayPurpose, t.Counterparty!.Name, IsPerson = t.Counterparty != null && t.Counterparty.IsPerson }).ToListAsync(ct))
            .DistinctBy(t => (PictureService.Subject(t.DisplayPurpose!), PictureService.Subject(t.Name ?? "")))
            .Where(t => !asked.Contains((PictureService.Subject(t.DisplayPurpose!), PictureService.Subject(t.Name ?? ""))))
            .Take(options.Value.MaxPerRun).Select((t, i) => new MotifItem(i, t.DisplayPurpose!, t.Name, t.IsPerson)).ToList();
        if (open.Count == 0) return;
        // After a run without an answer others go first: the ones that failed must not hold up the rest for good.
        var skip = _motifFailures * MaxFailures % open.Count;
        open = [.. open.Skip(skip), .. open.Take(skip)];
        var batches = new Stack<MotifItem[]>(open.Chunk(Math.Max(1, options.Value.BatchSize)).Reverse());
        var failed = new List<MotifItem>();
        var answered = false;
        while (batches.TryPop(out var batch))
        {
            var known = (await db.PurposeMotifs.AsNoTracking().Where(m => m.Motif != "").GroupBy(m => m.Motif).OrderByDescending(g => g.Max(m => m.Id))
                .Take(MaxKnown).Select(g => g.Key).ToListAsync(ct)).Order(StringComparer.Ordinal).ToList();
            try
            {
                var motifs = await model.FindMotifsAsync(known, batch, ct);
                var missing = batch.Where(i => !motifs.ContainsKey(i.Id)).ToArray();
                if (missing.Length == batch.Length) throw new ClassifierAnswerException("Claude's answer is about none of the purposes.");
                answered = true;
                _motifFailures = 0;
                await StoreAsync(db, batch.Except(missing), motifs, ct);
                if (missing.Length > 0) batches.Push(missing); // left out: asked once more
            }
            catch (ClassifierAnswerException e)
            {
                // Tried again in halves; a single purpose that fails shows the counterparty's picture.
                log.LogWarning(e, "Claude gave no motifs for {Count} purposes", batch.Length);
                if (batch.Length > 1)
                {
                    batches.Push(batch[(batch.Length / 2)..]);
                    batches.Push(batch[..(batch.Length / 2)]);
                }
                else
                {
                    failed.Add(batch[0]);
                    if (!answered && failed.Count >= MaxFailures) break;
                }
            }
        }
        if (!answered)
        {
            // Perhaps only a bad moment: they stay open. Settled as "no motif" only when others got their answer.
            var pause = RetryAfter * Math.Min(24, Math.Pow(2, _motifFailures++));
            _motifsPausedUntil = time.GetUtcNow() + pause;
            log.LogWarning("Claude answers for no motif, next try in {Pause}", pause);
            return;
        }
        await StoreAsync(db, failed, new Dictionary<int, string>(), ct);
        await pictures.ReloadAsync(ct);
    }

    private static async Task StoreAsync(AppDbContext db, IEnumerable<MotifItem> items, IReadOnlyDictionary<int, string> motifs, CancellationToken ct)
    {
        db.PurposeMotifs.AddRange(items.Select(i => new PurposeMotif
        {
            Purpose = PictureService.Subject(i.Purpose), Counterparty = PictureService.Subject(i.Counterparty ?? ""),
            Motif = NameService.Cut(motifs.GetValueOrDefault(i.Id), MaxMotif) ?? "",
        }));
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Counts a drawing of today (or takes it back); false when there may be no more.</summary>
    private async Task<bool> CountAsync(int change, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var setting = await db.Settings.SingleOrDefaultAsync(s => s.Key == DrawnKey, ct);
        var today = time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var count = setting?.Value.Split(' ') is [var day, var n] && day == today ? int.Parse(n, CultureInfo.InvariantCulture) : 0;
        if (change > 0 && count >= options.Value.PicturesPerDay) return false;
        if (setting is null) db.Settings.Add(setting = new AppSetting { Key = DrawnKey, Value = "" });
        setting.Value = $"{today} {Math.Max(0, count + change).ToString(CultureInfo.InvariantCulture)}";
        await db.SaveChangesAsync(ct);
        return true;
    }
}

/// <summary>Runs the painter beside the sync, which must not wait for it: soon after something changed, and every few
/// minutes for what failed or waits for a new day.</summary>
public sealed class PictureWorker(PicturePainter painter, PictureService pictures, CategoryService categories, SyncService sync,
    ILogger<PictureWorker> log) : BackgroundService
{
    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Off together with the sync: background work, not for tests and single runs.
        if (!pictures.CanDraw) return;
        using var wake = new SemaphoreSlim(0, 1);
        void Wake()
        {
            try { wake.Release(); }
            catch (SemaphoreFullException) { /* awake already */ }
        }
        categories.Changed += Wake;
        sync.Completed += Wake;
        pictures.RedrawRequested += Wake;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); // naming comes first
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await painter.RunAsync(stoppingToken);
                }
                catch (Exception e) when (e is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    log.LogError(e, "Drawing pictograms failed");
                }
                await wake.WaitAsync(Idle, stoppingToken);
                await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken); // a burst of changes
            }
        }
        finally
        {
            categories.Changed -= Wake;
            sync.Completed -= Wake;
            pictures.RedrawRequested -= Wake;
        }
    }
}
