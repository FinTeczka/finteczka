using System.Text;
using FinTeczka.Application.Import;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Import.Schemas;
using FinTeczka.Infrastructure.Reports;

namespace FinTeczka.Infrastructure.Tests.Import;

/// <summary>Import według schematu użytkownika (Opis.txt pkt 49) - zmyślone pliki.</summary>
public class SchemaImporterTests
{
    /// <summary>Bloki kodu danego języka z instrukcji dla AI, w kolejności (przykłady: CSV, XML, JSON - plik i schemat).</summary>
    internal static List<string> InstructionBlocks(string language)
    {
        var markdown = ImportSchemaInstruction.Markdown;
        var blocks = new List<string>();
        for (var at = markdown.IndexOf("```" + language + "\n", StringComparison.Ordinal); at >= 0;
             at = markdown.IndexOf("```" + language + "\n", at + 1, StringComparison.Ordinal))
        {
            var start = at + language.Length + 4;
            blocks.Add(markdown[start..markdown.IndexOf("\n```", start, StringComparison.Ordinal)]);
        }

        return blocks;
    }

    internal static string InstructionBlock(string language) => InstructionBlocks(language)[0];

    [Fact]
    public void Example_from_the_ai_instruction_imports_as_the_instruction_describes()
    {
        var (schema, errors) = ImportSchemas.Parse(InstructionBlock("json"));
        Assert.Empty(errors);

        var result = new SchemaImporter(schema! with { Id = Guid.NewGuid() }).Parse(Encoding.UTF8.GetBytes(InstructionBlock("csv")), "historia.csv");

        Assert.Empty(result.Warnings);
        // Saldo pominięte ostatnią regułą; dywidenda i odsetki brutto = kwota po podatku + podatek („amountIsNet”).
        Assert.Equal(
        [
            (TransactionType.Deposit, 5_000m, 0m, 0m), (TransactionType.Buy, 625m, 3m, 0m), (TransactionType.Dividend, 40m, 0m, 7.6m),
            (TransactionType.Sell, 350m, 3m, 0m), (TransactionType.Interest, 1.46m, 0m, 0.23m), (TransactionType.Withdrawal, 1_000m, 0m, 0m),
        ], result.Transactions.Select(t => (t.Type, t.GrossAmount, t.Fee, t.Tax)));
        var buy = result.Transactions[1];
        Assert.Equal((new DateTime(2026, 1, 6, 9, 31, 0), "PKN", 10m, 62.5m, "sch-sec"), (buy.Date, buy.InstrumentKey, buy.Quantity, buy.Price, buy.SecuritiesKey));
        var pkn = Assert.Single(result.Instruments);
        Assert.Equal(("PKN.WA", "WSE", "PL", "PLPKN0000018"), (pkn.QuoteSymbol, pkn.Exchange, pkn.Country, pkn.Isin));
        var account = Assert.Single(result.Accounts);
        Assert.Equal(("Przykładowy Dom Maklerski", "PLN"), (account.Name, account.BaseCurrency));
        Assert.Equal(6, result.Transactions.Select(t => t.ExternalId).Distinct().Count());
        Assert.All(result.Transactions, t => Assert.StartsWith("sch:", t.ExternalId, StringComparison.Ordinal));
    }

