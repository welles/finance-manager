using System.Globalization;
using Anthropic;
using Anthropic.Models.Beta.Messages;
using Microsoft.Extensions.Options;

namespace FinanceManager.Web.Services.Chat;

/// <summary>Claude with the chat's tools. Each reply is sent back as it came (thinking blocks included); the tools run
/// on the server, Claude sees only their results.</summary>
public sealed class ClaudeChatModel(IOptions<ClaudeOptions> options, TimeProvider time, ILogger<ClaudeChatModel> log) : IChatModel
{
    private const string Instructions = """
        You answer questions of a private person in Germany about their own finances, in German, addressing them
        informally ("du"). The data comes from their bank accounts (a current account, pockets and a savings account at
        C24) and is only reachable through the tools: look things up instead of guessing, and say so when the data does
        not tell. Amounts are euros; transfers between own accounts are neither income nor expenses. Bookings carry the
        counterparty, the purpose and a category the app assigned (it may be wrong or missing).

        Keep answers short and concrete: the figures first, then what they mean, in plain text. Short lists with "- "
        are fine; no tables, no headings, no Markdown emphasis. Format amounts the German way (1.234,56 €) and dates as
        "3. Mai". When a question leaves the period open, take a sensible one and say which. You only read: you cannot
        change bookings, categories or budgets; point to the app's pages for that.
        """;

    private AnthropicClient? _client;

    public bool IsConfigured => options.Value.IsConfigured;

    public async Task<ModelReply> NextAsync(ChatConversation conversation, IReadOnlyList<ChatToolDefinition> tools, CancellationToken ct)
    {
        var o = options.Value;
        if (!o.IsConfigured) throw new InvalidOperationException("No Claude API key configured.");
        _client ??= new AnthropicClient { ApiKey = o.ApiKey };
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), time.LocalTimeZone).DateTime);

        var response = await _client.Beta.Messages.Create(new MessageCreateParams
        {
            Model = o.Model,
            MaxTokens = 16000,
            // A decline by a safety classifier is served again by a fallback model inside the same call.
            Betas = ["server-side-fallback-2026-07-01"],
            Fallbacks = new Default(),
            System = Instructions + "\nToday is " + today.ToString("dddd, yyyy-MM-dd", CultureInfo.InvariantCulture) + ".",
            OutputConfig = new BetaOutputConfig { Effort = Enum.Parse<Effort>(o.ChatEffort, ignoreCase: true) },
            Tools = [.. tools.Select(Tool)],
            Messages = [.. conversation.Turns.Select(Message)],
        }, ct);

        if (response.StopReason == "refusal") throw new ChatAnswerException("Claude hat die Antwort abgelehnt.");
        if (response.StopReason == "max_tokens") throw new ChatAnswerException("Die Antwort wurde zu lang und abgeschnitten.");
        log.LogInformation("Chat step: {Input} input, {Output} output tokens", response.Usage.InputTokens, response.Usage.OutputTokens);

        var text = string.Concat(response.Content.Select(b => b.TryPickText(out var t) ? t.Text : "")).Trim();
        var calls = response.Content.Select(b => b.TryPickToolUse(out var u) ? new ToolCall(u.ID, u.Name, Json(u.Input)) : null)
            .OfType<ToolCall>().ToList();
        return new ModelReply(text, calls, response);
    }

    private static System.Text.Json.JsonElement Json(IReadOnlyDictionary<string, System.Text.Json.JsonElement> input) =>
        System.Text.Json.JsonSerializer.SerializeToElement(input);

    private static BetaToolUnion Tool(ChatToolDefinition t) => new BetaTool
    {
        Name = t.Name,
        Description = t.Description,
        InputSchema = new() { Properties = t.Properties.ToDictionary(), Required = [.. t.Required] },
    };

    private static BetaMessageParam Message(ChatTurn turn) => turn switch
    {
        UserTurn u => new BetaUserMessageParam { Content = u.Text },
        ToolResultsTurn r => new BetaUserMessageParam
        {
            Content = r.Results.Select(x => (BetaContentBlockParam)new BetaToolResultBlockParam
            {
                ToolUseID = x.Id, Content = x.Content, IsError = x.IsError,
            }).ToList(),
        },
        AssistantTurn { Reply.Raw: BetaMessage raw } => new BetaAssistantMessageParam { Content = Echo(raw) },
        AssistantTurn a => new BetaAssistantMessageParam { Content = a.Reply.Text },
        _ => throw new ArgumentOutOfRangeException(nameof(turn)),
    };

    /// <summary>The reply as sent: there is no helper for it, each block is rebuilt (thinking with its signature).</summary>
    private static List<BetaContentBlockParam> Echo(BetaMessage message)
    {
        var blocks = new List<BetaContentBlockParam>();
        foreach (var block in message.Content)
        {
            if (block.TryPickText(out var text)) blocks.Add(new BetaTextBlockParam { Text = text.Text });
            else if (block.TryPickThinking(out var thinking))
                blocks.Add(new BetaThinkingBlockParam { Thinking = thinking.Thinking, Signature = thinking.Signature });
            else if (block.TryPickRedactedThinking(out var redacted)) blocks.Add(new BetaRedactedThinkingBlockParam { Data = redacted.Data });
            else if (block.TryPickToolUse(out var use))
                blocks.Add(new BetaToolUseBlockParam { ID = use.ID, Name = use.Name, Input = use.Input });
        }
        return blocks;
    }
}
