using System.Net;
using FinanceManager.Web.Data;
using FinanceManager.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FinanceManager.Tests;

public sealed class CounterpartyTests : IAsyncDisposable
{
    // The test server's clock: 15 June 2026.
    private readonly FakeNamingModel _model = new();
    private readonly TestServer _server;
    private Account? _giro;
    private int _n;

    public CounterpartyTests()
    {
        _server = new TestServer(services: s => s.Replace(ServiceDescriptor.Singleton<INamingModel>(_model)));
        _model.Names["EDEKA MUELLER"] = new("Edeka", false, "", true);
        _model.Names["E-CENTER 12"] = new("Edeka", false, "", true);
        _model.Names["REWE"] = new("Rewe", false, "", true);
        _model.Names["ERIKA MUSTER"] = new("Erika Muster", true, "", true);
    }

    private CounterpartyQueries Queries => _server.Get<CounterpartyQueries>();
    private NameService Names => _server.Get<NameService>();

    [Fact]
    public async Task The_list_sums_up_per_counterparty_and_finds_it_by_the_banks_spelling()
    {
        await Add("EDEKA MUELLER", -30_00, "2026-01-10");
        await Add("E-CENTER 12", -12_00, "2026-06-01");
        await Add("EDEKA MUELLER", 2_00, "2026-06-02");
        await Add("REWE", -20_00, "2025-05-05");
        await Add("ERIKA MUSTER", 50_00, "2026-06-03");
        await Add("Umbuchung", -500_00, transfer: true);
        await Add("Rätsel", -1_00);
        await Run();

        var list = await Queries.ListAsync();
        Assert.Equal(["Edeka", "Rewe", "Erika Muster"], list.Find(null, null, CounterpartyOrder.Expenses).Select(c => c.Name));
        Assert.Equal("Erika Muster", list.Find(null, null, CounterpartyOrder.Income).First().Name);
        Assert.Equal("Edeka", list.Find(null, null, CounterpartyOrder.Count).First().Name);
        Assert.Equal("Erika Muster", list.Find(null, null, CounterpartyOrder.Latest).First().Name);
        Assert.Equal(["Edeka", "Erika Muster", "Rewe"], list.Find(null, null, CounterpartyOrder.Name).Select(c => c.Name));
        Assert.Equal(["Erika Muster"], list.Find(null, true, CounterpartyOrder.Name).Select(c => c.Name));
        var edeka = Assert.Single(list.Find("e-center", false, CounterpartyOrder.Name));
        Assert.Equal((-42m, 2m, 3, new DateOnly(2026, 6, 2)), (edeka.Expenses, edeka.Income, edeka.Count, edeka.Last));
        Assert.Equal(1, list.Unnamed);

        Assert.Equal(-12m, (await Queries.ListAsync(CounterpartyPeriod.ThisMonth)).Items.Single(c => c.Name == "Edeka").Expenses);
        Assert.Equal(-42m, (await Queries.ListAsync(CounterpartyPeriod.ThisYear)).Items.Single(c => c.Name == "Edeka").Expenses);
        Assert.DoesNotContain((await Queries.ListAsync(CounterpartyPeriod.TwelveMonths)).Items, c => c.Name == "Rewe");

        var html = await Page("/counterparties");
        Assert.Contains($"counterparties/{edeka.Id}", html);
        Assert.Contains("1 Buchung ohne erkannten Namen", html);
    }

    [Fact]
    public async Task The_page_of_one_shows_averages_months_categories_spellings_and_bookings()
    {
        await Add("EDEKA MUELLER", -30_00, "2026-05-10", iban: "DE89 3704 0044 0532 0130 00");
        await Add("EDEKA MUELLER", -20_00, "2026-06-01");
        await Add("E-CENTER 12", -10_00, "2026-06-02", category: "Lebensmittel");
        await Add("REWE", -99_00);
        await Run();
        var id = await Id("Edeka");

        var d = (await Queries.GetAsync(id))!;

        Assert.Equal((-30m, -20m, new DateOnly(2026, 5, 10)), (d.MonthlyExpenses, d.BookingAverage, d.First));
        Assert.Equal(12, d.Months.Count);
        Assert.Equal((-30m, -30m), (d.Months[^2].Expenses, d.Months[^1].Expenses));
        Assert.Equal([("Ohne Kategorie", 50m), ("Lebensmittel", 10m)], d.Spending.Select(s => (s.Name, s.Amount)));
        Assert.Equal([("EDEKA MUELLER", 2), ("E-CENTER", 1)], d.Spellings.Select(s => (s.Name!, s.Count)));
        Assert.Equal(["DE89370400440532013000"], d.Ibans);
        var html = await Page($"/counterparties/{id}");
        Assert.Contains("DE89 3704 0044 0532 0130 00", html);
        Assert.Contains("Trennen", html);
        Assert.DoesNotContain("Rewe", html);
        Assert.Contains("keine Buchungen (mehr)", await Page("/counterparties/9999"));
        Assert.Contains("keine Buchungen (mehr)", await Page("/counterparties/0"));
    }

