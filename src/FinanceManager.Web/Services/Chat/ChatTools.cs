using System.Globalization;
using System.Text.Json;
using FinanceManager.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace FinanceManager.Web.Services.Chat;

/// <summary>A tool Claude may call: its name, what it does and its input as JSON Schema.</summary>
public sealed record ChatToolDefinition(string Name, string Description, IReadOnlyDictionary<string, JsonElement> Properties,
    IReadOnlyList<string> Required);

/// <summary>The tools of the chat: they only read. Transfers between own accounts are marked, IBANs never leave the
/// server (counterparties known only by one go by "Überweisung ohne Namen", IBANs in purposes are masked).</summary>
public sealed class ChatTools(IDbContextFactory<AppDbContext> dbFactory, RecurringPayments recurring, TimeProvider time)
{
    internal const int DefaultLimit = 30;
    internal const int MaxLimit = 100;
    internal const int PurposeLength = 200;
    internal const int MaxGroups = 50;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        // Umlauts as they are: read by Claude, not put into HTML.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private const string DataStarts = "data_starts, if given, is the first day the app looks at: earlier bookings are left out, not missing.";

    private static JsonElement Schema(object o) => JsonSerializer.SerializeToElement(o);

    public static readonly IReadOnlyList<ChatToolDefinition> Definitions =
    [
        new("search_transactions",
            "Search the bookings, newest first. All filters are optional and combine. Returns the matching bookings (up to " +
            "limit), how many matched in total and the sum of the booked ones (pending card payments are marked and " +
            "counted apart). Amounts are euros, negative for money going out. " + DataStarts,
            new Dictionary<string, JsonElement>
            {
                ["query"] = Schema(new { type = "string", description = "Text in the counterparty or purpose, case-insensitive" }),
                ["from"] = Schema(new { type = "string", description = "First booking date, yyyy-MM-dd" }),
                ["to"] = Schema(new { type = "string", description = "Last booking date, yyyy-MM-dd (inclusive)" }),
                ["category"] = Schema(new { type = "string", description = "Category name, or \"none\" for bookings without one" }),
                ["direction"] = Schema(new { type = "string", @enum = new[] { "in", "out" }, description = "Only money coming in or going out" }),
                ["min_amount"] = Schema(new { type = "number", description = "Smallest absolute amount in euros" }),
                ["max_amount"] = Schema(new { type = "number", description = "Largest absolute amount in euros" }),
                ["include_transfers"] = Schema(new { type = "boolean", description = "Also transfers between own accounts (default false)" }),
                ["limit"] = Schema(new { type = "integer", description = $"Bookings to return, default {DefaultLimit}, at most {MaxLimit}" }),
            },
            []),
        new("summarize",
            "Totals of income and expenses in a period, grouped by category, counterparty or month. Transfers between own " +
            "accounts are left out. Only booked bookings, no pending ones. Expenses are positive numbers here. " + DataStarts,
            new Dictionary<string, JsonElement>
            {
                ["from"] = Schema(new { type = "string", description = "First booking date, yyyy-MM-dd" }),
                ["to"] = Schema(new { type = "string", description = "Last booking date, yyyy-MM-dd (inclusive)" }),
                ["group_by"] = Schema(new { type = "string", @enum = new[] { "category", "counterparty", "month" } }),
                ["query"] = Schema(new { type = "string", description = "Only bookings with this text in the counterparty or purpose" }),
                ["category"] = Schema(new { type = "string", description = "Only this category" }),
            },
            ["from", "to", "group_by"]),
        new("list_accounts", "The accounts with their kind and current balance.", new Dictionary<string, JsonElement>(), []),
        new("list_categories", "The categories with their description and monthly budget.", new Dictionary<string, JsonElement>(), []),
        new("recurring_payments",
            "Payments that come back at a steady interval (rent, insurance, subscriptions): last amount, interval, next " +
            "expected date, and the price before when it went up recently. " +
            "Recognised with the whole history, so last_date and price_before may lie before data_starts of the other tools.",
            new Dictionary<string, JsonElement>(), []),
    ];

