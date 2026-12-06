using System.IO.Compression;
using System.Text;
using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Import.PortfolioPerformance;

namespace FinTeczka.Infrastructure.Tests.Import;

public class PortfolioPerformanceImporterTests
{
    private readonly PortfolioPerformanceImporter _importer = new();

    private ImportParseResult Parse(string xml) => _importer.Parse(Encoding.UTF8.GetBytes(xml));

    private static ImportedTransaction Single(ImportParseResult result, TransactionType type) =>
        Assert.Single(result.Transactions, t => t.Type == type);

    // ---------------------------------------------------------------- XPath (relative) references

    [Fact]
    public void Portfolios_sharing_a_cash_account_become_one_account_with_separate_securities_accounts()
    {
        var xml = PortfolioPerformanceSamples.DeliveryInReferenceCurrency.Replace("""
                </portfolio>
              </portfolios>
            """, """
                </portfolio>
                <portfolio id="31">
                  <uuid>port-2</uuid>
                  <name>Spekulacyjny</name>
                  <isRetired>false</isRetired>
                  <referenceAccount reference="11"/>
                  <transactions id="32"/>
                </portfolio>
              </portfolios>
            """, StringComparison.Ordinal);
        Assert.Contains("port-2", xml, StringComparison.Ordinal);

        var result = Parse(xml);

        var broker = Assert.Single(result.Accounts);
        Assert.Equal(("port-1", "mBank eMakler + Spekulacyjny"), (broker.Key, broker.Name));
        Assert.Equal(["acc-pln"], broker.CashAccounts.Select(c => c.Key));
        Assert.Equal([("port-1", "acc-pln"), ("port-2", "acc-pln")], broker.SecuritiesAccounts.Select(s => (s.Key, s.ReferenceCashKey)));
        Assert.Contains(result.Warnings, w => w.Contains("wspólne konto gotówkowe", StringComparison.Ordinal));
    }

    [Fact]
    public void XPath_style_groups_portfolio_with_its_reference_account_and_keeps_standalone_account_separate()
    {
        var result = Parse(PortfolioPerformanceSamples.XPathStyle);

        Assert.Equal("Portfolio Performance", result.Source);
        Assert.Equal(2, result.Accounts.Count);

        var broker = result.Accounts[0];
        Assert.Equal("port-1", broker.Key);
        Assert.Equal("mBank eMakler", broker.Name);
        Assert.Equal(BrokerKind.MBank, broker.Broker);
        Assert.Equal("PLN", broker.BaseCurrency);
        var cash = Assert.Single(broker.CashAccounts);
        Assert.Equal(new ImportedCashAccount("acc-pln", "mBank PLN", "PLN"), cash);
        var securities = Assert.Single(broker.SecuritiesAccounts);
        Assert.Equal(new ImportedSecuritiesAccount("port-1", "mBank eMakler", "acc-pln"), securities);

        var standalone = result.Accounts[1];
        Assert.Equal("acc:acc-eur", standalone.Key);
        Assert.Equal("Revolut EUR", standalone.Name);
        Assert.Equal(BrokerKind.Revolut, standalone.Broker);
        Assert.Equal("EUR", standalone.BaseCurrency);
        Assert.Equal(new ImportedCashAccount("acc-eur", "Revolut EUR", "EUR"), Assert.Single(standalone.CashAccounts));
        Assert.Empty(standalone.SecuritiesAccounts);
    }

    [Fact]
    public void XPath_style_converts_every_operation_exactly_once()
    {
        var result = Parse(PortfolioPerformanceSamples.XPathStyle);

        Assert.Empty(result.Warnings);
        Assert.Equal(7, result.Transactions.Count);
        Assert.All(result.Transactions, t => Assert.StartsWith("pp:", t.ExternalId));
        Assert.Equal(result.Transactions.Count, result.Transactions.Select(t => t.ExternalId).Distinct().Count());
        Assert.Equal(
            ["pp:p-buy", "pp:p-deliv", "pp:p-sell", "pp:t-dep", "pp:t-div", "pp:t-int", "pp:t-trf-out"],
            result.Transactions.Select(t => t.ExternalId!).Order(StringComparer.Ordinal));

        var deposit = Single(result, TransactionType.Deposit);
        Assert.Equal(new DateTime(2024, 2, 1), deposit.Date);
        Assert.Equal(10_000m, deposit.GrossAmount);
        Assert.Equal("acc-pln", deposit.CashKey);
        Assert.Equal("PLN", deposit.Currency);
    }

