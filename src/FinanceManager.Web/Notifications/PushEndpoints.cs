namespace FinanceManager.Web.Notifications;

public static class PushEndpoints
{
    public const string ResubscribePath = "/push/resubscribe";

    public sealed record SubscriptionKeys(string P256dh, string Auth);

    public sealed record Subscription(string Endpoint, SubscriptionKeys Keys);

    public sealed record ResubscribeRequest(string OldEndpoint, Subscription Subscription);

    /// <summary>The service worker reports here when the push service replaced the subscription
    /// (<c>pushsubscriptionchange</c>); no page of the app has to be open for it. Behind Cloudflare Access like
    /// everything else; JSON only (no form can send it from another site), same origin only, and it changes nothing
    /// unless the old endpoint, a secret URL, is known.</summary>
    // Answers carry a text: an empty 4xx would be re-executed as the app's not-found page (UseStatusCodePages).
    public static void MapPushEndpoints(this IEndpointRouteBuilder app) =>
        app.MapPost(ResubscribePath, async (ResubscribeRequest request, HttpContext http, NotificationService notifications, CancellationToken ct) =>
        {
            if (http.Request.Headers.Origin is [{ } origin] && !SameOrigin(origin, http.Request)) return Results.Text("Other origin", statusCode: StatusCodes.Status403Forbidden);
            // Required in the record, but JSON may leave them out.
            if (request.OldEndpoint is null || request.Subscription?.Endpoint is null || request.Subscription.Keys?.P256dh is null
                || request.Subscription.Keys.Auth is null)
                return Results.BadRequest("Incomplete subscription");
            try
            {
                return await notifications.ReplaceAsync(request.OldEndpoint, request.Subscription.Endpoint,
                    request.Subscription.Keys.P256dh, request.Subscription.Keys.Auth, ct)
                    ? Results.NoContent()
                    : Results.NotFound("Unknown subscription");
            }
            catch (ArgumentException)
            {
                return Results.BadRequest("Invalid endpoint");
            }
        });

    private static bool SameOrigin(string origin, HttpRequest request) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var uri)
        && string.Equals(uri.Scheme, request.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(uri.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase);
}