    [Fact]
    public void Decimal_separator_is_taken_from_the_whole_file_and_a_repeated_number_keeps_both_rows()
    {
        // Schemat bez „decimalSeparator” (instrukcja pozwala go pominąć) i plik z kropką dziesiętną: „1,000” to tysiąc, a nie jeden.
        var example = ImportSchemas.Parse(InstructionBlock("json")).Schema!;
        var schema = example with { Id = Guid.NewGuid(), File = example.File with { DecimalSeparator = null } };
        var header = InstructionBlock("csv").Split('\n')[0];
        var rows = string.Join('\n', header,
            "2026-01-05 10:15;Wpłata;;;;;PLN;1,000;;;W-1;Przelew",
            "2026-01-06 09:31;Kupno;PKN;PLPKN0000018;10;62.50;PLN;-625.00;3.00;;T-1;Zakup",
            // Ten sam numer zlecenia w drugim wierszu (druga realizacja) - oba wiersze zostają, drugi z sufiksem.
            "2026-01-06 09:32;Kupno;PKN;PLPKN0000018;2;62.50;PLN;-125.00;1.00;;T-1;Zakup - druga realizacja");

        var result = new SchemaImporter(schema).Parse(Encoding.UTF8.GetBytes(rows), "historia.csv");

        Assert.Empty(result.Warnings);
        Assert.Equal([(TransactionType.Deposit, 1_000m), (TransactionType.Buy, 625m), (TransactionType.Buy, 125m)],
            result.Transactions.Select(t => (t.Type, t.GrossAmount)));
        Assert.Equal([":W-1", ":T-1", ":T-1#2"], result.Transactions.Select(t => t.ExternalId![t.ExternalId!.LastIndexOf(':')..]));

        // Daty z ukośnikiem: 04/23/2026 rozstrzyga zapis amerykański dla całego pliku - 01/05/2026 to 5 stycznia, a nie 1 maja.
        var us = string.Join('\n', header,
            "01/05/2026 10:15;Wpłata;;;;;PLN;100.00;;;W-2;Przelew",
            "04/23/2026 10:15;Odsetki;;;;;PLN;-1.50;;;O-1;Odsetki od debetu");
        var dated = new SchemaImporter(schema).Parse(Encoding.UTF8.GetBytes(us), "us.csv");
        Assert.Empty(dated.Warnings);
        Assert.Equal([(new DateTime(2026, 1, 5, 10, 15, 0), TransactionType.Deposit), (new DateTime(2026, 4, 23, 10, 15, 0), TransactionType.Fee)],
            dated.Transactions.Select(t => (t.Date, t.Type))); // ujemne odsetki to koszt
    }

    [Fact]
    public void A_row_read_differently_than_by_versions_before_18_11_carries_the_id_they_gave_it()
    {
        // Bez kolumny numeru: identyfikator to skrót odczytanych pól, a od 18.11 przecinek tysięcy i ujemne odsetki czyta się inaczej.
        var example = ImportSchemas.Parse(InstructionBlock("json")).Schema!;
        var schema = example with { Id = Guid.NewGuid(), File = example.File with { DecimalSeparator = null }, Columns = example.Columns with { Id = null } };
        var header = InstructionBlock("csv").Split('\n')[0];
        var rows = string.Join('\n', header,
            "2026-01-05 10:15;Wpłata;;;;;PLN;1,000;;;;Przelew",                                  // dawniej 1 zł
            "2026-01-06 09:31;Kupno;PKN;PLPKN0000018;10;62.50;PLN;-625.00;3.00;;;Zakup",        // bez zmian
            "2026-01-07 10:00;Odsetki;;;;;PLN;-1.50;;;;Odsetki od debetu");                     // dawniej odsetki, teraz opłata

        var result = new SchemaImporter(schema).Parse(Encoding.UTF8.GetBytes(rows), "historia.csv");

        Assert.Equal([TransactionType.Deposit, TransactionType.Buy, TransactionType.Fee], result.Transactions.Select(t => t.Type));
        Assert.Equal([true, false, true], result.Transactions.Select(t => t.LegacyIds is { Count: 1 }));
        Assert.All(result.Transactions.Where(t => t.LegacyIds is not null), t =>
        {
            Assert.NotEqual(t.ExternalId, t.LegacyIds![0]);
            Assert.StartsWith("sch:", t.LegacyIds[0], StringComparison.Ordinal);
        });
    }

