using System.Globalization;
using System.Text.Json;
using Anthropic;
using Anthropic.Models.Beta.Messages;
using Microsoft.Extensions.Options;

namespace FinanceManager.Web.Services;

/// <summary>A report's text: one sentence for the push, a few paragraphs for the page.</summary>
public sealed record ReportText(string Headline, IReadOnlyList<string> Paragraphs);

/// <summary>Writes the text of a monthly report from its figures.</summary>
public interface IReportWriter
{
    bool IsConfigured { get; }

    Task<ReportText> WriteAsync(ReportFacts facts, CancellationToken ct);
}

/// <summary>Claude with structured output; it gets only the figures (totals, categories, counterparty names), no IBANs,
/// purposes or accounts.</summary>
public sealed class ClaudeReportWriter(IOptions<ClaudeOptions> options, ILogger<ClaudeReportWriter> log) : IReportWriter
{
    internal const int HeadlineLength = 160;

    private const string Instructions = """
        You write the monthly look back on the finances of a private person in Germany, in German, addressing them
        informally ("du"). You get the figures of one month as JSON: income and expenses (transfers between own
        accounts are left out), the months before it (oldest first, the last one is the previous month), spending per
        category with its average over the three months before and its monthly budget, the counterparties that got or
        paid the most, the largest single expenses and recurring payments that got more expensive. Amounts are euros.
        If partialFrom is given, the figures cover the month only from that day on: say so, and do not judge income,
        savings or budgets as if they were those of a full month.

        Write a headline: one sentence of at most 120 characters with the main point of the month, for a push
        notification. Then two to four short paragraphs: how the month went overall compared to the months before,
        what stood out (categories well above or below their average, budgets exceeded, unusual large expenses, price
        increases), and, where the figures give reason to, one concrete observation worth acting on. Use only the
        figures given, rounded sensibly (1.234 € rather than 1.234,56 €), German number format. Do not invent causes
        or details the figures do not show, and do not lecture. Plain text, no Markdown, no lists, no greeting.
        """;

    private AnthropicClient? _client;

    public bool IsConfigured => options.Value.IsConfigured;

    public async Task<ReportText> WriteAsync(ReportFacts facts, CancellationToken ct)
    {
        var o = options.Value;
        if (!o.IsConfigured) throw new InvalidOperationException("No Claude API key configured.");
        _client ??= new AnthropicClient { ApiKey = o.ApiKey };

        var response = await _client.Beta.Messages.Create(new MessageCreateParams
        {
            Model = o.Model,
            MaxTokens = 16000,
            Betas = ["server-side-fallback-2026-07-01"],
            Fallbacks = new Default(),
            System = Instructions,
            OutputConfig = new BetaOutputConfig
            {
                Effort = Enum.Parse<Effort>(o.ReportEffort, ignoreCase: true),
                Format = new BetaJsonOutputFormat { Schema = Schema() },
            },
            Messages = [new BetaUserMessageParam { Content = Prompt(facts) }],
        }, ct);

        if (response.StopReason == "refusal") throw new ClassifierAnswerException("Claude declined the request.");
        if (response.StopReason == "max_tokens") throw new ClassifierAnswerException("Claude's answer was cut off.");
        var text = string.Concat(response.Content.Select(b => b.TryPickText(out var t) ? t.Text : ""));
        ReportText result;
        try
        {
            result = Parse(text);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new ClassifierAnswerException("Claude's answer is not the expected JSON.", e);
        }
        log.LogInformation("Claude wrote the report for {Month:yyyy-MM} ({Input} input, {Output} output tokens)",
            facts.Month, response.Usage.InputTokens, response.Usage.OutputTokens);
        return result;
    }

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = false };

    /// <summary>The figures as JSON, with the month spelled out; category ids and empty values left out.</summary>
    internal static string Prompt(ReportFacts f)
    {
        static object Month(MonthFigures m) => new { month = m.Month.ToString("yyyy-MM", CultureInfo.InvariantCulture), income = m.Income, expenses = -m.Expenses, net = m.Net };
        return "Figures of " + f.Month.ToString("MMMM yyyy", CultureInfo.GetCultureInfo("de-DE")) + ":\n" + JsonSerializer.Serialize(new
        {
            month = Month(f.Current),
            partialFrom = f.PartialFrom?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            monthsBefore = f.MonthsBefore.Select(Month),
            savingsRate = f.SavingsRate,
            bookings = f.Bookings,
            categories = f.Categories.Select(c => new { name = c.Name, spent = c.Amount, averageBefore = c.Average, budget = c.Budget }),
            topExpenses = f.TopExpenses.Select(t => new { name = t.Name, amount = t.Amount, bookings = t.Count, category = t.Category }),
            topIncome = f.TopIncome.Select(t => new { name = t.Name, amount = t.Amount, bookings = t.Count, category = t.Category }),
            largestExpenses = f.LargestExpenses.Select(l => new { name = l.Name, amount = l.Amount, date = l.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), category = l.Category }),
            priceIncreases = f.PriceIncreases.Select(p => new { name = p.Name, before = p.Before, now = p.Now }),
        }, Json);
    }

    internal static Dictionary<string, JsonElement> Schema() => new()
    {
        ["type"] = JsonSerializer.SerializeToElement("object"),
        ["properties"] = JsonSerializer.SerializeToElement(new
        {
            headline = new { type = "string" },
            paragraphs = new { type = "array", items = new { type = "string" } },
        }),
        ["required"] = JsonSerializer.SerializeToElement(new[] { "headline", "paragraphs" }),
        ["additionalProperties"] = JsonSerializer.SerializeToElement(false),
    };

    internal static ReportText Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var headline = doc.RootElement.GetProperty("headline").GetString()?.Trim() ?? "";
        var paragraphs = doc.RootElement.GetProperty("paragraphs").EnumerateArray()
            .Select(p => p.GetString()?.Trim()).OfType<string>().Where(p => p.Length > 0).ToList();
        if (headline.Length == 0 || paragraphs.Count == 0) throw new InvalidOperationException("Empty report.");
        // A push shows a line or two; the schema cannot bound the length.
        if (headline.Length > HeadlineLength)
        {
            // Between characters, not inside an emoji.
            var starts = System.Globalization.StringInfo.ParseCombiningCharacters(headline);
            var cut = starts.Last(i => i <= HeadlineLength - 1);
            headline = headline[..cut].TrimEnd() + "…";
        }
        return new ReportText(headline, paragraphs);
    }
}
