using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;

namespace FinTeczka.Application.Tests;

public class AccountServiceTests
{
    [Fact]
    public async Task Create_adds_base_and_additional_cash_accounts_and_securities_account()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");

        var account = await host.Accounts.CreateAsync(user.Id, new AccountInput
        {
            Name = "  XTB  ",
            Broker = BrokerKind.Xtb,
            Wrapper = AccountWrapper.Ike,
            BaseCurrency = "pln",
            AdditionalCurrencies = ["usd", "EUR", "PLN", "USD"],
            AccountNumber = "   ",
            Color = " #4f46e5 ",
            OpenedOn = new DateOnly(2020, 1, 15),
        });
        var second = await host.CreateAccountAsync(user.Id, "mBank");

        var stored = (await host.Access.GetOwnAccountsAsync(user.Id)).Single(a => a.Id == account.Id);
        Assert.Equal("XTB", stored.Name);
        Assert.Equal(AccountWrapper.Ike, stored.Wrapper);
        Assert.False(stored.IsTaxable);
        Assert.Equal("PLN", stored.BaseCurrency);
        // Waluta bazowa pierwsza, pozostałe alfabetycznie - kolejność z repozytorium, niezależna od kolejności dodania.
        Assert.Equal(["PLN", "EUR", "USD"], stored.CashAccounts.Select(c => c.Currency));
        Assert.Equal("Środki USD", stored.CashAccounts[2].Name);
        var securities = Assert.Single(stored.SecuritiesAccounts);
        Assert.Equal(stored.CashAccounts[0].Id, securities.DefaultCashAccountId);
        Assert.Null(stored.AccountNumber);
        Assert.Equal("#4f46e5", stored.Color);
        Assert.Equal(new DateOnly(2020, 1, 15), stored.OpenedOn);
        Assert.Equal(0, stored.SortOrder);
        Assert.Equal(1, second.SortOrder);

