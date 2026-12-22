using Microsoft.EntityFrameworkCore;

namespace FinanceManager.Web.Data;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<BankConnection> Connections => Set<BankConnection>();
    public DbSet<Account> Accounts => Set<Account>();
    public DbSet<Transaction> Transactions => Set<Transaction>();
    public DbSet<PushSubscription> PushSubscriptions => Set<PushSubscription>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<AppSetting> Settings => Set<AppSetting>();
    public DbSet<Category> Categories => Set<Category>();
    public DbSet<CategoryRule> CategoryRules => Set<CategoryRule>();
    public DbSet<MonthlyReport> Reports => Set<MonthlyReport>();

    /// <summary>Unicode-aware lower case in queries (see <see cref="SqliteFunctions"/>).</summary>
    [DbFunction(SqliteFunctions.Lower, IsBuiltIn = false)]
    public static string? Lower(string? value) => throw new NotSupportedException("Only for queries.");

    protected override void ConfigureConventions(ModelConfigurationBuilder builder)
    {
        // SQLite cannot compare or order DateTimeOffset; stored as UTC ticks it can.
        builder.Properties<DateTimeOffset>().HaveConversion<DateTimeOffsetToUtcTicks>();
        builder.Properties<Enum>().HaveConversion<string>().HaveMaxLength(32);
    }

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<BankConnection>(e =>
        {
            e.ToTable("connections");
            e.HasIndex(c => c.State).IsUnique();
            e.Property(c => c.AspspName).HasMaxLength(200);
            e.Property(c => c.AspspCountry).HasMaxLength(2);
        });
        model.Entity<Account>(e =>
        {
            e.ToTable("accounts");
            e.HasIndex(a => a.IdentificationHash).IsUnique();
            e.HasOne(a => a.Connection).WithMany(c => c.Accounts).OnDelete(DeleteBehavior.SetNull);
            e.Ignore(a => a.Balance);
            e.Ignore(a => a.Label);
            e.Ignore(a => a.OwnIban);
            e.Property(a => a.DisplayName).HasMaxLength(100);
        });
        model.Entity<Transaction>(e =>
        {
            e.ToTable("transactions");
            e.HasIndex(t => new { t.AccountId, t.ExternalId }).IsUnique();
            e.HasIndex(t => t.BookingDate);
            e.HasOne(t => t.Account).WithMany(a => a.Transactions).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(t => t.TransferAccount).WithMany().HasForeignKey(t => t.TransferAccountId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(t => t.Category).WithMany().HasForeignKey(t => t.CategoryId).OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(t => t.CategoryId);
            e.Ignore(t => t.Amount);
        });
        model.Entity<PushSubscription>(e =>
        {
            e.ToTable("push_subscriptions");
            e.HasIndex(p => p.Endpoint).IsUnique();
        });
        model.Entity<Notification>(e =>
        {
            e.ToTable("notifications");
            e.HasIndex(n => n.Key).IsUnique();
            e.HasIndex(n => n.CreatedAt);
        });
        model.Entity<Category>(e =>
        {
            e.ToTable("categories");
            e.HasIndex(c => c.Name).IsUnique();
            e.Property(c => c.Name).HasMaxLength(50);
            e.Property(c => c.Description).HasMaxLength(300);
            e.Ignore(c => c.Budget);
        });
        model.Entity<CategoryRule>(e =>
        {
            e.ToTable("category_rules");
            e.HasIndex(r => new { r.Counterparty, r.Incoming }).IsUnique();
            e.HasOne(r => r.Category).WithMany().OnDelete(DeleteBehavior.Cascade);
        });
        model.Entity<MonthlyReport>(e =>
        {
            e.ToTable("monthly_reports");
            e.HasIndex(r => r.Month).IsUnique();
            e.Property(r => r.Headline).HasMaxLength(300);
        });
        model.Entity<AppSetting>(e =>
        {
            e.ToTable("settings");
            e.HasKey(s => s.Key);
            e.Property(s => s.Key).HasMaxLength(100);
        });
    }
}

/// <summary>Stores <see cref="DateTimeOffset"/> as UTC ticks (sortable in SQLite) and reads it back as UTC.</summary>
internal sealed class DateTimeOffsetToUtcTicks() : Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTimeOffset, long>(
    v => v.UtcTicks, v => new DateTimeOffset(v, TimeSpan.Zero));
