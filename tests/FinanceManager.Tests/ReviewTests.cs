using System.Net;
using FinanceManager.Web.Data;
using FinanceManager.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FinanceManager.Tests;

public sealed class ReviewTests : IAsyncDisposable
{
    // The test server's clock: 15 June 2026.
    private readonly FakeNamingModel _names = new();
    private readonly FakeClassifier _classifier = new();
    private readonly TestServer _server;
    private Account? _giro;
    private int _n;

    public ReviewTests() => _server = new TestServer(services: s =>
    {
        s.Replace(ServiceDescriptor.Singleton<INamingModel>(_names));
        s.Replace(ServiceDescriptor.Singleton<ICategoryClassifier>(_classifier));
    });

    private ReviewService Review => _server.Get<ReviewService>();

    [Fact]
    public async Task Nothing_open_shows_no_count_and_says_so()
    {
        var html = await Page();
        Assert.Contains("Nichts offen.", html);
        Assert.DoesNotContain("fm-count", html);
    }

    [Fact]
    public async Task An_unsure_name_is_one_question_per_spelling_and_confirmed_for_all_and_the_future()
    {
        _names.Names["XY 77"] = new("Kiosk am Eck", false, "", false);
        var a = await Add("XY 77", -3_00);
        var b = await Add("XY 77", -4_00);
        await Run();

        var html = await Page();
        Assert.Contains("dazu 1 weitere", html);
        // The bank's text and the guess in a part each.
        Assert.Contains("XY 77", Part(html, "known"));
        Assert.DoesNotContain("Kiosk am Eck", Part(html, "known"));
        Assert.Contains("Von Claude vermutet", Part(html, "guess"));
        Assert.Contains("Kiosk am Eck", Part(html, "guess"));
        Assert.Contains("fm-count", html);
        var item = Assert.Single((await Review.GetAsync()).Names);
        Assert.True(item.GoesForAll);
        Assert.Empty(item.AlsoKnownAs);

        await Review.ConfirmAsync(item);
        // Claude is not sure again: the spelling is answered.
        _names.Names["XY 78"] = new("Kiosk", false, "Zeitung", false);
        var later = await Add("XY 78", -5_00);
        await Run();

        Assert.Empty((await Review.GetAsync()).Names);
        Assert.Empty((await Review.GetSharedAsync()).Names);
        foreach (var id in new[] { a, b, later }) Assert.Equal("Kiosk am Eck", (await Get(id)).ShownName);
    }

    [Fact]
    public async Task A_joined_spelling_can_be_kept_apart()
    {
        _names.Names["EDEKA MUELLER"] = new("Edeka", false, "", true);
        _names.Names["E AKTIV 12"] = new("Edeka", false, "", false);
        var edeka = await Add("EDEKA MUELLER", -3_00);
        var other = await Add("E AKTIV 12", -4_00);
        await Run();

        var item = Assert.Single((await Review.GetAsync()).Names);
        Assert.Equal(["EDEKA MUELLER"], item.AlsoKnownAs);
        Assert.Contains("Getrennt führen", await Page());
        await Review.SeparateAsync(item);

        Assert.Empty((await Review.GetAsync()).Names);
        Assert.Equal(("Edeka", "E AKTIV"), ((await Get(edeka)).ShownName, (await Get(other)).ShownName));
        var later = await Add("E AKTIV 13", -5_00);
        await Run();
        Assert.Equal("E AKTIV", (await Get(later)).ShownName);
    }

    [Fact]
    public async Task Behind_a_payment_service_each_booking_is_its_own_question()
    {
        _names.Names["PayPal Europe"] = new("Vielleicht Steam", false, "", false);
        await Add("PayPal Europe", -3_00);
        await Add("PayPal Europe", -4_00);
        await Run();

        var items = (await Review.GetAsync()).Names;
        Assert.Equal(2, items.Count);
        Assert.All(items, i => Assert.False(i.GoesForAll));
        await Review.ConfirmAsync(items[0]);
        Assert.Single((await Review.GetAsync()).Names);
    }

