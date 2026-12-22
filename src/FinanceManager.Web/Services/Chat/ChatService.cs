using System.Text.Json;

namespace FinanceManager.Web.Services.Chat;

public sealed record ToolCall(string Id, string Name, JsonElement Input);

/// <summary>One answer of the model: its text and the tools it wants to call. <paramref name="Raw"/> is what the model
/// implementation needs to send the turn back as it was (thinking included).</summary>
public sealed record ModelReply(string Text, IReadOnlyList<ToolCall> ToolCalls, object? Raw = null);

public sealed record ToolResult(string Id, string Content, bool IsError);

public abstract record ChatTurn;

public sealed record UserTurn(string Text) : ChatTurn;

public sealed record AssistantTurn(ModelReply Reply) : ChatTurn;

public sealed record ToolResultsTurn(IReadOnlyList<ToolResult> Results) : ChatTurn;

/// <summary>A conversation as the model sees it; kept in memory for the open page.</summary>
public sealed class ChatConversation
{
    public List<ChatTurn> Turns { get; } = [];
}

/// <summary>The request went through, but there is no answer to show (declined, cut off).</summary>
public sealed class ChatAnswerException(string message) : Exception(message);

/// <summary>Claude, or a fake in tests: the next reply to the conversation so far.</summary>
public interface IChatModel
{
    bool IsConfigured { get; }

    Task<ModelReply> NextAsync(ChatConversation conversation, IReadOnlyList<ChatToolDefinition> tools, CancellationToken ct);
}

/// <summary>Answers questions about the finances: Claude calls the read-only <see cref="ChatTools"/> until it can
/// answer, up to <see cref="MaxRounds"/> rounds.</summary>
public sealed class ChatService(IChatModel model, ChatTools tools, ILogger<ChatService> log)
{
    internal const int MaxRounds = 12;

    /// <summary>Characters of text, tool calls and results a conversation may hold (about 150k tokens): it is sent in full
    /// with every step, so beyond that it gets slow and expensive and finally too long for the model.</summary>
    internal const int MaxSize = 600_000;

    public const string TooLong = "Dieser Chat ist zu lang geworden. Starte bitte einen neuen Chat.";

    public bool IsConfigured => model.IsConfigured;

    /// <summary>The answer to <paramref name="question"/>; <paramref name="step"/> learns which tool runs. On an error the
    /// conversation is as it was before the question.</summary>
    public async Task<string> AskAsync(ChatConversation conversation, string question, Action<ToolCall>? step = null,
        CancellationToken ct = default)
    {
        var before = conversation.Turns.Count;
        conversation.Turns.Add(new UserTurn(question.Trim()));
        try
        {
            for (var round = 0; round < MaxRounds; round++)
            {
                if (Size(conversation) > MaxSize) throw new ChatAnswerException(TooLong);
                var reply = await model.NextAsync(conversation, ChatTools.Definitions, ct);
                conversation.Turns.Add(new AssistantTurn(reply));
                if (reply.ToolCalls.Count == 0)
                {
                    // Nothing to show, and a turn without text or tool call would break the next request: rolled back.
                    if (string.IsNullOrWhiteSpace(reply.Text))
                        throw new ChatAnswerException("Claude hat keine Antwort gegeben. Frag gern noch einmal.");
                    return reply.Text;
                }

                var results = new List<ToolResult>();
                foreach (var call in reply.ToolCalls)
                {
                    step?.Invoke(call);
                    try
                    {
                        results.Add(new ToolResult(call.Id, await tools.RunAsync(call.Name, call.Input, ct), false));
                    }
                    catch (ArgumentException e)
                    {
                        // Bad input: Claude reads the message and tries again.
                        results.Add(new ToolResult(call.Id, e.Message, true));
                    }
                }
                conversation.Turns.Add(new ToolResultsTurn(results));
            }
            // Out of rounds: a closing turn of our own keeps the conversation valid for the next question.
            const string stopped = "Ich habe nach vielen Schritten noch keine Antwort gefunden. Frag gern genauer nach.";
            conversation.Turns.Add(new AssistantTurn(new ModelReply(stopped, [])));
            return stopped;
        }
        catch (Exception e)
        {
            conversation.Turns.RemoveRange(before, conversation.Turns.Count - before);
            // Not when the page closed; a timeout (also an OperationCanceledException) is an error.
            if (!ct.IsCancellationRequested) log.LogError(e, "Chat request failed");
            throw;
        }
    }

    internal static int Size(ChatConversation conversation) => conversation.Turns.Sum(t => t switch
    {
        UserTurn u => u.Text.Length,
        AssistantTurn a => a.Reply.Text.Length + a.Reply.ToolCalls.Sum(c => c.Input.GetRawText().Length),
        ToolResultsTurn r => r.Results.Sum(x => x.Content.Length),
        _ => 0,
    });
}
