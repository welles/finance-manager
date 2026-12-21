using System.Net;
using FinanceManager.Web.Banking;

namespace FinanceManager.Tests;

/// <summary>Enable Banking as the tests want it: one C24 bank, scripted sessions, balances and transactions.</summary>
public sealed class FakeBank : IEnableBankingApi
{
    public List<Aspsp> Aspsps { get; } = [new("C24 Bank", "DE", 15552000, ["personal"]), new("Other Bank", "DE", null, ["personal"])];
    public List<StartAuthorizationRequest> Authorizations { get; } = [];
    public List<string> DeletedSessions { get; } = [];
    public List<(string Uid, DateOnly From)> TransactionRequests { get; } = [];

    /// <summary>Accounts of the next session.</summary>
    public List<SessionAccount> SessionAccounts { get; set; } =
        [new("uid-1", "hash-1", new AccountIdentification("DE89370400440532013000"), "Girokonto", null, "EUR")];

    public DateTimeOffset SessionValidUntil { get; set; } = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
    public string SessionStatusValue { get; set; } = "AUTHORIZED";
    public Dictionary<string, List<BankTransaction>> Transactions { get; } = [];
    public Dictionary<string, List<Balance>> Balances { get; } = [];
    public Exception? FailWith { get; set; }

    /// <summary>Returns all transactions regardless of the requested start date, as some banks do.</summary>
    public bool IgnoreFrom { get; set; }
    private int _sessions;

    public Task<IReadOnlyList<Aspsp>> GetAspspsAsync(string country, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Aspsp>>(Aspsps.Where(a => a.Country == country).ToList());

    public Task<StartAuthorizationResponse> StartAuthorizationAsync(StartAuthorizationRequest request, CancellationToken ct)
    {
        Authorizations.Add(request);
        return Task.FromResult(new StartAuthorizationResponse("https://bank.example/login?state=" + request.State, "auth-1"));
    }

    public Task<SessionResponse> CreateSessionAsync(string code, CancellationToken ct)
    {
        if (code == "bad") throw new EnableBankingException(HttpStatusCode.BadRequest, "WRONG_CODE", "bad code");
        if (code == "timeout") throw new TaskCanceledException("timeout");
        if (code == "unreachable") throw new HttpRequestException("unreachable");
        _sessions++;
        return Task.FromResult(new SessionResponse($"session-{_sessions}", SessionAccounts, new AspspRef("C24 Bank", "DE"),
            new AuthorizationAccess(SessionValidUntil)));
    }

    public Task<SessionStatus> GetSessionAsync(string sessionId, CancellationToken ct) =>
        Task.FromResult(new SessionStatus(SessionStatusValue, new AuthorizationAccess(SessionValidUntil)));

    public Task DeleteSessionAsync(string sessionId, CancellationToken ct)
    {
        DeletedSessions.Add(sessionId);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<Balance>> GetBalancesAsync(string accountUid, CancellationToken ct)
    {
        if (FailWith is not null) throw FailWith;
        return Task.FromResult<IReadOnlyList<Balance>>(Balances.GetValueOrDefault(accountUid) ?? []);
    }

    public Task<IReadOnlyList<BankTransaction>> GetTransactionsAsync(string accountUid, DateOnly from, CancellationToken ct)
    {
        if (FailWith is not null) throw FailWith;
        TransactionRequests.Add((accountUid, from));
        return Task.FromResult<IReadOnlyList<BankTransaction>>(
            (Transactions.GetValueOrDefault(accountUid) ?? []).Where(t => IgnoreFrom || (t.BookingDate ?? t.ValueDate ?? from) >= from).ToList());
    }

    public static BankTransaction Debit(string? reference, string amount, string date, string? creditor = null, string status = "BOOK",
        params string[] remittance) =>
        new(reference, null, new Money("EUR", amount), "DBIT", status, DateOnly.Parse(date), DateOnly.Parse(date), null,
            creditor is null ? null : new Party(creditor), new AccountIdentification("DE02120300000000202051"), null, null,
            remittance.Length == 0 ? null : remittance, null) { Raw = "{}" };

    public static BankTransaction Credit(string? reference, string amount, string date, string? debtor = null, string status = "BOOK") =>
        new(reference, null, new Money("EUR", amount), "CRDT", status, DateOnly.Parse(date), DateOnly.Parse(date), null,
            null, null, debtor is null ? null : new Party(debtor), new AccountIdentification("DE12500105170648489890"), null, null) { Raw = "{}" };
}
