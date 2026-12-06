using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Import.Brokers;

namespace FinTeczka.Infrastructure.Tests.Import;

public class BossaImporterTests
{
    private readonly BossaImporter _importer = new();

    [Fact]
    public void Each_account_from_the_files_becomes_a_broker_account_with_wrapper_from_its_name()
    {
        var result = _importer.Parse(BossaSamples.Files()).WithDefaultRules(_importer);

        var accounts = result.Accounts.ToDictionary(a => a.Key);
        Assert.Equal(("BOSSA IKE", AccountWrapper.Ike, "555"), (accounts["bossa-555"].Name, accounts["bossa-555"].Wrapper, accounts["bossa-555"].AccountNumber));
        Assert.Equal(("BOSSA", AccountWrapper.Standard, "123"), (accounts["bossa-123"].Name, accounts["bossa-123"].Wrapper, accounts["bossa-123"].AccountNumber));
        Assert.All(result.Accounts, a => Assert.Equal(BrokerKind.Bossa, a.Broker));
        Assert.Equal((new DateOnly(2025, 3, 1), new DateOnly(2025, 7, 15)), (result.PeriodFrom, result.PeriodTo));
        Assert.Equal(result.Transactions.Count, result.Transactions.Select(t => t.ExternalId).Distinct().Count());
    }

    [Fact]
    public void Trades_come_from_trade_history_and_get_isin_and_ticker_from_settlements()
    {
        var result = _importer.Parse(BossaSamples.Files()).WithDefaultRules(_importer);
        var trades = result.Transactions.Where(t => t.Type is TransactionType.Buy or TransactionType.Sell).OrderBy(t => t.Date).ToList();

        Assert.Equal(5, trades.Count); // rozliczenia z historii finansowej nie dublują transakcji
        Assert.Equal(new DateTime(2025, 3, 3, 10, 15, 0), trades[0].Date);
        Assert.Equal(("IE00B4L5Y983", 10m, 400m, 4000m, "bossa-555-cash-PLN", "bossa-555-sec"),
            (trades[0].InstrumentKey, trades[0].Quantity, trades[0].Price, trades[0].GrossAmount, trades[0].CashKey, trades[0].SecuritiesKey));

        // Dwie identyczne realizacje tego samego zlecenia - dwie operacje o stabilnych, różnych identyfikatorach.
        Assert.Equal(trades[1].Parts![0].ExternalId + "#2", trades[2].Parts![0].ExternalId);
        // Kupna z rozliczeniem w historii finansowej niosą jego identyfikator - ten sam, który dostaje transakcja odtworzona z samego rozliczenia.
        var fromSettlements = _importer.Parse([BossaSamples.FinanceFile()]).WithDefaultRules(_importer).Transactions
            .Where(t => t.Type == TransactionType.Buy).Select(t => t.ExternalId!).ToList();
        Assert.Equal(fromSettlements, trades.Take(4).Select(t => t.Parts![1].ExternalId));
        Assert.All(trades.Take(4), t => Assert.Equal(ImportedTransaction.CombineIds(t.Parts!.Select(p => p.ExternalId)), t.ExternalId));
        Assert.Null(trades[4].Parts); // sprzedaż bez rozliczenia w pliku

        var sell = trades[4];
        Assert.Equal((TransactionType.Sell, "KGHM", 2m, 320m, 1.25m, "bossa-123-cash-PLN"), (sell.Type, sell.InstrumentKey, sell.Quantity, sell.GrossAmount, sell.Fee, sell.CashKey));
        Assert.Contains(result.Warnings, w => w.Contains("rozliczenia transakcji pominięto", StringComparison.Ordinal));

        var etf = result.Instruments.Single(i => i.Key == "IE00B4L5Y983");
        Assert.Equal(("EUNL", "IE00B4L5Y983", InstrumentType.Etf, "IE"), (etf.Symbol, etf.Isin, etf.Type, etf.Country));
        Assert.Null(etf.Exchange); // giełda nieznana - wyszukiwarka może wskazać notowanie zagraniczne
        var kghm = result.Instruments.Single(i => i.Key == "KGHM");
        Assert.Equal(("KGH", "KGH.WA", "WSE", "PLN", "PL"), (kghm.Symbol, kghm.QuoteSymbol, kghm.Exchange, kghm.Currency, kghm.Country));
        Assert.Equal(["IE00B4L5Y983", "KGHM", "PKNORLEN"], result.Instruments.Select(i => i.Key).Order()); // dopasowane rozliczenia nie dodają instrumentów
    }

