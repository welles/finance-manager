using FinanceManager.Web;
using FinanceManager.Web.Components;
using FinanceManager.Web.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using MudBlazor.Services;

// Container healthcheck without curl in the runtime image: `FinanceManager.Web --healthcheck`.
if (args.Contains("--healthcheck")) return await Healthcheck.RunAsync();

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddCloudflareAccess(builder.Configuration);
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddMudServices(o =>
{
    o.SnackbarConfiguration.PositionClass = MudBlazor.Defaults.Classes.Position.BottomCenter;
    o.SnackbarConfiguration.SnackbarVariant = MudBlazor.Variant.Filled;
    o.SnackbarConfiguration.VisibleStateDuration = 3000;
});
// Persisted keys: a container restart does not break open browser tabs (antiforgery, circuits).
builder.Services.AddDataProtection()
    .SetApplicationName("FinanceManager")
    .PersistKeysToFileSystem(new DirectoryInfo(builder.Configuration["FinanceManager:DataProtectionKeysPath"] ?? "/data/keys"));
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    // Only reachable through cloudflared on the loopback port.
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
});

var app = builder.Build();

app.ValidateCloudflareAccess();
app.UseForwardedHeaders();
app.UseRequestLocalization("de-DE");
app.MapGet("/healthz", () => Results.Ok("ok"));
app.UseMiddleware<CloudflareAccessMiddleware>();
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseRouting();
app.UseAntiforgery();
app.MapStaticAssets();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

app.Run();
return 0;

public partial class Program;
