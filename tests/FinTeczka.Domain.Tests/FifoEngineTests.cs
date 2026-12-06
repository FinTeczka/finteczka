using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Portfolio;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Domain.Tests;

public class FifoEngineTests
{
    [Fact]
    public void Sell_matches_lots_in_fifo_order_with_proportional_fees()
    {
        var s = new Scenario();
        var pkn = s.Stock("PKN");
        s.Add(TransactionType.Deposit, new DateTime(2025, 1, 2), gross: 10_000);
        s.Add(TransactionType.Buy, new DateTime(2025, 1, 3), pkn, 10, 100, fee: 5);
        s.Add(TransactionType.Buy, new DateTime(2025, 2, 3), pkn, 10, 120, fee: 5);
        s.Add(TransactionType.Sell, new DateTime(2025, 3, 3), pkn, 15, 130, fee: 6);

        var ledger = s.Ledger();

        Assert.Equal(2, ledger.Realized.Count);
        var first = ledger.Realized[0];
        var second = ledger.Realized[1];
        Assert.Equal(10, first.Quantity);
        Assert.Equal(1005m, first.CostPln);
        Assert.Equal(1300m, first.RevenuePln);
        Assert.Equal(4m, first.SaleCostsPln);
        Assert.Equal(5, second.Quantity);
        Assert.Equal(602.50m, second.CostPln);
        Assert.Equal(650m, second.RevenuePln);
        Assert.Equal(2m, second.SaleCostsPln);
        Assert.Equal(336.50m, ledger.Realized.Sum(r => r.ProfitPln!.Value));

        var open = Assert.Single(ledger.OpenLots);
        Assert.Equal(5, open.Quantity);
        Assert.Equal(602.50m, open.RemainingCostPln);
        Assert.Equal(10_000m - 1005 - 1205 + 1944, ledger.CashBalance(s.Cash()));
    }

    [Fact]
    public void Sale_of_a_specified_lot_takes_that_lot_instead_of_the_oldest()
    {
        var s = new Scenario();
        var pkn = s.Stock("PKN");
        s.Add(TransactionType.Deposit, new DateTime(2025, 1, 2), gross: 10_000);
        s.Add(TransactionType.Buy, new DateTime(2025, 1, 3), pkn, 10, 100).LotKey = "xtb:1";
        s.Add(TransactionType.Buy, new DateTime(2025, 2, 3), pkn, 10, 120).LotKey = "xtb:2";
        s.Add(TransactionType.Sell, new DateTime(2025, 3, 3), pkn, 10, 130).LotKey = "xtb:2"; // XTB: wybrana młodsza pozycja

        var ledger = s.Ledger();

        var sold = Assert.Single(ledger.Realized);
        Assert.Equal((1200m, true), (sold.CostPln!.Value, sold.LotSpecified));
        var open = Assert.Single(ledger.OpenLots);
        Assert.Equal(("xtb:1", 1000m), (open.LotKey, open.RemainingCostPln!.Value));
        Assert.Empty(ledger.Warnings);
    }

