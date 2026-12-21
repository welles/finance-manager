using System.Net;
using FinanceManager.Web.Banking;
using FinanceManager.Web.Data;
using FinanceManager.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FinanceManager.Tests;

/// <summary>Several own accounts (C24: Girokonto, pockets, a Tagesgeld without IBAN) and the transfers between them.</summary>
public sealed class AccountTests : IAsyncDisposable
{
    private const string GiroIban = "DE89370400440532013000";
    private const string PocketIban = "DE75512108001245126199";
    private const string Shop = "DE02120300000000202051";
    private const string Friend = "DE44500105175407324931";

    private readonly FakeBank _bank = new();
    private readonly TestServer _server;
    private Account _giro = null!, _pocket = null!, _savings = null!;

    public AccountTests()
    {
        _server = new TestServer(services: s => s.Replace(ServiceDescriptor.Singleton<IEnableBankingApi>(_bank)),
            settings: BankConnectionTests.Configured);
        _ = _server.CreateClient();
    }

    private TransferDetector Detector => _server.Get<TransferDetector>();
    private AccountService Accounts => _server.Get<AccountService>();

    [Fact]
    public async Task Transfers_with_the_iban_of_an_own_account_are_linked_both_ways()
    {
        await SeedAccounts();
        var debit = await Add(_giro, -50_00, "2026-06-10", PocketIban);
        var credit = await Add(_pocket, 50_00, "2026-06-10", GiroIban);

        await Detector.DetectAsync();

        Assert.Equal((_pocket.Id, _giro.Id), (await Link(debit), await Link(credit)));
    }

    [Fact]
    public async Task Tagesgeld_without_iban_is_found_through_its_partner()
    {
        await SeedAccounts();
        // Girokonto → Tagesgeld: the debit names an IBAN of the Tagesgeld nobody told us, the credit the Girokonto's.
        var toSavings = await Add(_giro, -100_00, "2026-06-12", "DE11 3704 0044 0000 0000 01");
        var arrived = await Add(_savings, 100_00, "2026-06-13", GiroIban);
        // Tagesgeld → Girokonto, neither side with IBAN.
        var back = await Add(_savings, -30_00, "2026-06-14", null);
        var received = await Add(_giro, 30_00, "2026-06-14", null);

        await Detector.DetectAsync();

        Assert.Equal(_savings.Id, await Link(toSavings));
        Assert.Equal(_giro.Id, await Link(arrived));
        Assert.Equal((_giro.Id, _savings.Id), (await Link(back), await Link(received)));
    }

    [Fact]
    public async Task Payments_with_other_people_are_no_transfers()
    {
        await SeedAccounts();
        var shop = await Add(_giro, -20_00, "2026-06-10", Shop);
        var friend = await Add(_pocket, 20_00, "2026-06-10", Friend);
        var sameAccount = await Add(_giro, 20_00, "2026-06-10", null);
        var tooLate = await Add(_savings, 20_00, "2026-06-20", null);

        await Detector.DetectAsync();

        Assert.All([shop, friend, sameAccount, tooLate], id => Assert.Null(Link(id).Result));
    }

    [Fact]
    public async Task Each_transaction_is_paired_once_with_the_closest_date()
    {
        await SeedAccounts();
        var first = await Add(_giro, -10_00, "2026-06-01", null);
        var second = await Add(_giro, -10_00, "2026-06-03", null);
        var credit = await Add(_savings, 10_00, "2026-06-03", null);

        await Detector.DetectAsync();

        Assert.Equal((null, _savings.Id, _giro.Id), (await Link(first), await Link(second), await Link(credit)));
    }

