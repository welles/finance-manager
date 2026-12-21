using FinanceManager.Web.Notifications;
using Microsoft.JSInterop;

namespace FinanceManager.Web.Components.Shared;

/// <summary>The browser's push state as <c>fmPush</c> in app.js reports it. <see cref="PreviousEndpoint"/>: the
/// subscription the server knew, when the push service has replaced it since.</summary>
public sealed record BrowserPushState(bool Supported, bool Standalone, string? Permission, string? UserAgent, BrowserSubscription? Subscription,
    string? PreviousEndpoint = null);

public sealed record BrowserSubscription(string Endpoint, BrowserSubscriptionKeys Keys);

public sealed record BrowserSubscriptionKeys(string P256dh, string Auth);

/// <summary>Calls into app.js and registers the browser's subscription with the server.</summary>
public static class PushInterop
{
    /// <summary>A subscription made for another server key (e.g. before the database was new) counts as none.</summary>
    public static ValueTask<BrowserPushState> GetStateAsync(IJSRuntime js, string publicKey) =>
        js.InvokeAsync<BrowserPushState>("fmPush.state", publicKey);

    public static ValueTask<BrowserPushState> SubscribeAsync(IJSRuntime js, string publicKey) =>
        js.InvokeAsync<BrowserPushState>("fmPush.subscribe", publicKey);

    public static ValueTask<string?> UnsubscribeAsync(IJSRuntime js) => js.InvokeAsync<string?>("fmPush.unsubscribe");

    /// <summary>Stores the browser's subscription (new or refreshed); null when it has none.</summary>
    public static async Task<int?> RegisterAsync(IJSRuntime js, NotificationService notifications, BrowserPushState state, string origin)
    {
        if (state.Subscription is not { } s) return null;
        var id = await notifications.SubscribeAsync(s.Endpoint, s.Keys.P256dh, s.Keys.Auth, state.UserAgent, origin);
        await RememberAsync(js, notifications, s.Endpoint);
        return id;
    }

    /// <summary>Refreshes the browser's subscription if the server knows it, taking over a replacement by the push
    /// service the service worker could not report.</summary>
    public static async Task<int?> RefreshAsync(IJSRuntime js, NotificationService notifications, BrowserPushState state, string origin)
    {
        if (state.Subscription is not { } s) return null;
        if (state.PreviousEndpoint is { } previous)
        {
            try
            {
                await notifications.ReplaceAsync(previous, s.Endpoint, s.Keys.P256dh, s.Keys.Auth);
            }
            catch (ArgumentException)
            {
                // Not an https endpoint: nothing to take over; the device can be enabled again in the settings.
            }
        }
        var id = await notifications.RefreshAsync(s.Endpoint, s.Keys.P256dh, s.Keys.Auth, state.UserAgent, origin);
        if (id is not null) await RememberAsync(js, notifications, s.Endpoint);
        return id;
    }

    /// <summary>Only what the server confirmed is kept in the browser as the subscription to report later.</summary>
    private static async Task RememberAsync(IJSRuntime js, NotificationService notifications, string endpoint) =>
        await js.InvokeVoidAsync("fmPush.remember", endpoint, await notifications.GetPublicKeyAsync());

    public static string Origin(Microsoft.AspNetCore.Components.NavigationManager navigation) =>
        new Uri(navigation.BaseUri).GetLeftPart(UriPartial.Authority);
}