    [Fact]
    public void Oldest_lot_sold_by_its_number_is_not_marked_and_a_missing_or_too_small_lot_falls_back_to_fifo_with_a_warning()
    {
        var s = new Scenario();
        var pkn = s.Stock("PKN");
        s.Add(TransactionType.Deposit, new DateTime(2025, 1, 2), gross: 10_000);
        s.Add(TransactionType.Buy, new DateTime(2025, 1, 3), pkn, 10, 100).LotKey = "xtb:1";
        s.Add(TransactionType.Buy, new DateTime(2025, 2, 3), pkn, 10, 120); // zakup z importu sprzed numerów pozycji
        s.Add(TransactionType.Buy, new DateTime(2025, 2, 4), pkn, 5, 110).LotKey = "xtb:3";
        s.Add(TransactionType.Sell, new DateTime(2025, 3, 3), pkn, 4, 130).LotKey = "xtb:1"; // XTB domyślnie: najstarsza pozycja
        s.Add(TransactionType.Sell, new DateTime(2025, 3, 4), pkn, 2, 130).LotKey = "xtb:9"; // takiej pozycji nie ma
        s.Add(TransactionType.Sell, new DateTime(2025, 3, 5), pkn, 8, 130).LotKey = "xtb:3"; // pozycja ma tylko 5 szt.

        var ledger = s.Ledger();

        Assert.Equal([(4m, false), (2m, false), (5m, true), (3m, false)], ledger.Realized.Select(r => (r.Quantity, r.LotSpecified)));
        Assert.Equal(550m, ledger.Realized[2].CostPln); // wskazana partia po 110
        Assert.Equal(2, ledger.Warnings.Count);
        Assert.Contains(ledger.Warnings, w => w.Message.Contains("pozycja XTB 9", StringComparison.Ordinal) && w.Message.Contains("FIFO", StringComparison.Ordinal));
        Assert.Contains(ledger.Warnings, w => w.Message.Contains("pozycja XTB 3", StringComparison.Ordinal) && w.Message.Contains("ma 5 szt.", StringComparison.Ordinal));
        Assert.Equal(11m, ledger.OpenLots.Sum(l => l.Quantity));
    }

    [Fact]
    public void Snapshots_from_one_pass_equal_separate_ledgers_of_transactions_up_to_each_day()
    {
        var s = new Scenario();
        var pkn = s.Stock("PKN");
        var cdr = s.Stock("CDR");
        s.Add(TransactionType.Deposit, new DateTime(2025, 1, 2), gross: 10_000);
        s.Add(TransactionType.Buy, new DateTime(2025, 1, 3), pkn, 10, 100, fee: 5);
        s.Add(TransactionType.Buy, new DateTime(2025, 1, 31, 15, 0, 0), cdr, 5, 200);
        s.Add(TransactionType.Buy, new DateTime(2025, 2, 3), pkn, 10, 120, fee: 5);
        s.Add(TransactionType.Sell, new DateTime(2025, 3, 3), pkn, 15, 130, fee: 6);
        s.Add(TransactionType.Sell, new DateTime(2025, 3, 31), cdr, 5, 210);
        DateOnly[] days = [new(2024, 12, 31), new(2025, 1, 31), new(2025, 2, 28), new(2025, 3, 31), new(2025, 4, 30)];
        var engine = new FifoEngine(s.Catalog, s.Instruments, s.Fx, ConversionMode.Valuation);
        static string State(LedgerResult ledger, IEnumerable<Lot> lots) =>
            string.Join(";", ledger.CashBalances.OrderBy(c => c.Key).Select(c => $"{c.Key}={c.Value}"))
            + "|" + string.Join(";", lots.OrderBy(l => l.OpenDate).ThenBy(l => l.InstrumentId).Select(l => $"{l.InstrumentId}:{l.Quantity}:{l.RemainingCostPln}"));

        var snapshots = new Dictionary<DateOnly, string>();
        engine.Process(s.Transactions, days, (day, ledger, lots) => snapshots[day] = State(ledger, lots));

        foreach (var day in days)
        {
            var separate = engine.Process(s.Transactions.Where(t => t.TradeDate <= day));
            Assert.Equal(State(separate, separate.OpenLots), snapshots[day]);
        }

        Assert.Contains(cdr.Id.ToString(), snapshots[new DateOnly(2025, 1, 31)], StringComparison.Ordinal); // zakup z 31.01 po południu
    }

    [Fact]
    public void Acquisition_with_the_same_timestamp_goes_before_disposal()
    {
        // Spin-off i sprzedaż ułamka akcji przez brokera o tej samej godzinie - zapisane w odwrotnej kolejności.
        var s = new Scenario();
        var child = s.Stock("CHLD");
        var at = new DateTime(2024, 4, 1, 20, 25, 0);
        s.Add(TransactionType.Sell, at, child, 0.5m, 28);
        s.Add(TransactionType.DeliveryIn, at, child, 5.5m, 0);

        var ledger = s.Ledger();

        var sale = Assert.Single(ledger.Realized);
        Assert.Equal((0.5m, 0m, 14m), (sale.Quantity, sale.CostPln!.Value, sale.RevenuePln!.Value));
        Assert.Equal(5m, Assert.Single(ledger.OpenLots).Quantity);
    }

