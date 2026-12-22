using FinanceManager.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace FinanceManager.Web.Services;

/// <summary>The user's corrections of names, and what they share with <see cref="Namer"/>.</summary>
public sealed class NameService(IDbContextFactory<AppDbContext> dbFactory, CategoryService categories, RecurringPayments recurring,
    TimeProvider time)
{
    public const int MaxName = 100;
    public const int MaxPurpose = 200;

    /// <summary>Held while counterparties are looked up and added: two writers must not add the same one.</summary>
    internal SemaphoreSlim WriteLock { get; } = new(1, 1);

    /// <summary>The user's names for a booking. A changed counterparty goes for every booking spelled like this one, now
    /// and in future (not behind payment services); the purpose for this booking only.</summary>
    /// <param name="name">Null leaves it as it is now (Claude may have named it since the user looked), empty goes back to the bank's.</param>
    /// <param name="purpose">As <paramref name="name"/>.</param>
    /// <param name="forAll">The name goes for the spelling although Claude took it for a payment service.</param>
    public async Task SaveAsync(int transactionId, string? name, string? purpose, bool forAll = false, CancellationToken ct = default)
    {
        await WriteLock.WaitAsync(ct);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var t = await db.Transactions.Include(x => x.Counterparty).SingleAsync(x => x.Id == transactionId, ct);
            var before = t.CounterpartyId;
            var rename = name is not null;
            name = Cut(name, MaxName);
            if (rename && name is null) t.CounterpartyId = null;
            else if (name is not null && (forAll || name != (t.Counterparty?.Name ?? t.CounterpartyName?.Trim())))
            {
                var counterparty = await GetOrAddAsync(db, name, isPerson: t.Counterparty?.IsPerson ?? false, ct);
                // The same name in another case: the user's writing wins.
                counterparty.Name = name;
                await db.SaveChangesAsync(ct);
                t.CounterpartyId = counterparty.Id;
                if (CounterpartyKey.For(t) is { } key && CounterpartyKey.SuggestRule(key) && (forAll || !await IsServiceAsync(db, key, ct)))
                {
                    var alias = await db.CounterpartyAliases.SingleOrDefaultAsync(a => a.Key == key, ct);
                    if (alias is null) db.CounterpartyAliases.Add(alias = new CounterpartyAlias { Key = key });
                    (alias.CounterpartyId, alias.ByUser) = (counterparty.Id, true);
                    var others = (await db.Transactions.AsNoTracking()
                            .Where(x => x.Id != t.Id && (!x.NameByUser || (before != null && x.CounterpartyId == before)))
                            .Select(x => new { x.Id, x.CounterpartyName, x.CounterpartyIban }).ToListAsync(ct))
                        .Where(x => CounterpartyKey.For(x.CounterpartyName, x.CounterpartyIban) == key).Select(x => x.Id).ToList();
                    await db.Transactions.Where(x => others.Contains(x.Id))
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.CounterpartyId, counterparty.Id).SetProperty(x => x.NamingUnsure, false), ct);
                }
            }
            var purposeGiven = purpose is not null;
            if (purpose is not null)
            {
                purpose = Cut(purpose, MaxPurpose);
                t.DisplayPurpose = purpose == Cut(t.RemittanceInformation, MaxPurpose) ? null : purpose;
            }
            t.NameByUser |= rename;
            t.PurposeByUser |= purposeGiven;
            t.NamingUnsure = false;
            await db.SaveChangesAsync(ct);
            await RemoveUnusedAsync(db, ct);
        }
        finally
        {
            WriteLock.Release();
        }
        categories.NotifyChanged();
    }

    /// <summary>Whether a corrected counterparty goes for all bookings with this key.</summary>
    public async Task<bool> GoesForAllAsync(string? key, CancellationToken ct = default)
    {
        if (key is null) return false;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return !await IsServiceAsync(db, key, ct);
    }

    /// <summary>A payment service: a well-known one, or one Claude recognised.</summary>
    internal static async Task<bool> IsServiceAsync(AppDbContext db, string key, CancellationToken ct) =>
        !CounterpartyKey.SuggestRule(key) || await db.CounterpartyAliases.AnyAsync(a => a.Key == key && a.CounterpartyId == null, ct);

    /// <summary>The user's name for a recurring payment, also the purpose of its bookings.</summary>
    public async Task RenameSubscriptionAsync(RecurringPayment payment, string name, CancellationToken ct = default)
    {
        if (payment.Counterparty is not { } key || Cut(name, MaxName) is not { } title) return;
        await WriteLock.WaitAsync(ct);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var names = await db.SubscriptionNames.Where(s => s.CounterpartyKey == key).ToListAsync(ct);
            // Claude may have named it since the page was loaded.
            var ids = payment.Bookings ?? [];
            payment = (await recurring.FindAsync(ct)).FirstOrDefault(p => p.Counterparty == key && (p.Bookings ?? []).Intersect(ids).Any()) ?? payment;
            // The one it carries now; a second contract at the same counterparty keeps its own.
            var stored = names.Where(s => s.Name == (payment.Title ?? ""))
                .OrderBy(s => Math.Abs(s.AmountMinor - payment.LastMinor)).FirstOrDefault();
            if (stored is null) db.SubscriptionNames.Add(stored = new SubscriptionName { CounterpartyKey = key, Name = title });
            (stored.Name, stored.AmountMinor, stored.Guess, stored.ByUser) = (title, payment.LastMinor, null, true);
            await db.SaveChangesAsync(ct);
            await SetPurposeAsync(db, payment, title, ct);
        }
        finally
        {
            WriteLock.Release();
        }
        categories.NotifyChanged();
    }

    /// <summary>The user's name for a counterparty, for all its bookings. Another one of that name is joined with it.</summary>
    /// <returns>The counterparty it is now; null when it was gone.</returns>
    public Task<int?> RenameCounterpartyAsync(int id, string name, bool isPerson, CancellationToken ct = default) =>
        ChangeAsync<int?>(async db =>
        {
            if (Cut(name, MaxName) is not { } title || await db.Counterparties.SingleOrDefaultAsync(c => c.Id == id, ct) is not { } counterparty) return null;
            var lower = title.ToLowerInvariant();
            if (await db.Counterparties.FirstOrDefaultAsync(c => c.Id != id && AppDbContext.Lower(c.Name) == lower, ct) is { } other)
            {
                await JoinAsync(db, counterparty, other, ct);
                counterparty = other;
            }
            else if (counterparty.Name.ToLowerInvariant() != lower)
            {
                // Back to a name it had itself: the one in between was a mistake and is not kept.
                var back = await db.FormerNames.AnyAsync(f => f.CounterpartyId == id && f.Name == lower && !f.Joined, ct);
                await KeepAsync(db, counterparty, id, keepName: !back, ct);
                // The name of one joined with it stays noted, for when it is called otherwise again.
                await db.FormerNames.Where(f => f.Name == lower && !(f.CounterpartyId == id && f.Joined)).ExecuteDeleteAsync(ct);
            }
            (counterparty.Name, counterparty.IsPerson) = (title, isPerson);
            await db.SaveChangesAsync(ct);
            return counterparty.Id;
        }, ct);

    /// <summary>Both are the same: everything of the first goes by the second, now and in future.</summary>
    /// <returns>False when one of them was gone.</returns>
    public Task<bool> MergeAsync(int id, int intoId, CancellationToken ct = default) =>
        ChangeAsync(async db =>
        {
            var both = await db.Counterparties.Where(c => c.Id == id || c.Id == intoId).ToListAsync(ct);
            if (both.Count != 2) return false;
            await JoinAsync(db, both.Single(c => c.Id == id), both.Single(c => c.Id == intoId), ct);
            return true;
        }, ct);

    /// <summary>One spelling of a counterparty is somebody else: its bookings go by another name, future ones too (not
    /// behind payment services).</summary>
    /// <returns>The counterparty they have now; null when there was nothing to change.</returns>
    public Task<int?> SeparateAsync(int id, string key, string name, CancellationToken ct = default) =>
        ChangeAsync<int?>(async db =>
        {
            if (Cut(name, MaxName) is not { } title || await db.Counterparties.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct) is not { } from) return null;
            var ids = (await db.Transactions.AsNoTracking().Where(t => t.CounterpartyId == id)
                    .Select(t => new { t.Id, t.CounterpartyName, t.CounterpartyIban }).ToListAsync(ct))
                .Where(t => CounterpartyKey.For(t.CounterpartyName, t.CounterpartyIban) == key).Select(t => t.Id).ToList();
            if (ids.Count == 0) return null;
            var counterparty = await GetOrAddAsync(db, title, from.IsPerson, ct);
            if (counterparty.Id == id) return null;
            var service = await IsServiceAsync(db, key, ct);
            if (!service)
            {
                var alias = await db.CounterpartyAliases.SingleOrDefaultAsync(a => a.Key == key, ct);
                if (alias is null) db.CounterpartyAliases.Add(alias = new CounterpartyAlias { Key = key });
                (alias.CounterpartyId, alias.ByUser) = (counterparty.Id, true);
                await db.SaveChangesAsync(ct);
            }
            await db.Transactions.Where(t => ids.Contains(t.Id)).ExecuteUpdateAsync(s => s.SetProperty(t => t.CounterpartyId, counterparty.Id)
                .SetProperty(t => t.NamingUnsure, false).SetProperty(t => t.NameByUser, t => t.NameByUser || service), ct);
            return counterparty.Id;
        }, ct);

    private async Task<T> ChangeAsync<T>(Func<AppDbContext, Task<T>> change, CancellationToken ct)
    {
        T result;
        await WriteLock.WaitAsync(ct);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            // All or nothing: the steps are several statements.
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            result = await change(db);
            await RemoveUnusedAsync(db, ct);
            await transaction.CommitAsync(ct);
        }
        finally
        {
            WriteLock.Release();
        }
        categories.NotifyChanged();
        return result;
    }

    private static async Task JoinAsync(AppDbContext db, Counterparty from, Counterparty into, CancellationToken ct)
    {
        await KeepAsync(db, from, into.Id, keepName: true, ct);
        await db.Transactions.Where(t => t.CounterpartyId == from.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.CounterpartyId, into.Id), ct);
        db.Counterparties.Remove(from);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The spellings of <paramref name="from"/> are the user's now, for <paramref name="intoId"/>, and its present
    /// name leads there: Claude may answer it again.</summary>
    /// <param name="keepName">False for a present name that was a mistake.</param>
    private static async Task KeepAsync(AppDbContext db, Counterparty from, int intoId, bool keepName, CancellationToken ct)
    {
        var joined = from.Id != intoId;
        await db.CounterpartyAliases.Where(a => a.CounterpartyId == from.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.CounterpartyId, intoId).SetProperty(a => a.ByUser, true), ct);
        if (joined)
            await db.FormerNames.Where(f => f.CounterpartyId == from.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(f => f.CounterpartyId, intoId).SetProperty(f => f.Joined, true), ct);
        if (!keepName) return;
        var name = from.Name.ToLowerInvariant();
        if (await db.FormerNames.AnyAsync(f => f.Name == name && f.CounterpartyId == intoId && f.Joined, ct)) return;
        await db.FormerNames.Where(f => f.Name == name).ExecuteDeleteAsync(ct);
        db.FormerNames.Add(new FormerName { Name = name, CounterpartyId = intoId, Joined = joined });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The counterparty the user renamed or joined, if <paramref name="name"/> is its former name; null if not.</summary>
    internal static async Task<Counterparty?> FormerAsync(AppDbContext db, string? name, CancellationToken ct)
    {
        if (name is null) return null;
        var lower = name.ToLowerInvariant();
        if (await db.Counterparties.AnyAsync(c => AppDbContext.Lower(c.Name) == lower, ct)) return null;
        return await db.FormerNames.AsNoTracking().Where(f => f.Name == lower).Select(f => f.Counterparty).SingleOrDefaultAsync(ct);
    }

    /// <summary>Removes counterparties nothing goes by any more; call with <see cref="WriteLock"/>.</summary>
    internal static Task RemoveUnusedAsync(AppDbContext db, CancellationToken ct) =>
        db.Counterparties.Where(c => !db.Transactions.Any(x => x.CounterpartyId == c.Id)
            && !db.CounterpartyAliases.Any(a => a.CounterpartyId == c.Id)).ExecuteDeleteAsync(ct);

    internal static async Task<int> SetPurposeAsync(AppDbContext db, RecurringPayment payment, string title, CancellationToken ct)
    {
        var ids = payment.Bookings ?? [];
        // A single purchase of a similar amount at another merchant behind the same payment service is not part of it.
        return await db.Transactions.From(await db.GetStartDateAsync(ct))
            .Where(t => ids.Contains(t.Id) && (!payment.Recognised || t.Counterparty!.Name == payment.Label) && !t.PurposeByUser && t.DisplayPurpose != title)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.DisplayPurpose, title), ct);
    }

    /// <summary>The counterparty of that name (in any case), added if there is none; call with <see cref="WriteLock"/>.</summary>
    internal async Task<Counterparty> GetOrAddAsync(AppDbContext db, string name, bool isPerson, CancellationToken ct)
    {
        var lower = name.ToLowerInvariant();
        var counterparty = await db.Counterparties.FirstOrDefaultAsync(c => AppDbContext.Lower(c.Name) == lower, ct);
        if (counterparty is not null) return counterparty;
        // In use again, for somebody of its own.
        await db.FormerNames.Where(f => f.Name == lower).ExecuteDeleteAsync(ct);
        counterparty = new Counterparty { Name = name, IsPerson = isPerson, CreatedAt = time.GetUtcNow() };
        db.Counterparties.Add(counterparty);
        await db.SaveChangesAsync(ct);
        return counterparty;
    }

    /// <summary>Trimmed and shortened; null for nothing.</summary>
    internal static string? Cut(string? text, int length)
    {
        text = text?.Trim();
        return string.IsNullOrEmpty(text) ? null : text.Length > length ? text[..length].TrimEnd() : text;
    }
}
