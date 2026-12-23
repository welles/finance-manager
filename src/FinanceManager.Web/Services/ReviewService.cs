using FinanceManager.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace FinanceManager.Web.Services;

/// <summary>Bookings with one spelling whose counterparty Claude guessed.</summary>
/// <param name="Latest">The newest of them, shown as the example.</param>
/// <param name="AlsoKnownAs">Other spellings that are the same counterparty, if the guess joins them.</param>
/// <param name="GoesForAll">The answer goes for the spelling, also in future (not behind payment services).</param>
public sealed record NameReview(Transaction Latest, IReadOnlyList<int> Ids, IReadOnlyList<string> AlsoKnownAs, bool GoesForAll)
{
    /// <summary>What the bank calls it, without terminal numbers: the name when kept apart.</summary>
    public string? OwnName => Latest.CounterpartyName is { } name && CounterpartyKey.For(name, null) is not null ? CounterpartyKey.Readable(name) : null;
}

/// <summary>Bookings of one spelling and direction whose category Claude guessed or did not find.</summary>
/// <param name="Others">Categories other bookings of the spelling have: with others, one answer does not go for all.</param>
/// <param name="NameUnsure">Who it is, is a guess as well.</param>
public sealed record CategoryReview(Transaction Latest, IReadOnlyList<int> Ids, bool OneCounterparty, IReadOnlyCollection<int> Others, bool NameUnsure)
{
    /// <summary>Whether the answer becomes a rule for the spelling: not behind payment services, and not where its
    /// bookings are of several kinds (Amazon).</summary>
    public bool GoesForAll(int? categoryId) => categoryId is { } id && OneCounterparty && Others.All(o => o == id);
}

public sealed record ReviewItems(IReadOnlyList<NameReview> Names, IReadOnlyList<CategoryReview> Categories, IReadOnlyList<RecurringPayment> Subscriptions)
{
    public int Count => Names.Count + Categories.Count + Subscriptions.Count;
}

/// <summary>What Claude was not sure about, one question per spelling, and the user's answers.</summary>
public sealed class ReviewService
{
    /// <summary>Among <see cref="CategoryReview.Others"/>: bookings Claude found no category for.</summary>
    private const int NoCategory = 0;

    private static readonly TimeSpan SharedFor = TimeSpan.FromMinutes(1);

    private readonly IDbContextFactory<AppDbContext> dbFactory;
    private readonly NameService names;
    private readonly CategoryService categories;
    private readonly RecurringPayments recurring;
    private readonly TimeProvider time;
    private readonly Lock _sharedLock = new();
    private (Task<ReviewItems> Items, DateTimeOffset At)? _shared;

    public ReviewService(IDbContextFactory<AppDbContext> dbFactory, NameService names, CategoryService categories, RecurringPayments recurring,
        AccountService accounts, Banking.SyncService sync, TimeProvider time)
    {
        (this.dbFactory, this.names, this.categories, this.recurring, this.time) = (dbFactory, names, categories, recurring, time);
        // Before the pages and menus, which are created later: they read anew after this.
        categories.Changed += Forget;
        accounts.Changed += Forget;
        sync.Completed += Forget;
    }

    private void Forget()
    {
        lock (_sharedLock) _shared = null;
    }

    /// <summary>As <see cref="GetAsync"/>, read once for all pages and menus open until something changes.</summary>
    public Task<ReviewItems> GetSharedAsync()
    {
        lock (_sharedLock)
        {
            if (_shared is not { } shared || shared.Items.IsFaulted || time.GetUtcNow() - shared.At > SharedFor)
                _shared = shared = (Task.Run(() => GetAsync()), time.GetUtcNow());
            return shared.Items;
        }
    }

    public async Task<ReviewItems> GetAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var open = await db.Transactions.From(await db.GetStartDateAsync(ct)).AsNoTracking()
            .Include(t => t.Counterparty).Include(t => t.Category)
            .Where(t => t.TransferAccountId == null && t.Status == TransactionStatus.Booked
                && (t.NamingUnsure || t.CategorySource == CategorySource.Guess || t.CategorySource == CategorySource.Unclear))
            .OrderByDescending(t => t.BookingDate).ThenByDescending(t => t.Id).ToListAsync(ct);
        var subscriptions = (await recurring.FindAsync(ct)).Where(p => p.Guess is not null).ToList();
        if (open.Count == 0 && subscriptions.Count == 0) return new ReviewItems([], [], []);

