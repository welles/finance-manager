using System.Net;
using FinanceManager.Web.Banking;
using FinanceManager.Web.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FinanceManager.Tests;

public sealed class SyncTests : IAsyncDisposable
{
    private readonly FakeBank _bank = new();
    private readonly TestServer _server;

    public SyncTests()
    {
        _server = new TestServer(services: s => s.Replace(ServiceDescriptor.Singleton<IEnableBankingApi>(_bank)),
            settings: BankConnectionTests.Configured);
        _ = _server.CreateClient();
    }

    private SyncService Sync => _server.Get<SyncService>();

    [Fact]
    public async Task Nothing_connected_skips()
    {
        Assert.False((await Sync.SyncAsync()).Ran);
    }

    [Fact]
    public async Task First_sync_stores_transactions_with_signs_and_counterparties()
    {
        await Connect();
        _bank.Transactions["uid-1"] =
        [
            FakeBank.Debit("r1", "12.34", "2026-06-10", "REWE Markt", remittance: ["Einkauf ", "Karte 1234"]),
            FakeBank.Credit("r2", "2500.00", "2026-06-01", "Arbeitgeber GmbH"),
        ];
        _bank.Balances["uid-1"] = [new Balance(null, new Money("EUR", "1234.56"), "CLBD", null, null), new Balance(null, new Money("EUR", "1200.00"), "ITAV", null, null)];

        var result = await Sync.SyncAsync();

        Assert.Equal((true, 2, 0, 0, (string?)null), (result.Ran, result.Added, result.Updated, result.Pending, result.Error));
        Assert.Equal(("uid-1", new DateOnly(2024, 6, 15)), Assert.Single(_bank.TransactionRequests));
        await using var db = _server.Db();
        var transactions = await db.Transactions.OrderBy(t => t.BookingDate).ToListAsync();
        Assert.Equal([2500.00m, -12.34m], transactions.Select(t => t.Amount));
        Assert.Equal(["Arbeitgeber GmbH", "REWE Markt"], transactions.Select(t => t.CounterpartyName));
        Assert.Equal("Einkauf Karte 1234", transactions[1].RemittanceInformation);
        Assert.Equal("DE02120300000000202051", transactions[1].CounterpartyIban);
        Assert.Equal("ref:r1", transactions[1].ExternalId);

        var account = await db.Accounts.Include(a => a.Connection).SingleAsync();
        Assert.Equal((1200.00m, "ITAV"), (account.Balance, account.BalanceType));
        Assert.Equal(_server.Time.GetUtcNow(), account.Connection!.LastSyncAt);
    }

    [Fact]
    public async Task Repeated_sync_adds_no_duplicates_and_fetches_from_the_overlap()
    {
        await Connect();
        _bank.Transactions["uid-1"] = [FakeBank.Debit("r1", "12.34", "2026-06-10", "Shop"), FakeBank.Debit(null, "5.00", "2026-06-11", "Bäcker")];
        await Sync.SyncAsync();

        _bank.Transactions["uid-1"].Add(FakeBank.Debit("r3", "7.00", "2026-06-12", "Kiosk"));
        var result = await Sync.SyncAsync();

        Assert.Equal((1, 0), (result.Added, result.Updated));
        Assert.Equal(new DateOnly(2026, 5, 28), _bank.TransactionRequests[1].From);
        await using var db = _server.Db();
        Assert.Equal(3, await db.Transactions.CountAsync());
    }

    [Fact]
    public async Task Identical_transactions_without_reference_are_kept_apart()
    {
        await Connect();
        _bank.Transactions["uid-1"] = [FakeBank.Debit(null, "2.50", "2026-06-10", "Automat"), FakeBank.Debit(null, "2.50", "2026-06-10", "Automat")];
        await Sync.SyncAsync();
        await Sync.SyncAsync();

        await using var db = _server.Db();
        Assert.Equal(2, await db.Transactions.CountAsync());
    }

    [Fact]
    public async Task Changed_booking_is_updated()
    {
        await Connect();
        _bank.Transactions["uid-1"] = [FakeBank.Debit("r1", "12.34", "2026-06-10", "Shop")];
        await Sync.SyncAsync();
        _bank.Transactions["uid-1"] = [FakeBank.Debit("r1", "12.34", "2026-06-10", "Shop GmbH")];

        var result = await Sync.SyncAsync();

        Assert.Equal((0, 1), (result.Added, result.Updated));
        await using var db = _server.Db();
        Assert.Equal("Shop GmbH", (await db.Transactions.SingleAsync()).CounterpartyName);
    }