    [Fact]
    public void Spreadsheet_header_below_a_title_is_found_and_unrecognized_rows_are_reported_once()
    {
        var bytes = new XlsxWriter()
            .AddSheet("Info", [new object?[] { "Raport" }])
            .AddSheet("Operacje",
            [
                new object?[] { "Historia rachunku 123" },
                new object?[] { "Date", "Action", "Ticker", "Shares", "Price", "Ccy", "Total", "Commission" },
                new object?[] { "03.02.2026 14:30", "Market buy", "AAPL", 2m, 200m, "USD", -400m, 1m }, // data tekstem w komórce
                new object?[] { new DateTime(2026, 2, 4), "Deposit", null, null, null, "USD", 1_000m, null },
                new object?[] { new DateTime(2026, 2, 5), "Card cashback", null, null, null, "USD", 1.5m, null },
                new object?[] { new DateTime(2026, 2, 6), "Card cashback", null, null, null, "USD", 2.5m, null },
                new object?[] { "Total", null, null, null, null, null, 604m, null },
            ]).Save();
        var schema = new ImportSchema
        {
            Id = Guid.NewGuid(),
            Name = "Broker USA",
            File = new ImportSchemaFile { Type = "spreadsheet", Sheet = "Operacje", SkipRowsMatching = ["^Total"] },
            Columns = new ImportSchemaColumns
            {
                Date = "Date", Type = "Action", Symbol = "Ticker", Quantity = "Shares", Price = "Price", Currency = "Ccy", Amount = "Total", Fee = "Commission",
            },
            Types = [new() { Matches = "buy$", Type = ImportSchemaTypes.Buy }, new() { Is = "deposit", Type = ImportSchemaTypes.Deposit }],
            Account = new ImportSchemaAccount { BaseCurrency = "USD" },
        };
        Assert.Empty(ImportSchemas.Validate(schema));

        var result = new SchemaImporter(schema).Parse(bytes, "report.xlsx");

        Assert.Equal([(TransactionType.Buy, 400m, 1m, "USD"), (TransactionType.Deposit, 1_000m, 0m, "USD")],
            result.Transactions.Select(t => (t.Type, t.GrossAmount, t.Fee, t.Currency)));
        Assert.Equal(new DateTime(2026, 2, 3, 14, 30, 0), result.Transactions[0].Date);
        Assert.Equal("Nie rozpoznano rodzaju operacji „Card cashback” (2 wiersze) - dodaj regułę w „types” albo pomiń te wiersze regułą „Skip”.",
            Assert.Single(result.Warnings));
        Assert.Equal("AAPL", Assert.Single(result.Instruments).QuoteSymbol); // bez końcówki giełdy w schemacie
    }

    [Fact]
    public void Missing_columns_and_bad_rows_are_explained()
    {
        var schema = ImportSchemas.Parse(InstructionBlock("json")).Schema! with { Id = Guid.NewGuid() };
        var csv = "Data;Rodzaj;Instrument;Ilość;Kurs;Waluta;Wartość\n2026-01-05 10:15;Wpłata;;;;PLN;100";
        var missing = Assert.Throws<DomainException>(() => new SchemaImporter(schema).Parse(Encoding.UTF8.GetBytes(csv), "x.csv"));
        Assert.Contains("„ISIN”", missing.Message, StringComparison.Ordinal);

        var header = InstructionBlock("csv").Split('\n')[0];
        var rows = string.Join('\n', header,
            "2026-13-05;Wpłata;;;;;PLN;100,00;;;W-9;nieistniejący miesiąc",
            "2026-01-06 09:31;Kupno;;;10;62,50;PLN;-625,00;3,00;;T-9;bez waloru",
            "2026-01-07 09:31;Wpłata;;;;;XX;100,00;;;W-10;zła waluta");
        var result = new SchemaImporter(schema).Parse(Encoding.UTF8.GetBytes(rows), "x.csv");

        Assert.Empty(result.Transactions);
        Assert.Equal(
        [
            "Wiersz 2: nieprawidłowa data „2026-13-05” - dopisz jej format w „file.dateFormats”",
            "Wiersz 3: brak symbolu ani ISIN waloru",
            "Wiersz 4: nieprawidłowa waluta „XX”",
        ], result.Warnings);
    }

    [Fact]
    public void Schema_from_an_ai_answer_is_read_from_a_code_block_with_comments_and_checked()
    {
        const string answer = """
            Oto schemat dla Twojego pliku:
            ```json
            {
              "format": "finteczka-import-schema", "version": 1, "name": "X", // za krótka nazwa
              "file": { "type": "csv" },
              "columns": { "date": "D" },
              "types": [ { "is": "A", "type": "Deposit" }, { "matches": "(", "type": "Kup" } ],
            }
            ```
            """;

        var (schema, errors) = ImportSchemas.Parse(answer);

        Assert.NotNull(schema);
        Assert.Collection(errors,
            e => Assert.StartsWith("„name”", e, StringComparison.Ordinal),
            e => Assert.StartsWith("„types” 1: warunek bez kolumny", e, StringComparison.Ordinal),
            e => Assert.StartsWith("„types” 2: nieznany rodzaj „Kup”", e, StringComparison.Ordinal),
            e => Assert.StartsWith("„types” 2: warunek bez kolumny", e, StringComparison.Ordinal),
            e => Assert.StartsWith("„types 2”: nieprawidłowe wyrażenie regularne", e, StringComparison.Ordinal),
            e => Assert.StartsWith("Wpłaty, wypłaty, odsetki, opłaty i podatki wymagają kolumny „amount”", e, StringComparison.Ordinal));
        Assert.Equal(["To nie jest schemat JSON - brak obiektu { … }."], ImportSchemas.Parse("Nie umiem pomóc.").Errors);
    }

