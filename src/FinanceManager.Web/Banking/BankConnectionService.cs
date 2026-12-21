using System.Security.Cryptography;
using FinanceManager.Web.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace FinanceManager.Web.Banking;

/// <summary>Links the bank account through Enable Banking: starts the authorization at the bank and turns the
/// callback into an active connection with its accounts.</summary>
public sealed class BankConnectionService(
    IDbContextFactory<AppDbContext> dbFactory,
    IEnableBankingApi api,
    IOptions<EnableBankingOptions> options,
    TimeProvider time,
    ILogger<BankConnectionService> log)
{
    /// <summary>Upper bound for a consent, should a bank not state its own.</summary>
    internal static readonly TimeSpan DefaultConsentValidity = TimeSpan.FromDays(180);

    public bool IsConfigured => options.Value.IsConfigured;

    /// <summary>The newest connection that is not merely pending, with its accounts.</summary>
    public async Task<BankConnection?> GetCurrentAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.Connections.AsNoTracking()
            .Include(c => c.Accounts)
            .Where(c => c.Status != ConnectionStatus.Pending && c.Status != ConnectionStatus.Failed)
            .OrderByDescending(c => c.Id)
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>Starts the authorization; returns the URL of the bank's login to send the browser to.</summary>
    public async Task<string> StartAsync(string redirectUrl, CancellationToken ct = default)
    {
        var aspsp = await FindAspspAsync(ct);
        var now = time.GetUtcNow();
        var validity = aspsp.MaximumConsentValidity is > 0 and var seconds
            ? TimeSpan.FromSeconds(seconds)
            : DefaultConsentValidity;
        // A minute short of the maximum, so clock differences do not get the request refused.
        var validUntil = now + validity - TimeSpan.FromMinutes(1);
        var state = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        // Authorizations never finished are of no use after a day.
        await db.Connections.Where(c => c.Status == ConnectionStatus.Pending && c.CreatedAt < now - TimeSpan.FromDays(1))
            .ExecuteDeleteAsync(ct);
        db.Connections.Add(new BankConnection
        {
            AspspName = aspsp.Name,
            AspspCountry = aspsp.Country,
            State = state,
            Status = ConnectionStatus.Pending,
            CreatedAt = now,
            ValidUntil = validUntil,
        });
        await db.SaveChangesAsync(ct);

        var response = await api.StartAuthorizationAsync(new StartAuthorizationRequest(
            new AuthorizationAccess(validUntil), new AspspRef(aspsp.Name, aspsp.Country), state, redirectUrl), ct);
        log.LogInformation("Started authorization at {Aspsp}, valid until {ValidUntil}", aspsp.Name, validUntil);
        return response.Url;
    }

    /// <summary>Handles the bank's redirect back to the app.</summary>
    public async Task<ConnectResult> CompleteAsync(string? code, string? state, string? error, string? errorDescription, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(state)) return ConnectResult.Fail("Die Antwort der Bank ist unvollständig.");

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var connection = await db.Connections.SingleOrDefaultAsync(c => c.State == state && c.Status == ConnectionStatus.Pending, ct);
        if (connection is null) return ConnectResult.Fail("Diese Anmeldung ist unbekannt oder schon abgeschlossen.");

        if (!string.IsNullOrEmpty(error) || string.IsNullOrEmpty(code))
        {
            connection.Status = ConnectionStatus.Failed;
            connection.LastSyncError = errorDescription ?? error ?? "Kein Code erhalten";
            await db.SaveChangesAsync(ct);
            log.LogWarning("Authorization failed: {Error} {Description}", error, errorDescription);
            return ConnectResult.Fail(errorDescription ?? error ?? "Die Bank hat die Anmeldung nicht bestätigt.");
        }

        SessionResponse session;
        try
        {
            session = await api.CreateSessionAsync(code, ct);
        }
        catch (Exception e) when (e is EnableBankingException or HttpRequestException or System.Text.Json.JsonException
            || (e is TaskCanceledException && !ct.IsCancellationRequested))
        {
            connection.Status = ConnectionStatus.Failed;
            connection.LastSyncError = e.Message;
            await db.SaveChangesAsync(ct);
            log.LogWarning(e, "Creating the session failed");
            return ConnectResult.Fail(e is EnableBankingException
                ? "Die Sitzung konnte nicht angelegt werden: " + e.Message
                : "Enable Banking ist nicht erreichbar. Bitte später erneut verbinden.");
        }

        var now = time.GetUtcNow();
        connection.SessionId = session.SessionId;
        connection.Status = ConnectionStatus.Active;
        connection.ValidUntil = session.Access.ValidUntil;

        // The previous connections end; their accounts move over to this one.
        var previous = await db.Connections
            .Where(c => c.Id != connection.Id && c.Status == ConnectionStatus.Active)
            .ToListAsync(ct);
        foreach (var old in previous) old.Status = ConnectionStatus.Revoked;

        var accounts = await db.Accounts.ToListAsync(ct);
        foreach (var a in session.Accounts)
        {
            var hash = a.IdentificationHash ?? a.AccountId?.Iban ?? a.Uid;
            var account = accounts.FirstOrDefault(x => x.IdentificationHash == hash)
                ?? accounts.FirstOrDefault(x => x.Iban is not null && x.Iban == a.AccountId?.Iban);
            if (account is null)
            {
                account = new Account { IdentificationHash = hash, Currency = a.Currency ?? "EUR" };
                db.Accounts.Add(account);
                accounts.Add(account);
            }
            account.IdentificationHash = hash;
            account.Uid = a.Uid;
            account.Connection = connection;
            account.Iban = a.AccountId?.Iban ?? account.Iban;
            account.Name = a.Name ?? a.Product ?? account.Name;
            account.Currency = a.Currency ?? account.Currency;
            account.CashAccountType = a.CashAccountType ?? account.CashAccountType;
            account.Product = a.Product ?? account.Product;
            account.AccountNumber = a.AccountId?.Other?.Identification ?? account.AccountNumber;
            if (!account.KindChosen) account.Kind = Account.GuessKind(account.CashAccountType, account.Product, account.Name);
        }
        await db.SaveChangesAsync(ct);
        log.LogInformation("Connected {Aspsp} with {Count} accounts at {Now}", connection.AspspName, session.Accounts.Count, now);

        foreach (var old in previous.Where(o => o.SessionId is not null))
            await TryDeleteSessionAsync(old.SessionId!, ct);
        return ConnectResult.Ok(connection.Id, session.Accounts.Count);
    }

    /// <summary>Ends the consent at the bank; the stored transactions stay.</summary>
    public async Task DisconnectAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var active = await db.Connections.Include(c => c.Accounts).Where(c => c.Status == ConnectionStatus.Active).ToListAsync(ct);
        foreach (var connection in active)
        {
            if (connection.SessionId is not null) await TryDeleteSessionAsync(connection.SessionId, ct);
            connection.Status = ConnectionStatus.Revoked;
            foreach (var account in connection.Accounts) account.Uid = null;
        }
        await db.SaveChangesAsync(ct);
    }

    private async Task<Aspsp> FindAspspAsync(CancellationToken ct)
    {
        var o = options.Value;
        var aspsps = await api.GetAspspsAsync(o.Country, ct);
        var match = string.IsNullOrWhiteSpace(o.AspspName)
            ? aspsps.FirstOrDefault(a => a.Name.Contains("C24", StringComparison.OrdinalIgnoreCase))
            : aspsps.FirstOrDefault(a => string.Equals(a.Name, o.AspspName, StringComparison.OrdinalIgnoreCase));
        return match ?? throw new InvalidOperationException(
            $"Bank \"{(string.IsNullOrWhiteSpace(o.AspspName) ? "C24" : o.AspspName)}\" ist bei Enable Banking ({o.Country}) nicht verfügbar.");
    }

    private async Task TryDeleteSessionAsync(string sessionId, CancellationToken ct)
    {
        try
        {
            await api.DeleteSessionAsync(sessionId, ct);
        }
        catch (Exception e) when (e is EnableBankingException or HttpRequestException or TaskCanceledException)
        {
            log.LogWarning(e, "Closing session {SessionId} failed", sessionId);
        }
    }
}

public sealed record ConnectResult(bool Success, int? ConnectionId, int Accounts, string? Error)
{
    public static ConnectResult Ok(int connectionId, int accounts) => new(true, connectionId, accounts, null);
    public static ConnectResult Fail(string error) => new(false, null, 0, error);
}
