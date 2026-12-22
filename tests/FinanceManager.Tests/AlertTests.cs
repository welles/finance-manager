using System.Net;
using FinanceManager.Web.Banking;
using FinanceManager.Web.Data;
using FinanceManager.Web.Notifications;
using FinanceManager.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FinanceManager.Tests;

public sealed class AlertTests : IAsyncDisposable
{
    // The test server's clock: 15 June 2026, 10:00 UTC.
    private readonly TestServer _server = new();
    private Account _giro = null!, _other = null!;
    private int _n;

    private AlertService Alerts => _server.Get<AlertService>();
    private DateTimeOffset Now => _server.Time.GetUtcNow();
    private DateTimeOffset LongAgo => Now.AddDays(-200);

    [Fact]
    public async Task Unusually_high_spending_at_a_known_counterparty_is_reported_once()
    {
        await Seed();
        foreach (var (d, a) in new[] { ("2026-03-02", 28_00L), ("2026-04-02", 31_00L), ("2026-05-02", 30_00L) }) await Add("REWE", a, d, LongAgo);
        var big = await Add("REWE", 95_00, "2026-06-12", Now);
        await Add("Bäcker", 3_00, "2026-03-01", LongAgo);
        await Add("Bäcker", 3_00, "2026-04-01", LongAgo);
        await Add("Bäcker", 3_00, "2026-05-01", LongAgo);
        await Add("Bäcker", 9_00, "2026-06-13", Now); // three times as much, but only 6 € more

        await Alerts.CheckAsync();
        await Alerts.CheckAsync();

        var n = Assert.Single(await Notifications());
        Assert.Equal(("Ungewöhnliche Ausgabe", $"unusual:{big}"), (n.Title, n.Key));
        Assert.Equal("95,00 € an REWE am 12. Juni, sonst meist um 30,00 €.", n.Body);
        Assert.Equal("/transactions?q=REWE", n.Url);
    }

    [Fact]
    public async Task A_large_first_payment_is_reported_and_old_or_small_ones_are_not()
    {
        await Seed();
        await Add("Möbelhaus", 600_00, "2026-06-14", Now);
        await Add("Elektromarkt", 400_00, "2026-06-14", Now);
        // Booked weeks ago but fetched now (the first sync of two years): no news.
        await Add("Autohaus", 5000_00, "2026-04-01", Now);
        // Booked recently but fetched long ago (not new any more).
        await Add("Juwelier", 900_00, "2026-06-10", Now.AddDays(-4), account: _other);

        await Alerts.CheckAsync();

        var n = Assert.Single(await Notifications());
        Assert.Equal(("Große Ausgabe", "600,00 € an Möbelhaus am 14. Juni, zum ersten Mal an diese Gegenpartei."), (n.Title, n.Body));
    }

    [Fact]
    public async Task The_same_amount_twice_within_days_is_a_possible_duplicate()
    {
        await Seed();
        var first = await Add("Zalando", 49_99, "2026-06-11", Now);
        var second = await Add("Zalando", 49_99, "2026-06-12", Now);
        await Add("Kiosk", 5_00, "2026-06-12", Now);
        await Add("Kiosk", 5_00, "2026-06-12", Now); // small
        await Add("Versand", 30_00, "2026-06-12", Now);
        await Add("Versand", 30_00, "2026-06-12", Now, account: _other); // other account

        await Alerts.CheckAsync();

        var n = Assert.Single(await Notifications());
        Assert.Equal(($"duplicate:{first}:2", "Doppelte Abbuchung?"), (n.Key, n.Title));
        Assert.Equal("2 × 49,99 € an Zalando am 11. Juni und 12. Juni. Bitte prüfen.", n.Body);
    }

    [Fact]
    public async Task Three_equal_debits_give_one_alert_with_the_count()
    {
        await Seed();
        var first = await Add("Zalando", 49_99, "2026-06-11", Now);
        await Add("Zalando", 49_99, "2026-06-11", Now);
        await Add("Zalando", 49_99, "2026-06-12", Now);

        await Alerts.CheckAsync();

        var n = Assert.Single(await Notifications());
        Assert.Equal(($"duplicate:{first}:3", "Mehrfache Abbuchung?", "3 × 49,99 € an Zalando am 11. Juni und 12. Juni. Bitte prüfen."),
            (n.Key, n.Title, n.Body));
    }