    [Fact]
    public async Task Its_recurring_payments_are_listed_and_the_start_date_counts()
    {
        _model.Names["ANTHROPIC"] = new("Anthropic", false, "", true);
        foreach (var date in new[] { "2026-03-10", "2026-04-10", "2026-05-10" }) await Add("ANTHROPIC", -18_00, date);
        await Run();
        var id = await Id("Anthropic");
        Assert.Equal(18m, Assert.Single((await Queries.GetAsync(id))!.Recurring).LastAmount);

        await _server.Get<StartDateService>().SetAsync(new DateOnly(2026, 5, 1));

        var d = (await Queries.GetAsync(id))!;
        Assert.Equal((1, 2), (d.Figures.Count, d.Months.Count));
        await _server.Get<StartDateService>().SetAsync(new DateOnly(2026, 6, 1));
        Assert.Null(await Queries.GetAsync(id));
        Assert.Empty((await Queries.ListAsync()).Items);
    }

    [Fact]
    public async Task A_new_name_goes_for_all_bookings_also_when_Claude_answers_the_former_one()
    {
        var a = await Add("REWE", -3_00);
        await Run();
        var id = await Id("Rewe");

        Assert.Equal(id, await Names.RenameCounterpartyAsync(id, " Supermarkt ", false));
        // A spelling not seen before; its key has nothing in common with either name.
        _model.Names["R MARKT"] = new("Rewe", false, "", true);
        var b = await Add("R MARKT", -4_00);
        await Run();
        _model.Names["R MARKT 7"] = new("Rewe", false, "", true, ViaService: true);
        var c = await Add("R MARKT 7", -5_00);
        var d = await Add("REWE", -6_00);
        await Run();

        foreach (var booking in new[] { a, b, c, d }) Assert.Equal("Supermarkt", await Shown(booking));
        await using var db = _server.Db();
        Assert.Single(await db.Counterparties.ToListAsync());
        Assert.True(await Names.GoesForAllAsync("r markt"));
    }

    [Fact]
    public async Task The_name_of_another_one_joins_both()
    {
        var a = await Add("REWE", -3_00);
        var b = await Add("EDEKA MUELLER", -4_00);
        await Run();
        var edeka = await Id("Edeka");

        Assert.Equal(edeka, await Names.RenameCounterpartyAsync(await Id("Rewe"), "EDEKA", true));

        Assert.Equal(("EDEKA", "EDEKA"), (await Shown(a), await Shown(b)));
        var one = Assert.Single((await Queries.ListAsync()).Items);
        Assert.Equal((edeka, true), (one.Id, one.IsPerson));
    }

    [Fact]
    public async Task Joined_ones_stay_joined_and_a_spelling_can_be_kept_apart_again()
    {
        var a = await Add("REWE", -3_00);
        var b = await Add("EDEKA MUELLER", -4_00);
        await Run();
        var (rewe, edeka) = (await Id("Rewe"), await Id("Edeka"));

        Assert.True(await Names.MergeAsync(rewe, edeka));
        Assert.False(await Names.MergeAsync(rewe, edeka));
        Assert.False(await Names.MergeAsync(edeka, edeka));
        _model.Names["REWE CITY"] = new("Rewe", false, "", true);
        var c = await Add("REWE CITY", -5_00);
        var d = await Add("REWE", -6_00);
        await Run();
        foreach (var booking in new[] { a, b, c, d }) Assert.Equal("Edeka", await Shown(booking));

        Assert.Null(await Names.SeparateAsync(edeka, "rewe", "edeka"));
        Assert.Null(await Names.SeparateAsync(edeka, "aldi", "Aldi"));
        Assert.NotNull(await Names.SeparateAsync(edeka, "rewe", "Rewe"));
        var later = await Add("REWE", -7_00);
        await Run();

        foreach (var booking in new[] { a, d, later }) Assert.Equal("Rewe", await Shown(booking));
        Assert.Equal(("Edeka", "Edeka"), (await Shown(b), await Shown(c)));
    }

    [Fact]
    public async Task Behind_a_payment_service_only_the_present_bookings_are_kept_apart()
    {
        _model.Names["PayPal Europe"] = new("Edeka", false, "", true, ViaService: true);
        var a = await Add("PayPal Europe", -3_00);
        await Add("EDEKA MUELLER", -4_00);
        await Run();
        var edeka = await Id("Edeka");
        Assert.False((await Queries.GetAsync(edeka))!.Spellings.Single(s => s.Name == "PayPal Europe").GoesForAll);

        await Names.SeparateAsync(edeka, "paypal europe", "Steam");
        var b = await Add("PayPal Europe", -5_00);
        await Run();

        Assert.Equal(("Steam", "Edeka"), (await Shown(a), await Shown(b)));
        await using var db = _server.Db();
        Assert.True((await db.Transactions.SingleAsync(t => t.Id == a)).NameByUser);
    }