    /// <summary>Runs a tool; the result is JSON for Claude. Throws <see cref="ArgumentException"/> for bad input.</summary>
    public Task<string> RunAsync(string name, JsonElement input, CancellationToken ct) => name switch
    {
        "search_transactions" => SearchAsync(input, ct),
        "summarize" => SummarizeAsync(input, ct),
        "list_accounts" => AccountsAsync(ct),
        "list_categories" => CategoriesAsync(ct),
        "recurring_payments" => RecurringAsync(ct),
        _ => throw new ArgumentException($"Unknown tool {name}."),
    };

    private async Task<string> SearchAsync(JsonElement input, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var query = await FilterAsync(db, input, includeTransfers: Bool(input, "include_transfers") ?? false, ct);
        if (String(input, "direction") is { } direction)
            query = direction switch
            {
                "in" => query.Where(t => t.AmountMinor > 0),
                "out" => query.Where(t => t.AmountMinor < 0),
                _ => throw new ArgumentException("direction must be \"in\" or \"out\"."),
            };
        if (Number(input, "min_amount") is { } min)
        {
            var minor = (long)Math.Round(min * 100);
            query = query.Where(t => t.AmountMinor >= minor || t.AmountMinor <= -minor);
        }
        if (Number(input, "max_amount") is { } max)
        {
            var minor = (long)Math.Round(max * 100);
            query = query.Where(t => t.AmountMinor <= minor && t.AmountMinor >= -minor);
        }
        var limit = Math.Clamp(Int(input, "limit") ?? DefaultLimit, 1, MaxLimit);

        var count = await query.CountAsync(ct);
        // The sum over booked ones, as everywhere else in the app; pending ones are counted apart.
        var sum = await query.Where(t => t.Status == TransactionStatus.Booked).SumAsync(t => t.AmountMinor, ct);
        var pending = await query.CountAsync(t => t.Status == TransactionStatus.Pending, ct);
        var accounts = await db.Accounts.AsNoTracking().ToDictionaryAsync(a => a.Id, a => IbanMask.Mask(a.Label), ct);
        var rows = await query.OrderByDescending(t => t.BookingDate).ThenByDescending(t => t.Id).Take(limit)
            .Select(t => new
            {
                t.BookingDate, t.AmountMinor, t.CounterpartyName, t.CounterpartyIban, Shown = t.Counterparty!.Name, t.RemittanceInformation, t.DisplayPurpose, t.AccountId,
                Category = t.Category!.Name, t.TransferAccountId, t.Status,
            })
            .ToListAsync(ct);
        return JsonSerializer.Serialize(new
        {
            data_starts = await DataStartsAsync(db, ct),
            matches = count,
            sum_booked = sum / 100m,
            pending_matches = pending > 0 ? pending : (int?)null,
            shown = rows.Count,
            bookings = rows.Select(r => new
            {
                date = Day(r.BookingDate),
                amount = r.AmountMinor / 100m,
                counterparty = Counterparty(r.Shown, r.CounterpartyName, r.CounterpartyIban),
                purpose = Purpose(r.DisplayPurpose ?? r.RemittanceInformation),
                category = r.Category,
                account = accounts.GetValueOrDefault(r.AccountId),
                transfer_to_own_account = r.TransferAccountId is { } other ? accounts.GetValueOrDefault(other) ?? "eigenes Konto" : null,
                pending = r.Status == TransactionStatus.Pending ? true : (bool?)null,
            }),
        }, Json);
    }