        await Assert.ThrowsAsync<DomainException>(() => host.Accounts.CreateAsync(user.Id, new AccountInput { Name = " " }));
    }

    [Fact]
    public async Task AddCashAccount_adds_each_currency_only_once()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id);

        var chf = await host.Accounts.AddCashAccountAsync(user.Id, account.Id, "chf", "  Frank  ");

        Assert.Equal("CHF", chf.Currency);
        Assert.Equal("Frank", chf.Name);
        var reloaded = await host.Access.GetEditableAsync(user.Id, account.Id);
        Assert.Equal(["PLN", "CHF"], reloaded.CashAccounts.Select(c => c.Currency));
        Assert.Equal(chf.Id, reloaded.CashAccounts[1].Id);
        await Assert.ThrowsAsync<DomainException>(() => host.Accounts.AddCashAccountAsync(user.Id, account.Id, "CHF", null));

        var other = await host.RegisterAsync("ola");
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Accounts.AddCashAccountAsync(other.Id, account.Id, "USD", null));
    }

    [Fact]
    public async Task Update_and_rename_sub_accounts()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id, "Stara nazwa");

        await host.Accounts.UpdateAsync(user.Id, account.Id, new AccountInput
        {
            Name = "Nowa nazwa", Broker = BrokerKind.MBank, AdditionalCurrencies = ["EUR"], InstitutionContact = "infolinia", WithholdsTax = false,
        });
        await host.Accounts.RenameSubAccountAsync(user.Id, account.Id, account.CashAccounts[0].Id, "Złotówki");
        await host.Accounts.RenameSubAccountAsync(user.Id, account.Id, account.SecuritiesAccounts[0].Id, "Akcje");

        var reloaded = await host.Access.GetEditableAsync(user.Id, account.Id);
        Assert.Equal("Nowa nazwa", reloaded.Name);
        Assert.Equal(BrokerKind.MBank, reloaded.Broker);
        Assert.Equal("infolinia", reloaded.InstitutionContact);
        Assert.False(reloaded.IsTaxPayer); // jawnie „rozliczam sam”, choć mBank domyślnie jest płatnikiem
        Assert.Equal(["PLN", "EUR"], reloaded.CashAccounts.Select(c => c.Currency));
        Assert.Equal("Złotówki", reloaded.CashAccounts[0].Name);
        Assert.Equal("Akcje", reloaded.SecuritiesAccounts[0].Name);
        await Assert.ThrowsAsync<DomainException>(() => host.Accounts.RenameSubAccountAsync(user.Id, account.Id, Guid.NewGuid(), "x"));
    }

    [Fact]
    public async Task Broker_country_is_stored_as_an_iso_code_and_defaults_to_poland_only_for_polish_brokers()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");

        var foreign = await host.Accounts.CreateAsync(user.Id, new AccountInput { Name = "IB", Broker = BrokerKind.InteractiveBrokers, BrokerCountry = " irlandia " });
        var unknown = await host.CreateAccountAsync(user.Id, "Exante", BrokerKind.Exante);
        var polish = await host.CreateAccountAsync(user.Id, "XTB");

        var stored = (await host.Access.GetOwnAccountsAsync(user.Id)).ToDictionary(a => a.Name);
        Assert.Equal(("IE", "IE"), (stored["IB"].BrokerCountry, stored["IB"].BrokerCountryCode)); // nazwa kraju zamieniona na kod
        Assert.Equal((null, null), (stored["Exante"].BrokerCountry, stored["Exante"].BrokerCountryCode)); // zagraniczny bez kraju - nieustalony
        Assert.Equal((null, "PL"), (stored["XTB"].BrokerCountry, stored["XTB"].BrokerCountryCode)); // polski broker - Polska bez wpisywania
        Assert.NotEqual(foreign.Id, unknown.Id);
        Assert.NotEqual(polish.Id, unknown.Id);

        var error = await Assert.ThrowsAsync<DomainException>(() => host.Accounts.CreateAsync(user.Id,
            new AccountInput { Name = "Zły kraj", Broker = BrokerKind.Other, BrokerCountry = "Atlantyda" }));
        Assert.Contains("Kraj brokera", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Account_gets_the_institution_of_its_broker_or_the_one_typed_in_the_form()
    {
        // B6: instytucja wpisana przy rachunku albo stała instytucja rodzaju (XTB); giełda bez nazwy zostaje bez instytucji.
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var binance = await host.Accounts.CreateAsync(user.Id, new AccountInput { Name = "Krypto", Broker = BrokerKind.CryptoExchange, InstitutionName = "  Binance " });
        var xtb = await host.Accounts.CreateAsync(user.Id, new AccountInput { Name = "XTB", Broker = BrokerKind.Xtb });

        var stored = await host.Access.GetOwnAccountsAsync(user.Id);
        Assert.Equal(("Binance", "Binance"), (stored.Single(a => a.Id == binance.Id).InstitutionName, stored.Single(a => a.Id == binance.Id).InstitutionDisplayName));
        Assert.Equal(("XTB", "XTB"), (stored.Single(a => a.Id == xtb.Id).InstitutionName, stored.Single(a => a.Id == xtb.Id).InstitutionDisplayName));

        await host.Accounts.UpdateAsync(user.Id, binance.Id, new AccountInput { Name = "Krypto", Broker = BrokerKind.CryptoExchange });
        Assert.Equal("Giełda kryptowalut", (await host.Access.GetEditableAsync(user.Id, binance.Id)).InstitutionDisplayName); // bez nazwy - rodzaj
    }

    [Fact]
    public async Task Clearing_all_additional_currencies_in_the_form_saves_the_account()
    {
        // Lista wielokrotnego wyboru może oddać null po odznaczeniu wszystkich walut - zapis nie może się wtedy wywrócić.
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id, "Konto");

        await host.Accounts.UpdateAsync(user.Id, account.Id, new AccountInput { Name = "Konto", AdditionalCurrencies = null! });
        var created = await host.Accounts.CreateAsync(user.Id, new AccountInput { Name = "Drugie", AdditionalCurrencies = null! });

        Assert.Equal(["PLN"], (await host.Access.GetEditableAsync(user.Id, account.Id)).CashAccounts.Select(c => c.Currency));
        Assert.Equal(["PLN"], created.CashAccounts.Select(c => c.Currency));
    }

    [Fact]
    public async Task Deleting_an_account_with_transactions_requires_confirmation()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id);
        var empty = await host.CreateAccountAsync(user.Id, "Puste");
        await host.DepositAsync(user.Id, account, 1000, new DateTime(2025, 9, 1));
        await host.DepositAsync(user.Id, account, 500, new DateTime(2025, 9, 2));

        var ex = await Assert.ThrowsAsync<DomainException>(() => host.Accounts.DeleteAsync(user.Id, account.Id, deleteTransactions: false));
        Assert.Contains("2 operacji", ex.Message, StringComparison.Ordinal);
        Assert.Equal(2, (await host.Access.GetOwnAccountsAsync(user.Id)).Count);

        await host.Accounts.DeleteAsync(user.Id, empty.Id, deleteTransactions: false); // puste konto - bez potwierdzenia
        await host.Accounts.DeleteAsync(user.Id, account.Id, deleteTransactions: true);

        Assert.Empty(await host.Access.GetOwnAccountsAsync(user.Id));
        Assert.Empty(await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([account.Id]));
    }

    [Fact]
    public async Task Account_that_received_transfers_from_another_account_cannot_be_deleted()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var source = await host.CreateAccountAsync(user.Id, "Źródło");
        var target = await host.CreateAccountAsync(user.Id, "Cel");
        await host.DepositAsync(user.Id, source, 1000, new DateTime(2025, 9, 1));
        await host.Transactions.CreateAsync(user.Id, new TransactionInput
        {
            Type = Domain.Transactions.TransactionType.CashTransfer,
            BrokerAccountId = source.Id,
            CashAccountId = source.CashAccounts[0].Id,
            CounterCashAccountId = target.CashAccounts[0].Id,
            GrossAmount = 400,
            Date = new DateTime(2025, 9, 2),
        });

        await Assert.ThrowsAsync<DomainException>(() => host.Accounts.DeleteAsync(user.Id, target.Id, deleteTransactions: true));
        Assert.Equal(2, (await host.Access.GetOwnAccountsAsync(user.Id)).Count);
    }

    [Fact]
    public async Task Account_that_transferred_securities_and_cash_to_another_account_cannot_be_deleted()
    {
        // Po migracji konto źródłowe jest puste (0 papierów, 0 gotówki), ale przeniesienia zapisane są właśnie na nim.
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var source = await host.CreateAccountAsync(user.Id, "Źródło");
        var target = await host.CreateAccountAsync(user.Id, "Cel");
        var pkn = await host.AddInstrumentAsync("PKN.WA", 66m, "PLN", exchange: "WSE");
        await host.DepositAsync(user.Id, source, 1000m, new DateTime(2025, 9, 1));
        await host.TradeAsync(user.Id, source, pkn, Domain.Transactions.TransactionType.Buy, 10, 60m, new DateTime(2025, 9, 2));
        await host.Transactions.CreateAsync(user.Id, new TransactionInput
        {
            Type = Domain.Transactions.TransactionType.SecurityTransfer,
            BrokerAccountId = source.Id,
            SecuritiesAccountId = source.SecuritiesAccounts[0].Id,
            CounterSecuritiesAccountId = target.SecuritiesAccounts[0].Id,
            InstrumentId = pkn.Id,
            Quantity = 10,
            Date = new DateTime(2025, 9, 3, 12, 0, 0),
        });
        await host.Transactions.CreateAsync(user.Id, new TransactionInput
        {
            Type = Domain.Transactions.TransactionType.CashTransfer,
            BrokerAccountId = source.Id,
            CashAccountId = source.CashAccounts[0].Id,
            CounterCashAccountId = target.CashAccounts[0].Id,
            GrossAmount = 400m,
            Date = new DateTime(2025, 9, 3, 12, 0, 0),
        });

        var ex = await Assert.ThrowsAsync<DomainException>(() => host.Accounts.DeleteAsync(user.Id, source.Id, deleteTransactions: true));

        // Ten sam powód interfejs dostaje przed pytaniem o usunięcie (zamiast „Usunąć konto?” zakończonego odmową).
        Assert.Equal(ex.Message, await host.Accounts.GetDeletionBlockAsync(user.Id, source.Id));
        Assert.Equal(ex.Message.Replace("„Cel”", "„Źródło”", StringComparison.Ordinal), await host.Accounts.GetDeletionBlockAsync(user.Id, target.Id));
        Assert.Contains("„Cel”", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Przeniesienie papierów", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Przelew własny", ex.Message, StringComparison.Ordinal);
        Assert.Equal(2, (await host.Access.GetOwnAccountsAsync(user.Id)).Count);
        var snapshot = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        var holding = Assert.Single(snapshot.Holdings);
        Assert.Equal((target.Id, 10m), (holding.BrokerAccountId, holding.Quantity));
        Assert.Equal(2, (await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([target.Id])).Count);
    }

    [Fact]
    public async Task Account_with_transfers_only_between_its_own_sub_accounts_can_be_deleted()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id, additionalCurrencies: "USD");
        await host.DepositAsync(user.Id, account, 1000m, new DateTime(2025, 9, 1));
        await host.Transactions.CreateAsync(user.Id, new TransactionInput
        {
            Type = Domain.Transactions.TransactionType.CurrencyExchange,
            BrokerAccountId = account.Id,
            CashAccountId = account.CashAccounts[0].Id,
            CounterCashAccountId = account.CashAccounts[1].Id,
            GrossAmount = 400m,
            CounterAmount = 100m,
            Date = new DateTime(2025, 9, 2),
        });

        await host.Accounts.DeleteAsync(user.Id, account.Id, deleteTransactions: true);

        Assert.Empty(await host.Access.GetOwnAccountsAsync(user.Id));
        Assert.Empty(await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([account.Id]));
    }
}
