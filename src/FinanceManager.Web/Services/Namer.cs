using FinanceManager.Web.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace FinanceManager.Web.Services;

/// <summary>Gives new bookings readable names after every sync: known spellings at once, the rest by Claude; then the
/// recurring payments. Bookings before the start date and transfers between own accounts are left out, pending ones only
/// get names already known (the next sync replaces them).</summary>
public sealed class Namer(
    IDbContextFactory<AppDbContext> dbFactory,
    INamingModel model,
    NameService names,
    RecurringPayments recurring,
    CategoryService categories,
    IOptions<ClaudeOptions> options,
    ILogger<Namer> log)
{
    /// <summary>Known counterparties Claude is told, the latest ones: enough for a household, bounded for the cost.</summary>
    private const int MaxKnown = 500;

    /// <summary>Single bookings without a usable answer before the setup, not the bookings, is taken to be the problem.</summary>
    private const int MaxFailures = 3;

    private readonly SemaphoreSlim _lock = new(1, 1);

    public async Task RunAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        var changed = 0;
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var start = await db.GetStartDateAsync(ct);
            // Together with the correction of a name: it may remove the counterparty about to be set.
            await names.WriteLock.WaitAsync(ct);
            try
            {
                changed += await ApplyKnownAsync(db, start, ct);
            }
            finally
            {
                names.WriteLock.Release();
            }
            if (model.IsConfigured) await NameBookingsAsync(db, start, n => changed += n, ct);
            changed += await NameSubscriptionsAsync(db, ct);
            // Names a changed bank text or a better answer left behind: Claude must not be told them any more.
            await names.WriteLock.WaitAsync(ct);
            try
            {
                await NameService.RemoveUnusedAsync(db, ct);
            }
            finally
            {
                names.WriteLock.Release();
            }
        }
        finally
        {
            _lock.Release();
            // Also after a run cut off part way: what was written shows at once.
            if (changed > 0) categories.NotifyChanged();
        }
    }

    private static async Task<int> ApplyKnownAsync(AppDbContext db, DateOnly? start, CancellationToken ct)
    {
        var aliases = await db.CounterpartyAliases.AsNoTracking().Where(a => a.CounterpartyId != null)
            .ToDictionaryAsync(a => a.Key, a => a.CounterpartyId, ct);
        if (aliases.Count == 0) return 0;
        var open = await db.Transactions.From(start).AsNoTracking()
            .Where(t => (t.CounterpartyId == null || t.NamingUnsure) && t.TransferAccountId == null && !t.NameByUser) // a guess gives way
            .Select(t => new { t.Id, t.CounterpartyName, t.CounterpartyIban }).ToListAsync(ct);
        var changed = 0;
        foreach (var group in open.Select(t => (t.Id, Key: CounterpartyKey.For(t.CounterpartyName, t.CounterpartyIban)))
                     .Where(t => t.Key is not null && aliases.ContainsKey(t.Key)).GroupBy(t => aliases[t.Key!], t => t.Id))
        {
            var ids = group.ToList();
            changed += await db.Transactions.Where(t => ids.Contains(t.Id) && (t.CounterpartyId == null || t.NamingUnsure) && !t.NameByUser)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.CounterpartyId, group.Key).SetProperty(t => t.NamingUnsure, false), ct);
        }
        return changed;
    }

    /// <param name="written">Told after each batch, so that a run cut off later still counts it.</param>
    private async Task NameBookingsAsync(AppDbContext db, DateOnly? start, Action<int> written, CancellationToken ct)
    {
        var open = await Open(db).From(start).AsNoTracking()
            .Where(t => t.Status == TransactionStatus.Booked)
            .OrderByDescending(t => t.BookingDate).Take(options.Value.MaxPerRun)
            .Select(t => new { t.Id, t.AmountMinor, t.CounterpartyName, t.CounterpartyIban, t.RemittanceInformation, t.BankTransactionCode })
            .ToListAsync(ct);
        var keys = open.ToDictionary(t => t.Id, t => CounterpartyKey.For(t.CounterpartyName, t.CounterpartyIban));
        var batches = new Stack<int[]>(open.Select(t => t.Id).Chunk(Math.Max(1, options.Value.BatchSize)).Reverse());
        var byId = open.ToDictionary(t => t.Id);
        var failed = new List<int>();
        var retried = new HashSet<int>();
        var answered = false;
        while (batches.TryPop(out var batch))
        {
            // Read anew for each batch: what the one before found (or the user corrected) helps this one.
            var aliases = await db.CounterpartyAliases.AsNoTracking().Include(a => a.Counterparty).Where(a => a.CounterpartyId != null)
                .ToDictionaryAsync(a => a.Key, a => a.Counterparty!.Name, ct);
            var known = await db.Counterparties.AsNoTracking().OrderByDescending(c => c.Id).Take(MaxKnown).Select(c => c.Name).ToListAsync(ct);
            var items = batch.Select(id => byId[id]).Select(t => new NamingItem(t.Id, t.AmountMinor / 100m, t.CounterpartyName,
                t.RemittanceInformation, t.BankTransactionCode, keys[t.Id] is { } key ? aliases.GetValueOrDefault(key) : null)).ToList();
            IReadOnlyDictionary<int, BookingName> answers;
            try
            {
                answers = await model.NameBookingsAsync(known, items, ct);
                answered = true;
            }
            catch (ClassifierAnswerException e)
            {
                // Tried again in halves; a single booking that fails keeps the bank's texts.
                log.LogWarning(e, "Claude could not name a batch of {Count} bookings", batch.Length);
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
                continue;
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Network, API key, overload: the rest stays open for the next run.
                log.LogWarning(e, "Naming with Claude failed");
                break;
            }
            // Left out of the answer: asked once more, then kept as the bank wrote it.
            var again = batch.Where(id => !answers.ContainsKey(id) && retried.Add(id)).ToArray();
            if (again.Length > 0) batches.Push(again);
            await names.WriteLock.WaitAsync(ct);
            try
            {
                // What the user corrected while Claude was asked counts, not what an earlier batch loaded.
                db.ChangeTracker.Clear();
                foreach (var id in batch.Except(again))
                    await StoreAsync(db, id, keys[id], answers.GetValueOrDefault(id) ?? new BookingName("", false, "", true), ct);
            }
            finally
            {
                names.WriteLock.Release();
            }
            written(batch.Length);
        }
        if (await GiveUpAsync(db, answered, failed.Count, ct))
            await Open(db).Where(t => failed.Contains(t.Id)).ExecuteUpdateAsync(s => s.SetProperty(t => t.NamingDone, true), ct);
    }

    private async Task StoreAsync(AppDbContext db, int id, string? key, BookingName answer, CancellationToken ct)
    {
        // Corrected while Claude was asked: its answer must not even leave a counterparty behind.
        if (!await Open(db).AnyAsync(t => t.Id == id, ct)) return;
        var alias = key is null ? null : await db.CounterpartyAliases.SingleOrDefaultAsync(a => a.Key == key, ct);
        // Renamed or joined with another by the user: Claude's name for it leads there.
        var former = await NameService.FormerAsync(db, NameService.Cut(answer.Name, NameService.MaxName), ct);
        // Behind a payment service or a general text ("Kartenzahlung") every booking may be another merchant: such a
        // spelling is tied to none. Told by Claude, or by a sure answer that contradicts what was learnt; not by a
        // guess, and never against the user.
        if (key is not null && answer.Sure && alias is not { ByUser: true })
        {
            var learnt = alias?.CounterpartyId is { } learntId
                ? await db.Counterparties.Where(c => c.Id == learntId).Select(c => c.Name).SingleOrDefaultAsync(ct) : null;
            var contradicts = learnt is not null && CounterpartyKey.For(learnt, null) is { } learntKey && IsOther(former?.Name ?? answer.Name, learntKey);
            if (IsOther(answer.Name, key) && (contradicts || (answer.ViaService && learnt is null)))
            {
                if (alias is null) db.CounterpartyAliases.Add(alias = new CounterpartyAlias { Key = key });
                alias.CounterpartyId = null;
                await db.SaveChangesAsync(ct);
            }
            else if (contradicts)
            {
                // The bank's text itself says so ("REWE" is Rewe): what was learnt before was wrong, learnt anew below.
                db.CounterpartyAliases.Remove(alias!);
                alias = null;
                await db.SaveChangesAsync(ct);
            }
        }
        var counterparty = alias?.CounterpartyId;
        // The spelling is known: only the purpose can be a guess, which is no question for the user.
        var unsure = !answer.Sure && counterparty is null;
        if (counterparty is null && NameService.Cut(answer.Name, NameService.MaxName) is { } name)
        {
            counterparty = former?.Id ?? (await names.GetOrAddAsync(db, name, answer.IsPerson, ct)).Id;
            // A guess is not learnt: the next booking may tell more.
            if (key is not null && answer is { Sure: true, ViaService: false } && !await NameService.IsServiceAsync(db, key, ct))
            {
                db.CounterpartyAliases.Add(new CounterpartyAlias { Key = key, CounterpartyId = counterparty.Value });
                await db.SaveChangesAsync(ct);
                // Earlier guesses for the spelling are settled by this.
                var guesses = (await db.Transactions.AsNoTracking().Where(t => t.NamingUnsure && !t.NameByUser)
                        .Select(t => new { t.Id, t.CounterpartyName, t.CounterpartyIban }).ToListAsync(ct))
                    .Where(t => CounterpartyKey.For(t.CounterpartyName, t.CounterpartyIban) == key).Select(t => t.Id).ToList();
                await db.Transactions.Where(t => guesses.Contains(t.Id)).ExecuteUpdateAsync(s => s
                    .SetProperty(t => t.CounterpartyId, counterparty).SetProperty(t => t.NamingUnsure, false), ct);
            }
        }
        var purpose = NameService.Cut(answer.Purpose, NameService.MaxPurpose);
        await Open(db).Where(t => t.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(t => t.CounterpartyId, t => t.NameByUser ? t.CounterpartyId : counterparty)
            .SetProperty(t => t.DisplayPurpose, t => t.PurposeByUser ? t.DisplayPurpose : purpose)
            .SetProperty(t => t.NamingUnsure, t => !t.NameByUser && unsure).SetProperty(t => t.NamingDone, true), ct);
    }

    /// <summary>A name that is not the bank's spelling itself: "Lidl" called a payment service on "LIDL" is a slip.</summary>
    private static bool IsOther(string name, string key) =>
        CounterpartyKey.For(name, null) is { } letters && !key.Contains(letters, StringComparison.Ordinal) && !letters.Contains(key, StringComparison.Ordinal);

    /// <summary>Still to be named: no transfer, and not both names entered by the user (also meanwhile).</summary>
    private static IQueryable<Transaction> Open(AppDbContext db) =>
        db.Transactions.Where(t => !t.NamingDone && t.TransferAccountId == null && !(t.NameByUser && t.PurposeByUser));

    /// <summary>Asks for the names of new recurring payments, and keeps the known ones on their bookings and amounts.</summary>
    private async Task<int> NameSubscriptionsAsync(AppDbContext db, CancellationToken ct)
    {
        var payments = (await recurring.FindAsync(ct)).Where(p => p.Counterparty is not null).ToList();
        var asked = RecurringPayments.Match(payments, await db.SubscriptionNames.AsNoTracking().ToListAsync(ct));
        var open = payments.Where(p => !asked.ContainsKey(p)).ToList();
        if (model.IsConfigured && open.Count > 0) await AskSubscriptionsAsync(db, payments, open, ct);
        var changed = 0;
        await names.WriteLock.WaitAsync(ct);
        try
        {
            db.ChangeTracker.Clear(); // renamed by the user meanwhile
            foreach (var (payment, name) in RecurringPayments.Match(payments, await db.SubscriptionNames.ToListAsync(ct)))
            {
                name.AmountMinor = payment.LastMinor;
                if (name.Name.Length > 0) changed += await NameService.SetPurposeAsync(db, payment, name.Name, ct);
            }
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            names.WriteLock.Release();
        }
        return changed;
    }

    private async Task AskSubscriptionsAsync(AppDbContext db, List<RecurringPayment> payments, List<RecurringPayment> open, CancellationToken ct)
    {
        var items = new List<SubscriptionItem>();
        foreach (var (p, i) in open.Select((p, i) => (p, i)))
        {
            var ids = p.Bookings ?? [];
            var texts = await db.Transactions.AsNoTracking().Where(t => ids.Contains(t.Id)).OrderByDescending(t => t.BookingDate).Take(3)
                .Select(t => new { t.CounterpartyName, t.RemittanceInformation }).ToListAsync(ct);
            items.Add(new SubscriptionItem(i, p.OnlyIban ? "Überweisung ohne Namen" : p.Label,
                texts.Select(t => $"{t.CounterpartyName} {t.RemittanceInformation}".Trim()).Where(t => t.Length > 0).Distinct().ToList(),
                p.LastAmount, p.Interval, p.Category));
        }
        var batches = new Stack<SubscriptionItem[]>(items.Chunk(Math.Max(1, options.Value.BatchSize)).Reverse());
        var failed = new List<int>();
        var retried = new HashSet<int>();
        var answered = false;
        while (batches.TryPop(out var batch))
        {
            try
            {
                var titles = await model.NameSubscriptionsAsync(batch, ct);
                answered = true;
                var again = batch.Where(i => !titles.ContainsKey(i.Id) && retried.Add(i.Id)).ToArray();
                if (again.Length > 0) batches.Push(again);
                await RememberAsync(batch.Except(again).Select(i => (i.Id, titles.GetValueOrDefault(i.Id))).ToList());
            }
            catch (ClassifierAnswerException e)
            {
                log.LogWarning(e, "Claude could not name {Count} recurring payments", batch.Length);
                if (batch.Length > 1)
                {
                    batches.Push(batch[(batch.Length / 2)..]);
                    batches.Push(batch[..(batch.Length / 2)]);
                }
                else
                {
                    failed.Add(batch[0].Id);
                    if (!answered && failed.Count >= MaxFailures) break;
                }
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogWarning(e, "Naming the recurring payments failed");
                break;
            }
        }
        if (!await GiveUpAsync(db, answered, failed.Count, ct)) return;
        await RememberAsync(failed.Select(id => (id, (SubscriptionTitle?)null)).ToList());

        // Without a name as well: asked once. Not where the user gave a name while Claude was asked.
        async Task RememberAsync(List<(int Id, SubscriptionTitle? Title)> titles)
        {
            await names.WriteLock.WaitAsync(ct);
            try
            {
                var named = RecurringPayments.Match(payments, await db.SubscriptionNames.AsNoTracking().ToListAsync(ct));
                foreach (var (id, title) in titles.Where(t => !named.ContainsKey(open[t.Id])))
                    db.SubscriptionNames.Add(new SubscriptionName
                    {
                        CounterpartyKey = open[id].Counterparty!, AmountMinor = open[id].LastMinor,
                        Name = NameService.Cut(title?.Name, NameService.MaxName) ?? "", Guess = NameService.Cut(title?.Guess, NameService.MaxName),
                    });
                await db.SaveChangesAsync(ct);
            }
            finally
            {
                names.WriteLock.Release();
            }
        }
    }

    /// <summary>Whether single failures are the items' own fault, so that they are not asked again: Claude answered in this
    /// run, or did before and only a few failed (see <see cref="Categorizer"/>).</summary>
    private async Task<bool> GiveUpAsync(AppDbContext db, bool answered, int failures, CancellationToken ct) =>
        failures > 0 && (answered || (failures < MaxFailures
            && await db.Settings.AnyAsync(s => s.Key == Categorizer.AnsweredKey && s.Value == options.Value.Model, ct)));
}
