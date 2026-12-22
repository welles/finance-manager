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
    public async Task Bookings_are_marked_as_income_expense_or_transfer_with_the_purpose_before_the_account()
    {
        await Seed(("Arbeitgeber GmbH", "Gehalt", 2500_00, "2026-06-01"), ("REWE", "Einkauf", -10_00, "2026-06-02"),
            ("Ich", "Sparen", -300_00, "2026-06-03"));
        await using (var db = _server.Db())
        {
            var savings = new Account { IdentificationHash = "s", Currency = "EUR", Name = "Tagesgeld", Kind = AccountKind.Savings };
            db.Accounts.Add(savings);
            db.Transactions.Single(t => t.CounterpartyName == "Ich").TransferAccount = savings;
            await db.SaveChangesAsync();
        }

        var html = System.Net.WebUtility.HtmlDecode(await _http.GetStringAsync("/transactions"));

        // Newest first: each mark stands in front of its booking.
        var parts = html.Split("class=\"fm-direction ")[1..];
        Assert.Equal(3, parts.Length);
        foreach (var (part, mark, label, text) in new[]
                 {
                     (parts[0], "fm-direction-transfer", "Umbuchung", "Sparen · Girokonto"),
                     (parts[1], "fm-direction-out", "Ausgabe", "Einkauf · Girokonto"),
                     (parts[2], "fm-direction-in", "Einnahme", "Gehalt · Girokonto"),
                 })
        {
            Assert.StartsWith(mark + "\"", part);
            Assert.Contains($"aria-label=\"{label}\"", part);
            Assert.Contains(text, part);
        }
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