    private async Task<string> SummarizeAsync(JsonElement input, CancellationToken ct)
    {
        if (Date(input, "from") is null || Date(input, "to") is null) throw new ArgumentException("from and to are required.");
        var groupBy = String(input, "group_by") ?? throw new ArgumentException("group_by is required.");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        // Booked only, like the dashboard's figures, the report and the alerts.
        var rows = await (await FilterAsync(db, input, includeTransfers: false, ct))
            .Where(t => t.Status == TransactionStatus.Booked)
            .Select(t => new { t.BookingDate, t.AmountMinor, t.CounterpartyName, t.CounterpartyIban, Shown = t.Counterparty!.Name, Category = t.Category!.Name })
            .ToListAsync(ct);

        Func<(DateOnly Date, string? Shown, string? Name, string? Iban, string? Category), string> key = groupBy switch
        {
            "category" => r => r.Category ?? "Ohne Kategorie",
            "month" => r => r.Date.ToString("yyyy-MM", CultureInfo.InvariantCulture),
            // By the counterparty key, so card payments with changing numbers end up together.
            "counterparty" => r => r.Shown is { } shown ? "name:" + shown : CounterpartyKey.For(r.Name, r.Iban) ?? "",
            _ => throw new ArgumentException("group_by must be category, counterparty or month."),
        };
        var groups = rows.GroupBy(r => key((r.BookingDate, r.Shown, r.CounterpartyName, r.CounterpartyIban, r.Category)))
            .Select(g =>
            {
                var latest = g.OrderByDescending(r => r.BookingDate).First();
                return new
                {
                    group = groupBy == "counterparty" ? Counterparty(latest.Shown, latest.CounterpartyName, latest.CounterpartyIban) : g.Key,
                    income = g.Where(r => r.AmountMinor > 0).Sum(r => r.AmountMinor) / 100m,
                    expenses = -g.Where(r => r.AmountMinor < 0).Sum(r => r.AmountMinor) / 100m,
                    bookings = g.Count(),
                };
            })
            .ToList();
        groups = groupBy == "month"
            ? groups.OrderBy(g => g.group).ToList()
            : groups.OrderByDescending(g => g.expenses + g.income).ToList();
        return JsonSerializer.Serialize(new
        {
            data_starts = await DataStartsAsync(db, ct),
            income = rows.Where(r => r.AmountMinor > 0).Sum(r => r.AmountMinor) / 100m,
            expenses = -rows.Where(r => r.AmountMinor < 0).Sum(r => r.AmountMinor) / 100m,
            // Months: the newest ones (the oldest are cut); otherwise the largest.
            groups = groupBy == "month" ? groups.TakeLast(MaxGroups) : groups.Take(MaxGroups),
            more_groups = groups.Count > MaxGroups ? groups.Count - MaxGroups : (int?)null,
            more_groups_are = groups.Count > MaxGroups ? (groupBy == "month" ? "the oldest months" : "the smallest groups") : null,
        }, Json);
    }

