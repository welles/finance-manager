using System.Net;
using FinanceManager.Web.Banking;
using FinanceManager.Web.Data;
using FinanceManager.Web.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FinanceManager.Tests;

public sealed class ReminderTests : IAsyncDisposable
{
    private readonly FakeBank _bank = new();
    private readonly FakePushService _push = new();
    private readonly FakeBrowser _browser = new();
    private readonly TestServer _server;

    public ReminderTests()
    {
        _server = new TestServer(
            services: s =>
            {
                s.Replace(ServiceDescriptor.Singleton<IEnableBankingApi>(_bank));
                FakePushService.Install(_push)(s);
            },
            settings: BankConnectionTests.Configured);
        _ = _server.CreateClient();
    }

    private ReminderService Reminders => _server.Get<ReminderService>();

    [Fact]
    public async Task Nothing_connected_reminds_of_nothing()
    {
        await Reminders.CheckAsync();
        Assert.Empty(await Titles());
    }

    [Fact]
    public async Task Consent_end_is_reminded_at_each_stage_once()
    {
        await Connect(); // valid until 12 December 2026, 10:00 UTC
        await _server.Get<NotificationService>().SubscribeAsync(_browser.Endpoint, _browser.P256dh, _browser.Auth, null, "https://x");

        await At(new DateTimeOffset(2026, 11, 20, 10, 0, 0, TimeSpan.Zero)); // 22 days left
        Assert.Empty(await Titles());

        await At(new DateTimeOffset(2026, 11, 29, 9, 0, 0, TimeSpan.Zero)); // 13 days and an hour
        await At(new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.Zero));
        var first = Assert.Single(await Notifications());
        Assert.Equal("Kontozugriff läuft ab", first.Title);
        Assert.Equal("Der Zugriff auf C24 Bank endet am Samstag, 12. Dezember. Erneuere die Verbindung in den Einstellungen.", first.Body);
        Assert.Equal("/settings", first.Url);
        Assert.Equal("Kontozugriff läuft ab", _browser.Decrypt(Assert.Single(_push.Requests).Body).GetProperty("title").GetString());

        // Missed the stages of 7 and 3 days: only the one due now.
        await At(new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero));
        var latest = await Notifications();
        Assert.Equal(2, latest.Count);
        Assert.Equal("Kontozugriff läuft ab", latest[0].Title);
    }

    [Fact]
    public async Task Consent_ending_today_is_reminded_once()
    {
        await Connect(); // valid until 12 December 2026, 10:00 UTC
        await At(new DateTimeOffset(2026, 12, 12, 8, 0, 0, TimeSpan.Zero));
        Assert.Equal("Kontozugriff läuft ab", Assert.Single(await Notifications()).Title);
    }

    [Fact]
    public async Task Expired_consent_is_reported_once()
    {
        await Connect();
        _server.Time.SetUtcNow(_bank.SessionValidUntil.AddHours(1));
        await _server.Get<SyncService>().SyncAsync();

        await Reminders.CheckAsync();
        await Reminders.CheckAsync();

        Assert.Equal(["Kontozugriff abgelaufen"], await Titles());
    }

    [Fact]
    public async Task Sync_failing_for_a_day_is_reported_once_per_run_of_failures()
    {
        await Connect();
        var sync = _server.Get<SyncService>();
        _bank.FailWith = new EnableBankingException(HttpStatusCode.TooManyRequests, "ASPSP_RATE_LIMIT_EXCEEDED", "limit");

        // Every six hours, as the worker does: no message before a day has passed.
        for (var i = 0; i < 4; i++)
        {
            await sync.SyncAsync();
            await Reminders.CheckAsync();
            _server.Time.Advance(TimeSpan.FromHours(6));
        }
        Assert.Empty(await Titles());

        await sync.SyncAsync();
        await Reminders.CheckAsync();
        _server.Time.Advance(TimeSpan.FromHours(6));
        await sync.SyncAsync();
        await Reminders.CheckAsync();
        var message = Assert.Single(await Notifications());
        Assert.Equal("Abruf schlägt fehl", message.Title);
        Assert.StartsWith("Seit 15. Juni, 10:00 Uhr konnten keine Umsätze abgerufen werden. Die Bank lässt", message.Body);

        // Works again, later fails again for a day: a new message.
        _bank.FailWith = null;
        await sync.SyncAsync();
        await using (var db = _server.Db()) Assert.Null((await db.Connections.SingleAsync()).FailingSince);
        _bank.FailWith = new HttpRequestException("down");
        await sync.SyncAsync();
        _server.Time.Advance(TimeSpan.FromDays(1));
        await Reminders.CheckAsync();
        Assert.Equal(2, (await Titles()).Count(t => t == "Abruf schlägt fehl"));
    }

    private async Task At(DateTimeOffset now)
    {
        _server.Time.SetUtcNow(now);
        await Reminders.CheckAsync();
    }

    private async Task<List<Notification>> Notifications() => await _server.Get<NotificationService>().GetLatestAsync(100);

    private async Task<List<string>> Titles() => (await Notifications()).Select(n => n.Title).ToList();

    private async Task Connect()
    {
        var connections = _server.Get<BankConnectionService>();
        await connections.StartAsync("https://x/bank/callback");
        Assert.True((await connections.CompleteAsync("c", _bank.Authorizations[^1].State, null, null)).Success);
    }

    public async ValueTask DisposeAsync()
    {
        _browser.Dispose();
        await _server.DisposeAsync();
    }
}
