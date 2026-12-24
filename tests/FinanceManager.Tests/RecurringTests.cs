using System.Net;
using FinanceManager.Web.Data;
using FinanceManager.Web.Services;

namespace FinanceManager.Tests;

public sealed class RecurringTests : IAsyncDisposable
{
    // The test server's clock: 15 June 2026.
    private readonly TestServer _server = new();
    private Account _giro = null!;

    [Fact]
    public async Task Monthly_quarterly_and_yearly_payments_are_found_and_ended_ones_left_out()
    {
        await Seed();
        // Rent, monthly, with a weekend shift.
        foreach (var d in new[] { "2026-01-01", "2026-02-02", "2026-03-02", "2026-04-01", "2026-05-01", "2026-06-01" })
            await Add("Vermieter", -900_00, d);
        // Streaming that got more expensive.
        foreach (var (d, a) in new[] { ("2026-03-05", -12_99L), ("2026-04-05", -12_99L), ("2026-05-05", -13_99L), ("2026-06-05", -13_99L) })
            await Add("Netflix", a, d);
        // Insurance once a year.
        foreach (var d in new[] { "2023-07-01", "2024-07-01", "2025-07-01" }) await Add("Haftpflicht AG", -60_00, d);
        // Ended in February: overdue for months.
        foreach (var d in new[] { "2025-11-10", "2025-12-10", "2026-01-10", "2026-02-10" }) await Add("Fitnessstudio", -30_00, d);
        // Irregular purchases.
        foreach (var d in new[] { "2026-05-01", "2026-05-03", "2026-05-20", "2026-06-11" }) await Add("REWE", -40_00, d);

        var found = await _server.Get<RecurringPayments>().FindAsync();

        Assert.Equal(["Vermieter", "Netflix", "Haftpflicht AG"], found.Select(p => p.Label));
        Assert.Equal((Interval.Yearly, new DateOnly(2026, 7, 1)), (found[2].Interval, found[2].NextDate));
        var rent = found[0];
        Assert.Equal((Interval.Monthly, 900m, new DateOnly(2026, 7, 1), 10800m), (rent.Interval, rent.LastAmount, rent.NextDate, rent.YearlyCost));
        Assert.True(found[1].Increased);
        Assert.Equal((13.99m, 12.99m), (found[1].LastAmount, found[1].PreviousAmount));
    }

    [Fact]
    public void Yearly_payment_is_found_within_its_interval_and_two_contracts_are_kept_apart()
    {
        var today = new DateOnly(2026, 6, 15);
        var bookings = new List<Transaction>();
        foreach (var d in new[] { "2023-07-01", "2024-07-01", "2025-07-01" }) bookings.Add(T("Haftpflicht AG", -60_00, d));
        foreach (var d in new[] { "2024-09-01", "2025-09-01" }) bookings.Add(T("ADAC", -94_00, d));
        // Two payments a month apart are not enough for a monthly one.
        foreach (var d in new[] { "2026-05-20", "2026-06-20" }) bookings.Add(T("Einmalig", -10_00, d));
        foreach (var d in new[] { "2026-01-15", "2026-04-15", "2026-07-15" }) bookings.Add(T("Allianz", -100_00, d));
        foreach (var d in new[] { "2026-02-01", "2026-03-01", "2026-04-01", "2026-05-01", "2026-06-01" }) bookings.Add(T("Allianz", -20_00, d));

        var found = RecurringPayments.Find(bookings, today);

        Assert.Contains(found, p => p.Label == "Haftpflicht AG" && p.Interval == Interval.Yearly && p.MonthlyCost == 5m);
        Assert.Contains(found, p => p.Label == "ADAC" && p.Interval == Interval.Yearly && p.NextDate == new DateOnly(2026, 9, 1));
        Assert.DoesNotContain(found, p => p.Label == "Einmalig");

        // A month-end debit around February: 28-day gaps, but monthly; still found after a 34-day gap.
        var monthEnd = new[] { "2026-01-30", "2026-02-27", "2026-03-27" }.Select(d => T("Strom", -80_00, d)).ToList();
        Assert.Equal(Interval.Monthly, RecurringPayments.Find(monthEnd, new DateOnly(2026, 4, 10)).Single().Interval);
        monthEnd.Add(T("Strom", -80_00, "2026-04-30"));
        Assert.Equal(Interval.Monthly, RecurringPayments.Find(monthEnd, new DateOnly(2026, 5, 10)).Single().Interval);

        // A prepaid tariff every 28 days: 13 payments a year.
        var prepaid = RecurringPayments.Find(new[] { "2026-03-02", "2026-03-30", "2026-04-27", "2026-05-25", "2026-06-22" }
            .Take(4).Select(d => T("Prepaid", -10_00, d)), today).Single();
        Assert.Equal((Interval.FourWeekly, 130m, new DateOnly(2026, 6, 22)), (prepaid.Interval, prepaid.YearlyCost, prepaid.NextDate));
        Assert.Contains(found, p => p.Label == "Allianz" && p.Interval == Interval.Quarterly && p.LastAmount == 100m);
        Assert.Contains(found, p => p.Label == "Allianz" && p.Interval == Interval.Monthly && p.LastAmount == 20m);
    }

