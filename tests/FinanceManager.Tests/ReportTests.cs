using System.Net;
using FinanceManager.Web.Data;
using FinanceManager.Web.Notifications;
using FinanceManager.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FinanceManager.Tests;

public sealed class FakeReportWriter : IReportWriter
{
    public bool IsConfigured { get; set; } = true;
    public Exception? FailWith { get; set; }
    public List<ReportFacts> Requests { get; } = [];

    /// <summary>Requests never answer (until cancelled), as a hanging API would.</summary>
    public bool Hang { get; set; }

    public TaskCompletionSource Hanging { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<ReportText> WriteAsync(ReportFacts facts, CancellationToken ct)
    {
        Requests.Add(facts);
        if (Hang)
        {
            Hanging.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }
        if (FailWith is not null) throw FailWith;
        return new ReportText($"Im {facts.Month.ToString("MMMM", System.Globalization.CultureInfo.GetCultureInfo("de-DE"))} mehr ausgegeben als eingenommen.",
            ["Erster Absatz.", "Zweiter Absatz."]);
    }
}

public sealed class ReportTests : IAsyncDisposable
{
    private readonly FakeReportWriter _writer = new();
    private readonly FakeClassifier _classifier = new() { IsConfigured = false };
    private readonly TestServer _server;
    private Account _giro = null!, _pocket = null!;
    private int _n;

    public ReportTests()
    {
        _server = new TestServer(services: s =>
        {
            s.Replace(ServiceDescriptor.Singleton<IReportWriter>(_writer));
            s.Replace(ServiceDescriptor.Singleton<ICategoryClassifier>(_classifier));
        });
        // The server's clock starts on 15 June; the report on June comes in July.
        _server.Time.Advance(new DateTimeOffset(2026, 7, 3, 10, 0, 0, TimeSpan.Zero) - _server.Time.GetUtcNow());
    }

    private ReportService Reports => _server.Get<ReportService>();
    private DateTimeOffset Now => _server.Time.GetUtcNow();
    private static readonly DateOnly June = new(2026, 6, 1);

    [Fact]
    public async Task The_report_on_the_past_month_is_written_after_a_sync_on_the_third_and_pushed_once()
    {
        await Seed(lastSync: Now);
        await Add("Arbeitgeber GmbH", 3000_00, "2026-06-28", "Einkommen");
        await Add("Vermieter", -900_00, "2026-06-01", "Wohnen");
        await Add("REWE SAGT DANKE 4711", -60_00, "2026-06-10", "Lebensmittel");
        await Add("REWE SAGT DANKE 4712", -40_00, "2026-06-20", "Lebensmittel");
        await Add(null, -150_00, "2026-06-12", null, iban: "DE89370400440532013000");
        await Add("Sparen", -500_00, "2026-06-02", null, transferTo: _pocket); // between own accounts
        await Add("REWE", -999_00, "2026-05-10", "Lebensmittel"); // the month before

        await Reports.CheckAsync();
        await Reports.CheckAsync();

        var facts = Assert.Single(_writer.Requests);
        Assert.Equal((June, 3000m, -1150m, 5), (facts.Month, facts.Current.Income, facts.Current.Expenses, facts.Bookings));
        Assert.Equal(-999m, facts.Previous.Expenses);
        Assert.Equal([("Vermieter", 900m, 1), ("Überweisung ohne Namen", 150m, 1), ("REWE SAGT DANKE", 100m, 2)],
            facts.TopExpenses.Select(t => (t.Name, t.Amount, t.Count)));
        Assert.Equal([true, false, true], facts.TopExpenses.Select(t => t.Searchable));
        Assert.Equal(("Arbeitgeber GmbH", 3000m), (facts.TopIncome[0].Name, facts.TopIncome[0].Amount));
        Assert.Equal(100m, facts.Categories.Single(c => c.Name == "Lebensmittel").Amount);
        // IBANs stay on the server.
        Assert.DoesNotContain("DE89", ClaudeReportWriter.Prompt(facts));

        var report = Assert.Single(await _server.Db().Reports.ToListAsync());
        Assert.Equal((June, "Erster Absatz.\n\nZweiter Absatz."), (report.Month, report.Summary));
        var n = Assert.Single(await Notifications());
        Assert.Equal(("report:2026-06", "Monatsbericht Juni", "Im Juni mehr ausgegeben als eingenommen.", "/reports/2026-06"),
            (n.Key, n.Title, n.Body, n.Url));
    }