    [Fact]
    public void XPath_style_buy_with_forex_gross_value_computes_price_and_fx_rate()
    {
        var buy = Single(Parse(PortfolioPerformanceSamples.XPathStyle), TransactionType.Buy);

        Assert.Equal("pp:p-buy", buy.ExternalId);
        Assert.Equal(new DateTime(2024, 3, 1, 15, 30, 0), buy.Date);
        Assert.Equal("acc-pln", buy.CashKey);
        Assert.Equal("port-1", buy.SecuritiesKey);
        Assert.Equal("sec-aapl", buy.InstrumentKey);
        Assert.Equal(5m, buy.Quantity);
        Assert.Equal(4000m, buy.GrossAmount); // wartość brutto z jednostki GROSS_VALUE (bez prowizji)
        Assert.Equal(10m, buy.Fee);
        Assert.Equal(0m, buy.Tax);
        Assert.Equal(200m, buy.Price); // 1000 USD / 5 szt.
        Assert.Equal("USD", buy.PriceCurrency);
        Assert.Equal(4m, buy.FxRate);
        Assert.Equal("PLN", buy.Currency);
        Assert.Equal("Pierwszy zakup", buy.Note);
    }

    [Fact]
    public void XPath_style_sell_dividend_transfer_interest_and_delivery()
    {
        var result = Parse(PortfolioPerformanceSamples.XPathStyle);

        var sell = Single(result, TransactionType.Sell);
        Assert.Equal("pp:p-sell", sell.ExternalId);
        Assert.Equal(2m, sell.Quantity);
        Assert.Equal(1638m, sell.GrossAmount);
        Assert.Equal(5m, sell.Fee);
        Assert.Equal(210m, sell.Price);
        Assert.Equal(3.9m, sell.FxRate);
        Assert.Equal("acc-pln", sell.CashKey);
        Assert.Equal("port-1", sell.SecuritiesKey);

        var dividend = Single(result, TransactionType.Dividend);
        Assert.Equal("sec-aapl", dividend.InstrumentKey);
        Assert.Equal(12m, dividend.GrossAmount); // kwota netto 10,20 + podatek 1,80
        Assert.Equal(1.8m, dividend.Tax);
        Assert.Equal(3m, dividend.Quantity);
        Assert.Equal("acc-pln", dividend.CashKey);

        // Przelew między kontami w różnych walutach => wymiana walut, zaimportowana raz (mimo dwóch stron w pliku).
        var exchange = Single(result, TransactionType.CurrencyExchange);
        Assert.Equal("pp:t-trf-out", exchange.ExternalId);
        Assert.Equal("acc-pln", exchange.CashKey);
        Assert.Equal("acc-eur", exchange.CounterCashKey);
        Assert.Equal(2000m, exchange.GrossAmount);
        Assert.Equal(465.12m, exchange.CounterAmount);
        Assert.Equal("PLN", exchange.Currency);
        Assert.Equal("EUR", exchange.CounterCurrency);
        Assert.Equal(new DateTime(2024, 6, 3), exchange.Date);
        Assert.DoesNotContain(result.Transactions, t => t.ExternalId == "pp:t-trf-in");

        var interest = Single(result, TransactionType.Interest);
        Assert.Equal(1.5m, interest.GrossAmount);
        Assert.Equal("acc-eur", interest.CashKey);
        Assert.Equal("EUR", interest.Currency);
        Assert.Null(interest.InstrumentKey);

        var delivery = Single(result, TransactionType.DeliveryIn);
        Assert.Equal("pp:p-deliv", delivery.ExternalId);
        Assert.Null(delivery.CashKey);
        Assert.Equal("port-1", delivery.SecuritiesKey);
        Assert.Equal("sec-eunl", delivery.InstrumentKey);
        Assert.Equal(10m, delivery.Quantity);
        Assert.Equal(100m, delivery.Price);
        Assert.Equal(1000m, delivery.GrossAmount);
        Assert.Equal("EUR", delivery.Currency);
        Assert.Equal("EUR", delivery.PriceCurrency);
        Assert.Equal(1m, delivery.FxRate);
    }

    [Fact]
    public void XPath_style_maps_securities_to_instruments()
    {
        var result = Parse(PortfolioPerformanceSamples.XPathStyle);
        Assert.Equal(2, result.Instruments.Count);

        var aapl = result.Instruments.Single(i => i.Key == "sec-aapl");
        Assert.Equal("AAPL", aapl.Symbol);
        Assert.Equal("Apple Inc.", aapl.Name);
        Assert.Equal("USD", aapl.Currency);
        Assert.Equal(InstrumentType.Stock, aapl.Type);
        Assert.Equal("US0378331005", aapl.Isin);
        Assert.Equal("AAPL", aapl.QuoteSymbol);
        Assert.Equal("US", aapl.Country);
        Assert.Equal([(new DateOnly(2024, 3, 1), 179.50m), (new DateOnly(2024, 3, 4), 175.00m)], aapl.Prices!);

        var etf = result.Instruments.Single(i => i.Key == "sec-eunl");
        Assert.Equal("EUNL", etf.Symbol); // sufiks giełdy Yahoo obcięty
        Assert.Equal("EUNL.DE", etf.QuoteSymbol);
        Assert.Equal(InstrumentType.Etf, etf.Type);
        Assert.Equal("IE", etf.Country);
        Assert.Empty(etf.Prices!);
    }

