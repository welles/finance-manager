using System.Net;
using FinanceManager.Web.Banking;
using FinanceManager.Web.Data;
using FinanceManager.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FinanceManager.Tests;

/// <summary>Claude as the tests want it: answers by counterparty, records what it was asked.</summary>
public sealed class FakeClassifier : ICategoryClassifier
{
    public bool IsConfigured { get; set; } = true;
    public Dictionary<string, CategoryAnswer> ByCounterparty { get; } = [];
    public List<IReadOnlyList<ClassificationItem>> Requests { get; } = [];
    public Exception? FailWith { get; set; }

    /// <summary>Requests never answer (until cancelled), as a hanging API would.</summary>
    public bool Hang { get; set; }

    public TaskCompletionSource Hanging { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private async Task<IReadOnlyDictionary<int, CategoryAnswer>> HangAsync(CancellationToken ct)
    {
        Hanging.TrySetResult();
        await Task.Delay(Timeout.Infinite, ct);
        throw new InvalidOperationException("unreachable");
    }

    /// <summary>A batch with one of these counterparties gets an unusable answer (as a refusal would).</summary>
    public HashSet<string> Unanswerable { get; } = [];

    /// <summary>Runs while the request is "in flight", before Claude answers.</summary>
    public Func<Task>? WhileAsking { get; set; }

    public Task<IReadOnlyDictionary<int, CategoryAnswer>> ClassifyAsync(
        IReadOnlyList<CategoryInfo> categories, IReadOnlyList<ClassificationItem> items, CancellationToken ct)
    {
        Requests.Add(items);
        if (Hang) return HangAsync(ct);
        if (FailWith is not null) throw FailWith;
        if (items.Any(i => i.Counterparty is not null && Unanswerable.Contains(i.Counterparty)))
            throw new ClassifierAnswerException("Claude declined the request.");
        if (WhileAsking is { } whileAsking) { WhileAsking = null; whileAsking().GetAwaiter().GetResult(); }
        IReadOnlyDictionary<int, CategoryAnswer> result = items
            .Where(i => i.Counterparty is not null && ByCounterparty.ContainsKey(i.Counterparty))
            .ToDictionary(i => i.Id, i => ByCounterparty[i.Counterparty!]);
        return Task.FromResult(result);
    }
}

public sealed class CategoryTests : IAsyncDisposable
{
    private readonly FakeClassifier _claude = new();
    private readonly TestServer _server;
    private Account _giro = null!, _savings = null!;

    public CategoryTests()
    {
        _server = new TestServer(services: s => s.Replace(ServiceDescriptor.Singleton<ICategoryClassifier>(_claude)),
            settings: new Dictionary<string, string> { ["Anthropic:BatchSize"] = "2" });
        _ = _server.CreateClient();
    }

    private Categorizer Categorizer => _server.Get<Categorizer>();
    private CategoryService Categories => _server.Get<CategoryService>();

    [Fact]
    public async Task Default_categories_are_created_once()
    {
        var categories = await Categories.GetCategoriesAsync();
        Assert.Equal(CategoryService.Defaults.Length, categories.Count);
        Assert.Equal("Wohnen", categories[0].Name);
        await Categories.SeedAsync();
        Assert.Equal(CategoryService.Defaults.Length, (await Categories.GetCategoriesAsync()).Count);
    }

    [Fact]
    public async Task Bookings_left_out_of_the_answer_are_asked_once_more_then_unclear()
    {
        await SeedAccounts();
        var skipped = await Add(_giro, -2_00, "2026-06-13", "Niemand kennt mich");

        var result = await Categorizer.RunAsync();

        Assert.Equal(2, _claude.Requests.Count);
        Assert.Equal((1, 0), (result.Unclear, result.Left));
        Assert.Equal(((string?)null, CategorySource.Unclear), await CategoryOf(skipped));
    }