    [Fact]
    public async Task No_report_before_a_sync_on_the_third_or_later_also_when_written_by_hand_on_the_third()
    {
        await Seed(lastSync: new DateTimeOffset(2026, 7, 2, 21, 0, 0, TimeSpan.Zero)); // late on the 2nd
        await Add("REWE", -50_00, "2026-06-30", "Lebensmittel");

        await Reports.CheckAsync();
        Assert.Empty(_writer.Requests);

        // By hand on the 3rd, before that day's sync: no push for it, and written again once the sync is in.
        Assert.NotNull(await Reports.RewriteAsync(June));
        await Reports.CheckAsync();
        Assert.Single(_writer.Requests);
        Assert.Empty(await Notifications());

        await using (var db = _server.Db())
            await db.Connections.ExecuteUpdateAsync(s => s.SetProperty(c => c.LastSyncAt, Now));
        await Reports.CheckAsync();
        Assert.Equal(2, _writer.Requests.Count);
        Assert.Single(await Notifications());
    }

    [Fact]
    public async Task No_report_on_the_first_days_of_a_month_and_one_written_by_hand_then_is_written_again_with_all_bookings()
    {
        await using var server = new TestServer(services: s => s.Replace(ServiceDescriptor.Singleton<IReportWriter>(_writer)));
        server.Time.Advance(new DateTimeOffset(2026, 7, 1, 10, 0, 0, TimeSpan.Zero) - server.Time.GetUtcNow());
        await using (var db = server.Db())
        {
            db.Connections.Add(Connection(server.Time.GetUtcNow()));
            var a = new Account { IdentificationHash = "g", Currency = "EUR", Name = "Giro" };
            db.Accounts.Add(a);
            await db.SaveChangesAsync();
            db.Transactions.Add(new Transaction
            {
                AccountId = a.Id, ExternalId = "x", Currency = "EUR", AmountMinor = -10_00, BookingDate = new DateOnly(2026, 6, 5),
                CounterpartyName = "REWE", ImportedAt = server.Time.GetUtcNow(), UpdatedAt = server.Time.GetUtcNow(),
            });
            await db.SaveChangesAsync();
        }

        await server.Get<ReportService>().CheckAsync();

        Assert.Empty(_writer.Requests);

        // Written by hand on the 1st: no push, and on the 3rd written again with the bookings synced since, then pushed.
        Assert.NotNull(await server.Get<ReportService>().RewriteAsync(June));
        server.Time.Advance(TimeSpan.FromDays(2));
        await using (var db = server.Db())
            await db.Connections.ExecuteUpdateAsync(s => s.SetProperty(c => c.LastSyncAt, server.Time.GetUtcNow()));
        await server.Get<ReportService>().CheckAsync();
        await server.Get<ReportService>().CheckAsync();

        Assert.Equal(2, _writer.Requests.Count);
        Assert.Equal("report:2026-06", Assert.Single(await server.Get<NotificationService>().GetLatestAsync(10)).Key);
    }

    [Fact]
    public async Task Without_bookings_in_the_month_there_is_no_report()
    {
        await Seed(lastSync: Now);
        await Add("REWE", -50_00, "2026-07-01", "Lebensmittel");
        await Add("Sparen", -500_00, "2026-06-02", null, transferTo: _pocket);

        await Reports.CheckAsync();

        Assert.Empty(_writer.Requests);
        Assert.Empty(await _server.Db().Reports.ToListAsync());
    }

    [Fact]
    public async Task While_claude_fails_the_report_waits_and_comes_with_the_figures_alone_in_the_end()
    {
        await Seed(lastSync: Now);
        await Add("Arbeitgeber GmbH", 3000_00, "2026-06-28", "Einkommen");
        await Add("REWE", -1234_50, "2026-06-10", "Lebensmittel");
        _writer.FailWith = new HttpRequestException("overloaded");

        await Reports.CheckAsync();
        Assert.Empty(await _server.Db().Reports.ToListAsync());
        Assert.Empty(await Notifications());

        _server.Time.Advance(TimeSpan.FromDays(ReportService.GiveUpDay - 3));
        await SyncedNow();
        await Reports.CheckAsync();

        var report = Assert.Single(await _server.Db().Reports.ToListAsync());
        Assert.Null(report.Summary);
        Assert.Equal("Einnahmen 3.000,00 €, Ausgaben 1.234,50 €.", Assert.Single(await Notifications()).Body);
    }