    [Fact]
    public async Task Pairs_without_iban_stay_linked_after_entering_the_tagesgeld_iban()
    {
        await SeedAccounts();
        var back = await Add(_savings, -30_00, "2026-06-14", null);
        var received = await Add(_giro, 30_00, "2026-06-14", null);
        await Detector.DetectAsync();

        await Accounts.UpdateAsync(_savings.Id, "Rücklagen", AccountKind.Savings, "DE83 1111 1111 0000 0000 01");

        Assert.Equal((_giro.Id, _savings.Id), (await Link(back), await Link(received)));
    }

    [Fact]
    public async Task Complete_transfer_by_iban_does_not_take_a_third_booking()
    {
        await SeedAccounts();
        var debit = await Add(_giro, -50_00, "2026-06-10", PocketIban);
        var credit = await Add(_pocket, 50_00, "2026-06-11", GiroIban);
        var deposit = await Add(_pocket, 50_00, "2026-06-10", null, "Bareinzahlung");

        await Detector.DetectAsync();

        Assert.Equal((_pocket.Id, _giro.Id, (int?)null), (await Link(debit), await Link(credit), await Link(deposit)));
    }

    [Fact]
    public async Task Iban_of_another_own_account_is_refused()
    {
        await SeedAccounts();

        var e = await Assert.ThrowsAsync<ArgumentException>(() => Accounts.UpdateAsync(_savings.Id, null, AccountKind.Savings, GiroIban));

        Assert.StartsWith("Diese IBAN gehört schon zu einem anderen Konto.", e.Message);
        await using var db = _server.Db();
        Assert.Null((await db.Accounts.SingleAsync(a => a.Id == _savings.Id)).ManualIban);
    }

    [Fact]
    public async Task Amounts_in_different_currencies_are_no_pair()
    {
        await SeedAccounts();
        await using (var db = _server.Db())
        {
            db.Transactions.Add(new Transaction
            {
                AccountId = _giro.Id, ExternalId = "usd", Currency = "USD", AmountMinor = -100_00, BookingDate = new DateOnly(2026, 6, 10),
            });
            await db.SaveChangesAsync();
        }
        var credit = await Add(_savings, 100_00, "2026-06-10", null);

        await Detector.DetectAsync();

        Assert.Null(await Link(credit));
    }

    [Fact]
    public async Task Payment_to_another_bank_is_no_transfer_to_the_tagesgeld()
    {
        await SeedAccounts();
        // Same day, same amount: the rent (other bank, lower id) and the real transfer (IBAN at the own bank).
        var rent = await Add(_giro, -100_00, "2026-06-12", "DE11 1111 1111 0000 0000 01", "Vermieter");
        var toSavings = await Add(_giro, -100_00, "2026-06-12", "DE11 3704 0044 0000 0000 01");
        var arrived = await Add(_savings, 100_00, "2026-06-12", GiroIban);
        // Interest without IBAN on the Tagesgeld next to a payment of the same amount at another bank.
        var payment = await Add(_giro, -3_21, "2026-06-30", Shop);
        var interest = await Add(_savings, 3_21, "2026-06-30", null);

        await Detector.DetectAsync();

        Assert.Equal(((int?)null, _savings.Id, _giro.Id), (await Link(rent), await Link(toSavings), await Link(arrived)));
        Assert.Equal(((int?)null, (int?)null), (await Link(payment), await Link(interest)));
    }

    [Fact]
    public async Task Card_payments_and_money_from_others_on_accounts_with_iban_are_no_transfers()
    {
        await SeedAccounts();
        // Girokonto and pocket both have an IBAN: their transfers are found by it, chance pairs must not be.
        var card = await Add(_giro, -50_00, "2026-06-10", null, "Kartenzahlung");
        var fromFriend = await Add(_pocket, 50_00, "2026-06-11", Friend);
        var cash = await Add(_pocket, -25_00, "2026-06-10", null, "Bargeld");
        var refund = await Add(_giro, 25_00, "2026-06-10", null, "Erstattung");
        // The Tagesgeld side naming a foreign IBAN does not fit the Girokonto, whose IBAN is known. (The Girokonto
        // side may name any IBAN: it could be the Tagesgeld's, which the bank does not tell.)
        var toSavings = await Add(_savings, -60_00, "2026-06-10", Shop);
        var fromOther = await Add(_giro, 60_00, "2026-06-10", Friend);

        await Detector.DetectAsync();

        Assert.All([card, fromFriend, cash, refund, toSavings, fromOther], id => Assert.Null(Link(id).Result));
    }