    [Fact]
    public async Task A_lone_unanswerable_booking_is_unclear_once_claude_answered_before()
    {
        await SeedAccounts();
        _claude.ByCounterparty["REWE"] = "Lebensmittel";
        await Add(_giro, -1_00, "2026-06-10", "REWE");
        await Categorizer.RunAsync();

        _claude.Unanswerable.Add("Seltsam");
        var odd = await Add(_giro, -2_00, "2026-06-11", "Seltsam");
        var result = await Categorizer.RunAsync();

        Assert.Equal((1, 0, (string?)null), (result.Unclear, result.Left, result.Error));
        Assert.Equal(((string?)null, CategorySource.Unclear), await CategoryOf(odd));
    }

    [Fact]
    public async Task No_usable_answer_at_all_is_a_setup_error_and_keeps_the_bookings_open()
    {
        await SeedAccounts();
        _claude.Unanswerable.UnionWith(["A", "B", "C", "D", "E"]);
        foreach (var name in new[] { "A", "B", "C", "D", "E" }) await Add(_giro, -1_00, "2026-06-10", name);

        var result = await Categorizer.RunAsync();

        Assert.StartsWith("Claude gibt keine verwertbaren Antworten", result.Error);
        Assert.Equal((0, 5), (result.Unclear, result.Left));
        Assert.True(_claude.Requests.Count <= 6, $"{_claude.Requests.Count} requests");
    }

    [Fact]
    public async Task A_batch_claude_cannot_answer_is_split_and_does_not_hold_up_the_rest()
    {
        await SeedAccounts();
        _claude.ByCounterparty["REWE"] = "Lebensmittel";
        _claude.ByCounterparty["Kino"] = "Freizeit & Reisen";
        _claude.ByCounterparty["Bäcker"] = "Lebensmittel";
        _claude.Unanswerable.Add("Seltsam");
        var rewe = await Add(_giro, -1_00, "2026-06-14", "REWE");
        var odd = await Add(_giro, -2_00, "2026-06-13", "Seltsam");
        var cinema = await Add(_giro, -3_00, "2026-06-12", "Kino");
        var bakery = await Add(_giro, -4_00, "2026-06-11", "Bäcker");

        var result = await Categorizer.RunAsync();

        Assert.Equal((2 + 1, 1, 0, (string?)null), (result.ByClaude, result.Unclear, result.Left, result.Error));
        Assert.Equal(((string?)null, CategorySource.Unclear), await CategoryOf(odd));
        Assert.Equal(("Lebensmittel", CategorySource.Ai), await CategoryOf(rewe));
        Assert.Equal(("Freizeit & Reisen", CategorySource.Ai), await CategoryOf(cinema));
        Assert.Equal(("Lebensmittel", CategorySource.Ai), await CategoryOf(bakery));
    }

    [Fact]
    public async Task Default_categories_do_not_come_back_once_deleted()
    {
        foreach (var category in await Categories.GetCategoriesAsync()) await Categories.DeleteCategoryAsync(category.Id);

        await Categories.SeedAsync();

        Assert.Empty(await Categories.GetCategoriesAsync());
    }

