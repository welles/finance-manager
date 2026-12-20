using System.Net;
using System.Security.Cryptography;
using FinanceManager.Web.Security;
using Microsoft.IdentityModel.Tokens;

namespace FinanceManager.Tests;

public sealed class CloudflareAccessTests
{
    [Fact]
    public async Task Healthz_needs_no_token()
    {
        await using var server = new TestServer(cloudflareAccess: true);
        var response = await server.CreateClient().GetAsync("/healthz");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Request_without_token_is_forbidden()
    {
        await using var server = new TestServer(cloudflareAccess: true);
        var response = await server.CreateClient().GetAsync("/");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Request_with_valid_token_passes()
    {
        await using var server = new TestServer(cloudflareAccess: true);
        var response = await Send(server, TestServer.CreateJwt());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    public static TheoryData<string> InvalidTokens() =>
    [
        TestServer.CreateJwt(audience: "other-app"),
        TestServer.CreateJwt(issuer: "https://evil.cloudflareaccess.com"),
        TestServer.CreateJwt(expires: DateTime.UtcNow.AddHours(-1)),
        TestServer.CreateJwt(key: new RsaSecurityKey(RSA.Create(2048)) { KeyId = "test-key" }),
        "not-a-jwt",
    ];

    [Theory]
    [MemberData(nameof(InvalidTokens))]
    public async Task Request_with_invalid_token_is_forbidden(string token)
    {
        await using var server = new TestServer(cloudflareAccess: true);
        var response = await Send(server, token);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private static Task<HttpResponseMessage> Send(TestServer server, string token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Add(CloudflareAccessMiddleware.Header, token);
        return server.CreateClient().SendAsync(request);
    }
}

public sealed class CloudflareKeyRotationTests
{
    [Fact]
    public async Task Token_with_a_new_kid_passes_after_refreshing_the_keys()
    {
        var rotated = KeyProviderTests.Key("rotated");
        var provider = new RotatingKeyProvider(TestServer.SigningKey, rotated);
        await using var server = new TestServer(cloudflareAccess: true, keyProvider: provider);

        var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Add(CloudflareAccessMiddleware.Header, TestServer.CreateJwt(key: rotated));
        var response = await server.CreateClient().SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(provider.Refreshed);
    }

    [Fact]
    public async Task Missing_signing_keys_answer_service_unavailable()
    {
        await using var server = new TestServer(cloudflareAccess: true, keyProvider: new UnavailableKeyProvider());

        var request = new HttpRequestMessage(HttpMethod.Get, "/");
        request.Headers.Add(CloudflareAccessMiddleware.Header, TestServer.CreateJwt());
        var response = await server.CreateClient().SendAsync(request);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    /// <summary>Knows the new key only after a forced refresh, like the cache right after Cloudflare rotated its keys.</summary>
    private sealed class RotatingKeyProvider(SecurityKey old, SecurityKey rotated) : ICloudflareKeyProvider
    {
        public bool Refreshed { get; private set; }

        public Task<IReadOnlyList<SecurityKey>> GetKeysAsync(bool forceRefresh, CancellationToken ct)
        {
            Refreshed |= forceRefresh;
            return Task.FromResult<IReadOnlyList<SecurityKey>>(Refreshed ? [old, rotated] : [old]);
        }
    }

    private sealed class UnavailableKeyProvider : ICloudflareKeyProvider
    {
        public Task<IReadOnlyList<SecurityKey>> GetKeysAsync(bool forceRefresh, CancellationToken ct) =>
            throw new CloudflareKeysUnavailableException("test");
    }
}