    [Fact]
    public async Task A_yearly_payment_a_little_over_a_year_later_is_no_first_payment()
    {
        await Seed();
        await Add("Versicherung AG", 600_00, "2025-05-25", LongAgo); // 386 days before
        await Add("Versicherung AG", 600_00, "2026-06-14", Now);

        await Alerts.CheckAsync();

        Assert.Empty(await Notifications());
    }

    [Fact]
    public async Task With_one_or_two_earlier_payments_the_largest_one_is_the_measure()
    {
        await Seed();
        await Add("Shop", 10_00, "2026-05-10", LongAgo);
        var big = await Add("Shop", 5000_00, "2026-06-14", Now);
        await Add("Café", 4_00, "2026-05-10", LongAgo);
        await Add("Café", 30_00, "2026-06-14", Now); // more than double, but not 50 € more

        await Alerts.CheckAsync();

        var n = Assert.Single(await Notifications());
        Assert.Equal(($"unusual:{big}", "5.000,00 € an Shop am 14. Juni, bisher höchstens 10,00 €."), (n.Key, n.Body));
    }

    [Fact]
    public async Task The_same_price_increase_is_reported_once_over_the_following_payments()
    {
        await Seed();
        foreach (var d in new[] { "2026-02-05", "2026-03-05", "2026-04-05", "2026-05-05" }) await Add("Netflix", 12_99, d, LongAgo);
        await Add("Netflix", 13_99, "2026-06-05", Now);
        await Alerts.CheckAsync();

        // A month later the next payment at the new price comes in.
        _server.Time.Advance(TimeSpan.FromDays(30));
        await Add("Netflix", 13_99, "2026-07-05", _server.Time.GetUtcNow());
        await Alerts.CheckAsync();

        Assert.Equal(["Preiserhöhung"], (await Notifications()).Select(n => n.Title));
    }

    [Fact]
    public async Task A_price_increase_that_came_with_an_earlier_sync_is_not_reported()
    {
        await Seed();
        foreach (var d in new[] { "2026-01-05", "2026-02-05", "2026-03-05", "2026-04-05" }) await Add("Netflix", 12_99, d, LongAgo);
        // The new price came before alerts were looked at (or while they were off); now only the next payment arrives.
        await Add("Netflix", 13_99, "2026-05-05", LongAgo);
        await Add("Netflix", 13_99, "2026-06-05", Now);

        await Alerts.CheckAsync();

        Assert.Empty(await Notifications());
    }

    [Fact]
    public async Task A_price_increase_is_found_also_for_counterparties_known_only_by_iban()
    {
        await Seed();
        foreach (var d in new[] { "2026-02-05", "2026-03-05", "2026-04-05", "2026-05-05" })
            await Add(null, 9_99, d, LongAgo, iban: "DE89370400440532013000");
        await Add(null, 10_99, "2026-06-05", Now, iban: "DE89370400440532013000");

        await Alerts.CheckAsync();

        Assert.Equal("DE89370400440532013000 kostet jetzt 10,99 € statt 9,99 €.", Assert.Single(await Notifications()).Body);
    }

    [Fact]
    public async Task A_yearly_payment_370_days_later_is_no_first_payment()
    {
        await Seed();
        await Add("Versicherung AG", 600_00, "2025-06-09", LongAgo); // 370 days before, inside the loaded history
        await Add("Versicherung AG", 600_00, "2026-06-14", Now);

        await Alerts.CheckAsync();

        Assert.Empty(await Notifications());
    }

    [Fact]
    public async Task A_chain_of_equal_debits_is_one_group()
    {
        await Seed();
        var first = await Add("Zalando", 49_99, "2026-06-04", Now);
        await Add("Zalando", 49_99, "2026-06-06", Now);
        await Add("Zalando", 49_99, "2026-06-09", Now); // 5 days after the first, 3 after the second

        await Alerts.CheckAsync();

        var n = Assert.Single(await Notifications());
        Assert.Equal(($"duplicate:{first}:3", "3 × 49,99 € an Zalando am 4. Juni, 6. Juni und 9. Juni. Bitte prüfen."), (n.Key, n.Body));
    }