    [Fact]
    public void Nulls_in_an_ai_answer_count_as_omitted_values()
    {
        var json = InstructionBlock("json")
            .Replace("\"dateFormats\": [\"yyyy-MM-dd HH:mm\"]", "\"dateFormats\": null, \"rows\": null, \"skipRowsMatching\": null, \"sheet\": null", StringComparison.Ordinal)
            .Replace("{ \"type\": \"Skip\" }", "{ \"type\": \"Skip\" }, null", StringComparison.Ordinal);

        var (schema, errors) = ImportSchemas.Parse(json);

        Assert.Empty(errors);
        var result = new SchemaImporter(schema! with { Id = Guid.NewGuid() }).Parse(Encoding.UTF8.GetBytes(InstructionBlock("csv")), "historia.csv");
        Assert.Equal(6, result.Transactions.Count); // daty w popularnym formacie bez „dateFormats”
        var unnamed = InstructionBlock("json").Replace("\"name\": \"Przykładowy Dom Maklerski - historia operacji\"", "\"name\": null", StringComparison.Ordinal);
        Assert.StartsWith("„name”", Assert.Single(ImportSchemas.Parse(unnamed).Errors), StringComparison.Ordinal);
    }

    [Fact]
    public void Xml_example_from_the_ai_instruction_imports_trades_and_cash_from_two_sections()
    {
        var (schema, errors) = ImportSchemas.Parse(InstructionBlocks("json")[1]);
        Assert.Empty(errors);
        var id = Guid.NewGuid();

        var result = new SchemaImporter(schema! with { Id = id }).Parse(Encoding.UTF8.GetBytes(InstructionBlock("xml")), "wyciag.xml");

        Assert.Empty(result.Warnings); // wymiana walut pominięta regułą
        Assert.Equal(
        [
            (TransactionType.Buy, 1_852m, 1m, 0m), (TransactionType.Sell, 760m, 1m, 0m), (TransactionType.Deposit, 5_000m, 0m, 0m),
            (TransactionType.Dividend, 2.40m, 0m, 0.36m), (TransactionType.Interest, 0.85m, 0m, 0m), (TransactionType.Fee, 10m, 0m, 0m),
        ], result.Transactions.Select(t => (t.Type, t.GrossAmount, t.Fee, t.Tax)));
        // Kupno i sprzedaż ze znaku liczby sztuk; data w UTC → czas polski (zimą +1 h), waluta z elementu głównego, opis z elementu podrzędnego.
        Assert.Equal((new DateTime(2026, 1, 5, 16, 31, 2), 10m), (result.Transactions[0].Date, result.Transactions[0].Quantity));
        Assert.Equal((new DateTime(2026, 2, 10, 17, 5, 44), 4m, 190m), (result.Transactions[1].Date, result.Transactions[1].Quantity, result.Transactions[1].Price));
        Assert.Equal(new DateTime(2026, 1, 2), result.Transactions[2].Date);
        Assert.All(result.Transactions, t => Assert.Equal("USD", t.Currency));
        Assert.Equal(["Wire transfer", "AAPL cash dividend", "Market data"], result.Transactions.Where(t => t.Note is not null).Select(t => t.Note));
        Assert.Equal($"sch:{id.ToString("N")[..8]}:T-1001", result.Transactions[0].ExternalId);
        var apple = Assert.Single(result.Instruments);
        Assert.Equal(("AAPL", "Apple Inc.", "US", "USD"), (apple.QuoteSymbol, apple.Name, apple.Country, apple.Currency));
        Assert.Equal("USD", Assert.Single(result.Accounts).BaseCurrency);
    }

