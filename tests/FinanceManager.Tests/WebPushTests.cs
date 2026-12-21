using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using FinanceManager.Web.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

namespace FinanceManager.Tests;

public sealed class WebPushCryptoTests
{
    [Fact]
    public void Matches_the_test_vector_of_rfc_8291()
    {
        // RFC 8291, Appendix A.
        var asPublic = Base64UrlEncoder.DecodeBytes("BP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A8");
        using var server = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = Base64UrlEncoder.DecodeBytes("yfWPiYE-n46HLnH0KqZOF1fJJU3MYrct3AELtAQ-oRw"),
            Q = new ECPoint { X = asPublic[1..33], Y = asPublic[33..] },
        });

        var body = WebPushCrypto.Encrypt(
            Encoding.ASCII.GetBytes("When I grow up, I want to be a watermelon"),
            Base64UrlEncoder.DecodeBytes("BCVxsr7N_eNgVRqvHtD0zTZsEc6-VV-JvLexhqUzORcxaOzi6-AYWXvTBHm4bjyPjs7Vd8pZGH6SRpkNtoIAiw4"),
            Base64UrlEncoder.DecodeBytes("BTBZMqHH6r4Tts7J_aSIgg"),
            server,
            Base64UrlEncoder.DecodeBytes("DGv6ra1nlYgDCS1FRnbzlw"));

        Assert.Equal(
            "DGv6ra1nlYgDCS1FRnbzlwAAEABBBP4z9KsN6nGRTbVYI_c7VJSPQTBtkgcy27mlmlMoZIIgDll6e3vCYLocInmYWAmS6TlzAC8wEqKK6PBru3jl7A_yl95bQpu6cVPTpK4Mqgkf1CXztLVBSt2Ks3oZwbuwXPXLWyouBWLVWGNWQexSgSxsj_Qulcy4a-fN",
            Base64UrlEncoder.Encode(body));
    }

    [Fact]
    public void Too_long_payload_is_refused()
    {
        using var browser = new FakeBrowser();
        Assert.Throws<ArgumentException>(() => WebPushCrypto.Encrypt(new byte[WebPushCrypto.MaxPlaintext + 1], browser.P256dh, browser.Auth));
        Assert.Equal(4096, WebPushCrypto.Encrypt(new byte[WebPushCrypto.MaxPlaintext], browser.P256dh, browser.Auth).Length);
    }

    [Theory]
    [InlineData(FakeBrowser.AndroidChrome, "Chrome auf Android")]
    [InlineData("Mozilla/5.0 (iPhone; CPU iPhone OS 18_2 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.2 Mobile/15E148 Safari/604.1", "Safari auf iPhone")]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Safari/537.36 Edg/143.0.0.0", "Edge auf Windows")]
    [InlineData("Mozilla/5.0 (X11; Linux x86_64; rv:146.0) Gecko/20100101 Firefox/146.0", "Firefox auf Linux")]
    // iPadOS sends a Mac user agent; app.js puts "iPad" in when the "Mac" has a touch screen.
    [InlineData("Mozilla/5.0 (iPad; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.2 Safari/605.1.15", "Safari auf iPad")]
    [InlineData(null, "Unbekanntes Gerät")]
    public void Devices_get_readable_names(string? userAgent, string expected) =>
        Assert.Equal(expected, NotificationService.DeviceName(userAgent));
}

public sealed class NotificationServiceTests : IAsyncDisposable
{
    private const string Origin = "https://finanzen.example";
    private readonly FakePushService _push = new();
    private readonly FakeBrowser _browser = new();
    private readonly TestServer _server;

    public NotificationServiceTests() => _server = new TestServer(services: FakePushService.Install(_push));

    private NotificationService Service => _server.Get<NotificationService>();