    [Fact]
    public async Task Links_for_counterparties_known_only_by_iban_find_their_bookings()
    {
        await Seed();
        await Add(null, 600_00, "2026-06-14", Now, iban: "DE89370400440532013000");
        await Add("EDEKA", 2_00, "2026-06-11", LongAgo);
        await Alerts.CheckAsync();

        var url = Assert.Single(await Notifications()).Url!;
        var html = WebUtility.HtmlDecode(await _server.CreateClient().GetStringAsync(url));

        Assert.Equal("/transactions?q=DE89370400440532013000", url);
        Assert.Contains("-600,00 €", html);
        Assert.DoesNotContain("EDEKA", html);
    }

    [Fact]
    public async Task A_late_booking_of_last_month_can_still_exceed_its_budget()
    {
        await Seed();
        var food = await Budget("Lebensmittel", 100m);
        _server.Time.SetUtcNow(new DateTimeOffset(2026, 7, 1, 8, 0, 0, TimeSpan.Zero));
        await Add("REWE", 70_00, "2026-06-10", LongAgo, food);
        await Add("REWE", 45_00, "2026-06-30", _server.Time.GetUtcNow(), food); // fetched on 1 July
        await Add("REWE", 2_00, "2026-05-30", _server.Time.GetUtcNow().AddDays(-40), food);

        await Alerts.CheckAsync();

        var n = Assert.Single(await Notifications());
        Assert.Equal(("Budget überschritten: Lebensmittel", "115,00 € von 100,00 € im Juni, 15,00 € darüber."), (n.Title, n.Body));
    }

    [Fact]
    public async Task The_same_amount_paid_regularly_is_a_habit_not_a_duplicate()
    {
        await Seed();
        // A day ticket, often and long before.
        foreach (var d in new[] { "2026-03-02", "2026-03-04", "2026-04-07", "2026-04-09", "2026-05-12" }) await Add("Verkehrsbetriebe", 22_00, d, LongAgo);
        await Add("Verkehrsbetriebe", 22_00, "2026-06-11", Now);
        await Add("Verkehrsbetriebe", 22_00, "2026-06-12", Now);

        await Alerts.CheckAsync();

        Assert.Empty(await Notifications());
    }

    [Fact]
    public async Task A_monthly_payment_debited_twice_is_reported()
    {
        await Seed();
        foreach (var d in new[] { "2026-03-01", "2026-04-01", "2026-05-01" }) await Add("Vermieter", 900_00, d, LongAgo);
        var first = await Add("Vermieter", 900_00, "2026-06-01", Now.AddDays(-1));
        await Add("Vermieter", 900_00, "2026-06-02", Now);

        await Alerts.CheckAsync();

        var n = Assert.Single(await Notifications());
        Assert.Equal(($"duplicate:{first}:2", "Doppelte Abbuchung?"), (n.Key, n.Title));
    }

    [Fact]
    public async Task A_transfer_to_an_own_account_not_linked_yet_is_no_payment()
    {
        await Seed();
        await using (var db = _server.Db())
        {
            // Earlier transfers to the Tagesgeld, linked.
            foreach (var (id, day) in new[] { ("t1", 2), ("t2", 4) })
                db.Transactions.Add(new Transaction
                {
                    AccountId = _giro.Id, ExternalId = id, Currency = "EUR", AmountMinor = -1000_00, BookingDate = new DateOnly(2026, day, 2),
                    CounterpartyName = "Rücklagen", TransferAccountId = _other.Id, ImportedAt = LongAgo, UpdatedAt = LongAgo,
                });
            await db.SaveChangesAsync();
        }
        // Today's, its credit not fetched yet.
        await Add("Rücklagen", 1000_00, "2026-06-14", Now);
        await Add("Rücklagen", 1000_00, "2026-06-15", Now);

        await Alerts.CheckAsync();

        Assert.Empty(await Notifications());
    }