    [Fact]
    public async Task A_changed_text_is_named_again_but_keeps_what_the_user_entered()
    {
        await Connect();
        _bank.Transactions["uid-1"] = [FakeBank.Debit("r1", "12.34", "2026-06-10", "Shop"), FakeBank.Debit("r2", "5.00", "2026-06-10", "Shop")];
        await Sync.SyncAsync();
        await using (var db = _server.Db())
        {
            // The counterparty of the first is known by its spelling only, Claude was not asked yet.
            db.Counterparties.Add(new Counterparty { Name = "Laden" });
            await db.SaveChangesAsync();
            await db.Transactions.ExecuteUpdateAsync(s => s.SetProperty(t => t.CounterpartyId, 1).SetProperty(t => t.DisplayPurpose, "Schuhe"));
            await db.Transactions.Where(t => t.ExternalId == "ref:r2").ExecuteUpdateAsync(s => s
                .SetProperty(t => t.NameByUser, true).SetProperty(t => t.PurposeByUser, true).SetProperty(t => t.NamingDone, true));
        }
        _bank.Transactions["uid-1"] = [FakeBank.Debit("r1", "12.34", "2026-06-10", "Shop GmbH"), FakeBank.Debit("r2", "5.00", "2026-06-10", "Shop GmbH")];

        await Sync.SyncAsync();

        await using var after = _server.Db();
        var stored = await after.Transactions.OrderBy(t => t.ExternalId).ToListAsync();
        Assert.Equal([null, 1], stored.Select(t => t.CounterpartyId));
        Assert.Equal([null, "Schuhe"], stored.Select(t => t.DisplayPurpose));
        Assert.All(stored, t => Assert.False(t.NamingDone));
    }

    [Fact]
    public async Task Pending_transactions_are_replaced_by_their_booking()
    {
        await Connect();
        _bank.Transactions["uid-1"] = [FakeBank.Debit(null, "30.00", "2026-06-14", "Tankstelle", status: "PDNG")];
        Assert.Equal(1, (await Sync.SyncAsync()).Pending);

        _bank.Transactions["uid-1"] = [FakeBank.Debit("r9", "30.00", "2026-06-15", "Tankstelle")];
        await Sync.SyncAsync();

        await using var db = _server.Db();
        var t = await db.Transactions.SingleAsync();
        Assert.Equal((TransactionStatus.Booked, "ref:r9"), (t.Status, t.ExternalId));
    }

    [Fact]
    public async Task Cancelled_transactions_are_skipped()
    {
        await Connect();
        _bank.Transactions["uid-1"] = [FakeBank.Debit("r1", "1.00", "2026-06-10", status: "CNCL")];
        await Sync.SyncAsync();
        await using var db = _server.Db();
        Assert.Empty(await db.Transactions.ToListAsync());
    }

    [Fact]
    public async Task Expired_session_marks_the_connection()
    {
        await Connect();
        _bank.FailWith = new EnableBankingException(HttpStatusCode.UnprocessableEntity, "EXPIRED_SESSION", "Session expired");

        var result = await Sync.SyncAsync();

        Assert.Contains("neu verbinden", result.Error);
        await using var db = _server.Db();
        var connection = await db.Connections.SingleAsync();
        Assert.Equal(ConnectionStatus.Expired, connection.Status);
        Assert.Equal(result.Error, connection.LastSyncError);
    }

    [Fact]
    public async Task Rate_limit_keeps_the_connection_and_the_data()
    {
        await Connect();
        _bank.Transactions["uid-1"] = [FakeBank.Debit("r1", "1.00", "2026-06-10")];
        await Sync.SyncAsync();
        _bank.FailWith = new EnableBankingException(HttpStatusCode.TooManyRequests, "ASPSP_RATE_LIMIT_EXCEEDED", "limit");

        var result = await Sync.SyncAsync();

        Assert.Contains("Tageslimit", result.Error);
        await using var db = _server.Db();
        Assert.Equal(ConnectionStatus.Active, (await db.Connections.SingleAsync()).Status);
        Assert.Equal(1, await db.Transactions.CountAsync());
    }

    [Fact]
    public async Task Consent_past_its_end_expires_without_asking_the_bank()
    {
        await Connect();
        _server.Time.SetUtcNow(_bank.SessionValidUntil.AddMinutes(1));

        await Sync.SyncAsync();

        Assert.Empty(_bank.TransactionRequests);
        await using var db = _server.Db();
        Assert.Equal(ConnectionStatus.Expired, (await db.Connections.SingleAsync()).Status);
    }

    [Fact]
    public async Task Transactions_older_than_requested_do_not_break_the_sync()
    {
        await Connect();
        _bank.IgnoreFrom = true;
        _bank.Transactions["uid-1"] = [FakeBank.Debit("old", "1.00", "2026-01-02"), FakeBank.Debit("r1", "2.00", "2026-06-10")];
        await Sync.SyncAsync();
        _bank.Transactions["uid-1"].Add(FakeBank.Debit("r2", "3.00", "2026-06-12"));

        var result = await Sync.SyncAsync();

        Assert.Equal((1, (string?)null), (result.Added, result.Error));
        await using var db = _server.Db();
        Assert.Equal(3, await db.Transactions.CountAsync());
    }

