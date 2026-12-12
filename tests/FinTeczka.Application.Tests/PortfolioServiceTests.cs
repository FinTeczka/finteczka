using FinTeczka.Application.Services;
using FinTeczka.Domain.Accounts;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Tests;

public class PortfolioServiceTests
{
    [Fact]
    public async Task Snapshot_values_cash_and_holdings_in_pln_with_allocation()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id, "Główne");
        await host.DepositAsync(user.Id, account, 10_000m, new DateTime(2025, 9, 1));
        var aapl = await host.AddInstrumentAsync("AAPL", 110m, "USD", previousClose: 108m, name: "Apple Inc.");
        await host.TradeAsync(user.Id, account, aapl, TransactionType.Buy, 10, 100m, new DateTime(2025, 9, 2, 15, 30, 0));

        var snapshot = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);

        Assert.False(snapshot.IsReadOnly);
        Assert.Equal(user.Id, snapshot.OwnerUserId);
        Assert.Empty(snapshot.Warnings);
        var view = Assert.Single(snapshot.Accounts);
        Assert.True(view.CanEdit);

        var cash = Assert.Single(view.Cash);
        Assert.Equal("PLN", cash.Currency);
        Assert.Equal(6000m, cash.Balance);
        Assert.Equal(6000m, cash.BalancePln);

        var holding = Assert.Single(snapshot.Holdings);
        Assert.Equal(aapl.Id, holding.Instrument.Id);
        Assert.Equal(10m, holding.Quantity);
        Assert.Equal(100m, holding.AveragePrice);
        Assert.Equal(110m, holding.Price);
        Assert.True(holding.HasLivePrice);
        Assert.Equal(1100m, holding.ValueInCurrency);
        Assert.Equal(4400m, holding.ValuePln); // 1100 USD × 4,00
        Assert.Equal(4000m, holding.CostPln);
        Assert.Equal(400m, holding.UnrealizedPln);
        Assert.Equal(10m, holding.UnrealizedPercent);
        Assert.Equal(80m, holding.DayChangePln); // 10 × (110 - 108) × 4,00
        Assert.Equal(new DateTime(2025, 9, 2, 15, 30, 0), holding.FirstPurchase);
        Assert.Equal(4400m / 10_400m * 100m, holding.WeightPercent);

        Assert.Equal(6000m, snapshot.CashPln);
        Assert.Equal(4400m, snapshot.SecuritiesPln);
        Assert.Equal(10_400m, snapshot.TotalPln);
        Assert.Equal(10_000m, snapshot.NetDepositsPln);
        Assert.Equal(400m, snapshot.TotalGainPln);
        Assert.Equal(400m, snapshot.UnrealizedPln);
        // Kurs USD bez zmian od zakupu (4,00) - cały wynik z kursu waloru, nic z waluty.
        Assert.Equal((400m, 0m, 0m), (holding.PriceResultPln, holding.CurrencyResultPln, snapshot.CurrencyResultPln));

        Assert.Equal([("Gotówka", 6000m, 57.69m), ("Akcje", 4400m, 42.31m)], snapshot.ByAssetClass.Select(s => (s.Label, s.ValuePln, s.Percent)));
        Assert.Equal([("PLN", 6000m), ("USD", 4400m)], snapshot.ByCurrency.Select(s => (s.Label, s.ValuePln)));
        Assert.Equal([("AAPL", 4400m, holding.Instrument.Id)], snapshot.ByInstrument.Select(s => (s.Label, s.ValuePln, s.InstrumentId))); // walor - link przy symbolu
        Assert.All(snapshot.ByCurrency, s => Assert.Null(s.InstrumentId));
        Assert.Equal([("Główne", 10_400m)], snapshot.ByAccount.Select(s => (s.Label, s.ValuePln)));
        Assert.InRange(snapshot.ByAssetClass.Sum(s => s.Percent), 99.99m, 100.01m);
        Assert.InRange(snapshot.ByCurrency.Sum(s => s.Percent), 99.99m, 100.01m);
    }

    [Fact]
    public void Result_of_a_foreign_position_splits_into_the_price_of_the_security_and_the_currency()
    {
        // 10 szt. kupione po 100 USD przy kursie 3,80 (koszt 3 800 zł); dziś 120 USD przy kursie 4,10 (wartość 4 920 zł).
        var usd = new HoldingView
        {
            Instrument = new Instrument { Symbol = "AAPL", Currency = "USD" }, Quantity = 10, AveragePrice = 100m, CostPln = 3_800m, Price = 120m,
            ValueInCurrency = 1_200m, ValuePln = 4_920m,
        };
        Assert.Equal((3.80m, 4.10m), (usd.PurchaseFxRate, usd.CurrentFxRate));
        // Z kursu waloru: 200 USD × 4,10; z waluty: 1 000 USD × (4,10 - 3,80); razem cały wynik.
        Assert.Equal((820m, 300m, 1_120m), (usd.PriceResultPln, usd.CurrencyResultPln, usd.UnrealizedPln));

        // Słabszy dolar (3,50) zjada część zysku z kursu waloru.
        var weakerDollar = usd with { ValuePln = 4_200m };
        Assert.Equal((700m, -300m, 400m), (weakerDollar.PriceResultPln, weakerDollar.CurrencyResultPln, weakerDollar.UnrealizedPln));

        var pln = new HoldingView
        {
            Instrument = new Instrument { Symbol = "PKN", Currency = "PLN" }, Quantity = 10, AveragePrice = 60m, CostPln = 600m, Price = 70m,
            ValueInCurrency = 700m, ValuePln = 700m,
        };
        Assert.Equal((null, null, null, null), (pln.PriceResultPln, pln.CurrencyResultPln, pln.PurchaseFxRate, pln.CurrentFxRate));

        PortfolioSnapshot Snapshot(params HoldingView[] holdings) => new() { Accounts = [new AccountView { Account = new BrokerAccount { Name = "Konto" }, Holdings = holdings }] };
        Assert.Equal(300m, Snapshot(usd, pln).CurrencyResultPln);
        Assert.Null(Snapshot(pln).CurrencyResultPln); // same walory w złotych - bez podziału
    }

    [Fact]
    public async Task Snapshot_includes_realized_profit_income_and_fees()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id, "Główne");
        await host.DepositAsync(user.Id, account, 10_000m, new DateTime(2025, 9, 1));
        var pkn = await host.AddInstrumentAsync("PKN.WA", 70m, "PLN", exchange: "WSE");
        await host.TradeAsync(user.Id, account, pkn, TransactionType.Buy, 100, 60m, new DateTime(2025, 9, 2), fee: 10m);
        await host.TradeAsync(user.Id, account, pkn, TransactionType.Sell, 40, 65m, new DateTime(2025, 9, 10), fee: 5m);
        await host.CashAsync(user.Id, account, TransactionType.Dividend, 120m, new DateTime(2025, 9, 15), tax: 22.80m, instrumentId: pkn.Id);
        await host.CashAsync(user.Id, account, TransactionType.Fee, 9.99m, new DateTime(2025, 9, 30));

        var snapshot = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);

        // Koszt sprzedanych 40 szt.: 40/100 × 6010 = 2404; przychód 2600 - prowizja 5.
        Assert.Equal(191m, snapshot.RealizedPln);
        Assert.Equal(191m, snapshot.RealizedYtdPln);
        Assert.Equal(97.20m, snapshot.DividendsPln);
        Assert.Equal(97.20m, snapshot.DividendsYtdPln);
        Assert.Equal(24.99m, snapshot.FeesPln);
        Assert.Equal(22.80m, snapshot.TaxesPaidPln);
        var holding = Assert.Single(snapshot.Holdings);
        Assert.Equal(60m, holding.Quantity);
        Assert.Equal(3606m, holding.CostPln);
        Assert.Equal(4200m, holding.ValuePln);
        Assert.Equal(10_000m - 6010m + 2595m + 97.20m - 9.99m, snapshot.CashPln);
        Assert.Equal(InstrumentType.Stock, holding.Instrument.Type);
    }

    [Fact]
    public async Task Holding_without_live_price_is_valued_at_last_purchase_price()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id);
        await host.DepositAsync(user.Id, account, 1000m, new DateTime(2025, 9, 1));
        var manual = await host.Instruments.CreateManualAsync(user.Id, new Services.InstrumentInput { Symbol = "fund1", Name = "Fundusz", Currency = "PLN", Type = InstrumentType.Fund });
        await host.TradeAsync(user.Id, account, manual, TransactionType.Buy, 10, 50m, new DateTime(2025, 9, 2));
        await host.TradeAsync(user.Id, account, manual, TransactionType.Buy, 10, 55m, new DateTime(2025, 9, 3));

        var holding = Assert.Single((await host.Portfolio.GetSnapshotAsync(user.Id, user.Id)).Holdings);

        Assert.False(holding.HasLivePrice);
        Assert.Equal(55m, holding.Price);
        Assert.Equal(1100m, holding.ValuePln);
        Assert.Equal(1050m, holding.CostPln);
        Assert.Equal("FUND1", holding.Symbol);
    }

    [Fact]
    public async Task Snapshot_for_shared_viewer_shows_the_whole_portfolio_read_only()
    {
        using var host = new TestHost();
        var owner = await host.RegisterAsync("anna");
        var viewer = await host.RegisterAsync("bartek");
        var xtb = await host.CreateAccountAsync(owner.Id, "XTB");
        var ike = await host.CreateAccountAsync(owner.Id, "IKE");
        await host.DepositAsync(owner.Id, xtb, 1000m, new DateTime(2025, 9, 1));
        await host.DepositAsync(owner.Id, ike, 5000m, new DateTime(2025, 9, 1));
        await host.Shares.ShareAsync(owner.Id, "bartek", includeRedFolder: false);

        var ownerView = await host.Portfolio.GetSnapshotAsync(owner.Id, owner.Id);
        var viewerView = await host.Portfolio.GetSnapshotAsync(viewer.Id, owner.Id);

        Assert.False(ownerView.IsReadOnly);
        Assert.Equal(6000m, ownerView.TotalPln);
        Assert.True(viewerView.IsReadOnly);
        Assert.Equal(2, viewerView.Accounts.Count);
        Assert.All(viewerView.Accounts, a => Assert.False(a.CanEdit));
        Assert.Equal(6000m, viewerView.TotalPln);
        Assert.Equal(6000m, viewerView.NetDepositsPln);
    }

    [Fact]
    public async Task Position_held_on_several_accounts_lists_all_of_them_in_the_combined_view()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var xtb = await host.CreateAccountAsync(user.Id, "XTB");
        var ibkr = await host.CreateAccountAsync(user.Id, "IBKR", Domain.Accounts.BrokerKind.InteractiveBrokers);
        var pkn = await host.AddInstrumentAsync("PKN.WA", 66m, "PLN", exchange: "WSE");
        foreach (var account in new[] { xtb, ibkr })
        {
            await host.DepositAsync(user.Id, account, 1000m, new DateTime(2025, 9, 1));
            await host.TradeAsync(user.Id, account, pkn, Domain.Transactions.TransactionType.Buy, 5, 60m, new DateTime(2025, 9, 2, 10, 0, 0));
        }

        var snapshot = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);

        var combined = Assert.Single(snapshot.AggregatedHoldings);
        Assert.Equal(10m, combined.Quantity);
        Assert.Equal([("XTB", Domain.Accounts.BrokerKind.Xtb), ("IBKR", Domain.Accounts.BrokerKind.InteractiveBrokers)],
            combined.Accounts.Select(a => (a.Name, a.Broker)).OrderByDescending(a => a.Name));
        Assert.All(snapshot.Holdings, h => Assert.Equal(h.BrokerAccountId, Assert.Single(h.Accounts).Id));
    }

    [Fact]
    public async Task Snapshot_of_user_without_accounts_is_empty()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var snapshot = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        Assert.Empty(snapshot.Accounts);
        Assert.Equal(0m, snapshot.TotalPln);
        Assert.Empty(snapshot.ByAssetClass);
    }

    [Fact]
    public async Task Snapshot_is_refreshed_after_data_changes()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id);
        await host.DepositAsync(user.Id, account, 1000m, new DateTime(2025, 9, 1));
        Assert.Equal(1000m, (await host.Portfolio.GetSnapshotAsync(user.Id, user.Id)).CashPln);

        await host.DepositAsync(user.Id, account, 500m, new DateTime(2025, 9, 2));
        Assert.Equal(1500m, (await host.Portfolio.GetSnapshotAsync(user.Id, user.Id)).CashPln);
    }

    [Fact]
    public async Task TransactionReadCache_reuses_decrypted_list_across_services_and_invalidates_on_writes_and_forget()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id);
        var pko = await host.AddInstrumentAsync("PKO.WA", 60m, "PLN", exchange: "WSE");
        await host.DepositAsync(user.Id, account, 1000m, new DateTime(2025, 9, 1));
        await host.TradeAsync(user.Id, account, pko, TransactionType.Buy, 5, 50m, new DateTime(2025, 9, 2));

        var txCache = host.Get<TransactionReadCache>();
        var repo = host.Get<FinTeczka.Application.Abstractions.ITransactionRepository>();

        var first = await txCache.GetByBrokerAccountsAsync(user.Id, user.Id, [account.Id], repo);
        Assert.Equal(1, txCache.Count(user.Id, user.Id));

        // Odświeżenie samych kursów nie unieważnia zapamiętanej listy transakcji.
        host.Get<FinTeczka.Application.Common.AppEvents>().RaiseMarketDataUpdated(quotesOnly: true);
        var afterQuotes = await txCache.GetByBrokerAccountsAsync(user.Id, user.Id, [account.Id], repo);
        Assert.Same(first, afterQuotes);

        // Bezpośredni zapis w repozytorium (bez PortfolioChanged) od razu unieważnia pamięć.
        var direct = new Transaction
        {
            OwnerUserId = user.Id, BrokerAccountId = account.Id, CashAccountId = account.CashAccounts[0].Id,
            Type = TransactionType.Deposit, Date = new DateTime(2025, 9, 5), GrossAmount = 250m, Currency = "PLN",
            CreatedAtUtc = TestHost.DefaultNow.UtcDateTime,
        };
        await repo.AddAsync(direct);
        var afterDirect = await txCache.GetByBrokerAccountsAsync(user.Id, user.Id, [account.Id], repo);
        Assert.NotSame(first, afterDirect);
        Assert.Equal(first.Count + 1, afterDirect.Count);

        // Zamknięcie kluczy / wylogowanie czyści wpis użytkownika.
        txCache.Forget(user.Id);
        Assert.Equal(0, txCache.Count(user.Id, user.Id));
    }
}
