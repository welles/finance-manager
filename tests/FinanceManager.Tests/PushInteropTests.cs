using System.Net;
using FinanceManager.Web.Components.Shared;
using FinanceManager.Web.Notifications;
using Microsoft.JSInterop;

namespace FinanceManager.Tests;

public sealed class PushInteropTests : IAsyncDisposable
{
    private const string Origin = "https://finanzen.example";
    private readonly TestServer _server = new(services: FakePushService.Install(new FakePushService()));
    private readonly FakeJs _js = new();

    private NotificationService Service => _server.Get<NotificationService>();

    [Fact]
    public async Task Visit_takes_over_a_renewal_the_service_worker_could_not_report()
    {
        using var old = new FakeBrowser();
        using var renewed = new FakeBrowser();
        var id = await Service.SubscribeAsync(old.Endpoint, old.P256dh, old.Auth, FakeBrowser.AndroidChrome, Origin);

        var result = await PushInterop.RefreshAsync(_js, Service, State(renewed, previous: old.Endpoint), Origin);

        Assert.Equal(id, result);
        Assert.Equal(renewed.Endpoint, Assert.Single(await Service.GetSubscriptionsAsync()).Endpoint);
        Assert.Equal(("fmPush.remember", renewed.Endpoint), (_js.Calls.Single().Identifier, _js.Calls.Single().Args[0]));
    }

    [Fact]
    public async Task Unknown_subscription_is_neither_added_nor_remembered()
    {
        using var browser = new FakeBrowser();

        Assert.Null(await PushInterop.RefreshAsync(_js, Service, State(browser, previous: "https://push.example.net/removed"), Origin));

        Assert.Empty(await Service.GetSubscriptionsAsync());
        Assert.Empty(_js.Calls);
    }

    [Fact]
    public async Task Enabling_remembers_the_confirmed_subscription()
    {
        using var browser = new FakeBrowser();
        await PushInterop.RegisterAsync(_js, Service, State(browser), Origin);

        var call = _js.Calls.Single();
        Assert.Equal([browser.Endpoint, await Service.GetPublicKeyAsync()], call.Args);
    }

    [Theory]
    [InlineData("""{"oldEndpoint":"https://push.example.net/a"}""")]
    [InlineData("""{"oldEndpoint":"https://push.example.net/a","subscription":{"endpoint":"https://push.example.net/b"}}""")]
    [InlineData("""{"subscription":{"endpoint":"https://push.example.net/b","keys":{"p256dh":"x","auth":"y"}}}""")]
    public async Task Incomplete_renewal_is_a_bad_request(string json)
    {
        var response = await _server.CreateClient().PostAsync(PushEndpoints.ResubscribePath,
            new StringContent(json, System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private static BrowserPushState State(FakeBrowser browser, string? previous = null) =>
        new(true, true, "granted", FakeBrowser.AndroidChrome,
            new BrowserSubscription(browser.Endpoint, new BrowserSubscriptionKeys(browser.P256dh, browser.Auth)), previous);

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();

    private sealed class FakeJs : IJSRuntime
    {
        public List<(string Identifier, object?[] Args)> Calls { get; } = [];

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, default, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            Calls.Add((identifier, args ?? []));
            return ValueTask.FromResult(default(TValue)!);
        }
    }
}