    [Fact]
    public void Full_lot_consumption_allocates_exact_remaining_cost_without_rounding_drift()
    {
        var s = new Scenario();
        var x = s.Stock("X");
        s.Add(TransactionType.Buy, new DateTime(2025, 1, 3), x, 3, 10, fee: 1); // koszt 31 zł / 3 szt.
        s.Add(TransactionType.Sell, new DateTime(2025, 2, 3), x, 1, 12);
        s.Add(TransactionType.Sell, new DateTime(2025, 2, 4), x, 1, 12);
        s.Add(TransactionType.Sell, new DateTime(2025, 2, 5), x, 1, 12);
        var ledger = s.Ledger();
        Assert.Equal(31m, ledger.Realized.Sum(r => r.CostPln!.Value));
        Assert.Empty(ledger.OpenLots);
    }

    [Fact]
    public void Split_scales_quantity_but_keeps_total_cost()
    {
        var s = new Scenario();
        var x = s.Stock("X");
        s.Add(TransactionType.Buy, new DateTime(2025, 1, 3), x, 10, 100);
        var split = new Transaction
        {
            OwnerUserId = s.Owner, BrokerAccountId = s.Account.Id, Type = TransactionType.Split, Date = new DateTime(2025, 2, 1),
            SecuritiesAccountId = s.Securities(), InstrumentId = x.Id, SplitRatio = 4, CreatedAtUtc = DateTime.UnixEpoch.AddDays(1),
        };
        s.Transactions.Add(split);
        s.Add(TransactionType.Sell, new DateTime(2025, 3, 3), x, 20, 30);
        var ledger = s.Ledger();
        var realized = Assert.Single(ledger.Realized);
        Assert.Equal(500m, realized.CostPln);
        var lot = Assert.Single(ledger.OpenLots);
        Assert.Equal(20, lot.Quantity);
        Assert.Equal(25m, lot.UnitPrice);
        Assert.Equal(500m, lot.RemainingCostPln);
    }

    [Fact]
    public void Sale_can_point_to_a_purchase_without_broker_lot_number_by_its_operation()
    {
        var s = new Scenario(broker: BrokerKind.Other);
        var pkn = s.Stock("PKN");
        s.Add(TransactionType.Deposit, new DateTime(2025, 1, 2), gross: 10_000);
        s.Add(TransactionType.Buy, new DateTime(2025, 1, 3), pkn, 10, 100);
        var younger = s.Add(TransactionType.Buy, new DateTime(2025, 2, 3), pkn, 10, 120);
        s.Add(TransactionType.Sell, new DateTime(2025, 3, 3), pkn, 6, 130).LotKey = LotKeys.ForAcquisition(younger.Id);
        s.Add(TransactionType.Sell, new DateTime(2025, 3, 4), pkn, 6, 130); // bez wskazania - od najstarszej

        var ledger = s.Ledger();

        Assert.Equal([(6m, 720m, true), (6m, 600m, false)], ledger.Realized.Select(r => (r.Quantity, r.CostPln!.Value, r.LotSpecified)));
        Assert.Equal([4m, 4m], ledger.OpenLots.Select(l => l.Quantity));
        Assert.Empty(ledger.Warnings);
    }