    [Fact]
    public async Task The_report_waits_for_bookings_still_to_be_sorted()
    {
        _classifier.IsConfigured = true;
        await Seed(lastSync: Now);
        var open = await Add("REWE", -50_00, "2026-06-10", null);

        await Reports.CheckAsync();
        Assert.Empty(_writer.Requests);

        await using (var db = _server.Db())
            await db.Transactions.Where(t => t.Id == open).ExecuteUpdateAsync(s => s.SetProperty(t => t.CategorySource, CategorySource.Unclear));
        await Reports.CheckAsync();
        Assert.Single(_writer.Requests);
    }


    [Fact]
    public async Task A_push_that_did_not_go_out_follows_on_the_next_run()
    {
        await Seed(lastSync: Now);
        await Add("REWE", -50_00, "2026-06-10", "Lebensmittel");
        await using (var db = _server.Db())
        {
            db.Reports.Add(new MonthlyReport { Month = June, CreatedAt = Now, Complete = true, Headline = "Ruhiger Juni.", Summary = "Text." });
            await db.SaveChangesAsync();
        }

        await Reports.CheckAsync();

        Assert.Empty(_writer.Requests);
        Assert.Equal("Ruhiger Juni.", Assert.Single(await Notifications()).Body);
    }

    [Fact]
    public async Task A_price_increase_in_the_month_is_reported_though_the_next_payment_is_booked_already()
    {
        await Seed(lastSync: Now);
        foreach (var d in new[] { "2026-02-01", "2026-03-01", "2026-04-01", "2026-05-01" }) await Add("Netflix", -12_99, d, null);
        await Add("Netflix", -13_99, "2026-06-01", null);
        await Add("Netflix", -13_99, "2026-07-01", null);

        var facts = await _server.Get<ReportQueries>().GetFactsAsync(June);

        Assert.Equal(new PriceChange("Netflix", 12.99m, 13.99m), Assert.Single(facts.PriceIncreases));
        Assert.Empty((await _server.Get<ReportQueries>().GetFactsAsync(new DateOnly(2026, 5, 1))).PriceIncreases);
        // The next payment at the new price is no news in the following report.
        Assert.Empty((await _server.Get<ReportQueries>().GetFactsAsync(new DateOnly(2026, 7, 1))).PriceIncreases);
    }

    [Fact]
    public async Task An_older_month_gets_the_six_months_before_it()
    {
        await Seed(lastSync: Now);
        await Add("REWE", -10_00, "2025-02-15", null);
        await Add("REWE", -20_00, "2025-09-15", null);

        // Ten months back: the dashboard's window (ending with this month) would start only in August.
        var facts = await _server.Get<ReportQueries>().GetFactsAsync(new DateOnly(2025, 9, 1));

        Assert.Equal([new DateOnly(2025, 3, 1), new(2025, 4, 1), new(2025, 5, 1), new(2025, 6, 1), new(2025, 7, 1), new(2025, 8, 1)],
            facts.MonthsBefore.Select(m => m.Month));
        Assert.All(facts.MonthsBefore, m => Assert.Equal(0m, m.Expenses));
        // Not before the month of the first booking.
        Assert.Equal(5, (await _server.Get<ReportQueries>().GetFactsAsync(new DateOnly(2025, 7, 1))).MonthsBefore.Count);
    }

    [Fact]
    public async Task A_name_that_is_an_iban_is_not_sent_to_claude()
    {
        await Seed(lastSync: Now);
        await Add("DE89 3704 0044 0532 0130 00", -80_00, "2026-06-10", null);

        var facts = await _server.Get<ReportQueries>().GetFactsAsync(June);

        Assert.Equal(("Überweisung ohne Namen", false), (facts.TopExpenses[0].Name, facts.TopExpenses[0].Searchable));
        Assert.DoesNotContain("DE89", ClaudeReportWriter.Prompt(facts));
    }

