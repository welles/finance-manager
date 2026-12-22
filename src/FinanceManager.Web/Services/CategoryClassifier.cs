using System.Globalization;
using System.Text;
using System.Text.Json;
using Anthropic;
using Anthropic.Models.Beta.Messages;
using Microsoft.Extensions.Options;

namespace FinanceManager.Web.Services;

/// <summary>The request went through, but the answer for this batch is no use (declined, cut off, not the JSON asked
/// for).</summary>
public sealed class ClassifierAnswerException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>One booking as Claude sees it: no IBAN, no account, no date beyond what the purpose says.</summary>
public sealed record ClassificationItem(int Id, decimal Amount, string? Counterparty, string? Purpose, string? BankCode);

public sealed record CategoryInfo(string Name, string? Description);

/// <summary>The category's name; <see cref="ICategoryClassifier.Unclear"/> where none fits.</summary>
/// <param name="Sure">False for a guess the user should look at.</param>
public sealed record CategoryAnswer(string Name, bool Sure = true)
{
    public static implicit operator CategoryAnswer(string name) => new(name);
}

/// <summary>Sorts bookings into categories. Returns the answer per item id.</summary>
public interface ICategoryClassifier
{
    const string Unclear = "?";

    bool IsConfigured { get; }

    Task<IReadOnlyDictionary<int, CategoryAnswer>> ClassifyAsync(
        IReadOnlyList<CategoryInfo> categories, IReadOnlyList<ClassificationItem> items, CancellationToken ct);
}

/// <summary>Claude with structured output: one request per batch, the answer constrained to the category names.</summary>
public sealed class ClaudeCategoryClassifier(IOptions<ClaudeOptions> options, ILogger<ClaudeCategoryClassifier> log) : ICategoryClassifier
{
    private const string Instructions = """
        You sort the bank bookings of a private person in Germany into the categories given. For each booking pick
        the one category that fits best, by its exact name. The counterparty is the merchant, employer, landlord or
        person; card payments often carry the merchant with a city or terminal number, and payment services such as
        PayPal name the actual merchant in the purpose. Positive amounts are money coming in, negative money going out.
        sure: false when the category is a guess that may well be wrong (a shop that sells many things, a person, an
        unknown name). Then still give the most likely category. Answer "?" only when nothing hints at what it was for
        or no category fits.
        """;

    private AnthropicClient? _client;

    public bool IsConfigured => options.Value.IsConfigured;

    public async Task<IReadOnlyDictionary<int, CategoryAnswer>> ClassifyAsync(
        IReadOnlyList<CategoryInfo> categories, IReadOnlyList<ClassificationItem> items, CancellationToken ct)
    {
        var o = options.Value;
        if (!o.IsConfigured) throw new InvalidOperationException("No Claude API key configured.");
        _client ??= new AnthropicClient { ApiKey = o.ApiKey };
        var names = categories.Select(c => c.Name).ToList();

        var response = await _client.Beta.Messages.Create(new MessageCreateParams
        {
            Model = o.Model,
            MaxTokens = 16000,
            // A decline by a safety classifier is served again by a fallback model inside the same call.
            Betas = ["server-side-fallback-2026-07-01"],
            Fallbacks = new Default(),
            System = Instructions,
            OutputConfig = new BetaOutputConfig
            {
                Effort = Enum.Parse<Effort>(o.Effort, ignoreCase: true),
                Format = new BetaJsonOutputFormat { Schema = Schema(names) },
            },
            Messages = [new BetaUserMessageParam { Content = Prompt(categories, items) }],
        }, ct);

        // Problems with this batch's content: the categorizer splits the batch and tries again.
        if (response.StopReason == "refusal") throw new ClassifierAnswerException("Claude declined the request.");
        if (response.StopReason == "max_tokens") throw new ClassifierAnswerException("Claude's answer was cut off.");
        var text = string.Concat(response.Content.Select(b => b.TryPickText(out var t) ? t.Text : ""));
        Dictionary<int, CategoryAnswer> result;
        try
        {
            result = Parse(text, items);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new ClassifierAnswerException("Claude's answer is not the expected JSON.", e);
        }
        log.LogInformation("Claude sorted {Count} bookings ({Input} input, {Output} output tokens)",
            result.Count, response.Usage.InputTokens, response.Usage.OutputTokens);
        return result;
    }

    internal static string Prompt(IReadOnlyList<CategoryInfo> categories, IReadOnlyList<ClassificationItem> items)
    {
        var sb = new StringBuilder("Categories:\n");
        foreach (var c in categories) sb.Append("- ").Append(c.Name).Append(c.Description is { } d ? ": " + d : "").Append('\n');
        sb.Append("\nBookings (JSON lines):\n");
        foreach (var i in items)
        {
            sb.Append(JsonSerializer.Serialize(new
            {
                id = i.Id,
                amount = i.Amount.ToString("0.00", CultureInfo.InvariantCulture),
                // IBANs stay on the server; masked before cutting, so that none is left in part.
                counterparty = i.Counterparty is { } name ? IbanMask.Mask(name) : null,
                purpose = NamingText.Clean(i.Purpose),
                kind = i.BankCode,
            })).Append('\n');
        }
        return sb.ToString();
    }

    internal static Dictionary<string, JsonElement> Schema(IReadOnlyList<string> names) => new()
    {
        ["type"] = JsonSerializer.SerializeToElement("object"),
        ["properties"] = JsonSerializer.SerializeToElement(new
        {
            results = new
            {
                type = "array",
                items = new
                {
                    type = "object",
                    properties = new
                    {
                        id = new { type = "integer" },
                        category = new { type = "string", @enum = names.Append(ICategoryClassifier.Unclear).ToArray() },
                        sure = new { type = "boolean" },
                    },
                    required = new[] { "id", "category", "sure" },
                    additionalProperties = false,
                },
            },
        }),
        ["required"] = JsonSerializer.SerializeToElement(new[] { "results" }),
        ["additionalProperties"] = JsonSerializer.SerializeToElement(false),
    };

    /// <summary>Only ids that were asked; a name that is no category (renamed meanwhile, which the schema otherwise
    /// rules out) is kept for the categorizer, which leaves the booking open for the next run.</summary>
    internal static Dictionary<int, CategoryAnswer> Parse(string json, IReadOnlyList<ClassificationItem> items)
    {
        var asked = items.Select(i => i.Id).ToHashSet();
        var result = new Dictionary<int, CategoryAnswer>();
        using var doc = JsonDocument.Parse(json);
        foreach (var r in doc.RootElement.GetProperty("results").EnumerateArray())
        {
            if (r.TryGetProperty("id", out var id) && id.TryGetInt32(out var n) && asked.Contains(n)
                && r.TryGetProperty("category", out var c) && c.GetString() is { Length: > 0 } name)
                result[n] = new CategoryAnswer(name, !r.TryGetProperty("sure", out var sure) || sure.GetBoolean());
        }
        return result;
    }
}