    [Fact]
    public void Sale_of_a_purchase_no_longer_on_the_account_falls_back_to_fifo_with_an_advisory_warning()
    {
        var s = new Scenario(broker: BrokerKind.Other);
        var pkn = s.Stock("PKN");
        s.Add(TransactionType.Deposit, new DateTime(2025, 1, 2), gross: 10_000);
        s.Add(TransactionType.Buy, new DateTime(2025, 1, 3), pkn, 10, 100);
        var younger = s.Add(TransactionType.Buy, new DateTime(2025, 2, 3), pkn, 4, 120);
        s.Add(TransactionType.Sell, new DateTime(2025, 3, 3), pkn, 5, 130).LotKey = LotKeys.ForAcquisition(younger.Id); // partia ma 4 szt.
        s.Add(TransactionType.Sell, new DateTime(2025, 3, 4), pkn, 2, 130).LotKey = LotKeys.ForAcquisition(younger.Id); // już sprzedana

        var ledger = s.Ledger();

        Assert.Equal([(4m, 480m), (1m, 100m), (2m, 200m)], ledger.Realized.Select(r => (r.Quantity, r.CostPln!.Value)));
        Assert.Equal(2, ledger.Warnings.Count);
        Assert.All(ledger.Warnings, w => Assert.True(w.Advisory));
        Assert.Contains(ledger.Warnings, w => w.Message.Contains("wskazana partia (zakup z 2025-02-03) ma 4 szt.", StringComparison.Ordinal));
        Assert.Contains(ledger.Warnings, w => w.Message.Contains("której nie ma już na rachunku", StringComparison.Ordinal));
    }

    [Fact]
    public void Spun_off_and_converted_lots_can_be_pointed_to_by_their_original_purchase()
    {
        var s = new Scenario(broker: BrokerKind.Other);
        var parent = s.Stock("PRNT");
        var child = s.Stock("CHLD");
        var acquirer = s.Stock("ACQ");
        s.Add(TransactionType.Buy, new DateTime(2022, 1, 3), parent, 10, 100);
        var second = s.Add(TransactionType.Buy, new DateTime(2023, 1, 3), parent, 10, 200);
        s.Transactions.Add(SpinOff(s, parent, child, new DateTime(2024, 4, 1), 5, movedCost: 600));
        s.Transactions.Add(new Transaction
        {
            OwnerUserId = s.Owner, BrokerAccountId = s.Account.Id, Type = TransactionType.Conversion, Date = new DateTime(2024, 6, 3),
            SecuritiesAccountId = s.Securities(), InstrumentId = acquirer.Id, RelatedInstrumentId = parent.Id, SplitRatio = 2, Quantity = 40,
            Currency = "PLN", CreatedAtUtc = DateTime.UnixEpoch.AddDays(2),
        });
        s.Add(TransactionType.Sell, new DateTime(2024, 7, 1), child, 1, 90).LotKey = LotKeys.ForAcquisition(second.Id);
        s.Add(TransactionType.Sell, new DateTime(2024, 7, 1), acquirer, 2, 90).LotKey = LotKeys.ForAcquisition(second.Id);

        var ledger = s.Ledger();

        // Nowe akcje z drugiej partii: 2,5 szt. z 400 zł kosztu; akcje spółki przejmującej z drugiej partii: 20 szt. z 1600 zł.
        Assert.Equal([(child.Id, 160m, true), (acquirer.Id, 160m, true)], ledger.Realized.Select(r => (r.InstrumentId, r.CostPln!.Value, r.LotSpecified)));
        Assert.Empty(ledger.Warnings);
    }

    private static Transaction SpinOff(Scenario s, Instrument parent, Instrument child, DateTime date, decimal received, decimal movedCost = 0,
        decimal firstLotChildCost = 0, decimal childPerParent = 0.25m) => new()
    {
        OwnerUserId = s.Owner, BrokerAccountId = s.Account.Id, Type = TransactionType.SpinOff, Date = date, SecuritiesAccountId = s.Securities(),
        InstrumentId = child.Id, RelatedInstrumentId = parent.Id, Quantity = received, GrossAmount = movedCost, Price = firstLotChildCost,
        SplitRatio = childPerParent, Currency = "PLN", CreatedAtUtc = DateTime.UnixEpoch.AddDays(1),
    };