    [Fact]
    public void Equal_amounts_by_chance_at_a_shop_are_no_fixed_costs()
    {
        var today = new DateOnly(2026, 6, 15);
        var bookings = new List<Transaction>();
        // Irregular purchases of all different amounts, except two of 3,50 € a year apart.
        bookings.Add(T("Bäcker", -3_50, "2025-05-10"));
        var day = new DateOnly(2025, 5, 13);
        for (var i = 0; i < 24; i++)
        {
            var cents = 290 + i * 37 % 130; // all different, around 3,50 €
            bookings.Add(T("Bäcker", -(cents == 350 ? 351 : cents), day.ToString("yyyy-MM-dd")));
            day = day.AddDays(5 + i % 7 * 3);
        }
        bookings.Add(T("Bäcker", -3_50, "2026-05-20"));

        Assert.DoesNotContain(RecurringPayments.Find(bookings, today), p => p.Label == "Bäcker");
    }

    [Fact]
    public void Price_increase_only_for_a_recent_change_from_a_stable_price()
    {
        var today = new DateOnly(2026, 6, 15);
        var bookings = new List<Transaction>();
        // Changed a year ago: no longer news.
        foreach (var (d, a) in new[] { ("2025-04-03", -9_99L), ("2025-05-03", -9_99L), ("2025-06-03", -10_99L), ("2025-07-03", -10_99L),
            ("2025-08-03", -10_99L), ("2025-09-03", -10_99L), ("2025-10-03", -10_99L), ("2025-11-03", -10_99L), ("2025-12-03", -10_99L),
            ("2026-01-03", -10_99L), ("2026-02-03", -10_99L), ("2026-03-03", -10_99L), ("2026-04-03", -10_99L), ("2026-05-03", -10_99L),
            ("2026-06-03", -10_99L) })
            bookings.Add(T("Spotify", a, d));
        // A phone bill that varies every month.
        foreach (var (d, a) in new[] { ("2026-02-10", -19_80L), ("2026-03-10", -21_30L), ("2026-04-10", -18_90L), ("2026-05-10", -20_10L), ("2026-06-10", -21_00L) })
            bookings.Add(T("Telekom", a, d));
        // Two contracts at one insurer, close in amount, on different days.
        foreach (var d in new[] { "2026-02-01", "2026-03-01", "2026-04-01", "2026-05-01", "2026-06-01" }) bookings.Add(T("Versicherung", -20_00, d));
        foreach (var d in new[] { "2026-02-15", "2026-03-15", "2026-04-15", "2026-05-15", "2026-06-15" }) bookings.Add(T("Versicherung", -22_00, d));

        var found = RecurringPayments.Find(bookings, today);

        Assert.False(found.Single(p => p.Label == "Spotify").Increased);
        Assert.False(found.Single(p => p.Label == "Telekom").Increased);
        Assert.Equal([20m, 22m], found.Where(p => p.Label == "Versicherung").Select(p => p.LastAmount).Order());
    }

    [Fact]
    public async Task Page_lists_them_with_the_monthly_sum()
    {
        await Seed();
        foreach (var d in new[] { "2026-03-05", "2026-04-05", "2026-05-05", "2026-06-05" }) await Add("Spotify", -10_99, d);

        var html = WebUtility.HtmlDecode(await _server.CreateClient().GetStringAsync("/recurring"));

        Assert.Contains("Fixkosten & Abos", html);
        Assert.Contains("Spotify", html);
        Assert.Contains("monatlich", html);
        Assert.Contains("10,99 €", html);
    }

