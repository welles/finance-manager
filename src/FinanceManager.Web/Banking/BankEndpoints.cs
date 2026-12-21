namespace FinanceManager.Web.Banking;

public static class BankEndpoints
{
    public const string CallbackPath = "/bank/callback";

    /// <summary>The bank (through Enable Banking) sends the browser back here after the login.</summary>
    public static void MapBankEndpoints(this IEndpointRouteBuilder app) =>
        app.MapGet(CallbackPath, async (
            string? code, string? state, string? error, string? error_description,
            BankConnectionService connections, ISyncTrigger sync, CancellationToken ct) =>
        {
            var result = await connections.CompleteAsync(code, state, error, error_description, ct);
            if (!result.Success) return Results.Redirect("/settings?bank=error&message=" + Uri.EscapeDataString(result.Error ?? ""));
            sync.Request();
            return Results.Redirect("/settings?bank=connected");
        });
}
