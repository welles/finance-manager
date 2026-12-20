using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using FinanceManager.Web.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.Tokens;

namespace FinanceManager.Tests;

public sealed class KeyProviderTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 6, 15, 10, 0, 0, TimeSpan.Zero));
    private readonly JwksHandler _handler = new();
    private readonly CloudflareKeyProvider _provider;

    public KeyProviderTests()
    {
        _provider = new CloudflareKeyProvider(
            new HttpClient(_handler),
            Options.Create(new CloudflareAccessOptions { TeamDomain = TestServer.TeamDomain, Audience = TestServer.Audience }),
            _time,
            NullLogger<CloudflareKeyProvider>.Instance);
    }

    [Fact]
    public async Task Fetches_the_team_jwks_and_parses_its_keys()
    {
        _handler.Keys = [Key("a")];
        var keys = await _provider.GetKeysAsync(false, default);
        Assert.Equal("a", Assert.Single(keys).KeyId);
        Assert.Equal($"https://{TestServer.TeamDomain}/cdn-cgi/access/certs", _handler.LastUrl);
    }

    [Fact]
    public async Task Cached_keys_are_reused_until_they_expire()
    {
        _handler.Keys = [Key("a")];
        await _provider.GetKeysAsync(false, default);
        _time.Advance(CloudflareKeyProvider.CacheFor - TimeSpan.FromSeconds(1));
        await _provider.GetKeysAsync(false, default);
        Assert.Equal(1, _handler.Requests);

        _handler.Keys = [Key("b")];
        _time.Advance(TimeSpan.FromSeconds(1));
        var keys = await _provider.GetKeysAsync(false, default);
        Assert.Equal(2, _handler.Requests);
        Assert.Equal("b", Assert.Single(keys).KeyId);
    }

    [Fact]
    public async Task Forced_refresh_is_throttled()
    {
        _handler.Keys = [Key("a")];
        await _provider.GetKeysAsync(false, default);
        await _provider.GetKeysAsync(true, default);
        Assert.Equal(1, _handler.Requests);

        _time.Advance(CloudflareKeyProvider.MinRefreshInterval + TimeSpan.FromSeconds(1));
        await _provider.GetKeysAsync(true, default);
        Assert.Equal(2, _handler.Requests);
    }

    [Fact]
    public async Task Failed_fetch_keeps_the_cached_keys_and_retries_throttled()
    {
        _handler.Keys = [Key("a")];
        await _provider.GetKeysAsync(false, default);
        _handler.Fail = true;
        _time.Advance(CloudflareKeyProvider.CacheFor);

        Assert.Equal("a", Assert.Single(await _provider.GetKeysAsync(false, default)).KeyId);
        Assert.Equal("a", Assert.Single(await _provider.GetKeysAsync(false, default)).KeyId);
        Assert.Equal(2, _handler.Requests);

        _handler.Fail = false;
        _handler.Keys = [Key("b")];
        _time.Advance(CloudflareKeyProvider.MinRefreshInterval);
        Assert.Equal("b", Assert.Single(await _provider.GetKeysAsync(false, default)).KeyId);
    }

    [Fact]
    public async Task Without_any_keys_a_failed_fetch_throws_unavailable()
    {
        _handler.Fail = true;
        await Assert.ThrowsAsync<CloudflareKeysUnavailableException>(() => _provider.GetKeysAsync(false, default));
        await Assert.ThrowsAsync<CloudflareKeysUnavailableException>(() => _provider.GetKeysAsync(false, default));
        Assert.Equal(1, _handler.Requests);
    }

    [Fact]
    public async Task Invalid_jwks_counts_as_failed_fetch()
    {
        _handler.Body = "not json";
        await Assert.ThrowsAsync<CloudflareKeysUnavailableException>(() => _provider.GetKeysAsync(false, default));
    }

    internal static RsaSecurityKey Key(string kid) => new(RSA.Create(2048)) { KeyId = kid };

    internal static string Jwks(IEnumerable<RsaSecurityKey> keys) => JsonSerializer.Serialize(new
    {
        keys = keys.Select(k =>
        {
            var p = k.Rsa.ExportParameters(false);
            return new { kty = "RSA", use = "sig", alg = "RS256", kid = k.KeyId, n = Base64UrlEncoder.Encode(p.Modulus), e = Base64UrlEncoder.Encode(p.Exponent) };
        }),
    });

    private sealed class JwksHandler : HttpMessageHandler
    {
        public IReadOnlyList<RsaSecurityKey> Keys { get; set; } = [];
        public string? Body { get; set; }
        public bool Fail { get; set; }
        public int Requests { get; private set; }
        public string? LastUrl { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            LastUrl = request.RequestUri?.ToString();
            return Task.FromResult(Fail
                ? new HttpResponseMessage(HttpStatusCode.BadGateway)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Body ?? Jwks(Keys)) });
        }
    }
}
