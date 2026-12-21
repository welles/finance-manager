using FinanceManager.Web.Notifications;
using Microsoft.JSInterop;

namespace FinanceManager.Web.Components.Shared;

/// <summary>The browser's push state as <c>fmPush</c> in app.js reports it.</summary>
public sealed record BrowserPushState(bool Supported, bool Standalone, string? Permission, string? UserAgent, BrowserSubscription? Subscription);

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
    public static async Task<int?> RegisterAsync(NotificationService notifications, BrowserPushState state, string origin)
    {
        if (state.Subscription is not { } s) return null;
        return await notifications.SubscribeAsync(s.Endpoint, s.Keys.P256dh, s.Keys.Auth, state.UserAgent, origin);
    }

    /// <summary>Refreshes the browser's subscription if the server knows it.</summary>
    public static async Task<int?> RefreshAsync(NotificationService notifications, BrowserPushState state, string origin)
    {
        if (state.Subscription is not { } s) return null;
        return await notifications.RefreshAsync(s.Endpoint, s.Keys.P256dh, s.Keys.Auth, state.UserAgent, origin);
    }

    public static string Origin(Microsoft.AspNetCore.Components.NavigationManager navigation) =>
        new Uri(navigation.BaseUri).GetLeftPart(UriPartial.Authority);
}
