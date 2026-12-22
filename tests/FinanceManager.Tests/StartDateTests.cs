using System.Net;
using System.Text.Json;
using FinanceManager.Web.Data;
using FinanceManager.Web.Notifications;
using FinanceManager.Web.Services;
using FinanceManager.Web.Services.Chat;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FinanceManager.Tests;

public sealed class StartDateTests : IAsyncDisposable
{
    // The test server's clock: 15 June 2026.
    private readonly FakeClassifier _classifier = new();
    private readonly TestServer _server;
    private Account _giro = null!;
    private int _n;

    public StartDateTests() =>
        _server = new TestServer(services: s => s.Replace(ServiceDescriptor.Singleton<ICategoryClassifier>(_classifier)));

    private StartDateService Service => _server.Get<StartDateService>();
    private static readonly DateOnly April = new(2026, 4, 1);

    [Fact]
    public async Task It_is_stored_changed_and_cleared_and_never_lies_in_the_future()
    {
        Assert.Null(await Service.GetAsync());
        await Service.SetAsync(April);
        await Service.SetAsync(April.AddDays(4));
        Assert.Equal(April.AddDays(4), await Service.GetAsync());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Service.SetAsync(new DateOnly(2026, 6, 16)));
        await Service.SetAsync(null);
        Assert.Null(await Service.GetAsync());
    }

    [Fact]
    public async Task Lists_and_search_begin_on_the_start_date_and_show_all_again_without_one()
    {
        await Seed();
        await Add("Alt", -10_00, "2026-03-31");
        await Add("Neu", -20_00, "2026-04-01");
        await Service.SetAsync(April);
        var queries = _server.Get<TransactionQueries>();

        Assert.Equal(["Neu"], (await queries.SearchAsync(null, 0, 10)).Select(t => t.CounterpartyName));
        Assert.Empty(await queries.SearchAsync("alt", 0, 10));
        Assert.Equal(["Neu"], (await queries.GetOverviewAsync()).Latest.Select(t => t.CounterpartyName));

        await Service.SetAsync(null);
        Assert.Equal(2, (await queries.SearchAsync(null, 0, 10)).Count);
    }

    [Fact]
    public async Task The_dashboard_has_no_months_balances_or_averages_before_it()
    {
        await Seed();
        await Add("Alt", -90_00, "2026-03-10");
        await Add("Mitte", -30_00, "2026-04-10");
        await Add("Neu", -20_00, "2026-06-10");
        await Service.SetAsync(April);
        var dashboards = _server.Get<DashboardQueries>();

        var june = await dashboards.GetAsync(new DateOnly(2026, 6, 1));
        Assert.Equal([April, new(2026, 5, 1), new(2026, 6, 1)], june.Months.Select(m => m.Month));
        Assert.Equal((April, 1050m), (june.Balance[0].Date, june.Balance[0].Balance)); // 1.000 today, 50 spent since
        Assert.Equal(15m, june.Spending.Single().Average); // April and May, not March
        Assert.True(june.HasPrevious);

        var april = await dashboards.GetAsync(April);
        Assert.False(april.HasPrevious);
        Assert.Equal(0m, april.Previous.Expenses);
    }

    [Fact]
    public async Task A_month_it_cuts_into_is_shown_but_not_compared_with()
    {
        await Seed();
        await Add("Mitte", -30_00, "2026-04-25");
        await Add("Mai", -40_00, "2026-05-10");
        await Add("Neu", -20_00, "2026-06-10");
        await Service.SetAsync(new DateOnly(2026, 4, 20));

        var may = await _server.Get<DashboardQueries>().GetAsync(new DateOnly(2026, 5, 1));
        Assert.Equal((April, -30m), (may.Months[0].Month, may.Months[0].Expenses));
        Assert.False(may.HasPrevious);
        Assert.Null(may.Spending.Single().Average);
        var june = await _server.Get<ReportQueries>().GetFactsAsync(new DateOnly(2026, 6, 1));
        Assert.Equal([new DateOnly(2026, 5, 1)], june.MonthsBefore.Select(m => m.Month));
        Assert.Equal(40m, june.Categories.Single().Average);

        // Claude learns that April's figures are not those of a full month.
        Assert.Null(june.PartialFrom);
        var cut = await _server.Get<ReportQueries>().GetFactsAsync(April);
        Assert.Contains("\"partialFrom\":\"2026-04-20\"", ClaudeReportWriter.Prompt(cut));
    }

    [Fact]
    public async Task Claude_sorts_only_bookings_from_the_start_date_on()
    {
        await Seed();
        await Add("Alt", -10_00, "2026-03-31");
        await Add("Neu", -20_00, "2026-04-01");
        await Service.SetAsync(April);
        var categorizer = _server.Get<Categorizer>();

        Assert.Equal(1, await categorizer.CountOpenAsync());
        await categorizer.RunAsync();

        await using var db = _server.Db();
        Assert.Equal(CategorySource.None, (await db.Transactions.SingleAsync(t => t.CounterpartyName == "Alt")).CategorySource);
        Assert.NotEqual(CategorySource.None, (await db.Transactions.SingleAsync(t => t.CounterpartyName == "Neu")).CategorySource);
    }

    [Fact]
    public async Task Reports_and_the_chat_leave_earlier_bookings_out()
    {
        await Seed();
        await Add("Alt", -90_00, "2026-03-10");
        await Add("Neu", -20_00, "2026-04-10");
        await Service.SetAsync(April);

        Assert.Equal([new DateOnly(2026, 5, 1), April], await _server.Get<ReportService>().GetMonthsAsync());
        var facts = await _server.Get<ReportQueries>().GetFactsAsync(new DateOnly(2026, 5, 1));
        Assert.Equal([April], facts.MonthsBefore.Select(m => m.Month));

        foreach (var (tool, input) in new (string, object)[]
                 { ("search_transactions", new { }), ("summarize", new { from = "2026-01-01", to = "2026-06-30", group_by = "month" }) })
        {
            using var json = JsonDocument.Parse(await _server.Get<ChatTools>().RunAsync(tool, JsonSerializer.SerializeToElement(input), default));
            Assert.Equal("2026-04-01", json.RootElement.GetProperty("data_starts").GetString());
            Assert.DoesNotContain("Alt", json.RootElement.GetRawText());
            Assert.DoesNotContain("2026-03", json.RootElement.GetRawText());
        }
    }

    [Fact]
    public async Task A_report_text_written_with_another_start_date_is_hidden_only_where_it_matters()
    {
        var writer = new FakeReportWriter();
        await using var server = new TestServer(services: s => s.Replace(ServiceDescriptor.Singleton<IReportWriter>(writer)));
        await Seed(server);
        await Add("Laden", -20_00, "2026-05-20", server: server);
        var (reports, service) = (server.Get<ReportService>(), server.Get<StartDateService>());
        var may = new DateOnly(2026, 5, 1);
        await reports.RewriteAsync(may);
        var http = server.CreateClient();
        async Task<bool> Shown()
        {
            var html = WebUtility.HtmlDecode(await http.GetStringAsync("/reports/2026-05"));
            Assert.NotEqual(html.Contains("Erster Absatz."), html.Contains("mit einem anderen Startdatum geschrieben"));
            return html.Contains("Erster Absatz.");
        }

        Assert.True(await Shown());
        await service.SetAsync(new DateOnly(2025, 11, 1)); // all six months compared with are still there
        Assert.True(await Shown());
        await service.SetAsync(new DateOnly(2026, 5, 15));
        Assert.False(await Shown());
        await service.SetAsync(null); // back to what it was written with
        Assert.True(await Shown());

        await service.SetAsync(new DateOnly(2026, 5, 15));
        writer.FailWith = new HttpRequestException("down");
        Assert.Null(await reports.RewriteAsync(may));
        Assert.False(await Shown());
        writer.FailWith = null;
        await reports.RewriteAsync(may);
        Assert.True(await Shown());
        await service.SetAsync(null);
        Assert.False(await Shown());
    }

    [Fact]
    public async Task Recurring_payments_and_alerts_still_know_the_history()
    {
        await Seed();
        var longAgo = _server.Time.GetUtcNow().AddDays(-200);
        await Add("Versicherung", -300_00, "2024-08-01", longAgo);
        await Add("Versicherung", -300_00, "2025-08-01", longAgo);
        foreach (var date in new[] { "2026-01-05", "2026-02-09", "2026-03-20" }) await Add("REWE", -30_00, date, longAgo);
        await Add("REWE", -200_00, "2026-06-12");
        await Service.SetAsync(new DateOnly(2026, 6, 1));

        Assert.Contains(await _server.Get<RecurringPayments>().FindAsync(), p => p.Label == "Versicherung");
        await _server.Get<AlertService>().CheckAsync();
        await using var db = _server.Db();
        Assert.Contains("sonst meist um 30,00 €", (await db.Notifications.SingleAsync()).Body);
    }

    [Fact]
    public async Task No_alerts_about_bookings_before_it()
    {
        await Seed();
        await Add("Möbelhaus", -900_00, "2026-06-10");
        await Service.SetAsync(new DateOnly(2026, 6, 11));

        await _server.Get<AlertService>().CheckAsync();

        await using var db = _server.Db();
        Assert.Empty(await db.Notifications.ToListAsync());
    }

    [Fact]
    public async Task The_pages_follow_it()
    {
        await Seed();
        await Add("Alter Laden", -10_00, "2026-05-31");
        await Add("Neuer Laden", -20_00, "2026-06-02");
        await Service.SetAsync(new DateOnly(2026, 6, 1));
        var http = _server.CreateClient();

        foreach (var url in new[] { "/", "/transactions" })
        {
            var html = WebUtility.HtmlDecode(await http.GetStringAsync(url));
            Assert.Contains("Neuer Laden", html);
            Assert.DoesNotContain("Alter Laden", html);
            Assert.DoesNotContain("ggü. Mai", html);
        }
        var settings = WebUtility.HtmlDecode(await http.GetStringAsync("/settings"));
        Assert.Contains("Buchungen anzeigen ab", settings);
        Assert.Contains("01.06.2026", settings);
    }

    private async Task Seed(TestServer? server = null)
    {
        await using var db = (server ?? _server).Db();
        _giro = new Account { IdentificationHash = "g", Currency = "EUR", Name = "Girokonto", BalanceMinor = 1000_00 };
        db.Accounts.Add(_giro);
        await db.SaveChangesAsync();
    }

    private async Task Add(string counterparty, long minor, string date, DateTimeOffset? importedAt = null, TestServer? server = null)
    {
        await using var db = (server ?? _server).Db();
        db.Transactions.Add(new Transaction
        {
            AccountId = _giro.Id, ExternalId = $"ref:{_n++}", Currency = "EUR", AmountMinor = minor, BookingDate = DateOnly.Parse(date),
            CounterpartyName = counterparty, ImportedAt = importedAt ?? _server.Time.GetUtcNow(),
        });
        await db.SaveChangesAsync();
    }

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();
}
