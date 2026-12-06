using System.Text;
using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Import.Brokers;

namespace FinTeczka.Infrastructure.Tests.Import;

/// <summary>Trading 212 i Revolut (akcje) - układy z otwartego kodu (cgt-calc, Export-To-Ghostfolio, pit-38), dane zmyślone.</summary>
public class ForeignBrokerImportersTests
{
    private static ImportFile File(string name, string text) => new(name, Encoding.UTF8.GetBytes(text));

    /// <summary>Układ z 2026 r.: waluty w osobnych kolumnach, „Time (UTC)”, kolumny w nowej kolejności; konto w złotych.</summary>
    private const string Trading212Current = """
        Action,Time (UTC),ISIN,Ticker,Name,Notes,ID,No. of shares,Price / share,Currency (Price / share),Exchange rate,Result,Currency (Result),Total,Currency (Total),Withholding tax,Currency (Withholding tax),Currency conversion from amount,Currency (Currency conversion from amount),Currency conversion to amount,Currency (Currency conversion to amount),Currency conversion fee,Currency (Currency conversion fee)
        Deposit,2025-01-02 09:00:00,,,,"Bank Transfer",dep-1,,,,,,,10000.00,"PLN",,,,,,,,
        Market buy,2025-01-03 15:30:00.175,US0000000002,FOO,"Foo Corp",,EOF1,10.0000000000,100.00,USD,0.25000000,,,4006.00,"PLN",,,,,,,6.00,"PLN"
        Dividend (Dividends paid by us corporations),2025-03-10 12:00:00,US0000000002,FOO,"Foo Corp",,div-1,10.0000000000,0.85,USD,Not available,,,34.00,"PLN",1.50,USD,,,,,,
        Limit sell,2025-03-20 15:00:00,US0000000002,FOO,"Foo Corp",,EOF2,4.0000000000,110.00,USD,0.25000000,40.00,"PLN",1757.36,"PLN",,,,,,,2.64,"PLN"
        Interest on cash,2025-03-31 23:59:59,,,,"Interest on cash",int-1,,,,,,,1.23,"PLN",,,,,,,,
        Currency conversion,2025-04-01 10:00:00,,,,,cc-1,,,,,,,0.15,"PLN",,,100.00,PLN,25.00,USD,0.15,PLN
        Stock split open,2025-05-01 00:00:00,US0000000002,FOO,"Foo Corp",,split-1,12.0000000000,,USD,,,,0,"PLN",,,,,,,,
        """;

    /// <summary>Układ sprzed 07.2023: waluta konta w nazwie kolumny („Total (GBP)”), cena w pensach.</summary>
    private const string Trading212Old = """
        Action,Time,ISIN,Ticker,Name,No. of shares,Price / share,Currency (Price / share),Exchange rate,Result (GBP),Total (GBP),Withholding tax,Currency (Withholding tax),Charge amount (GBP),Transaction fee (GBP),Finra fee,Currency (Finra fee),Notes,ID
        Limit buy,2023-05-02 10:00:00,GB0000000001,BAR,"Bar plc",100.0000000000,250.0,GBX,100.00000,,250.50,,,,0.50,,,,EOF9
        """;

    [Fact]
    public void Trading212_reads_trades_with_fees_and_exchange_rate_and_the_dividend_gross_with_tax_converted_to_the_account_currency()
    {
        var result = Trading212Importer.Parse([File("from_2025-01-01_to_2025-12-31.csv", Trading212Current), File("kopia.csv", Trading212Current)]);

        Assert.Equal(6, result.Transactions.Count); // drugi plik z tymi samymi identyfikatorami - bez duplikatów; podział akcji pominięty
        var buy = result.Transactions.Single(t => t.ExternalId == "t212:EOF1");
        Assert.Equal((TransactionType.Buy, 10m, 100m, "USD", 4m, 4000m, 6m, "PLN"),
            (buy.Type, buy.Quantity, buy.Price, buy.PriceCurrency, buy.FxRate, buy.GrossAmount, buy.Fee, buy.Currency));
        Assert.Equal(new DateTime(2025, 1, 3, 16, 30, 0, 175), buy.Date); // czas UTC → polski
        var sell = result.Transactions.Single(t => t.ExternalId == "t212:EOF2");
        Assert.Equal((TransactionType.Sell, 1760m, 2.64m), (sell.Type, sell.GrossAmount, sell.Fee));
        var dividend = result.Transactions.Single(t => t.Type == TransactionType.Dividend);
        Assert.Equal((40m, 6m, "PLN", "US0000000002"), (dividend.GrossAmount, dividend.Tax, dividend.Currency, dividend.InstrumentKey)); // 34 netto + 1,50 USD × 4
        var exchange = result.Transactions.Single(t => t.Type == TransactionType.CurrencyExchange);
        Assert.Equal((100m, "PLN", 25m, "USD", 0.15m), (exchange.GrossAmount, exchange.Currency, exchange.CounterAmount, exchange.CounterCurrency, exchange.Fee));
        Assert.Contains(result.Transactions, t => t is { Type: TransactionType.Interest, GrossAmount: 1.23m });
        Assert.Contains(result.Transactions, t => t is { Type: TransactionType.Deposit, GrossAmount: 10000m });
        Assert.Contains(result.Warnings, w => w.Contains("Stock split open (1)", StringComparison.Ordinal));
        var account = Assert.Single(result.Accounts);
        Assert.Equal((BrokerKind.Trading212, "PLN"), (account.Broker, account.BaseCurrency));
        Assert.Equal(["PLN", "USD"], account.CashAccounts.Select(c => c.Currency));
        var foo = Assert.Single(result.Instruments);
        Assert.Equal(("US0000000002", "FOO", "USD"), (foo.Isin, foo.QuoteSymbol, foo.Currency));
    }

