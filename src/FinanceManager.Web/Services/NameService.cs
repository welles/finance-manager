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
