using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FinanceManager.Web.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

namespace FinanceManager.Web.Notifications;

/// <summary>The app's VAPID key (RFC 8292): identifies it to the push services. Browsers subscribe with its public
/// key, so it must stay the same; it is generated once and kept in the database.</summary>
public sealed class VapidKey : IDisposable
{
    private readonly ECDsa _key;

    private VapidKey(ECDsa key)
    {
        _key = key;
        PublicKey = Base64UrlEncoder.Encode(WebPushCrypto.PublicKeyBytes(key.ExportParameters(false)));
    }

    /// <summary>Uncompressed public key, base64url: the <c>applicationServerKey</c> of the browser's subscription.</summary>
    public string PublicKey { get; }

    /// <summary>The <c>Authorization</c> header value for a push to <paramref name="endpoint"/>.</summary>
    public string Authorization(Uri endpoint, string subject, DateTimeOffset now)
    {
        var header = Base64UrlEncoder.Encode("""{"typ":"JWT","alg":"ES256"}""");
        var claims = Base64UrlEncoder.Encode(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["aud"] = endpoint.GetLeftPart(UriPartial.Authority),
            // At most 24 hours according to the RFC.
            ["exp"] = (now + TimeSpan.FromHours(12)).ToUnixTimeSeconds(),
            ["sub"] = subject,
        }));
        var input = header + "." + claims;
        // ECDsa signs in the IEEE P1363 format (r || s) that JWS expects.
        var signature = Base64UrlEncoder.Encode(_key.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256));
        return $"vapid t={input}.{signature}, k={PublicKey}";
    }

    public void Dispose() => _key.Dispose();

    /// <summary>Loads the key from the database, creating it on first use.</summary>
    public static async Task<VapidKey> LoadOrCreateAsync(AppDbContext db, CancellationToken ct)
    {
        const string name = "vapid-private-key";
        var stored = await db.Settings.SingleOrDefaultAsync(s => s.Key == name, ct);
        var key = ECDsa.Create();
        if (stored is not null)
        {
            key.ImportPkcs8PrivateKey(Convert.FromBase64String(stored.Value), out _);
            return new VapidKey(key);
        }
        key.GenerateKey(ECCurve.NamedCurves.nistP256);
        db.Settings.Add(new AppSetting { Key = name, Value = Convert.ToBase64String(key.ExportPkcs8PrivateKey()) });
        await db.SaveChangesAsync(ct);
        return new VapidKey(key);
    }
}
