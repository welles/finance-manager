using System.Text;
using FinanceManager.Web.Data;

namespace FinanceManager.Web.Services;

/// <summary>Who a booking was with, stable across bookings: the counterparty's name reduced to letters (card payments
/// carry changing numbers, dates and branch codes), else its IBAN.</summary>
public static class CounterpartyKey
{
    /// <summary>Payment services in front of many merchants: a rule for them would put every purchase in one category.</summary>
    private static readonly string[] Intermediaries = ["paypal", "klarna", "sumup", "stripe", "adyen", "amazon payments", "google payment"];

    public static string? For(Transaction t) => For(t.CounterpartyName, t.CounterpartyIban);

    public static string? For(string? name, string? iban)
    {
        if (Letters(name) is { Length: >= 2 } letters) return letters;
        return string.IsNullOrWhiteSpace(iban) ? null : "iban:" + TransferDetector.Normalize(iban);
    }

    /// <summary>Remembering a category for every booking with this counterparty is a good default, except for payment
    /// services.</summary>
    public static bool SuggestRule(string key) => !Intermediaries.Any(i => key.Contains(i, StringComparison.Ordinal));

    /// <summary>The name without the trailing words with digits ("REWE SAGT DANKE 4711" becomes "REWE SAGT DANKE",
    /// "Check24 Vergleichsportal" stays): what bookings under one key have in common, so a search finds them all.</summary>
    public static string Readable(string name)
    {
        // Trailing words with digits removed, the spacing of the rest kept (a search must find the stored text).
        var trimmed = name.Trim();
        // Unambiguous and without backtracking: a crafted name must not stall the sync worker.
        var cut = System.Text.RegularExpressions.Regex.Replace(trimmed, @"(\s+[^\s\d]*\d\S*)+$", "",
            System.Text.RegularExpressions.RegexOptions.NonBacktracking);
        return cut.Length >= 2 ? cut : trimmed;
    }

    private static string? Letters(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var sb = new StringBuilder(name.Length);
        var space = false;
        foreach (var c in name.ToLowerInvariant())
        {
            if (char.IsLetter(c))
            {
                if (space && sb.Length > 0) sb.Append(' ');
                sb.Append(c);
                space = false;
            }
            else space = true;
        }
        return sb.ToString();
    }
}
