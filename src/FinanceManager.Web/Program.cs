using FinanceManager.Web;
using FinanceManager.Web.Banking;
using FinanceManager.Web.Components;
using FinanceManager.Web.Security;
using FinanceManager.Web.Data;
using FinanceManager.Web.Notifications;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using MudBlazor.Services;

// Container healthcheck without curl in the runtime image: `FinanceManager.Web --healthcheck`.
if (args.Contains("--healthcheck")) return await Healthcheck.RunAsync();

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddDbContextFactory<AppDbContext>(o =>
    o.UseSqlite(builder.Configuration.GetConnectionString("Default") ?? "Data Source=/data/finance-manager.db")
        .AddInterceptors(new SqliteFunctions()));
builder.Services.Configure<EnableBankingOptions>(builder.Configuration.GetSection(EnableBankingOptions.Section));
builder.Services.AddHttpClient<IEnableBankingApi, EnableBankingClient>(c => c.Timeout = TimeSpan.FromSeconds(60));
builder.Services.AddSingleton<BankConnectionService>();
builder.Services.AddSingleton<FinanceManager.Web.Services.TransactionQueries>();
builder.Services.AddSingleton<FinanceManager.Web.Services.TransferDetector>();
builder.Services.AddSingleton<FinanceManager.Web.Services.AccountService>();
builder.Services.Configure<FinanceManager.Web.Services.ClaudeOptions>(builder.Configuration.GetSection(FinanceManager.Web.Services.ClaudeOptions.Section));
builder.Services.AddSingleton<FinanceManager.Web.Services.ICategoryClassifier, FinanceManager.Web.Services.ClaudeCategoryClassifier>();
builder.Services.AddSingleton<FinanceManager.Web.Services.CategoryService>();
builder.Services.AddSingleton<FinanceManager.Web.Services.StartDateService>();
builder.Services.AddSingleton<FinanceManager.Web.Services.Categorizer>();
builder.Services.AddSingleton<FinanceManager.Web.Services.INamingModel, FinanceManager.Web.Services.ClaudeNamingModel>();
builder.Services.AddSingleton<FinanceManager.Web.Services.Namer>();
builder.Services.AddSingleton<FinanceManager.Web.Services.NameService>();
builder.Services.AddSingleton<FinanceManager.Web.Services.RecurringPayments>();
builder.Services.AddSingleton<FinanceManager.Web.Services.ReviewService>();
builder.Services.AddSingleton<FinanceManager.Web.Services.DashboardQueries>();
builder.Services.AddSingleton<FinanceManager.Web.Services.CounterpartyQueries>();
builder.Services.AddSingleton<FinanceManager.Web.Services.Pictures.IPictureModel, FinanceManager.Web.Services.Pictures.ClaudePictureModel>();
builder.Services.AddSingleton<FinanceManager.Web.Services.Pictures.PictureService>();
builder.Services.AddSingleton<FinanceManager.Web.Services.Pictures.PicturePainter>();
builder.Services.AddHostedService<FinanceManager.Web.Services.Pictures.PictureWorker>();
builder.Services.Configure<SyncOptions>(builder.Configuration.GetSection(SyncOptions.Section));
builder.Services.AddSingleton<SyncService>();
builder.Services.AddHostedService<SyncWorker>();
builder.Services.AddSingleton<SyncTrigger>();
builder.Services.AddSingleton<ISyncTrigger>(sp => sp.GetRequiredService<SyncTrigger>());
builder.Services.AddHttpClient(WebPushClient.Name, c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddSingleton<WebPushClient>();
builder.Services.AddSingleton<NotificationService>();
builder.Services.AddSingleton<ReminderService>();
builder.Services.AddSingleton<AlertService>();
builder.Services.AddSingleton<FinanceManager.Web.Services.ReportQueries>();
builder.Services.AddSingleton<FinanceManager.Web.Services.IReportWriter, FinanceManager.Web.Services.ClaudeReportWriter>();
builder.Services.AddSingleton<ReportService>();
builder.Services.AddSingleton<FinanceManager.Web.Services.Chat.ChatTools>();
builder.Services.AddSingleton<FinanceManager.Web.Services.Chat.IChatModel, FinanceManager.Web.Services.Chat.ClaudeChatModel>();
builder.Services.AddSingleton<FinanceManager.Web.Services.Chat.ChatService>();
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
await using (var db = await app.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
{
    await db.Database.MigrateAsync();
}
await app.Services.GetRequiredService<FinanceManager.Web.Services.CategoryService>().SeedAsync();
await app.Services.GetRequiredService<FinanceManager.Web.Services.Pictures.PictureService>().ReloadAsync();
// Transfers of transactions stored before their detection existed (or before an account changed) are linked at once.
try
{
    await app.Services.GetRequiredService<FinanceManager.Web.Services.TransferDetector>().DetectAsync();
}
catch (Exception e)
{
    // Derived data: the next sync links them again; no reason to keep the app from starting.
    app.Logger.LogError(e, "Linking the transfers at startup failed");
}

app.UseForwardedHeaders();
app.UseRequestLocalization("de-DE");
app.MapGet("/healthz", () => Results.Ok("ok"));
app.UseMiddleware<CloudflareAccessMiddleware>();
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseRouting();
app.UseAntiforgery();
app.MapStaticAssets();
app.MapBankEndpoints();
app.MapPushEndpoints();
FinanceManager.Web.Services.Pictures.PictureEndpoints.MapPictures(app);
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

app.Run();
return 0;

public partial class Program;