    [Fact]
    public async Task A_guessed_category_counts_until_answered_and_the_answer_becomes_a_rule()
    {
        _classifier.ByCounterparty["Bastelbude"] = new CategoryAnswer("Shopping", Sure: false);
        var id = await Add("Bastelbude", -20_00);
        await Run();
        Assert.Equal(("Shopping", CategorySource.Guess), ((await Get(id)).Category!.Name, (await Get(id)).CategorySource));

        var item = Assert.Single((await Review.GetAsync()).Categories);
        var leisure = await Category("Freizeit & Reisen");
        Assert.True(item.GoesForAll(leisure));
        await Review.AnswerAsync(item, leisure);
        var later = await Add("Bastelbude", -30_00);
        await Run();

        Assert.Empty((await Review.GetAsync()).Categories);
        Assert.Equal((leisure, leisure), ((await Get(id)).CategoryId, (await Get(later)).CategoryId));
    }

    [Fact]
    public async Task A_category_question_shows_a_guessed_name_and_purpose_not_as_the_banks()
    {
        _names.Names["XY 77"] = new("Kiosk am Eck", false, "Zeitung", false);
        _classifier.ByCounterparty["XY 77"] = new CategoryAnswer("Shopping", Sure: false);
        await Add("XY 77", -3_00);
        await Run();

        var html = await Page();
        html = html[html.IndexOf("Welche Kategorie?", StringComparison.Ordinal)..];
        Assert.Contains("XY 77", Part(html, "known"));
        Assert.DoesNotContain("Kiosk am Eck", Part(html, "known"));
        Assert.DoesNotContain("Zeitung", Part(html, "known"));
        Assert.Contains("Shopping", Part(html, "guess"));
        Assert.Contains("„Kiosk am Eck“ ebenfalls nur vermutet", Part(html, "guess"));
    }

    [Fact]
    public async Task Without_a_guessed_name_the_banks_is_not_shown_as_a_guess()
    {
        _names.Names["XY 77"] = new("", false, "", false);
        await Add("XY 77", -3_00);
        await Run();

        var guess = Part(await Page(), "guess");
        Assert.Contains("Claude weiß es nicht", guess);
        Assert.DoesNotContain("XY 77", guess);
    }

    [Fact]
    public async Task Where_a_counterparty_sells_several_kinds_the_answer_goes_for_the_asked_bookings_only()
    {
        _classifier.ByCounterparty["AMAZON"] = "Shopping";
        var sure = await Add("AMAZON", -20_00);
        await Run();
        _classifier.ByCounterparty["AMAZON"] = new CategoryAnswer("Lebensmittel", Sure: false);
        var guess = await Add("AMAZON", -8_00);
        await Run();

        var item = Assert.Single((await Review.GetAsync()).Categories);
        Assert.False(item.GoesForAll(item.Latest.CategoryId));
        Assert.True(item.GoesForAll(await Category("Shopping")));
        await Review.AnswerAsync(item, item.Latest.CategoryId);

        Assert.Equal("Shopping", (await Get(sure)).Category!.Name);
        Assert.Equal(("Lebensmittel", CategorySource.User), ((await Get(guess)).Category!.Name, (await Get(guess)).CategorySource));
        await using var db = _server.Db();
        Assert.Empty(await db.CategoryRules.ToListAsync());
    }

    [Fact]
    public async Task A_booking_without_a_fitting_category_can_be_left_so_and_one_decided_meanwhile_stays()
    {
        _classifier.ByCounterparty["Tierarzt"] = ICategoryClassifier.Unclear;
        _classifier.ByCounterparty["Kiosk"] = ICategoryClassifier.Unclear;
        await Add("Tierarzt", -80_00);
        var kiosk = await Add("Kiosk", -8_00);
        await Run();
        var items = (await Review.GetAsync()).Categories;
        Assert.Equal(2, items.Count);
        Assert.Contains("Claude fand keine passende", await Page());

        var food = await Category("Lebensmittel");
        await _server.Get<CategoryService>().SetCategoryAsync(kiosk, food, remember: false);
        foreach (var item in items) await Review.AnswerAsync(item, null);

        Assert.Empty((await Review.GetAsync()).Categories);
        Assert.Equal(food, (await Get(kiosk)).CategoryId);
    }