    [Fact]
    public async Task Each_has_a_page_with_its_own_bookings_only()
    {
        await Seed();
        foreach (var (d, a) in new[] { ("2026-03-05", -12_99L), ("2026-04-05", -12_99L), ("2026-05-05", -13_99L), ("2026-06-05", -13_99L) })
            await Add("Netflix", a, d);
        // Another contract at the same counterparty, and somebody else.
        foreach (var d in new[] { "2026-04-20", "2026-05-20" }) await Add("Netflix", -50_00, d);
        await Add("REWE", -40_00, "2026-06-01");
        var finder = _server.Get<RecurringPayments>();
        var link = Assert.Single(await finder.FindAsync()).LinkId!.Value;

        var detail = (await finder.GetAsync(link))!;

        Assert.Equal([-13.99m, -13.99m, -12.99m, -12.99m], detail.Bookings.Select(t => t.Amount));
        Assert.Equal((53.96m, 0, null), (detail.Paid, detail.Earlier, detail.CounterpartyId));
        Assert.Contains($"href=\"recurring/{link}\"", await Page("/recurring"));
        var html = await Page($"/recurring/{link}");
        Assert.Contains("Netflix", html);
        Assert.Contains("53,96 €", html);
        Assert.Contains("vorher 12,99 €", html);
        Assert.Contains("5. Juli 2026", html);
        Assert.DoesNotContain("-50,00 €", html);
        Assert.DoesNotContain("REWE", html);

        // The link still leads there after the next payment.
        _server.Time.Advance(TimeSpan.FromDays(21));
        await Add("Netflix", -13_99, "2026-07-05");
        Assert.Equal(5, (await finder.GetAsync(link))!.Bookings.Count);
    }

    [Fact]
    public async Task Its_page_leaves_out_bookings_before_the_start_date_and_says_so()
    {
        await Seed();
        foreach (var d in new[] { "2026-03-05", "2026-04-05", "2026-05-05", "2026-06-05" }) await Add("Spotify", -10_99, d);
        var finder = _server.Get<RecurringPayments>();
        var link = Assert.Single(await finder.FindAsync()).LinkId!.Value;

        await _server.Get<StartDateService>().SetAsync(new DateOnly(2026, 5, 1));
        var detail = (await finder.GetAsync(link))!;
        Assert.Equal((2, 2, 21.98m), (detail.Bookings.Count, detail.Earlier, detail.Paid));
        Assert.Contains("2 frühere Buchungen", await Page($"/recurring/{link}"));

        await _server.Get<StartDateService>().SetAsync(new DateOnly(2026, 6, 10));
        Assert.Empty((await finder.GetAsync(link))!.Bookings);
        Assert.Contains("4 frühere Buchungen", await Page($"/recurring/{link}"));
    }

    [Fact]
    public async Task Bookings_of_another_merchant_behind_the_same_service_are_left_out_and_the_counterparty_is_linked()
    {
        await Seed();
        foreach (var d in new[] { "2026-03-05", "2026-04-05", "2026-05-05", "2026-06-05" }) await Add("PayPal Europe", -10_00, d);
        await Add("PayPal Europe", -11_00, "2026-06-07");
        int spotify;
        await using (var db = _server.Db())
        {
            var (a, b) = (new Counterparty { Name = "Spotify" }, new Counterparty { Name = "Steam" });
            db.Counterparties.AddRange(a, b);
            foreach (var t in db.Transactions) t.Counterparty = t.BookingDate.Day == 7 ? b : a;
            await db.SaveChangesAsync();
            spotify = a.Id;
        }
        var finder = _server.Get<RecurringPayments>();
        var link = Assert.Single(await finder.FindAsync()).LinkId!.Value;

        var detail = (await finder.GetAsync(link))!;

        var p = detail.Payment;
        Assert.Equal((10m, new DateOnly(2026, 6, 5), new DateOnly(2026, 7, 5), 4), (p.LastAmount, p.LastDate, p.NextDate, p.Count));
        Assert.Equal(detail.Bookings[0].Id, link);
        Assert.Equal((4, 0, spotify), (detail.Bookings.Count, detail.Earlier, detail.CounterpartyId));
        Assert.Contains($"href=\"counterparties/{spotify}\"", await Page($"/recurring/{link}"));
        Assert.Contains($"href=\"recurring/{link}\"", await Page($"/counterparties/{spotify}"));
    }

    [Fact]
    public void A_subscription_that_took_the_place_of_another_behind_the_same_service_is_found()
    {
        var bookings = new List<Transaction>();
        foreach (var d in new[] { "2025-11-05", "2025-12-05", "2026-01-05", "2026-02-05", "2026-03-05" }) bookings.Add(Of("Spotify", -10_00, d));
        foreach (var d in new[] { "2026-04-05", "2026-05-05", "2026-06-05" }) bookings.Add(Of("Deezer", -11_00, d));

        var found = Assert.Single(RecurringPayments.Find(bookings, new DateOnly(2026, 6, 15)));

        Assert.Equal(("Deezer", 11m, 3), (found.Label, found.LastAmount, found.Count));
    }