    private async Task<string> AccountsAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var accounts = await db.Accounts.AsNoTracking().OrderBy(a => a.Id).ToListAsync(ct);
        return JsonSerializer.Serialize(accounts.Select(a => new
        {
            name = IbanMask.Mask(a.Label),
            kind = a.Kind switch { AccountKind.Pocket => "Pocket", AccountKind.Savings => "Tagesgeld", _ => "Girokonto" },
            balance = a.Balance,
            currency = a.Currency,
            balance_at = a.BalanceAt is { } at ? Day(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, time.LocalTimeZone).DateTime)) : null,
        }), Json);
    }

    private async Task<string> CategoriesAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var categories = await db.Categories.AsNoTracking().OrderBy(c => c.SortOrder).ToListAsync(ct);
        return JsonSerializer.Serialize(categories.Select(c => new
        {
            name = c.Name,
            description = string.IsNullOrEmpty(c.Description) ? null : c.Description,
            monthly_budget = c.Budget,
        }), Json);
    }

    private async Task<string> RecurringAsync(CancellationToken ct)
    {
        var payments = await recurring.FindAsync(ct);
        return JsonSerializer.Serialize(payments.Select(p => new
        {
            name = p.Title is null && p.OnlyIban ? WithoutName : NoIban(p.ShownTitle),
            counterparty = p.Title is null ? null : p.OnlyIban ? WithoutName : NoIban(p.Label),
            category = p.Category,
            interval = p.Interval.ToString(),
            last_amount = p.LastAmount,
            last_date = Day(p.LastDate),
            next_date = Day(p.NextDate),
            monthly_cost = Math.Round(p.MonthlyCost, 2),
            price_before = p.PreviousAmount,
        }), Json);
    }

    private static async Task<string?> DataStartsAsync(AppDbContext db, CancellationToken ct) =>
        await db.GetStartDateAsync(ct) is { } start ? Day(start) : null;

    /// <summary>Filters shared by search and summary: period, text, category.</summary>
    private static async Task<IQueryable<Transaction>> FilterAsync(AppDbContext db, JsonElement input, bool includeTransfers, CancellationToken ct)
    {
        var query = db.Transactions.From(await db.GetStartDateAsync(ct)).AsNoTracking();
        if (!includeTransfers) query = query.Where(t => t.TransferAccountId == null);
        if (Date(input, "from") is { } from) query = query.Where(t => t.BookingDate >= from);
        if (Date(input, "to") is { } to) query = query.Where(t => t.BookingDate <= to);
        if (String(input, "query") is { Length: > 0 } text)
        {
            var lower = text.Trim().ToLowerInvariant();
            query = query.Where(t => AppDbContext.Lower(t.CounterpartyName)!.Contains(lower)
                || AppDbContext.Lower(t.RemittanceInformation)!.Contains(lower)
                || AppDbContext.Lower(t.Counterparty!.Name)!.Contains(lower)
                || AppDbContext.Lower(t.DisplayPurpose)!.Contains(lower));
        }
        if (String(input, "category") is { Length: > 0 } category)
        {
            if (category.Equals("none", StringComparison.OrdinalIgnoreCase))
                query = query.Where(t => t.CategoryId == null);
            else
            {
                var all = await db.Categories.AsNoTracking().ToListAsync(ct);
                var match = all.FirstOrDefault(c => c.Name.Equals(category, StringComparison.OrdinalIgnoreCase))
                    ?? throw new ArgumentException($"No category \"{category}\". Categories: {string.Join(", ", all.Select(c => c.Name))}.");
                query = query.Where(t => t.CategoryId == match.Id);
            }
        }
        return query;
    }

    private const string WithoutName = "Überweisung ohne Namen";

    private static string Counterparty(string? shown, string? name, string? iban) => shown is not null ? NoIban(shown) : CounterpartyKey.For(name, iban) switch
    {
        null => "Unbekannt",
        var key when key.StartsWith("iban:", StringComparison.Ordinal) => WithoutName,
        _ => NoIban(name!),
    };

    /// <summary>A name that is an IBAN is no name; an IBAN inside a name is masked.</summary>
    private static string NoIban(string name) => IbanMask.IsOnlyIban(name) ? WithoutName : IbanMask.Mask(name);

    /// <summary>Shortened, with IBANs in it masked.</summary>
    internal static string? Purpose(string? purpose)
    {
        if (string.IsNullOrWhiteSpace(purpose)) return null;
        var masked = IbanMask.Mask(purpose);
        return masked.Length > PurposeLength ? masked[..PurposeLength] + "…" : masked;
    }

    private static string Day(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>The property if given (not null); one of the wrong kind is an error, so a filter is never dropped silently.</summary>
    private static JsonElement? Get(JsonElement input, string name, params JsonValueKind[] kinds)
    {
        if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        return kinds.Contains(v.ValueKind) ? v : throw new ArgumentException($"{name} has the wrong type ({v.ValueKind}).");
    }

    private static string? String(JsonElement input, string name) => Get(input, name, JsonValueKind.String)?.GetString();

    /// <summary>Amounts in euros, up to a billion (beyond that a number only overflows).</summary>
    private static decimal? Number(JsonElement input, string name)
    {
        if (Get(input, name, JsonValueKind.Number) is not { } v) return null;
        return v.TryGetDecimal(out var d) && Math.Abs(d) <= 1_000_000_000m ? d : throw new ArgumentException($"{name} must be an amount up to 1000000000.");
    }

    private static int? Int(JsonElement input, string name)
    {
        if (Get(input, name, JsonValueKind.Number) is not { } v) return null;
        return v.TryGetInt32(out var i) ? i : throw new ArgumentException($"{name} must be a whole number.");
    }

    private static bool? Bool(JsonElement input, string name) => Get(input, name, JsonValueKind.True, JsonValueKind.False)?.GetBoolean();

    private static DateOnly? Date(JsonElement input, string name) => String(input, name) is { } s
        ? DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d
            : throw new ArgumentException($"{name} must be a date yyyy-MM-dd.")
        : null;
}