    [Fact]
    public async Task Account_number_counts_only_at_the_bank_of_the_own_accounts_and_with_enough_digits()
    {
        await SeedAccounts(savingsNumber: "1234567890");
        var otherBank = await Add(_giro, -75_00, "2026-06-01", "DE00 1111 2222 1234 5678 90");
        await using (var db = _server.Db())
        {
            var shortNumber = new Account { IdentificationHash = "x", Currency = "EUR", Name = "Kurz", AccountNumber = "1" };
            db.Accounts.Add(shortNumber);
            await db.SaveChangesAsync();
        }
        var toOne = await Add(_giro, -9_00, "2026-06-01", "DE00 3704 0044 0000 0000 01");

        await Detector.DetectAsync();

        Assert.Equal((null, null), (await Link(otherBank), await Link(toOne)));
    }

    [Fact]
    public async Task Account_number_of_an_account_without_iban_matches_a_german_iban()
    {
        await SeedAccounts(savingsNumber: "1234567890");
        var debit = await Add(_giro, -75_00, "2026-06-10", "DE00 3704 0044 1234 5678 90");

        await Detector.DetectAsync();

        Assert.Equal(_savings.Id, await Link(debit));
    }

    [Fact]
    public async Task Entered_iban_makes_transfers_recognisable_and_links_are_dropped_again()
    {
        await SeedAccounts();
        var debit = await Add(_giro, -40_00, "2026-06-10", "DE11111111110000000001");
        await Detector.DetectAsync();
        Assert.Null(await Link(debit));

        await Accounts.UpdateAsync(_savings.Id, "Rücklagen", AccountKind.Savings, "de83 1111 1111 0000 0000 01");
        // Not a valid IBAN: refused, nothing changes.
        await Assert.ThrowsAsync<ArgumentException>(() => Accounts.UpdateAsync(_savings.Id, null, AccountKind.Savings, "DE00123"));

        await using (var db = _server.Db())
        {
            var savings = await db.Accounts.SingleAsync(a => a.Id == _savings.Id);
            Assert.Equal(("Rücklagen", "DE83111111110000000001"), (savings.Label, savings.ManualIban));
        }
        Assert.Null(await Link(debit)); // DE83… is not the IBAN the Girokonto named (DE11…)

        await Accounts.UpdateAsync(_savings.Id, "Rücklagen", AccountKind.Savings, null);
        var other = await Add(_giro, -40_00, "2026-06-11", "DE83111111110000000001");
        await Accounts.UpdateAsync(_savings.Id, "Rücklagen", AccountKind.Savings, "DE83 1111 1111 0000 0000 01");
        Assert.Equal(_savings.Id, await Link(other));
    }

    [Fact]
    public async Task Name_and_kind_are_the_users_and_the_bank_iban_stays()
    {
        await SeedAccounts();

        await Accounts.UpdateAsync(_pocket.Id, "  Urlaub ", AccountKind.Savings, "DE83111111110000000001");
        await Accounts.UpdateAsync(_giro.Id, "", AccountKind.Checking, null);

        await using var db = _server.Db();
        var pocket = await db.Accounts.SingleAsync(a => a.Id == _pocket.Id);
        Assert.Equal(("Urlaub", AccountKind.Savings, true, PocketIban, (string?)null),
            (pocket.Label, pocket.Kind, pocket.KindChosen, pocket.OwnIban, pocket.ManualIban));
        var giro = await db.Accounts.SingleAsync(a => a.Id == _giro.Id);
        Assert.Equal(("Girokonto", false), (giro.Label, giro.KindChosen));
        Assert.Equal([AccountKind.Checking, AccountKind.Savings, AccountKind.Savings], (await Accounts.GetAccountsAsync()).Select(a => a.Kind));
    }