        var aliases = await db.CounterpartyAliases.AsNoTracking().Select(a => new { a.Key, IsService = a.CounterpartyId == null }).ToListAsync(ct);
        var services = aliases.Where(a => a.IsService).Select(a => a.Key).ToHashSet();
        var known = aliases.Where(a => !a.IsService).Select(a => a.Key).ToHashSet();
        // Who a known spelling is, is no question.
        bool NameUnsure(Transaction t) => t.NamingUnsure && !(CounterpartyKey.For(t) is { } key && known.Contains(key));
        subscriptions = subscriptions.Select(p => p with { LabelUnsure = p.LabelUnsure && !(p.Counterparty is { } key && known.Contains(key)) }).ToList();
        // Null where the spelling says nothing about who it is: each booking is a question of its own.
        string? Spelling(Transaction t) => CounterpartyKey.For(t) is { } key && CounterpartyKey.SuggestRule(key) && !services.Contains(key) ? key : null;

        var unsure = open.Where(NameUnsure)
            .GroupBy(t => Spelling(t) ?? $"id:{t.Id}").Select(g => g.ToList()).ToList();
        var guessed = unsure.Select(g => g[0].CounterpartyId).OfType<int>().ToHashSet();
        var spellings = (await db.Transactions.AsNoTracking().Where(t => t.CounterpartyId != null && guessed.Contains(t.CounterpartyId.Value) && t.CounterpartyName != null)
                .Select(t => new { t.CounterpartyId, Name = t.CounterpartyName! }).Distinct().ToListAsync(ct))
            .ToLookup(t => t.CounterpartyId!.Value, t => t.Name);
        var nameItems = unsure.Select(g => new NameReview(g[0], g.Select(t => t.Id).ToList(),
            g[0].CounterpartyId is { } id
                ? spellings[id].Where(n => CounterpartyKey.For(n, null) != CounterpartyKey.For(g[0])).Select(CounterpartyKey.Readable).Distinct().Order().Take(3).ToList()
                : [],
            Spelling(g[0]) is not null)).ToList();

        var unsorted = open.Where(t => t.CategorySource is CategorySource.Guess or CategorySource.Unclear).ToList();
        var sorted = unsorted.Count == 0 ? null : (await db.Transactions.AsNoTracking()
                .Where(t => t.CategoryId != null && t.CategorySource != CategorySource.Guess)
                .Select(t => new { t.CounterpartyName, t.CounterpartyIban, Incoming = t.AmountMinor > 0, Category = t.CategoryId!.Value }).Distinct().ToListAsync(ct))
            .ToLookup(t => (CounterpartyKey.For(t.CounterpartyName, t.CounterpartyIban), t.Incoming), t => t.Category);
        var categoryItems = unsorted.GroupBy(t => (Spelling(t) ?? $"id:{t.Id}", t.AmountMinor > 0, t.CategoryId)).Select(g => g.ToList())
            .Select(g => new CategoryReview(g[0], g.Select(t => t.Id).ToList(), Spelling(g[0]) is not null,
                sorted![(CounterpartyKey.For(g[0]), g[0].AmountMinor > 0)].ToHashSet(), NameUnsure(g[0]))).ToList();
        // Several guesses for one spelling are several kinds as well, and so are bookings no category fits.
        var kinds = categoryItems.ToLookup(c => (CounterpartyKey.For(c.Latest), c.Latest.AmountMinor > 0), c => c.Latest.CategoryId ?? NoCategory);
        categoryItems = categoryItems.Select(c => c with { Others = c.Others
            .Union(kinds[(CounterpartyKey.For(c.Latest), c.Latest.AmountMinor > 0)].Where(k => k != (c.Latest.CategoryId ?? NoCategory))).ToHashSet() }).ToList();
        return new ReviewItems(nameItems, categoryItems, subscriptions);
    }

    /// <summary>The guess is right.</summary>
    public Task ConfirmAsync(NameReview item, CancellationToken ct = default) =>
        AnswerAsync(item, item.Latest.Counterparty?.Name ?? item.OwnName, ct);

    /// <summary>Not the same as the others: goes by its own name.</summary>
    public Task SeparateAsync(NameReview item, CancellationToken ct = default) => AnswerAsync(item, item.OwnName, ct);

    private async Task AnswerAsync(NameReview item, string? name, CancellationToken ct)
    {
        // Asked again: Claude may have recognised a payment service since the page was read.
        if (name is not null && await names.GoesForAllAsync(CounterpartyKey.For(item.Latest), ct)) await names.SaveAsync(item.Latest.Id, name, null, forAll: true, ct);
        else
            foreach (var id in item.Ids) await names.SaveAsync(id, name, null, ct: ct);
    }

    public Task AnswerAsync(CategoryReview item, int? categoryId, CancellationToken ct = default) =>
        categories.AnswerAsync(item.Ids, categoryId, item.GoesForAll(categoryId), ct);

    public Task AnswerAsync(RecurringPayment payment, string name, CancellationToken ct = default) => names.RenameSubscriptionAsync(payment, name, ct);
}