    [Fact]
    public async Task A_new_category_leaves_the_guesses_as_they_are()
    {
        _classifier.ByCounterparty["Tierarzt"] = new CategoryAnswer("Gesundheit", Sure: false);
        var id = await Add("Tierarzt", -80_00);
        await Run();

        await _server.Get<CategoryService>().SaveCategoryAsync(null, "Haustiere", null);

        Assert.Equal(("Gesundheit", CategorySource.Guess), ((await Get(id)).Category?.Name, (await Get(id)).CategorySource));
    }

    [Theory]
    [InlineData("Claude Code")]
    [InlineData("Claude-Abo")]
    public async Task A_more_precise_name_of_a_subscription_is_taken_or_left(string answer)
    {
        _names.Titles["ANTHROPIC"] = new("Claude-Abo", "Claude Code");
        foreach (var date in new[] { "2026-03-10", "2026-04-10", "2026-05-10" }) await Add("ANTHROPIC", -18_00, date);
        await Run();
        var html = await Page();
        html = html[html.IndexOf("Wofür ist diese Zahlung?", StringComparison.Ordinal)..];
        Assert.Contains("Claude-Abo", Part(html, "known"));
        Assert.DoesNotContain("Claude Code", Part(html, "known"));
        Assert.Contains("Claude Code", Part(html, "guess"));

        await Review.AnswerAsync(Assert.Single((await Review.GetAsync()).Subscriptions), answer);

        Assert.Empty((await Review.GetAsync()).Subscriptions);
        Assert.Equal(answer, Assert.Single(await _server.Get<RecurringPayments>().FindAsync()).Title);
    }

    [Fact]
    public async Task A_payment_shows_a_guessed_counterparty_as_a_guess_until_the_spelling_is_known()
    {
        _names.Names["XY 77"] = new("Kiosk am Eck", false, "", false);
        _names.Titles["Kiosk am Eck"] = new("Abo", "Zeitungsabo");
        foreach (var date in new[] { "2026-03-10", "2026-04-10", "2026-05-10" }) await Add("XY 77", -18_00, date);
        await Run();
        Assert.True(Assert.Single((await Review.GetAsync()).Subscriptions).LabelUnsure);

        var html = await Page();
        html = html[html.IndexOf("Wofür ist diese Zahlung?", StringComparison.Ordinal)..];
        Assert.Contains("XY 77", Part(html, "known"));
        Assert.DoesNotContain("Kiosk am Eck", Part(html, "known"));
        Assert.Contains("„Kiosk am Eck“ ebenfalls nur vermutet", Part(html, "guess"));

        await Review.ConfirmAsync(Assert.Single((await Review.GetAsync()).Names));
        Assert.False(Assert.Single((await Review.GetAsync()).Subscriptions).LabelUnsure);
    }

    [Fact]
    public async Task An_answer_from_an_outdated_page_neither_replaces_a_choice_nor_makes_a_rule()
    {
        _classifier.ByCounterparty["Bastelbude"] = new CategoryAnswer("Shopping", Sure: false);
        var id = await Add("Bastelbude", -20_00);
        await Run();
        var item = Assert.Single((await Review.GetAsync()).Categories);
        var leisure = await Category("Freizeit & Reisen");
        await _server.Get<CategoryService>().SetCategoryAsync(id, leisure, remember: false);

        await Review.AnswerAsync(item, item.Latest.CategoryId);

        Assert.Equal(leisure, (await Get(id)).CategoryId);
        await using var db = _server.Db();
        Assert.Empty(await db.CategoryRules.ToListAsync());
    }

