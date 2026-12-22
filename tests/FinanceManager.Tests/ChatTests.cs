using System.Net;
using System.Text.Json;
using FinanceManager.Web.Data;
using FinanceManager.Web.Services;
using FinanceManager.Web.Services.Chat;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FinanceManager.Tests;

/// <summary>Plays Claude: each step looks at the conversation so far and gives the next reply.</summary>
public sealed class FakeChatModel : IChatModel
{
    public bool IsConfigured { get; set; } = true;
    public Queue<Func<ChatConversation, ModelReply>> Steps { get; } = new();
    public List<int> TurnsSeen { get; } = [];

    public Task<ModelReply> NextAsync(ChatConversation conversation, IReadOnlyList<ChatToolDefinition> tools, CancellationToken ct)
    {
        TurnsSeen.Add(conversation.Turns.Count);
        return Task.FromResult(Steps.Count > 0 ? Steps.Dequeue()(conversation) : new ModelReply("Fertig.", []));
    }

    public static ModelReply Call(string name, object input, string id = "t1") =>
        new("", [new ToolCall(id, name, JsonSerializer.SerializeToElement(input))]);
}

public sealed class ChatTests : IAsyncDisposable
{
    // The test server's clock: 15 June 2026.
    private readonly FakeChatModel _model = new();
    private readonly TestServer _server;
    private Account _giro = null!, _pocket = null!;
    private int _n;

    public ChatTests() =>
        _server = new TestServer(services: s => s.Replace(ServiceDescriptor.Singleton<IChatModel>(_model)));

    private ChatService Chat => _server.Get<ChatService>();
    private ChatTools Tools => _server.Get<ChatTools>();

    [Fact]
    public async Task Claude_looks_bookings_up_with_a_tool_and_answers_from_the_result()
    {
        await Seed();
        await Add("REWE SAGT DANKE 4711", -42_50, "2026-06-10", "Lebensmittel", purpose: "Kartenzahlung");
        await Add("REWE SAGT DANKE 4712", -17_50, "2026-05-20", "Lebensmittel");
        await Add("Aral", -60_00, "2026-06-11", "Mobilität");
        string? seen = null;
        _model.Steps.Enqueue(_ => FakeChatModel.Call("search_transactions", new { query = "rewe", from = "2026-06-01" }));
        _model.Steps.Enqueue(c =>
        {
            seen = ((ToolResultsTurn)c.Turns[^1]).Results.Single().Content;
            return new ModelReply("Im Juni 42,50 € bei REWE.", []);
        });
        var steps = new List<string>();
        var conversation = new ChatConversation();

        var answer = await Chat.AskAsync(conversation, "Wie viel bei REWE im Juni?", call => steps.Add(call.Name));

        Assert.Equal("Im Juni 42,50 € bei REWE.", answer);
        Assert.Equal(["search_transactions"], steps);
        Assert.Equal([typeof(UserTurn), typeof(AssistantTurn), typeof(ToolResultsTurn), typeof(AssistantTurn)],
            conversation.Turns.Select(t => t.GetType()));
        using var json = JsonDocument.Parse(seen!);
        Assert.Equal(1, json.RootElement.GetProperty("matches").GetInt32());
        Assert.Equal(-42.5m, json.RootElement.GetProperty("sum_booked").GetDecimal());
        var booking = json.RootElement.GetProperty("bookings")[0];
        Assert.Equal(("2026-06-10", "REWE SAGT DANKE 4711", "Kartenzahlung", "Lebensmittel", "Girokonto"),
            (booking.GetProperty("date").GetString(), booking.GetProperty("counterparty").GetString(), booking.GetProperty("purpose").GetString(),
             booking.GetProperty("category").GetString(), booking.GetProperty("account").GetString()));

        // The next question goes on in the same conversation.
        await Chat.AskAsync(conversation, "Und im Mai?");
        Assert.Equal(5, _model.TurnsSeen[^1]);
    }