    [Fact]
    public async Task Overview_leaves_transfers_out_of_the_month_and_shows_the_accounts()
    {
        await SeedAccounts();
        await Accounts.UpdateAsync(_savings.Id, "Rücklagen", AccountKind.Savings, null);
        await Add(_giro, -100_00, "2026-06-12", null);
        await Add(_savings, 100_00, "2026-06-12", null);
        await Add(_giro, -12_34, "2026-06-13", Shop, "REWE");
        await Add(_giro, 2500_00, "2026-06-01", Friend, "Arbeitgeber");
        await Detector.DetectAsync();

        var overview = await _server.Get<TransactionQueries>().GetOverviewAsync();
        Assert.Equal((2500.00m, -12.34m), (overview.Month.Income, overview.Month.Expenses));
        Assert.Equal(1234.56m + 200m + 5000m, overview.Total);

        var html = WebUtility.HtmlDecode(await _server.CreateClient().GetStringAsync("/"));
        Assert.Contains("Gesamt", html);
        Assert.Contains("6.434,56 €", html);
        Assert.Contains("Rücklagen", html);
        Assert.Contains("Tagesgeld", html);
        Assert.Contains("Umbuchung → Rücklagen", html);
        Assert.Contains("Umbuchung ← Girokonto", html);
        Assert.Contains("+2.487,66 €", html); // month without the transfer
    }

    [Fact]
    public async Task Transactions_can_be_filtered_by_account()
    {
        await SeedAccounts();
        await Add(_giro, -1_00, "2026-06-10", Shop, "Giro-Laden");
        await Add(_pocket, -2_00, "2026-06-11", Shop, "Pocket-Laden");

        var queries = _server.Get<TransactionQueries>();
        Assert.Equal(["Pocket-Laden"], (await queries.SearchAsync(null, 0, 10, _pocket.Id)).Select(t => t.CounterpartyName));
        Assert.Equal(2, (await queries.SearchAsync(null, 0, 10)).Count);
        var html = WebUtility.HtmlDecode(await _server.CreateClient().GetStringAsync("/settings"));
        Assert.Contains("Konten", html);
        Assert.Contains("keine IBAN", html);
    }

    [Fact]
    public async Task Connecting_takes_over_kind_and_account_number_unless_the_user_chose()
    {
        _bank.SessionAccounts =
        [
            new("uid-1", "hash-1", new AccountIdentification(GiroIban), "Girokonto", "C24 Smartkonto", "EUR", "CACC"),
            new("uid-2", "hash-2", new AccountIdentification(null, new GenericIdentification("1234567890", "BBAN")), "Tagesgeld", null, "EUR", "SVGS"),
            new("uid-3", "hash-3", new AccountIdentification(PocketIban), "Pocket Urlaub", null, "EUR", "CACC"),
        ];
        await Connect();

        await using (var db = _server.Db())
        {
            var accounts = await db.Accounts.OrderBy(a => a.Id).ToListAsync();
            Assert.Equal([AccountKind.Checking, AccountKind.Savings, AccountKind.Pocket], accounts.Select(a => a.Kind));
            Assert.Equal(("1234567890", "SVGS", (string?)null), (accounts[1].AccountNumber, accounts[1].CashAccountType, accounts[1].Iban));
            await Accounts.UpdateAsync(accounts[2].Id, null, AccountKind.Savings, null);
        }

        await Connect();

        await using (var db = _server.Db())
            Assert.Equal(AccountKind.Savings, (await db.Accounts.SingleAsync(a => a.IdentificationHash == "hash-3")).Kind);
    }