    [Theory]
    [InlineData(600, 0)] // znany cały przeniesiony koszt
    [InlineData(0, 80)] // znany tylko koszt nowej akcji z pierwszej partii (IB przy sprzedaży ułamka): 80 × 0,25 / 100 = 20%
    public void Spin_off_moves_the_same_share_of_each_parent_lot_cost_keeping_purchase_dates(decimal movedCost, decimal firstLotChildCost)
    {
        var s = new Scenario();
        var parent = s.Stock("PRNT");
        var child = s.Stock("CHLD");
        s.Add(TransactionType.Buy, new DateTime(2022, 1, 3), parent, 10, 100);
        s.Add(TransactionType.Buy, new DateTime(2023, 1, 3), parent, 10, 200);
        var at = new DateTime(2024, 4, 1, 20, 25, 0);
        s.Transactions.Add(SpinOff(s, parent, child, at, 5, movedCost, firstLotChildCost));
        s.Add(TransactionType.Sell, at, child, 2.5m, 90); // ta sama chwila co wydzielenie - po nim

        var ledger = s.Ledger();

        var parentLots = ledger.OpenLots.Where(l => l.InstrumentId == parent.Id).ToList();
        Assert.Equal([800m, 1600m], parentLots.Select(l => l.RemainingCostPln!.Value)); // 80% kosztu każdej partii
        Assert.Equal([80m, 160m], parentLots.Select(l => l.UnitPrice));
        var sale = Assert.Single(ledger.Realized);
        Assert.Equal((2.5m, 200m, new DateTime(2022, 1, 3)), (sale.Quantity, sale.CostPln!.Value, sale.BuyDate!.Value)); // pierwsza partia nowych akcji
        var childLot = Assert.Single(ledger.OpenLots, l => l.InstrumentId == child.Id);
        Assert.Equal((2.5m, 400m, new DateTime(2023, 1, 3), 160m), (childLot.Quantity, childLot.RemainingCostPln!.Value, childLot.OpenDate, childLot.UnitPrice));
        Assert.Empty(ledger.Warnings);
    }

    [Fact]
    public void Spin_off_without_cost_information_keeps_whole_cost_in_parent()
    {
        var s = new Scenario();
        var parent = s.Stock("PRNT");
        var child = s.Stock("CHLD");
        s.Add(TransactionType.Buy, new DateTime(2022, 1, 3), parent, 10, 100);
        s.Transactions.Add(SpinOff(s, parent, child, new DateTime(2024, 4, 1), 2.5m));

        var ledger = s.Ledger();

        Assert.Equal(1000m, ledger.OpenLots.Single(l => l.InstrumentId == parent.Id).RemainingCostPln);
        var childLot = ledger.OpenLots.Single(l => l.InstrumentId == child.Id);
        Assert.Equal((2.5m, 0m), (childLot.Quantity, childLot.RemainingCostPln!.Value));
    }

    [Fact]
    public void Conversion_moves_lots_to_the_acquirer_keeping_cost_and_purchase_dates()
    {
        // Połączenie Lotos → PKN Orlen: 1,075 akcji PKN za akcję Lotosu.
        var s = new Scenario();
        var lotos = s.Stock("LTS");
        var pkn = s.Stock("PKN");
        s.Add(TransactionType.Buy, new DateTime(2021, 5, 4), lotos, 200, 60);
        s.Transactions.Add(new Transaction
        {
            OwnerUserId = s.Owner, BrokerAccountId = s.Account.Id, Type = TransactionType.Conversion, Date = new DateTime(2022, 8, 1),
            SecuritiesAccountId = s.Securities(), InstrumentId = pkn.Id, RelatedInstrumentId = lotos.Id, SplitRatio = 1.075m, Quantity = 215,
            Currency = "PLN", CreatedAtUtc = DateTime.UnixEpoch.AddDays(1),
        });
        s.Add(TransactionType.Buy, new DateTime(2023, 2, 1), pkn, 35, 65);
        s.Add(TransactionType.Sell, new DateTime(2024, 3, 1), pkn, 220, 70);

        var ledger = s.Ledger();

        Assert.DoesNotContain(ledger.OpenLots, l => l.InstrumentId == lotos.Id);
        Assert.Equal(
            [(215m, 12000m, new DateTime(2021, 5, 4)), (5m, 325m, new DateTime(2023, 2, 1))],
            ledger.Realized.Select(r => (r.Quantity, r.CostPln!.Value, r.BuyDate!.Value)));
        var rest = Assert.Single(ledger.OpenLots);
        Assert.Equal((pkn.Id, 30m), (rest.InstrumentId, rest.Quantity));
        Assert.Empty(ledger.Warnings);
    }