    // ---------------------------------------------------------------- id/reference

    [Fact]
    public void IdReference_style_groups_accounts()
    {
        var result = Parse(PortfolioPerformanceSamples.IdReferenceStyle);

        Assert.Equal(2, result.Accounts.Count);
        var xtb = result.Accounts[0];
        Assert.Equal("port-xtb", xtb.Key);
        Assert.Equal("XTB Akcje", xtb.Name);
        Assert.Equal(BrokerKind.Xtb, xtb.Broker);
        Assert.Equal("PLN", xtb.BaseCurrency);
        Assert.Equal(["acc-xtb"], xtb.CashAccounts.Select(c => c.Key));
        Assert.Equal(new ImportedSecuritiesAccount("port-xtb", "XTB Akcje", "acc-xtb"), Assert.Single(xtb.SecuritiesAccounts));

        var lokata = result.Accounts[1];
        Assert.Equal("acc:acc-lokata", lokata.Key);
        Assert.Equal(BrokerKind.Other, lokata.Broker);
        Assert.Equal(["acc-lokata"], lokata.CashAccounts.Select(c => c.Key));
        Assert.Empty(lokata.SecuritiesAccounts);
    }

    [Fact]
    public void IdReference_style_converts_transactions()
    {
        var result = Parse(PortfolioPerformanceSamples.IdReferenceStyle);

        // Obligacja bez operacji w pliku - pominięta (nie trafia do wspólnego katalogu).
        Assert.Equal(["Pominięto 1 papierów bez operacji w pliku (listy obserwowanych, indeksy porównawcze, papiery wycofane)."], result.Warnings);
        Assert.Equal(
            ["pp:p-buy2", "pp:p-deliv2", "pp:p-sell2", "pp:t-dep2", "pp:t-div2", "pp:t-trf2"],
            result.Transactions.Select(t => t.ExternalId!).Order(StringComparer.Ordinal));

        Assert.Equal(5000m, Single(result, TransactionType.Deposit).GrossAmount);

        var buy = Single(result, TransactionType.Buy);
        Assert.Equal(3m, buy.Quantity);
        Assert.Equal(4860m, buy.GrossAmount);
        Assert.Equal(19.44m, buy.Fee);
        Assert.Equal(400m, buy.Price);
        Assert.Equal("USD", buy.PriceCurrency);
        Assert.Equal(4.05m, buy.FxRate);
        Assert.Equal("sec-msft", buy.InstrumentKey);
        Assert.Equal("acc-xtb", buy.CashKey);
        Assert.Equal("port-xtb", buy.SecuritiesKey);

        // Sprzedaż bez jednostki GROSS_VALUE: brutto = kwota netto + prowizja.
        var sell = Single(result, TransactionType.Sell);
        Assert.Equal(5m, sell.Quantity);
        Assert.Equal(650m, sell.GrossAmount);
        Assert.Equal(3m, sell.Fee);
        Assert.Equal(130m, sell.Price);
        Assert.Equal(1m, sell.FxRate);
        Assert.Equal("PLN", sell.PriceCurrency);
        Assert.Equal("sec-cdr", sell.InstrumentKey);

        var dividend = Single(result, TransactionType.Dividend);
        Assert.Equal(40m, dividend.GrossAmount); // z jednostki GROSS_VALUE
        Assert.Equal(6m, dividend.Tax);
        Assert.Equal(3m, dividend.Quantity);

        var transfer = Single(result, TransactionType.CashTransfer);
        Assert.Equal("pp:t-trf2", transfer.ExternalId);
        Assert.Equal("acc-xtb", transfer.CashKey);
        Assert.Equal("acc-lokata", transfer.CounterCashKey);
        Assert.Equal(1000m, transfer.GrossAmount);
        Assert.Equal(1000m, transfer.CounterAmount);
        Assert.Equal("Na lokatę", transfer.Note);

        var delivery = Single(result, TransactionType.DeliveryIn);
        Assert.Equal(20m, delivery.Quantity);
        Assert.Equal(120m, delivery.Price);
        Assert.Equal(2400m, delivery.GrossAmount);
        Assert.Equal("port-xtb", delivery.SecuritiesKey);
    }