    [Fact]
    public async Task Ibans_do_not_leave_the_server()
    {
        await Seed();
        await Add(null, -100_00, "2026-06-01", null, iban: "DE89370400440532013000");
        await Add("DE02 1203 0000 0000 2020 51", -50_00, "2026-06-02", null);
        await Add("Vermieter", -900_00, "2026-06-03", "Wohnen", purpose: "Miete Juni an DE02 1203 0000 0000 2020 51 danke", iban: "DE02120300000000202051");

        var search = await Tools.RunAsync("search_transactions", Input(new { }), CancellationToken.None);
        var summary = await Tools.RunAsync("summarize", Input(new { from = "2026-06-01", to = "2026-06-30", group_by = "counterparty" }), CancellationToken.None);

        foreach (var result in new[] { search, summary })
        {
            Assert.DoesNotContain("DE89", result);
            Assert.DoesNotContain("DE02", result);
            Assert.DoesNotContain("2020", result);
        }
        Assert.Contains("Überweisung ohne Namen", search);
        Assert.Contains("Miete Juni an [IBAN] danke", search);
    }


    [Theory]
    [InlineData("Miete an DE89370400440532013000", "Miete an [IBAN]")]
    [InlineData("ZahlungDE89370400440532013000 danke", "Zahlung[IBAN] danke")]
    [InlineData("IBANDE89370400440532013000", "IBAN[IBAN]")]
    [InlineData("DE89-3704-0044-0532-0130-00 Juni", "[IBAN] Juni")]
    [InlineData("DE89 3704 0044 0532 0130 00", "[IBAN]")]
    [InlineData("an DE89 3704 0044\n0532 0130 00 danke", "an [IBAN] danke")]
    [InlineData("Rechnung RE2024 DE02120300000000202051", "Rechnung RE2024 [IBAN]")]
    [InlineData("Max Mustermann DE02 1203 0000 0000 2020 51", "Max Mustermann [IBAN]")]
    [InlineData("an de89370400440532013000", "an [IBAN]")]
    [InlineData("Miete an DE 89 3704 0044 0532 0130 00", "Miete an [IBAN]")]
    [InlineData("DE89\t3704\t0044\t0532\t0130\t00", "[IBAN]")]
    [InlineData("DE89 3704 0044\r\n0532 0130 00", "[IBAN]")]
    [InlineData("DE89 3704 0044  0532.0130/00 danke", "[IBAN] danke")]
    // Check digits wrong: an order number, not an IBAN.
    [InlineData("Bestellung DE12345678901234567890", "Bestellung DE12345678901234567890")]
    public void Ibans_in_text_are_masked_wherever_they_stand(string text, string masked) =>
        Assert.Equal(masked, IbanMask.Mask(text));

    [Fact]
    public async Task A_name_with_an_iban_in_it_and_out_of_range_amounts_are_handled()
    {
        await Seed();
        await Add("Max Mustermann DE89370400440532013000", -10_00, "2026-06-01", null);

        var search = await Tools.RunAsync("search_transactions", Input(new { }), default);
        var summary = await Tools.RunAsync("summarize", Input(new { from = "2026-06-01", to = "2026-06-30", group_by = "counterparty" }), default);

        Assert.Contains("Max Mustermann [IBAN]", search);
        Assert.DoesNotContain("DE89", search + summary);
        // Beyond what a number holds: an error for Claude, not a failed question.
        await Assert.ThrowsAsync<ArgumentException>(() => Tools.RunAsync("search_transactions", Input(new { min_amount = 1e20 }), default));
        await Assert.ThrowsAsync<ArgumentException>(() => Tools.RunAsync("search_transactions", Input(new { max_amount = 1e40 }), default));
    }

    [Fact]
    public async Task Pending_bookings_are_marked_and_left_out_of_sums()
    {
        await Seed();
        await Add("REWE", -40_00, "2026-06-10", "Lebensmittel");
        await Add("REWE", -15_00, "2026-06-14", null, pending: true);

        var search = Parse(await Tools.RunAsync("search_transactions", Input(new { query = "rewe" }), default));
        var summary = Parse(await Tools.RunAsync("summarize", Input(new { from = "2026-06-01", to = "2026-06-30", group_by = "category" }), default));

        Assert.Equal((2, -40m, 1), (search.GetProperty("matches").GetInt32(), search.GetProperty("sum_booked").GetDecimal(),
            search.GetProperty("pending_matches").GetInt32()));
        Assert.True(search.GetProperty("bookings")[0].GetProperty("pending").GetBoolean());
        Assert.Equal(40m, summary.GetProperty("expenses").GetDecimal());
    }