    [Fact]
    public async Task A_guess_beside_a_booking_no_category_fits_makes_no_rule()
    {
        _classifier.ByCounterparty["AMAZON"] = new CategoryAnswer("Shopping", Sure: false);
        await Add("AMAZON", -20_00);
        await Run();
        _classifier.ByCounterparty["AMAZON"] = ICategoryClassifier.Unclear;
        var unclear = await Add("AMAZON", -8_00);
        await Run();
        var items = (await Review.GetAsync()).Categories;
        Assert.Equal(2, items.Count);

        var guess = items.Single(i => i.Latest.CategoryId is not null);
        Assert.False(guess.GoesForAll(guess.Latest.CategoryId));
        await Review.AnswerAsync(guess, guess.Latest.CategoryId);

        Assert.Equal(CategorySource.Unclear, (await Get(unclear)).CategorySource);
        Assert.Single((await Review.GetAsync()).Categories);
    }

    [Fact]
    public async Task A_failed_answer_leaves_the_question_open()
    {
        _classifier.ByCounterparty["Bastelbude"] = new CategoryAnswer("Shopping", Sure: false);
        await Add("Bastelbude", -20_00);
        await Run();
        var item = Assert.Single((await Review.GetAsync()).Categories);

        // A category deleted meanwhile.
        await Assert.ThrowsAsync<DbUpdateException>(() => Review.AnswerAsync(item, 9999));

        Assert.Single((await Review.GetAsync()).Categories);
    }

    [Fact]
    public async Task Confirming_a_name_does_not_override_a_payment_service_found_meanwhile()
    {
        _names.Names["XY 77"] = new("Kiosk am Eck", false, "", false);
        await Add("XY 77", -3_00);
        await Run();
        var item = Assert.Single((await Review.GetAsync()).Names);
        _names.Names["XY 78"] = new("Shop B", false, "", true, ViaService: true);
        var other = await Add("XY 78", -4_00);
        await Run();

        await Review.ConfirmAsync(item);

        Assert.Equal("Shop B", (await Get(other)).ShownName);
        Assert.False(await _server.Get<NameService>().GoesForAllAsync("xy"));
        Assert.Empty((await Review.GetAsync()).Names);
    }

    [Fact]
    public async Task A_known_spelling_is_no_question()
    {
        _names.Names["ALDI"] = new("Aldi", false, "", true);
        _classifier.ByCounterparty["ALDI"] = new CategoryAnswer("Shopping", Sure: false);
        var id = await Add("ALDI", -3_00);
        await Run();
        // As stored before, when an unsure purpose was marked as well.
        await using (var db = _server.Db())
            await db.Transactions.Where(t => t.Id == id).ExecuteUpdateAsync(s => s.SetProperty(t => t.NamingUnsure, true));

        Assert.Empty((await Review.GetAsync()).Names);
        Assert.False(Assert.Single((await Review.GetAsync()).Categories).NameUnsure);
    }

    [Fact]
    public async Task Another_kind_that_came_in_meanwhile_keeps_the_answer_from_becoming_a_rule()
    {
        _classifier.ByCounterparty["AMAZON"] = new CategoryAnswer("Shopping", Sure: false);
        await Add("AMAZON", -20_00);
        await Run();
        var item = Assert.Single((await Review.GetAsync()).Categories);
        Assert.True(item.GoesForAll(item.Latest.CategoryId));
        _classifier.ByCounterparty["AMAZON"] = new CategoryAnswer("Lebensmittel", Sure: false);
        var later = await Add("AMAZON", -8_00);
        await Run();

        await Review.AnswerAsync(item, item.Latest.CategoryId);

        Assert.Equal(("Lebensmittel", CategorySource.Guess), ((await Get(later)).Category!.Name, (await Get(later)).CategorySource));
    }

