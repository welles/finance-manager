namespace FinanceManager.Web.Banking;

public sealed class SyncOptions
{
    public const string Section = "FinanceManager:Sync";

    /// <summary>Runs the background sync; off in tests, which call <see cref="SyncService"/> directly.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Banks allow about four fetches a day without the user present: every six hours.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromHours(6);

    /// <summary>How far back the first sync of an account reaches (the bank may give less).</summary>
    public int InitialDays { get; set; } = 730;

    /// <summary>Days fetched again before the newest booked transaction: late bookings and corrections.</summary>
    public int OverlapDays { get; set; } = 14;
}