    [Fact]
    public async Task An_iban_in_a_name_is_cut_off_at_the_end_and_masked_inside()
    {
        await Seed(lastSync: Now);
        await Add("Max Mustermann DE02 1203 0000 0000 2020 51", -50_00, "2026-06-10", null);
        await Add("Erika DE89370400440532013000 Muster", -20_00, "2026-06-11", null);

        var facts = await _server.Get<ReportQueries>().GetFactsAsync(June);

        Assert.Equal([("Max Mustermann", true), ("Erika [IBAN] Muster", false)], facts.TopExpenses.Select(t => (t.Name, t.Searchable)));
        Assert.DoesNotContain("DE89", ClaudeReportWriter.Prompt(facts));
        Assert.DoesNotContain("DE02", ClaudeReportWriter.Prompt(facts));
    }

    [Fact]
    public async Task A_connection_that_expired_after_the_due_sync_still_gets_its_report()
    {
        await Seed(lastSync: Now);
        await Add("REWE", -50_00, "2026-06-10", "Lebensmittel");
        await using (var db = _server.Db())
            await db.Connections.ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, ConnectionStatus.Expired));

        await Reports.CheckAsync();

        Assert.Single(await _server.Db().Reports.ToListAsync());
    }
    [Fact]
    public async Task With_the_push_switched_off_the_report_is_written_without_one()
    {
        await Seed(lastSync: Now);
        await Add("REWE", -50_00, "2026-06-10", "Lebensmittel");
        await using (var db = _server.Db()) await AlertSettings.SetAsync(db, AlertKind.MonthlyReport, on: false);

        await Reports.CheckAsync();

        Assert.Single(await _server.Db().Reports.ToListAsync());
        Assert.Empty(await Notifications());

        // Switched on later: no news weeks after.
        await using (var db = _server.Db()) await AlertSettings.SetAsync(db, AlertKind.MonthlyReport, on: true);
        await Reports.CheckAsync();
        Assert.Empty(await Notifications());
    }

    [Fact]
    public async Task A_report_can_be_written_for_an_older_month_and_a_failed_rewrite_keeps_the_text()
    {
        await Seed(lastSync: null);
        await Add("REWE", -50_00, "2026-04-10", "Lebensmittel");
        var april = new DateOnly(2026, 4, 1);
        Assert.Equal([June, new DateOnly(2026, 5, 1), april], await Reports.GetMonthsAsync());

        Assert.NotNull(await Reports.RewriteAsync(april));
        _writer.FailWith = new HttpRequestException("overloaded");
        Assert.Null(await Reports.RewriteAsync(april));

        Assert.Equal("Erster Absatz.\n\nZweiter Absatz.", (await Reports.GetAsync(april))!.Summary);
        Assert.Empty(await Notifications());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Reports.RewriteAsync(new DateOnly(2026, 7, 1)));
    }

    [Fact]
    public async Task The_report_page_shows_the_text_and_the_figures()
    {
        await Seed(lastSync: Now);
        await Add("Vermieter", -900_00, "2026-06-01", "Wohnen");
        await Add("Arbeitgeber GmbH", 3000_00, "2026-06-28", "Einkommen");
        await Reports.CheckAsync();

        var html = WebUtility.HtmlDecode(await _server.CreateClient().GetStringAsync("/reports/2026-06"));

        Assert.Contains("Im Juni mehr ausgegeben als eingenommen.", html);
        Assert.Contains("Zweiter Absatz.", html);
        Assert.Contains("Vermieter", html);
        Assert.Contains("70 %", html); // savings rate
        // Without a month: the latest one.
        Assert.Contains("Juni 2026", WebUtility.HtmlDecode(await _server.CreateClient().GetStringAsync("/reports")));
    }

    [Fact]
    public void Claudes_answer_is_parsed_and_a_long_headline_shortened()
    {
        var text = ClaudeReportWriter.Parse($$"""{"headline":"{{new string('a', 300)}}","paragraphs":[" Eins. ","","Zwei."]}""");

        Assert.Equal(ClaudeReportWriter.HeadlineLength, text.Headline.Length);
        Assert.Equal(["Eins.", "Zwei."], text.Paragraphs);
        Assert.Throws<InvalidOperationException>(() => ClaudeReportWriter.Parse("""{"headline":"","paragraphs":["x"]}"""));
        // Not inside an emoji: the cut falls before it.
        var emoji = ClaudeReportWriter.Parse($$"""{"headline":"{{new string('a', 158)}}😀{{new string('b', 50)}}","paragraphs":["x"]}""");
        Assert.Equal(new string('a', 158) + "…", emoji.Headline);
    }

    private static BankConnection Connection(DateTimeOffset? lastSync) => new()
    {
        AspspName = "C24", AspspCountry = "DE", State = Guid.NewGuid().ToString(), Status = ConnectionStatus.Active, LastSyncAt = lastSync,
    };

    private async Task Seed(DateTimeOffset? lastSync)
    {
        await using var db = _server.Db();
        db.Connections.Add(Connection(lastSync));
        _giro = new Account { IdentificationHash = "g", Currency = "EUR", Name = "Girokonto" };
        _pocket = new Account { IdentificationHash = "p", Currency = "EUR", Name = "Pocket", Kind = AccountKind.Pocket };
        db.Accounts.AddRange(_giro, _pocket);
        await db.SaveChangesAsync();
    }

    private async Task SyncedNow()
    {
        await using var db = _server.Db();
        await db.Connections.ExecuteUpdateAsync(s => s.SetProperty(c => c.LastSyncAt, Now));
    }

    private async Task<int> Add(string? counterparty, long amountMinor, string date, string? category, string? iban = null,
        Account? transferTo = null)
    {
        await using var db = _server.Db();
        int? categoryId = category is null ? null : (await db.Categories.SingleAsync(c => c.Name == category)).Id;
        var t = new Transaction
        {
            AccountId = _giro.Id, ExternalId = $"ref:{_n++}", Currency = "EUR", AmountMinor = amountMinor, BookingDate = DateOnly.Parse(date),
            CounterpartyName = counterparty, CounterpartyIban = iban, ImportedAt = Now, UpdatedAt = Now, TransferAccountId = transferTo?.Id,
            CategoryId = categoryId, CategorySource = categoryId is null ? CategorySource.None : CategorySource.User,
        };
        db.Transactions.Add(t);
        await db.SaveChangesAsync();
        return t.Id;
    }

    private async Task<List<Notification>> Notifications() => await _server.Get<NotificationService>().GetLatestAsync(50);

    [Fact]
    public async Task A_text_that_stays_because_Claude_failed_keeps_its_time()
    {
        await Seed(lastSync: null);
        await Add("REWE", -10_00, "2026-06-05", "Lebensmittel");
        var written = (await Reports.RewriteAsync(June))!.CreatedAt;

        _server.Time.Advance(TimeSpan.FromDays(5)); // the worker gives up on a new text
        await using (var db = _server.Db())
        {
            db.Connections.Add(new BankConnection { AspspName = "C24", AspspCountry = "DE", State = "late", LastSyncAt = Now });
            await db.SaveChangesAsync();
        }
        _writer.FailWith = new HttpRequestException("down");
        await Reports.CheckAsync();

        var report = (await Reports.GetAsync(June))!;
        Assert.True(report.Complete);
        Assert.Equal(written, report.CreatedAt);
    }

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();
}

