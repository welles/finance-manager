using System.Net;
using System.Net.Http.Headers;

namespace FinanceManager.Web.Notifications;

public enum PushOutcome
{
    Delivered,

    /// <summary>The browser unsubscribed or the subscription expired: it can be removed.</summary>
    Gone,
    Failed,
}

public sealed record PushResult(PushOutcome Outcome, string? Error = null);

/// <summary>Hands an encrypted message to the browser vendor's push service (RFC 8030).</summary>
/// <remarks>Singleton; takes a client from the factory for every message, so handlers (and DNS) get renewed.</remarks>
public sealed class WebPushClient(IHttpClientFactory httpFactory)
{
    public const string Name = "WebPush";

    /// <summary>How long the push service keeps a message for a phone that is offline.</summary>
    internal static readonly TimeSpan TimeToLive = TimeSpan.FromDays(2);

    public async Task<PushResult> SendAsync(Uri endpoint, byte[] body, string authorization, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Content.Headers.ContentEncoding.Add("aes128gcm");
        request.Headers.TryAddWithoutValidation("Authorization", authorization);
        request.Headers.Add("TTL", ((int)TimeToLive.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture));
        // Reminders are no chat messages; "normal" is delivered right away also on phones in power saving.
        request.Headers.Add("Urgency", "normal");
        try
        {
            using var response = await httpFactory.CreateClient(Name).SendAsync(request, ct);
            if (response.IsSuccessStatusCode) return new PushResult(PushOutcome.Delivered);
            var detail = await response.Content.ReadAsStringAsync(ct);
            var error = $"{(int)response.StatusCode} {response.ReasonPhrase}{(detail.Length > 0 ? ": " + detail[..Math.Min(detail.Length, 200)] : "")}";
            return new PushResult(response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone ? PushOutcome.Gone : PushOutcome.Failed, error);
        }
        catch (Exception e) when (e is HttpRequestException || (e is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return new PushResult(PushOutcome.Failed, e.Message);
        }
    }
}
