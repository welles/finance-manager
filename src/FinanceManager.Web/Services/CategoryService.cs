using FinanceManager.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace FinanceManager.Web.Services;

/// <summary>The categories, the user's choices for single bookings and the rules learnt from them.</summary>
public sealed class CategoryService(IDbContextFactory<AppDbContext> dbFactory, TimeProvider time)
{
    /// <summary>The starting set; the user changes it in the settings.</summary>
    internal static readonly (string Name, string Description)[] Defaults =
    [
        ("Wohnen", "Miete, Nebenkosten, Strom, Gas, Internet, Rundfunkbeitrag"),
        ("Lebensmittel", "Supermarkt, Drogerie, Bäcker"),
        ("Restaurant & Café", "Essen gehen, Lieferdienste, Kantine"),
        ("Mobilität", "Tanken, ÖPNV, Bahn, Carsharing, Auto, Parken"),
        ("Versicherungen", "Haftpflicht, Kfz, Hausrat, Berufsunfähigkeit"),
        ("Abos & Mitgliedschaften", "Streaming, Software, Mobilfunk, Fitnessstudio, Vereine"),
        ("Gesundheit", "Apotheke, Arzt, Krankenkasse"),
        ("Shopping", "Kleidung, Elektronik, Haushalt, Online-Shops"),
        ("Freizeit & Reisen", "Hobbys, Kino, Konzerte, Urlaub, Hotels, Flüge"),
        ("Bargeld", "Abhebungen am Automaten"),
        ("Gebühren & Zinsen", "Kontoführung, Kartengebühren, Zinsen"),
        ("Steuern & Abgaben", "Finanzamt, Kfz-Steuer, Gebühren von Behörden"),
        ("Spenden & Geschenke", ""),
        ("Einkommen", "Gehalt, Lohn, Honorare"),
        ("Erstattungen", "Rückzahlungen, Gutschriften von Händlern, Steuererstattung"),
        ("Sonstiges", ""),
    ];

    /// <summary>Raised after categories, rules or a booking's category changed.</summary>
    public event Action? Changed;

    internal void NotifyChanged() => Changed?.Invoke();