    [Fact]
    public async Task Claude_sorts_new_bookings_in_batches_and_leaves_transfers_and_pending_out()
    {
        await SeedAccounts();
        _claude.ByCounterparty["REWE"] = "Lebensmittel";
        _claude.ByCounterparty["Arbeitgeber GmbH"] = "Einkommen";
        _claude.ByCounterparty["Kiosk"] = ICategoryClassifier.Unclear;
        _claude.ByCounterparty["Seltsam"] = "Gibt es nicht";
        var rewe = await Add(_giro, -12_34, "2026-06-10", "REWE", purpose: "Einkauf");
        var salary = await Add(_giro, 2500_00, "2026-06-01", "Arbeitgeber GmbH");
        var kiosk = await Add(_giro, -3_00, "2026-06-11", "Kiosk");
        var odd = await Add(_giro, -1_00, "2026-06-12", "Seltsam");
        var transfer = await Add(_giro, -100_00, "2026-06-12", "Tagesgeld", transferTo: _savings);
        var pending = await Add(_giro, -5_00, "2026-06-14", "REWE", pending: true);

        var result = await Categorizer.RunAsync();

        Assert.Equal((0, 2, 1, 1, (string?)null), (result.ByRule, result.ByClaude, result.Unclear, result.Left, result.Error));
        Assert.Equal([2, 2], _claude.Requests.Select(r => r.Count)); // BatchSize 2, four open bookings
        Assert.DoesNotContain(_claude.Requests.SelectMany(r => r), i => i.Id == transfer || i.Id == pending);
        Assert.Equal(("Lebensmittel", CategorySource.Ai), await CategoryOf(rewe));
        Assert.Equal(("Einkommen", CategorySource.Ai), await CategoryOf(salary));
        Assert.Equal(((string?)null, CategorySource.Unclear), await CategoryOf(kiosk));
        Assert.Equal(((string?)null, CategorySource.None), await CategoryOf(odd)); // asked again next time

        _claude.Requests.Clear();
        await Categorizer.RunAsync();
        Assert.Equal([odd], _claude.Requests.SelectMany(r => r).Select(i => i.Id));
    }

    [Fact]
    public async Task Claude_gets_no_iban_and_no_account()
    {
        await SeedAccounts();
        await Add(_giro, -12_34, "2026-06-10", "REWE", purpose: "Einkauf", iban: "DE02120300000000202051");

        await Categorizer.RunAsync();

        var item = Assert.Single(_claude.Requests[0]);
        Assert.Equal(("REWE", "Einkauf", -12.34m), (item.Counterparty, item.Purpose, item.Amount));
        var prompt = ClaudeCategoryClassifier.Prompt([new("Lebensmittel", null)], [item]);
        Assert.DoesNotContain("DE02", prompt);
        Assert.Contains("\"counterparty\":\"REWE\"", prompt);
    }

    [Fact]
    public async Task Failure_keeps_the_bookings_open_for_the_next_run()
    {
        await SeedAccounts();
        await Add(_giro, -12_34, "2026-06-10", "REWE");
        _claude.FailWith = new HttpRequestException("overloaded");

        var result = await Categorizer.RunAsync();

        Assert.Equal(("overloaded", 1), (result.Error, result.Left));
        _claude.FailWith = null;
        _claude.ByCounterparty["REWE"] = "Lebensmittel";
        Assert.Equal(0, (await Categorizer.RunAsync()).Left);
    }

    [Fact]
    public async Task Without_api_key_only_rules_sort()
    {
        await SeedAccounts();
        _claude.IsConfigured = false;
        var first = await Add(_giro, -9_99, "2026-06-01", "Netflix");
        await Categories.SetCategoryAsync(first, await Id("Abos & Mitgliedschaften"), remember: true);
        var second = await Add(_giro, -9_99, "2026-07-01", "NETFLIX 4711");

        var result = await Categorizer.RunAsync();

        Assert.Empty(_claude.Requests);
        Assert.Equal(("Abos & Mitgliedschaften", CategorySource.Rule), await CategoryOf(second));
        Assert.Equal(0, result.Left);
    }

