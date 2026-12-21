using System.Globalization;

namespace FinanceManager.Web.Components.Shared;

internal static class Format
{
    public static readonly CultureInfo German = CultureInfo.GetCultureInfo("de-DE");

    public static string Money(decimal amount, string currency = "EUR") =>
        amount.ToString("#,##0.00", German) + (currency == "EUR" ? " €" : " " + currency);

    public static string SignedMoney(decimal amount, string currency = "EUR") => (amount > 0 ? "+" : "") + Money(amount, currency);

    public static string Day(DateOnly date, DateOnly today) =>
        date == today ? "Heute"
        : date == today.AddDays(-1) ? "Gestern"
        : date.ToString(date.Year == today.Year ? "dddd, d. MMMM" : "dddd, d. MMMM yyyy", German);

    public static string Iban(string? iban) =>
        string.IsNullOrEmpty(iban) ? "" : string.Join(' ', iban.Chunk(4).Select(c => new string(c)));
}