    [Fact]
    public void Transfer_between_accounts_keeps_original_purchase_date_and_cost()
    {
        var s = new Scenario();
        var second = BrokerAccount.Create(s.Owner, "IKE", BrokerKind.Bossa, AccountWrapper.Standard, "PLN");
        s.Accounts.Add(second);
        var x = s.Stock("X");
        s.Add(TransactionType.Buy, new DateTime(2024, 1, 3), x, 10, 100);
        s.Transactions.Add(new Transaction
        {
            OwnerUserId = s.Owner, BrokerAccountId = s.Account.Id, Type = TransactionType.SecurityTransfer, Date = new DateTime(2024, 6, 1),
            SecuritiesAccountId = s.Securities(), CounterSecuritiesAccountId = s.Securities(second), CounterBrokerAccountId = second.Id,
            InstrumentId = x.Id, Quantity = 4, CreatedAtUtc = DateTime.UnixEpoch.AddDays(10),
        });
        s.Add(TransactionType.Buy, new DateTime(2024, 3, 1), x, 5, 200, account: second);
        s.Add(TransactionType.Sell, new DateTime(2024, 7, 1), x, 4, 150, account: second);

        var ledger = s.Ledger();
        var sale = Assert.Single(ledger.Realized);
        Assert.Equal(new DateTime(2024, 1, 3), sale.BuyDate); // przeniesiona partia jest najstarsza na rachunku docelowym
        Assert.Equal(400m, sale.CostPln);
        Assert.Equal(6m, ledger.QuantityOf(s.Securities(), x.Id));
        Assert.Equal(5m, ledger.QuantityOf(s.Securities(second), x.Id));
    }

    [Fact]
    public void Sell_without_history_produces_warning_and_missing_cost_line()
    {
        var s = new Scenario();
        var x = s.Stock("X");
        s.Add(TransactionType.Buy, new DateTime(2025, 1, 3), x, 2, 100);
        s.Add(TransactionType.Sell, new DateTime(2025, 2, 3), x, 5, 120);
        var ledger = s.Ledger();
        Assert.Single(ledger.Warnings);
        Assert.Contains(ledger.Realized, r => r.CostMissing && r.Quantity == 3);
        Assert.Equal(600m, ledger.Realized.Sum(r => r.RevenuePln!.Value));
    }

    [Fact]
    public void Valuation_mode_uses_rate_from_trade_date_and_tax_mode_from_day_before_settlement()
    {
        var s = new Scenario(currencies: "USD");
        var aapl = s.Stock("AAPL", "USD", "NMS", "US");
        s.Rate("USD", new DateOnly(2025, 3, 4), 4.00m)
         .Rate("USD", new DateOnly(2025, 3, 5), 4.10m)
         .Rate("USD", new DateOnly(2025, 3, 6), 4.20m);
        // Środa 2025-03-05, rozrachunek T+1 = czwartek 03-06 -> kurs podatkowy z 03-05.
        s.Add(TransactionType.Buy, new DateTime(2025, 3, 5, 15, 0, 0), aapl, 10, 100, currency: "USD");

        var valuation = Assert.Single(s.Ledger().OpenLots);
        Assert.Equal(4100m, valuation.TotalCostPln);

        var tax = Assert.Single(s.Ledger(ConversionMode.Tax).OpenLots);
        Assert.Equal(new DateOnly(2025, 3, 6), tax.CostDate);
        Assert.Equal(4.10m, tax.CostRate);
        Assert.Equal(4100m, tax.TotalCostPln);
    }

