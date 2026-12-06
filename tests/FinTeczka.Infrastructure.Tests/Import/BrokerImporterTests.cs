using System.Text;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Import.Brokers;

namespace FinTeczka.Infrastructure.Tests.Import;

public class GenericCsvImporterTests
{
    private readonly GenericCsvImporter _importer = new();

    private const string SemicolonCsv = """
        Data;Typ;Symbol;Ilość;Cena;Waluta;Kwota;Prowizja;Podatek;Opis;Id
        2025-01-02;Wpłata;;;;PLN;10 000,00;;;Wpłata startowa;1
        2025-01-03;Kupno;PKN.WA;10;62,30;PLN;;3,00;;;2
        2025-02-03;Sprzedaż;pkn.wa;5;65,10;PLN;325,50;3,00;;;3
        03.03.2025;Dywidenda;AAPL;;;usd;12,50;;1,88;;4
        2025-03-04;Odsetki;;;;PLN;1,23;;-0,23;;5
        2025-03-05;Zwrot podatku;;;;PLN;7,00;;;;
        # komentarz
        2025-03-06;Nieznany typ;;;;PLN;1;;;;7
        2025-13-45;Wpłata;;;;PLN;1;;;;8
        """;

    [Fact]
    public void Semicolon_csv_with_polish_type_names_and_decimal_comma_is_parsed()
    {
        var result = _importer.Parse(SemicolonCsv, "moje-konto.csv");

        Assert.Equal("CSV", result.Source);
        Assert.Equal(6, result.Transactions.Count);
        Assert.Equal(
            [TransactionType.Deposit, TransactionType.Buy, TransactionType.Sell, TransactionType.Dividend, TransactionType.Interest, TransactionType.TaxRefund],
            result.Transactions.Select(t => t.Type));

        var deposit = result.Transactions[0];
        Assert.Equal(new DateTime(2025, 1, 2), deposit.Date);
        Assert.Equal(10_000m, deposit.GrossAmount);
        Assert.Equal("csv:1", deposit.ExternalId);
        Assert.Equal("Wpłata startowa", deposit.Note);
        Assert.Equal("csv-cash-PLN", deposit.CashKey);
        Assert.Null(deposit.SecuritiesKey);
        Assert.Null(deposit.InstrumentKey);

        var buy = result.Transactions[1];
        Assert.Equal("PKN.WA", buy.InstrumentKey);
        Assert.Equal(10m, buy.Quantity);
        Assert.Equal(62.30m, buy.Price);
        Assert.Equal(623.00m, buy.GrossAmount); // brak kwoty => ilość × cena
        Assert.Equal(3m, buy.Fee);
        Assert.Equal("csv-sec", buy.SecuritiesKey);
        Assert.Equal("PLN", buy.PriceCurrency);

        var sell = result.Transactions[2];
        Assert.Equal("PKN.WA", sell.InstrumentKey); // symbol normalizowany do wielkich liter
        Assert.Equal(325.50m, sell.GrossAmount);

        var dividend = result.Transactions[3];
        Assert.Equal(new DateTime(2025, 3, 3), dividend.Date);
        Assert.Equal("USD", dividend.Currency);
        Assert.Equal("csv-cash-USD", dividend.CashKey);
        Assert.Equal(12.50m, dividend.GrossAmount);
        Assert.Equal(1.88m, dividend.Tax);
        Assert.Null(dividend.SecuritiesKey);

        Assert.Equal(0.23m, result.Transactions[4].Tax); // znak podatku ignorowany
        // Brak kolumny Id => stabilny skrót wiersza: ponowny import tego samego (albo uzupełnionego) pliku nie dubluje operacji.
        Assert.StartsWith("csv:", result.Transactions[5].ExternalId);
        Assert.Equal(result.Transactions[5].ExternalId, _importer.Parse(SemicolonCsv, "moje-konto.csv").Transactions[5].ExternalId);
    }