    [Fact]
    public async Task Sync_links_the_transfers_it_fetched()
    {
        _bank.SessionAccounts =
        [
            new("uid-1", "hash-1", new AccountIdentification(GiroIban), "Girokonto", null, "EUR"),
            new("uid-2", "hash-2", new AccountIdentification(null), "Tagesgeld", null, "EUR", "SVGS"),
        ];
        // The debit names the Tagesgeld's IBAN (at the Girokonto's bank), which the bank does not give for the account.
        _bank.Transactions["uid-1"] = [FakeBank.Debit("r1", "500.00", "2026-06-10", "C24 Tagesgeld") with { CreditorAccount = new AccountIdentification("DE11370400440000000001") }];
        _bank.Transactions["uid-2"] = [FakeBank.Credit("r2", "500.00", "2026-06-10", "Max Mustermann") with { DebtorAccount = new AccountIdentification(GiroIban) }];
        await Connect();

        await _server.Get<SyncService>().SyncAsync();

        await using var db = _server.Db();
        Assert.All(await db.Transactions.ToListAsync(), t => Assert.NotNull(t.TransferAccountId));
    }

    [Theory]
    [InlineData(GiroIban, true)]
    [InlineData(PocketIban, true)]
    [InlineData("DE89370400440532013001", false)]
    [InlineData("DE8937", false)]
    public void Ibans_are_checked(string iban, bool valid) => Assert.Equal(valid, AccountService.IsIban(iban));

    private async Task SeedAccounts(string? savingsNumber = null)
    {
        await using var db = _server.Db();
        _giro = new Account { IdentificationHash = "g", Currency = "EUR", Name = "Girokonto", Iban = GiroIban, BalanceMinor = 1234_56 };
        _pocket = new Account { IdentificationHash = "p", Currency = "EUR", Name = "Pocket", Iban = PocketIban, Kind = AccountKind.Pocket, BalanceMinor = 200_00 };
        _savings = new Account { IdentificationHash = "s", Currency = "EUR", Name = "Tagesgeld", Kind = AccountKind.Savings, AccountNumber = savingsNumber, BalanceMinor = 5000_00 };
        db.Accounts.AddRange(_giro, _pocket, _savings);
        await db.SaveChangesAsync();
    }

    private int _n;

    private async Task<int> Add(Account account, long minor, string date, string? counterpartyIban, string? counterparty = null)
    {
        await using var db = _server.Db();
        var t = new Transaction
        {
            AccountId = account.Id, ExternalId = $"ref:{_n++}", Currency = "EUR", AmountMinor = minor, BookingDate = DateOnly.Parse(date),
            CounterpartyIban = counterpartyIban, CounterpartyName = counterparty,
        };
        db.Transactions.Add(t);
        await db.SaveChangesAsync();
        return t.Id;
    }

    private async Task<int?> Link(int transactionId)
    {
        await using var db = _server.Db();
        return (await db.Transactions.SingleAsync(t => t.Id == transactionId)).TransferAccountId;
    }

    private async Task Connect()
    {
        var connections = _server.Get<BankConnectionService>();
        await connections.StartAsync("https://x/bank/callback");
        Assert.True((await connections.CompleteAsync("c", _bank.Authorizations[^1].State, null, null)).Success);
    }

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();
}

public sealed class AccountKindTests
{
    [Theory]
    [InlineData("SVGS", null, "Konto", AccountKind.Savings)]
    [InlineData("CACC", null, "C24 Tagesgeld", AccountKind.Savings)]
    [InlineData("CACC", null, "Pocket Sparen", AccountKind.Pocket)]
    [InlineData("CACC", null, "Sparen", AccountKind.Checking)]
    [InlineData(null, "C24 Smartkonto", "Girokonto", AccountKind.Checking)]
    public void Kind_is_guessed_from_type_and_names(string? type, string? product, string? name, AccountKind expected) =>
        Assert.Equal(expected, Account.GuessKind(type, product, name));
}