    [Fact]
    public async Task A_blank_name_goes_by_the_iban_in_text_and_link()
    {
        await Seed();
        await Add("  ", 600_00, "2026-06-14", Now, iban: "DE89370400440532013000");

        await Alerts.CheckAsync();

        var n = Assert.Single(await Notifications());
        Assert.Equal(("600,00 € an DE89370400440532013000 am 14. Juni, zum ersten Mal an diese Gegenpartei.", "/transactions?q=DE89370400440532013000"),
            (n.Body, n.Url));
    }

    [Fact]
    public async Task A_late_booking_checks_last_month_only_for_its_own_category()
    {
        await Seed();
        var food = await Budget("Lebensmittel", 300m); // lowered after June, when it was 500
        var car = await Budget("Mobilität", 1000m);
        _server.Time.SetUtcNow(new DateTimeOffset(2026, 7, 1, 8, 0, 0, TimeSpan.Zero));
        await Add("REWE", 400_00, "2026-06-10", LongAgo, food);
        await Add("Aral", 60_00, "2026-06-30", _server.Time.GetUtcNow(), car); // late, but another category

        await Alerts.CheckAsync();

        Assert.Empty(await Notifications());
    }

    [Fact]
    public async Task A_merchant_that_double_charged_before_is_reported_again()
    {
        await Seed();
        // Twice before, both reported back then.
        var march = await Add("Shop", 49_99, "2026-03-10", LongAgo);
        await Add("Shop", 49_99, "2026-03-11", LongAgo);
        var april = await Add("Shop", 49_99, "2026-04-10", LongAgo);
        await Add("Shop", 49_99, "2026-04-11", LongAgo);
        await _server.Get<NotificationService>().NotifyAsync($"duplicate:{march}:2", "Doppelte Abbuchung?", "…", null);
        await _server.Get<NotificationService>().NotifyAsync($"duplicate:{april}:2", "Doppelte Abbuchung?", "…", null);
        var june = await Add("Shop", 49_99, "2026-06-12", Now);
        await Add("Shop", 49_99, "2026-06-13", Now);

        await Alerts.CheckAsync();

        Assert.Contains(await Notifications(), n => n.Key == $"duplicate:{june}:2");
    }

    [Fact]
    public async Task Search_matches_an_iban_only_when_it_is_one()
    {
        await Seed();
        await Add(null, 10_00, "2026-06-10", LongAgo, iban: "DE89370400440532013000");
        await Add("Händler", 20_00, "2026-06-11", LongAgo);
        var queries = _server.Get<TransactionQueries>();

        Assert.Single(await queries.SearchAsync("DE89 3704 0044 0532 0130 00", 0, 10));
        Assert.Empty(await queries.SearchAsync("0532", 0, 10)); // a number in an IBAN is no search hit
    }

    [Fact]
    public async Task A_habit_that_starts_while_alerts_are_on_goes_quiet_after_a_few_weeks()
    {
        await Seed();
        var start = new DateTimeOffset(2026, 6, 22, 20, 0, 0, TimeSpan.Zero); // a Monday after the test clock's start
        var counts = new List<int>();
        for (var week = 0; week < 8; week++)
        {
            var monday = start.AddDays(7 * week);
            _server.Time.SetUtcNow(monday);
            await Add("Verkehrsbetriebe", 22_00, DateOnly.FromDateTime(monday.UtcDateTime).ToString("yyyy-MM-dd"), monday);
            _server.Time.SetUtcNow(monday.AddDays(2));
            await Add("Verkehrsbetriebe", 22_00, DateOnly.FromDateTime(monday.AddDays(2).UtcDateTime).ToString("yyyy-MM-dd"), monday.AddDays(2));
            await Alerts.CheckAsync();
            counts.Add((await Notifications()).Count);
        }

        Assert.True(counts[^1] < 8, $"reports: {string.Join(",", counts)}");
        Assert.Equal(counts[^3], counts[^1]); // quiet in the last weeks
    }