    [Fact]
    public void Json_example_from_the_ai_instruction_imports_unix_dates_nested_fields_and_the_parent_currency()
    {
        var blocks = InstructionBlocks("json");
        var (schema, errors) = ImportSchemas.Parse(blocks[3]);
        Assert.Empty(errors);

        var result = new SchemaImporter(schema! with { Id = Guid.NewGuid() }).Parse(Encoding.UTF8.GetBytes(blocks[2]), "export.json");

        Assert.Empty(result.Warnings);
        Assert.Equal(
        [
            (TransactionType.Deposit, 3_000m, 0m, 0m), (TransactionType.Buy, 1_150.50m, 1m, 0m), (TransactionType.Sell, 482.60m, 1m, 0m),
            (TransactionType.Dividend, 11m, 0m, 2.2m), (TransactionType.Withdrawal, 500m, 0m, 0m),
        ], result.Transactions.Select(t => (t.Type, t.GrossAmount, t.Fee, t.Tax)));
        // Milisekundy od 1970 r. (UTC) → czas polski.
        Assert.Equal(
        [
            new DateTime(2026, 1, 2, 11, 0, 0), new DateTime(2026, 1, 5, 10, 30, 0), new DateTime(2026, 1, 20, 10, 35, 0),
            new DateTime(2026, 2, 12, 9, 0, 0), new DateTime(2026, 2, 20, 13, 0, 0),
        ], result.Transactions.Select(t => t.Date));
        Assert.All(result.Transactions, t => Assert.Equal("EUR", t.Currency));
        var sap = Assert.Single(result.Instruments);
        Assert.Equal(("SAP.DE", "XETRA", "DE", "SAP SE"), (sap.QuoteSymbol, sap.Exchange, sap.Country, sap.Name));
    }

    [Fact]
    public void Xml_with_a_dtd_is_rejected_and_xpath_errors_are_explained()
    {
        var schema = ImportSchemas.Parse(InstructionBlocks("json")[1]).Schema! with { Id = Guid.NewGuid() };
        const string bomb = """
            <?xml version="1.0"?>
            <!DOCTYPE lolz [<!ENTITY lol "lol"><!ENTITY lol2 "&lol;&lol;&lol;&lol;&lol;&lol;&lol;&lol;">]>
            <Statement currency="USD"><Trades><Trade date="2026-01-05" symbol="&lol2;" quantity="1" price="1"/></Trades></Statement>
            """;
        var dtd = Assert.Throws<DomainException>(() => new SchemaImporter(schema).Parse(Encoding.UTF8.GetBytes(bomb), "x.xml"));
        Assert.StartsWith("Plik nie jest poprawnym XML", dtd.Message, StringComparison.Ordinal);

        var empty = Assert.Throws<DomainException>(() => new SchemaImporter(schema).Parse(Encoding.UTF8.GetBytes("<Report/>"), "x.xml"));
        Assert.StartsWith("W pliku nie ma elementów wskazanych w „file.rows”", empty.Message, StringComparison.Ordinal);

        var variable = schema with { Columns = schema.Columns with { Note = "$note" } };
        Assert.StartsWith("„columns”: nieprawidłowe wyrażenie XPath „$note”", Assert.Single(ImportSchemas.Validate(variable)), StringComparison.Ordinal);
        var runtime = Assert.Throws<DomainException>(() => new SchemaImporter(variable).Parse(Encoding.UTF8.GetBytes(InstructionBlock("xml")), "x.xml"));
        Assert.StartsWith("Wyrażenie XPath „$note” nie działa", runtime.Message, StringComparison.Ordinal);

        var invalid = schema with { File = schema.File with { Rows = ["count(//Trade)", "//Trade["] }, Columns = schema.Columns with { Symbol = "@symbol)" } };
        Assert.Collection(ImportSchemas.Validate(invalid),
            e => Assert.Equal("„file.rows”: „count(//Trade)” musi wskazywać elementy (np. „//Trade”).", e),
            e => Assert.StartsWith("„file.rows”: nieprawidłowe wyrażenie XPath „//Trade[”", e, StringComparison.Ordinal),
            e => Assert.StartsWith("„columns”: nieprawidłowe wyrażenie XPath „@symbol)”", e, StringComparison.Ordinal));
    }