    [Fact]
    public void Quoted_fields_and_thousand_separators_are_read_correctly()
    {
        const string comma = "Data,Typ,Symbol,Ilość,Cena,Waluta,Kwota,Prowizja,Podatek,Opis,Id\n"
                             + "2025-01-02,Deposit,,,,USD,\"1,000.00\",,,\"Wpłata, styczeń\",a1\n"
                             + "2025-01-03,Buy,AAPL,10,\"1,185.20\",USD,,,,,a2\n"
                             + "2025-01-04,Deposit,,,,185.20,1,,,,a3\n";
        var fromComma = _importer.Parse(comma, "konto.csv");
        Assert.Equal((1_000m, "Wpłata, styczeń", "csv:a1"), (fromComma.Transactions[0].GrossAmount, fromComma.Transactions[0].Note, fromComma.Transactions[0].ExternalId));
        Assert.Equal((1_185.20m, 11_852m), (fromComma.Transactions[1].Price, fromComma.Transactions[1].GrossAmount));
        Assert.Single(fromComma.Warnings, w => w.Contains("waluta", StringComparison.Ordinal)); // „185.20” to nie waluta

        var semicolon = _importer.Parse("Data;Typ;Symbol;Ilość;Cena;Waluta;Kwota;Prowizja;Podatek;Opis;Id\n2025-01-03;Kupno;AAPL;10;1,185.20;USD;;;;;1", "konto.csv");
        Assert.Equal(1_185.20m, semicolon.Transactions.Single().Price);
        // Ten sam wiersz w polu bez cudzysłowów przesuwa kolumny - ostrzeżenie zamiast złych kwot.
        Assert.Contains(_importer.Parse(comma.Replace("\"1,000.00\"", "1,000.00", StringComparison.Ordinal), "konto.csv").Warnings,
            w => w.Contains("kolumn", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Csv_saved_by_polish_excel_in_windows_1250_keeps_polish_type_names()
    {
        // „Wpłata” i „Sprzedaż” w Windows-1250: ł = 0xB3, ż = 0xBF.
        var bytes = Encoding.Latin1.GetBytes("Data;Typ;Symbol;Ilość;Cena;Waluta;Kwota;Prowizja;Podatek;Opis;Id\r\n"
                                             + "2025-01-02;Wp\u00B3ata;;;;PLN;1000;;;;1\r\n"
                                             + "2025-01-03;Kupno;PKN.WA;10;60;PLN;;;;;2\r\n"
                                             + "2025-01-04;Sprzeda\u00BF;PKN.WA;10;65;PLN;;;;;3\r\n");
        using var stream = new MemoryStream(bytes);

        var result = await _importer.ParseAsync(stream, "excel.csv");

        Assert.Empty(result.Warnings);
        Assert.Equal([TransactionType.Deposit, TransactionType.Buy, TransactionType.Sell], result.Transactions.Select(t => t.Type));
    }

    [Fact]
    public void Bad_rows_produce_warnings_instead_of_failing_the_whole_file()
    {
        var result = _importer.Parse(SemicolonCsv, "moje-konto.csv");

        Assert.Equal(2, result.Warnings.Count);
        Assert.Contains(result.Warnings, w => w.StartsWith("Wiersz 9:", StringComparison.Ordinal) && w.Contains("Nieznany typ", StringComparison.Ordinal));
        Assert.Contains(result.Warnings, w => w.StartsWith("Wiersz 10:", StringComparison.Ordinal) && w.Contains("2025-13-45", StringComparison.Ordinal));
    }

    [Fact]
    public void Account_and_instruments_are_derived_from_rows()
    {
        var result = _importer.Parse(SemicolonCsv, @"moje-konto.csv");

        var account = Assert.Single(result.Accounts);
        Assert.Equal("csv-account", account.Key);
        Assert.Equal("moje-konto", account.Name);
        Assert.Equal(BrokerKind.Other, account.Broker);
        Assert.Equal("PLN", account.BaseCurrency);
        Assert.Equal(["csv-cash-PLN", "csv-cash-USD"], account.CashAccounts.Select(c => c.Key));
        Assert.Equal(["PLN", "USD"], account.CashAccounts.Select(c => c.Currency));
        var sec = Assert.Single(account.SecuritiesAccounts);
        Assert.Equal("csv-sec", sec.Key);
        Assert.Equal("csv-cash-PLN", sec.ReferenceCashKey);

        Assert.Equal(2, result.Instruments.Count);
        var pkn = result.Instruments.Single(i => i.Key == "PKN.WA");
        Assert.Equal("PKN", pkn.Symbol);
        Assert.Equal("PKN.WA", pkn.QuoteSymbol);
        Assert.Equal("WSE", pkn.Exchange);
        Assert.Equal("PL", pkn.Country);
        Assert.Equal("PLN", pkn.Currency);
        Assert.Equal(InstrumentType.Stock, pkn.Type);
        var aapl = result.Instruments.Single(i => i.Key == "AAPL");
        Assert.Equal("AAPL", aapl.Symbol);
        Assert.Equal("USD", aapl.Currency);
        Assert.Null(aapl.Exchange);
    }

    [Fact]
    public async Task Comma_separated_csv_with_english_types_and_decimal_point_is_parsed()
    {
        const string csv = "Data,Typ,Symbol,Ilość,Cena,Waluta,Kwota,Prowizja,Podatek,Opis,Id\r\n"
                           + "2025-01-02,Deposit,,,,USD,1000.00,,,,a1\r\n"
                           + "2025-01-03 15:30,Buy,AAPL,2,185.20,USD,,1.00,,,a2\r\n"
                           + "\"2025-01-04\",\"Sell\",\"AAPL\",\"1\",\"190.5\",\"USD\",\"190.50\",\"1.00\",\"\",\"note\",\"a3\"\r\n";
        using var stream = new MemoryStream(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv)).ToArray());

        var result = await _importer.ParseAsync(stream, "ibkr.csv");

        Assert.Empty(result.Warnings);
        Assert.Equal(3, result.Transactions.Count);
        var buy = result.Transactions[1];
        Assert.Equal(TransactionType.Buy, buy.Type);
        Assert.Equal(new DateTime(2025, 1, 3, 15, 30, 0), buy.Date);
        Assert.Equal(2m, buy.Quantity);
        Assert.Equal(185.20m, buy.Price);
        Assert.Equal(370.40m, buy.GrossAmount);
        Assert.Equal(1m, buy.Fee);
        Assert.Equal("csv:a2", buy.ExternalId);
        Assert.Equal("note", result.Transactions[2].Note);
        Assert.Equal(190.50m, result.Transactions[2].GrossAmount);

        var account = Assert.Single(result.Accounts);
        Assert.Equal("USD", account.BaseCurrency); // brak PLN => pierwsza waluta
        Assert.Equal(["csv-cash-USD"], account.CashAccounts.Select(c => c.Key));
    }

    [Fact]
    public void Empty_file_still_produces_a_default_pln_account()
    {
        var result = _importer.Parse(GenericCsvImporter.Header, "pusty.csv");
        Assert.Empty(result.Transactions);
        var account = Assert.Single(result.Accounts);
        Assert.Equal(["csv-cash-PLN"], account.CashAccounts.Select(c => c.Key));
    }
}

public class MockBrokerImporterTests
{
    public static TheoryData<string> Importers => new() { "xtb-demo", "ibkr-demo", "mbank-demo" };

