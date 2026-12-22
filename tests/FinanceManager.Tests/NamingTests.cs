using System.Net;
using FinanceManager.Web.Data;
using FinanceManager.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FinanceManager.Tests;

/// <summary>Plays Claude: names by the bank's counterparty or, first, its purpose.</summary>
public sealed class FakeNamingModel : INamingModel
{
    public bool IsConfigured { get; set; } = true;
    public Dictionary<string, BookingName> Names { get; } = [];
    public Dictionary<string, SubscriptionTitle> Titles { get; } = [];
    public List<IReadOnlyList<NamingItem>> Requests { get; } = [];
    public List<IReadOnlyList<SubscriptionItem>> SubscriptionRequests { get; } = [];
    public HashSet<string> Unanswerable { get; } = [];
    public Func<Task>? WhileAsking { get; set; }
    public Func<Task>? WhileAskingSubscriptions { get; set; }

    public async Task<IReadOnlyDictionary<int, BookingName>> NameBookingsAsync(IReadOnlyList<string> counterparties, IReadOnlyList<NamingItem> items,
        CancellationToken ct)
    {
        Requests.Add(items);
        if (WhileAsking is { } during) await during();
        if (items.Any(i => Unanswerable.Contains(i.Counterparty ?? ""))) throw new ClassifierAnswerException("declined");
        return items.Select(i => (i.Id, Name: Names.GetValueOrDefault(i.Purpose ?? "") ?? Names.GetValueOrDefault(i.Counterparty ?? "")))
            .Where(i => i.Name is not null).ToDictionary(i => i.Id, i => i.Name!);
    }

    public async Task<IReadOnlyDictionary<int, SubscriptionTitle>> NameSubscriptionsAsync(IReadOnlyList<SubscriptionItem> items, CancellationToken ct)
    {
        SubscriptionRequests.Add(items);
        if (WhileAskingSubscriptions is { } during) await during();
        if (items.Any(i => Unanswerable.Contains(i.Counterparty))) throw new ClassifierAnswerException("declined");
        return items.Where(i => Titles.ContainsKey(i.Counterparty)).ToDictionary(i => i.Id, i => Titles[i.Counterparty]);
    }
}

public sealed class NamingTests : IAsyncDisposable
{
    // The test server's clock: 15 June 2026.
    private readonly FakeNamingModel _model = new();
    private readonly TestServer _server;
    private Account? _giro;
    private int _n;

    public NamingTests() => _server = new TestServer(services: s => s.Replace(ServiceDescriptor.Singleton<INamingModel>(_model)));

    private Namer Namer => _server.Get<Namer>();
    private NameService Names => _server.Get<NameService>();

    [Fact]
    public async Task Different_spellings_and_ibans_become_one_counterparty_and_the_banks_texts_stay()
    {
        _model.Names["EDEKA MUELLER SAGT DANKE 12"] = new("Edeka", false, "Einkauf", true);
        _model.Names["E-CENTER NORD"] = new("edeka", false, "", true);
        var a = await Add("EDEKA MUELLER SAGT DANKE 12", "Kartenzahlung", -10_00, iban: "DE89370400440532013000");
        var b = await Add("E-CENTER NORD", "Karte 2", -20_00, iban: "DE02120300000000202051");

        await Namer.RunAsync();

        var (first, second) = (await Get(a), await Get(b));
        Assert.Equal(first.CounterpartyId, second.CounterpartyId);
        Assert.Equal(("Edeka", "Einkauf"), (first.ShownName, first.ShownPurpose));
        Assert.Equal(("EDEKA MUELLER SAGT DANKE 12", "Kartenzahlung"), (first.CounterpartyName, first.RemittanceInformation));
        Assert.Equal("Karte 2", second.ShownPurpose); // nothing better known
        // Shown on the page, found by both names, asked only once.
        Assert.Contains("Edeka", WebUtility.HtmlDecode(await _server.CreateClient().GetStringAsync("/transactions")));
        var queries = _server.Get<TransactionQueries>();
        Assert.Equal(2, (await queries.SearchAsync("edeka", 0, 10)).Count);
        Assert.Single(await queries.SearchAsync("e-center", 0, 10));
        await Namer.RunAsync();
        Assert.Single(_model.Requests);
    }