    [Fact]
    public void Xml_namespaces_are_ignored_and_the_element_name_decides_the_type()
    {
        const string xml = """
            <?xml version="1.0" encoding="windows-1250"?>
            <r:Report xmlns:r="urn:example:report" xmlns="urn:example:ops">
              <Account ccy="PLN">
                <Buy when="05.01.2026 10:00"><Ticker>CDR</Ticker><Shares>2</Shares><Price>250,00</Price></Buy>
                <Sell when="06.01.2026 11:00"><Ticker>CDR</Ticker><Shares>1</Shares><Price>260,00</Price></Sell>
                <Transfer when="04.01.2026 09:00" note="Wpłata własna"><Value>1 000,00</Value></Transfer>
                <Bonus when="07.01.2026 12:00"><Value>5,00</Value></Bonus>
              </Account>
            </r:Report>
            """;
        var schema = new ImportSchema
        {
            Id = Guid.NewGuid(),
            Name = "Raport XML",
            File = new ImportSchemaFile { Type = "xml", Rows = ["//Account/*"], DecimalSeparator = ",", DateFormats = ["dd.MM.yyyy HH:mm"] },
            Columns = new ImportSchemaColumns
            {
                Date = "@when", Type = "#element", Symbol = "Ticker", Quantity = "Shares", Price = "Price", Amount = "Value", Currency = "../@ccy",
                Note = "@note",
            },
            Types = [new() { Is = "Buy", Type = ImportSchemaTypes.Buy }, new() { Is = "Sell", Type = ImportSchemaTypes.Sell }, new() { Is = "Transfer", Type = ImportSchemaTypes.Deposit }],
        };
        Assert.Empty(ImportSchemas.Validate(schema));

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var result = new SchemaImporter(schema).Parse(Encoding.GetEncoding(1250).GetBytes(xml), "raport.xml");

        Assert.Equal([(TransactionType.Buy, 500m), (TransactionType.Sell, 260m), (TransactionType.Deposit, 1_000m)],
            result.Transactions.Select(t => (t.Type, t.GrossAmount)));
        Assert.Equal("Wpłata własna", result.Transactions[2].Note);
        Assert.All(result.Transactions, t => Assert.Equal("PLN", t.Currency));
        Assert.Equal("Nie rozpoznano rodzaju operacji „Bonus” (1 element) - dodaj regułę w „types” albo pomiń te elementy regułą „Skip”.",
            Assert.Single(result.Warnings));
    }

    [Fact]
    public void Json_lists_are_found_by_name_anywhere_or_at_the_root_and_buy_or_sell_can_follow_the_amount_sign()
    {
        const string nested = """
            {
              "meta": { "export": {
                "buys": [ { "d": "2026-03-02T10:00:00+01:00", "sym": "MSFT", "n": 3, "px": 400.5 } ],
                "sells": [ { "d": "2026-03-03T10:00:00Z", "sym": "MSFT", "n": 1, "px": 410 } ],
              } }, // przecinki na końcu i komentarze jak w plikach pisanych ręcznie
            }
            """;
        var schema = new ImportSchema
        {
            Id = Guid.NewGuid(),
            Name = "Aplikacja JSON",
            File = new ImportSchemaFile { Type = "json", Rows = ["..buys", "//sells"] },
            Columns = new ImportSchemaColumns { Date = "d", Type = "#element", Symbol = "sym", Quantity = "n", Price = "px" },
            Types = [new() { Is = "buys", Type = ImportSchemaTypes.Buy }, new() { Is = "sells", Type = ImportSchemaTypes.Sell }],
            Account = new ImportSchemaAccount { BaseCurrency = "USD" },
        };
        Assert.Empty(ImportSchemas.Validate(schema));

        var result = new SchemaImporter(schema).Parse(Encoding.UTF8.GetBytes(nested), "a.json");

        Assert.Equal(
            [(TransactionType.Buy, 3m, 1_201.5m, new DateTime(2026, 3, 2, 10, 0, 0)), (TransactionType.Sell, 1m, 410m, new DateTime(2026, 3, 3, 11, 0, 0))],
            result.Transactions.Select(t => (t.Type, t.Quantity, t.GrossAmount, t.Date)));

        const string root = """[ { "d": "2026-03-04", "sym": "MSFT", "n": 2, "px": 405, "amt": -810 }, { "d": "2026-03-05", "sym": "MSFT", "n": 2, "px": 406, "amt": 812 }, { "d": "2026-03-06", "sym": "MSFT", "n": 2, "px": 406, "amt": 0 } ]""";
        var flat = schema with
        {
            File = schema.File with { Rows = ["$"] },
            Columns = schema.Columns with { Type = null, Amount = "amt" },
            Types = [new() { Type = ImportSchemaTypes.BuyOrSellByAmount }],
        };
        Assert.Empty(ImportSchemas.Validate(flat));
        Assert.Contains("„BuyOrSellByAmount” wymaga kolumny „amount” (kwota ze znakiem).",
            ImportSchemas.Validate(flat with { Columns = flat.Columns with { Amount = null } }));

        var flatResult = new SchemaImporter(flat).Parse(Encoding.UTF8.GetBytes(root), "b.json");

        Assert.Equal([(TransactionType.Buy, 810m), (TransactionType.Sell, 812m)], flatResult.Transactions.Select(t => (t.Type, t.GrossAmount)));
        Assert.Equal("Element 3: bez kwoty ze znakiem nie wiadomo, czy to kupno, czy sprzedaż", Assert.Single(flatResult.Warnings));
    }
}
