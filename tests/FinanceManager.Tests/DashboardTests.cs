using System.Net;
using FinanceManager.Web.Components.Charts;
using FinanceManager.Web.Data;
using FinanceManager.Web.Services;

namespace FinanceManager.Tests;

public sealed class DashboardTests : IAsyncDisposable
{
    // The test server's clock: 15 June 2026.
    private readonly TestServer _server = new();
    private Account _giro = null!, _savings = null!;
    private int _n;

    private DashboardQueries Queries => _server.Get<DashboardQueries>();

    [Fact]
    public async Task Months_and_categories_leave_transfers_out_and_subtract_refunds()
    {
        await Seed();
        var food = await Category("Lebensmittel");
        var shopping = await Category("Shopping");
        await Add(_giro, 2500_00, "2026-06-01", null);
        await Add(_giro, -80_00, "2026-06-03", food);
        await Add(_giro, -20_00, "2026-06-10", food);
        await Add(_giro, -50_00, "2026-06-05", shopping);
        await Add(_giro, 50_00, "2026-06-12", shopping); // returned
        await Add(_giro, -12_00, "2026-06-12", null);
        await Add(_giro, -300_00, "2026-06-13", null, transferTo: _savings);
        await Add(_savings, 300_00, "2026-06-13", null, transferTo: _giro);
        // Three months before, for the average.
        await Add(_giro, -60_00, "2026-03-10", food);
        await Add(_giro, -90_00, "2026-05-10", food);
        await Add(_giro, 2400_00, "2026-05-01", null);

        var d = await Queries.GetAsync(new DateOnly(2026, 6, 20));

        Assert.Equal(new DateOnly(2026, 6, 1), d.Month);
        Assert.Equal((2550m, -162m, 2388m), (d.Current.Income, d.Current.Expenses, d.Current.Net));
        Assert.Equal((2400m, -90m), (d.Previous.Income, d.Previous.Expenses));
        Assert.Equal(12, d.Months.Count);
        Assert.Equal((new DateOnly(2025, 7, 1), new DateOnly(2026, 6, 1)), (d.Months[0].Month, d.Months[^1].Month));
        Assert.Equal([("Lebensmittel", 100m, 50m), ("Ohne Kategorie", 12m, 0m)], d.Spending.Select(s => (s.Name, s.Amount, s.Average)));
    }

    [Fact]
    public async Task Balance_history_is_worked_back_from_todays_balance()
    {
        await Seed(giroBalance: 1000_00);
        await Add(_giro, 500_00, "2026-06-01", null);
        await Add(_giro, -100_00, "2026-06-10", null);
        await Add(_giro, -5_00, "2026-06-14", null, pending: true); // pending: not taken back

        var d = await Queries.GetAsync(new DateOnly(2026, 6, 1));

        Assert.Equal((1000m + 200m, 2), (d.Total, d.AccountsInTotal)); // giro and savings
        var byDate = d.Balance.ToDictionary(p => p.Date, p => p.Balance);
        Assert.Equal(1200m, byDate[new DateOnly(2026, 6, 15)]);
        Assert.Equal(1200m, byDate[new DateOnly(2026, 6, 10)]);
        Assert.Equal(1300m, byDate[new DateOnly(2026, 6, 9)]);
        Assert.Equal(800m, byDate[new DateOnly(2026, 5, 31)]);
        // Nothing before the day before the first booking.
        Assert.Equal(new DateOnly(2026, 5, 31), d.Balance[0].Date);
    }

    [Fact]
    public async Task Choosing_a_month_within_the_window_does_not_shift_the_charts()
    {
        await Seed(giroBalance: 1000_00);
        await Add(_giro, -100_00, "2026-04-10", null);
        await Add(_giro, -100_00, "2026-05-20", null);

        var april = await Queries.GetAsync(new DateOnly(2026, 4, 1));

        // Still the 12 months up to now (June), with April's figures in the tiles.
        Assert.Equal((new DateOnly(2025, 7, 1), new DateOnly(2026, 6, 1)), (april.Months[0].Month, april.Months[^1].Month));
        Assert.Equal((new DateOnly(2026, 4, 1), -100m), (april.Current.Month, april.Current.Expenses));
        Assert.Equal(new DateOnly(2026, 6, 15), april.Balance[^1].Date);
        Assert.Equal(1300m, april.Balance.Single(p => p.Date == new DateOnly(2026, 4, 30)).Balance); // 1.200 today, May's 100 before
    }

    [Fact]
    public async Task A_month_further_back_moves_the_window_to_end_there()
    {
        await Seed(giroBalance: 1000_00);
        await Add(_giro, -100_00, "2025-03-10", null);

        var march = await Queries.GetAsync(new DateOnly(2025, 3, 1));

        Assert.Equal((new DateOnly(2024, 4, 1), new DateOnly(2025, 3, 1)), (march.Months[0].Month, march.Months[^1].Month));
        Assert.Equal(new DateOnly(2025, 3, 31), march.Balance[^1].Date);
    }

