using System.Text;
using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Import.Brokers;

namespace FinTeczka.Infrastructure.Tests.Import;

/// <summary>Activity Statement CSV z Interactive Brokers - dane syntetyczne w układzie sekcji IBKR.</summary>
public class IbkrImporterTests
{
    private readonly IbkrImporter _importer = new();

    [Fact]
    public void Account_period_and_cash_accounts_come_from_the_statement()
    {
        var result = _importer.Parse(IbkrSamples.Statement, "U1234567.csv").WithDefaultRules(_importer);

        Assert.Equal("Interactive Brokers", result.Source);
        var account = Assert.Single(result.Accounts);
        Assert.Equal(("ibkr-U1234567", BrokerKind.InteractiveBrokers, "USD", "U1234567"), (account.Key, account.Broker, account.BaseCurrency, account.AccountNumber));
        Assert.Equal(["USD", "PLN"], account.CashAccounts.Select(c => c.Currency));
        Assert.Equal("ibkr-U1234567-cash-USD", Assert.Single(account.SecuritiesAccounts).ReferenceCashKey);
        Assert.Equal((new DateOnly(2025, 1, 1), new DateOnly(2025, 3, 31)), (result.PeriodFrom, result.PeriodTo));
        Assert.Equal(result.Transactions.Count, result.Transactions.Select(t => t.ExternalId).Distinct().Count());
    }