    [Fact]
    public async Task A_known_spelling_keeps_its_counterparty_and_names_pending_bookings()
    {
        _model.Names["REWE 1"] = new("Rewe", false, "Einkauf", true);
        _model.Names["REWE 2"] = new("Rewe Markt", false, "Einkauf", true);
        await Add("REWE 1", null, -10_00);
        await Namer.RunAsync();
        var later = await Add("REWE 2", null, -11_00);
        var pending = await Add("REWE 3", null, -12_00, pending: true);

        await Namer.RunAsync();

        Assert.Equal("Rewe", (await Get(later)).ShownName);
        Assert.Equal("Rewe", (await Get(pending)).ShownName);
        Assert.Equal("Rewe", Assert.Single(_model.Requests[1]).Known); // the pending one was not asked for
    }

    [Fact]
    public async Task Merchants_behind_a_payment_service_are_told_apart_and_guesses_are_not_learnt()
    {
        _model.Names["Spotify"] = new("Spotify", false, "Musik-Abo", true);
        _model.Names["Steam"] = new("Steam", false, "Spiel", true);
        _model.Names["XY 77"] = new("Kiosk am Eck", false, "", false);
        var spotify = await Add("PayPal Europe", "Spotify", -10_00);
        var steam = await Add("PayPal Europe", "Steam", -20_00);
        var unsure = await Add("XY 77", null, -3_00);

        await Namer.RunAsync();

        Assert.Equal(("Spotify", "Steam"), ((await Get(spotify)).ShownName, (await Get(steam)).ShownName));
        Assert.Equal(("Kiosk am Eck", true), ((await Get(unsure)).ShownName, (await Get(unsure)).NamingUnsure));
        await using var db = _server.Db();
        Assert.Empty(await db.CounterpartyAliases.ToListAsync());
    }

    [Fact]
    public async Task A_correction_goes_for_the_spelling_and_is_never_overwritten()
    {
        _model.Names["EDEKA MUELLER"] = new("Edeka Müller", false, "Einkauf", true);
        var a = await Add("EDEKA MUELLER", "K1", -10_00);
        var b = await Add("EDEKA MUELLER", "K2", -11_00);
        await Namer.RunAsync();

        await Names.SaveAsync(a, "Edeka", "Wocheneinkauf");
        var c = await Add("EDEKA MUELLER", "K3", -12_00);
        await Namer.RunAsync();

        Assert.Equal(("Edeka", "Wocheneinkauf"), ((await Get(a)).ShownName, (await Get(a)).ShownPurpose));
        Assert.Equal(("Edeka", "Einkauf"), ((await Get(b)).ShownName, (await Get(b)).ShownPurpose));
        Assert.Equal("Edeka", (await Get(c)).ShownName);
        await using var db = _server.Db();
        Assert.Equal("Edeka", (await db.Counterparties.SingleAsync()).Name); // the old one is gone
    }

    [Fact]
    public async Task What_the_user_enters_while_Claude_is_asked_stays()
    {
        _model.Names["ALDI"] = new("Aldi", false, "Einkauf", true);
        var id = await Add("ALDI", null, -10_00);
        _model.WhileAsking = () => Names.SaveAsync(id, "Aldi Süd", "Getränke");

        await Namer.RunAsync();

        Assert.Equal(("Aldi Süd", "Getränke"), ((await Get(id)).ShownName, (await Get(id)).ShownPurpose));
        await using var db = _server.Db();
        Assert.Equal("Aldi Süd", (await db.Counterparties.SingleAsync()).Name);
        await Namer.RunAsync();
        Assert.Single(_model.Requests); // nothing left to ask
    }