    [Fact]
    public async Task The_average_covers_only_months_with_history()
    {
        await Seed();
        var food = await Category("Lebensmittel");
        await Add(_giro, -90_00, "2026-05-10", food);
        await Add(_giro, -40_00, "2026-06-10", food);

        var june = await Queries.GetAsync(new DateOnly(2026, 6, 1));
        var may = await Queries.GetAsync(new DateOnly(2026, 5, 1));

        Assert.Equal(90m, june.Spending.Single().Average); // May alone, not divided by three
        Assert.Null(may.Spending.Single().Average); // nothing before May
    }

    [Fact]
    public async Task Budgets_are_shown_also_without_spending()
    {
        await Seed();
        var food = await Category("Lebensmittel", budget: 300m);
        await Category("Freizeit & Reisen", budget: 100m);
        await Add(_giro, -320_00, "2026-06-05", food);

        var d = await Queries.GetAsync(new DateOnly(2026, 6, 1));

        Assert.Equal([("Lebensmittel", 320m, 300m), ("Freizeit & Reisen", 0m, 100m)],
            d.Budgets.Select(b => (b.Name, b.Amount, b.Budget!.Value)));
    }

    [Fact]
    public async Task Budget_is_validated_and_stored_in_cents()
    {
        var categories = _server.Get<CategoryService>();
        await Assert.ThrowsAsync<ArgumentException>(() => categories.SaveCategoryAsync(null, "X", null, -5m));
        // Would be stored as 0 cents.
        await Assert.ThrowsAsync<ArgumentException>(() => categories.SaveCategoryAsync(null, "X", null, 0.004m));
        await Assert.ThrowsAsync<ArgumentException>(() => categories.SaveCategoryAsync(null, "X", null, 10_000_000m));
        var saved = await categories.SaveCategoryAsync(null, "Hobby", null, 49.99m);
        Assert.Equal((4999L, 49.99m), (saved.BudgetMinor!.Value, saved.Budget!.Value));
        var cleared = await categories.SaveCategoryAsync(saved.Id, "Hobby", null, null);
        Assert.Null(cleared.BudgetMinor);
    }

    [Fact]
    public async Task Dashboard_page_shows_tiles_charts_and_tables()
    {
        await Seed(giroBalance: 1000_00);
        var food = await Category("Lebensmittel", budget: 100m);
        await Add(_giro, 2500_00, "2026-06-01", null);
        await Add(_giro, -120_00, "2026-06-03", food);
        await Add(_giro, -40_00, "2026-05-03", food);

        var html = WebUtility.HtmlDecode(await _server.CreateClient().GetStringAsync("/"));

        Assert.Contains("Juni 2026", html);
        Assert.Contains("Gesamt heute", html);
        Assert.Contains("1.200,00 €", html);
        Assert.Contains("+2.380,00 €", html); // Saldo
        Assert.Contains("↑ 80,00 € ggü. Mai", html); // expenses up
        Assert.Contains("Kontostand", html);
        Assert.Contains("Ausgaben nach Kategorie", html);
        Assert.Contains("Überschritten um 20,00 €", html);
        Assert.Contains("Einnahmen und Ausgaben", html);
        Assert.Contains("Als Tabelle", html);
        Assert.Contains("data-tip=", html);
    }

    [Theory]
    [InlineData(0, 2380, "0,1000,2000,3000")]
    [InlineData(812, 1307, "800,1000,1200,1400")]
    [InlineData(-50, 50, "-50,-25,0,25,50")]
    [InlineData(1200, 1200, "1200,1201")] // flat: whole euros, no repeated labels
    public void Axis_ticks_are_round_and_cover_the_range(int min, int max, string expected) =>
        Assert.Equal(expected, string.Join(",", ChartMath.Ticks(min, max).Select(t => t.ToString("0"))));

    private async Task Seed(long giroBalance = 0)
    {
        await using var db = _server.Db();
        _giro = new Account { IdentificationHash = "g", Currency = "EUR", Name = "Girokonto", BalanceMinor = giroBalance == 0 ? null : giroBalance };
        _savings = new Account { IdentificationHash = "s", Currency = "EUR", Name = "Tagesgeld", Kind = AccountKind.Savings, BalanceMinor = giroBalance == 0 ? null : 200_00 };
        db.Accounts.AddRange(_giro, _savings);
        await db.SaveChangesAsync();
    }

    private async Task<int> Category(string name, decimal? budget = null)
    {
        var categories = _server.Get<CategoryService>();
        var existing = (await categories.GetCategoriesAsync()).Single(c => c.Name == name);
        return (await categories.SaveCategoryAsync(existing.Id, name, existing.Description, budget)).Id;
    }

    private async Task Add(Account account, long minor, string date, int? category, Account? transferTo = null, bool pending = false)
    {
        await using var db = _server.Db();
        db.Transactions.Add(new Transaction
        {
            AccountId = account.Id, ExternalId = $"ref:{_n++}", Currency = "EUR", AmountMinor = minor, BookingDate = DateOnly.Parse(date),
            CategoryId = category, CategorySource = category is null ? CategorySource.None : CategorySource.User,
            TransferAccountId = transferTo?.Id, Status = pending ? TransactionStatus.Pending : TransactionStatus.Booked,
        });
        await db.SaveChangesAsync();
    }

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();
}