    [Fact]
    public void Trades_forex_and_income_are_mapped()
    {
        var result = _importer.Parse(IbkrSamples.Statement, "U1234567.csv").WithDefaultRules(_importer);
        var regular = result.Transactions.Where(t => !t.IsOpeningBalance).ToList();

        var buy = regular.Single(t => t.Type == TransactionType.Buy && t.InstrumentKey == "AAPL");
        Assert.Equal(("AAPL", 2m, 180m, 360m, 1m), (buy.InstrumentKey, buy.Quantity, buy.Price, buy.GrossAmount, buy.Fee));
        Assert.Equal(new DateTime(2025, 2, 3, 10, 15, 0), buy.Date);
        Assert.Equal(("ibkr-U1234567-cash-USD", "ibkr-U1234567-sec", "USD"), (buy.CashKey, buy.SecuritiesKey, buy.PriceCurrency));
        Assert.StartsWith("ibkr:U1234567:t:", buy.ExternalId);
        var sell = regular.Single(t => t.Type == TransactionType.Sell);
        Assert.Equal(("MSFT", 1m, 400m, 1.05m), (sell.InstrumentKey, sell.Quantity, sell.GrossAmount, sell.Fee));
        Assert.Equal("Częściowe wykonanie zlecenia", sell.Note);

        // AutoFX: kupno 25 USD za PLN - tuż przed zakupem, który finansuje (w raporcie sekundę po nim).
        var fx = regular.Single(t => t.Type == TransactionType.CurrencyExchange);
        Assert.Equal(new DateTime(2025, 2, 3, 10, 14, 59), fx.Date);
        // Kwoty wymiany jak w raporcie - z ułamkami grosza, z których IB liczy saldo.
        Assert.Equal(("ibkr-U1234567-cash-PLN", 100.3075m, "PLN", "ibkr-U1234567-cash-USD", 25m, "USD"),
            (fx.CashKey, fx.GrossAmount, fx.Currency, fx.CounterCashKey, fx.CounterAmount, fx.CounterCurrency));
        Assert.Equal("AutoFX", fx.Note);
        // Opcja: kontrakt w akcjach (× 100), kurs za akcję, otwarcie z kodu „O”; walor z warunkami i symbolem notowań OCC (Yahoo).
        var option = regular.Single(t => t.InstrumentKey == "AAPL 21MAR25 200 C");
        Assert.Equal((TransactionType.Buy, 100m, 1.5m, 150m, 0.7m, PositionEffect.Open), (option.Type, option.Quantity, option.Price, option.GrossAmount, option.Fee, option.PositionEffect));
        var contract = result.Instruments.Single(i => i.Key == option.InstrumentKey);
        Assert.Equal((Domain.Instruments.InstrumentType.Option, "AAPL250321C00200000"), (contract.Type, contract.QuoteSymbol));
        Assert.Equal(new Domain.Instruments.OptionContract("AAPL", Domain.Instruments.OptionRight.Call, 200m, new DateOnly(2025, 3, 21)), contract.Option);
        Assert.Contains(result.Warnings, w => w.Contains("Opcje: odczyt raportów IB z opcjami jest w próbach", StringComparison.Ordinal));

        // Dywidenda z podatkiem u źródła; korekta zerująca dywidendę MSFT → ostrzeżenie zamiast operacji.
        var dividend = Assert.Single(regular, t => t.Type == TransactionType.Dividend);
        Assert.Equal(("AAPL", 2.5m, 0.38m, new DateTime(2025, 2, 14, 12, 0, 0)), (dividend.InstrumentKey, dividend.GrossAmount, dividend.Tax, dividend.Date));
        // Składowe z wierszy dywidendy i podatku - nowszy wyciąg z korektami zastąpi tę operację; identyfikator z wcześniejszych wersji importera.
        Assert.Equal([(2.5m, false), (-0.38m, true)], dividend.Parts!.Select(p => (p.Amount, p.IsCost)));
        Assert.Equal(dividend.ExternalId, ImportedTransaction.CombineIds(dividend.Parts!.Select(p => p.ExternalId)));
        Assert.Single(dividend.LegacyIds!, id => id.StartsWith("ibkr:U1234567:d:", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("MSFT", StringComparison.Ordinal) && w.Contains("pominięto", StringComparison.Ordinal));
        // Zwrot podatku bez dywidendy do pary - ze spółką z opisu, żeby PIT-38 dopasował go do jej wypłaty albo ostrzegł.
        var refund = Assert.Single(regular, t => t.Type == TransactionType.TaxRefund);
        Assert.Equal(("KO", 0.15m), (refund.InstrumentKey, refund.GrossAmount));
        Assert.Equal("US1912161007", result.Instruments.Single(i => i.Key == "KO").Isin);

        Assert.Equal([(TransactionType.Deposit, 1000m, "USD"), (TransactionType.Withdrawal, 50m, "PLN")],
            regular.Where(t => t.Type is TransactionType.Deposit or TransactionType.Withdrawal).Select(t => (t.Type, t.GrossAmount, t.Currency)));
        Assert.Equal(1.5m, regular.Single(t => t.Type == TransactionType.Fee).GrossAmount);
        Assert.Equal(0.42m, regular.Single(t => t.Type == TransactionType.Interest).GrossAmount);

        var split = regular.Single(t => t.Type == TransactionType.Split);
        Assert.Equal(("NVDA", 10m, new DateTime(2025, 3, 7, 20, 25, 0)), (split.InstrumentKey, split.SplitRatio, split.Date));
        // Raport nie podaje kosztu nowych akcji - cały koszt zostaje w spółce macierzystej.
        var spinoff = regular.Single(t => t.InstrumentKey == "ABC");
        Assert.Equal((TransactionType.SpinOff, 2m, 0m, 0m, "XYZ", 0.2m), (spinoff.Type, spinoff.Quantity, spinoff.GrossAmount, spinoff.Price, spinoff.RelatedInstrumentKey, spinoff.SplitRatio));
        Assert.Contains(result.Warnings, w => w.Contains("Spin-off XYZ → ABC: 2 szt. z kosztem 0", StringComparison.Ordinal));
    }

    [Fact]
    public void One_day_statement_dates_the_opening_balance_on_that_day_not_on_the_import_day()
    {
        var oneDay = IbkrSamples.Statement.Replace("\"January 1, 2025 - March 31, 2025\"", "\"February 3, 2025\"", StringComparison.Ordinal);
        Assert.Contains("February 3, 2025", oneDay, StringComparison.Ordinal);

        var result = _importer.Parse(oneDay, "U1234567.csv").WithDefaultRules(_importer);

        Assert.Equal((new DateOnly(2025, 2, 3), new DateOnly(2025, 2, 3)), (result.PeriodFrom, result.PeriodTo));
        Assert.All(result.Transactions.Where(t => t.IsOpeningBalance), t => Assert.Equal(new DateTime(2025, 2, 3), t.Date));

        // Okres nierozpoznany - stan początkowy przed najwcześniejszą operacją z pliku, z ostrzeżeniem.
        var unknown = _importer.Parse(IbkrSamples.Statement.Replace("\"January 1, 2025 - March 31, 2025\"", "\"?\"", StringComparison.Ordinal), "U1234567.csv");
        var earliest = unknown.Transactions.Where(t => !t.IsOpeningBalance).Min(t => t.Date).Date;
        Assert.All(unknown.Transactions.Where(t => t.IsOpeningBalance), t => Assert.Equal(earliest, t.Date));
        Assert.Contains(unknown.Warnings, w => w.Contains("Nie rozpoznano okresu", StringComparison.Ordinal));
    }

    [Fact]
    public void Cancellation_of_a_trade_from_an_earlier_statement_keeps_the_commission_refund()
    {
        // Luty: samo anulowanie „Ca” sprzedaży ze stycznia (+1 szt., Proceeds -250, Comm/Fee +0,35).
        const string aaplSubtotal = "Trades,SubTotal,,Stocks,USD,AAPL,,2,,,-360,-1,361,0,2,";
        var statement = IbkrSamples.Statement.Replace(aaplSubtotal, aaplSubtotal + """

            Trades,Data,Order,Stocks,USD,TSLA,"2025-02-05, 10:00:00",1,250,250,-250,0.35,250,0,0,Ca
            """, StringComparison.Ordinal);

        var result = _importer.Parse(statement, "U1234567.csv").WithDefaultRules(_importer);

        var cancel = Assert.Single(result.Transactions, t => t.InstrumentKey == "TSLA" && t.Type == TransactionType.Buy);
        Assert.Equal(0m, cancel.Fee);
        var refund = Assert.Single(result.Transactions, t => t.Type == TransactionType.FeeRefund);
        Assert.Equal(("TSLA", 0.35m, "USD"), (refund.InstrumentKey, refund.GrossAmount, refund.Currency)); // zwrot nie przepada
    }

    [Fact]
    public void Same_symbol_in_two_currencies_gives_two_instruments_instead_of_failing()
    {
        // IWDA kupione na Euronext Amsterdam (EUR) i na LSE (USD) - dwa wiersze Open Positions z tym samym symbolem.
        const string msft = "Open Positions,Data,Summary,Stocks,USD,MSFT,5,1,300,1500,400,2000,500,";
        const string aaplSubtotal = "Trades,SubTotal,,Stocks,USD,AAPL,,2,,,-360,-1,361,0,2,";
        var statement = IbkrSamples.Statement
            .Replace(msft, msft + """

                Open Positions,Data,Summary,Stocks,EUR,IWDA,10,1,90,900,95,950,50,
                Open Positions,Data,Summary,Stocks,USD,IWDA,5,1,100,500,105,525,25,
                """, StringComparison.Ordinal)
            .Replace(aaplSubtotal, aaplSubtotal + """

                Trades,Data,Order,Stocks,EUR,IWDA,"2025-02-05, 10:00:00",10,90,95,-900,0,900,0,0,O
                Trades,Data,Order,Stocks,USD,IWDA,"2025-02-06, 10:00:00",5,100,105,-500,0,500,0,0,O
                """, StringComparison.Ordinal);
        Assert.Contains("EUR,IWDA", statement, StringComparison.Ordinal);

        var result = _importer.Parse(statement, "U1234567.csv").WithDefaultRules(_importer);

        var iwda = result.Instruments.Where(i => i.Symbol == "IWDA").OrderBy(i => i.Currency).ToList();
        Assert.Equal([("IWDA", "EUR"), ("IWDA:USD", "USD")], iwda.Select(i => (i.Key, i.Currency)));
        var buys = result.Transactions.Where(t => t.Type == TransactionType.Buy && t.InstrumentKey!.StartsWith("IWDA", StringComparison.Ordinal)).ToList();
        Assert.Equal([("IWDA", "EUR", 10m), ("IWDA:USD", "USD", 5m)], buys.Select(t => (t.InstrumentKey!, t.Currency, t.Quantity)));
        Assert.DoesNotContain(result.Transactions, t => t.IsOpeningBalance && t.InstrumentKey?.StartsWith("IWDA", StringComparison.Ordinal) == true); // wszystko kupione w okresie
    }

    [Fact]
    public void Withholding_tax_of_a_skipped_dividend_or_an_excess_refund_becomes_separate_operations()
    {
        const string aaplTax = "Withholding Tax,Data,USD,2025-02-14,AAPL(US0378331005) Cash Dividend USD 0.25 per Share - US Tax,-0.38,";
        var statement = IbkrSamples.Statement.Replace(aaplTax, aaplTax + """

            Withholding Tax,Data,USD,2025-02-14,AAPL(US0378331005) Cash Dividend USD 0.25 per Share - US Tax,0.50,
            Withholding Tax,Data,USD,2025-03-13,MSFT(US5949181045) Cash Dividend USD 0.83 per Share - US Tax,0.75,
            Withholding Tax,Data,USD,2025-03-13,MSFT(US5949181045) Cash Dividend USD 0.83 per Share - US Tax,-0.60,
            """, StringComparison.Ordinal);

        var result = _importer.Parse(statement, "U1234567.csv").WithDefaultRules(_importer);
        var regular = result.Transactions.Where(t => !t.IsOpeningBalance).ToList();

        // AAPL: zwrot 0,50 większy niż pobrane 0,38 - dywidenda bez podatku, oba wiersze osobno (nic nie przepada).
        var dividend = Assert.Single(regular, t => t.Type == TransactionType.Dividend);
        Assert.Equal((2.5m, 0m), (dividend.GrossAmount, dividend.Tax));
        Assert.Equal([(TransactionType.Tax, 0.38m), (TransactionType.TaxRefund, 0.50m)],
            regular.Where(t => t.InstrumentKey == "AAPL" && t.Type is TransactionType.Tax or TransactionType.TaxRefund).Select(t => (t.Type, t.GrossAmount)));
        // MSFT: dywidenda wyzerowana korektą - podatki z tego dnia zapisane jako operacje, ostrzeżenie o tym mówi.
        Assert.Equal([(TransactionType.TaxRefund, 0.75m), (TransactionType.Tax, 0.60m)],
            regular.Where(t => t.InstrumentKey == "MSFT" && t.Type is TransactionType.Tax or TransactionType.TaxRefund).Select(t => (t.Type, t.GrossAmount)));
        Assert.Contains(result.Warnings, w => w.Contains("MSFT", StringComparison.Ordinal) && w.Contains("osobne operacje", StringComparison.Ordinal));
    }

    [Fact]
    public void Instruments_use_listing_exchange_and_isin()
    {
        var result = _importer.Parse(IbkrSamples.Statement, "U1234567.csv").WithDefaultRules(_importer);
        var instruments = result.Instruments.ToDictionary(i => i.Key);

        var aapl = instruments["AAPL"];
        Assert.Equal(("APPLE INC", "US0378331005", "AAPL", "NASDAQ", "USD", "US"), (aapl.Name, aapl.Isin, aapl.QuoteSymbol, aapl.Exchange, aapl.Currency, aapl.Country));
        var nvda = instruments["NVDA"]; // tylko z opisu splitu
        Assert.Equal(("US67066G1040", "NVDA"), (nvda.Isin, nvda.QuoteSymbol));
        Assert.DoesNotContain("VUAA", instruments.Keys); // instrument bez operacji nie jest importowany
    }

    [Fact]
    public void Opening_balances_are_derived_from_starting_cash_and_end_positions_minus_trades()
    {
        var result = _importer.Parse(IbkrSamples.Statement, "U1234567.csv").WithDefaultRules(_importer);
        var opening = result.Transactions.Where(t => t.IsOpeningBalance).ToList();

        Assert.Equal(4, result.OpeningBalanceCount);
        Assert.All(opening, t => Assert.Equal(new DateTime(2025, 1, 1), t.Date));
        var cash = opening.Where(t => t.Type == TransactionType.Deposit).OrderBy(t => t.Currency).ToList();
        Assert.Equal([("PLN", 100.004m), ("USD", 500.4567m)], cash.Select(t => (t.Currency, t.GrossAmount))); // saldo początkowe z ułamkami grosza, jak w IB

        var aapl = opening.Single(t => t.InstrumentKey == "AAPL");
        Assert.Equal((TransactionType.DeliveryIn, 10m, 1639m), (aapl.Type, aapl.Quantity, aapl.GrossAmount)); // 12 - 2 szt., 2000 - 361
        var msft = opening.Single(t => t.InstrumentKey == "MSFT");
        Assert.Equal((6m, 1800m, 300m), (msft.Quantity, msft.GrossAmount, msft.Price)); // 5 + 1 szt., 1500 + 300
        Assert.Equal("ibkr:U1234567:open-pos:MSFT:20250101", msft.ExternalId);
        Assert.Contains(result.Warnings, w => w.Contains("stan początkowy", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Opening_position_before_a_split_in_the_period_has_the_pre_split_quantity_and_the_cost_from_ib(bool withMarkToMarket)
    {
        var result = _importer.Parse(IbkrSamples.SplitDuringPeriod(withMarkToMarket), "U1112223.csv").WithDefaultRules(_importer);

        var opening = Assert.Single(result.Transactions, t => t.IsOpeningBalance && t.InstrumentKey == "NVDA");
        // 100 szt. z kosztem z IB (5000 USD), a nie 100 × kurs z 1.01 ani 1000 szt. pomnożone splitem drugi raz.
        Assert.Equal((100m, 5000m), (opening.Quantity, opening.GrossAmount));
        Assert.Equal(10m, result.Transactions.Single(t => t.Type == TransactionType.Split).SplitRatio);
    }

    [Fact]
    public void Opening_cost_of_a_spinoff_parent_includes_the_part_moved_to_the_new_shares()
    {
        var result = _importer.Parse(IbkrSamples.SpinoffWithKnownChildCost, "U1112224.csv").WithDefaultRules(_importer);

        var parent = Assert.Single(result.Transactions, t => t.IsOpeningBalance && t.InstrumentKey == "PRNT");
        Assert.Equal((20m, 2000m), (parent.Quantity, parent.GrossAmount)); // 1600 po spin-offie + 400 przeniesione na CHLD
        var spinoff = result.Transactions.Single(t => t.Type == TransactionType.SpinOff);
        Assert.Equal(("CHLD", 5m, 400m), (spinoff.InstrumentKey, spinoff.Quantity, spinoff.GrossAmount)); // silnik przeniesie 400 → PRNT 1600 jak w IB
    }

    [Fact]
    public async Task Several_statements_are_merged_and_duplicates_collapse()
    {
        var bytes = Encoding.UTF8.GetBytes(IbkrSamples.Statement);
        var result = (await ((ITransactionImporter)_importer).ParseFilesAsync([new("a.csv", bytes), new("b.csv", bytes)])).WithDefaultRules(_importer);

        Assert.Single(result.Accounts);
        var single = _importer.Parse(IbkrSamples.Statement, "a.csv").WithDefaultRules(_importer);
        Assert.Equal(single.Transactions.Select(t => t.ExternalId), result.Transactions.Select(t => t.ExternalId));
        Assert.Equal(single.Instruments.Count, result.Instruments.Count);
    }

    [Fact]
    public void Account_moved_to_another_one_ends_with_no_positions_and_no_cash()
    {
        var result = _importer.Parse(IbkrSamples.TransferredAccount, "U7654321.csv").WithDefaultRules(_importer);
        var txs = result.Transactions;

        // Stan początkowy z Mark-to-Market Performance Summary (brak Open Positions) - koszt wg kursu z początku okresu.
        var opening = txs.Where(t => t.IsOpeningBalance && t.Type == TransactionType.DeliveryIn).OrderBy(t => t.InstrumentKey).ToList();
        Assert.Equal([("AAA", 10m, 500m), ("PRNT", 22m, 2200m)], opening.Select(t => (t.InstrumentKey!, t.Quantity, t.GrossAmount)));
        Assert.All(opening, t => Assert.Contains("kursu z początku okresu", t.Note, StringComparison.Ordinal));

        // Spin-off: wydzielenie z kosztem nowej akcji z pierwszej partii (sprzedaż ułamka: Basis 16 / 0,5 szt.) i proporcją 1 za 4 -
        // udział kosztu spółki macierzystej wylicza silnik FIFO.
        var spinoff = txs.Single(t => t.Type == TransactionType.SpinOff);
        Assert.Equal(("CHLD", "PRNT", 5.5m, 32m, 0.25m, 0m, new DateTime(2024, 4, 1, 20, 25, 0)),
            (spinoff.InstrumentKey, spinoff.RelatedInstrumentKey, spinoff.Quantity, spinoff.Price, spinoff.SplitRatio, spinoff.GrossAmount, spinoff.Date));
        Assert.Equal("US0000000004", result.Instruments.Single(i => i.Key == "CHLD").Isin);

        // Para anulowana (O + Ca) pominięta, zostaje sprzedaż ułamka przez IB.
        var chldSale = Assert.Single(txs, t => t.InstrumentKey == "CHLD" && t.Type is TransactionType.Sell or TransactionType.Buy);
        Assert.Equal((TransactionType.Sell, 0.5m, 28m, "Sprzedaż ułamka akcji przez IB"), (chldSale.Type, chldSale.Quantity, chldSale.Price, chldSale.Note));

        // Przeniesienie na inne konto: wydanie papierów po wartości z dnia przeniesienia, po transakcjach dnia.
        var outgoing = txs.Where(t => t.Type == TransactionType.DeliveryOut).OrderBy(t => t.InstrumentKey).ToList();
        Assert.Equal([("AAA", 12m, 60m), ("CHLD", 5m, 30m), ("PRNT", 22m, 120m)], outgoing.Select(t => (t.InstrumentKey!, t.Quantity, t.Price)));
        Assert.All(outgoing, t => Assert.Equal(new DateTime(2024, 10, 17, 23, 59, 0), t.Date));
        Assert.Contains("na konto U9999999", outgoing[0].Note, StringComparison.Ordinal);

        // Na koniec okresu - jak w raporcie - nic: ani papierów, ani gotówki.
        var positions = txs.Where(t => t.InstrumentKey is not null).GroupBy(t => t.InstrumentKey)
            .ToDictionary(g => g.Key!, g => g.Sum(t => t.Type switch
            {
                TransactionType.Buy or TransactionType.DeliveryIn or TransactionType.SpinOff => t.Quantity,
                TransactionType.Sell or TransactionType.DeliveryOut => -t.Quantity,
                _ => 0m,
            }));
        Assert.All(positions, p => Assert.Equal(0m, p.Value));
        var cash = txs.Sum(t => t.Type switch
        {
            TransactionType.Deposit => t.GrossAmount,
            TransactionType.Withdrawal => -t.GrossAmount,
            TransactionType.Buy => -(t.GrossAmount + t.Fee),
            TransactionType.Sell => t.GrossAmount - t.Fee,
            _ => 0m,
        });
        Assert.Equal(0m, cash);
        Assert.Equal([100m], txs.Where(t => t.Type == TransactionType.Deposit && !t.IsOpeningBalance).Select(t => t.GrossAmount));
    }

    [Fact]
    public async Task Transfer_between_two_imported_accounts_becomes_one_operation_keeping_cost()
    {
        var files = new ImportFile[]
        {
            new("U7654321.csv", Encoding.UTF8.GetBytes(IbkrSamples.TransferredAccount)),
            new("U9999999.csv", Encoding.UTF8.GetBytes(IbkrSamples.ReceivingAccount)),
        };

        var result = (await ((ITransactionImporter)_importer).ParseFilesAsync(files)).WithDefaultRules(_importer);

        Assert.Equal(["ibkr-U7654321", "ibkr-U9999999"], result.Accounts.Select(a => a.Key).Order());
        var moved = result.Transactions.Where(t => t.Type == TransactionType.SecurityTransfer).OrderBy(t => t.InstrumentKey).ToList();
        Assert.Equal([("AAA", 12m), ("CHLD", 5m), ("PRNT", 22m)], moved.Select(t => (t.InstrumentKey!, t.Quantity)));
        Assert.All(moved, t => Assert.Equal(("ibkr-U7654321-sec", "ibkr-U9999999-sec"), (t.SecuritiesKey, t.CounterSecuritiesKey)));
        Assert.All(moved, t => Assert.Contains("||", t.ExternalId, StringComparison.Ordinal));
        var cash = Assert.Single(result.Transactions, t => t.Type == TransactionType.CashTransfer);
        Assert.Equal(("ibkr-U7654321-cash-USD", "ibkr-U9999999-cash-USD", 13.65m, 13.65m), (cash.CashKey, cash.CounterCashKey, cash.GrossAmount, cash.CounterAmount));

        // Bez osobnych wydań/przyjęć i wpłaty/wypłaty „Internal” - i bez ostrzeżenia o koszcie z dnia przeniesienia.
        Assert.DoesNotContain(result.Transactions, t => t.Type is TransactionType.DeliveryOut || t.Type == TransactionType.DeliveryIn && t.Note?.Contains("Przeniesienie", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(result.Transactions, t => t.Type is TransactionType.Deposit or TransactionType.Withdrawal && t.Note?.StartsWith("Internal", StringComparison.Ordinal) == true);
        Assert.Contains(result.Warnings, w => w.Contains("U7654321 → U9999999: 3 pozycji papierów", StringComparison.Ordinal));
        Assert.All(moved, t => Assert.Equal("Przeniesienie papierów z konta U7654321 na U9999999 (partie z kosztem i datami nabycia)", t.Note));
    }

    [Fact]
    public async Task Joined_transfer_is_placed_before_same_day_sales_on_the_receiving_account()
    {
        // Konto przyjmujące sprzedaje 12 AAA o 10:05 w dniu przeniesienia - przeniesienie musi być wcześniej (inaczej sprzedaż bez kosztu).
        var receiving = IbkrSamples.ReceivingAccount
            .Replace("Open Positions,Data,Summary,Stocks,USD,AAA,12,1,50.2,602.4,61,732,129.6,\n", string.Empty, StringComparison.Ordinal)
            .Replace("Transfers,Header,", """
                Trades,Header,DataDiscriminator,Asset Category,Currency,Symbol,Date/Time,Quantity,T. Price,C. Price,Proceeds,Comm/Fee,Basis,Realized P/L,MTM P/L,Code
                Trades,Data,Order,Stocks,USD,AAA,"2024-10-17, 10:05:00",-12,61,61,732,-1,-602.4,128.6,0,C
                Transfers,Header,
                """, StringComparison.Ordinal);
        var files = new ImportFile[]
        {
            new("U7654321.csv", Encoding.UTF8.GetBytes(IbkrSamples.TransferredAccount)),
            new("U9999999.csv", Encoding.UTF8.GetBytes(receiving)),
        };

        var result = (await ((ITransactionImporter)_importer).ParseFilesAsync(files)).WithDefaultRules(_importer);

        var aaa = Assert.Single(result.Transactions, t => t.Type == TransactionType.SecurityTransfer && t.InstrumentKey == "AAA");
        var sale = Assert.Single(result.Transactions, t => t.Type == TransactionType.Sell && t.InstrumentKey == "AAA");
        Assert.Equal(new DateTime(2024, 10, 17), aaa.Date); // początek dnia - konto źródłowe nie ma tego dnia operacji na AAA
        Assert.True(aaa.Date < sale.Date);
        // Pozostałe walory bez operacji tego dnia - też początek dnia.
        Assert.All(result.Transactions.Where(t => t.Type == TransactionType.SecurityTransfer), t => Assert.Equal(TimeSpan.Zero, t.Date.TimeOfDay));
    }

    [Fact]
    public void Single_statement_of_receiving_account_keeps_transfer_value_with_id_shared_with_the_other_side()
    {
        var result = _importer.Parse(IbkrSamples.ReceivingAccount, "U9999999.csv").WithDefaultRules(_importer);

        var incoming = result.Transactions.Where(t => t.Type == TransactionType.DeliveryIn && !t.IsOpeningBalance).OrderBy(t => t.InstrumentKey).ToList();
        Assert.Equal([("AAA", 12m, 60m), ("CHLD", 5m, 30m), ("PRNT", 22m, 120m)], incoming.Select(t => (t.InstrumentKey!, t.Quantity, t.Price)));
        Assert.All(incoming, t => Assert.Equal(new DateTime(2024, 10, 17), t.Date));
        Assert.Equal("ibkr:U9999999:xfer:sec:AAA:20241017:12", incoming[0].ExternalId); // ten sam klucz co wydanie na koncie U7654321
        Assert.Equal("ibkr:U9999999:xfer:cash:USD:20241018:13.65", result.Transactions.Single(t => t.Type == TransactionType.Deposit).ExternalId);
        // Pozycje z Open Positions wynikają z przeniesienia - bez stanu początkowego.
        Assert.DoesNotContain(result.Transactions, t => t.IsOpeningBalance && t.Type == TransactionType.DeliveryIn);
    }

    [Fact]
    public void Us_number_format_forex_commission_and_ib_stock_grants_are_read()
    {
        var result = _importer.Parse(IbkrSamples.FirstYear, "U5550001.csv").WithDefaultRules(_importer);
        var txs = result.Transactions;

        // „1,026” to 1026 USD, a nie 1,026 (przecinek oddziela tysiące).
        var fx = txs.Single(t => t.Type == TransactionType.CurrencyExchange);
        Assert.Equal((4206.6m, "PLN", 1026m, "USD"), (fx.GrossAmount, fx.Currency, fx.CounterAmount!.Value, fx.CounterCurrency));
        Assert.Equal([1000m, 4206.6m], txs.Where(t => t.Type == TransactionType.Deposit).Select(t => t.GrossAmount).Order());
        var fee = txs.Single(t => t.Type == TransactionType.Fee);
        Assert.Equal((0.02m, "USD", "Prowizja za wymianę USD.PLN"), (fee.GrossAmount, fee.Currency, fee.Note));

        // Przyznanie akcji IBKR - jedna partia; „Vesting” akcji z poprzedniego roku pominięty.
        var grant = Assert.Single(txs, t => t.InstrumentKey == "IBKR");
        Assert.Equal((TransactionType.DeliveryIn, 0.25m, 80m, 20m, new DateTime(2023, 5, 2, 12, 0, 0)), (grant.Type, grant.Quantity, grant.Price, grant.GrossAmount, grant.Date));
        Assert.DoesNotContain(txs, t => t.IsOpeningBalance && t.Type == TransactionType.DeliveryIn); // pozycje z końca roku wynikają z operacji
    }

    [Fact]
    public async Task Missing_statement_between_two_years_is_reconciled_to_the_later_report_with_warning()
    {
        var files = new ImportFile[]
        {
            new("2025.csv", Encoding.UTF8.GetBytes(IbkrSamples.ThirdYear)),
            new("2023.csv", Encoding.UTF8.GetBytes(IbkrSamples.FirstYear)),
        };

        var result = (await ((ITransactionImporter)_importer).ParseFilesAsync(files)).WithDefaultRules(_importer);

        var adjustments = result.Transactions.Where(t => t.IsOpeningBalance).ToList();
        // Gotówka: 1000 + 1026 - 0,02 - 500 = 1525,98 USD z operacji wobec 200 w raporcie; AAA: 5 z operacji wobec 8.
        var cash = Assert.Single(adjustments, t => t.CashKey is not null && t.Type is TransactionType.Deposit or TransactionType.Withdrawal);
        Assert.Equal((TransactionType.Withdrawal, 1325.98m, new DateTime(2025, 1, 1)), (cash.Type, cash.GrossAmount, cash.Date));
        var aaa = Assert.Single(adjustments, t => t.InstrumentKey == "AAA");
        Assert.Equal((TransactionType.DeliveryIn, 3m, 107.5m), (aaa.Type, aaa.Quantity, aaa.Price));
        Assert.DoesNotContain(adjustments, t => t.InstrumentKey == "IBKR"); // 0,25 szt. z przyznania się zgadza
        // Koszt przyznanych akcji wg nabycia praw z późniejszego wyciągu (jak w IB): 22,50 zamiast 20 z dnia przyznania.
        var grant = result.Transactions.Single(t => t.InstrumentKey == "IBKR");
        Assert.Equal((22.5m, 90m, new DateTime(2023, 5, 2, 12, 0, 0)), (grant.GrossAmount, grant.Price, grant.Date));
        Assert.Contains("nabycia praw 02.05.2024", grant.Note, StringComparison.Ordinal);
        Assert.All(adjustments, t => Assert.Contains("brak wyciągu za 01.01.2024–31.12.2024", t.Note, StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("U5550001: brak wyciągu za okres 01.01.2024–31.12.2024", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Consecutive_statements_add_opening_balance_only_from_the_earliest()
    {
        var first = Encoding.UTF8.GetBytes(IbkrSamples.Statement);
        var second = Encoding.UTF8.GetBytes(IbkrSamples.Statement.Replace("January 1, 2025 - March 31, 2025", "April 1, 2025 - June 30, 2025", StringComparison.Ordinal));

        // Kolejność plików bez znaczenia - liczy się okres raportu.
        var result = (await ((ITransactionImporter)_importer).ParseFilesAsync([new("q2.csv", second), new("q1.csv", first)])).WithDefaultRules(_importer);

        var opening = result.Transactions.Where(t => t.IsOpeningBalance).ToList();
        Assert.Equal(4, opening.Count);
        Assert.All(opening, t => Assert.Equal(new DateTime(2025, 1, 1), t.Date));
    }

    [Fact]
    public void Other_csv_files_are_rejected()
    {
        Assert.Throws<DomainException>(() => _importer.Parse("Data;Opis;Kwota\n2025-01-01;x;1", "inny.csv"));
    }
}
