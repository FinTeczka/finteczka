using System.Text;
using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Import.Brokers;

namespace FinTeczka.Infrastructure.Tests.Import;

/// <summary>Raport Flex Query (XML) z Interactive Brokers - dane zmyślone; wynik ma być taki sam jak z raportu CSV tych samych operacji.</summary>
public class IbkrFlexImporterTests
{
    private readonly IbkrFlexImporter _flex = new();
    private readonly IbkrImporter _csv = new();

    private ImportParseResult Parse(string xml, string fileName = "flex.xml")
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        return _flex.Parse(stream, fileName).WithDefaultRules(_flex);
    }

    private ImportParseResult ParseStatement(string sections) => Parse(IbkrFlexSamples.Report(IbkrFlexSamples.StatementOf(sections)));

    [Fact]
    public void Flex_report_gives_the_same_operations_as_the_csv_statement()
    {
        var flex = Parse(IbkrFlexSamples.Statement);
        var csv = _csv.Parse(IbkrSamples.Statement, "U1234567.csv").WithDefaultRules(_csv);

        Assert.Equal("Interactive Brokers", flex.Source);
        var account = Assert.Single(flex.Accounts);
        Assert.Equal(("ibkr-U1234567", BrokerKind.InteractiveBrokers, "USD", "U1234567"), (account.Key, account.Broker, account.BaseCurrency, account.AccountNumber));
        Assert.Equal(csv.Accounts.Single().CashAccounts, account.CashAccounts);
        Assert.Equal((new DateOnly(2025, 1, 1), new DateOnly(2025, 3, 31)), (flex.PeriodFrom, flex.PeriodTo));

        // Te same operacje: rodzaj, czas, walor, liczba, kwoty, prowizja i podatek - różnią się tylko opisami operacji gotówkowych.
        static IEnumerable<string> Shape(ImportParseResult r) => r.Transactions
            .Select(t => $"{t.Type}|{t.Date:s}|{t.InstrumentKey}|{t.RelatedInstrumentKey}|{t.Quantity}|{t.Price}|{t.GrossAmount}|{t.Fee}|{t.Tax}|{t.Currency}|"
                         + $"{t.CounterAmount}|{t.CounterCurrency}|{t.SplitRatio}|{t.CashKey}|{t.SecuritiesKey}|{t.IsOpeningBalance}")
            .Order(StringComparer.Ordinal);
        Assert.Equal(Shape(csv), Shape(flex));

        // Transakcje, wymiany walut, operacje na papierach i stan początkowy mają identyfikatory wspólne z raportem CSV - ponowny import ich nie dubluje.
        static IEnumerable<string?> Ids(ImportParseResult r) => r.Transactions
            .Where(t => t.Type is TransactionType.Buy or TransactionType.Sell or TransactionType.CurrencyExchange or TransactionType.Split or TransactionType.SpinOff || t.IsOpeningBalance)
            .Select(t => t.ExternalId).Order(StringComparer.Ordinal);
        Assert.Equal(Ids(csv), Ids(flex));
        Assert.Equal(10, Ids(flex).Count()); // kupno, sprzedaż, kupno opcji, wymiana, split, wydzielenie i cztery pozycje stanu początkowego

        // Walory z opisem jak w CSV (ISIN, giełda, rodzaj), a operacje gotówkowe z tymi samymi etykietami sekcji dla reguł.
        // KO jest tylko w operacji gotówkowej: plik Flex podaje przy niej giełdę, raport CSV nie.
        Assert.Equal(csv.Instruments.OrderBy(i => i.Key).Select(i => i.Key == "KO" ? i with { Exchange = "NYSE" } : i), flex.Instruments.OrderBy(i => i.Key));
        Assert.Equal(["Deposits & Withdrawals", "Fees", "Interest"], flex.Transactions.Where(t => t.SourceLabel is not null).Select(t => t.SourceLabel!.Split(':')[0]).Distinct().Order());
        Assert.Contains(flex.Warnings, w => w.Contains("Opcje: odczyt raportów IB z opcjami jest w próbach", StringComparison.Ordinal));
        Assert.True(flex.MatchExistingByContent);
        Assert.True(csv.MatchExistingByContent);
    }

    [Fact]
    public void Importer_shares_rules_with_the_csv_statement_and_reads_xml_files()
    {
        ITransactionImporter flex = _flex;

        Assert.Equal(("ibkr-flex", "ibkr", BrokerKind.InteractiveBrokers), (flex.Key, flex.RulesKey, flex.Broker));
        Assert.Equal([".xml"], flex.FileExtensions);
        Assert.True(flex.SupportsMultipleFiles);
        Assert.Equal(((ITransactionImporter)_csv).DefaultRules.Select(r => (r.Pattern, r.Action)), flex.DefaultRules.Select(r => (r.Pattern, r.Action)));
        Assert.Equal("ibkr", ((ITransactionImporter)_csv).RulesKey);
    }

    [Fact]
    public void Executions_of_one_order_are_joined_like_an_order_row_of_the_statement()
    {
        // Zlecenie 501 wykonane w dwóch częściach po tej samej cenie, 502 - po różnych cenach, 503 - następnego dnia druga część.
        var result = ParseStatement($"""
            <Trades>
            {IbkrFlexSamples.Execution("501", "20250203;101500", "7", "180", "-1260", "-0.6", notes: "P")}
            {IbkrFlexSamples.Execution("501", "20250203;101502", "5", "180", "-900", "-0.4", notes: "P")}
            {IbkrFlexSamples.Execution("502", "20250204;120000", "1", "181", "-181", "-0.5")}
            {IbkrFlexSamples.Execution("502", "20250204;120001", "3", "183", "-549", "-0.5")}
            {IbkrFlexSamples.Execution("503", "20250205;150000", "1", "190", "-190", "-1")}
            {IbkrFlexSamples.Execution("503", "20250206;093000", "1", "191", "-191", "-1")}
            {IbkrFlexSamples.Execution("", "20250207;093000", "1", "192", "-192", "-1")}
            {IbkrFlexSamples.Execution("", "20250207;093000", "1", "192", "-192", "-1")}
            </Trades>
            """);

        var buys = result.Transactions.Where(t => t.Type == TransactionType.Buy).OrderBy(t => t.Date).ToList();
        Assert.Equal([(12m, 180m, 2160m, 1m), (4m, 182.5m, 730m, 1m), (1m, 190m, 190m, 1m), (1m, 191m, 191m, 1m), (1m, 192m, 192m, 1m), (1m, 192m, 192m, 1m)],
            buys.Select(t => (t.Quantity, t.Price, t.GrossAmount, t.Fee)));
        Assert.Equal(new DateTime(2025, 2, 3, 10, 15, 0), buys[0].Date); // czas pierwszego wykonania
        Assert.Equal("Częściowe wykonanie zlecenia", buys[0].Note);
        Assert.Equal(buys.Count, buys.Select(t => t.ExternalId).Distinct().Count());

        // Ten sam wiersz zlecenia w raporcie CSV daje ten sam identyfikator.
        var csv = _csv.Parse("""
            Statement,Header,Field Name,Field Value
            Statement,Data,Period,"January 1, 2025 - March 31, 2025"
            Account Information,Header,Field Name,Field Value
            Account Information,Data,Account,U1234567
            Account Information,Data,Base Currency,USD
            Trades,Header,DataDiscriminator,Asset Category,Currency,Symbol,Date/Time,Quantity,T. Price,C. Price,Proceeds,Comm/Fee,Basis,Realized P/L,MTM P/L,Code
            Trades,Data,Order,Stocks,USD,AAPL,"2025-02-03, 10:15:00",12,180,181,-2160,-1,2161,0,0,O;P
            """, "U1234567.csv");
        Assert.Equal(csv.Transactions.Single(t => t.Type == TransactionType.Buy).ExternalId, buys[0].ExternalId);
    }

    [Fact]
    public void Order_rows_replace_their_executions_and_transaction_taxes_join_the_fee()
    {
        var result = ParseStatement($"""
            <Trades>
            {IbkrFlexSamples.Execution("501", "20250203;101500", "7", "180", "-1260", "-0.6")}
            {IbkrFlexSamples.Execution("501", "20250203;101502", "5", "180.5", "-902.5", "-0.4")}
            {IbkrFlexSamples.Execution("501", "20250203;101500", "12", "180.2083", "-2162.5", "-1", level: "ORDER")}
            {IbkrFlexSamples.Execution("777", "20250210;101500", "10", "20", "-200", "-1", taxes: "-1")}
            <Trade accountId="U1234567" currency="USD" assetCategory="STK" symbol="AAPL" levelOfDetail="SYMBOL_SUMMARY" dateTime="20250203;101500" quantity="22" tradePrice="107" proceeds="-2362.5" ibCommission="-2" />
            </Trades>
            """);

        var buys = result.Transactions.Where(t => t.Type == TransactionType.Buy).OrderBy(t => t.Date).ToList();
        Assert.Equal([(12m, 180.2083m, 2162.5m, 1m), (10m, 20m, 200m, 2m)], buys.Select(t => (t.Quantity, t.Price, t.GrossAmount, t.Fee)));
    }

    [Fact]
    public void Cancelled_trade_pair_is_skipped_and_fraction_sale_is_described()
    {
        var result = ParseStatement($"""
            <Trades>
            {IbkrFlexSamples.Execution("601", "20250203;101500", "2", "180", "-360", "-1")}
            {IbkrFlexSamples.Execution("601", "20250203;101500", "-2", "180", "360", "1", notes: "Ca")}
            {IbkrFlexSamples.Execution("602", "20250204;101500", "-0.5", "180", "90", "0", notes: "LF")}
            </Trades>
            """);

        var sale = Assert.Single(result.Transactions);
        Assert.Equal((TransactionType.Sell, 0.5m, "Sprzedaż ułamka akcji przez IB"), (sale.Type, sale.Quantity, sale.Note));
    }

    [Fact]
    public void Cash_transactions_go_to_dividends_taxes_deposits_fees_and_interest()
    {
        var result = Parse(IbkrFlexSamples.Statement);
        var regular = result.Transactions.Where(t => !t.IsOpeningBalance).ToList();

        var dividend = regular.Single(t => t.Type == TransactionType.Dividend);
        Assert.Equal(("AAPL", 2.5m, 0.38m, new DateTime(2025, 2, 14, 12, 0, 0)), (dividend.InstrumentKey, dividend.GrossAmount, dividend.Tax, dividend.Date));
        Assert.Equal(2, dividend.Parts!.Count);
        var refund = regular.Single(t => t.Type == TransactionType.TaxRefund);
        Assert.Equal(("KO", 0.15m), (refund.InstrumentKey, refund.GrossAmount));
        Assert.Equal([(TransactionType.Deposit, 1000m, "USD"), (TransactionType.Withdrawal, 50m, "PLN")],
            regular.Where(t => t.Type is TransactionType.Deposit or TransactionType.Withdrawal).OrderBy(t => t.Date).Select(t => (t.Type, t.GrossAmount, t.Currency)));
        Assert.Equal("Fees: MARKET DATA FEE FOR JAN 2025", regular.Single(t => t.Type == TransactionType.Fee).SourceLabel);
        Assert.Equal(0.42m, regular.Single(t => t.Type == TransactionType.Interest).GrossAmount);
        Assert.Contains(result.Warnings, w => w.StartsWith("Dywidenda MSFT", StringComparison.Ordinal)); // korekta do zera - jak w CSV
        Assert.DoesNotContain(result.Warnings, w => w.Contains("Withholding Tax", StringComparison.Ordinal));
    }

    [Fact]
    public void Dividends_without_any_withholding_tax_rows_are_reported()
    {
        var result = ParseStatement("""
            <CashTransactions>
            <CashTransaction currency="USD" assetCategory="STK" symbol="AAPL" isin="US0378331005" listingExchange="NASDAQ" description="AAPL(US0378331005) CASH DIVIDEND USD 0.25 PER SHARE (Ordinary Dividend)" settleDate="20250214" amount="2.5" type="Dividends" levelOfDetail="DETAIL" />
            <CashTransaction currency="USD" assetCategory="STK" symbol="MSFT" isin="US5949181045" description="PAYMENT IN LIEU OF DIVIDEND (Ordinary Dividend)" settleDate="20250215" amount="1.5" type="Payment In Lieu Of Dividends" levelOfDetail="DETAIL" />
            <CashTransaction currency="USD" symbol="" description="RAZEM" settleDate="20250215" amount="4" type="Dividends" levelOfDetail="SUMMARY" />
            </CashTransactions>
            """);

        Assert.Equal([("AAPL", 2.5m, 0m, null), ("MSFT", 1.5m, 0m, "Płatność zastępcza (Payment in Lieu)")],
            result.Transactions.OrderBy(t => t.Date).Select(t => (t.InstrumentKey, t.GrossAmount, t.Tax, t.Note)));
        // Walor znany tylko z operacji gotówkowej: giełda i ISIN z jej wiersza, nazwa - sam symbol (opis wiersza to opis operacji).
        var aapl = result.Instruments.Single(i => i.Key == "AAPL");
        Assert.Equal(("AAPL", "US0378331005", "NASDAQ", InstrumentType.Stock), (aapl.Name, aapl.Isin, aapl.Exchange, aapl.Type));
        Assert.Contains(result.Warnings, w => w.Contains("zaznacz „Withholding Tax”", StringComparison.Ordinal));
    }

    [Fact]
    public void Opening_state_comes_from_cash_report_and_open_position_lots()
    {
        var result = Parse(IbkrFlexSamples.Statement);
        var opening = result.Transactions.Where(t => t.IsOpeningBalance).ToList();

        Assert.Equal([("PLN", 100.004m), ("USD", 500.4567m)], opening.Where(t => t.Type == TransactionType.Deposit).OrderBy(t => t.Currency).Select(t => (t.Currency, t.GrossAmount)));
        // AAPL: 12 szt. na koniec (dwie partie) minus 2 kupione w okresie; MSFT: 5 na koniec plus 1 sprzedana.
        Assert.Equal([("AAPL", 10m, 1639m), ("MSFT", 6m, 1800m)],
            opening.Where(t => t.Type == TransactionType.DeliveryIn).OrderBy(t => t.InstrumentKey).Select(t => (t.InstrumentKey!, t.Quantity, t.GrossAmount)));
        Assert.All(opening, t => Assert.Equal(new DateTime(2025, 1, 1), t.Date));
    }

    [Fact]
    public void Transfer_row_is_used_and_its_lot_rows_do_not_repeat_it()
    {
        // Jak w raporcie: wiersz zbiorczy z wartością z dnia przeniesienia i pod nim partie (element TransferLot) z kosztem i dniem nabycia.
        var result = ParseStatement("""
            <Transfers>
            <Transfer accountId="U1234567" currency="USD" assetCategory="STK" symbol="AAPL" description="APPLE INC" isin="US0378331005" listingExchange="NASDAQ" date="20250220" settleDate="20250221" reportDate="20250221" type="INTERCOMPANY" direction="IN" account="U7654321" quantity="10" transferPrice="0" positionAmount="2000" cost="1500.5" cashTransfer="0" levelOfDetail="TRANSFER" />
            <TransferLot accountId="U1234567" currency="USD" assetCategory="STK" symbol="AAPL" description="APPLE INC" isin="US0378331005" date="20250220" settleDate="" reportDate="20250221" type="INTERCOMPANY" direction="IN" account="U7654321" quantity="4" transferPrice="200" positionAmount="" cost="500.5" openDateTime="20230105" levelOfDetail="LOT" />
            <TransferLot accountId="U1234567" currency="USD" assetCategory="STK" symbol="AAPL" description="APPLE INC" isin="US0378331005" date="20250220" settleDate="" reportDate="20250221" type="INTERCOMPANY" direction="IN" account="U7654321" quantity="6" transferPrice="200" positionAmount="" cost="1000" openDateTime="20240310" levelOfDetail="LOT" />
            </Transfers>
            """);

        var moved = Assert.Single(result.Transactions);
        Assert.Equal((TransactionType.DeliveryIn, "AAPL", 10m, 200m, 2000m, new DateTime(2025, 2, 20)), (moved.Type, moved.InstrumentKey, moved.Quantity, moved.Price, moved.GrossAmount, moved.Date));
    }

    [Fact]
    public void Transfer_lots_are_summed_into_one_transfer()
    {
        var result = ParseStatement("""
            <Transfers>
            <Transfer accountId="U1234567" currency="USD" assetCategory="STK" symbol="AAPL" description="APPLE INC" isin="US0378331005" listingExchange="NASDAQ" date="20250220" type="INTERNAL" direction="IN" account="U7654321" quantity="4" transferPrice="0" positionAmount="800" levelOfDetail="LOT" />
            <Transfer accountId="U1234567" currency="USD" assetCategory="STK" symbol="AAPL" description="APPLE INC" isin="US0378331005" listingExchange="NASDAQ" date="20250220" type="INTERNAL" direction="IN" account="U7654321" quantity="6" transferPrice="200" positionAmount="" levelOfDetail="LOT" />
            </Transfers>
            """);

        var moved = Assert.Single(result.Transactions);
        Assert.Equal((TransactionType.DeliveryIn, "AAPL", 10m, 200m, 2000m), (moved.Type, moved.InstrumentKey, moved.Quantity, moved.Price, moved.GrossAmount));
        Assert.Contains("z konta U7654321", moved.Note!, StringComparison.Ordinal);
    }

    /// <summary>
    /// Gotówka przeniesiona na inne konto IB, jak w raporcie: bez kierunku i numeru drugiego konta („-”), kierunek w znaku kwoty, a dzień
    /// zaksięgowania (ten z raportu CSV) w settleDate - data wiersza jest wcześniejsza.
    /// </summary>
    private const string CashOut = """<Transfer accountId="U1234567" currency="PLN" assetCategory="CASH" symbol="--" description="ADJUSTMENT: CASH RECEIPT / DISBURSEMENT / TRANSFER" date="20250219" dateTime="20250219;202500" settleDate="20250220" reportDate="20250220" type="INTERNAL" direction="-" company="--" account="-" accountName="-" quantity="0" transferPrice="0" positionAmount="0" cashTransfer="-1234.567" levelOfDetail="TRANSFER" />""";

    [Fact]
    public void Cash_moved_to_another_ib_account_is_an_internal_transfer_like_in_the_csv_statement()
    {
        var result = ParseStatement($"<Transfers>{CashOut}</Transfers>");

        var moved = Assert.Single(result.Transactions);
        Assert.Equal((TransactionType.Withdrawal, 1234.567m, "PLN", "Internal (Transfer)", new DateTime(2025, 2, 20, 12, 0, 0)),
            (moved.Type, moved.GrossAmount, moved.Currency, moved.Note, moved.Date));
        Assert.False(moved.RuleDriven); // przelew między kontami nie zależy od reguł wpłat i wypłat
        Assert.DoesNotContain(result.Warnings, w => w.Contains("Przeniesienie", StringComparison.Ordinal) || w.Contains("Forex", StringComparison.Ordinal));

        // Raport CSV pokazuje ten przelew wśród wpłat i wypłat - ten sam identyfikator, więc drugi format go nie zdubluje i połączy z drugą stroną.
        var csv = _csv.Parse("""
            Statement,Header,Field Name,Field Value
            Statement,Data,Period,"January 1, 2025 - March 31, 2025"
            Account Information,Header,Field Name,Field Value
            Account Information,Data,Account,U1234567
            Account Information,Data,Base Currency,USD
            Deposits & Withdrawals,Header,Currency,Settle Date,Description,Amount
            Deposits & Withdrawals,Data,PLN,2025-02-20,Internal (Transfer to U7654321),-1234.567
            """, "U1234567.csv").WithDefaultRules(_csv);
        Assert.Equal(csv.Transactions.Single().ExternalId, moved.ExternalId);

        // Raport z kierunkiem i numerem drugiego konta w wierszu (jak przy papierach): kierunek z pola, konto w opisie.
        var described = ParseStatement("""<Transfers><Transfer currency="USD" assetCategory="CASH" symbol="--" date="20250220" type="INTERNAL" direction="IN" account="U7654321" cashTransfer="50" levelOfDetail="TRANSFER" /></Transfers>""");
        Assert.Equal((TransactionType.Deposit, 50m, "Internal (Transfer from U7654321)"),
            (described.Transactions.Single().Type, described.Transactions.Single().GrossAmount, described.Transactions.Single().Note));
    }

    [Fact]
    public void Cash_transfer_listed_also_among_deposits_counts_once()
    {
        // Ten sam przelew w sekcji Transfers i wśród wypłat (zaksięgowany dzień później); obok zwykła wypłata i zwykła wpłata tej samej kwoty.
        var result = ParseStatement($"""
            <CashTransactions>
            <CashTransaction currency="PLN" symbol="" description="DISBURSEMENT INITIATED BY JAN TESTOWY" settleDate="20250210" amount="-1234.57" type="Deposits/Withdrawals" levelOfDetail="DETAIL" />
            <CashTransaction currency="PLN" symbol="" description="CASH RECEIPTS / ELECTRONIC FUND TRANSFERS" settleDate="20250221" amount="1234.567" type="Deposits/Withdrawals" levelOfDetail="DETAIL" />
            <CashTransaction currency="PLN" symbol="" description="TRANSFER TO U7654321" settleDate="20250222" amount="-1234.567" type="Deposits/Withdrawals" levelOfDetail="DETAIL" />
            </CashTransactions>
            <Transfers>{CashOut}</Transfers>
            """);

        Assert.Equal([(TransactionType.Withdrawal, 1234.57m, "DISBURSEMENT INITIATED BY JAN TESTOWY"), (TransactionType.Deposit, 1234.567m, "CASH RECEIPTS / ELECTRONIC FUND TRANSFERS"),
                (TransactionType.Withdrawal, 1234.567m, "Internal (Transfer)")],
            result.Transactions.OrderBy(t => t.Date).ThenBy(t => t.Type).Select(t => (t.Type, t.GrossAmount, t.Note!)));
        // Przelew liczy się z dniem zaksięgowania wśród wpłat i wypłat - jak w raporcie CSV.
        Assert.Equal(new DateTime(2025, 2, 22, 12, 0, 0), result.Transactions.Single(t => t.Note!.StartsWith("Internal", StringComparison.Ordinal)).Date);
    }

    [Fact]
    public void Both_sides_of_a_cash_transfer_in_one_report_are_joined_and_unreadable_rows_are_reported()
    {
        // Druga strona na koncie docelowym: ta sama kwota ze znakiem plus.
        var incoming = CashOut.Replace("U1234567", "U7654321", StringComparison.Ordinal).Replace("cashTransfer=\"-1234.567\"", "cashTransfer=\"1234.567\"", StringComparison.Ordinal);
        var result = Parse(IbkrFlexSamples.Report(
            IbkrFlexSamples.StatementOf($"<Transfers>{CashOut}</Transfers>")
            + IbkrFlexSamples.StatementOf($"<Transfers>{incoming}</Transfers>", account: "U7654321")));

        var transfer = Assert.Single(result.Transactions);
        Assert.Equal((TransactionType.CashTransfer, 1234.567m, "ibkr-U1234567-cash-PLN", "ibkr-U7654321-cash-PLN"),
            (transfer.Type, transfer.GrossAmount, transfer.CashKey, transfer.CounterCashKey));

        // Wiersz bez kwoty: nie da się z niego zrobić przelewu - ostrzeżenie zamiast zgadywania.
        var unreadable = ParseStatement("""<Transfers><Transfer currency="PLN" assetCategory="CASH" symbol="--" date="20250220" type="INTERNAL" direction="-" account="-" quantity="0" cashTransfer="0" levelOfDetail="TRANSFER" /></Transfers>""");
        Assert.Empty(unreadable.Transactions);
        Assert.Contains(unreadable.Warnings, w => w.StartsWith("Przeniesień gotówki między kontami w sekcji Transfers bez kwoty, waluty albo dnia: 1", StringComparison.Ordinal));
    }

    [Fact]
    public void Two_accounts_in_one_report_become_two_accounts()
    {
        var result = Parse(IbkrFlexSamples.Report(
            IbkrFlexSamples.StatementOf($"<Trades>{IbkrFlexSamples.Execution("501", "20250203;101500", "2", "180", "-360", "-1")}</Trades>", account: "U1111111")
            + IbkrFlexSamples.StatementOf($"<Trades>{IbkrFlexSamples.Execution("501", "20250203;101500", "2", "180", "-360", "-1")}</Trades>", account: "U2222222")));

        Assert.Equal(["ibkr-U1111111", "ibkr-U2222222"], result.Accounts.Select(a => a.Key));
        Assert.Equal(2, result.Transactions.Select(t => t.ExternalId).Distinct().Count());
        Assert.True(result.MatchExistingByContent);
    }

    [Fact]
    public void Dates_with_dashes_and_colons_are_read_and_other_formats_are_reported()
    {
        var result = ParseStatement($"""
            <Trades>
            {IbkrFlexSamples.Execution("501", "2025-02-03;10:15:00", "2", "180", "-360", "-1")}
            {IbkrFlexSamples.Execution("502", "02/04/2025;101500", "2", "180", "-360", "-1")}
            </Trades>
            """);

        var buy = Assert.Single(result.Transactions);
        Assert.Equal(new DateTime(2025, 2, 3, 10, 15, 0), buy.Date);
        Assert.Contains(result.Warnings, w => w.StartsWith("1 wierszy raportu ma datę w nieobsługiwanym zapisie", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("to nie jest XML", "w formacie XML")]
    [InlineData("<html><body>Brak</body></html>", "brak elementu FlexStatement")]
    [InlineData("<FlexQueryResponse queryName=\"x\" type=\"AF\"><FlexStatements count=\"0\" /></FlexQueryResponse>", "brak elementu FlexStatement")]
    [InlineData("<FlexQueryResponse queryName=\"x\" type=\"TCF\"><FlexStatements><FlexStatement accountId=\"U1\" /></FlexStatements></FlexQueryResponse>", "Trade Confirmation")]
    [InlineData("<FlexStatementResponse><Status>Warn</Status><ErrorCode>1019</ErrorCode><ErrorMessage>Statement generation in progress.</ErrorMessage></FlexStatementResponse>",
        "odpowiedź usługi Flex zamiast raportu („Statement generation in progress.”)")]
    [InlineData("<!DOCTYPE x [<!ENTITY e SYSTEM \"file:///etc/hostname\">]><FlexQueryResponse>&e;</FlexQueryResponse>", "w formacie XML")]
    public void Other_files_are_rejected_with_a_reason(string content, string expected)
    {
        var ex = Assert.Throws<DomainException>(() => Parse(content, "plik.xml"));

        Assert.StartsWith("plik.xml: ", ex.Message, StringComparison.Ordinal);
        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
    }
}
