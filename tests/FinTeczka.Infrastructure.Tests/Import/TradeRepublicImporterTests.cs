using System.Text;
using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Import.Brokers;

namespace FinTeczka.Infrastructure.Tests.Import;

public class TradeRepublicImporterTests
{
    private readonly TradeRepublicImporter _importer = new();

    private static ImportFile File(string name, string text) => new(name, Encoding.UTF8.GetBytes(text));

    [Fact]
    public void Trades_and_cash_operations_are_mapped_with_local_time()
    {
        var result = _importer.Parse([File("tr.csv", TradeRepublicSamples.First)]).WithDefaultRules(_importer);
        var byId = result.Transactions.ToDictionary(t => t.ExternalId!);

        var account = Assert.Single(result.Accounts);
        Assert.Equal(("tr", BrokerKind.TradeRepublic, "PLN"), (account.Key, account.Broker, account.BaseCurrency));
        Assert.Equal((new DateOnly(2025, 3, 3), new DateOnly(2025, 4, 22)), (result.PeriodFrom, result.PeriodTo));

        var buy = byId["tr:t-02"];
        Assert.Equal((TransactionType.Buy, "US64110L1061", 2m, 400m, 800m, 1m), (buy.Type, buy.InstrumentKey, buy.Quantity, buy.Price, buy.GrossAmount, buy.Fee));
        Assert.Equal(new DateTime(2025, 3, 3, 11, 30, 0), buy.Date); // UTC+1
        Assert.Equal(("PLN", "tr-cash-PLN", "tr-sec"), (buy.PriceCurrency, buy.CashKey, buy.SecuritiesKey));

        var perk = byId["tr:t-03"];
        Assert.Equal((TransactionType.Deposit, 20m), (perk.Type, perk.GrossAmount));
        Assert.Contains("Stockperk", perk.Note, StringComparison.Ordinal);

        Assert.Equal((TransactionType.Interest, 10m, 1.90m), (byId["tr:t-05"].Type, byId["tr:t-05"].GrossAmount, byId["tr:t-05"].Tax));
        var sell = byId["tr:t-06"];
        Assert.Equal((TransactionType.Sell, 1m, 420m, 1m), (sell.Type, sell.Quantity, sell.GrossAmount, sell.Fee));
        var dividend = byId["tr:t-07"];
        Assert.Equal((TransactionType.Dividend, "US64110L1061", 5m, 0.75m), (dividend.Type, dividend.InstrumentKey, dividend.GrossAmount, dividend.Tax));
        Assert.Equal((TransactionType.Withdrawal, 100m), (byId["tr:t-08"].Type, byId["tr:t-08"].GrossAmount));
        Assert.Equal((TransactionType.Withdrawal, 12.34m), (byId["tr:t-09"].Type, byId["tr:t-09"].GrossAmount)); // płatność kartą
        // Nieznany typ - nierozpoznany (do reguły użytkownika), bez reguły pomijany przy zapisie.
        Assert.True(byId["tr:t-10"].IsUnclassified);
        Assert.StartsWith("MYSTERY_EVENT", byId["tr:t-10"].SourceLabel, StringComparison.Ordinal);
    }

    [Fact]
    public void Instruments_are_keyed_by_isin_with_type_and_country()
    {
        var instruments = _importer.Parse([File("tr.csv", TradeRepublicSamples.First)]).WithDefaultRules(_importer).Instruments.ToDictionary(i => i.Key);

        var netflix = instruments["US64110L1061"];
        Assert.Equal(("NETFLIX", "Netflix", "US64110L1061", "US", InstrumentType.Stock), (netflix.Symbol, netflix.Name, netflix.Isin, netflix.Country, netflix.Type));
        Assert.Null(netflix.QuoteSymbol); // symbol notowań ustali wyszukiwarka po ISIN
        Assert.Equal((InstrumentType.Etf, "IE"), (instruments["IE00B4L5Y983"].Type, instruments["IE00B4L5Y983"].Country));
        Assert.All([netflix, instruments["IE00B4L5Y983"]], i => Assert.Equal("LSX", i.Exchange)); // LS Exchange - rozrachunek T+2 dla PIT-38
    }

    [Fact]
    public async Task Overlapping_exports_are_merged_by_transaction_id_and_new_currencies_get_cash_accounts()
    {
        var result = (await _importer.ParseFilesAsync([File("a.csv", TradeRepublicSamples.First), File("b.csv", TradeRepublicSamples.Second)])).WithDefaultRules(_importer);

        Assert.Single(result.Transactions, t => t.ExternalId == "tr:t-08");
        Assert.Equal(["tr-cash-PLN", "tr-cash-EUR"], result.Accounts.Single().CashAccounts.Select(c => c.Key));
        Assert.Equal("PLN", result.Accounts.Single().BaseCurrency);
        var eur = result.Transactions.Single(t => t.ExternalId == "tr:t-11");
        Assert.Equal((TransactionType.Deposit, 250m, "EUR", "tr-cash-EUR"), (eur.Type, eur.GrossAmount, eur.Currency, eur.CashKey));
    }

    [Fact]
    public void Fee_of_a_cash_operation_is_kept()
    {
        var csv = TradeRepublicSamples.Header + "\n" + """
            "2025-04-23T08:00:00.000Z","2025-04-23","DEFAULT","CASH","ATM_WITHDRAWAL","","Bankomat","","","","-50.000000","-1.000000","","EUR","","","","Wypłata z bankomatu","t-21","","","",""
            """;

        var result = _importer.Parse([File("tr.csv", csv)]).WithDefaultRules(_importer);

        var withdrawal = Assert.Single(result.Transactions);
        Assert.Equal((50m, 1m), (withdrawal.GrossAmount, withdrawal.Fee)); // opłata 1 EUR nie znika z salda
    }

    [Fact]
    public void Non_trading_row_with_shares_and_no_amount_is_reported_instead_of_silently_skipped()
    {
        // Przeniesienie 10 akcji od innego brokera (poza kategorią TRADING, kwota 0).
        var csv = TradeRepublicSamples.Header + "\n" + """
            "2025-04-23T08:00:00.000Z","2025-04-23","DEFAULT","CORPORATE_ACTION","SECURITY_TRANSFER_INBOUND","STOCK","Apple","US0378331005","10.000000","","0","","","EUR","","","","Depot transfer","t-20","","","",""
            """;

        var result = _importer.Parse([File("tr.csv", csv)]).WithDefaultRules(_importer);

        Assert.Empty(result.Transactions);
        Assert.Contains(result.Warnings, w => w.Contains("10 szt. bez kwoty", StringComparison.Ordinal) && w.Contains("US0378331005", StringComparison.Ordinal));
    }

    [Fact]
    public void Other_files_are_rejected()
    {
        var ex = Assert.Throws<DomainException>(() => _importer.Parse([File("inny.csv", "Data;Opis;Kwota\n2025-01-01;x;1")]));
        Assert.Contains("inny.csv", ex.Message, StringComparison.Ordinal);
    }
}
