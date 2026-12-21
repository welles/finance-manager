using FinanceManager.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace FinanceManager.Tests;

public sealed class DatabaseTests
{
    [Fact]
    public async Task Migrations_match_the_model()
    {
        await using var server = new TestServer();
        _ = server.CreateClient();
        await using var db = server.Db();
        Assert.False(db.Database.HasPendingModelChanges());
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
    }

    [Fact]
    public async Task Transactions_are_unique_per_account_and_external_id()
    {
        await using var server = new TestServer();
        _ = server.CreateClient();
        await using var db = server.Db();
        var account = new Account { IdentificationHash = "h", Currency = "EUR" };
        db.Accounts.Add(account);
        db.Transactions.Add(NewTransaction(account, "ref-1"));
        await db.SaveChangesAsync();

        db.Transactions.Add(NewTransaction(account, "ref-1"));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task Dates_and_amounts_round_trip()
    {
        await using var server = new TestServer();
        _ = server.CreateClient();
        var at = new DateTimeOffset(2026, 6, 15, 12, 30, 0, TimeSpan.FromHours(2));
        await using (var db = server.Db())
        {
            var account = new Account { IdentificationHash = "h", Currency = "EUR", BalanceMinor = 123_45, BalanceAt = at };
            db.Accounts.Add(account);
            db.Transactions.Add(NewTransaction(account, "ref-1"));
            await db.SaveChangesAsync();
        }
        await using (var db = server.Db())
        {
            var account = await db.Accounts.Include(a => a.Transactions).SingleAsync();
            Assert.Equal(123.45m, account.Balance);
            Assert.Equal(at, account.BalanceAt);
            var t = Assert.Single(account.Transactions);
            Assert.Equal(-19.99m, t.Amount);
            Assert.Equal(new DateOnly(2026, 6, 14), t.BookingDate);
            Assert.Equal(TransactionStatus.Booked, t.Status);
        }
    }

    private static Transaction NewTransaction(Account account, string externalId) => new()
    {
        Account = account,
        ExternalId = externalId,
        AmountMinor = -19_99,
        Currency = "EUR",
        BookingDate = new DateOnly(2026, 6, 14),
    };
}
