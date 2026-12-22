namespace FinanceManager.Web.Services;

/// <summary>Claude API settings (<c>Anthropic__ApiKey</c>, ...); without a key the categorisation only applies rules.</summary>
public sealed class ClaudeOptions
{
    public const string Section = "Anthropic";

    public string? ApiKey { get; set; }

    public string Model { get; set; } = "claude-opus-5-5";

    /// <summary>Sorting bookings into a fixed list needs little thinking.</summary>
    public string Effort { get; set; } = "low";

    /// <summary>The monthly report weighs figures against each other.</summary>
    public string ReportEffort { get; set; } = "medium";

    /// <summary>The chat looks things up with tools and weighs figures.</summary>
    public string ChatEffort { get; set; } = "medium";

    /// <summary>Bookings per request.</summary>
    public int BatchSize { get; set; } = 40;

    /// <summary>Upper bound per run, so a first run over two years of history stays a known cost; the next run goes on.</summary>
    public int MaxPerRun { get; set; } = 1000;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ApiKey);
}
