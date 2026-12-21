using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FinanceManager.Web.Banking;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace FinanceManager.Tests;

public sealed class EnableBankingClientTests
{
    private const string AppId = "11111111-2222-3333-4444-555555555555";
    private static readonly RSA Rsa = RSA.Create(2048);

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 6, 15, 10, 0, 0, TimeSpan.Zero));
    private readonly StubHandler _handler = new();
    private readonly EnableBankingClient _client;

    public EnableBankingClientTests()
    {
        _client = new EnableBankingClient(
            new HttpClient(_handler),
            Options.Create(new EnableBankingOptions { ApplicationId = AppId, PrivateKey = Rsa.ExportPkcs8PrivateKeyPem() }),
            _time);
    }

    [Fact]
    public async Task Requests_carry_an_rs256_jwt_for_the_application()
    {
        _handler.Respond("""{"aspsps":[]}""");
        await _client.GetAspspsAsync("DE", default);

        var request = Assert.Single(_handler.Requests);
        Assert.Equal("Bearer", request.Authorization?.Scheme);
        var jwt = new JsonWebToken(request.Authorization!.Parameter);
        Assert.Equal("RS256", jwt.Alg);
        Assert.Equal("JWT", jwt.Typ);
        Assert.Equal(AppId, jwt.Kid);
        Assert.Equal("enablebanking.com", jwt.Issuer);
        Assert.Equal(["api.enablebanking.com"], jwt.Audiences);
        Assert.Equal(_time.GetUtcNow().UtcDateTime, jwt.IssuedAt);
        Assert.Equal(_time.GetUtcNow().AddHours(1).UtcDateTime, jwt.ValidTo);

        var validation = await new JsonWebTokenHandler().ValidateTokenAsync(jwt.EncodedToken, new TokenValidationParameters
        {
            ValidIssuer = "enablebanking.com",
            ValidAudience = "api.enablebanking.com",
            IssuerSigningKey = new RsaSecurityKey(Rsa.ExportParameters(false)),
            ValidateLifetime = false,
        });
        Assert.True(validation.IsValid);
    }

    [Fact]
    public async Task Token_is_reused_and_renewed_before_it_expires()
    {
        _handler.Respond("""{"aspsps":[]}""", """{"aspsps":[]}""", """{"aspsps":[]}""");
        await _client.GetAspspsAsync("DE", default);
        _time.Advance(TimeSpan.FromMinutes(50));
        await _client.GetAspspsAsync("DE", default);
        _time.Advance(TimeSpan.FromMinutes(6));
        await _client.GetAspspsAsync("DE", default);

        var tokens = _handler.Requests.Select(r => r.Authorization!.Parameter).ToList();
        Assert.Equal(tokens[0], tokens[1]);
        Assert.NotEqual(tokens[1], tokens[2]);
    }

    [Fact]
    public async Task Aspsps_are_parsed()
    {
        _handler.Respond("""{"aspsps":[{"name":"C24 Bank","country":"DE","maximum_consent_validity":15552000,"psu_types":["personal"],"beta":false}]}""");
        var aspsp = Assert.Single(await _client.GetAspspsAsync("DE", default));
        Assert.Equal("C24 Bank", aspsp.Name);
        Assert.Equal(15552000, aspsp.MaximumConsentValidity);
        Assert.Equal("https://api.enablebanking.com/aspsps?country=DE&psu_type=personal&service=AIS", _handler.Requests[0].Url);
    }

    [Fact]
    public async Task Start_authorization_sends_snake_case()
    {
        _handler.Respond("""{"url":"https://bank.example/auth","authorization_id":"a1"}""");
        var response = await _client.StartAuthorizationAsync(new StartAuthorizationRequest(
            new AuthorizationAccess(new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero)),
            new AspspRef("C24 Bank", "DE"), "state-1", "https://finance.example/bank/callback"), default);

        Assert.Equal("https://bank.example/auth", response.Url);
        using var body = JsonDocument.Parse(_handler.Requests[0].Body!);
        Assert.Equal("2026-12-12T10:00:00+00:00", body.RootElement.GetProperty("access").GetProperty("valid_until").GetString());
        Assert.Equal("C24 Bank", body.RootElement.GetProperty("aspsp").GetProperty("name").GetString());
        Assert.Equal("https://finance.example/bank/callback", body.RootElement.GetProperty("redirect_url").GetString());
        Assert.Equal("personal", body.RootElement.GetProperty("psu_type").GetString());
        Assert.Equal("state-1", body.RootElement.GetProperty("state").GetString());
    }

    [Fact]
    public async Task Session_is_parsed()
    {
        _handler.Respond("""
            {"session_id":"s1","aspsp":{"name":"C24 Bank","country":"DE"},"psu_type":"personal",
             "access":{"valid_until":"2026-12-12T10:00:00.000000+00:00"},
             "accounts":[{"uid":"u1","identification_hash":"h1","account_id":{"iban":"DE00123"},"name":"Girokonto","currency":"EUR"}]}
            """);
        var session = await _client.CreateSessionAsync("code-1", default);
        Assert.Equal("s1", session.SessionId);
        Assert.Equal(new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero), session.Access.ValidUntil);
        var account = Assert.Single(session.Accounts);
        Assert.Equal(("u1", "h1", "DE00123", "EUR"), (account.Uid, account.IdentificationHash, account.AccountId?.Iban, account.Currency));
        Assert.Equal("""{"code":"code-1"}""", _handler.Requests[0].Body);
    }

    [Fact]
    public async Task Transactions_follow_continuation_keys_and_keep_the_raw_json()
    {
        _handler.Respond(
            """{"transactions":[{"entry_reference":"r1","transaction_amount":{"currency":"EUR","amount":"12.34"},"credit_debit_indicator":"DBIT","status":"BOOK","booking_date":"2026-06-01","creditor":{"name":"Shop"},"remittance_information":["a","b"]}],"continuation_key":"k1"}""",
            """{"transactions":[],"continuation_key":"k2"}""",
            """{"transactions":[{"entry_reference":"r2","transaction_amount":{"currency":"EUR","amount":"1000.00"},"credit_debit_indicator":"CRDT","status":"BOOK","booking_date":"2026-06-02"}],"continuation_key":null}""");

        var transactions = await _client.GetTransactionsAsync("u1", new DateOnly(2026, 5, 1), default);

        Assert.Equal(["r1", "r2"], transactions.Select(t => t.EntryReference));
        var first = transactions[0];
        Assert.True(first.IsDebit);
        Assert.Equal(1234, first.TransactionAmount.ToMinor());
        Assert.Equal("Shop", first.Creditor?.Name);
        Assert.Equal(["a", "b"], first.RemittanceInformation);
        Assert.Contains("\"entry_reference\":\"r1\"", first.Raw);
        Assert.Equal(
            [
                "https://api.enablebanking.com/accounts/u1/transactions?date_from=2026-05-01&strategy=longest",
                "https://api.enablebanking.com/accounts/u1/transactions?date_from=2026-05-01&strategy=longest&continuation_key=k1",
                "https://api.enablebanking.com/accounts/u1/transactions?date_from=2026-05-01&strategy=longest&continuation_key=k2",
            ],
            _handler.Requests.Select(r => r.Url));
    }

    [Fact]
    public async Task Errors_carry_the_code()
    {
        _handler.Respond(HttpStatusCode.UnprocessableEntity, """{"code":422,"message":"Session expired","error":"EXPIRED_SESSION"}""");
        var e = await Assert.ThrowsAsync<EnableBankingException>(() => _client.GetBalancesAsync("u1", default));
        Assert.Equal("EXPIRED_SESSION", e.Code);
        Assert.True(e.SessionGone);
        Assert.Contains("Session expired", e.Message);
    }

    [Fact]
    public async Task Missing_configuration_is_reported()
    {
        var client = new EnableBankingClient(new HttpClient(_handler), Options.Create(new EnableBankingOptions()), _time);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetAspspsAsync("DE", default));
        Assert.Empty(_handler.Requests);
    }

    internal sealed record Sent(string Url, AuthenticationHeader? Authorization, string? Body);

    internal sealed record AuthenticationHeader(string Scheme, string? Parameter);

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode, string)> _responses = new();
        public List<Sent> Requests { get; } = [];

        public void Respond(params string[] bodies)
        {
            foreach (var body in bodies) _responses.Enqueue((HttpStatusCode.OK, body));
        }

        public void Respond(HttpStatusCode status, string body) => _responses.Enqueue((status, body));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var auth = request.Headers.Authorization;
            Requests.Add(new Sent(
                request.RequestUri!.ToString(),
                auth is null ? null : new AuthenticationHeader(auth.Scheme, auth.Parameter),
                request.Content is null ? null : await request.Content.ReadAsStringAsync(ct)));
            var (status, body) = _responses.Dequeue();
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