    private static MockBrokerImporterBase Create(string key) => key switch
    {
        "xtb-demo" => new XtbMockImporter(),
        "ibkr-demo" => new IbkrMockImporter(),
        _ => new MBankMockImporter(),
    };

    [Theory]
    [MemberData(nameof(Importers))]
    public async Task Mock_importer_generates_consistent_demo_data(string key)
    {
        var importer = Create(key);
        var result = await importer.ParseAsync(Stream.Null, "dowolny.csv");

        Assert.True(importer.IsMock);
        Assert.True(result.IsMockData);
        Assert.Equal(key, importer.Key);
        var account = Assert.Single(result.Accounts);
        Assert.Equal(importer.Broker, account.Broker);
        Assert.NotEmpty(result.Transactions);
        Assert.NotEmpty(result.Warnings);
        var cashKeys = account.CashAccounts.Select(c => c.Key).ToHashSet();
        var instrumentKeys = result.Instruments.Select(i => i.Key).ToHashSet();
        Assert.All(result.Transactions, t =>
        {
            Assert.Contains(t.CashKey!, cashKeys);
            Assert.StartsWith($"demo-{key}-", t.ExternalId);
            if (t.InstrumentKey is not null)
            {
                Assert.Contains(t.InstrumentKey, instrumentKeys);
            }

            if (t.Type is TransactionType.Buy or TransactionType.Sell)
            {
                Assert.Equal(decimal.Round(t.Quantity * t.Price, 2), t.GrossAmount);
                Assert.Equal(account.SecuritiesAccounts[0].Key, t.SecuritiesKey);
            }
        });
        Assert.Equal(result.Transactions.Count, result.Transactions.Select(t => t.ExternalId).Distinct().Count());
    }
}