    [Fact]
    public async Task Correction_becomes_a_rule_for_the_same_counterparty_and_direction()
    {
        await SeedAccounts();
        _claude.ByCounterparty["Amazon"] = "Shopping";
        var bought = await Add(_giro, -30_00, "2026-06-01", "Amazon");
        var boughtAgain = await Add(_giro, -15_00, "2026-06-05", "AMAZON 1234");
        var refund = await Add(_giro, 30_00, "2026-06-08", "Amazon");
        var chosen = await Add(_giro, -50_00, "2026-06-09", "Amazon");
        await Categorizer.RunAsync();
        await Categories.SetCategoryAsync(chosen, await Id("Freizeit & Reisen"), remember: false);

        await Categories.SetCategoryAsync(bought, await Id("Spenden & Geschenke"), remember: true);

        Assert.Equal(("Spenden & Geschenke", CategorySource.User), await CategoryOf(bought));
        Assert.Equal(("Spenden & Geschenke", CategorySource.Rule), await CategoryOf(boughtAgain));
        Assert.Equal(("Shopping", CategorySource.Ai), await CategoryOf(refund)); // other direction
        Assert.Equal(("Freizeit & Reisen", CategorySource.User), await CategoryOf(chosen)); // the user's own choice
        var rule = Assert.Single(await Categories.GetRulesAsync());
        Assert.Equal(("amazon", false, "Amazon", "Spenden & Geschenke"), (rule.Counterparty, rule.Incoming, rule.Label, rule.Category.Name));

        // A new booking of that counterparty: the rule, not Claude.
        _claude.Requests.Clear();
        var later = await Add(_giro, -8_00, "2026-07-01", "Amazon");
        await Categorizer.RunAsync();
        Assert.Equal(("Spenden & Geschenke", CategorySource.Rule), await CategoryOf(later));
        Assert.Empty(_claude.Requests);

        // Deleting the rule sends its bookings back to Claude.
        await Categories.DeleteRuleAsync(rule.Id);
        Assert.Equal(((string?)null, CategorySource.None), await CategoryOf(boughtAgain));
        Assert.Equal(("Spenden & Geschenke", CategorySource.User), await CategoryOf(bought));
    }

    [Fact]
    public async Task A_choice_made_while_claude_is_asked_is_kept()
    {
        await SeedAccounts();
        _claude.ByCounterparty["Kino"] = "Freizeit & Reisen";
        _claude.ByCounterparty["Bäcker"] = "Lebensmittel";
        var cinema = await Add(_giro, -12_00, "2026-06-10", "Kino");
        var bakery = await Add(_giro, -3_00, "2026-06-11", "Bäcker");
        var gifts = await Id("Spenden & Geschenke");
        var food = await Id("Lebensmittel");
        _claude.WhileAsking = async () =>
        {
            await Categories.SetCategoryAsync(cinema, gifts, remember: false);
            await Categories.DeleteCategoryAsync(food);
        };

        var result = await Categorizer.RunAsync();

        Assert.Equal(("Spenden & Geschenke", CategorySource.User), await CategoryOf(cinema));
        Assert.Equal(((string?)null, CategorySource.None), await CategoryOf(bakery)); // its category is gone: open again
        Assert.Equal((0, (string?)null), (result.ByClaude, result.Error));
    }

    [Fact]
    public async Task No_category_is_a_choice_too()
    {
        await SeedAccounts();
        _claude.ByCounterparty["Amazon"] = "Shopping";
        var bought = await Add(_giro, -30_00, "2026-06-01", "Amazon");
        await Categorizer.RunAsync();

        await Categories.SetCategoryAsync(bought, null, remember: true);
        _claude.Requests.Clear();
        await Categorizer.RunAsync();

        Assert.Equal(((string?)null, CategorySource.User), await CategoryOf(bought));
        Assert.Empty(_claude.Requests);
        Assert.Empty(await Categories.GetRulesAsync());
    }

    [Fact]
    public async Task Failing_throughout_is_a_setup_error_even_for_a_model_that_answered_before()
    {
        await SeedAccounts();
        _claude.ByCounterparty["REWE"] = "Lebensmittel";
        await Add(_giro, -1_00, "2026-06-10", "REWE");
        await Categorizer.RunAsync();

        _claude.Unanswerable.UnionWith(["A", "B", "C", "D", "E"]);
        foreach (var name in new[] { "A", "B", "C", "D", "E" }) await Add(_giro, -1_00, "2026-06-11", name);
        var result = await Categorizer.RunAsync();

        Assert.StartsWith("Claude gibt keine verwertbaren Antworten", result.Error);
        Assert.Equal((0, 5), (result.Unclear, result.Left));
    }

    [Fact]
    public async Task A_second_run_does_not_wait_for_the_first()
    {
        await SeedAccounts();
        _claude.ByCounterparty["REWE"] = "Lebensmittel";
        await Add(_giro, -1_00, "2026-06-10", "REWE");
        CategorizeResult? second = null;
        _claude.WhileAsking = async () => second = await Categorizer.RunAsync(wait: false);

        await Categorizer.RunAsync();

        Assert.Equal(Categorizer.RunningError, second?.Error);
    }