    [Fact]
    public async Task An_empty_reply_is_rolled_back_and_account_names_are_masked()
    {
        await Seed();
        await using (var db = _server.Db())
            await db.Accounts.Where(a => a.Id == _giro.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.DisplayName, "Giro DE89370400440532013000"));
        _model.Steps.Enqueue(_ => new ModelReply(" ", []));
        var conversation = new ChatConversation();

        await Assert.ThrowsAsync<ChatAnswerException>(() => Chat.AskAsync(conversation, "Hallo"));

        Assert.Empty(conversation.Turns);
        var accounts = await Tools.RunAsync("list_accounts", Input(new { }), default);
        Assert.Contains("Giro [IBAN]", accounts);
        Assert.DoesNotContain("DE89", accounts);
    }

    [Fact]
    public async Task A_chat_that_got_too_long_asks_for_a_new_one_and_wrong_input_types_are_errors()
    {
        await Seed();
        var conversation = new ChatConversation();
        conversation.Turns.Add(new UserTurn(new string('x', ChatService.MaxSize)));
        conversation.Turns.Add(new AssistantTurn(new ModelReply("Ok.", [])));

        var e = await Assert.ThrowsAsync<ChatAnswerException>(() => Chat.AskAsync(conversation, "Noch eine Frage"));

        Assert.Equal(ChatService.TooLong, e.Message);
        Assert.Equal(2, conversation.Turns.Count);
        Assert.Empty(_model.TurnsSeen);
        // A filter of the wrong type is not dropped silently.
        await Assert.ThrowsAsync<ArgumentException>(() => Tools.RunAsync("search_transactions", Input(new { limit = "50" }), default));
        await Assert.ThrowsAsync<ArgumentException>(() => Tools.RunAsync("search_transactions", Input(new { include_transfers = "true" }), default));
        await Assert.ThrowsAsync<ArgumentException>(() => Tools.RunAsync("search_transactions", Input(new { from = 20260601 }), default));
        Assert.Contains("matches", await Tools.RunAsync("search_transactions", JsonDocument.Parse("""{"query":null}""").RootElement, default));
    }

    [Fact]
    public async Task A_long_period_by_month_keeps_the_newest_months()
    {
        await Seed();
        for (var m = 0; m < ChatTools.MaxGroups + 5; m++)
            await Add("REWE", -10_00, new DateOnly(2020, 1, 15).AddMonths(m).ToString("yyyy-MM-dd"), "Lebensmittel");

        var summary = Parse(await Tools.RunAsync("summarize", Input(new { from = "2020-01-01", to = "2026-06-30", group_by = "month" }), default));

        var groups = Groups(summary);
        Assert.Equal(ChatTools.MaxGroups, groups.Count);
        Assert.Equal(new DateOnly(2020, 1, 1).AddMonths(ChatTools.MaxGroups + 4).ToString("yyyy-MM"), groups[^1]);
        Assert.Equal((5, "the oldest months"), (summary.GetProperty("more_groups").GetInt32(), summary.GetProperty("more_groups_are").GetString()));
    }
    [Fact]
    public async Task Summaries_leave_transfers_out_and_group_as_asked()
    {
        await Seed();
        await Add("Arbeitgeber", 3000_00, "2026-05-28", "Einkommen");
        await Add("REWE 1", -40_00, "2026-05-10", "Lebensmittel");
        await Add("REWE 2", -60_00, "2026-06-10", "Lebensmittel");
        await Add("Aral", -50_00, "2026-06-11", "Mobilität");
        await Add("Sparen", -500_00, "2026-06-02", null, transferTo: _pocket);

        var byCategory = Parse(await Tools.RunAsync("summarize", Input(new { from = "2026-05-01", to = "2026-06-30", group_by = "category" }), default));
        var byMonth = Parse(await Tools.RunAsync("summarize", Input(new { from = "2026-05-01", to = "2026-06-30", group_by = "month" }), default));
        var byCounterparty = Parse(await Tools.RunAsync("summarize", Input(new { from = "2026-05-01", to = "2026-06-30", group_by = "counterparty", category = "lebensmittel" }), default));

        Assert.Equal((3000m, 150m), (byCategory.GetProperty("income").GetDecimal(), byCategory.GetProperty("expenses").GetDecimal()));
        Assert.Equal(["Einkommen", "Lebensmittel", "Mobilität"], Groups(byCategory));
        Assert.Equal(["2026-05", "2026-06"], Groups(byMonth));
        Assert.Equal(110m, byMonth.GetProperty("groups")[1].GetProperty("expenses").GetDecimal());
        // Card payments with changing numbers are one counterparty.
        var rewe = Assert.Single(byCounterparty.GetProperty("groups").EnumerateArray());
        Assert.Equal((100m, 2), (rewe.GetProperty("expenses").GetDecimal(), rewe.GetProperty("bookings").GetInt32()));
    }

    [Fact]
    public async Task Search_filters_combine()
    {
        await Seed();
        await Add("Arbeitgeber", 3000_00, "2026-05-28", "Einkommen");
        await Add("Shop", -20_00, "2026-06-01", "Shopping");
        await Add("Shop", -200_00, "2026-06-02", "Shopping");
        await Add("Kiosk", -3_00, "2026-06-03", null);
        await Add("Sparen", -500_00, "2026-06-02", null, transferTo: _pocket);

        async Task<int> Count(object input) =>
            Parse(await Tools.RunAsync("search_transactions", Input(input), default)).GetProperty("matches").GetInt32();

        Assert.Equal(4, await Count(new { }));
        Assert.Equal(5, await Count(new { include_transfers = true }));
        Assert.Equal(3, await Count(new { direction = "out" }));
        Assert.Equal(1, await Count(new { direction = "in" }));
        Assert.Equal(1, await Count(new { category = "none" }));
        Assert.Equal(1, await Count(new { category = "Shopping", min_amount = 100 }));
        Assert.Equal(2, await Count(new { max_amount = 20 }));
        Assert.Equal(2, await Count(new { from = "2026-06-02", to = "2026-06-03" }));
        Assert.Single(Parse(await Tools.RunAsync("search_transactions", Input(new { limit = 1 }), default)).GetProperty("bookings").EnumerateArray());
    }

    [Fact]
    public async Task Bad_tool_input_goes_back_to_claude_as_an_error()
    {
        await Seed();
        _model.Steps.Enqueue(_ => FakeChatModel.Call("search_transactions", new { category = "Urlaub" }));
        ToolResult? result = null;
        _model.Steps.Enqueue(c =>
        {
            result = ((ToolResultsTurn)c.Turns[^1]).Results.Single();
            return new ModelReply("Diese Kategorie gibt es nicht.", []);
        });

        await Chat.AskAsync(new ChatConversation(), "Was habe ich für Urlaub ausgegeben?");

        Assert.True(result!.IsError);
        Assert.Contains("Freizeit & Reisen", result.Content);
    }

    [Fact]
    public async Task A_failed_request_leaves_the_conversation_as_it_was()
    {
        await Seed();
        var conversation = new ChatConversation();
        await Chat.AskAsync(conversation, "Hallo");
        _model.Steps.Enqueue(_ => FakeChatModel.Call("list_accounts", new { }));
        _model.Steps.Enqueue(_ => throw new HttpRequestException("overloaded"));

        await Assert.ThrowsAsync<HttpRequestException>(() => Chat.AskAsync(conversation, "Wie viel habe ich?"));

        Assert.Equal(2, conversation.Turns.Count);
    }

    [Fact]
    public async Task Too_many_rounds_end_with_an_answer_of_our_own()
    {
        await Seed();
        for (var i = 0; i < ChatService.MaxRounds; i++)
        {
            var id = $"t{i}";
            _model.Steps.Enqueue(_ => FakeChatModel.Call("list_categories", new { }, id));
        }
        var conversation = new ChatConversation();

        var answer = await Chat.AskAsync(conversation, "Frage");

        Assert.Contains("noch keine Antwort", answer);
        Assert.IsType<AssistantTurn>(conversation.Turns[^1]);
        Assert.Equal(ChatService.MaxRounds, _model.TurnsSeen.Count);
    }

    [Fact]
    public async Task Accounts_categories_and_recurring_payments_are_listed()
    {
        await Seed();
        foreach (var d in new[] { "2026-02-05", "2026-03-05", "2026-04-05", "2026-05-05", "2026-06-05" }) await Add("Netflix", -12_99, d, null);
        await using (var db = _server.Db())
            await db.Accounts.Where(a => a.Id == _giro.Id).ExecuteUpdateAsync(s => s.SetProperty(a => a.BalanceMinor, 1234_56));

        var accounts = Parse(await Tools.RunAsync("list_accounts", Input(new { }), default));
        var categories = await Tools.RunAsync("list_categories", Input(new { }), default);
        var recurring = Parse(await Tools.RunAsync("recurring_payments", Input(new { }), default));

        Assert.Equal(("Girokonto", 1234.56m), (accounts[0].GetProperty("name").GetString(), accounts[0].GetProperty("balance").GetDecimal()));
        Assert.Equal("Tagesgeld", accounts.EnumerateArray().Select(a => a.GetProperty("kind").GetString()).Last());
        Assert.Contains("Lebensmittel", categories);
        Assert.Equal(("Netflix", 12.99m, "Monthly"), (recurring[0].GetProperty("name").GetString(), recurring[0].GetProperty("last_amount").GetDecimal(),
            recurring[0].GetProperty("interval").GetString()));
        await Assert.ThrowsAsync<ArgumentException>(() => Tools.RunAsync("delete_everything", Input(new { }), default));
    }

    [Fact]
    public async Task The_chat_page_offers_examples_and_without_a_key_says_what_is_missing()
    {
        var html = WebUtility.HtmlDecode(await _server.CreateClient().GetStringAsync("/chat"));
        Assert.Contains("Wofür habe ich letzten Monat am meisten ausgegeben?", html);

        await using var without = new TestServer();
        Assert.Contains("Anthropic__ApiKey", WebUtility.HtmlDecode(await without.CreateClient().GetStringAsync("/chat")));
    }

    private static JsonElement Input(object o) => JsonSerializer.SerializeToElement(o);

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static List<string?> Groups(JsonElement summary) =>
        summary.GetProperty("groups").EnumerateArray().Select(g => g.GetProperty("group").GetString()).ToList();

    private async Task Seed()
    {
        await using var db = _server.Db();
        _giro = new Account { IdentificationHash = "g", Currency = "EUR", Name = "Girokonto" };
        _pocket = new Account { IdentificationHash = "p", Currency = "EUR", Name = "Tagesgeld", Kind = AccountKind.Savings };
        db.Accounts.AddRange(_giro, _pocket);
        await db.SaveChangesAsync();
    }

    private async Task Add(string? counterparty, long amountMinor, string date, string? category, string? iban = null,
        string? purpose = null, Account? transferTo = null, bool pending = false)
    {
        await using var db = _server.Db();
        int? categoryId = category is null ? null : (await db.Categories.SingleAsync(c => c.Name == category)).Id;
        var now = _server.Time.GetUtcNow();
        db.Transactions.Add(new Transaction
        {
            AccountId = _giro.Id, ExternalId = $"ref:{_n++}", Currency = "EUR", AmountMinor = amountMinor, BookingDate = DateOnly.Parse(date),
            CounterpartyName = counterparty, CounterpartyIban = iban, RemittanceInformation = purpose, ImportedAt = now, UpdatedAt = now,
            TransferAccountId = transferTo?.Id, CategoryId = categoryId, Status = pending ? TransactionStatus.Pending : TransactionStatus.Booked,
            CategorySource = categoryId is null ? CategorySource.None : CategorySource.User,
        });
        await db.SaveChangesAsync();
    }

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();
}
