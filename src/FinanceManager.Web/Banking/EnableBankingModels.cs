using System.Text.Json;
using System.Text.Json.Serialization;

namespace FinanceManager.Web.Banking;

// Request and response shapes of the Enable Banking API (snake_case on the wire), reduced to the fields we use.

public sealed record Aspsp(string Name, string Country, int? MaximumConsentValidity, IReadOnlyList<string>? PsuTypes);

internal sealed record AspspList(IReadOnlyList<Aspsp> Aspsps);

public sealed record AspspRef(string Name, string Country);

public sealed record AuthorizationAccess(DateTimeOffset ValidUntil);

public sealed record StartAuthorizationRequest(
    AuthorizationAccess Access, AspspRef Aspsp, string State, string RedirectUrl, string PsuType = "personal", string? Language = "de");

public sealed record StartAuthorizationResponse(string Url, string? AuthorizationId);

internal sealed record CreateSessionRequest(string Code);

/// <summary>An account as Enable Banking names it: IBAN, or another identification (e.g. the account number of a
/// savings account that has no IBAN of its own).</summary>
public sealed record AccountIdentification(string? Iban, GenericIdentification? Other = null);

public sealed record GenericIdentification(string? Identification, string? SchemeName);

public sealed record SessionAccount(
    string Uid, string? IdentificationHash, AccountIdentification? AccountId, string? Name, string? Product, string? Currency,
    string? CashAccountType = null, string? Details = null);

public sealed record SessionResponse(string SessionId, IReadOnlyList<SessionAccount> Accounts, AspspRef Aspsp, AuthorizationAccess Access);

public sealed record SessionStatus(string Status, AuthorizationAccess? Access);

public sealed record Money(string Currency, [property: JsonPropertyName("amount")] string Value)
{
    public long ToMinor() => (long)Math.Round(decimal.Parse(Value, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture) * 100m);
}

public sealed record Balance(string? Name, Money BalanceAmount, string? BalanceType, DateTimeOffset? LastChangeDateTime, DateOnly? ReferenceDate);

internal sealed record BalanceList(IReadOnlyList<Balance> Balances);

public sealed record Party(string? Name);

public sealed record BankTransactionCode(string? Description, string? Code, string? SubCode);

public sealed record BankTransaction(
    string? EntryReference,
    string? TransactionId,
    Money TransactionAmount,
    string? CreditDebitIndicator,
    string? Status,
    DateOnly? BookingDate,
    DateOnly? ValueDate,
    DateOnly? TransactionDate,
    Party? Creditor,
    AccountIdentification? CreditorAccount,
    Party? Debtor,
    AccountIdentification? DebtorAccount,
    IReadOnlyList<string>? RemittanceInformation,
    BankTransactionCode? BankTransactionCode)
{
    /// <summary>The transaction exactly as received, for storage.</summary>
    [JsonIgnore]
    public string? Raw { get; init; }

    public bool IsDebit => string.Equals(CreditDebitIndicator, "DBIT", StringComparison.OrdinalIgnoreCase);
}

internal sealed record TransactionPage(IReadOnlyList<JsonElement> Transactions, string? ContinuationKey);

internal static class EnableBankingJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}
