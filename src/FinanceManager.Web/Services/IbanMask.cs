using System.Text;
using System.Text.RegularExpressions;

namespace FinanceManager.Web.Services;

/// <summary>Keeps IBANs in free text (purposes, counterparty names) from leaving the server: anything shaped like one
/// (country code, check digits, then letters and digits, grouped by spaces, hyphens or line breaks, also glued to the
/// word before) whose check digits hold is replaced.</summary>
public static partial class IbanMask
{
    public const string Placeholder = "[IBAN]";

    public static string Mask(string text)
    {
        // Position by position: a candidate that is no IBAN ("RE2024 DE89...") may hide one that starts inside it.
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length;)
        {
            if (Candidate().Match(text, i) is { Success: true } m && IbanLength(m.Value) is { } end)
            {
                sb.Append(Placeholder);
                i += end;
            }
            else sb.Append(text[i++]);
        }
        return sb.ToString();
    }

    /// <summary>The text was an IBAN and nothing else (apart from separators), or only shaped like one: as a name that
    /// tells nothing either.</summary>
    public static bool IsOnlyIban(string text) =>
        Mask(text).Trim() == Placeholder || IbanShaped().IsMatch(TransferDetector.Normalize(text));

    [GeneratedRegex("^[A-Za-z]{2}[0-9]{2}[A-Za-z0-9]{11,30}$")]
    private static partial Regex IbanShaped();

    /// <summary>Where the IBAN at the start of the candidate ends (the candidate may run into the next word, which
    /// stays); null when it is none.</summary>
    private static int? IbanLength(string candidate)
    {
        var chars = new StringBuilder();
        var ends = new List<int>();
        for (var i = 0; i < candidate.Length; i++)
        {
            if (!char.IsAsciiLetterOrDigit(candidate[i])) continue;
            chars.Append(char.ToUpperInvariant(candidate[i]));
            ends.Add(i + 1);
        }
        var s = chars.ToString();
        // Only the length of the country's IBANs: trying every length would let one in seven random strings pass.
        if (!Lengths.TryGetValue(s[..2], out var length) || s.Length < length) return null;
        return Mod97(s[4..length] + s[..4]) == 1 ? ends[length - 1] : null;
    }

    /// <summary>IBAN length per country (SWIFT IBAN registry).</summary>
    private static readonly Dictionary<string, int> Lengths = """
        AD24 AE23 AL28 AT20 AZ28 BA20 BE16 BG22 BH22 BI27 BR29 BY28 CH21 CR22 CY28 CZ24 DE22 DJ27 DK18 DO28 EE20 EG29
        ES24 FI18 FK18 FO18 FR27 GB22 GE22 GI23 GL18 GR27 GT28 HR21 HU28 IE22 IL23 IQ23 IS26 IT27 JO30 KW30 KZ20 LB28
        LC32 LI21 LT20 LU20 LV21 LY25 MC27 MD24 ME22 MK19 MN20 MR27 MT31 MU30 NI28 NL18 NO15 OM23 PK24 PL28 PS29 PT25
        QA29 RO24 RS22 RU33 SA24 SC31 SD18 SE24 SI19 SK24 SM27 SO23 ST25 SV28 TL23 TN24 TR26 UA29 VA22 VG24 XK20 YE30
        """.Split((char[])[' ', '\n'], StringSplitOptions.RemoveEmptyEntries).ToDictionary(e => e[..2], e => int.Parse(e[2..], System.Globalization.CultureInfo.InvariantCulture));

    private static int Mod97(string s)
    {
        var remainder = 0;
        foreach (var c in s)
        {
            var value = char.IsAsciiDigit(c) ? c - '0' : c - 'A' + 10;
            remainder = (value >= 10 ? remainder * 100 + value : remainder * 10 + value) % 97;
        }
        return remainder;
    }

    /// <summary>Country code (any case), two digits, then 11 to 30 letters or digits, with up to three separators (spaces,
    /// tabs, hyphens, dots, slashes, line breaks) between any two of them. No word boundary before:
    /// "IBANDE89..." or "ZahlungDE89..." count too.</summary>
    [GeneratedRegex(@"\G[A-Za-z]{2}(?:[ \t\u00A0\-./\r\n]{0,3}[0-9]){2}(?:[ \t\u00A0\-./\r\n]{0,3}[A-Za-z0-9]){11,30}")]
    private static partial Regex Candidate();
}