    [Fact]
    public async Task Unchanged_pending_transactions_are_replaced_without_conflict()
    {
        await Connect();
        _bank.Transactions["uid-1"] = [FakeBank.Debit(null, "30.00", "2026-06-14", "Tankstelle", status: "PDNG")];
        await Sync.SyncAsync();
        var result = await Sync.SyncAsync();

        Assert.Equal((1, (string?)null), (result.Pending, result.Error));
        await using var db = _server.Db();
        Assert.Equal(1, await db.Transactions.CountAsync());
    }

    [Fact]
    public async Task The_same_entry_twice_in_one_fetch_is_stored_once()
    {
        await Connect();
        _bank.Transactions["uid-1"] = [FakeBank.Debit("r1", "1.00", "2026-06-10"), FakeBank.Debit("r1", "1.00", "2026-06-10")];
        var result = await Sync.SyncAsync();

        Assert.Equal((1, (string?)null), (result.Added, result.Error));
    }

    [Fact]
    public async Task Transactions_without_any_date_are_skipped()
    {
        await Connect();
        _bank.Transactions["uid-1"] = [FakeBank.Debit("r1", "1.00", "2026-06-10") with { BookingDate = null, ValueDate = null }];
        var result = await Sync.SyncAsync();

        Assert.Equal((0, (string?)null), (result.Added, result.Error));
    }

    [Fact]
    public async Task Unexpected_errors_are_recorded_and_roll_back()
    {
        await Connect();
        _bank.Transactions["uid-1"] = [FakeBank.Debit(null, "30.00", "2026-06-14", status: "PDNG")];
        await Sync.SyncAsync();
        _bank.FailWith = new FormatException("bad amount");

        var result = await Sync.SyncAsync();

        Assert.Equal("Abruf fehlgeschlagen: bad amount", result.Error);
        await using var db = _server.Db();
        Assert.Equal(result.Error, (await db.Connections.SingleAsync()).LastSyncError);
        Assert.Equal(1, await db.Transactions.CountAsync());
    }

    private async Task Connect()
    {
        var connections = _server.Get<BankConnectionService>();
        await connections.StartAsync("https://x/bank/callback");
        Assert.True((await connections.CompleteAsync("c", _bank.Authorizations[^1].State, null, null)).Success);
    }

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();
}

public sealed class SyncWorkerTests
{
    [Fact]
    public async Task Connecting_triggers_a_sync_in_the_background()
    {
        var bank = new FakeBank();
        bank.Transactions["uid-1"] = [FakeBank.Debit("r1", "1.00", "2026-06-10")];
        var settings = new Dictionary<string, string>(BankConnectionTests.Configured) { ["FinanceManager:Sync:Enabled"] = "true" };
        await using var server = new TestServer(services: s => s.Replace(ServiceDescriptor.Singleton<IEnableBankingApi>(bank)), settings: settings);
        var http = server.CreateClient(new() { AllowAutoRedirect = false });

        await server.Get<BankConnectionService>().StartAsync("https://x/bank/callback");
        await http.GetAsync($"/bank/callback?code=c&state={bank.Authorizations[0].State}");

        for (var i = 0; i < 100; i++)
        {
            await using var db = server.Db();
            if (await db.Transactions.AnyAsync()) return;
            await Task.Delay(50);
        }
        Assert.Fail("No sync after connecting");
    }
}

public sealed class SyncWorkerReminderTests
{
    [Fact]
    public async Task Worker_checks_the_reminders_after_a_sync()
    {
        var bank = new FakeBank();
        var settings = new Dictionary<string, string>(BankConnectionTests.Configured) { ["FinanceManager:Sync:Enabled"] = "true" };
        await using var server = new TestServer(services: s => s.Replace(ServiceDescriptor.Singleton<IEnableBankingApi>(bank)), settings: settings);
        bank.SessionValidUntil = server.Time.GetUtcNow().AddDays(5);
        var http = server.CreateClient(new() { AllowAutoRedirect = false });

        await server.Get<BankConnectionService>().StartAsync("https://x/bank/callback");
        await http.GetAsync($"/bank/callback?code=c&state={bank.Authorizations[0].State}");

        var notifications = server.Get<FinanceManager.Web.Notifications.NotificationService>();
        for (var i = 0; i < 100; i++)
        {
            if ((await notifications.GetLatestAsync(10)).Any(n => n.Title == "Kontozugriff läuft ab")) return;
            await Task.Delay(50);
        }
        Assert.Fail("No reminder after the sync");
    }
}
