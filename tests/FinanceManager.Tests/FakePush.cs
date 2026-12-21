using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FinanceManager.Web.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace FinanceManager.Tests;

/// <summary>A browser's side of Web Push: its key pair and auth secret, and the decryption of RFC 8291.</summary>
public sealed class FakeBrowser : IDisposable
{
    private readonly ECDiffieHellman _key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
    private readonly byte[] _auth = RandomNumberGenerator.GetBytes(16);

    public string Endpoint { get; } = $"https://push.example.net/send/{Guid.NewGuid():N}";
    public string P256dh => Base64UrlEncoder.Encode(WebPushCrypto.PublicKeyBytes(_key.ExportParameters(false)));
    public string Auth => Base64UrlEncoder.Encode(_auth);

    public const string AndroidChrome =
        "Mozilla/5.0 (Linux; Android 15; Pixel 9) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Mobile Safari/537.36";

    public static byte[] Decrypt(byte[] body, ECDiffieHellman uaKey, byte[] authSecret)
    {
        var salt = body[..16];
        var idLength = body[20];
        var asPublic = body[21..(21 + idLength)];
        var encrypted = body[(21 + idLength)..];
        var uaPublic = WebPushCrypto.PublicKeyBytes(uaKey.ExportParameters(false));

        using var server = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = asPublic[1..33], Y = asPublic[33..] },
        });
        var ecdh = uaKey.DeriveRawSecretAgreement(server.PublicKey);
        var ikm = HKDF.DeriveKey(HashAlgorithmName.SHA256, ecdh, 32, authSecret, [.. "WebPush: info\0"u8, .. uaPublic, .. asPublic]);
        var cek = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 16, salt, "Content-Encoding: aes128gcm\0"u8.ToArray());
        var nonce = HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 12, salt, "Content-Encoding: nonce\0"u8.ToArray());
        var plain = new byte[encrypted.Length - 16];
        using (var aes = new AesGcm(cek, 16)) aes.Decrypt(nonce, encrypted[..^16], encrypted[^16..], plain);
        var end = Array.LastIndexOf(plain, (byte)0x02);
        Assert.True(end >= 0, "Missing padding delimiter of the last record");
        return plain[..end];
    }

    public JsonElement Decrypt(byte[] body) => JsonDocument.Parse(Decrypt(body, _key, _auth)).RootElement;

    public void Dispose() => _key.Dispose();
}

/// <summary>The push service of the browser vendor: records what the server sends, answers as told.</summary>
public sealed class FakePushService : HttpMessageHandler
{
    public sealed record Received(Uri Endpoint, byte[] Body, string Authorization, string? Ttl, string? Urgency, string ContentEncoding);

    public List<Received> Requests { get; } = [];

    /// <summary>Status per endpoint; 201 Created otherwise.</summary>
    public Dictionary<string, HttpStatusCode> Status { get; } = [];

    /// <summary>Runs while a message is "in flight", before the push service answers.</summary>
    public Func<Task>? WhileSending { get; set; }

    public static Action<IServiceCollection> Install(FakePushService push) =>
        s => s.AddHttpClient(WebPushClient.Name).ConfigurePrimaryHttpMessageHandler(() => push);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        lock (Requests)
        {
            Requests.Add(new Received(request.RequestUri!, request.Content!.ReadAsByteArrayAsync(ct).Result,
                request.Headers.GetValues("Authorization").Single(),
                request.Headers.TryGetValues("TTL", out var ttl) ? ttl.Single() : null,
                request.Headers.TryGetValues("Urgency", out var urgency) ? urgency.Single() : null,
                string.Join(",", request.Content.Headers.ContentEncoding)));
        }
        await Task.Yield();
        if (WhileSending is { } whileSending) await whileSending();
        var status = Status.GetValueOrDefault(request.RequestUri!.ToString(), HttpStatusCode.Created);
        return new HttpResponseMessage(status) { Content = new StringContent(status == HttpStatusCode.Created ? "" : "push service says no") };
    }

    /// <summary>Checks the VAPID header (RFC 8292) and returns its claims.</summary>
    public static JsonElement VerifyVapid(string authorization, string expectedPublicKey)
    {
        var parts = authorization["vapid ".Length..].Split(", ").Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);
        Assert.Equal(expectedPublicKey, parts["k"]);
        var token = parts["t"].Split('.');
        Assert.Equal("""{"typ":"JWT","alg":"ES256"}""", Base64UrlEncoder.Decode(token[0]));
        var k = Base64UrlEncoder.DecodeBytes(parts["k"]);
        using var key = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = k[1..33], Y = k[33..] } });
        Assert.True(key.VerifyData(Encoding.ASCII.GetBytes(token[0] + "." + token[1]), Base64UrlEncoder.DecodeBytes(token[2]), HashAlgorithmName.SHA256),
            "VAPID signature invalid");
        return JsonDocument.Parse(Base64UrlEncoder.Decode(token[1])).RootElement;
    }
}