    [Fact]
    public void Trading212_old_layout_takes_the_account_currency_from_the_column_name_and_prices_in_pence()
    {
        var buy = Assert.Single(Trading212Importer.Parse([File("old.csv", Trading212Old)]).Transactions);

        Assert.Equal((250m, "GBX", 0.01m, 250m, 0.50m, "GBP"), (buy.Price, buy.PriceCurrency, buy.FxRate, buy.GrossAmount, buy.Fee, buy.Currency));
    }

    [Fact]
    public void Other_csv_is_not_a_trading212_history()
    {
        Assert.Throws<DomainException>(() => Trading212Importer.Parse([File("x.csv", "Data;Kwota\n2025-01-01;10\n")]));
    }

    [Fact]
    public void Revolut_statement_reads_money_with_currency_in_the_field_and_imports_net_dividends_with_a_warning()
    {
        const string csv = """
            Date,Ticker,Type,Quantity,Price per share,Total Amount,Currency,FX Rate
            2025-02-01T10:00:00.000Z,,CASH TOP-UP,,,"USD 1,000.00",USD,1.0400
            2025-03-03T14:30:01.123Z,ABCD,BUY - MARKET,2.5,USD 40.00,USD 100.00,USD,1.0400
            2025-04-10T12:00:00Z,ABCD,DIVIDEND,,,$0.85,USD,1.0800
            2025-05-01T08:00:00Z,,CUSTODY FEE,,,-$0.12,USD,1.0700
            2025-05-02T08:00:00Z,ABCD,TRANSFER FROM REVOLUT TRADING LTD TO REVOLUT SECURITIES EUROPE UAB,2.5,,USD 0,USD,1.07
            2025-06-02T15:00:00.459586Z,ABCD,SELL - MARKET,1,USD 45.00,USD 44.98,USD,1.1
            """;

        var result = RevolutInvestImporter.Parse([File("trading-account-statement.csv", csv)]);

        Assert.Equal([TransactionType.Deposit, TransactionType.Buy, TransactionType.Dividend, TransactionType.Fee, TransactionType.Sell],
            result.Transactions.Select(t => t.Type));
        Assert.Equal([1000m, 100m, 0.85m, 0.12m, 44.98m], result.Transactions.Select(t => t.GrossAmount));
        var buy = result.Transactions[1];
        Assert.Equal((2.5m, 40m, "USD"), (buy.Quantity, buy.Price, buy.PriceCurrency));
        Assert.Equal(new DateTime(2025, 3, 3, 15, 30, 1, 123), buy.Date);
        Assert.Equal(("ABCD", "USD"), (result.Instruments.Single().QuoteSymbol, result.Instruments.Single().Currency));
        Assert.Contains(result.Warnings, w => w.Contains("dywidendy po potrąceniu podatku", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("TRANSFER FROM REVOLUT TRADING LTD", StringComparison.Ordinal));
        Assert.Equal(BrokerKind.Revolut, result.Accounts.Single().Broker);
        Assert.Equal(-1749.45m, RevolutInvestImporter.Money("-USD 1,749.45"));
        Assert.Equal(25001.75m, RevolutInvestImporter.Money("$25 001,75"));
    }

    [Fact]
    public void Schwab_history_reads_trades_with_commission_dividends_nra_tax_and_cash_and_skips_the_footer()
    {
        const string csv = """
            "Date","Action","Symbol","Description","Quantity","Price","Fees & Comm","Amount"
            "10/01/2025","MoneyLink Transfer","","Tfr BANK, JAN TESTOWY","","","","$5,000.00"
            "10/02/2025","Buy","FOO","FOO CORP","10","$100.00","$0.65","-$1,000.65"
            "10/15/2025 as of 10/14/2025","Qualified Dividend","FOO","FOO CORP","","","","$8.50"
            "10/15/2025","NRA Withholding","FOO","FOO CORP","","","","-$1.28"
            "10/20/2025","Sell","FOO","FOO CORP","4","$110.00","$0.52","$439.48"
            "10/31/2025","Credit Interest","","SCHWAB1 INT 10/01-10/31","","","","$0.42"
            "11/01/2025","Stock Split","FOO","FOO CORP","10","","",""
            Transactions Total,,,,,,,"$4,446.47"
            """;

        var result = SchwabImporter.Parse([File("Individual_XXX123_Transactions.csv", csv)]);

        Assert.Equal([TransactionType.Deposit, TransactionType.Buy, TransactionType.Dividend, TransactionType.Tax, TransactionType.Sell, TransactionType.Interest],
            result.Transactions.Select(t => t.Type));
        Assert.Equal([5000m, 1000m, 8.50m, 1.28m, 440m, 0.42m], result.Transactions.Select(t => t.GrossAmount));
        Assert.Equal((10m, 100m, 0.65m, "USD"), (result.Transactions[1].Quantity, result.Transactions[1].Price, result.Transactions[1].Fee, result.Transactions[1].Currency));
        Assert.Equal(new DateTime(2025, 10, 15), result.Transactions[2].Date);
        Assert.Equal(("FOO", "FOO"), (result.Instruments.Single().Symbol, result.Instruments.Single().QuoteSymbol));
        Assert.Contains(result.Warnings, w => w.Contains("Stock Split (1)", StringComparison.Ordinal));
    }

    [Fact]
    public void Schwab_numbers_are_in_the_us_notation_so_a_comma_separates_thousands()
    {
        const string csv = """
            "Date","Action","Symbol","Description","Quantity","Price","Fees & Comm","Amount"
            "10/02/2025","Buy","FOO","FOO CORP","1,500","$12.00","$0.00","-$18,000"
            """;

        var buy = Assert.Single(SchwabImporter.Parse([File("Individual_XXX123_Transactions.csv", csv)]).Transactions);

        Assert.Equal((1500m, 12m, 18000m), (buy.Quantity, buy.Price, buy.GrossAmount));
    }

    [Fact]
    public void Freetrade_reads_orders_with_fx_fee_and_dividends_with_the_withheld_tax_in_the_account_currency()
    {
        const string csv = """
            Title,Type,Timestamp,Account Currency,Total Amount,Buy / Sell,Ticker,ISIN,Price per Share in Account Currency,Stamp Duty,Quantity,Venue,Order ID,Order Type,Instrument Currency,Total Shares Amount,Price per Share,FX Rate,Base FX Rate,FX Fee (BPS),FX Fee Amount,Dividend Ex Date,Dividend Pay Date,Dividend Eligible Quantity,Dividend Amount Per Share,Dividend Gross Distribution Amount,Dividend Net Distribution Amount,Dividend Withheld Tax Percentage,Dividend Withheld Tax Amount
            Top up,TOP_UP,2025-01-02T09:00:00.000Z,GBP,1000.00,,,,,,,,,,,,,,,,,,,,,,,,
            Foo Corp,ORDER,2025-01-03T15:30:00.000Z,GBP,401.00,BUY,FOO,US0000000002,80.00,0.00,5,NYSE,ORD-1,BASIC,USD,400.00,100.00,1.25,1.25,25,1.00,,,,,,,,
            Foo Corp,DIVIDEND,2025-03-10T12:00:00.000Z,GBP,3.40,,FOO,US0000000002,,,,,,,USD,,,,,,,2025-02-20,2025-03-10,5,1.00,5.00,4.25,15,0.75
            Statement,MONTHLY_STATEMENT,2025-03-31T23:00:00.000Z,GBP,,,,,,,,,,,,,,,,,,,,,,,,,
            """;

        var result = FreetradeImporter.Parse([File("freetrade.csv", csv)]);

        Assert.Equal([TransactionType.Deposit, TransactionType.Buy, TransactionType.Dividend], result.Transactions.Select(t => t.Type));
        var buy = result.Transactions[1];
        Assert.Equal((400m, 1m, 100m, "USD", 0.8m, "GBP"), (buy.GrossAmount, buy.Fee, buy.Price, buy.PriceCurrency, buy.FxRate, buy.Currency));
        var dividend = result.Transactions[2];
        Assert.Equal((4.00m, 0.60m), (dividend.GrossAmount, dividend.Tax)); // 3,40 netto + 0,75 USD w proporcji kwoty netto
        Assert.Equal(BrokerKind.Freetrade, result.Accounts.Single().Broker);
    }

    [Fact]
    public void Lightyear_reads_trades_dividends_with_tax_and_pairs_the_currency_conversion()
    {
        const string csv = """
            Date,Reference,Ticker,ISIN,Type,Quantity,CCY,Price/share,Gross Amount,FX Rate,Fee,Net Amt.,Tax Amt.
            02/01/2025 09:00:00,DP-1,,,Deposit,,EUR,,1000.00,,0,1000.00,
            03/01/2025 15:30:00,OR-1,FOO,US0000000002,Buy,2,USD,100.00,200.00,,1.00,201.00,
            04/01/2025 10:00:00,CN-1,,,Conversion,,EUR,,-250.00,1.25,0.50,-250.50,
            04/01/2025 10:00:00,CN-1,,,Conversion,,USD,,312.50,1.25,0,312.50,
            10/03/2025 12:00:00,DV-1,FOO,US0000000002,Dividend,,USD,,5.00,,0,4.25,0.75
            """;

        var result = LightyearImporter.Parse([File("lightyear.csv", csv)]);

        var buy = result.Transactions.Single(t => t.Type == TransactionType.Buy);
        Assert.Equal((2m, 100m, 200m, 1m, "USD"), (buy.Quantity, buy.Price, buy.GrossAmount, buy.Fee, buy.Currency));
        Assert.Equal(new DateTime(2025, 1, 3, 15, 30, 0), buy.Date);
        var dividend = result.Transactions.Single(t => t.Type == TransactionType.Dividend);
        Assert.Equal((5m, 0.75m), (dividend.GrossAmount, dividend.Tax));
        var exchange = result.Transactions.Single(t => t.Type == TransactionType.CurrencyExchange);
        Assert.Equal(("EUR", 250m, "USD", 312.50m, 0.50m), (exchange.Currency, exchange.GrossAmount, exchange.CounterCurrency, exchange.CounterAmount, exchange.Fee));
        Assert.Equal(["EUR", "USD"], result.Accounts.Single().CashAccounts.Select(c => c.Currency));

        // Ten sam raport drugi raz razem z pierwszym (nakładające się okresy): każda operacja raz, wymiana też.
        var twice = LightyearImporter.Parse([File("lightyear.csv", csv), File("lightyear-2.csv", csv)]);
        Assert.Equal(result.Transactions.Select(t => (t.Type, t.GrossAmount)), twice.Transactions.Select(t => (t.Type, t.GrossAmount)));
        Assert.DoesNotContain(twice.Warnings, w => w.Contains("bez pary", StringComparison.Ordinal));
    }

    [Fact]
    public void Scalable_capital_reads_german_numbers_only_executed_rows_and_the_distribution_tax()
    {
        const string csv = """
            date;time;status;reference;description;assetType;type;isin;shares;price;amount;fee;tax;currency
            2025-01-02;09:00:00;Executed;DEP1;Einzahlung;Cash;Deposit;;;;1.000,00;;;EUR
            2025-01-03;10:15:00;Executed;ORD1;iShares Core MSCI World;Security;Savings plan;IE00B4L5Y983;2,5;80,00;-200,00;0,99;;EUR
            2025-01-04;11:00:00;Cancelled;ORD2;iShares Core MSCI World;Security;Buy;IE00B4L5Y983;1;80,00;-80,00;;;EUR
            2025-03-15;08:00:00;Executed;DIV1;iShares Core MSCI World;Security;Distribution;IE00B4L5Y983;;;12,75;;2,25;EUR
            2025-04-01;08:00:00;Executed;SELL1;iShares Core MSCI World;Security;Sell;IE00B4L5Y983;1;90,00;89,01;0,99;;EUR
            """;

        var result = ScalableCapitalImporter.Parse([File("transactions.csv", csv)]);

        Assert.Equal([TransactionType.Deposit, TransactionType.Buy, TransactionType.Dividend, TransactionType.Sell], result.Transactions.Select(t => t.Type));
        Assert.Equal([1000m, 200m, 15m, 90m], result.Transactions.Select(t => t.GrossAmount));
        Assert.Equal((2.5m, 0.99m), (result.Transactions[1].Quantity, result.Transactions[1].Fee));
        Assert.Equal(2.25m, result.Transactions[2].Tax);
        Assert.Equal(("IE00B4L5Y983", InstrumentType.Etf), (result.Instruments.Single().Isin, result.Instruments.Single().Type));
        Assert.Contains(result.Warnings, w => w.Contains("niewykonanych", StringComparison.Ordinal));
    }
}
