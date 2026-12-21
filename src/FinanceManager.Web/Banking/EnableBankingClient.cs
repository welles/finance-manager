using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace FinanceManager.Web.Banking;

/// <summary>The parts of the Enable Banking API (account information) the app uses.</summary>
public interface IEnableBankingApi
{
    Task<IReadOnlyList<Aspsp>> GetAspspsAsync(string country, CancellationToken ct);
    Task<StartAuthorizationResponse> StartAuthorizationAsync(StartAuthorizationRequest request, CancellationToken ct);
    Task<SessionResponse> CreateSessionAsync(string code, CancellationToken ct);
    Task<SessionStatus> GetSessionAsync(string sessionId, CancellationToken ct);
    Task DeleteSessionAsync(string sessionId, CancellationToken ct);
    Task<IReadOnlyList<Balance>> GetBalancesAsync(string accountUid, CancellationToken ct);

    /// <summary>All transactions from <paramref name="from"/> on, following continuation keys.</summary>
    Task<IReadOnlyList<BankTransaction>> GetTransactionsAsync(string accountUid, DateOnly from, CancellationToken ct);
}

public sealed class EnableBankingException(HttpStatusCode status, string? code, string message)
    : Exception($"Enable Banking: {(int)status} {code}: {message}")
{
    public HttpStatusCode Status { get; } = status;

    /// <summary>Enable Banking's error code, e.g. <c>EXPIRED_SESSION</c> or <c>ASPSP_RATE_LIMIT_EXCEEDED</c>.</summary>
    public string? Code { get; } = code;

    /// <summary>The consent behind the session ended: only a new authorization helps.</summary>
    public bool SessionGone => Code is "EXPIRED_SESSION" or "REVOKED_SESSION" or "CLOSED_SESSION" or "INVALID_SESSION";
}

public sealed class EnableBankingClient(HttpClient http, IOptions<EnableBankingOptions> options, TimeProvider time) : IEnableBankingApi
{
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromHours(1);
    private const int MaxPages = 200;

    private readonly Lock _tokenLock = new();
    private RsaSecurityKey? _key;
    private string? _token;
    private DateTimeOffset _tokenExpires;

    public async Task<IReadOnlyList<Aspsp>> GetAspspsAsync(string country, CancellationToken ct) =>
        (await SendAsync<AspspList>(HttpMethod.Get, $"aspsps?country={Uri.EscapeDataString(country)}&psu_type=personal&service=AIS", null, ct)).Aspsps;

    public Task<StartAuthorizationResponse> StartAuthorizationAsync(StartAuthorizationRequest request, CancellationToken ct) =>
        SendAsync<StartAuthorizationResponse>(HttpMethod.Post, "auth", request, ct);

    public Task<SessionResponse> CreateSessionAsync(string code, CancellationToken ct) =>
        SendAsync<SessionResponse>(HttpMethod.Post, "sessions", new CreateSessionRequest(code), ct);

    public Task<SessionStatus> GetSessionAsync(string sessionId, CancellationToken ct) =>
        SendAsync<SessionStatus>(HttpMethod.Get, $"sessions/{Uri.EscapeDataString(sessionId)}", null, ct);

    public async Task DeleteSessionAsync(string sessionId, CancellationToken ct) =>
        await SendAsync<JsonElement>(HttpMethod.Delete, $"sessions/{Uri.EscapeDataString(sessionId)}", null, ct);

    public async Task<IReadOnlyList<Balance>> GetBalancesAsync(string accountUid, CancellationToken ct) =>
        (await SendAsync<BalanceList>(HttpMethod.Get, $"accounts/{Uri.EscapeDataString(accountUid)}/balances", null, ct)).Balances;

    public async Task<IReadOnlyList<BankTransaction>> GetTransactionsAsync(string accountUid, DateOnly from, CancellationToken ct)
    {
        var result = new List<BankTransaction>();
        string? continuation = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var path = $"accounts/{Uri.EscapeDataString(accountUid)}/transactions?date_from={from:yyyy-MM-dd}&strategy=longest";
            if (continuation is not null) path += "&continuation_key=" + Uri.EscapeDataString(continuation);
            var response = await SendAsync<TransactionPage>(HttpMethod.Get, path, null, ct);
            foreach (var raw in response.Transactions)
            {
                var transaction = raw.Deserialize<BankTransaction>(EnableBankingJson.Options)
                    ?? throw new JsonException("Empty transaction");
                result.Add(transaction with { Raw = raw.GetRawText() });
            }
            continuation = response.ContinuationKey;
            if (string.IsNullOrEmpty(continuation)) return result;
        }
        throw new InvalidOperationException($"More than {MaxPages} pages of transactions; giving up.");
    }

    private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, new Uri(new Uri(options.Value.BaseUrl.TrimEnd('/') + "/"), path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", GetToken());
        if (body is not null) request.Content = JsonContent.Create(body, body.GetType(), options: EnableBankingJson.Options);

        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            var (code, message) = ParseError(text);
            throw new EnableBankingException(response.StatusCode, code, message ?? response.ReasonPhrase ?? "request failed");
        }
        return await response.Content.ReadFromJsonAsync<T>(EnableBankingJson.Options, ct)
            ?? throw new JsonException($"Empty response from {path}");
    }

    private static (string? Code, string? Message) ParseError(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            string? Get(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            return (Get("error") ?? Get("code"), Get("message") ?? Get("detail"));
        }
        catch (JsonException)
        {
            return (null, text.Length > 300 ? text[..300] : text);
        }
    }

    /// <summary>An RS256 JWT signed with the application's key, reused until shortly before it expires.</summary>
    internal string GetToken()
    {
        lock (_tokenLock)
        {
            var now = time.GetUtcNow();
            if (_token is not null && now < _tokenExpires - TimeSpan.FromMinutes(5)) return _token;

            var o = options.Value;
            if (!o.IsConfigured) throw new InvalidOperationException("Enable Banking is not configured (EnableBanking__ApplicationId and EnableBanking__PrivateKey/PrivateKeyPath).");
            _key ??= LoadKey(o);
            _tokenExpires = now + TokenLifetime;
            _token = new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(new SecurityTokenDescriptor
            {
                Issuer = "enablebanking.com",
                Audience = "api.enablebanking.com",
                IssuedAt = now.UtcDateTime,
                Expires = _tokenExpires.UtcDateTime,
                TokenType = "JWT",
                SigningCredentials = new SigningCredentials(_key, SecurityAlgorithms.RsaSha256),
            });
            return _token;
        }
    }

    private static RsaSecurityKey LoadKey(EnableBankingOptions o)
    {
        var pem = !string.IsNullOrWhiteSpace(o.PrivateKey) ? o.PrivateKey : File.ReadAllText(o.PrivateKeyPath!);
        var rsa = RSA.Create();
        rsa.ImportFromPem(pem.Replace("\\n", "\n"));
        return new RsaSecurityKey(rsa) { KeyId = o.ApplicationId };
    }
}