    [Fact]
    public async Task Notification_is_encrypted_for_the_browser_and_signed_with_vapid()
    {
        await Subscribe(_browser);

        Assert.True(await Service.NotifyAsync("k1", "Kontozugriff läuft ab", "Noch 7 Tage", "/settings"));

        var request = Assert.Single(_push.Requests);
        Assert.Equal(_browser.Endpoint, request.Endpoint.ToString());
        Assert.Equal(("aes128gcm", "172800", "normal"), (request.ContentEncoding, request.Ttl, request.Urgency));
        var message = _browser.Decrypt(request.Body);
        Assert.Equal("Kontozugriff läuft ab", message.GetProperty("title").GetString());
        Assert.Equal("Noch 7 Tage", message.GetProperty("body").GetString());
        Assert.Equal("/settings", message.GetProperty("url").GetString());
        Assert.Equal("k1", message.GetProperty("tag").GetString());

        var claims = FakePushService.VerifyVapid(request.Authorization, await Service.GetPublicKeyAsync());
        Assert.Equal("https://push.example.net", claims.GetProperty("aud").GetString());
        Assert.Equal(Origin, claims.GetProperty("sub").GetString());
        Assert.Equal(_server.Time.GetUtcNow().AddHours(12).ToUnixTimeSeconds(), claims.GetProperty("exp").GetInt64());

        await using var db = _server.Db();
        Assert.NotNull((await db.PushSubscriptions.SingleAsync()).LastSuccessAt);
    }

    [Fact]
    public async Task Vapid_key_survives_a_restart()
    {
        var key = await Service.GetPublicKeyAsync();
        await using var db = _server.Db();
        var stored = await db.Settings.SingleAsync(s => s.Key == "vapid-private-key");

        // A second service on the same database (as after a restart) reads the stored key.
        using var restarted = new NotificationService(_server.Get<IDbContextFactory<FinanceManager.Web.Data.AppDbContext>>(),
            _server.Get<WebPushClient>(), _server.Time, Microsoft.Extensions.Logging.Abstractions.NullLogger<NotificationService>.Instance);
        Assert.Equal(key, await restarted.GetPublicKeyAsync());
        Assert.Equal("vapid-private-key", stored.Key);
        Assert.Equal(65, Base64UrlEncoder.DecodeBytes(key).Length);
    }

    [Fact]
    public async Task Same_key_is_sent_once()
    {
        await Subscribe(_browser);
        Assert.True(await Service.NotifyAsync("once", "A", "B", null));
        Assert.False(await Service.NotifyAsync("once", "A", "B", null));
        Assert.True(await Service.NotifyAsync(null, "C", "D", null));
        Assert.True(await Service.NotifyAsync(null, "C", "D", null));

        Assert.Equal(3, _push.Requests.Count);
        await using var db = _server.Db();
        Assert.Equal(3, await db.Notifications.CountAsync());
    }

    [Fact]
    public async Task Every_device_gets_the_message_and_gone_ones_are_removed()
    {
        using var phone = new FakeBrowser();
        using var laptop = new FakeBrowser();
        using var broken = new FakeBrowser();
        await Subscribe(phone);
        await Subscribe(laptop);
        await Subscribe(broken);
        _push.Status[laptop.Endpoint] = HttpStatusCode.Gone;
        _push.Status[broken.Endpoint] = HttpStatusCode.InternalServerError;

        await Service.NotifyAsync(null, "Hallo", "Welt", null);

        Assert.Equal("Hallo", phone.Decrypt(_push.Requests.Single(r => r.Endpoint.ToString() == phone.Endpoint).Body).GetProperty("title").GetString());
        var devices = await Service.GetSubscriptionsAsync();
        Assert.Equal([phone.Endpoint, broken.Endpoint], devices.Select(d => d.Endpoint));
        Assert.StartsWith("500", devices[1].LastError);
        Assert.Null(devices[0].LastError);
    }

    [Fact]
    public async Task Test_message_goes_to_one_device_and_is_not_kept()
    {
        using var other = new FakeBrowser();
        var id = await Subscribe(_browser);
        await Subscribe(other);

        var result = await Service.SendTestAsync(id);

        Assert.Equal(PushOutcome.Delivered, result.Outcome);
        Assert.Equal(_browser.Endpoint, Assert.Single(_push.Requests).Endpoint.ToString());
        Assert.Equal("test", _browser.Decrypt(_push.Requests[0].Body).GetProperty("tag").GetString());
        Assert.Equal(0, await Service.CountUnreadAsync());
    }

    [Fact]
    public async Task Subscribing_again_updates_the_device_and_unsubscribing_removes_it()
    {
        var id = await Subscribe(_browser);
        _server.Time.Advance(TimeSpan.FromDays(3));
        Assert.Equal(id, await Subscribe(_browser));

        var device = Assert.Single(await Service.GetSubscriptionsAsync());
        Assert.Equal(("Chrome auf Android", _server.Time.GetUtcNow()), (device.Device, device.LastSeenAt));

        await Service.UnsubscribeAsync(_browser.Endpoint);
        Assert.Empty(await Service.GetSubscriptionsAsync());
    }

