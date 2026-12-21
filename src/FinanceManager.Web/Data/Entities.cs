namespace FinanceManager.Web.Data;

/// <summary>A consent at the bank through Enable Banking: one session, valid until the bank's consent ends.</summary>
public sealed class BankConnection
{
    public int Id { get; set; }
    public required string AspspName { get; set; }
    public required string AspspCountry { get; set; }

    /// <summary>Enable Banking session; null while the authorization is still pending.</summary>
    public string? SessionId { get; set; }

    /// <summary>Random value sent along with the authorization and checked in the callback.</summary>
    public required string State { get; set; }

    public ConnectionStatus Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ValidUntil { get; set; }
    public DateTimeOffset? LastSyncAt { get; set; }
    public string? LastSyncError { get; set; }

    public List<Account> Accounts { get; set; } = [];
}

public enum ConnectionStatus
{
    Pending,
    Active,
    Expired,
    Revoked,
    Failed,
}

/// <summary>A bank account; kept across connections (matched by its identification hash), so a renewed consent
/// continues the same transaction history.</summary>
public sealed class Account
{
    public int Id { get; set; }

    /// <summary>Stable over sessions (Enable Banking's <c>identification_hash</c>).</summary>
    public required string IdentificationHash { get; set; }

    /// <summary>Enable Banking's account id of the current session; changes with every new connection.</summary>
    public string? Uid { get; set; }

    public int? ConnectionId { get; set; }
    public BankConnection? Connection { get; set; }

    public string? Iban { get; set; }
    public string? Name { get; set; }
    public required string Currency { get; set; }

    /// <summary>Latest balance in minor units (cents).</summary>
    public long? BalanceMinor { get; set; }
    public string? BalanceType { get; set; }
    public DateTimeOffset? BalanceAt { get; set; }

    public List<Transaction> Transactions { get; set; } = [];

    public decimal? Balance => BalanceMinor / 100m;
}

public sealed class Transaction
{
    public int Id { get; set; }
    public int AccountId { get; set; }
    public Account Account { get; set; } = null!;

    /// <summary>Unique per account: the bank's entry reference, else a hash of the transaction's content.</summary>
    public required string ExternalId { get; set; }

    public TransactionStatus Status { get; set; }

    /// <summary>Signed amount in minor units (cents): negative for debits.</summary>
    public long AmountMinor { get; set; }
    public required string Currency { get; set; }

    public DateOnly BookingDate { get; set; }
    public DateOnly? ValueDate { get; set; }

    /// <summary>The other party: creditor for debits, debtor for credits.</summary>
    public string? CounterpartyName { get; set; }
    public string? CounterpartyIban { get; set; }

    public string? RemittanceInformation { get; set; }
    public string? BankTransactionCode { get; set; }

    /// <summary>The transaction as Enable Banking returned it, for later reprocessing.</summary>
    public string? RawJson { get; set; }

    public DateTimeOffset ImportedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public decimal Amount => AmountMinor / 100m;
}

public enum TransactionStatus
{
    Booked,
    Pending,
}