    [Fact]
    public void Finance_history_maps_cash_operations_and_gpw_short_names()
    {
        var result = _importer.Parse(BossaSamples.Files()).WithDefaultRules(_importer);
        var cash = result.Transactions.Where(t => t.SecuritiesKey is null && !t.IsUnclassified).OrderBy(t => t.Date).ToList();

        Assert.Equal(
            [(TransactionType.Deposit, 5000m), (TransactionType.Deposit, 1000m), (TransactionType.Dividend, 52.80m), (TransactionType.Fee, 10m),
             (TransactionType.Tax, 5m), (TransactionType.Withdrawal, 200m)],
            cash.Select(t => (t.Type, t.GrossAmount)));
        var orlen = result.Instruments.Single(i => i.Key == cash[2].InstrumentKey);
        Assert.Equal(("PKN", "PKN.WA", "WSE"), (orlen.Symbol, orlen.QuoteSymbol, orlen.Exchange)); // „PKNORLEN” → PKN
        Assert.Equal("bossa-555-cash-PLN", cash[2].CashKey);
        Assert.Equal("Coś nowego", Assert.Single(result.Transactions, t => t.IsUnclassified).SourceLabel); // Windows-1250 odczytany poprawnie
    }

    [Fact]
    public void Without_trade_history_purchases_are_rebuilt_from_settlements_with_commission_from_the_amount()
    {
        var result = _importer.Parse([BossaSamples.FinanceFile()]).WithDefaultRules(_importer);
        var buys = result.Transactions.Where(t => t.Type == TransactionType.Buy).OrderBy(t => t.Date).ToList();

        Assert.Equal(4, buys.Count);
        var kghm = buys[^1];
        Assert.Equal((5m, 150m, 750m, 2.93m), (kghm.Quantity, kghm.Price, kghm.GrossAmount, kghm.Fee));
        var kghmInstrument = result.Instruments.Single(i => i.Key == kghm.InstrumentKey);
        Assert.Equal(("PLKGHM000017", "KGH.WA"), (kghmInstrument.Isin, kghmInstrument.QuoteSymbol));
        Assert.DoesNotContain(result.Warnings, w => w.Contains("rozliczenia transakcji pominięto", StringComparison.Ordinal));
    }

    [Fact]
    public void Settlements_without_a_trade_in_a_partial_trade_history_are_rebuilt_from_the_finance_history()
    {
        // Historia transakcji tylko IKE 555 - rozliczenie KGHM z rachunku 123 nie może zniknąć razem ze skutkiem gotówkowym.
        var ikeOnly = string.Join('\n', BossaSamples.Trades.Split('\n').Where(l => !l.Contains(";123;", StringComparison.Ordinal)));
        var result = _importer.Parse([new ImportFile("bossa_hisPW.csv", System.Text.Encoding.UTF8.GetBytes(ikeOnly)), BossaSamples.FinanceFile()])
            .WithDefaultRules(_importer);

        var buys = result.Transactions.Where(t => t.Type == TransactionType.Buy).OrderBy(t => t.Date).ToList();
        Assert.Equal(4, buys.Count);
        var kghm = buys[^1];
        Assert.Equal(("bossa-123-cash-PLN", 5m, 750m, 2.93m), (kghm.CashKey, kghm.Quantity, kghm.GrossAmount, kghm.Fee));
        Assert.Contains(result.Warnings, w => w.Contains("rachunek 123", StringComparison.Ordinal) && w.Contains("odtworzono", StringComparison.Ordinal));
    }

    [Fact]
    public void Unknown_files_are_rejected()
    {
        Assert.Throws<DomainException>(() => _importer.Parse([new ImportFile("x.csv", "a;b;c\n1;2;3"u8.ToArray())]));
    }
}
