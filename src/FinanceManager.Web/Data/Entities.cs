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

    /// <summary>The user's name for the account (e.g. "Urlaub" for a pocket); wins over the bank's.</summary>
    public string? DisplayName { get; set; }

    public AccountKind Kind { get; set; }

    /// <summary>The user chose <see cref="Kind"/>: a new connection does not guess it again.</summary>
    public bool KindChosen { get; set; }

    /// <summary>As the bank states them: ISO 20022 cash account type (<c>CACC</c>, <c>SVGS</c>, ...) and product.</summary>
    public string? CashAccountType { get; set; }
    public string? Product { get; set; }

    /// <summary>Identification other than an IBAN (account number), for accounts the bank gives without one.</summary>
    public string? AccountNumber { get; set; }

    /// <summary>IBAN the user entered for an account the bank gives without one; used to recognise transfers.</summary>
    public string? ManualIban { get; set; }

    public List<Transaction> Transactions { get; set; } = [];

    public decimal? Balance => BalanceMinor / 100m;

    public string Label => DisplayName ?? Name ?? Product ?? "Konto";

    /// <summary>The account's IBAN, from the bank or else the user.</summary>
    public string? OwnIban => Iban ?? ManualIban;

    /// <summary>A first guess from what the bank says; the user can change it.</summary>
    public static AccountKind GuessKind(string? cashAccountType, string? product, string? name)
    {
        // Not "Spar": a pocket may well be called "Sparen".
        var text = $"{product} {name}";
        if (cashAccountType == "SVGS" || text.Contains("Tagesgeld", StringComparison.OrdinalIgnoreCase)) return AccountKind.Savings;
        return text.Contains("Pocket", StringComparison.OrdinalIgnoreCase) ? AccountKind.Pocket : AccountKind.Checking;
    }
}

public enum AccountKind
{
    Checking,
    Pocket,

    /// <summary>Tagesgeld: savings, set apart in the overview.</summary>
    Savings,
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

    /// <summary>Set when this is a transfer between own accounts: the other account. Transfers are neither income
    /// nor expenses (see <see cref="Services.TransferDetector"/>).</summary>
    public int? TransferAccountId { get; set; }
    public Account? TransferAccount { get; set; }

    public int? CategoryId { get; set; }
    public Category? Category { get; set; }

    /// <summary>Who set <see cref="CategoryId"/>; a choice of the user is never overwritten.</summary>
    public CategorySource CategorySource { get; set; }

    /// <summary>Who this really is (see <see cref="Counterparty"/>); null while not recognised.</summary>
    public int? CounterpartyId { get; set; }
    public Counterparty? Counterparty { get; set; }

    /// <summary>What it was for, in readable words; the bank's text stays in <see cref="RemittanceInformation"/>.</summary>
    public string? DisplayPurpose { get; set; }

    /// <summary>Claude was asked for the names (also when it could not tell): not asked again.</summary>
    public bool NamingDone { get; set; }

    /// <summary>The user entered the counterparty (or went back to the bank's): never overwritten.</summary>
    public bool NameByUser { get; set; }

    /// <summary>The user entered the purpose: never overwritten.</summary>
    public bool PurposeByUser { get; set; }

    /// <summary>Claude was not sure about the names: for the user to look at.</summary>
    public bool NamingUnsure { get; set; }

    public decimal Amount => AmountMinor / 100m;

    /// <summary>The counterparty as shown: the recognised one, else as the bank wrote it.</summary>
    public string ShownName => Counterparty?.Name ?? CounterpartyName ?? BankTransactionCode ?? "Unbekannt";

    public string? ShownPurpose => DisplayPurpose ?? RemittanceInformation;
}