    [Fact]
    public async Task The_users_choice_stays_when_a_booking_turns_out_a_transfer()
    {
        await SeedAccounts();
        var toSavings = await Add(_giro, -200_00, "2026-06-10", "Tagesgeld", iban: "DE89370400440532013000");
        var other = await Add(_giro, -300_00, "2026-06-11", "Tagesgeld", iban: "DE89370400440532013000");
        await Categories.SetCategoryAsync(toSavings, await Id("Sonstiges"), remember: false);
        await Categories.SetCategoryAsync(other, null, remember: false);

        await _server.Get<AccountService>().UpdateAsync(_savings.Id, null, AccountKind.Savings, "DE89 3704 0044 0532 0130 00");

        Assert.Equal(("Sonstiges", CategorySource.User), await CategoryOf(toSavings));
        Assert.Equal(((string?)null, CategorySource.User), await CategoryOf(other));
        // Hidden while it is a transfer.
        Assert.Empty(await _server.Get<TransactionQueries>().SearchAsync(null, 0, 10, categoryId: await Id("Sonstiges")));
    }

    [Fact]
    public async Task A_booking_that_turns_out_a_transfer_loses_its_category()
    {
        await SeedAccounts();
        _claude.ByCounterparty["Tagesgeld"] = "Sonstiges";
        var toSavings = await Add(_giro, -200_00, "2026-06-10", "Tagesgeld", iban: "DE89370400440532013000");
        await Categorizer.RunAsync();
        Assert.Equal(("Sonstiges", CategorySource.Ai), await CategoryOf(toSavings));

        await _server.Get<AccountService>().UpdateAsync(_savings.Id, null, AccountKind.Savings, "DE89 3704 0044 0532 0130 00");

        Assert.Equal(((string?)null, CategorySource.None), await CategoryOf(toSavings));
        var queries = _server.Get<TransactionQueries>();
        Assert.Empty(await queries.SearchAsync(null, 0, 10, categoryId: await Id("Sonstiges")));
        Assert.Equal(0, await Categorizer.CountOpenAsync());
    }

    [Fact]
    public async Task Deleting_a_category_sorts_its_bookings_again()
    {
        await SeedAccounts();
        _claude.ByCounterparty["Kino"] = "Freizeit & Reisen";
        var byClaude = await Add(_giro, -12_00, "2026-06-10", "Kino");
        var byUser = await Add(_giro, -20_00, "2026-06-11", "Theater");
        await Categorizer.RunAsync();
        await Categories.SetCategoryAsync(byUser, await Id("Freizeit & Reisen"), remember: false);

        await Categories.DeleteCategoryAsync(await Id("Freizeit & Reisen"));

        Assert.Equal(((string?)null, CategorySource.None), await CategoryOf(byClaude));
        Assert.Equal(((string?)null, CategorySource.User), await CategoryOf(byUser));
    }

    [Fact]
    public async Task Categories_are_validated_and_a_new_one_reopens_unclear_bookings()
    {
        await SeedAccounts();
        _claude.ByCounterparty["Tierarzt"] = ICategoryClassifier.Unclear;
        var vet = await Add(_giro, -80_00, "2026-06-10", "Tierarzt");
        await Categorizer.RunAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => Categories.SaveCategoryAsync(null, "Wohnen", null));
        await Assert.ThrowsAsync<ArgumentException>(() => Categories.SaveCategoryAsync(null, " ", null));
        await Assert.ThrowsAsync<ArgumentException>(() => Categories.SaveCategoryAsync(null, "?", null));
        var pets = await Categories.SaveCategoryAsync(null, " Haustier ", "Futter, Tierarzt");