    [Fact]
    public async Task An_old_guess_gives_way_to_the_known_spelling()
    {
        _names.Names["XY 77"] = new("Kiosk am Eck", false, "", false);
        var guess = await Add("XY 77", -3_00);
        await Run();
        await using (var db = _server.Db())
        {
            db.CounterpartyAliases.Add(new CounterpartyAlias { Key = "xy", Counterparty = new Counterparty { Name = "Späti" } });
            await db.SaveChangesAsync();
        }

        await Run();

        Assert.Equal(("Späti", false), ((await Get(guess)).ShownName, (await Get(guess)).NamingUnsure));
    }

    [Fact]
    public async Task A_guess_is_settled_once_Claude_knows_the_spelling()
    {
        _names.Names["XY 77"] = new("Kiosk am Eck", false, "", false);
        _names.Names["XY 79"] = new("Späti", false, "", true);
        var guess = await Add("XY 77", -3_00);
        await Run();
        Assert.Single((await Review.GetAsync()).Names);
        await Add("XY 79", -4_00);

        await Run();

        Assert.Empty((await Review.GetAsync()).Names);
        Assert.Equal("Späti", (await Get(guess)).ShownName);
    }

    [Fact]
    public async Task Pages_and_menus_share_one_reading_until_something_changes()
    {
        _classifier.ByCounterparty["Bastelbude"] = new CategoryAnswer("Shopping", Sure: false);
        await Add("Bastelbude", -20_00);
        await Run();

        var first = await Review.GetSharedAsync();
        Assert.Same(first, await Review.GetSharedAsync());
        await Review.AnswerAsync(Assert.Single(first.Categories), null);

        Assert.Equal(0, (await Review.GetSharedAsync()).Count);
    }

    [Fact]
    public async Task Bookings_before_the_start_date_are_no_question()
    {
        _names.Names["XY 77"] = new("Kiosk am Eck", false, "", false);
        _classifier.ByCounterparty["XY 77"] = new CategoryAnswer("Shopping", Sure: false);
        await Add("XY 77", -3_00, "2026-03-01");
        await Run();
        Assert.Equal(2, (await Review.GetAsync()).Count);

        await _server.Get<StartDateService>().SetAsync(new DateOnly(2026, 4, 1));

        Assert.Equal(0, (await Review.GetAsync()).Count);
    }

    private async Task Run()
    {
        await _server.Get<Namer>().RunAsync();
        await _server.Get<Categorizer>().RunAsync();
    }

    private async Task<string> Page() => WebUtility.HtmlDecode(await _server.CreateClient().GetStringAsync("/review"));

    /// <summary>The first card's part with what is certain ("known") or with what Claude guessed ("guess").</summary>
    private static string Part(string html, string name)
    {
        var start = html.IndexOf($"<section class=\"fm-review-{name}\"", StringComparison.Ordinal);
        Assert.True(start >= 0);
        return html[start..html.IndexOf("</section>", start, StringComparison.Ordinal)];
    }

    private async Task<int> Category(string name)
    {
        await using var db = _server.Db();
        return (await db.Categories.SingleAsync(c => c.Name == name)).Id;
    }

    private async Task<Transaction> Get(int id)
    {
        await using var db = _server.Db();
        return await db.Transactions.AsNoTracking().Include(t => t.Counterparty).Include(t => t.Category).SingleAsync(t => t.Id == id);
    }

    private async Task<int> Add(string counterparty, long minor, string date = "2026-06-10")
    {
        await using var db = _server.Db();
        if (_giro is null)
        {
            _giro = new Account { IdentificationHash = "g", Currency = "EUR", Name = "Girokonto" };
            db.Accounts.Add(_giro);
            await db.SaveChangesAsync();
        }
        var t = new Transaction
        {
            AccountId = _giro.Id, ExternalId = $"ref:{_n++}", Currency = "EUR", AmountMinor = minor, BookingDate = DateOnly.Parse(date),
            CounterpartyName = counterparty, Status = TransactionStatus.Booked,
        };
        db.Transactions.Add(t);
        await db.SaveChangesAsync();
        return t.Id;
    }

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();
}