    [Fact]
    public void Delivery_without_cash_account_takes_cost_in_transaction_currency_not_instrument_currency()
    {
        // Przyjęcie z Portfolio Performance (portfel złotowy): kwota 7000 zł, cena 175 USD, kurs 4,00, bez rachunku pieniężnego.
        var s = new Scenario();
        var aapl = s.Stock("AAPL", "USD", "NMS", "US");
        s.Rate("USD", new DateOnly(2025, 3, 4), 4.00m)
         .Rate("USD", new DateOnly(2025, 6, 2), 4.00m);
        s.Transactions.Add(new Transaction
        {
            OwnerUserId = s.Owner, BrokerAccountId = s.Account.Id, Type = TransactionType.DeliveryIn, Date = new DateTime(2025, 3, 5),
            SecuritiesAccountId = s.Securities(), InstrumentId = aapl.Id, Quantity = 10, Price = 175, PriceCurrency = "USD", FxRate = 4,
            GrossAmount = 7000, Fee = 20, Currency = "PLN", CreatedAtUtc = DateTime.UnixEpoch,
        });

        var lot = Assert.Single(s.Ledger().OpenLots);
        Assert.Equal(("PLN", 7020m, 7020m, 4m), (lot.CostCurrency, lot.TotalCost, lot.TotalCostPln!.Value, lot.PriceRate!.Value));

        s.Add(TransactionType.Sell, new DateTime(2025, 6, 3), aapl, 10, 200, gross: 8000);
        var sale = Assert.Single(s.Ledger(ConversionMode.Tax).Realized);
        Assert.Equal((7020m, 8000m, 980m), (sale.CostPln!.Value, sale.RevenuePln!.Value, sale.ProfitPln!.Value));
    }

    [Fact]
    public void Dividends_and_interest_are_collected_as_income()
    {
        var s = new Scenario();
        var x = s.Stock("X");
        s.Add(TransactionType.Dividend, new DateTime(2025, 6, 1), x, gross: 100, tax: 19);
        s.Add(TransactionType.Interest, new DateTime(2025, 6, 2), gross: 10, tax: 1.9m);
        var ledger = s.Ledger();
        Assert.Equal(2, ledger.Income.Count);
        Assert.Equal(89.10m, ledger.Income.Sum(i => i.NetPln!.Value));
        Assert.Equal(89.10m, ledger.CashBalance(s.Cash()));
    }

    [Fact]
    public void Currency_exchange_moves_cash_between_accounts()
    {
        var s = new Scenario(currencies: "USD");
        s.Add(TransactionType.Deposit, new DateTime(2025, 1, 2), gross: 4000);
        s.Transactions.Add(new Transaction
        {
            OwnerUserId = s.Owner, BrokerAccountId = s.Account.Id, Type = TransactionType.CurrencyExchange, Date = new DateTime(2025, 1, 3),
            CashAccountId = s.Cash(), CounterCashAccountId = s.Cash("USD"), GrossAmount = 4000, CounterAmount = 980, Fee = 2,
            Currency = "PLN", CounterCurrency = "USD", CreatedAtUtc = DateTime.UnixEpoch.AddDays(5),
        });
        var ledger = s.Ledger();
        Assert.Equal(-2m, ledger.CashBalance(s.Cash()));
        Assert.Equal(980m, ledger.CashBalance(s.Cash("USD")));
    }

    [Fact]
    public void Conversion_with_fewer_shares_than_the_ratio_gives_does_not_leave_a_phantom_fraction()
    {
        var s = new Scenario();
        var pgnig = s.Stock("PGN");
        var orlen = s.Stock("PKN");
        s.Add(TransactionType.Deposit, new DateTime(2022, 1, 3), gross: 10_000);
        s.Add(TransactionType.Buy, new DateTime(2022, 1, 3), pgnig, 1000, 10);
        var conversion = new Transaction
        {
            OwnerUserId = s.Owner, BrokerAccountId = s.Account.Id, Type = TransactionType.Conversion, Date = new DateTime(2022, 11, 2, 12, 0, 0),
            SecuritiesAccountId = s.Securities(), InstrumentId = orlen.Id, RelatedInstrumentId = pgnig.Id, Quantity = 92, SplitRatio = 0.0925m,
            Currency = "PLN", PriceCurrency = "PLN", CreatedAtUtc = DateTime.UnixEpoch.AddDays(1),
        };
        conversion.Validate();
        s.Transactions.Add(conversion);

        var ledger = s.Ledger();

        // 92 akcje Orlenu (0,5 szt. rozliczone gotówką), nie 92,5 - koszt całej partii PGNiG w otrzymanych akcjach.
        var lot = Assert.Single(ledger.OpenLots);
        Assert.Equal((orlen.Id, 92m, 10_000m), (lot.InstrumentId, lot.Quantity, lot.RemainingCost));
        Assert.Contains(ledger.Warnings, w => w.Message.Contains("ułamek rozliczony gotówką", StringComparison.Ordinal));
        Assert.Equal(92m, ledger.ReceivedShares[conversion.Id]);
    }

