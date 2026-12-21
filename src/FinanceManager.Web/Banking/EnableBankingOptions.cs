namespace FinanceManager.Web.Banking;

public sealed class EnableBankingOptions
{
    public const string Section = "EnableBanking";

    public string BaseUrl { get; set; } = "https://api.enablebanking.com";

    /// <summary>Application id from the Enable Banking control panel (the JWT's <c>kid</c>).</summary>
    public string? ApplicationId { get; set; }

    /// <summary>The application's RSA private key as PEM, or <see cref="PrivateKeyPath"/>.</summary>
    public string? PrivateKey { get; set; }

    public string? PrivateKeyPath { get; set; }

    /// <summary>Exact ASPSP name; empty: the first German bank whose name contains "C24".</summary>
    public string? AspspName { get; set; }

    public string Country { get; set; } = "DE";

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ApplicationId) && (!string.IsNullOrWhiteSpace(PrivateKey) || !string.IsNullOrWhiteSpace(PrivateKeyPath));
}