    /// <summary>Once: a user who deleted every category does not get them back with the next start.</summary>
    public async Task SeedAsync(CancellationToken ct = default)
    {
        const string seeded = "categories-seeded";
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await db.Settings.AnyAsync(s => s.Key == seeded, ct)) return;
        if (!await db.Categories.AnyAsync(ct))
        {
            var order = 0;
            db.Categories.AddRange(Defaults.Select(d => new Category
            {
                Name = d.Name, Description = d.Description.Length == 0 ? null : d.Description, SortOrder = order++,
            }));
        }
        db.Settings.Add(new AppSetting { Key = seeded, Value = "1" });
        await db.SaveChangesAsync(ct);
    }

    public async Task<List<Category>> GetCategoriesAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Categories.AsNoTracking().OrderBy(c => c.SortOrder).ThenBy(c => c.Name).ToListAsync(ct);
    }

    /// <param name="budget">Monthly budget in euros; null for none.</param>
    public async Task<Category> SaveCategoryAsync(int? id, string name, string? description, decimal? budget = null, CancellationToken ct = default)
    {
        // At least a cent: a smaller amount would be stored as 0 and divide by zero on the dashboard.
        if (budget is < 0.01m) throw new ArgumentException("Das Budget muss mindestens 0,01 € betragen.", nameof(budget));
        if (budget is >= 10_000_000m) throw new ArgumentException("Das Budget ist zu groß.", nameof(budget));
        name = name.Trim();
        if (name.Length is 0 or > 50) throw new ArgumentException("Der Name muss 1 bis 50 Zeichen lang sein.", nameof(name));
        if (name == ICategoryClassifier.Unclear) throw new ArgumentException("Dieser Name ist reserviert.", nameof(name));
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await db.Categories.AnyAsync(c => c.Name == name && c.Id != id, ct))
            throw new ArgumentException("Diese Kategorie gibt es schon.", nameof(name));
        var category = id is { } existing
            ? await db.Categories.SingleAsync(c => c.Id == existing, ct)
            : db.Categories.Add(new Category { Name = name, SortOrder = (await db.Categories.MaxAsync(c => (int?)c.SortOrder, ct) ?? 0) + 1 }).Entity;
        category.Name = name;
        category.Description = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        category.BudgetMinor = budget is { } b ? (long)Math.Round(b * 100m) : null;
        await db.SaveChangesAsync(ct);
        // A new category may fit what Claude found unclear before. Guesses keep theirs until the user answers.
        if (id is null) await db.Transactions.Where(t => t.CategorySource == CategorySource.Unclear)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.CategorySource, CategorySource.None), ct);
        Changed?.Invoke();
        return category;
    }

    /// <summary>Its bookings are sorted again (rules and Claude), except where the user chose: those lose the category.</summary>
    public async Task DeleteCategoryAsync(int id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        // Delete first (the foreign key empties the bookings' category), then reopen what was sorted automatically:
        // a Claude answer written in between cannot slip through.
        await db.Categories.Where(c => c.Id == id).ExecuteDeleteAsync(ct);
        await db.Transactions.Where(t => t.CategoryId == null && (t.CategorySource == CategorySource.Ai
                || t.CategorySource == CategorySource.Guess || t.CategorySource == CategorySource.Rule))
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.CategorySource, CategorySource.None), ct);
        Changed?.Invoke();
    }

    /// <summary>The user's choice for one booking; with <paramref name="remember"/> also for every other booking with
    /// this counterparty in the same direction, now and in future (except other choices of the user). No category
    /// is a choice too: neither rules nor Claude give the booking one again.</summary>
    public async Task SetCategoryAsync(int transactionId, int? categoryId, bool remember, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var t = await db.Transactions.SingleAsync(x => x.Id == transactionId, ct);
        t.CategoryId = categoryId;
        t.CategorySource = CategorySource.User;
        var key = CounterpartyKey.For(t);
        if (remember && key is not null && categoryId is { } category)
        {
            await SetRuleAsync(db, t, key, category, ct);
        }
        await db.SaveChangesAsync(ct);
        if (remember && key is not null && categoryId is not null) await ApplyRulesAsync(db, ct);
        Changed?.Invoke();
    }

    /// <summary>Adds or changes the rule for the booking's counterparty and direction; the caller saves.</summary>
    private async Task SetRuleAsync(AppDbContext db, Transaction t, string key, int categoryId, CancellationToken ct)
    {
        var incoming = t.AmountMinor > 0;
        var rule = await db.CategoryRules.SingleOrDefaultAsync(r => r.Counterparty == key && r.Incoming == incoming, ct);
        if (rule is null)
        {
            rule = new CategoryRule { Counterparty = key, Incoming = incoming, CreatedAt = time.GetUtcNow() };
            db.CategoryRules.Add(rule);
        }
        rule.CategoryId = categoryId;
        rule.Label = t.CounterpartyName ?? t.CounterpartyIban;
    }

    /// <summary>The user's answer for bookings of one counterparty Claude was not sure about; those decided meanwhile stay
    /// as they are.</summary>
    /// <param name="remember">Also a rule for the counterparty, unless one of them was decided or another kind came in meanwhile.</param>
    public async Task AnswerAsync(IReadOnlyCollection<int> transactionIds, int? categoryId, bool remember, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        // All or nothing: after a failure the question is still there to be answered again.
        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            var open = await db.Transactions.Where(t => transactionIds.Contains(t.Id)
                && (t.CategorySource == CategorySource.Guess || t.CategorySource == CategorySource.Unclear)).ToListAsync(ct);
            foreach (var t in open) (t.CategoryId, t.CategorySource) = (categoryId, CategorySource.User);
            remember = remember && open.Count > 0 && open.Count == transactionIds.Count;
            if (remember && categoryId is { } category && CounterpartyKey.For(open[0]) is { } key
                && !await HasOtherKindsAsync(db, open[0], key, transactionIds, category, ct))
                await SetRuleAsync(db, open[0], key, category, ct);
            else remember = false;
            await db.SaveChangesAsync(ct);
            if (remember) await ApplyRulesAsync(db, ct);
            await transaction.CommitAsync(ct);
        }
        Changed?.Invoke();
    }

    /// <summary>Whether other bookings of the counterparty have another category, or none that fits.</summary>
    private static async Task<bool> HasOtherKindsAsync(AppDbContext db, Transaction t, string key, IReadOnlyCollection<int> except, int categoryId, CancellationToken ct) =>
        (await db.Transactions.AsNoTracking()
            .Where(x => !except.Contains(x.Id) && x.AmountMinor > 0 == t.AmountMinor > 0
                && ((x.CategoryId != null && x.CategoryId != categoryId) || x.CategorySource == CategorySource.Unclear))
            .Select(x => new { x.CounterpartyName, x.CounterpartyIban }).Distinct().ToListAsync(ct))
        .Any(x => CounterpartyKey.For(x.CounterpartyName, x.CounterpartyIban) == key);

    public async Task<List<CategoryRule>> GetRulesAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.CategoryRules.AsNoTracking().Include(r => r.Category).OrderBy(r => r.Label).ToListAsync(ct);
    }

    /// <summary>The bookings it sorted are sorted again (Claude).</summary>
    public async Task DeleteRuleAsync(int id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rule = await db.CategoryRules.SingleOrDefaultAsync(r => r.Id == id, ct);
        if (rule is null) return;
        var candidates = await db.Transactions.Where(t => t.CategorySource == CategorySource.Rule && t.CategoryId == rule.CategoryId).ToListAsync(ct);
        foreach (var t in candidates.Where(t => CounterpartyKey.For(t) == rule.Counterparty && (t.AmountMinor > 0) == rule.Incoming))
        {
            t.CategoryId = null;
            t.CategorySource = CategorySource.None;
        }
        db.CategoryRules.Remove(rule);
        await db.SaveChangesAsync(ct);
        Changed?.Invoke();
    }

    /// <summary>Applies the rules to every booking not chosen by the user; returns how many changed.</summary>
    internal static async Task<int> ApplyRulesAsync(AppDbContext db, CancellationToken ct)
    {
        var rules = await db.CategoryRules.AsNoTracking().ToDictionaryAsync(r => (r.Counterparty, r.Incoming), r => r.CategoryId, ct);
        if (rules.Count == 0) return 0;
        // Only the columns the rules need, not the raw JSON of every booking.
        var candidates = await db.Transactions.AsNoTracking()
            .Where(t => t.CategorySource != CategorySource.User && t.TransferAccountId == null)
            .Select(t => new { t.Id, t.CounterpartyName, t.CounterpartyIban, t.AmountMinor, t.CategoryId, t.CategorySource })
            .ToListAsync(ct);
        var byCategory = new Dictionary<int, List<int>>();
        foreach (var t in candidates)
        {
            if (CounterpartyKey.For(t.CounterpartyName, t.CounterpartyIban) is not { } key
                || !rules.TryGetValue((key, t.AmountMinor > 0), out var category)) continue;
            if (t.CategoryId == category && t.CategorySource == CategorySource.Rule) continue;
            (byCategory.TryGetValue(category, out var ids) ? ids : byCategory[category] = []).Add(t.Id);
        }
        var changed = 0;
        foreach (var (category, ids) in byCategory)
        {
            // Conditional: a choice the user made meanwhile stays.
            changed += await db.Transactions
                .Where(t => ids.Contains(t.Id) && t.CategorySource != CategorySource.User && t.TransferAccountId == null)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.CategoryId, category).SetProperty(t => t.CategorySource, CategorySource.Rule), ct);
        }
        return changed;
    }
}