    [Fact]
    public void Shares_received_in_a_conversion_follow_one_rule_with_the_ledger_tolerance()
    {
        static Transaction Conversion(decimal entered, string? externalId = null) =>
            new() { Type = TransactionType.Conversion, Quantity = entered, SplitRatio = 0.0925m, ExternalId = externalId };

        // 1000 akcji PGNiG × 0,0925 = 92,5 akcji Orlenu.
        Assert.Equal(92m, FifoEngine.ReceivedShares(Conversion(92), 1000)); // ułamek rozliczony gotówką - wpisana liczba
        Assert.Equal(92.5m, FifoEngine.ReceivedShares(Conversion(95), 1000)); // więcej niż z parytetu - parytet
        Assert.Equal(92.5m, FifoEngine.ReceivedShares(Conversion(92.4999999999m), 1000)); // różnica w granicach tolerancji księgi - parytet
        // Zamiana dodana automatycznie - zawsze z parytetu, także gdy jej liczba (stan z chwili dodania) jest mniejsza.
        Assert.Equal(92.5m, FifoEngine.ReceivedShares(Conversion(46.25m, $"{KnownCorporateActions.AutomaticConversionIdPrefix}PLPGNIG00014>PLPKN0000018:x"), 1000));
        Assert.Equal(0m, FifoEngine.ReceivedShares(Conversion(92), 0)); // bez akcji spółki przejmowanej - nic, jak w księdze
    }

    [Fact]
    public void Transfer_keeps_the_acquisition_order_of_lots_bought_at_the_same_time()
    {
        var s = new Scenario();
        var target = BrokerAccount.Create(s.Owner, "Konto B", BrokerKind.Xtb, AccountWrapper.Standard, "PLN");
        s.Accounts.Add(target);
        var pkn = s.Stock("PKN");
        s.Add(TransactionType.Deposit, new DateTime(2024, 1, 2), gross: 1000);
        s.Add(TransactionType.Deposit, new DateTime(2024, 1, 2), gross: 5000, account: target);
        s.Add(TransactionType.Buy, new DateTime(2024, 1, 3), pkn, 5, 80); // A - starsza partia na koncie źródłowym
        s.Add(TransactionType.Buy, new DateTime(2024, 3, 1), pkn, 10, 100, account: target); // B1
        s.Add(TransactionType.Buy, new DateTime(2024, 3, 1), pkn, 10, 120, account: target); // B2 - ta sama chwila co B1
        var transfer = new Transaction
        {
            OwnerUserId = s.Owner, BrokerAccountId = s.Account.Id, Type = TransactionType.SecurityTransfer, Date = new DateTime(2024, 4, 1),
            SecuritiesAccountId = s.Securities(), CounterSecuritiesAccountId = s.Securities(target), CounterBrokerAccountId = target.Id,
            InstrumentId = pkn.Id, Quantity = 5, Currency = "PLN", CreatedAtUtc = DateTime.UnixEpoch.AddDays(1),
        };
        transfer.Validate();
        s.Transactions.Add(transfer);
        s.Add(TransactionType.Sell, new DateTime(2024, 5, 2), pkn, 10, 150, account: target);

        var ledger = s.Ledger();

        // Kolejka po przeniesieniu: A, B1, B2 (nie A, B2, B1) - sprzedaż 10 szt. to 5 × 80 + 5 × 100.
        var sold = ledger.Realized.Where(r => r.InstrumentId == pkn.Id).ToList();
        Assert.Equal([(5m, 80m), (5m, 100m)], sold.Select(r => (r.Quantity, r.BuyUnitPrice)));
    }
}
