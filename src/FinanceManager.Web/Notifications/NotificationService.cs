using System.Globalization;
using System.Text;
using System.Text.Json;
using FinanceManager.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace FinanceManager.Web.Notifications;

/// <summary>Messages to the user: kept in the app and sent as Web Push to every subscribed browser.</summary>
public sealed class NotificationService(
    IDbContextFactory<AppDbContext> dbFactory,
    WebPushClient push,
    TimeProvider time,
    ILogger<NotificationService> log) : IDisposable
{
    private readonly SemaphoreSlim _keyLock = new(1, 1);
    private VapidKey? _key;

    /// <summary>Raised when messages were added or read, so open pages can update their counter.</summary>
    public event Action? Changed;

    /// <summary>The key browsers subscribe with.</summary>
    public async Task<string> GetPublicKeyAsync(CancellationToken ct = default) => (await GetKeyAsync(ct)).PublicKey;

    /// <summary>Stores the message and pushes it; does nothing when a message with the same <paramref name="key"/>
    /// exists already. Returns whether it was new.</summary>
    public async Task<bool> NotifyAsync(string? key, string title, string body, string? url, CancellationToken ct = default)
    {
        var notification = new Notification
        {
            Key = key, Title = title, Body = body, Url = url, CreatedAt = time.GetUtcNow(), PushPending = true,
        };
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            if (key is not null && await db.Notifications.AnyAsync(n => n.Key == key, ct)) return false;
            db.Notifications.Add(notification);
            await db.SaveChangesAsync(ct);
        }
        log.LogInformation("Notification {Key}: {Title}", key, title);
        Changed?.Invoke();
        await DeliverAsync(notification, ct);
        return true;
    }

    /// <summary>Pushes again what failed to reach any device (push service or network down), for as long as the
    /// push service would have kept it.</summary>
    public async Task RetryPendingAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var pending = await db.Notifications.Where(n => n.PushPending).OrderBy(n => n.CreatedAt).ToListAsync(ct);
        var giveUp = time.GetUtcNow() - WebPushClient.TimeToLive;
        foreach (var notification in pending)
        {
            if (notification.CreatedAt < giveUp) notification.PushPending = false;
            else await DeliverAsync(notification, ct);
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Pending until one device got it, or there is no device that could still get it.</summary>
    private async Task DeliverAsync(Notification notification, CancellationToken ct)
    {
        var results = await PushAsync(new PushMessage(notification.Title, notification.Body, notification.Url ?? "/", notification.Key), null, ct);
        notification.PushPending = results.Count > 0 && results.All(r => r.Outcome != PushOutcome.Delivered) && results.Any(r => r.Outcome == PushOutcome.Failed);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await db.Notifications.Where(n => n.Id == notification.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(n => n.PushPending, notification.PushPending), ct);
    }

    /// <summary>A message to one browser only, without keeping it.</summary>
    public async Task<PushResult> SendTestAsync(int subscriptionId, CancellationToken ct = default)
    {
        var results = await PushAsync(new PushMessage("Test", "Benachrichtigungen funktionieren auf diesem Gerät.", "/settings", "test"),
            subscriptionId, ct);
        return results.SingleOrDefault() ?? new PushResult(PushOutcome.Gone, "Gerät nicht mehr angemeldet");
    }

    /// <summary>Registers the browser or refreshes it; returns its id.</summary>
    public async Task<int> SubscribeAsync(string endpoint, string p256dh, string auth, string? userAgent, string origin, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("Push endpoint must be an https URL.", nameof(endpoint));
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = time.GetUtcNow();
        var subscription = await db.PushSubscriptions.SingleOrDefaultAsync(s => s.Endpoint == endpoint, ct);
        if (subscription is null)
        {
            subscription = new PushSubscription
            {
                Endpoint = endpoint, P256dh = p256dh, Auth = auth, Device = DeviceName(userAgent), Origin = origin, CreatedAt = now,
            };
            db.PushSubscriptions.Add(subscription);
        }
        subscription.P256dh = p256dh;
        subscription.Auth = auth;
        subscription.Origin = origin;
        subscription.LastSeenAt = now;
        if (userAgent is not null) subscription.Device = DeviceName(userAgent);
        await db.SaveChangesAsync(ct);
        return subscription.Id;
    }

    /// <summary>Updates a browser the server knows already (keys, last visit); null for an unknown one. Visits only
    /// refresh: a device removed in the settings stays removed until it is enabled there again.</summary>
    public async Task<int?> RefreshAsync(string endpoint, string p256dh, string auth, string? userAgent, string origin, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!await db.PushSubscriptions.AnyAsync(s => s.Endpoint == endpoint, ct)) return null;
        return await SubscribeAsync(endpoint, p256dh, auth, userAgent, origin, ct);
    }

    /// <summary>The push service replaced a browser's subscription: the known one takes over the new endpoint and keys.
    /// False when the old endpoint is unknown (never enabled, or removed in the settings).</summary>
    public async Task<bool> ReplaceAsync(string oldEndpoint, string endpoint, string p256dh, string auth, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new ArgumentException("Push endpoint must be an https URL.", nameof(endpoint));
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var subscription = await db.PushSubscriptions.SingleOrDefaultAsync(s => s.Endpoint == oldEndpoint, ct);
        if (subscription is null) return false;
        if (endpoint != oldEndpoint) await db.PushSubscriptions.Where(s => s.Endpoint == endpoint).ExecuteDeleteAsync(ct);
        subscription.Endpoint = endpoint;
        subscription.P256dh = p256dh;
        subscription.Auth = auth;
        subscription.LastError = null;
        subscription.LastSeenAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        log.LogInformation("Push subscription {Id} ({Device}) renewed by the push service", subscription.Id, subscription.Device);
        return true;
    }

    public async Task UnsubscribeAsync(string endpoint, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await db.PushSubscriptions.Where(s => s.Endpoint == endpoint).ExecuteDeleteAsync(ct);
    }

    public async Task RemoveSubscriptionAsync(int id, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await db.PushSubscriptions.Where(s => s.Id == id).ExecuteDeleteAsync(ct);
    }

    public async Task<List<PushSubscription>> GetSubscriptionsAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.PushSubscriptions.AsNoTracking().OrderBy(s => s.CreatedAt).ToListAsync(ct);
    }

    public async Task<List<Notification>> GetLatestAsync(int take, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Notifications.AsNoTracking().OrderByDescending(n => n.CreatedAt).ThenByDescending(n => n.Id).Take(take).ToListAsync(ct);
    }

    public async Task<int> CountUnreadAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Notifications.CountAsync(n => n.ReadAt == null, ct);
    }

    /// <summary>Marks the given messages read: only those the user was shown.</summary>
    public async Task MarkReadAsync(IReadOnlyCollection<int> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0) return;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = time.GetUtcNow();
        var changed = await db.Notifications.Where(n => n.ReadAt == null && ids.Contains(n.Id)).ExecuteUpdateAsync(s => s.SetProperty(n => n.ReadAt, now), ct);
        if (changed > 0) Changed?.Invoke();
    }

    internal sealed record PushMessage(string Title, string Body, string Url, string? Tag);

    private async Task<List<PushResult>> PushAsync(PushMessage message, int? onlyId, CancellationToken ct)
    {
        var key = await GetKeyAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var subscriptions = await db.PushSubscriptions.AsNoTracking().Where(s => onlyId == null || s.Id == onlyId).ToListAsync(ct);
        var payload = Payload(message);
        var results = new List<PushResult>();
        foreach (var subscription in subscriptions)
        {
            PushResult result;
            try
            {
                var body = WebPushCrypto.Encrypt(payload, subscription.P256dh, subscription.Auth);
                var endpoint = new Uri(subscription.Endpoint);
                result = await push.SendAsync(endpoint, body, key.Authorization(endpoint, subscription.Origin, time.GetUtcNow()), ct);
            }
            catch (Exception e) when (e is ArgumentException or FormatException or System.Security.Cryptography.CryptographicException)
            {
                // Keys the browser sent that do not work: such a subscription never will.
                result = new PushResult(PushOutcome.Gone, e.Message);
            }
            results.Add(result);
            // Written per device and by id: a device removed in the settings meanwhile is simply no longer there.
            var row = db.PushSubscriptions.Where(s => s.Id == subscription.Id);
            switch (result.Outcome)
            {
                case PushOutcome.Delivered:
                    var now = time.GetUtcNow();
                    await row.ExecuteUpdateAsync(s => s.SetProperty(p => p.LastSuccessAt, now).SetProperty(p => p.LastError, (string?)null), ct);
                    break;
                case PushOutcome.Gone:
                    log.LogInformation("Removing push subscription {Id} ({Device}): {Error}", subscription.Id, subscription.Device, result.Error);
                    await row.ExecuteDeleteAsync(ct);
                    break;
                default:
                    log.LogWarning("Push to {Device} failed: {Error}", subscription.Device, result.Error);
                    await row.ExecuteUpdateAsync(s => s.SetProperty(p => p.LastError, result.Error), ct);
                    break;
            }
        }
        return results;
    }

    /// <summary>The JSON the service worker shows; long texts are shortened to fit into one push message.</summary>
    internal static byte[] Payload(PushMessage message)
    {
        while (true)
        {
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message, JsonSerializerOptions.Web));
            if (bytes.Length <= WebPushCrypto.MaxPlaintext) return bytes;
            if (message.Body.Length > 1) message = message with { Body = Shorten(message.Body) };
            else if (message.Title.Length > 1) message = message with { Title = Shorten(message.Title) };
            else throw new ArgumentException("Push message too long even without its texts.", nameof(message));
        }
    }

    /// <summary>Three quarters of the text, cut between characters (not inside an emoji), with an ellipsis.</summary>
    private static string Shorten(string text)
    {
        var elements = StringInfo.ParseCombiningCharacters(text);
        // At least two elements less, so that "x…" becomes "…" and the shortening always ends.
        var keep = Math.Min(elements.Length * 3 / 4, elements.Length - 2);
        return (keep > 0 ? text[..elements[keep]] : "").TrimEnd('…') + "…";
    }

    private async Task<VapidKey> GetKeyAsync(CancellationToken ct)
    {
        if (_key is not null) return _key;
        await _keyLock.WaitAsync(ct);
        try
        {
            if (_key is not null) return _key;
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            return _key = await VapidKey.LoadOrCreateAsync(db, ct);
        }
        finally
        {
            _keyLock.Release();
        }
    }

    /// <summary>"Chrome auf Android" and the like, from the browser's user agent.</summary>
    internal static string DeviceName(string? userAgent)
    {
        var ua = userAgent ?? "";
        var os = ua switch
        {
            _ when ua.Contains("Android", StringComparison.Ordinal) => "Android",
            _ when ua.Contains("iPhone", StringComparison.Ordinal) => "iPhone",
            _ when ua.Contains("iPad", StringComparison.Ordinal) => "iPad",
            _ when ua.Contains("Windows", StringComparison.Ordinal) => "Windows",
            _ when ua.Contains("Macintosh", StringComparison.Ordinal) => "Mac",
            _ when ua.Contains("Linux", StringComparison.Ordinal) => "Linux",
            _ => null,
        };
        var browser = ua switch
        {
            _ when ua.Contains("Edg", StringComparison.Ordinal) => "Edge",
            _ when ua.Contains("SamsungBrowser", StringComparison.Ordinal) => "Samsung Internet",
            _ when ua.Contains("Firefox", StringComparison.Ordinal) => "Firefox",
            _ when ua.Contains("Chrome", StringComparison.Ordinal) => "Chrome",
            _ when ua.Contains("Safari", StringComparison.Ordinal) => "Safari",
            _ => null,
        };
        return (browser, os) switch
        {
            (null, null) => "Unbekanntes Gerät",
            (null, _) => os,
            (_, null) => browser,
            _ => $"{browser} auf {os}",
        };
    }

    public void Dispose()
    {
        _key?.Dispose();
        _keyLock.Dispose();
    }
}