    [Fact]
    public async Task A_booking_Claude_cannot_answer_keeps_the_banks_text_and_does_not_hold_up_the_others()
    {
        _model.Names["REWE"] = new("Rewe", false, "Einkauf", true);
        _model.Unanswerable.Add("BAD");
        var bad = await Add("BAD", null, -10_00);
        var good = await Add("REWE", null, -10_00);

        await Namer.RunAsync();
        var requests = _model.Requests.Count;
        await Namer.RunAsync();

        Assert.Equal(("BAD", "Rewe"), ((await Get(bad)).ShownName, (await Get(good)).ShownName));
        Assert.Equal(requests, _model.Requests.Count);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public async Task A_lone_failure_is_given_up_only_once_Claude_is_known_to_work(bool answeredBefore, int requests)
    {
        if (answeredBefore)
        {
            await using var db = _server.Db();
            db.Settings.Add(new AppSetting { Key = Categorizer.AnsweredKey, Value = new ClaudeOptions().Model });
            await db.SaveChangesAsync();
        }
        _model.Unanswerable.Add("BAD");
        await Add("BAD", null, -10_00);

        await Namer.RunAsync();
        await Namer.RunAsync();

        Assert.Equal(requests, _model.Requests.Count);
    }

    [Fact]
    public async Task A_recurring_payment_Claude_cannot_name_is_asked_once_and_can_be_named_by_the_user()
    {
        _model.Unanswerable.Add("BAD");
        _model.Titles["Netflix"] = new("Netflix-Abo", "");
        foreach (var date in new[] { "2026-03-10", "2026-04-10", "2026-05-10" })
            foreach (var name in new[] { "BAD", "Netflix", "Strom" }) await Add(name, null, -18_00, date);
        await Namer.RunAsync();
        var requests = _model.SubscriptionRequests.Count;
        await Namer.RunAsync();

        Assert.Equal(requests, _model.SubscriptionRequests.Count);
        var payments = await _server.Get<RecurringPayments>().FindAsync();
        Assert.Equal(["BAD", "Netflix-Abo", "Strom"], payments.Select(p => p.ShownTitle).Order());

        await Names.RenameSubscriptionAsync(payments.Single(p => p.Label == "Strom"), "Stromabschlag");
        Assert.Contains("Stromabschlag", (await _server.Get<RecurringPayments>().FindAsync()).Select(p => p.Title));
    }

    [Fact]
    public async Task Only_what_the_user_changed_is_saved()
    {
        _model.Names["REWE 1"] = new("Rewe", false, "Einkauf", true);
        var a = await Add("REWE 1", "K1", -10_00);
        var b = await Add("REWE 1", "K2", -10_00);
        await Namer.RunAsync();

        await Names.SaveAsync(a, null, "Getränke");
        await Names.SaveAsync(b, "REWE City", null);

        Assert.Equal(("REWE City", "Getränke"), ((await Get(a)).ShownName, (await Get(a)).ShownPurpose));
        Assert.Equal(("REWE City", "Einkauf"), ((await Get(b)).ShownName, (await Get(b)).ShownPurpose));
        await Names.SaveAsync(b, "", "");
        Assert.Equal(("REWE 1", "K2"), ((await Get(b)).ShownName, (await Get(b)).ShownPurpose));
    }

    [Fact]
    public async Task Counterparties_nothing_goes_by_are_removed()
    {
        _model.Names["XY"] = new("Vermutung", false, "", false);
        var id = await Add("XY", null, -10_00);
        await Namer.RunAsync();
        await using (var db = _server.Db())
            await db.Transactions.Where(t => t.Id == id).ExecuteUpdateAsync(s => s.SetProperty(t => t.CounterpartyId, (int?)null));

        await Namer.RunAsync();

        await using var after = _server.Db();
        Assert.Empty(await after.Counterparties.ToListAsync());
    }

    [Fact]
    public async Task A_payment_service_Claude_recognises_names_each_booking_by_itself()
    {
        _model.Names["Mollie"] = new("Shop A", false, "", true); // first taken for the merchant itself
        _model.Names["Bestellung B"] = new("Shop B", false, "", true, ViaService: true);
        _model.Names["Bestellung C"] = new("Shop C", false, "", true, ViaService: true);
        var a = await Add("Mollie", null, -10_00);
        await Namer.RunAsync();
        var b = await Add("Mollie", "Bestellung B", -10_00);
        await Namer.RunAsync();
        var c = await Add("Mollie", "Bestellung C", -10_00);
        await Namer.RunAsync();

        Assert.Equal(("Shop A", "Shop B", "Shop C"), ((await Get(a)).ShownName, (await Get(b)).ShownName, (await Get(c)).ShownName));
        Assert.Null(_model.Requests[^1].Single().Known);
        Assert.False(await Names.GoesForAllAsync("mollie"));
        await Names.SaveAsync(c, "Laden C", null);
        Assert.Equal(("Shop B", "Laden C"), ((await Get(b)).ShownName, (await Get(c)).ShownName));
        // No payment service after all, says the user.
        await Names.SaveAsync(c, "Laden C", null, forAll: true);
        Assert.Equal(("Laden C", "Laden C"), ((await Get(a)).ShownName, (await Get(b)).ShownName));
        Assert.True(await Names.GoesForAllAsync("mollie"));
    }

    [Theory]
    [InlineData("PayPal Europe")]
    [InlineData("Unzer")]
    public async Task The_first_booking_of_a_payment_service_is_named_and_its_spelling_not_tied_to_the_merchant(string service)
    {
        _model.Names["Bestellung A"] = new("Shop A", false, "", true, ViaService: true);
        _model.Names["Bestellung B"] = new("Shop B", false, "", false, ViaService: true);
        var a = await Add(service, "Bestellung A", -10_00);
        var b = await Add(service, "Bestellung B", -11_00);

        await Namer.RunAsync();

        Assert.Equal(("Shop A", "Shop B"), ((await Get(a)).ShownName, (await Get(b)).ShownName));
        Assert.False(await Names.GoesForAllAsync(service.ToLowerInvariant()));
    }

    [Fact]
    public async Task A_general_text_first_taken_for_one_merchant_is_not_tied_to_it()
    {
        foreach (var name in new[] { "Rewe", "Aldi", "Lidl" }) _model.Names["Einkauf " + name] = new(name, false, "Einkauf", true);
        var rewe = await Add("Kartenzahlung", "Einkauf Rewe", -10_00);
        await Namer.RunAsync();
        var aldi = await Add("Kartenzahlung", "Einkauf Aldi", -11_00);
        var lidl = await Add("Kartenzahlung", "Einkauf Lidl", -12_00);

        await Namer.RunAsync();

        Assert.Equal(("Rewe", "Aldi", "Lidl"), ((await Get(rewe)).ShownName, (await Get(aldi)).ShownName, (await Get(lidl)).ShownName));
        Assert.False(await Names.GoesForAllAsync("kartenzahlung"));
    }

    [Fact]
    public async Task A_wrongly_learnt_spelling_is_learnt_anew()
    {
        _model.Names["REWE MARKT"] = new("Lieferando", false, "", true);
        await Add("REWE MARKT", null, -10_00);
        await Namer.RunAsync();
        _model.Names["REWE MARKT"] = new("Rewe", false, "", true);
        await Add("REWE MARKT", null, -11_00);
        await Namer.RunAsync();
        var pending = await Add("REWE MARKT", null, -12_00, pending: true);

        await Namer.RunAsync();

        Assert.Equal("Rewe", (await Get(pending)).ShownName);
    }

    [Fact]
    public async Task A_guessed_payment_service_is_not_learnt()
    {
        _model.Names["XY MARKT"] = new("Lieferdienst", false, "", false, ViaService: true);
        var id = await Add("XY MARKT", null, -10_00);

        await Namer.RunAsync();

        Assert.Equal("Lieferdienst", (await Get(id)).ShownName);
        Assert.True(await Names.GoesForAllAsync("xy markt"));
    }

    [Fact]
    public async Task An_unsure_answer_does_not_undo_a_learnt_spelling()
    {
        _model.Names["REWE"] = new("Rewe", false, "", true);
        await Add("REWE", null, -10_00);
        await Namer.RunAsync();
        _model.Names["REWE"] = new("Lieferando", false, "", false, ViaService: true);
        var later = await Add("REWE", null, -11_00);

        await Namer.RunAsync();

        Assert.Equal("Rewe", (await Get(later)).ShownName);
        Assert.True(await Names.GoesForAllAsync("rewe"));
    }

    [Theory]
    [InlineData("LIDL SAGT DANKE", "Lidl")]
    [InlineData("DB VERTRIEB", "Deutsche Bahn")]
    public async Task A_shop_called_a_payment_service_by_mistake_stays_known(string spelling, string name)
    {
        _model.Names[spelling] = new(name, false, "", true);
        await Add(spelling, null, -10_00);
        await Namer.RunAsync();
        _model.Names[spelling] = new(name, false, "", true, ViaService: true);
        await Add(spelling, null, -11_00);

        await Namer.RunAsync();

        await using var db = _server.Db();
        Assert.Equal(name, (await db.CounterpartyAliases.Include(a => a.Counterparty).SingleAsync()).Counterparty?.Name);
    }

    [Fact]
    public async Task A_subscription_goes_by_its_recognised_name_and_leaves_other_merchants_alone()
    {
        await _server.Get<StartDateService>().SetAsync(new DateOnly(2026, 6, 1));
        _model.Names["Spotify"] = new("Spotify", false, "Musik", true);
        _model.Names["Steam"] = new("Steam", false, "Spiel", true);
        _model.Titles["Spotify"] = new("Spotify-Abo", "Spotify Family");
        foreach (var date in new[] { "2025-11-09", "2025-12-09", "2026-01-09", "2026-02-09", "2026-03-09", "2026-04-09", "2026-05-09" }) await Add("PayPal Europe", "Spotify", -10_99, date);
        var last = await Add("PayPal Europe", "Spotify", -10_99, "2026-06-09");
        await Namer.RunAsync();
        var steam = await Add("PayPal Europe", "Steam", -9_99, "2026-06-12");
        _model.Names["Nr 123"] = new("", false, "Bestellung 123", true);
        var unknown = await Add("PayPal Europe", "Nr 123", -9_99, "2026-06-13");
        await Namer.RunAsync();

        var payment = Assert.Single(await _server.Get<RecurringPayments>().FindAsync());
        Assert.Equal("Bestellung 123", (await Get(unknown)).ShownPurpose);
        Assert.Equal(("Spotify-Abo", "Spotify Family"), (payment.Title, payment.Guess));
        Assert.Equal(("Spotify-Abo", "Spiel"), ((await Get(last)).ShownPurpose, (await Get(steam)).ShownPurpose));
    }

    [Fact]
    public async Task A_purpose_entered_before_the_naming_does_not_keep_the_counterparty_from_being_found()
    {
        _model.Names["EDEKA 1"] = new("Edeka", false, "Einkauf", true);
        var purpose = await Add("EDEKA 1", null, -10_00);
        var name = await Add("REWE", null, -10_00);
        _model.Names["REWE"] = new("Rewe", false, "Einkauf", true);
        await Names.SaveAsync(purpose, null, "Grillen");
        await Names.SaveAsync(name, "REWE City", null);

        await Namer.RunAsync();

        Assert.Equal(("Edeka", "Grillen"), ((await Get(purpose)).ShownName, (await Get(purpose)).ShownPurpose));
        Assert.Equal(("REWE City", "Einkauf"), ((await Get(name)).ShownName, (await Get(name)).ShownPurpose));
    }

    [Fact]
    public async Task A_correction_between_two_batches_counts_for_the_second()
    {
        _model.Names["EDEKA"] = new("Edeka Müller", false, "Einkauf", true);
        var batch = new ClaudeOptions().BatchSize;
        var ids = new List<int>();
        for (var i = 0; i <= batch; i++) ids.Add(await Add("EDEKA", $"K{i}", -10_00));
        _model.WhileAsking = async () =>
        {
            if (_model.Requests.Count != 2) return;
            var named = _model.Requests[0][0].Id;
            await Names.SaveAsync(named, "Edeka", null);
            _model.Names["EDEKA"] = new("Shop", false, "Einkauf", true, ViaService: true);
        };

        await Namer.RunAsync();

        Assert.Equal(2, _model.Requests.Count);
        await using var db = _server.Db();
        Assert.Equal("Edeka", (await db.Counterparties.SingleAsync()).Name);
        Assert.Equal(ids.Count, await db.Transactions.CountAsync(t => t.Counterparty!.Name == "Edeka" && t.NamingDone));
        Assert.True((await db.CounterpartyAliases.SingleAsync()).ByUser);
    }

    [Fact]
    public async Task A_booking_left_out_of_the_answer_is_asked_once_more()
    {
        var id = await Add("ALDI", null, -10_00);
        _model.WhileAsking = () =>
        {
            if (_model.Requests.Count == 2) _model.Names["ALDI"] = new("Aldi", false, "Einkauf", true);
            return Task.CompletedTask;
        };
        await Add("Unbekannt", null, -5_00);

        await Namer.RunAsync();
        await Namer.RunAsync();

        Assert.Equal("Aldi", (await Get(id)).ShownName);
        Assert.Equal(2, _model.Requests.Count);
    }

    [Fact]
    public async Task Only_bookings_from_the_start_date_on_are_sent()
    {
        await Add("ALT", null, -10_00, "2026-03-01");
        await Add("NEU", null, -10_00, "2026-06-01");
        await _server.Get<StartDateService>().SetAsync(new DateOnly(2026, 4, 1));

        await Namer.RunAsync();

        Assert.Equal(["NEU"], _model.Requests.SelectMany(r => r).Select(i => i.Counterparty).Distinct());
    }

    [Fact]
    public async Task Recurring_payments_get_a_name_that_survives_a_price_rise_and_a_correction_wins()
    {
        _model.Names["ANTHROPIC* CLAUDE SUB"] = new("Anthropic", false, "Claude", true);
        _model.Titles["Anthropic"] = new("Claude-Abo", "Claude Code");
        foreach (var date in new[] { "2026-02-10", "2026-03-10", "2026-04-10" }) await Add("ANTHROPIC* CLAUDE SUB", null, -18_00, date);
        await Namer.RunAsync();
        var last = await Add("ANTHROPIC* CLAUDE SUB", null, -20_00, "2026-05-10");
        await Namer.RunAsync();

        var recurring = _server.Get<RecurringPayments>();
        var payment = Assert.Single(await recurring.FindAsync());
        Assert.Equal(("Claude-Abo", "Anthropic", 20m), (payment.Title, payment.Label, payment.LastAmount));
        Assert.Single(_model.SubscriptionRequests);
        Assert.Equal("Claude-Abo", (await Get(last)).ShownPurpose);
        await using (var db = _server.Db())
        {
            var stored = await db.SubscriptionNames.SingleAsync();
            Assert.Equal((20_00L, "Claude Code"), (stored.AmountMinor, stored.Guess));
        }
        var html = WebUtility.HtmlDecode(await _server.CreateClient().GetStringAsync("/recurring"));
        Assert.Contains("Claude-Abo", html);
        Assert.Contains("Anthropic · monatlich", html);

        await Names.RenameSubscriptionAsync(payment, "Claude Code");
        await Namer.RunAsync();
        Assert.Equal("Claude Code", (await recurring.FindAsync()).Single().Title);
        Assert.Equal("Claude Code", (await Get(last)).ShownPurpose);
    }

    [Fact]
    public async Task Chat_and_alerts_use_the_names()
    {
        _model.Names["ANTHROPIC* CLAUDE SUB"] = new("Anthropic", false, "Claude", true);
        _model.Titles["Anthropic"] = new("Claude-Abo", "");
        foreach (var date in new[] { "2026-03-10", "2026-04-10", "2026-05-10" }) await Add("ANTHROPIC* CLAUDE SUB", null, -18_00, date);
        await Namer.RunAsync();
        await Add("ANTHROPIC* CLAUDE SUB", null, -21_00, "2026-06-14");
        await Namer.RunAsync();

        var recurring = await _server.Get<FinanceManager.Web.Services.Chat.ChatTools>()
            .RunAsync("recurring_payments", System.Text.Json.JsonSerializer.SerializeToElement(new { }), default);
        await _server.Get<FinanceManager.Web.Notifications.AlertService>().CheckAsync();

        Assert.Contains("\"name\":\"Claude-Abo\",\"counterparty\":\"Anthropic\"", recurring);
        await using var db = _server.Db();
        Assert.Contains("Claude-Abo kostet jetzt 21,00 € statt 18,00 €.", await db.Notifications.Select(n => n.Body).ToListAsync());
    }

    [Fact]
    public async Task Two_merchants_behind_a_payment_service_are_no_double_debit()
    {
        _model.Names["Spotify"] = new("Spotify", false, "", true);
        _model.Names["Steam"] = new("Steam", false, "", true);
        await Add("PayPal Europe", "Spotify", -20_00, "2026-06-13");
        await Add("PayPal Europe", "Steam", -20_00, "2026-06-14");
        await Namer.RunAsync();
        var alerts = _server.Get<FinanceManager.Web.Notifications.AlertService>();
        await alerts.CheckAsync();
        await using var db = _server.Db();
        Assert.Empty(await db.Notifications.ToListAsync());

        await Add("PayPal Europe", "Steam", -20_00, "2026-06-15");
        await Namer.RunAsync();
        await alerts.CheckAsync();
        Assert.StartsWith("2 × 20,00 € an Steam am 14. Juni und 15. Juni.", (await db.Notifications.SingleAsync()).Body);
    }

    [Theory]
    [InlineData(600_00, "sonst meist um 40,00 €")]
    [InlineData(45_00, null)]
    public async Task A_first_payment_at_another_market_is_compared_with_the_whole_counterparty(long amount, string? expected)
    {
        _model.Names["EDEKA MUELLER"] = new("Edeka", false, "", true);
        _model.Names["E-CENTER NORD"] = new("Edeka", false, "", true);
        foreach (var date in new[] { "2026-03-02", "2026-04-11", "2026-05-20" }) await Add("EDEKA MUELLER", null, -40_00, date);
        await Add("E-CENTER NORD", null, -amount, "2026-06-14");
        await Namer.RunAsync();

        await _server.Get<FinanceManager.Web.Notifications.AlertService>().CheckAsync();

        await using var db = _server.Db();
        var bodies = await db.Notifications.Select(n => n.Body).ToListAsync();
        if (expected is null) Assert.Empty(bodies);
        else Assert.Contains(expected, Assert.Single(bodies));
    }

    [Fact]
    public async Task A_double_debit_is_found_although_Claude_guessed_two_names()
    {
        _model.Names["Nr 1"] = new("Kiosk am Eck", false, "", false);
        _model.Names["Nr 2"] = new("Trinkhalle", false, "", false);
        await Add("XY 77", "Nr 1", -20_00, "2026-06-13");
        await Add("XY 77", "Nr 2", -20_00, "2026-06-14");
        await Namer.RunAsync();

        await _server.Get<FinanceManager.Web.Notifications.AlertService>().CheckAsync();

        await using var db = _server.Db();
        Assert.StartsWith("2 × 20,00 € an XY am", (await db.Notifications.SingleAsync()).Body);
    }

    [Fact]
    public async Task An_unrecognised_booking_is_no_double_debit_of_two_merchants()
    {
        _model.Names["Spotify"] = new("Spotify", false, "", true);
        _model.Names["Steam"] = new("Steam", false, "", true);
        foreach (var purpose in new[] { "Spotify", "Steam", "Nr 1" }) await Add("PayPal Europe", purpose, -20_00, "2026-06-14");
        await Namer.RunAsync();

        await _server.Get<FinanceManager.Web.Notifications.AlertService>().CheckAsync();

        await using var db = _server.Db();
        Assert.DoesNotContain(await db.Notifications.Select(n => n.Body).ToListAsync(), b => b.StartsWith("3 ×"));
    }

    [Fact]
    public async Task Transfers_are_left_out_and_nothing_is_asked_without_a_key()
    {
        var id = await Add("Ich", "Sparen", -100_00);
        await using (var db = _server.Db())
            await db.Transactions.ExecuteUpdateAsync(s => s.SetProperty(t => t.TransferAccountId, _giro!.Id));
        await Namer.RunAsync();
        _model.IsConfigured = false;
        await Add("REWE", null, -10_00);
        await Namer.RunAsync();

        Assert.Empty(_model.Requests);
        Assert.False((await Get(id)).NamingDone);
    }

    [Fact]
    public async Task A_single_purchase_at_the_same_merchant_keeps_its_purpose()
    {
        _model.Names["AMAZON"] = new("Amazon", false, "Prime", true);
        _model.Names["Buch"] = new("Amazon", false, "Buch", true);
        _model.Titles["Amazon"] = new("Prime-Abo", "");
        var prime = new List<int>();
        foreach (var date in new[] { "2026-01-09", "2026-02-09", "2026-03-09", "2026-04-09", "2026-05-09", "2026-06-09" })
            prime.Add(await Add("AMAZON", null, -8_99, date));
        var book = await Add("AMAZON", "Buch", -9_49, "2026-05-20");

        await Namer.RunAsync();

        Assert.Equal("Buch", (await Get(book)).ShownPurpose);
        foreach (var id in prime) Assert.Equal("Prime-Abo", (await Get(id)).ShownPurpose);
    }

    [Fact]
    public async Task A_name_the_user_gives_while_Claude_is_asked_is_the_only_one()
    {
        _model.Titles["Netflix"] = new("Netflix-Abo", "");
        foreach (var date in new[] { "2026-03-10", "2026-04-10", "2026-05-10" }) await Add("Netflix", null, -12_99, date);
        var payment = Assert.Single(await _server.Get<RecurringPayments>().FindAsync());
        _model.WhileAskingSubscriptions = () => Names.RenameSubscriptionAsync(payment, "Filme");

        await Namer.RunAsync();

        await using var db = _server.Db();
        Assert.Equal("Filme", (await db.SubscriptionNames.SingleAsync()).Name);
    }

    [Fact]
    public async Task A_recurring_payment_renamed_on_a_page_loaded_before_Claude_named_it_gets_the_users_name()
    {
        _model.Titles["Netflix"] = new("Netflix-Abo", "");
        foreach (var date in new[] { "2026-03-10", "2026-04-10", "2026-05-10" }) await Add("Netflix", null, -12_99, date);
        var recurring = _server.Get<RecurringPayments>();
        var shown = Assert.Single(await recurring.FindAsync());
        await Namer.RunAsync();

        await Names.RenameSubscriptionAsync(shown, "Filme");

        Assert.Equal("Filme", Assert.Single(await recurring.FindAsync()).Title);
        await using var db = _server.Db();
        Assert.Equal("Filme", (await db.SubscriptionNames.SingleAsync()).Name);
    }

    [Fact]
    public void Two_contracts_at_one_counterparty_keep_their_own_names()
    {
        static RecurringPayment Payment(decimal amount) => new("HUK", null, Interval.Monthly, amount, default, default, 3, null, "huk");
        var (car, home) = (Payment(52m), Payment(48m));
        SubscriptionName[] names =
        [
            new() { Id = 1, CounterpartyKey = "huk", AmountMinor = 50_00, Name = "Kfz" },
            new() { Id = 2, CounterpartyKey = "huk", AmountMinor = 47_00, Name = "Hausrat" },
            new() { Id = 3, CounterpartyKey = "andere", AmountMinor = 52_00, Name = "Falsch" },
        ];

        var match = RecurringPayments.Match([car, home], names);

        Assert.Equal(("Kfz", "Hausrat"), (match[car].Name, match[home].Name));
    }

    [Fact]
    public void Ibans_never_leave_the_server()
    {
        const string iban = "DE89370400440532013000";
        var prompt = ClaudeNamingModel.BookingPrompt([iban], [new NamingItem(1, -1m, "Max " + iban, "Miete " + iban, null, null)])
            + ClaudeNamingModel.SubscriptionPrompt([new SubscriptionItem(0, iban, ["Text " + iban], 1m, Interval.Monthly, null)])
            + ClaudeCategoryClassifier.Prompt([], [new ClassificationItem(1, -1m, iban, "Miete " + iban, null)]);
        Assert.DoesNotContain(iban, prompt);
        Assert.Contains("Miete", prompt);
    }

    private async Task<Transaction> Get(int id)
    {
        await using var db = _server.Db();
        return await db.Transactions.AsNoTracking().Include(t => t.Counterparty).SingleAsync(t => t.Id == id);
    }

    private async Task<int> Add(string counterparty, string? purpose, long minor, string date = "2026-06-10", string? iban = null, bool pending = false)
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
            CounterpartyName = counterparty, CounterpartyIban = iban, RemittanceInformation = purpose,
            ImportedAt = new DateTimeOffset(DateOnly.Parse(date), new TimeOnly(5, 0), TimeSpan.Zero),
            Status = pending ? TransactionStatus.Pending : TransactionStatus.Booked,
        };
        db.Transactions.Add(t);
        await db.SaveChangesAsync();
        return t.Id;
    }

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();
}