    [Fact]
    public async Task Renamed_while_Claude_is_asked_the_former_name_does_not_come_back()
    {
        await Add("REWE", -3_00);
        await Run();
        var id = await Id("Rewe");
        _model.Names["REWE CITY"] = new("Rewe", false, "", true);
        var b = await Add("REWE CITY", -4_00);
        _model.WhileAsking = () => Names.RenameCounterpartyAsync(id, "Supermarkt", false);

        await Run();

        Assert.Equal("Supermarkt", await Shown(b));
    }

    [Fact]
    public async Task A_corrected_spelling_is_no_former_name()
    {
        _model.Names["LIDL"] = new("Lidl", false, "", true);
        var a = await Add("LIDL", -3_00);
        await Run();
        await Names.SaveAsync(a, "Lidl Hauptstraße", null);
        _model.Names["LIDL SAGT DANKE"] = new("Lidl", false, "", true);
        var b = await Add("LIDL SAGT DANKE", -4_00);

        await Run();

        Assert.Equal(("Lidl Hauptstraße", "Lidl"), (await Shown(a), await Shown(b)));
    }

    [Fact]
    public async Task A_name_taken_back_leaves_no_trace()
    {
        await Add("REWE", -3_00);
        await Run();
        var id = await Id("Rewe");
        await Names.RenameCounterpartyAsync(id, "Supermarkt", false);
        await Names.RenameCounterpartyAsync(id, "Rewe", false);
        _model.Names["SUPERMARKT 5"] = new("Supermarkt", false, "", true);
        var b = await Add("SUPERMARKT 5", -4_00);

        await Run();

        Assert.Equal("Supermarkt", await Shown(b));
        await using var db = _server.Db();
        Assert.Empty(await db.FormerNames.ToListAsync());
    }

    [Fact]
    public async Task Joined_and_then_called_by_the_other_name_both_stay_one()
    {
        var a = await Add("REWE", -3_00);
        await Add("EDEKA MUELLER", -4_00);
        await Run();
        var edeka = await Id("Edeka");
        await Names.MergeAsync(await Id("Rewe"), edeka);

        Assert.Equal(edeka, await Names.RenameCounterpartyAsync(edeka, "Rewe", false));
        _model.Names["E-CENTER 12"] = new("Edeka", false, "", true);
        var b = await Add("EDEKA MUELLER", -5_00);
        var c = await Add("E-CENTER 12", -6_00);
        await Run();

        foreach (var booking in new[] { a, b, c }) Assert.Equal("Rewe", await Shown(booking));

        // And back again, also by way of a third name.
        await Names.RenameCounterpartyAsync(edeka, "Supermarkt", false);
        await Names.RenameCounterpartyAsync(edeka, "Rewe", false);
        await Names.RenameCounterpartyAsync(edeka, "Edeka", false);
        _model.Names["R MARKT"] = new("Rewe", false, "", true);
        var d = await Add("R MARKT", -7_00);
        await Run();
        Assert.Equal("Edeka", await Shown(d));
    }

    [Fact]
    public async Task A_former_name_given_to_somebody_else_is_theirs()
    {
        await Add("REWE", -3_00);
        await Add("EDEKA MUELLER", -4_00);
        await Run();
        await Names.RenameCounterpartyAsync(await Id("Rewe"), "Supermarkt", false);

        await Names.RenameCounterpartyAsync(await Id("Edeka"), "Rewe", false);

        await using var db = _server.Db();
        Assert.Equal("edeka", (await db.FormerNames.Where(f => f.Counterparty.Name == "Rewe").SingleAsync()).Name);
        Assert.Empty(await db.FormerNames.Where(f => f.Name == "rewe").ToListAsync());
    }

    [Fact]
    public async Task Names_without_bookings_to_show_are_known_to_the_dialog()
    {
        await Add("REWE", -3_00, "2026-01-01");
        await Add("EDEKA MUELLER", -4_00);
        await Run();
        await _server.Get<StartDateService>().SetAsync(new DateOnly(2026, 6, 1));

        Assert.Equal(["Rewe"], await Queries.OtherNamesAsync(await Id("Edeka")));
    }

    private Task Run() => _server.Get<Namer>().RunAsync();

    private async Task<string> Page(string path) => WebUtility.HtmlDecode(await _server.CreateClient().GetStringAsync(path));

    private async Task<int> Id(string name)
    {
        await using var db = _server.Db();
        return (await db.Counterparties.SingleAsync(c => c.Name == name)).Id;
    }

    private async Task<string> Shown(int id)
    {
        await using var db = _server.Db();
        return (await db.Transactions.AsNoTracking().Include(t => t.Counterparty).SingleAsync(t => t.Id == id)).ShownName;
    }

    private async Task<int> Add(string counterparty, long minor, string date = "2026-06-10", string? iban = null, string? category = null, bool transfer = false)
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
            CounterpartyName = counterparty, CounterpartyIban = iban, Status = TransactionStatus.Booked, TransferAccountId = transfer ? _giro.Id : null,
            CategoryId = category is null ? null : (await db.Categories.SingleAsync(c => c.Name == category)).Id,
        };
        db.Transactions.Add(t);
        await db.SaveChangesAsync();
        return t.Id;
    }

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();
}