        Assert.Equal(("Haustier", "Futter, Tierarzt"), (pets.Name, pets.Description));
        Assert.Equal(((string?)null, CategorySource.None), await CategoryOf(vet));
        var renamed = await Categories.SaveCategoryAsync(pets.Id, "Tiere", null);
        Assert.Equal(("Tiere", (string?)null), (renamed.Name, renamed.Description));
    }

    [Fact]
    public async Task Transactions_can_be_filtered_by_category()
    {
        await SeedAccounts();
        _claude.ByCounterparty["REWE"] = "Lebensmittel";
        await Add(_giro, -12_34, "2026-06-10", "REWE");
        await Add(_giro, -1_00, "2026-06-11", "Unbekannt");
        await Add(_giro, -100_00, "2026-06-12", "Tagesgeld", transferTo: _savings);
        await Categorizer.RunAsync();

        var queries = _server.Get<TransactionQueries>();
        Assert.Equal(["REWE"], (await queries.SearchAsync(null, 0, 10, categoryId: await Id("Lebensmittel"))).Select(t => t.CounterpartyName));
        Assert.Equal(["Unbekannt"], (await queries.SearchAsync(null, 0, 10, categoryId: TransactionQueries.WithoutCategory)).Select(t => t.CounterpartyName));

        var html = WebUtility.HtmlDecode(await _server.CreateClient().GetStringAsync("/transactions"));
        Assert.Contains("Lebensmittel", html);
        Assert.Contains("Unklar", html); // left out by Claude twice
        var settings = WebUtility.HtmlDecode(await _server.CreateClient().GetStringAsync("/settings"));
        Assert.Contains("Kategorien", settings);
        Assert.Contains("Restaurant & Café", settings);
    }

    [Theory]
    [InlineData("REWE Markt GmbH", "REWE MARKT GMBH 4711", true)]
    [InlineData("NETFLIX.COM", "Netflix.com 866-579-7172", true)]
    [InlineData("REWE", "EDEKA", false)]
    public void Counterparty_key_ignores_numbers_and_case(string a, string b, bool same) =>
        Assert.Equal(same, CounterpartyKey.For(a, null) == CounterpartyKey.For(b, null));

    [Fact]
    public void Payment_services_are_not_suggested_for_rules()
    {
        Assert.False(CounterpartyKey.SuggestRule(CounterpartyKey.For("PayPal Europe S.a.r.l. et Cie S.C.A", null)!));
        Assert.True(CounterpartyKey.SuggestRule(CounterpartyKey.For("Stadtwerke München", null)!));
        Assert.Equal("iban:DE02120300000000202051", CounterpartyKey.For(null, "DE02 1203 0000 0000 2020 51"));
        Assert.Null(CounterpartyKey.For("1234", null));
    }

    [Fact]
    public void Answers_for_ids_not_asked_are_dropped_and_unknown_names_left_to_the_categorizer()
    {
        ClassificationItem[] items = [new(1, -1m, "A", null, null), new(2, -1m, "B", null, null)];
        var parsed = ClaudeCategoryClassifier.Parse(
            """{"results":[{"id":1,"category":"Lebensmittel"},{"id":2,"category":"Erfunden","sure":false},{"id":3,"category":"Lebensmittel"}]}""",
            items);
        Assert.Equal(new Dictionary<int, CategoryAnswer> { [1] = "Lebensmittel", [2] = new("Erfunden", Sure: false) }, parsed);

        var schema = System.Text.Json.JsonSerializer.Serialize(ClaudeCategoryClassifier.Schema(["Lebensmittel", "Wohnen"]));
        Assert.Contains("\"enum\":[\"Lebensmittel\",\"Wohnen\",\"?\"]", schema);
        Assert.Contains("\"additionalProperties\":false", schema);
    }

    private async Task SeedAccounts()
    {
        await using var db = _server.Db();
        _giro = new Account { IdentificationHash = "g", Currency = "EUR", Name = "Girokonto" };
        _savings = new Account { IdentificationHash = "s", Currency = "EUR", Name = "Tagesgeld", Kind = AccountKind.Savings };
        db.Accounts.AddRange(_giro, _savings);
        await db.SaveChangesAsync();
    }