    [Fact]
    public void Without_the_other_merchants_bookings_it_has_to_be_recurring_by_itself()
    {
        // Two payments are too few for a monthly one, the third is somebody else's.
        Assert.Empty(RecurringPayments.Find(
            [Of("Spotify", -10_00, "2026-03-05"), Of("Spotify", -10_00, "2026-04-05"), Of("Steam", -10_50, "2026-05-05")], new DateOnly(2026, 5, 10)));
        // Only together they look monthly.
        Assert.Empty(RecurringPayments.Find(
            [Of("Spotify", -10_00, "2026-01-05"), Of("Steam", -10_50, "2026-02-05"), Of("Spotify", -10_00, "2026-03-05"),
                Of("Steam", -10_70, "2026-04-05"), Of("Spotify", -10_00, "2026-05-05")], new DateOnly(2026, 5, 10)));
    }

    [Fact]
    public void Purchases_at_other_merchants_between_the_payments_do_not_hide_it()
    {
        var today = new DateOnly(2026, 6, 15);
        var bookings = new[] { "2026-03-05", "2026-04-05", "2026-05-05", "2026-06-05" }.Select(d => Of("Spotify", -10_00, d)).ToList();
        bookings.AddRange([Of("Steam", -10_50, "2026-04-20"), Of("Steam", -10_70, "2026-05-20")]);
        // Not recognised, as before the start date: belongs to the one of the closest amount.
        bookings.Add(T("PayPal Europe", -10_00, "2026-02-05"));

        var spotify = Assert.Single(RecurringPayments.Find(bookings, today));
        Assert.Equal(("Spotify", Interval.Monthly, 10m, 5), (spotify.Label, spotify.Interval, spotify.LastAmount, spotify.Count));

        // Two subscriptions of similar amounts are both found.
        bookings.AddRange([Of("Deezer", -11_00, "2026-04-12"), Of("Deezer", -11_00, "2026-05-12"), Of("Deezer", -11_00, "2026-06-12")]);
        Assert.Equal(["Deezer", "Spotify"], RecurringPayments.Find(bookings, today).Select(p => p.Label));
    }

    [Fact]
    public void Amounts_at_other_merchants_that_lead_away_from_its_own_do_not_break_it_up()
    {
        // 10, 12, 15: each close to the one before, the last no longer to the first.
        var bookings = new[] { "2026-01-05", "2026-02-05", "2026-03-05" }.Select(d => Of("Spotify", -10_00, d)).ToList();
        bookings.AddRange([Of("Steam", -12_00, "2026-01-10"), Of("Steam", -15_00, "2026-01-20")]);
        // Not recognised, as before the start date: one of its own, one closer to the other, one like neither.
        bookings.AddRange([T("PayPal Europe", -10_00, "2025-12-05"), T("PayPal Europe", -12_10, "2025-12-20"), T("PayPal Europe", -80_00, "2025-12-21")]);

        var spotify = Assert.Single(RecurringPayments.Find(bookings, new DateOnly(2026, 3, 15)));

        Assert.Equal(("Spotify", 10m, 4, new DateOnly(2026, 4, 4)), (spotify.Label, spotify.LastAmount, spotify.Count, spotify.NextDate));
    }

    private static Transaction Of(string merchant, long minor, string date)
    {
        var t = T("PayPal Europe", minor, date);
        t.Counterparty = new Counterparty { Name = merchant };
        return t;
    }

    [Fact]
    public async Task A_page_of_none_says_so()
    {
        await Seed();
        await Add("REWE", -40_00, "2026-06-01");

        Assert.Null(await _server.Get<RecurringPayments>().GetAsync(1));
        Assert.Contains("nicht (mehr) als regelmäßig erkannt", await Page("/recurring/1"));
        Assert.Contains("nicht (mehr) als regelmäßig erkannt", await Page("/recurring/9999"));
    }

    private async Task<string> Page(string path) => WebUtility.HtmlDecode(await _server.CreateClient().GetStringAsync(path));

    private static Transaction T(string counterparty, long minor, string date) => new()
    {
        ExternalId = date, Currency = "EUR", AmountMinor = minor, BookingDate = DateOnly.Parse(date), CounterpartyName = counterparty,
    };

    private async Task Seed()
    {
        await using var db = _server.Db();
        _giro = new Account { IdentificationHash = "g", Currency = "EUR", Name = "Girokonto" };
        db.Accounts.Add(_giro);
        await db.SaveChangesAsync();
    }

    private int _n;

    private async Task Add(string counterparty, long minor, string date)
    {
        await using var db = _server.Db();
        var t = T(counterparty, minor, date);
        t.AccountId = _giro.Id;
        t.ExternalId = $"ref:{_n++}";
        db.Transactions.Add(t);
        await db.SaveChangesAsync();
    }

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();
}
