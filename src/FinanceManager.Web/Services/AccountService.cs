using FinanceManager.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace FinanceManager.Web.Services;

/// <summary>The user's settings of the accounts: name, kind and an IBAN the bank does not give.</summary>
public sealed class AccountService(IDbContextFactory<AppDbContext> dbFactory, TransferDetector transfers, ILogger<AccountService> log)
{
    /// <summary>Raised after a change, so open pages can reload.</summary>
    public event Action? Changed;

    /// <summary>Girokonto first, then pockets, then Tagesgeld; within a kind in the bank's order.</summary>
    public async Task<List<Account>> GetAccountsAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        // Sorted here: the kind is stored as text.
        return (await db.Accounts.AsNoTracking().ToListAsync(ct)).OrderBy(a => a.Kind).ThenBy(a => a.Id).ToList();
    }

    /// <summary>Saves the settings and links the transfers again (an IBAN may make new ones recognisable).</summary>
    public async Task UpdateAsync(int id, string? displayName, AccountKind kind, string? manualIban, CancellationToken ct = default)
    {
        var iban = string.IsNullOrWhiteSpace(manualIban) ? null : TransferDetector.Normalize(manualIban);
        if (iban is not null && !IsIban(iban)) throw new ArgumentException("Keine gültige IBAN.", nameof(manualIban));

        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var account = await db.Accounts.SingleAsync(a => a.Id == id, ct);
            // Another account's IBAN would make the two indistinguishable for the transfer detection.
            if (iban is not null && account.Iban is null
                && await db.Accounts.AnyAsync(a => a.Id != id && (a.Iban == iban || a.ManualIban == iban), ct))
                throw new ArgumentException("Diese IBAN gehört schon zu einem anderen Konto.", nameof(manualIban));
            account.DisplayName = string.IsNullOrWhiteSpace(displayName) ? null : displayName.Trim();
            account.KindChosen |= account.Kind != kind;
            account.Kind = kind;
            // Only for accounts the bank gives without IBAN; the bank's own one stays.
            account.ManualIban = account.Iban is null ? iban : null;
            await db.SaveChangesAsync(ct);
        }
        try
        {
            await transfers.DetectAsync(ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The account is saved; the next sync links the transfers again.
            log.LogError(e, "Linking the transfers after an account change failed");
        }
        Changed?.Invoke();
    }

    /// <summary>ISO 13616: country, check digits and up to 30 characters, mod 97 = 1.</summary>
    internal static bool IsIban(string iban)
    {
        if (iban.Length is < 15 or > 34 || !char.IsAsciiLetter(iban[0]) || !char.IsAsciiLetter(iban[1])
            || !iban.All(char.IsAsciiLetterOrDigit)) return false;
        var remainder = 0;
        foreach (var c in iban[4..] + iban[..4])
        {
            var value = char.IsAsciiDigit(c) ? c - '0' : c - 'A' + 10;
            remainder = value >= 10 ? (remainder * 100 + value) % 97 : (remainder * 10 + value) % 97;
        }
        return remainder == 1;
    }
}