/// <summary>A company or person the user exchanges money with, however the bank spells it and whatever IBANs it uses:
/// all EDEKA markets are one.</summary>
public sealed class Counterparty
{
    public int Id { get; set; }
    public required string Name { get; set; }
    /// <summary>A private person, no company: shown with another icon, and a filter of the list.</summary>
    public bool IsPerson { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>A spelling that is known to be a counterparty: further bookings with it get the name at once; Claude is
/// only asked for their purpose.</summary>
public sealed class CounterpartyAlias
{
    public int Id { get; set; }

    /// <summary>See <see cref="Services.CounterpartyKey"/>.</summary>
    public required string Key { get; set; }

    /// <summary>Null for a payment service or a general text ("Kartenzahlung"): behind it are many merchants, each booking is named by itself.</summary>
    public int? CounterpartyId { get; set; }
    public Counterparty? Counterparty { get; set; }

    /// <summary>Set by the user's correction.</summary>
    public bool ByUser { get; set; }
}

/// <summary>What a counterparty was called before the user renamed it or joined it with another: should Claude answer that
/// name again, this one is meant. Says nothing about the bank's spellings (see <see cref="CounterpartyAlias"/>).</summary>
public sealed class FormerName
{
    public int Id { get; set; }

    /// <summary>In lower case.</summary>
    public required string Name { get; set; }

    public int CounterpartyId { get; set; }
    public Counterparty Counterparty { get; set; } = null!;

    /// <summary>The name of another one that was joined with it, not one it had itself.</summary>
    public bool Joined { get; set; }
}

/// <summary>What a recurring payment is for ("Claude-Abo"). The payments themselves are found anew each time (see
/// <see cref="Services.RecurringPayments"/>); this belongs to the one with the same counterparty and the closest amount.</summary>
public sealed class SubscriptionName
{
    public int Id { get; set; }

    /// <summary>See <see cref="Services.CounterpartyKey"/>.</summary>
    public required string CounterpartyKey { get; set; }

    /// <summary>The last amount seen, in cents: follows price changes.</summary>
    public long AmountMinor { get; set; }

    /// <summary>Empty when Claude was asked and could not tell: not asked again.</summary>
    public required string Name { get; set; }

    /// <summary>A more precise guess Claude is not sure about, for the user to look at.</summary>
    public string? Guess { get; set; }

    public bool ByUser { get; set; }
}

public enum CategorySource
{
    None,

    /// <summary>A rule the user made by correcting a booking of the same counterparty.</summary>
    Rule,

    /// <summary>Claude's suggestion.</summary>
    Ai,

    /// <summary>Chosen by the user for this booking.</summary>
    User,

    /// <summary>Claude was asked and found no fitting category; not asked again.</summary>
    Unclear,

    /// <summary>Claude's best guess, for the user to look at (page /review).</summary>
    Guess,
}

/// <summary>What a booking was for (Wohnen, Lebensmittel, ...). The user can rename, add and delete them.</summary>
public sealed class Category
{
    public int Id { get; set; }
    public required string Name { get; set; }

    /// <summary>What belongs here, for Claude; optional.</summary>
    public string? Description { get; set; }

    public int SortOrder { get; set; }

    /// <summary>What may be spent in this category per month, in cents; none if not set.</summary>
    public long? BudgetMinor { get; set; }

    public decimal? Budget => BudgetMinor / 100m;
}

/// <summary>Learnt from a correction: bookings with this counterparty (and direction) get this category without
/// asking Claude.</summary>
public sealed class CategoryRule
{
    public int Id { get; set; }

    /// <summary>The counterparty: its name reduced to letters, else its IBAN (see <see cref="Services.CounterpartyKey"/>).</summary>
    public required string Counterparty { get; set; }

    /// <summary>Money coming in (refunds of a shop) and going out are told apart.</summary>
    public bool Incoming { get; set; }

    public int CategoryId { get; set; }
    public Category Category { get; set; } = null!;

    /// <summary>Shown in the settings: the name as the bank wrote it.</summary>
    public string? Label { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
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

/// <summary>The look back on a month: written once the month's bookings are in (see
/// <see cref="Notifications.ReportService"/>). The figures are worked out when shown; only the text is kept.</summary>
public sealed class MonthlyReport
{
    public int Id { get; set; }

    /// <summary>First day of the month.</summary>
    public DateOnly Month { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>One sentence for the push; null without Claude.</summary>
    public string? Headline { get; set; }

    /// <summary>The app's start date when the text was written; with another one the text may not fit the figures (see
    /// <see cref="Fits"/>).</summary>
    public DateOnly? StartDate { get; set; }

    /// <summary>Whether the text fits the figures shown with this start date: written with the same one, or neither cuts
    /// into the month or those it is compared with.</summary>
    public bool Fits(DateOnly? start)
    {
        var from = Month.AddMonths(-Services.ReportQueries.TrendMonths);
        DateOnly? Effective(DateOnly? s) => s > from ? s : null;
        return Effective(StartDate) == Effective(start);
    }

    /// <summary>Claude's summary, paragraphs separated by blank lines; null without Claude.</summary>
    public string? Summary { get; set; }

    /// <summary>Written with all of the month's bookings: by the worker after the report day's sync, or for an older
    /// month. A report on the month just past written by hand before is written again.</summary>
    public bool Complete { get; set; }

    /// <summary>The push for it went out, or was switched off when it was due; not sent later.</summary>
    public bool Announced { get; set; }
}

public enum PictureKind
{
    Category,
    Counterparty,
    /// <summary>What a booking was for ("Zugticket"), shared by all with the same motif.</summary>
    Motif,
}

/// <summary>A pictogram Claude drew, kept by what it shows: a renamed category gets another, all bookings with one motif
/// share theirs.</summary>
public sealed class Picture
{
    public int Id { get; set; }
    public PictureKind Kind { get; set; }

    /// <summary>The name of what it shows, in lower case.</summary>
    public required string Subject { get; set; }

    /// <summary>Sanitised (see <see cref="Services.Pictures.IconSvg"/>); null while no drawing succeeded.</summary>
    public string? Svg { get; set; }

    /// <summary>Counts the drawings: part of the address, so that browsers may keep each for good.</summary>
    public int Version { get; set; }

    /// <summary>The user wants another one; this one is shown until then.</summary>
    public bool Redraw { get; set; }

    /// <summary>Failed drawings in a row.</summary>
    public int Attempts { get; set; }
    public DateTimeOffset? TriedAt { get; set; }
}

/// <summary>What to draw for a purpose at a counterparty, as Claude answered it.</summary>
public sealed class PurposeMotif
{
    public int Id { get; set; }

    /// <summary>As shown, in lower case.</summary>
    public required string Purpose { get; set; }

    /// <summary>Name in lower case; empty when not recognised.</summary>
    public required string Counterparty { get; set; }

    /// <summary>Empty when the purpose says no more than the counterparty does: its picture is shown.</summary>
    public required string Motif { get; set; }
}