    private int _n;

    private async Task<int> Add(Account account, long minor, string date, string? counterparty, string? purpose = null,
        string? iban = null, Account? transferTo = null, bool pending = false)
    {
        await using var db = _server.Db();
        var t = new Transaction
        {
            AccountId = account.Id, ExternalId = $"ref:{_n++}", Currency = "EUR", AmountMinor = minor, BookingDate = DateOnly.Parse(date),
            CounterpartyName = counterparty, RemittanceInformation = purpose, CounterpartyIban = iban,
            TransferAccountId = transferTo?.Id, Status = pending ? TransactionStatus.Pending : TransactionStatus.Booked,
        };
        db.Transactions.Add(t);
        await db.SaveChangesAsync();
        return t.Id;
    }

    private async Task<int> Id(string category) => (await Categories.GetCategoriesAsync()).Single(c => c.Name == category).Id;

    private async Task<(string?, CategorySource)> CategoryOf(int transactionId)
    {
        await using var db = _server.Db();
        var t = await db.Transactions.Include(x => x.Category).SingleAsync(x => x.Id == transactionId);
        return (t.Category?.Name, t.CategorySource);
    }

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();
}

public sealed class CategorizerWorkerTests
{
    [Fact]
    public async Task Worker_sorts_what_the_sync_fetched()
    {
        var bank = new FakeBank();
        bank.Transactions["uid-1"] = [FakeBank.Debit("r1", "12.34", "2026-06-10", "REWE")];
        var claude = new FakeClassifier();
        claude.ByCounterparty["REWE"] = "Lebensmittel";
        var settings = new Dictionary<string, string>(BankConnectionTests.Configured) { ["FinanceManager:Sync:Enabled"] = "true" };
        await using var server = new TestServer(services: s =>
        {
            s.Replace(ServiceDescriptor.Singleton<IEnableBankingApi>(bank));
            s.Replace(ServiceDescriptor.Singleton<ICategoryClassifier>(claude));
        }, settings: settings);
        var http = server.CreateClient(new() { AllowAutoRedirect = false });

        await server.Get<BankConnectionService>().StartAsync("https://x/bank/callback");
        await http.GetAsync($"/bank/callback?code=c&state={bank.Authorizations[0].State}");

        for (var i = 0; i < 100; i++)
        {
            await using var db = server.Db();
            if (await db.Transactions.AnyAsync(t => t.CategorySource == CategorySource.Ai)) return;
            await Task.Delay(50);
        }
        Assert.Fail("Nothing categorised after the sync");
    }
}

public sealed class CategorizerSyncRequestTests
{
    [Fact]
    public async Task A_requested_sync_does_not_wait_for_a_long_claude_run()
    {
        var bank = new FakeBank();
        bank.Transactions["uid-1"] = [FakeBank.Debit("r1", "12.34", "2026-06-10", "REWE")];
        var claude = new FakeClassifier { Hang = true };
        var settings = new Dictionary<string, string>(BankConnectionTests.Configured) { ["FinanceManager:Sync:Enabled"] = "true" };
        await using var server = new TestServer(services: s =>
        {
            s.Replace(ServiceDescriptor.Singleton<IEnableBankingApi>(bank));
            s.Replace(ServiceDescriptor.Singleton<ICategoryClassifier>(claude));
        }, settings: settings);
        var http = server.CreateClient(new() { AllowAutoRedirect = false });
        await server.Get<BankConnectionService>().StartAsync("https://x/bank/callback");
        await http.GetAsync($"/bank/callback?code=c&state={bank.Authorizations[0].State}");

        // The first sync fetched the booking; sorting it now hangs.
        await claude.Hanging.Task.WaitAsync(TimeSpan.FromSeconds(10));
        server.Get<ISyncTrigger>().Request();

        for (var i = 0; i < 100; i++)
        {
            if (bank.TransactionRequests.Count >= 2) return;
            await Task.Delay(50);
        }
        Assert.Fail("The requested sync waited for the categorisation");
    }
}
