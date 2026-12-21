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

    /// <summary>Start of the current run of failed syncs; null after a successful one.</summary>
    public DateTimeOffset? FailingSince { get; set; }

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

/// <summary>A browser (usually the installed PWA on a phone) that receives Web Push notifications.</summary>
public sealed class PushSubscription
{
    public int Id { get; set; }

    /// <summary>URL of the browser vendor's push service for this browser.</summary>
    public required string Endpoint { get; set; }

    /// <summary>The browser's P-256 public key (uncompressed point, base64url).</summary>
    public required string P256dh { get; set; }

    /// <summary>The browser's authentication secret (base64url).</summary>
    public required string Auth { get; set; }

    /// <summary>Readable device description, e.g. "Chrome auf Android".</summary>
    public required string Device { get; set; }

    /// <summary>Origin of the app when the browser subscribed; the contact (<c>sub</c>) in the VAPID token.</summary>
    public required string Origin { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public DateTimeOffset? LastSuccessAt { get; set; }
    public string? LastError { get; set; }
}

/// <summary>A message to the user: sent as push and kept in the app.</summary>
public sealed class Notification
{
    public int Id { get; set; }

    /// <summary>What the message is about; a message whose key exists already is not sent again.</summary>
    public string? Key { get; set; }

    public required string Title { get; set; }
    public required string Body { get; set; }

    /// <summary>Page of the app the message leads to, relative to the root.</summary>
    public string? Url { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ReadAt { get; set; }

    /// <summary>Not yet delivered to any device because the push failed; sent again by the reminder check.</summary>
    public bool PushPending { get; set; }
}

/// <summary>Values the app generates and keeps itself, such as its VAPID key.</summary>
public sealed class AppSetting
{
    public required string Key { get; set; }
    public required string Value { get; set; }
}
