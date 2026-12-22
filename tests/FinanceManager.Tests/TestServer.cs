using System.Security.Cryptography;
using FinanceManager.Web.Data;
using FinanceManager.Web.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace FinanceManager.Tests;

/// <summary>The real server over HTTP, on a temporary SQLite file, with Cloudflare Access checked against a local
/// signing key.</summary>
public sealed class TestServer(
    bool cloudflareAccess = false, ICloudflareKeyProvider? keyProvider = null, Action<IServiceCollection>? services = null,
    IReadOnlyDictionary<string, string>? settings = null)
    : WebApplicationFactory<Program>
{
    public const string TeamDomain = "fm-test.cloudflareaccess.com";
    public const string Audience = "test-aud-tag";

    public static RsaSecurityKey SigningKey { get; } = new(RSA.Create(2048)) { KeyId = "test-key" };

    /// <summary>The server's clock: 10:00 UTC on 15 June 2026, so that no test depends on the real date.</summary>
    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 6, 15, 10, 0, 0, TimeSpan.Zero));

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"fm-test-{Guid.NewGuid():N}");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        Directory.CreateDirectory(_dir);
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Default", $"Data Source={Path.Combine(_dir, "test.db")};Pooling=false");
        builder.UseSetting("CloudflareAccess:Enabled", cloudflareAccess ? "true" : "false");
        builder.UseSetting("CloudflareAccess:TeamDomain", TeamDomain);
        builder.UseSetting("CloudflareAccess:Audience", Audience);
        builder.UseSetting("FinanceManager:DataProtectionKeysPath", Path.Combine(_dir, "keys"));
        builder.UseSetting("FinanceManager:Sync:Enabled", "false");
        builder.UseSetting("Anthropic:ApiKey", "");
        foreach (var (key, value) in settings ?? new Dictionary<string, string>()) builder.UseSetting(key, value);
        builder.ConfigureServices(s =>
        {
            s.Replace(ServiceDescriptor.Singleton(keyProvider ?? new StaticKeyProvider(SigningKey)));
            s.Replace(ServiceDescriptor.Singleton<TimeProvider>(Time));
            // Never the real Claude API, even with Anthropic__ApiKey in the environment; tests that need one bring a fake.
            s.Replace(ServiceDescriptor.Singleton<FinanceManager.Web.Services.ICategoryClassifier>(new FakeClassifier { IsConfigured = false }));
            s.Replace(ServiceDescriptor.Singleton<FinanceManager.Web.Services.INamingModel>(new FakeNamingModel { IsConfigured = false }));
            s.Replace(ServiceDescriptor.Singleton<FinanceManager.Web.Services.Pictures.IPictureModel>(new FakePictureModel { IsConfigured = false }));
            s.Replace(ServiceDescriptor.Singleton<FinanceManager.Web.Services.IReportWriter>(new FakeReportWriter { IsConfigured = false }));
            s.Replace(ServiceDescriptor.Singleton<FinanceManager.Web.Services.Chat.IChatModel>(new FakeChatModel { IsConfigured = false }));
            services?.Invoke(s);
        });
    }

    public T Get<T>() where T : notnull => Services.GetRequiredService<T>();

    public AppDbContext Db() => Get<IDbContextFactory<AppDbContext>>().CreateDbContext();

    public static string CreateJwt(
        string audience = Audience, string issuer = "https://" + TeamDomain, DateTime? expires = null, SecurityKey? key = null)
    {
        var exp = expires ?? DateTime.UtcNow.AddHours(1);
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            IssuedAt = exp.AddHours(-2),
            NotBefore = exp.AddHours(-2),
            Expires = exp,
            Claims = new Dictionary<string, object> { ["email"] = "me@example.com" },
            SigningCredentials = new SigningCredentials(key ?? SigningKey, SecurityAlgorithms.RsaSha256),
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* best effort */ }
    }

    private sealed class StaticKeyProvider(SecurityKey key) : ICloudflareKeyProvider
    {
        public Task<IReadOnlyList<SecurityKey>> GetKeysAsync(bool forceRefresh, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SecurityKey>>([key]);
    }
}
