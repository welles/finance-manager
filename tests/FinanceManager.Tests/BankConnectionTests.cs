using System.Net;
using FinanceManager.Web.Banking;
using FinanceManager.Web.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FinanceManager.Tests;

public sealed class BankConnectionTests : IAsyncDisposable
{
    private readonly FakeBank _bank = new();
    private readonly TestServer _server;
    private readonly HttpClient _http;

    public BankConnectionTests()
    {
        _server = new TestServer(services: s => s.Replace(ServiceDescriptor.Singleton<IEnableBankingApi>(_bank)), settings: Configured);
        _http = _server.CreateClient(new() { AllowAutoRedirect = false });
    }

    internal static readonly Dictionary<string, string> Configured = new()
    {
        ["EnableBanking:ApplicationId"] = "app-id",
        ["EnableBanking:PrivateKey"] = "not used by the fake",
    };

    private BankConnectionService Service => _server.Get<BankConnectionService>();

    [Fact]
    public async Task Start_asks_c24_for_the_longest_consent_it_allows()
    {
        var url = await Service.StartAsync("https://finance.example/bank/callback");

        var auth = Assert.Single(_bank.Authorizations);
        Assert.Equal(new AspspRef("C24 Bank", "DE"), auth.Aspsp);
        Assert.Equal("https://finance.example/bank/callback", auth.RedirectUrl);
        Assert.Equal(_server.Time.GetUtcNow().AddSeconds(15552000).AddMinutes(-1), auth.Access.ValidUntil);
        Assert.Equal("https://bank.example/login?state=" + auth.State, url);

        await using var db = _server.Db();
        var pending = await db.Connections.SingleAsync();
        Assert.Equal((ConnectionStatus.Pending, auth.State, "C24 Bank"), (pending.Status, pending.State, pending.AspspName));
    }

    [Fact]
    public async Task Start_fails_when_c24_is_not_offered()
    {
        _bank.Aspsps.RemoveAll(a => a.Name.Contains("C24"));
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => Service.StartAsync("https://x/bank/callback"));
        Assert.Contains("C24", e.Message);
    }

    [Fact]
    public async Task Callback_activates_the_connection_and_stores_the_accounts()
    {
        await Service.StartAsync("https://x/bank/callback");
        var state = _bank.Authorizations[0].State;

        var response = await _http.GetAsync($"/bank/callback?code=c1&state={state}");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/settings?bank=connected", response.Headers.Location?.ToString());
        await using var db = _server.Db();
        var connection = await db.Connections.Include(c => c.Accounts).SingleAsync();
        Assert.Equal(ConnectionStatus.Active, connection.Status);
        Assert.Equal("session-1", connection.SessionId);
        Assert.Equal(_bank.SessionValidUntil, connection.ValidUntil);
        var account = Assert.Single(connection.Accounts);
        Assert.Equal(("uid-1", "hash-1", "DE89370400440532013000", "Girokonto"), (account.Uid, account.IdentificationHash, account.Iban, account.Name));
    }

    [Fact]
    public async Task Callback_with_unknown_state_changes_nothing()
    {
        await Service.StartAsync("https://x/bank/callback");
        var response = await _http.GetAsync("/bank/callback?code=c1&state=forged");

        Assert.StartsWith("/settings?bank=error", response.Headers.Location?.ToString());
        await using var db = _server.Db();
        Assert.Equal(ConnectionStatus.Pending, (await db.Connections.SingleAsync()).Status);
        Assert.Empty(await db.Accounts.ToListAsync());
    }

    [Fact]
    public async Task Callback_cannot_be_replayed()
    {
        await Service.StartAsync("https://x/bank/callback");
        var state = _bank.Authorizations[0].State;
        await _http.GetAsync($"/bank/callback?code=c1&state={state}");
        var again = await _http.GetAsync($"/bank/callback?code=c1&state={state}");
        Assert.StartsWith("/settings?bank=error", again.Headers.Location?.ToString());
    }

    [Theory]
    [InlineData("error=access_denied&error_description=Cancelled%20by%20user", "Cancelled by user")]
    [InlineData("code=bad", "bad code")]
    [InlineData("code=timeout", "nicht erreichbar")]
    [InlineData("code=unreachable", "nicht erreichbar")]
    public async Task Failed_authorization_is_reported(string query, string message)
    {
        await Service.StartAsync("https://x/bank/callback");
        var state = _bank.Authorizations[0].State;
        var response = await _http.GetAsync($"/bank/callback?{query}&state={state}");

        Assert.StartsWith("/settings?bank=error", response.Headers.Location?.ToString());
        Assert.Contains(Uri.EscapeDataString(message), response.Headers.Location?.ToString());
        await using var db = _server.Db();
        Assert.Equal(ConnectionStatus.Failed, (await db.Connections.SingleAsync()).Status);
    }

    [Fact]
    public async Task Renewing_keeps_the_account_and_closes_the_old_session()
    {
        await Connect();
        _bank.SessionAccounts = [_bank.SessionAccounts[0] with { Uid = "uid-2" }];
        await Connect();

        await using var db = _server.Db();
        var connections = await db.Connections.OrderBy(c => c.Id).ToListAsync();
        Assert.Equal([ConnectionStatus.Revoked, ConnectionStatus.Active], connections.Select(c => c.Status));
        var account = await db.Accounts.SingleAsync();
        Assert.Equal(("uid-2", connections[1].Id), (account.Uid, account.ConnectionId));
        Assert.Equal(["session-1"], _bank.DeletedSessions);
    }

    [Fact]
    public async Task Disconnect_closes_the_session_but_keeps_the_data()
    {
        await Connect();
        await Service.DisconnectAsync();

        await using var db = _server.Db();
        Assert.Equal(ConnectionStatus.Revoked, (await db.Connections.SingleAsync()).Status);
        Assert.Null((await db.Accounts.SingleAsync()).Uid);
        Assert.Equal(["session-1"], _bank.DeletedSessions);
    }

    [Fact]
    public async Task Settings_offer_to_connect()
    {
        var html = await _http.GetStringAsync("/settings");
        Assert.Contains("Mit C24 verbinden", html);
    }

    [Fact]
    public async Task Settings_show_the_active_connection()
    {
        await Connect();
        var html = await _http.GetStringAsync("/settings");
        Assert.Contains("Zugriff gültig bis", html);
        Assert.Contains("12. Dezember 2026", html);
        Assert.Contains("DE89 3704 0044 0532 0130 00", html);
        Assert.Contains("Jetzt abrufen", html);
    }

    [Fact]
    public async Task Settings_say_when_enable_banking_is_not_configured()
    {
        await using var server = new TestServer();
        var html = await server.CreateClient().GetStringAsync("/settings");
        Assert.Contains("Enable Banking ist nicht eingerichtet", html);
    }

    private async Task Connect()
    {
        await Service.StartAsync("https://x/bank/callback");
        var result = await Service.CompleteAsync("c", _bank.Authorizations[^1].State, null, null);
        Assert.True(result.Success, result.Error);
    }

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();
}
