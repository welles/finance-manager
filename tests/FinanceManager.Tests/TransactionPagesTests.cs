using FinanceManager.Web.Data;
using FinanceManager.Web.Services;

namespace FinanceManager.Tests;

public sealed class TransactionPagesTests : IAsyncDisposable
{
    private readonly TestServer _server = new();
    private readonly HttpClient _http;

    public TransactionPagesTests() => _http = _server.CreateClient();

    [Fact]
    public async Task Overview_without_account_offers_to_connect()
    {
        var html = System.Net.WebUtility.HtmlDecode(await _http.GetStringAsync("/"));
        Assert.Contains("Noch kein Konto verbunden", html);
    }

    [Fact]
    public async Task Overview_shows_balance_month_and_latest_transactions()
    {
        await Seed(
            ("REWE", "Einkauf", -45_67, "2026-06-14"),
            ("Arbeitgeber GmbH", "Gehalt Juni", 2500_00, "2026-06-01"),
            ("Vermieter", "Miete Mai", -900_00, "2026-05-30"));

        var html = System.Net.WebUtility.HtmlDecode(await _http.GetStringAsync("/"));

        Assert.Contains("1.234,56 €", html);
        Assert.Contains("DE89 3704 0044 0532 0130 00", html);
        Assert.Contains("Juni", html);
        Assert.Contains("+2.454,33 €", html); // June only: 2500.00 - 45.67
        Assert.Matches("fm-tile-label\">Ausgaben</div>\\s*<div class=\"fm-tile-value\">45,67 €</div>", html);
        Assert.Contains("REWE", html);
        Assert.Contains("-45,67 €", html);
        Assert.Contains("Gestern", html);
    }

    [Fact]
    public async Task Transactions_page_lists_newest_first()
    {
        await Seed(("Alt", null, -1_00, "2026-01-02"), ("Neu", null, -2_00, "2026-06-12"));
        var html = System.Net.WebUtility.HtmlDecode(await _http.GetStringAsync("/transactions"));
        Assert.True(html.IndexOf("Neu", StringComparison.Ordinal) < html.IndexOf("Alt", StringComparison.Ordinal));
        Assert.Contains("Freitag, 12. Juni", html);
    }

    [Fact]
    public async Task Search_matches_counterparty_and_purpose()
    {
        await Seed(("REWE Markt", "Einkauf", -1_00, "2026-06-10"), ("Stadtwerke", "Abschlag Strom", -2_00, "2026-06-11"),
            ("100% Bank", "x_y", -3_00, "2026-06-12"), ("Ärztekammer", "Beitrag Überweisung", -4_00, "2026-06-09"));
        var queries = _server.Get<TransactionQueries>();

        Assert.Equal(["REWE Markt"], (await queries.SearchAsync("rewe", 0, 10)).Select(t => t.CounterpartyName));
        Assert.Equal(["Stadtwerke"], (await queries.SearchAsync("strom", 0, 10)).Select(t => t.CounterpartyName));
        Assert.Equal(["100% Bank"], (await queries.SearchAsync("0%", 0, 10)).Select(t => t.CounterpartyName));
        Assert.Equal(["100% Bank"], (await queries.SearchAsync("x_", 0, 10)).Select(t => t.CounterpartyName));
        Assert.Equal(["Ärztekammer"], (await queries.SearchAsync("ärzte", 0, 10)).Select(t => t.CounterpartyName));
        Assert.Equal(["Ärztekammer"], (await queries.SearchAsync("BEITRAG ÜBER", 0, 10)).Select(t => t.CounterpartyName));
        Assert.Equal(4, (await queries.SearchAsync(" ", 0, 10)).Count);
        Assert.Equal(["Stadtwerke"], (await queries.SearchAsync(null, 1, 1)).Select(t => t.CounterpartyName));
    }

    private async Task Seed(params (string Counterparty, string? Purpose, long Minor, string Date)[] transactions)
    {
        await using var db = _server.Db();
        var account = new Account
        {
            IdentificationHash = "h", Currency = "EUR", Name = "Girokonto", Iban = "DE89370400440532013000", BalanceMinor = 1234_56,
        };
        db.Accounts.Add(account);
        var n = 0;
        foreach (var (counterparty, purpose, minor, date) in transactions)
            db.Transactions.Add(new Transaction
            {
                Account = account, ExternalId = $"ref:{n++}", Currency = "EUR", AmountMinor = minor, BookingDate = DateOnly.Parse(date),
                CounterpartyName = counterparty, RemittanceInformation = purpose,
            });
        await db.SaveChangesAsync();
    }

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();
}
