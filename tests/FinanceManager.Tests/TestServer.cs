using System.Security.Cryptography;
using FinanceManager.Web.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace FinanceManager.Tests;

/// <summary>The real server over HTTP, with Cloudflare Access checked against a local signing key.</summary>
public sealed class TestServer(bool cloudflareAccess = false, ICloudflareKeyProvider? keyProvider = null)
    : WebApplicationFactory<Program>
{
    public const string TeamDomain = "fm-test.cloudflareaccess.com";
    public const string Audience = "test-aud-tag";

    public static RsaSecurityKey SigningKey { get; } = new(RSA.Create(2048)) { KeyId = "test-key" };

    private readonly string _keysPath = Path.Combine(Path.GetTempPath(), $"fm-test-keys-{Guid.NewGuid():N}");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("CloudflareAccess:Enabled", cloudflareAccess ? "true" : "false");
        builder.UseSetting("CloudflareAccess:TeamDomain", TeamDomain);
        builder.UseSetting("CloudflareAccess:Audience", Audience);
        builder.UseSetting("FinanceManager:DataProtectionKeysPath", _keysPath);
        builder.ConfigureServices(s =>
            s.Replace(ServiceDescriptor.Singleton(keyProvider ?? new StaticKeyProvider(SigningKey))));
    }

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
        try { Directory.Delete(_keysPath, recursive: true); } catch (IOException) { /* best effort; DirectoryNotFoundException when never created */ }
    }

    private sealed class StaticKeyProvider(SecurityKey key) : ICloudflareKeyProvider
    {
        public Task<IReadOnlyList<SecurityKey>> GetKeysAsync(bool forceRefresh, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SecurityKey>>([key]);
    }
}