    [Fact]
    public async Task Search_for_an_iban_shaped_reference_still_finds_the_purpose()
    {
        await Seed();
        await using (var db = _server.Db())
        {
            db.Transactions.Add(new Transaction
            {
                AccountId = _giro.Id, ExternalId = "sepa", Currency = "EUR", AmountMinor = -30_00, BookingDate = new DateOnly(2026, 6, 10),
                CounterpartyName = "Stadtwerke", RemittanceInformation = "Abschlag Juni Gläubiger-ID DE98ZZZ09999999999",
            });
            await db.SaveChangesAsync();
        }

        var found = await _server.Get<TransactionQueries>().SearchAsync("DE98ZZZ09999999999", 0, 10);

        Assert.Equal(["Stadtwerke"], found.Select(t => t.CounterpartyName));
    }

    [Fact]
    public async Task A_daily_payment_of_the_same_amount_is_a_habit()
    {
        await Seed();
        for (var day = new DateOnly(2026, 3, 2); day <= new DateOnly(2026, 6, 12); day = day.AddDays(1))
        {
            if (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
            await Add("Verkehrsbetriebe", 22_00, day.ToString("yyyy-MM-dd"), day >= new DateOnly(2026, 6, 11) ? Now : LongAgo);
        }

        await Alerts.CheckAsync();

        Assert.Empty(await Notifications());
    }

    [Fact]
    public async Task A_group_is_reported_once_while_the_days_go_by()
    {
        await Seed();
        // One chain imported together; as the days go by its first booking leaves the recent days.
        foreach (var d in new[] { "2026-05-29", "2026-06-01", "2026-06-04" }) await Add("Shop", 49_99, d, Now);
        await Alerts.CheckAsync();
        _server.Time.Advance(TimeSpan.FromDays(1));
        await Alerts.CheckAsync();
        _server.Time.Advance(TimeSpan.FromDays(1));
        await Alerts.CheckAsync();
        _server.Time.Advance(TimeSpan.FromDays(1));
        await Alerts.CheckAsync();

        Assert.Single(await Notifications());
    }

    [Fact]
    public async Task Purchases_through_a_payment_service_are_not_compared_with_each_other()
    {
        await Seed();
        foreach (var (d, a) in new[] { ("2026-03-02", 12_00L), ("2026-04-02", 15_00L), ("2026-05-02", 20_00L) }) await Add("PayPal Europe", a, d, LongAgo);
        await Add("PayPal Europe", 120_00, "2026-06-12", Now);
        await Add("Klarna", 900_00, "2026-06-13", Now);

        await Alerts.CheckAsync();

        Assert.Empty(await Notifications());
    }

    [Fact]
    public async Task An_iban_stored_with_spaces_is_found_by_the_alert_link()
    {
        await Seed();
        await Add(null, 600_00, "2026-06-14", Now, iban: "DE89 3704 0044 0532 0130 00");
        await Alerts.CheckAsync();

        var url = Assert.Single(await Notifications()).Url!;
        var html = WebUtility.HtmlDecode(await _server.CreateClient().GetStringAsync(url));

        Assert.Contains("-600,00 €", html);
    }

    [Fact]
    public async Task Spending_exactly_the_budget_is_no_excess()
    {
        await Seed();
        var home = await Budget("Wohnen", 900m);
        await Add("Vermieter", 900_00, "2026-06-01", LongAgo, home);

        await Alerts.CheckAsync();

        var n = Assert.Single(await Notifications());
        Assert.Equal(("Budget fast ausgeschöpft: Wohnen", "900,00 € von 900,00 € im Juni: ganz ausgeschöpft."), (n.Title, n.Body));
    }

    [Fact]
    public async Task A_group_that_grows_is_reported_again_with_the_new_count()
    {
        await Seed();
        await Add("Zalando", 49_99, "2026-06-11", Now);
        await Add("Zalando", 49_99, "2026-06-12", Now);
        await Alerts.CheckAsync();
        await Add("Zalando", 49_99, "2026-06-13", Now);
        await Alerts.CheckAsync();

        Assert.Equal(["3 × 49,99 €", "2 × 49,99 €"], (await Notifications()).Select(n => n.Body[..11]));
    }

    [Fact]
    public async Task Card_payments_with_changing_numbers_are_named_and_linked_by_what_they_share()
    {
        await Seed();
        await Add("REWE SAGT DANKE 4711", 49_99, "2026-06-11", Now);
        await Add("REWE SAGT DANKE 4712", 49_99, "2026-06-12", Now);
        await Alerts.CheckAsync();

        var n = Assert.Single(await Notifications());
        Assert.Equal(("2 × 49,99 € an REWE SAGT DANKE am 11. Juni und 12. Juni. Bitte prüfen.", "/transactions?q=REWE%20SAGT%20DANKE"),
            (n.Body, n.Url));
        Assert.Equal(2, (await _server.Get<TransactionQueries>().SearchAsync("REWE SAGT DANKE", 0, 10)).Count);
    }

    [Fact]
    public async Task Two_large_payments_on_the_first_day_are_one_first_payment()
    {
        await Seed();
        var deposit = await Add("Autohaus", 600_00, "2026-06-14", Now);
        await Add("Autohaus", 900_00, "2026-06-14", Now);

        await Alerts.CheckAsync();

        Assert.Equal($"unusual:{deposit}", Assert.Single(await Notifications(), n => n.Title == "Große Ausgabe").Key);
    }

    [Fact]
    public async Task After_weeks_without_sync_the_bookings_fetched_now_are_checked_too()
    {
        await Seed();
        foreach (var (d, a) in new[] { ("2026-03-02", 28_00L), ("2026-04-02", 31_00L), ("2026-05-02", 30_00L) }) await Add("REWE", a, d, LongAgo);
        // Booked three weeks ago, fetched only now after an expired consent.
        var big = await Add("REWE", 95_00, "2026-05-25", Now);

        await Alerts.CheckAsync();

        Assert.Equal($"unusual:{big}", Assert.Single(await Notifications()).Key);
    }

    [Fact]
    public async Task A_new_daily_habit_is_reported_at_most_twice()
    {
        await Seed();
        var day = new DateTimeOffset(2026, 6, 22, 20, 0, 0, TimeSpan.Zero); // Monday
        for (var i = 0; i < 15; i++, day = day.AddDays(day.DayOfWeek == DayOfWeek.Friday ? 3 : 1))
        {
            _server.Time.SetUtcNow(day);
            await Add("Verkehrsbetriebe", 22_00, DateOnly.FromDateTime(day.UtcDateTime).ToString("yyyy-MM-dd"), day);
            await Alerts.CheckAsync();
        }

        Assert.Equal(["Mehrfache Abbuchung?", "Doppelte Abbuchung?"], (await Notifications()).Select(n => n.Title));
    }

    [Fact]
    public async Task Names_with_digits_inside_keep_them()
    {
        await Seed();
        await Add("Check24 Vergleichsportal", 49_99, "2026-06-11", Now);
        await Add("Check24 Vergleichsportal", 49_99, "2026-06-12", Now);

        await Alerts.CheckAsync();

        Assert.Contains("an Check24 Vergleichsportal am", Assert.Single(await Notifications()).Body);
    }

    [Fact]
    public async Task One_chance_transfer_link_does_not_silence_a_shop()
    {
        await Seed();
        await using (var db = _server.Db())
        {
            // A card payment once paired with a Tagesgeld credit by amount and date.
            db.Transactions.Add(new Transaction
            {
                AccountId = _giro.Id, ExternalId = "chance", Currency = "EUR", AmountMinor = -50_00, BookingDate = new DateOnly(2026, 5, 2),
                CounterpartyName = "REWE", TransferAccountId = _other.Id, ImportedAt = LongAgo, UpdatedAt = LongAgo,
            });
            await db.SaveChangesAsync();
        }
        await Add("REWE", 49_99, "2026-06-11", Now);
        await Add("REWE", 49_99, "2026-06-12", Now);

        await Alerts.CheckAsync();

        Assert.Equal("Doppelte Abbuchung?", Assert.Single(await Notifications()).Title);
    }

    [Fact]
    public async Task A_triple_debit_fetched_after_an_outage_is_reported()
    {
        await Seed();
        await Add("Zalando", 10_00, "2026-03-01", LongAgo); // the account had bookings before
        // Four weeks ago, fetched only now.
        await Add("Shop", 49_99, "2026-05-18", Now);
        await Add("Shop", 49_99, "2026-05-19", Now);
        await Add("Shop", 49_99, "2026-05-20", Now);

        await Alerts.CheckAsync();

        Assert.Equal("Mehrfache Abbuchung?", Assert.Single(await Notifications()).Title);
    }

    [Fact]
    public async Task A_habit_in_the_history_of_a_first_sync_is_known()
    {
        await Seed();
        // A new connection: two years come at once, a day ticket every working day among them.
        for (var day = new DateOnly(2026, 3, 2); day <= new DateOnly(2026, 6, 12); day = day.AddDays(1))
            if (day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                await Add("Verkehrsbetriebe", 22_00, day.ToString("yyyy-MM-dd"), Now);

        await Alerts.CheckAsync();

        Assert.Empty(await Notifications());
    }

    [Fact]
    public async Task A_number_in_the_middle_of_the_name_is_left_out_of_the_link()
    {
        await Seed();
        await Add("REWE 4711 Markt", 49_99, "2026-06-11", Now);
        await Add("REWE 4712 Markt", 49_99, "2026-06-12", Now);

        await Alerts.CheckAsync();

        var n = Assert.Single(await Notifications());
        Assert.Equal(("2 × 49,99 € an REWE am 11. Juni und 12. Juni. Bitte prüfen.", "/transactions?q=REWE"), (n.Body, n.Url));
    }

    [Fact]
    public async Task Many_days_are_given_as_a_span()
    {
        await Seed();
        foreach (var d in new[] { "2026-06-02", "2026-06-03", "2026-06-04", "2026-06-05", "2026-06-08", "2026-06-09" })
            await Add("Kantine", 25_00, d, Now);

        await Alerts.CheckAsync();

        Assert.Equal("6 × 25,00 € an Kantine vom 2. Juni bis 9. Juni. Bitte prüfen.", Assert.Single(await Notifications()).Body);
    }

    [Fact]
    public async Task A_name_made_to_stall_the_label_does_not()
    {
        await Seed();
        var name = "X " + string.Join(' ', Enumerable.Repeat("111111", 40)) + " Y";
        await Add(name, 49_99, "2026-06-11", Now);
        await Add(name, 49_99, "2026-06-12", Now);

        await Alerts.CheckAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Single(await Notifications());
    }

    [Fact]
    public async Task Budgets_warn_at_80_and_100_percent_once_a_month()
    {
        await Seed();
        var food = await Budget("Lebensmittel", 100m);
        await Add("REWE", 85_00, "2026-06-05", LongAgo, food);

        await Alerts.CheckAsync();
        await Add("REWE", 20_00, "2026-06-10", LongAgo, food);
        await Alerts.CheckAsync();
        await Alerts.CheckAsync();

        Assert.Equal(["Budget überschritten: Lebensmittel", "Budget fast ausgeschöpft: Lebensmittel"],
            (await Notifications()).Select(n => n.Title));
        Assert.Equal("105,00 € von 100,00 € im Juni, 5,00 € darüber.", (await Notifications())[0].Body);
    }

    [Fact]
    public async Task Jumping_straight_past_the_budget_sends_only_the_100_percent_warning()
    {
        await Seed();
        var food = await Budget("Lebensmittel", 100m);
        await Add("REWE", 120_00, "2026-06-05", LongAgo, food);

        await Alerts.CheckAsync();
        await Alerts.CheckAsync();

        Assert.Equal(["Budget überschritten: Lebensmittel"], (await Notifications()).Select(n => n.Title));
    }

    [Fact]
    public async Task A_new_higher_price_of_a_subscription_is_reported()
    {
        await Seed();
        foreach (var d in new[] { "2026-02-05", "2026-03-05", "2026-04-05", "2026-05-05" }) await Add("Netflix", 12_99, d, LongAgo);
        await Add("Netflix", 13_99, "2026-06-05", Now);

        await Alerts.CheckAsync();

        var n = Assert.Single(await Notifications());
        Assert.Equal(("Preiserhöhung", "Netflix kostet jetzt 13,99 € statt 12,99 €.", "/recurring"), (n.Title, n.Body, n.Url));
    }

    [Fact]
    public async Task Switched_off_alerts_stay_quiet()
    {
        await Seed();
        await using (var db = _server.Db())
            foreach (var kind in Enum.GetValues<AlertKind>()) await AlertSettings.SetAsync(db, kind, on: false);
        await Add("Möbelhaus", 600_00, "2026-06-14", Now);

        await Alerts.CheckAsync();

        Assert.Empty(await Notifications());
        await using (var db = _server.Db())
        {
            await AlertSettings.SetAsync(db, AlertKind.Unusual, on: true);
            Assert.Equal([AlertKind.Unusual], await AlertSettings.GetAsync(db));
        }
        var html = WebUtility.HtmlDecode(await _server.CreateClient().GetStringAsync("/settings"));
        Assert.Contains("Warnungen", html);
        Assert.Contains("Doppelte Abbuchungen", html);
    }

    [Fact]
    public async Task Links_from_alerts_open_the_bookings_searched()
    {
        await Seed();
        await Add("REWE", 1_00, "2026-06-10", LongAgo);
        await Add("EDEKA", 2_00, "2026-06-11", LongAgo);

        var html = WebUtility.HtmlDecode(await _server.CreateClient().GetStringAsync("/transactions?q=REWE"));

        Assert.Contains("REWE", html);
        Assert.DoesNotContain("EDEKA", html);
    }

    private async Task Seed()
    {
        await using var db = _server.Db();
        _giro = new Account { IdentificationHash = "g", Currency = "EUR", Name = "Girokonto" };
        _other = new Account { IdentificationHash = "o", Currency = "EUR", Name = "Pocket", Kind = AccountKind.Pocket };
        db.Accounts.AddRange(_giro, _other);
        await db.SaveChangesAsync();
    }

    private async Task<int> Budget(string category, decimal amount)
    {
        var categories = _server.Get<CategoryService>();
        var c = (await categories.GetCategoriesAsync()).Single(x => x.Name == category);
        return (await categories.SaveCategoryAsync(c.Id, c.Name, c.Description, amount)).Id;
    }

    private async Task<int> Add(string? counterparty, long debitMinor, string date, DateTimeOffset imported, int? category = null,
        Account? account = null, string? iban = null)
    {
        await using var db = _server.Db();
        var t = new Transaction
        {
            AccountId = (account ?? _giro).Id, ExternalId = $"ref:{_n++}", Currency = "EUR", AmountMinor = -debitMinor,
            BookingDate = DateOnly.Parse(date), CounterpartyName = counterparty, CounterpartyIban = iban, ImportedAt = imported, UpdatedAt = imported,
            CategoryId = category, CategorySource = category is null ? CategorySource.None : CategorySource.User,
        };
        db.Transactions.Add(t);
        await db.SaveChangesAsync();
        return t.Id;
    }

    private async Task<List<Notification>> Notifications() => await _server.Get<NotificationService>().GetLatestAsync(50);

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();
}

public sealed class AlertWorkerTests
{
    [Fact]
    public async Task Worker_checks_the_alerts_after_a_sync()
    {
        var bank = new FakeBank();
        bank.Transactions["uid-1"] =
        [
            FakeBank.Debit("r1", "30.00", "2026-03-02", "REWE"), FakeBank.Debit("r2", "31.00", "2026-04-02", "REWE"),
            FakeBank.Debit("r3", "29.00", "2026-05-02", "REWE"), FakeBank.Debit("r4", "120.00", "2026-06-12", "REWE"),
        ];
        var settings = new Dictionary<string, string>(BankConnectionTests.Configured) { ["FinanceManager:Sync:Enabled"] = "true" };
        await using var server = new TestServer(services: s => s.Replace(ServiceDescriptor.Singleton<IEnableBankingApi>(bank)), settings: settings);
        var http = server.CreateClient(new() { AllowAutoRedirect = false });

        await server.Get<BankConnectionService>().StartAsync("https://x/bank/callback");
        await http.GetAsync($"/bank/callback?code=c&state={bank.Authorizations[0].State}");

        for (var i = 0; i < 100; i++)
        {
            await using var db = server.Db();
            if (await db.Notifications.AnyAsync(n => n.Title == "Ungewöhnliche Ausgabe")) return;
            await Task.Delay(50);
        }
        Assert.Fail("No alert after the sync");
    }
}