public sealed class ReportWorkerTests
{
    [Fact]
    public async Task A_requested_sync_does_not_wait_for_a_hanging_report()
    {
        var bank = new FakeBank();
        // A booking in May: on 15 June the report on May is due after the first sync.
        bank.Transactions["uid-1"] = [FakeBank.Debit("r1", "12.34", "2026-05-10", "REWE")];
        var writer = new FakeReportWriter { Hang = true };
        var settings = new Dictionary<string, string>(BankConnectionTests.Configured) { ["FinanceManager:Sync:Enabled"] = "true" };
        await using var server = new TestServer(services: s =>
        {
            s.Replace(ServiceDescriptor.Singleton<FinanceManager.Web.Banking.IEnableBankingApi>(bank));
            s.Replace(ServiceDescriptor.Singleton<IReportWriter>(writer));
        }, settings: settings);
        var http = server.CreateClient(new() { AllowAutoRedirect = false });
        await server.Get<FinanceManager.Web.Banking.BankConnectionService>().StartAsync("https://x/bank/callback");
        await http.GetAsync($"/bank/callback?code=c&state={bank.Authorizations[0].State}");

        await writer.Hanging.Task.WaitAsync(TimeSpan.FromSeconds(10));
        server.Get<FinanceManager.Web.Banking.ISyncTrigger>().Request();

        for (var i = 0; i < 100; i++)
        {
            if (bank.TransactionRequests.Count >= 2) return;
            await Task.Delay(50);
        }
        Assert.Fail("The requested sync waited for the report");
    }
}