    [Fact]
    public void IdReference_style_maps_security_without_ticker_to_isin_symbol_without_quote_symbol()
    {
        // Obligacja z operacją (inaczej papier bez operacji jest pomijany).
        var result = Parse(PortfolioPerformanceSamples.IdReferenceStyleWithBondDividend);
        Assert.Equal(3, result.Instruments.Count);

        var cdr = result.Instruments.Single(i => i.Key == "sec-cdr");
        Assert.Equal("CDR", cdr.Symbol);
        Assert.Equal("CDR.WA", cdr.QuoteSymbol);
        Assert.Equal("PL", cdr.Country);

        var bond = result.Instruments.Single(i => i.Key == "sec-bond");
        Assert.Equal("PLPKN0000123", bond.Symbol);
        Assert.Null(bond.QuoteSymbol);
        Assert.Equal(InstrumentType.Bond, bond.Type);
        Assert.Equal([(new DateOnly(2024, 5, 31), 101.50m)], bond.Prices!);

        Assert.Equal([(new DateOnly(2024, 5, 2), 400m)], result.Instruments.Single(i => i.Key == "sec-msft").Prices!);
    }

    // ---------------------------------------------------------------- file formats

    [Fact]
    public async Task Zipped_xml_is_supported()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("portfolio.xml");
            await using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            await writer.WriteAsync(PortfolioPerformanceSamples.XPathStyle);
        }

        var bytes = buffer.ToArray();
        Assert.Equal((byte)'P', bytes[0]);
        Assert.Equal((byte)'K', bytes[1]);

        var fromZip = _importer.Parse(bytes);
        Assert.Equal(7, fromZip.Transactions.Count);
        Assert.Equal(2, fromZip.Accounts.Count);

        // Ta sama ścieżka przez interfejs ITransactionImporter (strumień).
        using var stream = new MemoryStream(bytes);
        var viaStream = await _importer.ParseAsync(stream, "portfolio.portfolio");
        Assert.Equal(7, viaStream.Transactions.Count);
    }

    [Fact]
    public void Binary_portfolio_file_is_rejected_with_domain_exception()
    {
        var bytes = Encoding.ASCII.GetBytes("PPPBV1\0\u0001binary-protobuf-content");
        var ex = Assert.Throws<DomainException>(() => _importer.Parse(bytes));
        Assert.Contains("XML", ex.Message);
    }

    [Fact]
    public void Encrypted_portfolio_file_is_rejected_with_domain_exception()
    {
        Assert.Throws<DomainException>(() => _importer.Parse(Encoding.ASCII.GetBytes("PORTFOLIO\u0002encrypted")));
    }

    [Fact]
    public void Xml_without_client_root_is_rejected()
    {
        Assert.Throws<DomainException>(() => Parse("<portfolio><name>x</name></portfolio>"));
    }

    [Fact]
    public void Old_file_versions_use_smaller_price_precision_and_empty_file_produces_warning()
    {
        // Papier z dywidendą (żeby trafił do importu) w pliku starej wersji.
        var withDividend = PortfolioPerformanceSamples.OldVersionPricesOnly.Replace("<accounts/>", """
            <accounts>
                <account>
                  <uuid>acc-usd</uuid>
                  <name>Konto USD</name>
                  <currencyCode>USD</currencyCode>
                  <transactions>
                    <account-transaction>
                      <uuid>t-div</uuid>
                      <date>2015-02-02T00:00</date>
                      <currencyCode>USD</currencyCode>
                      <amount>1000</amount>
                      <security reference="../../../../../securities/security"/>
                      <type>DIVIDENDS</type>
                    </account-transaction>
                  </transactions>
                </account>
              </accounts>
            """, StringComparison.Ordinal);
        var old = Assert.Single(Parse(withDividend).Instruments);
        Assert.Equal([(new DateOnly(2015, 1, 2), 179.50m)], old.Prices!);

        // Bez operacji - papier nie trafia do katalogu, a import ostrzega.
        var result = Parse(PortfolioPerformanceSamples.OldVersionPricesOnly);
        Assert.Empty(result.Instruments);
        Assert.Empty(result.Transactions);
        Assert.Contains(result.Warnings, w => w.Contains("Nie znaleziono transakcji", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.Contains("Pominięto 1 papierów bez operacji", StringComparison.Ordinal));
    }

    [Fact]
    public void Importer_metadata()
    {
        Assert.Equal("portfolio-performance", _importer.Key);
        Assert.False(_importer.IsMock);
        Assert.Contains(".xml", _importer.FileExtensions);
    }
}