    [Fact]
    public async Task Endpoints_must_be_https()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Service.SubscribeAsync("http://push.example.net/x", _browser.P256dh, _browser.Auth, null, Origin));
    }

    [Fact]
    public async Task Failed_push_is_sent_again_by_the_reminder_check()
    {
        await Subscribe(_browser);
        _push.Status[_browser.Endpoint] = HttpStatusCode.ServiceUnavailable;
        await Service.NotifyAsync("k", "Kontozugriff abgelaufen", "Bitte neu verbinden", "/settings");
        await using (var db = _server.Db()) Assert.True((await db.Notifications.SingleAsync()).PushPending);

        _push.Status.Remove(_browser.Endpoint);
        _server.Time.Advance(TimeSpan.FromHours(6));
        await _server.Get<ReminderService>().CheckAsync();
        await _server.Get<ReminderService>().CheckAsync();

        Assert.Equal(2, _push.Requests.Count);
        Assert.Equal("Kontozugriff abgelaufen", _browser.Decrypt(_push.Requests[1].Body).GetProperty("title").GetString());
        await using (var db = _server.Db()) Assert.False((await db.Notifications.SingleAsync()).PushPending);
    }

    [Fact]
    public async Task Failed_push_is_given_up_after_the_time_to_live()
    {
        await Subscribe(_browser);
        _push.Status[_browser.Endpoint] = HttpStatusCode.ServiceUnavailable;
        await Service.NotifyAsync(null, "A", "a", null);

        _server.Time.Advance(WebPushClient.TimeToLive + TimeSpan.FromMinutes(1));
        await Service.RetryPendingAsync();

        Assert.Single(_push.Requests);
        await using var db = _server.Db();
        Assert.False((await db.Notifications.SingleAsync()).PushPending);
    }

    [Fact]
    public async Task Without_devices_nothing_is_pending()
    {
        await Service.NotifyAsync(null, "A", "a", null);
        await using var db = _server.Db();
        Assert.False((await db.Notifications.SingleAsync()).PushPending);
    }

    [Fact]
    public async Task Visits_refresh_known_devices_only()
    {
        Assert.Null(await Service.RefreshAsync(_browser.Endpoint, _browser.P256dh, _browser.Auth, null, Origin));
        Assert.Empty(await Service.GetSubscriptionsAsync());

        var id = await Subscribe(_browser);
        _server.Time.Advance(TimeSpan.FromDays(1));
        Assert.Equal(id, await Service.RefreshAsync(_browser.Endpoint, _browser.P256dh, _browser.Auth, null, Origin));
        Assert.Equal(_server.Time.GetUtcNow(), Assert.Single(await Service.GetSubscriptionsAsync()).LastSeenAt);

        // Removed in the settings: the next visit of that device does not bring it back.
        await Service.RemoveSubscriptionAsync(id);
        Assert.Null(await Service.RefreshAsync(_browser.Endpoint, _browser.P256dh, _browser.Auth, null, Origin));
        Assert.Empty(await Service.GetSubscriptionsAsync());
    }

    [Fact]
    public void Payload_shortens_title_too_and_keeps_emoji_whole()
    {
        var message = new NotificationService.PushMessage(string.Concat(Enumerable.Repeat("😀", 3000)), "", "/", null);
        var json = System.Text.Json.JsonDocument.Parse(NotificationService.Payload(message)).RootElement;
        var title = json.GetProperty("title").GetString()!;
        Assert.EndsWith("…", title);
        Assert.Equal(0, (title.Length - 1) % 2); // whole surrogate pairs only
        Assert.True(char.IsSurrogatePair(title, title.Length - 3));

        Assert.Throws<ArgumentException>(() => NotificationService.Payload(new NotificationService.PushMessage("T", "B", "/" + new string('x', 5000), null)));
    }

    [Fact]
    public async Task Device_removed_while_sending_does_not_break_the_push()
    {
        var id = await Subscribe(_browser);
        _push.WhileSending = () => Service.RemoveSubscriptionAsync(id);

        Assert.True(await Service.NotifyAsync("k", "A", "a", null));

        Assert.Single(_push.Requests);
        Assert.Empty(await Service.GetSubscriptionsAsync());
        await using var db = _server.Db();
        Assert.False((await db.Notifications.SingleAsync()).PushPending);
    }

    [Fact]
    public async Task Service_worker_reports_a_renewed_subscription()
    {
        var id = await Subscribe(_browser);
        using var renewed = new FakeBrowser();
        var http = _server.CreateClient();

        var response = await http.PostAsJsonAsync(PushEndpoints.ResubscribePath, Request(_browser.Endpoint, renewed));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var device = Assert.Single(await Service.GetSubscriptionsAsync());
        Assert.Equal((id, renewed.Endpoint, renewed.P256dh, "Chrome auf Android"), (device.Id, device.Endpoint, device.P256dh, device.Device));
        await Service.NotifyAsync(null, "Neu", "n", null);
        Assert.Equal("Neu", renewed.Decrypt(Assert.Single(_push.Requests).Body).GetProperty("title").GetString());
    }

    [Fact]
    public async Task Renewal_of_an_unknown_or_removed_device_is_refused()
    {
        using var renewed = new FakeBrowser();
        var http = _server.CreateClient();

        var response = await http.PostAsJsonAsync(PushEndpoints.ResubscribePath, Request(_browser.Endpoint, renewed));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Empty(await Service.GetSubscriptionsAsync());
    }

    [Fact]
    public async Task Renewal_from_another_site_is_refused()
    {
        await Subscribe(_browser);
        using var renewed = new FakeBrowser();
        using var request = new HttpRequestMessage(HttpMethod.Post, PushEndpoints.ResubscribePath)
        {
            Content = JsonContent.Create(Request(_browser.Endpoint, renewed)),
        };
        request.Headers.Add("Origin", "https://evil.example");

        var response = await _server.CreateClient().SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(_browser.Endpoint, Assert.Single(await Service.GetSubscriptionsAsync()).Endpoint);
    }

    private static PushEndpoints.ResubscribeRequest Request(string oldEndpoint, FakeBrowser renewed) =>
        new(oldEndpoint, new PushEndpoints.Subscription(renewed.Endpoint, new PushEndpoints.SubscriptionKeys(renewed.P256dh, renewed.Auth)));

    [Fact]
    public async Task Long_texts_are_shortened_to_fit()
    {
        await Subscribe(_browser);
        await Service.NotifyAsync(null, "Lang", new string('ä', 5000), null);

        var body = _browser.Decrypt(Assert.Single(_push.Requests).Body).GetProperty("body").GetString()!;
        Assert.EndsWith("…", body);
        await using var db = _server.Db();
        Assert.Equal(5000, (await db.Notifications.SingleAsync()).Body.Length);
    }

    [Fact]
    public async Task Unread_messages_are_counted_until_read()
    {
        await Service.NotifyAsync(null, "A", "a", null);
        _server.Time.Advance(TimeSpan.FromMinutes(1));
        await Service.NotifyAsync(null, "B", "b", null);
        var changes = 0;
        Service.Changed += () => changes++;

        Assert.Equal(2, await Service.CountUnreadAsync());
        var shown = await Service.GetLatestAsync(10);
        Assert.Equal(["B", "A"], shown.Select(n => n.Title));
        await Service.NotifyAsync(null, "C", "arrived after the page loaded", null);
        changes = 0;
        await Service.MarkReadAsync(shown.Select(n => n.Id).ToList());
        await Service.MarkReadAsync(shown.Select(n => n.Id).ToList());

        // Only what was shown is read.
        Assert.Equal((1, 1), (await Service.CountUnreadAsync(), changes));
    }

    [Fact]
    public async Task Notifications_page_lists_the_messages()
    {
        await Service.NotifyAsync(null, "Abruf schlägt fehl", "Seit gestern keine Umsätze", "/settings");
        var html = WebUtility.HtmlDecode(await _server.CreateClient().GetStringAsync("/notifications"));
        Assert.Contains("Abruf schlägt fehl", html);
        Assert.Contains("Seit gestern keine Umsätze", html);
        // Seen only by the prerendering: still unread.
        Assert.Equal(1, await Service.CountUnreadAsync());
    }

    [Fact]
    public async Task Settings_list_the_devices()
    {
        await Subscribe(_browser);
        var html = WebUtility.HtmlDecode(await _server.CreateClient().GetStringAsync("/settings"));
        Assert.Contains("Benachrichtigungen", html);
        Assert.Contains("Chrome auf Android", html);
    }

    private Task<int> Subscribe(FakeBrowser browser) =>
        Service.SubscribeAsync(browser.Endpoint, browser.P256dh, browser.Auth, FakeBrowser.AndroidChrome, Origin);

    public async ValueTask DisposeAsync()
    {
        _browser.Dispose();
        await _server.DisposeAsync();
    }
}
