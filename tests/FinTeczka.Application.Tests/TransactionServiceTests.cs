using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Portfolio;
using FinTeczka.Domain.Transactions;
using FinTeczka.Domain.Users;

namespace FinTeczka.Application.Tests;

public class TransactionServiceTests
{
    private static readonly DateTime DepositDate = new(2025, 9, 1, 9, 0, 0);
    private static readonly DateTime TradeDate = new(2025, 9, 2, 15, 30, 0);

    private static async Task<(TestHost Host, User User, BrokerAccount Account, Instrument Aapl)> CreateAsync(params string[] currencies)
    {
        var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id, "Konto A", additionalCurrencies: currencies);
        await host.DepositAsync(user.Id, account, 10_000m, DepositDate);
        var aapl = await host.AddInstrumentAsync("AAPL", 110m, "USD");
        return (host, user, account, aapl);
    }


    [Fact]
    public async Task Each_operation_shows_the_cash_balance_after_it_regardless_of_the_list_filter()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id);
        var pkn = await host.AddInstrumentAsync("PKN.WA", 60m, "PLN", exchange: "WSE");
        await host.DepositAsync(user.Id, account, 500m, new DateTime(2025, 1, 2));
        await host.TradeAsync(user.Id, account, pkn, TransactionType.Buy, 2, 49m, new DateTime(2025, 1, 3), fee: 2m);
        await host.CashAsync(user.Id, account, TransactionType.Withdrawal, 50m, new DateTime(2025, 1, 4));

        var all = await host.Transactions.GetAsync(user.Id, user.Id);
        var onlyPkn = await host.Transactions.GetAsync(user.Id, user.Id, new TransactionFilter { InstrumentId = pkn.Id });

        Assert.Equal([350m, 400m, 500m], all.Select(t => t.BalanceAfter!.Value)); // lista od najnowszej
        Assert.Equal(("PLN", 400m), (onlyPkn.Single().BalanceCurrency, onlyPkn.Single().BalanceAfter!.Value));
        Assert.All(all, t => Assert.Empty(t.OtherBalances)); // konto z jednym rachunkiem
    }

    [Fact]
    public async Task Operations_of_one_day_show_money_in_before_money_out_and_the_newest_row_shows_the_current_balance()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id);
        var pkn = await host.AddInstrumentAsync("PKN.WA", 60m, "PLN", exchange: "WSE");
        // Jak z importu obligacji: zakup i wpłata na niego z samą datą - zakup zapisany jako pierwszy (silnik portfela stawia nabycia pierwsze).
        var day = new DateTime(2026, 3, 26);
        await host.TradeAsync(user.Id, account, pkn, TransactionType.Buy, 10, 80m, day);
        await host.DepositAsync(user.Id, account, 800m, day);
        await host.TradeAsync(user.Id, account, pkn, TransactionType.Buy, 20, 80m, day.AddDays(49));
        await host.DepositAsync(user.Id, account, 1600m, day.AddDays(49));

        var all = await host.Transactions.GetAsync(user.Id, user.Id);

        // Od najnowszej: kupno nad wpłatą z tego dnia; saldo nie spada poniżej zera, a pierwszy wiersz to saldo bieżące.
        Assert.Equal([(TransactionType.Buy, 0m), (TransactionType.Deposit, 1600m), (TransactionType.Buy, 0m), (TransactionType.Deposit, 800m)],
            all.Select(t => (t.Transaction.Type, t.BalanceAfter!.Value)));
        // Tabela sortuje po dacie z kolejnością dnia (Moment) - w obie strony zgodnie z saldem.
        Assert.Equal(all.Select(t => t.Id), all.OrderByDescending(t => t.Moment).Select(t => t.Id));
        Assert.Equal(all.Select(t => t.Id).Reverse(), all.OrderBy(t => t.Moment).Select(t => t.Id));
        Assert.All(all, t => Assert.Equal(t.Date.Date, t.Moment.Date));
    }

    [Fact]
    public async Task Balance_of_a_multi_currency_account_lists_the_other_cash_accounts_too()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id, additionalCurrencies: "EUR");
        var sap = await host.AddInstrumentAsync("SAP.DE", 100m, "EUR", exchange: "GER");
        await host.DepositAsync(user.Id, account, 1000m, new DateTime(2025, 1, 2));
        await host.DepositAsync(user.Id, account, 500m, new DateTime(2025, 1, 3), "EUR");
        await host.TradeAsync(user.Id, account, sap, TransactionType.Buy, 2, 100m, new DateTime(2025, 1, 4), cashCurrency: "EUR");

        var latest = (await host.Transactions.GetAsync(user.Id, user.Id))[0];

        Assert.Equal(("EUR", 300m), (latest.BalanceCurrency, latest.BalanceAfter!.Value));
        Assert.Equal([("PLN", 1000m)], latest.OtherBalances.Select(o => (o.Currency, o.Balance))); // razem = „Środki finansowe”
    }
    [Fact]
    public async Task Buying_usd_stock_from_pln_cash_uses_nbp_cross_rate()
    {
        var (host, user, account, aapl) = await CreateAsync();
        using var disposeHost = host;

        var result = await host.Transactions.CreateAsync(user.Id, new TransactionInput
        {
            Type = TransactionType.Buy,
            BrokerAccountId = account.Id,
            CashAccountId = account.CashAccounts[0].Id,
            SecuritiesAccountId = account.SecuritiesAccounts[0].Id,
            InstrumentId = aapl.Id,
            Date = TradeDate,
            Quantity = 10,
            Price = 100.25m,
            Fee = 5,
        });

        var tx = result.Value;
        Assert.Empty(result.Warnings);
        Assert.Equal(4.00m, tx.FxRate);
        Assert.Equal(4010.00m, tx.GrossAmount); // 10 × 100,25 USD × 4,00
        Assert.Equal("PLN", tx.Currency);
        Assert.Equal("USD", tx.PriceCurrency);
        Assert.Equal(-4015.00m, tx.CashEffect);
        Assert.Equal("Manual", tx.Source);
        Assert.Equal(TestHost.DefaultNow.UtcDateTime, tx.CreatedAtUtc);

        var stored = await host.Transactions.GetByIdAsync(user.Id, tx.Id);
        Assert.NotNull(stored);
        Assert.Equal(4.00m, stored.FxRate);
        Assert.Equal(4010.00m, stored.GrossAmount);
        Assert.True(host.Nbp.Calls > 0);

        Assert.Equal(Math.Round(4.00m / 4.30m, 6), await host.Transactions.CrossRateAsync("USD", "EUR", DateOnly.FromDateTime(TradeDate)));
        Assert.Equal(1m, await host.Transactions.CrossRateAsync("pln", "PLN", DateOnly.FromDateTime(TradeDate)));
    }

    [Fact]
    public async Task Explicit_fx_rate_and_gross_amount_take_precedence_and_same_currency_uses_rate_one()
    {
        var (host, user, account, aapl) = await CreateAsync("USD");
        using var disposeHost = host;
        await host.DepositAsync(user.Id, account, 5000m, DepositDate, "USD");

        var manualRate = await host.Transactions.CreateAsync(user.Id, new TransactionInput
        {
            Type = TransactionType.Buy, BrokerAccountId = account.Id, CashAccountId = account.CashAccounts[0].Id,
            SecuritiesAccountId = account.SecuritiesAccounts[0].Id, InstrumentId = aapl.Id, Date = TradeDate,
            Quantity = 10, Price = 100m, FxRate = 3.95m,
        });
        Assert.Equal(3.95m, manualRate.Value.FxRate);
        Assert.Equal(3950m, manualRate.Value.GrossAmount);

        var manualGross = await host.Transactions.CreateAsync(user.Id, new TransactionInput
        {
            Type = TransactionType.Buy, BrokerAccountId = account.Id, CashAccountId = account.CashAccounts[0].Id,
            SecuritiesAccountId = account.SecuritiesAccounts[0].Id, InstrumentId = aapl.Id, Date = TradeDate,
            Quantity = 1, Price = 100m, GrossAmount = 401.23m,
        });
        Assert.Equal(401.23m, manualGross.Value.GrossAmount);

        var usdCash = account.CashAccounts.Single(c => c.Currency == "USD").Id;
        var fromUsd = await host.Transactions.CreateAsync(user.Id, new TransactionInput
        {
            Type = TransactionType.Buy, BrokerAccountId = account.Id, CashAccountId = usdCash,
            SecuritiesAccountId = account.SecuritiesAccounts[0].Id, InstrumentId = aapl.Id, Date = TradeDate,
            Quantity = 2, Price = 100m, FxRate = 4.5m, // ignorowany - waluty zgodne
        });
        Assert.Equal(1m, fromUsd.Value.FxRate);
        Assert.Equal(200m, fromUsd.Value.GrossAmount);
        Assert.Equal("USD", fromUsd.Value.Currency);
    }

    [Fact]
    public async Task Selling_more_than_held_is_rejected()
    {
        var (host, user, account, aapl) = await CreateAsync();
        using var disposeHost = host;
        await host.TradeAsync(user.Id, account, aapl, TransactionType.Buy, 10, 100m, TradeDate);
        var before = (await host.Transactions.GetAsync(user.Id, user.Id, null)).Count;

        var ex = await Assert.ThrowsAsync<DomainException>(() =>
            host.TradeAsync(user.Id, account, aapl, TransactionType.Sell, 11, 120m, TradeDate.AddDays(10)));
        Assert.Contains("Niewystarczająca liczba papierów", ex.Message, StringComparison.Ordinal);
        Assert.Contains("10", ex.Message, StringComparison.Ordinal);
        Assert.Equal(before, (await host.Transactions.GetAsync(user.Id, user.Id, null)).Count);

        // Sprzedaż przed datą zakupu też jest zbyciem ponad stan.
        await Assert.ThrowsAsync<DomainException>(() =>
            host.TradeAsync(user.Id, account, aapl, TransactionType.Sell, 1, 120m, TradeDate.AddDays(-1)));

        var sell = await host.TradeAsync(user.Id, account, aapl, TransactionType.Sell, 10, 120m, TradeDate.AddDays(10));
        Assert.Equal(4800m, sell.GrossAmount);
    }

    [Fact]
    public async Task Withdrawal_beyond_balance_is_saved_with_a_warning()
    {
        var (host, user, account, _) = await CreateAsync();
        using var disposeHost = host;

        var result = await host.Transactions.CreateAsync(user.Id, new TransactionInput
        {
            Type = TransactionType.Withdrawal,
            BrokerAccountId = account.Id,
            CashAccountId = account.CashAccounts[0].Id,
            Date = TradeDate,
            GrossAmount = 12_000m,
        });

        var warning = Assert.Single(result.Warnings);
        Assert.Contains("ujemne", warning, StringComparison.Ordinal);
        Assert.Contains("Środki PLN", warning, StringComparison.Ordinal);
        Assert.NotNull(await host.Transactions.GetByIdAsync(user.Id, result.Value.Id));
        var snapshot = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        Assert.Equal(-2000m, snapshot.CashPln);
    }

    [Fact]
    public async Task Cash_transfer_between_own_accounts_is_visible_on_the_counter_account()
    {
        var (host, user, account, _) = await CreateAsync();
        using var disposeHost = host;
        var target = await host.CreateAccountAsync(user.Id, "Konto B");

        var result = await host.Transactions.CreateAsync(user.Id, new TransactionInput
        {
            Type = TransactionType.CashTransfer,
            BrokerAccountId = account.Id,
            CashAccountId = account.CashAccounts[0].Id,
            CounterCashAccountId = target.CashAccounts[0].Id,
            GrossAmount = 2500m,
            Date = TradeDate,
        });

        var tx = result.Value;
        Assert.Empty(result.Warnings);
        Assert.Equal(TransactionType.CashTransfer, tx.Type);
        Assert.Equal(target.Id, tx.CounterBrokerAccountId);
        Assert.Equal(2500m, tx.CounterAmount);
        Assert.Equal("PLN", tx.CounterCurrency);

        var onTarget = await host.Transactions.GetAsync(user.Id, user.Id, new TransactionFilter { BrokerAccountId = target.Id });
        var view = Assert.Single(onTarget);
        Assert.Equal(tx.Id, view.Id);
        Assert.Equal(2500m, view.CashEffect);
        Assert.Equal("Konto A", view.BrokerAccountName);
        Assert.Equal("Konto B / Środki PLN", view.CounterAccountName);
        var onSource = await host.Transactions.GetAsync(user.Id, user.Id, new TransactionFilter { BrokerAccountId = account.Id, Type = TransactionType.CashTransfer });
        Assert.Equal(-2500m, Assert.Single(onSource).CashEffect);

        var snapshot = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        Assert.Equal(7500m, snapshot.Accounts.Single(a => a.Account.Id == account.Id).CashPln);
        Assert.Equal(2500m, snapshot.Accounts.Single(a => a.Account.Id == target.Id).CashPln);
        Assert.Equal(10_000m, snapshot.NetDepositsPln); // przelew wewnętrzny nie jest wpłatą
        Assert.Equal(2500m, snapshot.Accounts.Single(a => a.Account.Id == target.Id).NetDepositsPln);
    }

    [Fact]
    public async Task Manual_security_transfer_moves_market_value_between_net_deposits_of_the_accounts()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id, "Konto A");
        var target = await host.CreateAccountAsync(user.Id, "Konto B");
        await host.DepositAsync(user.Id, account, 10_000m, DepositDate);
        var pkn = await host.AddInstrumentAsync("PKN.WA", 70m, "PLN", exchange: "WSE");
        await host.TradeAsync(user.Id, account, pkn, TransactionType.Buy, 10, 100m, TradeDate);
        var transferDate = TradeDate.AddDays(5);
        await host.Get<IPriceHistoryRepository>().UpsertAsync([new Domain.Instruments.PricePoint { InstrumentId = pkn.Id, Date = DateOnly.FromDateTime(transferDate), Close = 120m }]);

        // Okno „Przeniesienie papierów” nie ma ceny - operacja ma Price = 0.
        await host.Transactions.CreateAsync(user.Id, new TransactionInput
        {
            Type = TransactionType.SecurityTransfer, BrokerAccountId = account.Id, SecuritiesAccountId = account.SecuritiesAccounts[0].Id,
            CounterSecuritiesAccountId = target.SecuritiesAccounts[0].Id, InstrumentId = pkn.Id, Quantity = 10, Date = transferDate,
        });

        var snapshot = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        Assert.Equal(10_000m - 1_200m, snapshot.Accounts.Single(a => a.Account.Id == account.Id).NetDepositsPln); // 10 szt. × 120 zł z dnia przeniesienia
        Assert.Equal(1_200m, snapshot.Accounts.Single(a => a.Account.Id == target.Id).NetDepositsPln);
        Assert.Equal(10_000m, snapshot.NetDepositsPln);
    }

    [Fact]
    public async Task Transfer_between_different_currencies_becomes_currency_exchange()
    {
        var (host, user, account, _) = await CreateAsync("USD");
        using var disposeHost = host;
        var pln = account.CashAccounts.Single(c => c.Currency == "PLN").Id;
        var usd = account.CashAccounts.Single(c => c.Currency == "USD").Id;

        var auto = await host.Transactions.CreateAsync(user.Id, new TransactionInput
        {
            Type = TransactionType.CashTransfer, BrokerAccountId = account.Id, CashAccountId = pln, CounterCashAccountId = usd,
            GrossAmount = 1000m, Date = TradeDate,
        });
        Assert.Equal(TransactionType.CurrencyExchange, auto.Value.Type);
        Assert.Equal(250.00m, auto.Value.CounterAmount); // 1000 PLN × (1 / 4,00)
        Assert.Equal("USD", auto.Value.CounterCurrency);
        Assert.Null(auto.Value.CounterBrokerAccountId); // to samo konto maklerskie

        var manual = await host.Transactions.CreateAsync(user.Id, new TransactionInput
        {
            Type = TransactionType.CurrencyExchange, BrokerAccountId = account.Id, CashAccountId = pln, CounterCashAccountId = usd,
            GrossAmount = 1000m, CounterAmount = 245.10m, Fee = 2m, Date = TradeDate,
        });
        Assert.Equal(245.10m, manual.Value.CounterAmount);

        var snapshot = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        var cash = snapshot.Cash.ToDictionary(c => c.Currency);
        Assert.Equal(10_000m - 1000m - 1002m, cash["PLN"].Balance);
        Assert.Equal(495.10m, cash["USD"].Balance);
        Assert.Equal(1980.40m, cash["USD"].BalancePln);
    }

    [Fact]
    public async Task Transfer_to_cash_account_of_another_user_is_rejected()
    {
        var (host, user, account, _) = await CreateAsync();
        using var disposeHost = host;
        var other = await host.RegisterAsync("ola");
        var foreign = await host.CreateAccountAsync(other.Id, "Konto Oli");

        var ex = await Assert.ThrowsAsync<DomainException>(() => host.Transactions.CreateAsync(user.Id, new TransactionInput
        {
            Type = TransactionType.CashTransfer, BrokerAccountId = account.Id, CashAccountId = account.CashAccounts[0].Id,
            CounterCashAccountId = foreign.CashAccounts[0].Id, GrossAmount = 100m, Date = TradeDate,
        }));
        Assert.Contains("nie należy do Ciebie", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Invalid_input_is_rejected_with_domain_exceptions()
    {
        var (host, user, account, aapl) = await CreateAsync();
        using var disposeHost = host;
        var other = await host.CreateAccountAsync(user.Id, "Inne");
        var index = await host.AddInstrumentAsync("^GSPC", 6000m, "USD", "INDEX");

        // Rachunek z innego konta.
        await Assert.ThrowsAsync<DomainException>(() => host.Transactions.CreateAsync(user.Id, new TransactionInput
        {
            Type = TransactionType.Deposit, BrokerAccountId = account.Id, CashAccountId = other.CashAccounts[0].Id, GrossAmount = 1, Date = TradeDate,
        }));
        // Zerowa kwota wpłaty.
        await Assert.ThrowsAsync<DomainException>(() => host.DepositAsync(user.Id, account, 0m, TradeDate));
        // Indeksem nie można handlować.
        await Assert.ThrowsAsync<DomainException>(() => host.TradeAsync(user.Id, account, index, TransactionType.Buy, 1, 6000m, TradeDate));
        // Brak instrumentu.
        await Assert.ThrowsAsync<DomainException>(() => host.Transactions.CreateAsync(user.Id, new TransactionInput
        {
            Type = TransactionType.Buy, BrokerAccountId = account.Id, CashAccountId = account.CashAccounts[0].Id,
            SecuritiesAccountId = account.SecuritiesAccounts[0].Id, Quantity = 1, Price = 1, Date = TradeDate,
        }));
        Assert.Equal(InstrumentType.Index, index.Type);
        Assert.Equal(TransactionType.Buy, (await host.TradeAsync(user.Id, account, aapl, TransactionType.Buy, 1, 100m, TradeDate)).Type);
    }

    [Fact]
    public async Task Editing_a_derivative_result_or_an_imported_tax_keeps_the_instrument()
    {
        var (host, user, account, aapl) = await CreateAsync();
        using var disposeHost = host;
        var cfd = await host.CashAsync(user.Id, account, TransactionType.DerivativeGain, 350m, TradeDate, instrumentId: aapl.Id);
        Assert.Equal(aapl.Id, cfd.InstrumentId);
        // Podatek ze spółką - tak zapisuje go import (reguła mBanku), dialog nie ma dla niego pola instrumentu.
        var tax = new Transaction
        {
            OwnerUserId = user.Id, BrokerAccountId = account.Id, Type = TransactionType.Tax, Date = TradeDate, CashAccountId = account.CashAccounts[0].Id,
            InstrumentId = aapl.Id, GrossAmount = 5m, Currency = "PLN", CreatedAtUtc = TestHost.DefaultNow.UtcDateTime,
        };
        tax.Validate();
        await host.Get<ITransactionRepository>().AddAsync(tax);

        foreach (var stored in new[] { cfd, tax })
        {
            var input = TransactionInput.From(stored);
            input.Note = "poprawka";
            var updated = await host.Transactions.UpdateAsync(user.Id, stored.Id, input);
            Assert.Equal((aapl.Id, "poprawka"), (updated.Value.InstrumentId, updated.Value.Note));
        }
    }

    [Fact]
    public async Task Filling_in_part_of_a_missing_purchase_or_editing_a_short_sale_is_allowed()
    {
        var (host, user, account, _) = await CreateAsync();
        using var disposeHost = host;
        var pko = await host.AddInstrumentAsync("PKO.WA", 60m, "PLN", exchange: "WSE");
        // Import od 2024 r.: sprzedaż 10 PKO bez zakupów w historii (niedobór 10 szt. zaakceptowany przy imporcie).
        var sale = new Transaction
        {
            OwnerUserId = user.Id, BrokerAccountId = account.Id, Type = TransactionType.Sell, Date = new DateTime(2025, 9, 15, 10, 0, 0),
            CashAccountId = account.CashAccounts[0].Id, SecuritiesAccountId = account.SecuritiesAccounts[0].Id, InstrumentId = pko.Id, Quantity = 10,
            Price = 60m, PriceCurrency = "PLN", GrossAmount = 600m, Currency = "PLN", CreatedAtUtc = TestHost.DefaultNow.UtcDateTime,
        };
        await host.Get<ITransactionRepository>().AddAsync(sale);

        // Pierwsza z brakujących partii - niedobór maleje do 6 szt., to nie jest nowy problem.
        await host.TradeAsync(user.Id, account, pko, TransactionType.Buy, 4, 40m, new DateTime(2025, 9, 2, 10, 0, 0));
        var input = TransactionInput.From(sale);
        input.Note = "korekta notatki";
        Assert.Equal("korekta notatki", (await host.Transactions.UpdateAsync(user.Id, sale.Id, input)).Value.Note);

        // Sprzedaż ponad stan dopisana ręcznie - nadal odrzucana.
        await Assert.ThrowsAsync<DomainException>(() => host.TradeAsync(user.Id, account, pko, TransactionType.Sell, 5, 60m, new DateTime(2025, 9, 20, 10, 0, 0)));
    }

    private static Task<OperationResult<Transaction>> SellLotAsync(TestHost host, Guid userId, BrokerAccount account, Instrument instrument,
        decimal quantity, DateTime date, string? lotKey) =>
        host.Transactions.CreateAsync(userId, new TransactionInput
        {
            Type = TransactionType.Sell, BrokerAccountId = account.Id, CashAccountId = account.CashAccounts[0].Id,
            SecuritiesAccountId = account.SecuritiesAccounts[0].Id, InstrumentId = instrument.Id, Date = date, Quantity = quantity, Price = 60m, LotKey = lotKey,
        });

    [Fact]
    public async Task Manual_sale_of_a_chosen_lot_takes_its_cost_and_the_form_lists_lots_held_just_before_the_sale()
    {
        var (host, user, account, _) = await CreateAsync();
        using var disposeHost = host;
        var pko = await host.AddInstrumentAsync("PKO.WA", 60m, "PLN", exchange: "WSE");
        var older = await host.TradeAsync(user.Id, account, pko, TransactionType.Buy, 10, 40m, new DateTime(2025, 9, 2, 10, 0, 0));
        var younger = await host.TradeAsync(user.Id, account, pko, TransactionType.Buy, 10, 50m, new DateTime(2025, 9, 3, 10, 0, 0));
        await host.TradeAsync(user.Id, account, pko, TransactionType.Buy, 5, 55m, new DateTime(2025, 9, 20, 10, 0, 0)); // po sprzedaży
        var saleDate = new DateTime(2025, 9, 10, 10, 0, 0);
        var securities = account.SecuritiesAccounts[0].Id;

        var lots = await host.Transactions.GetSaleLotsAsync(user.Id, account.Id, securities, pko.Id, saleDate);
        Assert.Equal([(LotKeys.ForAcquisition(older.Id), 10m, 40m), (LotKeys.ForAcquisition(younger.Id), 10m, 50m)],
            lots.Select(l => (l.Key, l.Quantity, l.UnitPrice)));

        var sale = (await SellLotAsync(host, user.Id, account, pko, 4, saleDate, lots[1].Key)).Value;

        Assert.Equal(LotKeys.ForAcquisition(younger.Id), sale.LotKey);
        var snapChosen = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        Assert.Equal(10 * 40m + 6 * 50m + 5 * 55m, Assert.Single(snapChosen.Holdings).CostPln); // 4 × 50 zamiast 4 × 40
        // Edycja: partie bez samej sprzedaży; później - już po niej.
        Assert.Equal([10m, 10m], (await host.Transactions.GetSaleLotsAsync(user.Id, account.Id, securities, pko.Id, saleDate, sale.Id)).Select(l => l.Quantity));
        Assert.Equal([10m, 6m, 5m], (await host.Transactions.GetSaleLotsAsync(user.Id, account.Id, securities, pko.Id, new DateTime(2025, 9, 25))).Select(l => l.Quantity));

        // Powrót do najstarszej partii w formularzu.
        var input = TransactionInput.From(sale);
        input.LotKey = null;
        await host.Transactions.UpdateAsync(user.Id, sale.Id, input);
        var snapFifo = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        Assert.Equal(6 * 40m + 10 * 50m + 5 * 55m, Assert.Single(snapFifo.Holdings).CostPln); // 4 × 40 (FIFO)
    }

    [Fact]
    public async Task Chosen_lot_must_be_on_the_account_before_the_sale_and_cover_its_quantity()
    {
        var (host, user, account, _) = await CreateAsync();
        using var disposeHost = host;
        var pko = await host.AddInstrumentAsync("PKO.WA", 60m, "PLN", exchange: "WSE");
        await host.TradeAsync(user.Id, account, pko, TransactionType.Buy, 10, 40m, new DateTime(2025, 9, 2, 10, 0, 0));
        var small = await host.TradeAsync(user.Id, account, pko, TransactionType.Buy, 4, 50m, new DateTime(2025, 9, 3, 10, 0, 0));
        var key = LotKeys.ForAcquisition(small.Id);

        var tooMany = await Assert.ThrowsAsync<DomainException>(() => SellLotAsync(host, user.Id, account, pko, 5, new DateTime(2025, 9, 10), key));
        Assert.Contains("Wskazana partia ma 4 szt.", tooMany.Message, StringComparison.Ordinal);
        var tooEarly = await Assert.ThrowsAsync<DomainException>(() => SellLotAsync(host, user.Id, account, pko, 2, new DateTime(2025, 9, 2, 12, 0, 0), key));
        Assert.Contains("Wskazanej partii nie ma na rachunku papierów", tooEarly.Message, StringComparison.Ordinal);

        var sale = (await SellLotAsync(host, user.Id, account, pko, 4, new DateTime(2025, 9, 10), key)).Value;
        var input = TransactionInput.From(sale);
        input.Quantity = 5;
        await Assert.ThrowsAsync<DomainException>(() => host.Transactions.UpdateAsync(user.Id, sale.Id, input));
    }

    [Fact]
    public async Task Editing_an_earlier_sale_that_eats_into_a_chosen_lot_warns_instead_of_blocking()
    {
        var (host, user, account, _) = await CreateAsync();
        using var disposeHost = host;
        var pko = await host.AddInstrumentAsync("PKO.WA", 60m, "PLN", exchange: "WSE");
        await host.TradeAsync(user.Id, account, pko, TransactionType.Buy, 10, 40m, new DateTime(2025, 9, 2, 10, 0, 0));
        var chosen = await host.TradeAsync(user.Id, account, pko, TransactionType.Buy, 10, 50m, new DateTime(2025, 9, 3, 10, 0, 0));
        await host.TradeAsync(user.Id, account, pko, TransactionType.Buy, 10, 55m, new DateTime(2025, 9, 4, 10, 0, 0));
        await SellLotAsync(host, user.Id, account, pko, 10, new DateTime(2025, 9, 20), LotKeys.ForAcquisition(chosen.Id));
        var earlier = (await SellLotAsync(host, user.Id, account, pko, 10, new DateTime(2025, 9, 10), null)).Value;

        var input = TransactionInput.From(earlier);
        input.Quantity = 12; // od najstarszej: 10 z pierwszej partii i 2 ze wskazanej później
        var result = await host.Transactions.UpdateAsync(user.Id, earlier.Id, input);

        Assert.Contains(result.Warnings, w => w.Contains("wskazana partia (zakup z 2025-09-03) ma 8 szt.", StringComparison.Ordinal));
        Assert.Equal(12m, result.Value.Quantity);
    }

    [Fact]
    public async Task Editing_an_imported_purchase_keeps_its_broker_lot_number_until_its_type_changes()
    {
        var (host, user, account, _) = await CreateAsync();
        using var disposeHost = host;
        var pko = await host.AddInstrumentAsync("PKO.WA", 60m, "PLN", exchange: "WSE");
        var buy = await host.TradeAsync(user.Id, account, pko, TransactionType.Buy, 10, 40m, new DateTime(2025, 9, 2, 10, 0, 0));
        buy.LotKey = "xtb:77";
        await host.Get<ITransactionRepository>().UpdateAsync(buy);

        var input = TransactionInput.From(buy);
        input.LotKey = null; // formularz kupna nie ma pola partii
        input.Note = "z importu";
        Assert.Equal("xtb:77", (await host.Transactions.UpdateAsync(user.Id, buy.Id, input)).Value.LotKey);

        input.Type = TransactionType.DeliveryIn;
        Assert.Null((await host.Transactions.UpdateAsync(user.Id, buy.Id, input)).Value.LotKey);
    }

    [Fact]
    public async Task Deleting_a_purchase_covering_a_later_sale_requires_confirmation()
    {
        var (host, user, account, _) = await CreateAsync();
        using var disposeHost = host;
        var pko = await host.AddInstrumentAsync("PKO.WA", 60m, "PLN", exchange: "WSE");
        var buy = await host.TradeAsync(user.Id, account, pko, TransactionType.Buy, 10, 50m, TradeDate);
        await host.TradeAsync(user.Id, account, pko, TransactionType.Sell, 10, 60m, TradeDate.AddDays(10));

        // Sprzedaż zostałaby bez kosztu nabycia (PIT-38) - zwykłe usunięcie odrzucone, skutki do pokazania w oknie potwierdzenia.
        Assert.NotEmpty(await host.Transactions.GetDeletionProblemsAsync(user.Id, buy.Id));
        await Assert.ThrowsAsync<DomainException>(() => host.Transactions.DeleteAsync(user.Id, buy.Id));

        await host.Transactions.DeleteAsync(user.Id, buy.Id, allowShortage: true); // po potwierdzeniu
        Assert.Null(await host.Get<ITransactionRepository>().GetByIdAsync(buy.Id));
    }

    [Fact]
    public async Task Transaction_can_be_updated_and_deleted()
    {
        var (host, user, account, aapl) = await CreateAsync();
        using var disposeHost = host;
        var buy = await host.TradeAsync(user.Id, account, aapl, TransactionType.Buy, 10, 100m, TradeDate);
        host.Time.Advance(TimeSpan.FromMinutes(5));

        var input = TransactionInput.From(buy);
        input.Quantity = 12;
        input.GrossAmount = null;
        input.FxRate = null;
        input.Note = "  korekta  ";
        var updated = await host.Transactions.UpdateAsync(user.Id, buy.Id, input);

        Assert.Equal(12m, updated.Value.Quantity);
        Assert.Equal(4800m, updated.Value.GrossAmount);
        Assert.Equal("korekta", updated.Value.Note);
        Assert.Equal(TestHost.DefaultNow.UtcDateTime.AddMinutes(5), updated.Value.UpdatedAtUtc);
        Assert.Equal(12m, (await host.Get<ITransactionRepository>().GetByIdAsync(buy.Id))?.Quantity);

        await host.Transactions.DeleteAsync(user.Id, buy.Id);
        Assert.Null(await host.Transactions.GetByIdAsync(user.Id, buy.Id));
        await Assert.ThrowsAsync<DomainException>(() => host.Transactions.DeleteAsync(user.Id, buy.Id));
    }

    private static Task<OperationResult<Transaction>> TransferSecuritiesAsync(TestHost host, Guid userId, BrokerAccount from, BrokerAccount to,
        Instrument instrument, decimal quantity, DateTime date) =>
        host.Transactions.CreateAsync(userId, new TransactionInput
        {
            Type = TransactionType.SecurityTransfer,
            BrokerAccountId = from.Id,
            SecuritiesAccountId = from.SecuritiesAccounts[0].Id,
            CounterSecuritiesAccountId = to.SecuritiesAccounts[0].Id,
            InstrumentId = instrument.Id,
            Quantity = quantity,
            Date = date,
        });

    [Fact]
    public async Task Acquisition_of_a_lot_transferred_from_another_account_cannot_be_deleted_from_the_lot()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var regular = await host.CreateAccountAsync(user.Id, "Konto A");
        var ike = await host.CreateAccountAsync(user.Id, "IKE", wrapper: AccountWrapper.Ike);
        var pkn = await host.AddInstrumentAsync("PKN.WA", 60m, "PLN", exchange: "WSE");
        await host.DepositAsync(user.Id, regular, 10_000m, DepositDate);
        var buy = await host.TradeAsync(user.Id, regular, pkn, TransactionType.Buy, 100, 50m, TradeDate);
        await TransferSecuritiesAsync(host, user.Id, regular, ike, pkn, 50, TradeDate.AddDays(5));

        var snapshot = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        var lot = snapshot.Accounts.Single(a => a.Account.Id == ike.Id).Holdings.Single().Lots.Single();
        Assert.Equal(buy.Id, lot.OpenTransactionId); // partia na IKE wskazuje zakup 100 szt. z konta A

        var ex = await Assert.ThrowsAsync<DomainException>(() => host.Transactions.DeleteLotAcquisitionAsync(user.Id, lot));
        Assert.Contains("przeniesienie papierów", ex.Message, StringComparison.Ordinal);
        Assert.Contains($"Kupno 100 szt. {pkn.Symbol} z 02.09.2025 (konto „Konto A”)", ex.Message, StringComparison.Ordinal); // właściwa operacja
        await Assert.ThrowsAsync<DomainException>(() => host.Transactions.GetLotAcquisitionAsync(user.Id, lot));

        Assert.NotNull(await host.Transactions.GetByIdAsync(user.Id, buy.Id));
        var after = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        Assert.Equal(50m, after.Accounts.Single(a => a.Account.Id == regular.Id).Holdings.Single().Quantity);
        Assert.Equal(50m, after.Accounts.Single(a => a.Account.Id == ike.Id).Holdings.Single().Quantity);
    }

    [Fact]
    public async Task Conversion_with_the_fraction_settled_in_cash_is_saved_with_an_advisory_warning()
    {
        var (host, user, account, _) = await CreateAsync();
        using var disposeHost = host;
        var acquired = await host.AddInstrumentAsync("AAA.WA", 50m, "PLN", exchange: "WSE");
        var acquirer = await host.AddInstrumentAsync("BBB.WA", 100m, "PLN", exchange: "WSE");
        await host.TradeAsync(user.Id, account, acquired, TransactionType.Buy, 10, 50m, TradeDate);

        // 10 × 0,55 = 5,5 akcji z parytetu, otrzymano 5 (ułamek rozliczony gotówką) - wcześniej zapis odrzucało ostrzeżenie F105.
        await host.Transactions.CreateAsync(user.Id, new TransactionInput
        {
            Type = TransactionType.Conversion, BrokerAccountId = account.Id, SecuritiesAccountId = account.SecuritiesAccounts[0].Id,
            InstrumentId = acquirer.Id, RelatedInstrumentId = acquired.Id, Quantity = 5, SplitRatio = 0.55m, Date = TradeDate.AddDays(5),
        });

        var holding = (await host.Portfolio.GetSnapshotAsync(user.Id, user.Id)).Accounts.Single().Holdings.Single();
        Assert.Equal((acquirer.Id, 5m), (holding.Instrument.Id, holding.Quantity));
    }

    [Fact]
    public async Task Edited_number_of_shares_received_in_an_automatic_conversion_counts_in_the_portfolio()
    {
        var (host, user, account, _) = await CreateAsync();
        using var disposeHost = host;
        host.Quotes.Set("PKN.WA", 70m, "PLN", exchange: "WSE", name: "Orlen SA");
        var lotos = await host.AddInstrumentAsync("LTS.WA", 80m, "PLN", exchange: "WSE", name: "Grupa LOTOS SA");
        await host.DepositAsync(user.Id, account, 10_000m, new DateTime(2021, 5, 4));
        await host.TradeAsync(user.Id, account, lotos, TransactionType.Buy, 150, 60m, new DateTime(2021, 5, 4, 10, 0, 0));
        var conversion = (await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([account.Id])).Single(t => t.Type == TransactionType.Conversion);
        Assert.Equal(161.25m, conversion.Quantity); // dodana automatycznie: 150 × 1,075

        // Ułamek 0,25 akcji spółka rozliczyła dopłatą - poprawiona liczba otrzymanych akcji ma się liczyć (wcześniej księga zostawała przy parytecie).
        var input = TransactionInput.From(conversion);
        input.Quantity = 161;
        var result = await host.Transactions.UpdateAsync(user.Id, conversion.Id, input);

        var holding = Assert.Single((await host.Portfolio.GetSnapshotAsync(user.Id, user.Id)).Holdings);
        Assert.Equal(("PKN", 161m, 9000m), (holding.Symbol, holding.Quantity, holding.CostPln));
        Assert.Contains(result.Warnings, w => w.Contains("ułamek rozliczony gotówką", StringComparison.Ordinal));
        Assert.False(KnownCorporateActions.IsAutomaticConversion(result.Value.ExternalId));
        // Ponowne sprawdzenie znanych połączeń nie dodaje drugiej zamiany.
        await host.TradeAsync(user.Id, account, lotos, TransactionType.Buy, 10, 60m, new DateTime(2021, 6, 1, 10, 0, 0));
        Assert.Single(await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([account.Id]), t => t.Type == TransactionType.Conversion);
    }

    [Fact]
    public async Task Acquisition_of_a_lot_received_in_a_share_conversion_cannot_be_deleted_from_the_lot()
    {
        var (host, user, account, _) = await CreateAsync();
        using var disposeHost = host;
        var acquired = await host.AddInstrumentAsync("AAA.WA", 50m, "PLN", exchange: "WSE");
        var acquirer = await host.AddInstrumentAsync("BBB.WA", 100m, "PLN", exchange: "WSE");
        var buy = await host.TradeAsync(user.Id, account, acquired, TransactionType.Buy, 10, 50m, TradeDate);
        await host.Transactions.CreateAsync(user.Id, new TransactionInput
        {
            Type = TransactionType.Conversion,
            BrokerAccountId = account.Id,
            SecuritiesAccountId = account.SecuritiesAccounts[0].Id,
            InstrumentId = acquirer.Id,
            RelatedInstrumentId = acquired.Id,
            Quantity = 5,
            SplitRatio = 0.5m,
            Date = TradeDate.AddDays(5),
        });

        var lot = (await host.Portfolio.GetSnapshotAsync(user.Id, user.Id)).Accounts.Single().Holdings.Single().Lots.Single();
        Assert.Equal((acquirer.Id, buy.Id), (lot.InstrumentId, lot.OpenTransactionId)); // partia BBB wskazuje zakup akcji AAA

        var ex = await Assert.ThrowsAsync<DomainException>(() => host.Transactions.DeleteLotAcquisitionAsync(user.Id, lot));
        Assert.Contains("zamiany akcji", ex.Message, StringComparison.Ordinal);
        Assert.Contains($"Kupno 10 szt. {acquired.Symbol}", ex.Message, StringComparison.Ordinal);
        Assert.NotNull(await host.Transactions.GetByIdAsync(user.Id, buy.Id));
    }

    [Fact]
    public async Task Lot_acquisition_describes_the_whole_operation_and_the_operations_left_without_it()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var regular = await host.CreateAccountAsync(user.Id, "Konto A");
        var ike = await host.CreateAccountAsync(user.Id, "IKE", wrapper: AccountWrapper.Ike);
        var pkn = await host.AddInstrumentAsync("PKN.WA", 60m, "PLN", exchange: "WSE");
        await host.DepositAsync(user.Id, regular, 10_000m, DepositDate);
        var buy = await host.TradeAsync(user.Id, regular, pkn, TransactionType.Buy, 100, 50m, TradeDate);
        await host.TradeAsync(user.Id, regular, pkn, TransactionType.Sell, 30, 55m, TradeDate.AddDays(3));
        await TransferSecuritiesAsync(host, user.Id, regular, ike, pkn, 20, TradeDate.AddDays(5));

        var lot = (await host.Portfolio.GetSnapshotAsync(user.Id, user.Id)).Accounts.Single(a => a.Account.Id == regular.Id).Holdings.Single().Lots.Single();
        Assert.Equal(50m, lot.Quantity);

        // Cudze konto - bez prawa usunięcia.
        var other = await host.RegisterAsync("ola");
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Transactions.GetLotAcquisitionAsync(other.Id, lot));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Transactions.DeleteLotAcquisitionAsync(other.Id, lot));

        var acquisition = await host.Transactions.GetLotAcquisitionAsync(user.Id, lot);
        Assert.Equal(buy.Id, acquisition.Transaction.Id);
        Assert.Equal($"Kupno 100 szt. {pkn.Symbol} z 02.09.2025 (konto „Konto A”)", acquisition.Description);
        // Sprzedaż i przeniesienie z tej operacji zostaną bez nabycia.
        Assert.Equal(2, acquisition.Effects.Count);
        Assert.Contains(acquisition.Effects, e => e.Contains("zbycie 30 szt.", StringComparison.Ordinal));
        Assert.Contains(acquisition.Effects, e => e.Contains("przeniesienie 20 szt.", StringComparison.Ordinal));

        await host.Transactions.DeleteLotAcquisitionAsync(user.Id, lot);
        Assert.Null(await host.Transactions.GetByIdAsync(user.Id, buy.Id));
    }

    [Fact]
    public async Task Editing_quantity_price_or_cash_account_of_a_trade_recalculates_the_gross_amount_sent_back_by_the_form()
    {
        var (host, user, account, aapl) = await CreateAsync("USD", "EUR");
        using var disposeHost = host;
        var buy = await host.TradeAsync(user.Id, account, aapl, TransactionType.Buy, 10, 100m, TradeDate); // 4000 PLN po 4,00

        // Okno edycji wypełnia formularz zapisaną operacją (TransactionInput.From) - z kwotą brutto i kursem,
        // choć pola kwoty dla kupna nie pokazuje.
        var input = TransactionInput.From(buy);
        input.Quantity = 12;
        input.Price = 110m;
        var corrected = await host.Transactions.UpdateAsync(user.Id, buy.Id, input);
        Assert.Equal((4.00m, 5280m), (corrected.Value.FxRate, corrected.Value.GrossAmount)); // 12 × 110 USD × 4,00 - jak podgląd w oknie

        // Rachunek dolarowy: kurs 1 (okno czyści niewidoczne pole kursu) i kwota w USD, a nie stare 5280.
        input = TransactionInput.From(corrected.Value);
        input.CashAccountId = account.CashAccounts.Single(c => c.Currency == "USD").Id;
        input.FxRate = null;
        var inUsd = await host.Transactions.UpdateAsync(user.Id, buy.Id, input);
        Assert.Equal((1m, 1320m, "USD"), (inUsd.Value.FxRate, inUsd.Value.GrossAmount, inUsd.Value.Currency));

        // Rachunek w euro: odesłany kurs 1 dotyczy pary USD/USD - kurs krzyżowy NBP i kwota od nowa.
        input = TransactionInput.From(inUsd.Value);
        input.CashAccountId = account.CashAccounts.Single(c => c.Currency == "EUR").Id;
        var inEur = await host.Transactions.UpdateAsync(user.Id, buy.Id, input);
        var usdEur = Math.Round(4.00m / 4.30m, 6);
        Assert.Equal((usdEur, MoneyMath.Round2(1320m * usdEur)), (inEur.Value.FxRate, inEur.Value.GrossAmount));

        // Poprawka ceny sprzedaży zmienia przychód.
        var sell = await host.TradeAsync(user.Id, account, aapl, TransactionType.Sell, 5, 120m, TradeDate.AddDays(7)); // 2400 PLN
        input = TransactionInput.From(sell);
        input.Price = 125m;
        var resold = await host.Transactions.UpdateAsync(user.Id, sell.Id, input);
        Assert.Equal(2500m, resold.Value.GrossAmount);
        Assert.Equal(2500m, resold.Value.DisposalProceeds);
    }

    [Fact]
    public async Task Editing_unrelated_fields_keeps_the_gross_amount_and_rate_of_an_imported_trade()
    {
        var (host, user, account, aapl) = await CreateAsync();
        using var disposeHost = host;
        // Jak z importu: kwota z dokumentu brokera inna niż ilość × cena × kurs (4012,30), a w drugiej operacji
        // cena w walucie rachunku z kursem 1 (import bez kursu NBP).
        Transaction Imported(decimal price, string priceCurrency, decimal fxRate) => new()
        {
            OwnerUserId = user.Id, BrokerAccountId = account.Id, Type = TransactionType.Buy, Date = TradeDate, Source = "Xtb",
            CashAccountId = account.CashAccounts[0].Id, SecuritiesAccountId = account.SecuritiesAccounts[0].Id, InstrumentId = aapl.Id,
            Quantity = 10, Price = price, PriceCurrency = priceCurrency, FxRate = fxRate, GrossAmount = 4015.80m, Currency = "PLN",
        };
        var withRate = Imported(100m, "USD", 4.0123m);
        var inCashCurrency = Imported(401.58m, "PLN", 1m);
        await host.Get<ITransactionRepository>().AddRangeAsync([withRate, inCashCurrency]);

        foreach (var (id, rate) in new[] { (withRate.Id, 4.0123m), (inCashCurrency.Id, 1m) })
        {
            var input = TransactionInput.From((await host.Transactions.GetByIdAsync(user.Id, id))!);
            input.Fee = 7m;
            input.Note = "prowizja z potwierdzenia";
            input.Date = TradeDate.AddHours(-2);
            var edited = await host.Transactions.UpdateAsync(user.Id, id, input);
            Assert.Equal((rate, 4015.80m, 7m), (edited.Value.FxRate, edited.Value.GrossAmount, edited.Value.Fee));
        }

        // Kurs wpisany w polu okna to świadomy wybór - kwota liczy się od niego.
        var rerate = TransactionInput.From((await host.Transactions.GetByIdAsync(user.Id, withRate.Id))!);
        rerate.FxRate = 4.05m;
        var rerated = await host.Transactions.UpdateAsync(user.Id, withRate.Id, rerate);
        Assert.Equal((4.05m, 4050m), (rerated.Value.FxRate, rerated.Value.GrossAmount));
    }

    [Fact]
    public async Task Changing_a_cash_operation_into_a_purchase_does_not_keep_its_amount_and_rate()
    {
        var (host, user, account, aapl) = await CreateAsync();
        using var disposeHost = host;
        var deposit = await host.DepositAsync(user.Id, account, 1000m, TradeDate);

        var input = TransactionInput.From(deposit); // kwota 1000 i kurs 1 wpłaty
        input.Type = TransactionType.Buy;
        input.SecuritiesAccountId = account.SecuritiesAccounts[0].Id;
        input.InstrumentId = aapl.Id;
        input.Quantity = 10;
        input.Price = 50m;
        var buy = await host.Transactions.UpdateAsync(user.Id, deposit.Id, input);
        Assert.Equal((4.00m, 2000m), (buy.Value.FxRate, buy.Value.GrossAmount)); // 10 × 50 USD po kursie NBP 4,00

        // Przyjęcie papierów: poprawka kosztu za sztukę zmienia koszt nabycia partii.
        var delivery = (await host.Transactions.CreateAsync(user.Id, new TransactionInput
        {
            Type = TransactionType.DeliveryIn, BrokerAccountId = account.Id, CashAccountId = account.CashAccounts[0].Id,
            SecuritiesAccountId = account.SecuritiesAccounts[0].Id, InstrumentId = aapl.Id, Date = TradeDate,
            Quantity = 5, Price = 80m,
        })).Value;
        Assert.Equal(1600m, delivery.AcquisitionCost);
        input = TransactionInput.From(delivery);
        input.Price = 90m;
        var corrected = await host.Transactions.UpdateAsync(user.Id, delivery.Id, input);
        Assert.Equal(1800m, corrected.Value.AcquisitionCost);
    }

    [Fact]
    public async Task Transaction_list_supports_filters_and_newest_first_order()
    {
        var (host, user, account, aapl) = await CreateAsync();
        using var disposeHost = host;
        await host.TradeAsync(user.Id, account, aapl, TransactionType.Buy, 1, 100m, TradeDate);
        await host.TradeAsync(user.Id, account, aapl, TransactionType.Buy, 2, 100m, TradeDate.AddDays(7));

        var all = await host.Transactions.GetAsync(user.Id, user.Id, null);
        Assert.Equal(3, all.Count);
        Assert.Equal(all.Select(t => t.Date).OrderDescending(), all.Select(t => t.Date));

        var buys = await host.Transactions.GetAsync(user.Id, user.Id, new TransactionFilter { Type = TransactionType.Buy, InstrumentId = aapl.Id });
        Assert.Equal([2m, 1m], buys.Select(b => b.Quantity));
        Assert.All(buys, b => Assert.Equal("AAPL", b.Symbol));

        var september2 = await host.Transactions.GetAsync(user.Id, user.Id, new TransactionFilter
        {
            From = DateOnly.FromDateTime(TradeDate), To = DateOnly.FromDateTime(TradeDate),
        });
        Assert.Equal([1m], september2.Select(b => b.Quantity));
    }

    [Fact]
    public async Task Several_operations_are_deleted_together_after_checking_the_ledger_without_all_of_them()
    {
        var (host, user, account, _) = await CreateAsync();
        using var disposeHost = host;
        var pko = await host.AddInstrumentAsync("PKO.WA", 60m, "PLN", exchange: "WSE");
        var first = await host.TradeAsync(user.Id, account, pko, TransactionType.Buy, 10, 50m, TradeDate);
        var second = await host.TradeAsync(user.Id, account, pko, TransactionType.Buy, 10, 52m, TradeDate.AddDays(1));
        var sale = await host.TradeAsync(user.Id, account, pko, TransactionType.Sell, 10, 60m, TradeDate.AddDays(10));
        var repository = host.Get<ITransactionRepository>();
        var changes = 0;
        host.Get<AppEvents>().PortfolioChanged += _ => changes++;

        // Każdy zakup osobno da się usunąć (drugi pokrywa sprzedaż), oba naraz - już nie: skutki liczone bez wszystkich zaznaczonych.
        Assert.Empty(await host.Transactions.GetDeletionProblemsAsync(user.Id, first.Id));
        Assert.Empty(await host.Transactions.GetDeletionProblemsAsync(user.Id, second.Id));
        Assert.NotEmpty(await host.Transactions.GetDeletionProblemsAsync(user.Id, [first.Id, second.Id]));
        var refused = await Assert.ThrowsAsync<DomainException>(() => host.Transactions.DeleteAsync(user.Id, [first.Id, second.Id]));
        Assert.StartsWith("Bez tych operacji:", refused.Message, StringComparison.Ordinal);
        Assert.NotNull(await repository.GetByIdAsync(first.Id));
        Assert.NotNull(await repository.GetByIdAsync(second.Id));
        Assert.Equal(0, changes);

        // Cudze operacje wśród zaznaczonych i nieistniejąca operacja - odmowa bez zmian.
        var other = await host.RegisterAsync("ola");
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Transactions.DeleteAsync(other.Id, [first.Id, sale.Id], allowShortage: true));
        await Assert.ThrowsAsync<DomainException>(() => host.Transactions.DeleteAsync(user.Id, [first.Id, Guid.NewGuid()], allowShortage: true));
        Assert.NotNull(await repository.GetByIdAsync(first.Id));

        // Zakupy razem ze sprzedażą - księga zostaje spójna, więc bez potwierdzenia: jeden zapis i jedno zdarzenie.
        Assert.Empty(await host.Transactions.GetDeletionProblemsAsync(user.Id, [first.Id, second.Id, sale.Id]));
        Assert.Equal(3, await host.Transactions.DeleteAsync(user.Id, [first.Id, second.Id, sale.Id, first.Id]));
        Assert.Equal(1, changes);
        Assert.All(new[] { first.Id, second.Id, sale.Id }, id => Assert.Null(repository.GetByIdAsync(id).GetAwaiter().GetResult()));
    }

    [Fact]
    public async Task GetRecentAsync_returns_latest_operations_up_to_limit_without_running_balances()
    {
        var (host, user, account, aapl) = await CreateAsync();
        using var disposeHost = host;
        for (var i = 1; i <= 9; i++)
        {
            await host.TradeAsync(user.Id, account, aapl, TransactionType.Buy, i, 100m, TradeDate.AddDays(i));
        }

        Assert.Empty(await host.Transactions.GetRecentAsync(user.Id, user.Id, 0));

        var recent = await host.Transactions.GetRecentAsync(user.Id, user.Id, 7);
        Assert.Equal(7, recent.Count);
        Assert.Equal([9m, 8m, 7m, 6m, 5m, 4m, 3m], recent.Select(t => t.Quantity));
        Assert.All(recent, t =>
        {
            Assert.Equal("AAPL", t.Symbol);
            Assert.Equal(account.Name, t.BrokerAccountName);
            Assert.Null(t.BalanceAfter);
        });
    }

    [Fact]
    public async Task Foreign_operations_expose_exchange_rate_and_pln_equivalent()
    {
        var (host, user, account, aapl) = await CreateAsync("USD");
        using var disposeHost = host;
        var pko = await host.AddInstrumentAsync("PKO.WA", 60m, "PLN", exchange: "WSE");
        var ulvr = await host.AddInstrumentAsync("ULVR.L", 40m, "GBP", exchange: "LSE");

        await host.DepositAsync(user.Id, account, 5_000m, DepositDate, "USD");

        // 1. Zakup USD z rachunku USD -> kurs NBP (4,00 USD/PLN) i przeliczenie kwoty na PLN.
        var usdOnUsd = await host.TradeAsync(user.Id, account, aapl, TransactionType.Buy, 10, 100m, TradeDate, fee: 2m, cashCurrency: "USD");

        // 2. Zakup USD z rachunku PLN z własnym kursem brokera -> faktyczny kurs z operacji i kwota już w PLN.
        var usdOnPln = (await host.Transactions.CreateAsync(user.Id, new TransactionInput
        {
            Type = TransactionType.Buy,
            BrokerAccountId = account.Id,
            CashAccountId = account.CashAccounts.First(c => c.Currency == "PLN").Id,
            SecuritiesAccountId = account.SecuritiesAccounts[0].Id,
            InstrumentId = aapl.Id,
            Date = TradeDate.AddDays(1),
            Quantity = 5,
            Price = 100m,
            FxRate = 4.1234m,
            Fee = 5m,
        })).Value;

        // 3. Czysta operacja w PLN -> brak kursu walutowego, kwota PLN równa kwocie operacji.
        var plnOnPln = await host.TradeAsync(user.Id, account, pko, TransactionType.Buy, 10, 50m, TradeDate.AddDays(2));

        // 4. Dywidenda w USD na rachunku USD -> kurs NBP i kwota w PLN.
        var usdDiv = (await host.Transactions.CreateAsync(user.Id, new TransactionInput
        {
            Type = TransactionType.Dividend,
            BrokerAccountId = account.Id,
            CashAccountId = account.CashAccounts.First(c => c.Currency == "USD").Id,
            InstrumentId = aapl.Id,
            Date = TradeDate.AddDays(3),
            GrossAmount = 25m,
            Tax = 3.75m,
        })).Value;

        // 5. Walor GBP kupiony z rachunku USD (przewalutowanie GBP→USD w operacji + NBP USD→PLN).
        var gbpOnUsd = (await host.Transactions.CreateAsync(user.Id, new TransactionInput
        {
            Type = TransactionType.Buy,
            BrokerAccountId = account.Id,
            CashAccountId = account.CashAccounts.First(c => c.Currency == "USD").Id,
            SecuritiesAccountId = account.SecuritiesAccounts[0].Id,
            InstrumentId = ulvr.Id,
            Date = TradeDate.AddDays(4),
            Quantity = 10,
            Price = 40m,
            FxRate = 1.25m,
        })).Value;

        // 6. Split waloru w USD (brak przepływu gotówki i ceny) -> puste pola kursu i kwoty PLN.
        var split = (await host.Transactions.CreateAsync(user.Id, new TransactionInput
        {
            Type = TransactionType.Split,
            BrokerAccountId = account.Id,
            SecuritiesAccountId = account.SecuritiesAccounts[0].Id,
            InstrumentId = aapl.Id,
            Date = TradeDate.AddDays(5),
            SplitRatio = 2m,
        })).Value;

        var rows = (await host.Transactions.GetAsync(user.Id, user.Id)).ToDictionary(r => r.Id);

        var r1 = rows[usdOnUsd.Id];
        Assert.Equal("USD", r1.CashCurrency);
        Assert.Equal("USD", r1.PriceCurrency);
        Assert.Equal(-1002m, r1.CashEffect);
        Assert.Equal(-4008m, r1.CashEffectPln);
        Assert.Equal(4.00m, r1.ExchangeRate);
        Assert.Equal("USD/PLN", r1.ExchangeRatePair);
        Assert.Equal(DateOnly.FromDateTime(TradeDate), r1.ExchangeRateDate);
        Assert.False(r1.ExchangeRateIsActual);

        var r2 = rows[usdOnPln.Id];
        Assert.Equal("PLN", r2.CashCurrency);
        Assert.Equal("USD", r2.PriceCurrency);
        Assert.Equal(-2066.70m, r2.CashEffect);
        Assert.Equal(-2066.70m, r2.CashEffectPln);
        Assert.Equal(4.1234m, r2.ExchangeRate);
        Assert.Equal("USD/PLN", r2.ExchangeRatePair);
        Assert.Null(r2.ExchangeRateDate);
        Assert.True(r2.ExchangeRateIsActual);

        var r3 = rows[plnOnPln.Id];
        Assert.Equal("PLN", r3.CashCurrency);
        Assert.Equal(-500m, r3.CashEffectPln);
        Assert.Null(r3.ExchangeRate);
        Assert.Null(r3.ExchangeRatePair);

        var r4 = rows[usdDiv.Id];
        Assert.Equal(21.25m, r4.CashEffect);
        Assert.Equal(85.00m, r4.CashEffectPln);
        Assert.Equal(4.00m, r4.ExchangeRate);
        Assert.Equal("USD/PLN", r4.ExchangeRatePair);
        Assert.False(r4.ExchangeRateIsActual);

        var r5 = rows[gbpOnUsd.Id];
        Assert.Equal(-500m, r5.CashEffect);
        Assert.Equal(-2000m, r5.CashEffectPln);
        Assert.Equal(4.00m, r5.ExchangeRate);
        Assert.Equal("USD/PLN", r5.ExchangeRatePair);
        Assert.Equal(1.25m, r5.TradeFxRate);
        Assert.Equal("GBP/USD", r5.TradeFxPair);

        var r6 = rows[split.Id];
        Assert.Null(r6.CashEffectPln);
        Assert.Null(r6.ExchangeRate);
    }

    [Fact]
    public async Task Currency_exchange_shows_actual_rate_and_pln_value_on_both_accounts()
    {
        var (host, user, accountA, _) = await CreateAsync("EUR");
        using var disposeHost = host;
        var accountB = await host.CreateAccountAsync(user.Id, "Konto B", additionalCurrencies: "EUR");
        var plnA = accountA.CashAccounts.First(c => c.Currency == "PLN");
        var eurB = accountB.CashAccounts.First(c => c.Currency == "EUR");

        var ex = (await host.Transactions.CreateAsync(user.Id, new TransactionInput
        {
            Type = TransactionType.CurrencyExchange,
            BrokerAccountId = accountA.Id,
            CashAccountId = plnA.Id,
            CounterCashAccountId = eurB.Id,
            Date = TradeDate,
            GrossAmount = 4250m,
            CounterAmount = 1000m,
        })).Value;

        var fromA = (await host.Transactions.GetAsync(user.Id, user.Id, new TransactionFilter { BrokerAccountId = accountA.Id }))
            .Single(r => r.Id == ex.Id);
        Assert.Equal("PLN", fromA.CashCurrency);
        Assert.Equal(-4250m, fromA.CashEffect);
        Assert.Equal(-4250m, fromA.CashEffectPln);
        Assert.Equal(4.25m, fromA.ExchangeRate);
        Assert.Equal("EUR/PLN", fromA.ExchangeRatePair);
        Assert.True(fromA.ExchangeRateIsActual);

        var onB = (await host.Transactions.GetAsync(user.Id, user.Id, new TransactionFilter { BrokerAccountId = accountB.Id }))
            .Single(r => r.Id == ex.Id);
        Assert.Equal("EUR", onB.CashCurrency);
        Assert.Equal(1000m, onB.CashEffect);
        Assert.Equal(4250m, onB.CashEffectPln);
        Assert.Equal(4.25m, onB.ExchangeRate);
        Assert.Equal("EUR/PLN", onB.ExchangeRatePair);
        Assert.True(onB.ExchangeRateIsActual);
    }

    [Fact]
    public async Task Low_unit_currency_exchange_keeps_six_decimals_and_missing_nbp_rate_returns_null_pln()
    {
        var (host, user, account, _) = await CreateAsync("JPY", "SEK");
        using var disposeHost = host;
        var pln = account.CashAccounts.First(c => c.Currency == "PLN");
        var jpy = account.CashAccounts.First(c => c.Currency == "JPY");
        var sek = account.CashAccounts.First(c => c.Currency == "SEK");

        // 2 651,20 PLN -> 100 000 JPY => kurs 0,026512 (6 miejsc po przecinku, bez obcinania do 0,0265).
        var ex = (await host.Transactions.CreateAsync(user.Id, new TransactionInput
        {
            Type = TransactionType.CurrencyExchange,
            BrokerAccountId = account.Id,
            CashAccountId = pln.Id,
            CounterCashAccountId = jpy.Id,
            Date = TradeDate,
            GrossAmount = 2651.20m,
            CounterAmount = 100_000m,
        })).Value;

        // SEK nie ma kursu w FakeExchangeRateProvider -> brak kursu NBP daje null w ExchangeRate i CashEffectPln.
        var sekDep = (await host.Transactions.CreateAsync(user.Id, new TransactionInput
        {
            Type = TransactionType.Deposit,
            BrokerAccountId = account.Id,
            CashAccountId = sek.Id,
            Date = TradeDate.AddDays(1),
            GrossAmount = 500m,
        })).Value;

        var rows = (await host.Transactions.GetAsync(user.Id, user.Id)).ToDictionary(r => r.Id);

        Assert.Equal(0.026512m, rows[ex.Id].ExchangeRate);
        Assert.Equal("JPY/PLN", rows[ex.Id].ExchangeRatePair);
        Assert.Equal(-2651.20m, rows[ex.Id].CashEffectPln);

        Assert.Equal("SEK", rows[sekDep.Id].CashCurrency);
        Assert.Equal(500m, rows[sekDep.Id].CashEffect);
        Assert.Null(rows[sekDep.Id].ExchangeRate);
        Assert.Null(rows[sekDep.Id].CashEffectPln);
    }
}
