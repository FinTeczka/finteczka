using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using System.Xml.XPath;
using FinTeczka.Application.Common;
using FinTeczka.Application.Import;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Import.Common;

namespace FinTeczka.Infrastructure.Import.Schemas;

public sealed class SchemaImporterFactory : IImportSchemaImporterFactory
{
    public ITransactionImporter Create(ImportSchema schema) => new SchemaImporter(schema);
}

/// <summary>
/// Import według schematu użytkownika (Opis.txt pkt 49): wiersze CSV albo arkusza, elementy XML albo obiekty JSON → operacje FinTeczka według
/// kolumn, reguł rodzaju i formatów ze schematu. XML i JSON zamieniają się najpierw w tabelę z kolumnami schematu (jeden element - jeden wiersz),
/// dalej wszystko działa jak dla CSV. Wiersze z błędem albo bez pasującej reguły trafiają do ostrzeżeń podglądu, nie do zapisu.
/// </summary>
public sealed class SchemaImporter(ImportSchema schema) : ITransactionImporter
{
    /// <summary>Formaty dat bez schematu - także zapis arkusza z <see cref="SpreadsheetReader"/> („yyyy-MM-dd[ HH:mm:ss]”) i ISO z JSON/XML.</summary>
    private static readonly string[] DefaultDateFormats =
    [
        "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-ddTHH:mm:ssK", "yyyy-MM-ddTHH:mm:ss.FFFFFFF",
        "yyyy-MM-ddTHH:mm:ss.FFFFFFFK", "yyyy/MM/dd", "dd.MM.yyyy HH:mm:ss", "dd.MM.yyyy HH:mm", "dd.MM.yyyy", "dd-MM-yyyy", "dd/MM/yyyy",
    ];

    private const string UnixSeconds = "unix";
    private const string UnixMilliseconds = "unixms";
    /// <summary>Najpóźniejsza data uniksowa w milisekundach (rok 2286) - dalej to raczej inna liczba niż data.</summary>
    private const decimal MaxUnixMilliseconds = 10_000_000_000_000m;
    /// <summary>Najwięcej znaków pliku XML po rozkodowaniu (plik do importu ma najwyżej 50 MB).</summary>
    private const long MaxXmlCharacters = 100_000_000;

    private static readonly char[] Delimiters = [';', ',', '\t', '|'];
    private static readonly CultureInfo Pl = CultureInfo.GetCultureInfo("pl-PL");
    private static readonly TimeZoneInfo Zone = AppClock.ResolveZone();
    private static readonly JsonDocumentOptions JsonOptions = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 128 };

    /// <summary>XML z deklaracją kodowania „windows-1250” albo „iso-8859-2” (polskie instytucje) - strony kodowe spoza UTF.</summary>
    static SchemaImporter() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public string Key => ImportSchemaService.ImporterKey(schema.Id);
    public string DisplayName => schema.Name;
    public string Description => schema.Description ?? $"Schemat importu użytkownika - plik {ImportSchemas.FileLabel(schema.File)}.";
    public BrokerKind Broker => ImportSchemas.Broker(schema);
    public IReadOnlyList<string> FileExtensions => ImportSchemas.Kind(schema.File) switch
    {
        "spreadsheet" => [".xlsx", ".xls"],
        "xml" => [".xml"],
        "json" => [".json"],
        _ => [".csv", ".txt"],
    };

    public bool IsMock => false;
    public bool SupportsMultipleFiles => true;

    /// <summary>Identyfikatory operacji z tego schematu - inny schemat (inny broker) z tym samym numerem w pliku nie jest duplikatem.</summary>
    private string IdPrefix => "sch:" + schema.Id.ToString("N")[..8] + ":";

    public async Task<ImportParseResult> ParseAsync(Stream content, string fileName, CancellationToken ct = default)
    {
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, ct);
        return Parse(buffer.ToArray(), fileName);
    }

    public ImportParseResult Parse(byte[] bytes, string fileName)
    {
        var kind = ImportSchemas.Kind(schema.File);
        var structured = ImportSchemas.IsStructured(schema.File);
        var spreadsheet = !structured && SpreadsheetReader.IsSpreadsheet(bytes);
        if (kind == "spreadsheet" && !spreadsheet)
        {
            throw new DomainException("Schemat opisuje arkusz Excela (.xlsx albo .xls), a ten plik nim nie jest.");
        }

        var rows = kind switch
        {
            "xml" => XmlRows(bytes),
            "json" => JsonRows(bytes),
            _ => spreadsheet ? SheetRows(bytes) : CsvRows(bytes),
        };
        var headerIndex = structured ? 0 : FindHeader(rows) ?? throw new DomainException(
            $"Nie znaleziono wiersza nagłówka z kolumnami: {string.Join(", ", Required().Select(h => $"„{h}”"))}. Sprawdź nazwy kolumn w schemacie.");
        var columns = Columns(rows[headerIndex]);
        var rules = schema.Types.Select(r => new Rule(r, r.Matches is { } m ? ImportSchemas.Pattern(m) : null,
            r.Matches is null && r.Is is null ? null : columns.Index(r.Column ?? schema.Columns.Type!))).ToList();
        var skips = schema.File.SkipRowsMatching.Select(ImportSchemas.Pattern).ToList();
        var headerText = string.Join(" | ", rows[headerIndex]);
        // Liczby z komórek arkusza, JSON i XML (chyba że schemat mówi o przecinku) są w zapisie niezależnym od kultury; w CSV - jak w pliku.
        var invariantNumbers = spreadsheet || kind == "json" || kind == "xml" && schema.File.DecimalSeparator != ",";
        // CSV bez separatora w schemacie: separator rozpoznany z liczb całego pliku, a nie z każdej wartości osobno - „1,000” w pliku
        // z kropką dziesiętną to tysiąc, nie jeden.
        var separator = schema.File.DecimalSeparator ?? (invariantNumbers ? null : DetectSeparator(rows.Skip(headerIndex + 1), columns));
        var dateFormats = DateFormats(rows.Skip(headerIndex + 1), columns);
        string RowLabel(int index) => structured ? $"Element {index}" : $"Wiersz {index + 1}";

        var result = new ImportParseResult { Source = schema.Name, ExternalIdsScopedToAccount = true };
        var currencies = new HashSet<string>(StringComparer.Ordinal) { Currencies.Normalize(schema.Account.BaseCurrency) };
        var instruments = new Dictionary<string, ImportedInstrument>(StringComparer.OrdinalIgnoreCase);
        var unrecognized = new Dictionary<string, int>(StringComparer.CurrentCultureIgnoreCase);
        var ids = new RowIds();
        var legacyIds = new RowIds();
        for (var r = headerIndex + 1; r < rows.Count; r++)
        {
            var row = rows[r];
            var joined = string.Join(" | ", row);
            if (row.All(string.IsNullOrWhiteSpace) || !structured && joined == headerText)
            {
                continue; // pusty wiersz albo nagłówek powtórzony w kolejnej sekcji pliku
            }

            try
            {
                if (skips.Any(p => p.IsMatch(joined)))
                {
                    continue;
                }

                var rule = rules.FirstOrDefault(x => x.Applies(row));
                if (rule is null)
                {
                    var label = schema.Columns.Type is { } typeColumn ? columns.Cell(row, typeColumn) : string.Empty;
                    var key = label.Length > 0 ? label : joined;
                    unrecognized[key] = unrecognized.GetValueOrDefault(key) + 1;
                    continue;
                }

                if (rule.Definition.Type == ImportSchemaTypes.Skip)
                {
                    continue;
                }

                var transaction = Transaction(row, rule.Definition.Type, columns, ids, legacyIds, invariantNumbers, separator, dateFormats, instruments);
                currencies.Add(transaction.Currency);
                result.Transactions.Add(transaction);
            }
            catch (Exception ex) when (ex is FormatException or DomainException or RegexMatchTimeoutException)
            {
                result.Warnings.Add($"{RowLabel(r)}: {(ex is RegexMatchTimeoutException ? "wyrażenie regularne ze schematu działa zbyt długo" : ex.Message)}");
            }
        }

        foreach (var (label, count) in unrecognized.OrderByDescending(u => u.Value))
        {
            result.Warnings.Add($"Nie rozpoznano rodzaju operacji „{label}” ({Count(count, structured)}) - dodaj regułę w „types” albo pomiń te "
                                + $"{(structured ? "elementy" : "wiersze")} regułą „Skip”.");
        }

        var cash = currencies.Order(StringComparer.Ordinal).Select(c => new ImportedCashAccount("sch-cash-" + c, "Środki " + c, c)).ToList();
        var baseCurrency = Currencies.Normalize(schema.Account.BaseCurrency);
        result.Accounts.Add(new ImportedBrokerAccount("sch-account", schema.Account.Name ?? schema.Name, Broker, baseCurrency, cash,
            [new ImportedSecuritiesAccount("sch-sec", "Papiery wartościowe", "sch-cash-" + baseCurrency)]));
        result.Instruments.AddRange(instruments.Values);
        return result;
    }

    private ImportedTransaction Transaction(string[] row, string kind, ColumnMap columns, RowIds ids, RowIds legacyIds, bool invariantNumbers, string? separator,
        string[] dateFormats, Dictionary<string, ImportedInstrument> instruments)
    {
        string? Text(string? column) => column is null ? null : columns.Cell(row, column) is { Length: > 0 } value ? value : null;
        decimal? Number(string? column) =>
            Text(column) is { } value ? ParseNumber(value, invariantNumbers, separator) ?? throw new FormatException($"nieprawidłowa liczba „{value}”") : null;

        var date = ParseDate(Text(schema.Columns.Date) ?? throw new FormatException("brak daty"), Text(schema.Columns.Time), dateFormats);
        var currency = Text(schema.Columns.Currency) is { } code ? Currency(code) : Currencies.Normalize(schema.Account.BaseCurrency);
        var amount = Number(schema.Columns.Amount);
        var signedQuantity = Number(schema.Columns.Quantity) ?? 0m;
        var quantity = Math.Abs(signedQuantity);
        var price = Math.Abs(Number(schema.Columns.Price) ?? 0m);
        var fee = Math.Abs(Number(schema.Columns.Fee) ?? 0m);
        var tax = Math.Abs(Number(schema.Columns.Tax) ?? 0m);
        var type = kind switch
        {
            ImportSchemaTypes.Buy => TransactionType.Buy,
            ImportSchemaTypes.Sell => TransactionType.Sell,
            ImportSchemaTypes.BuyOrSell => signedQuantity switch
            {
                > 0 => TransactionType.Buy,
                < 0 => TransactionType.Sell,
                _ => throw new FormatException("brak liczby sztuk"),
            },
            // Zapłata - kupno, wpływ - sprzedaż.
            ImportSchemaTypes.BuyOrSellByAmount => amount switch
            {
                < 0 => TransactionType.Buy,
                > 0 => TransactionType.Sell,
                _ => throw new FormatException("bez kwoty ze znakiem nie wiadomo, czy to kupno, czy sprzedaż"),
            },
            ImportSchemaTypes.Deposit => TransactionType.Deposit,
            ImportSchemaTypes.Withdrawal => TransactionType.Withdrawal,
            ImportSchemaTypes.DepositOrWithdrawal => (amount ?? throw new FormatException("brak kwoty")) >= 0 ? TransactionType.Deposit : TransactionType.Withdrawal,
            ImportSchemaTypes.Dividend => TransactionType.Dividend,
            // Odsetki z ujemną kwotą (odsetki od debetu) to koszt - jak w regule „odsetki / opłata wg znaku kwoty”, a nie przychód.
            ImportSchemaTypes.Interest => amount < 0 ? TransactionType.Fee : TransactionType.Interest,
            ImportSchemaTypes.Fee => TransactionType.Fee,
            ImportSchemaTypes.Tax => TransactionType.Tax,
            _ => TransactionType.TaxRefund,
        };

        var symbol = Text(schema.Columns.Symbol)?.ToUpperInvariant();
        var isin = Text(schema.Columns.Isin)?.ToUpperInvariant();
        var instrumentKey = symbol ?? isin;
        var trade = type is TransactionType.Buy or TransactionType.Sell;
        if ((trade || type == TransactionType.Dividend) && instrumentKey is null)
        {
            throw new FormatException("brak symbolu ani ISIN waloru");
        }

        if (trade && quantity == 0)
        {
            throw new FormatException("brak liczby sztuk");
        }

        var priceCurrency = Text(schema.Columns.PriceCurrency) is { } p ? Currency(p) : currency;
        var value = Math.Round(quantity * price, 2);
        // Kupno i sprzedaż: wartość z ilości i ceny; w innej walucie ceny niż rachunku - kwota z pliku, a kurs z ich ilorazu.
        var foreign = trade && priceCurrency != currency && amount is { } total && total != 0 && value > 0;
        var gross = trade
            ? foreign ? Math.Abs(amount!.Value) : price > 0 ? value : Math.Abs(amount ?? 0m)
            : Math.Abs(amount ?? throw new FormatException("brak kwoty"));
        if (schema.AmountIsNet && type is TransactionType.Dividend or TransactionType.Interest)
        {
            gross += tax;
        }

        if (instrumentKey is not null && (trade || type == TransactionType.Dividend) && !instruments.ContainsKey(instrumentKey))
        {
            var suffix = schema.Instruments.QuoteSuffix;
            instruments[instrumentKey] = new ImportedInstrument(instrumentKey, symbol ?? isin!, Text(schema.Columns.Name) ?? symbol ?? isin!, priceCurrency,
                Enum.Parse<InstrumentType>(schema.Instruments.Type, ignoreCase: true), isin,
                symbol is null ? null : suffix is { Length: > 0 } && !symbol.Contains('.', StringComparison.Ordinal) ? symbol + suffix.ToUpperInvariant() : symbol,
                schema.Instruments.Exchange, schema.Instruments.Country ?? (isin is { Length: >= 2 } ? isin[..2] : null));
        }

        var hash = CsvTools.Hash(date, type, instrumentKey, quantity, price, currency, amount, fee, tax);
        var legacy = Text(schema.Columns.Id) is null ? LegacyHash(Text, kind, type, invariantNumbers, instrumentKey, currency) is { } old ? legacyIds.Next(old) : null : null;
        var externalId = ids.Next(Text(schema.Columns.Id) ?? hash);
        return new ImportedTransaction
        {
            // Bez kolumny numeru - stabilny skrót wiersza, żeby ponowny import pliku nie dublował operacji.
            // Numer z pliku powtórzony w kilku wierszach (np. dywidenda i jej podatek, zakup i prowizja pod jednym numerem) - kolejne z sufiksem,
            // inaczej drugi wiersz odpadłby jako duplikat pierwszego.
            ExternalId = IdPrefix + externalId,
            // Wiersz odczytany przed poprawkami z 18.11 inaczej - zapisaną tak operację zastępuje ta odczytana teraz, zamiast dojść obok niej.
            LegacyIds = legacy is not null && legacy != externalId ? [IdPrefix + legacy] : null,
            Type = type,
            Date = date,
            CashKey = "sch-cash-" + currency,
            SecuritiesKey = type.RequiresSecuritiesAccount() ? "sch-sec" : null,
            InstrumentKey = trade || type == TransactionType.Dividend ? instrumentKey : null,
            Quantity = quantity,
            Price = price,
            PriceCurrency = priceCurrency,
            FxRate = foreign ? Math.Round(gross / value, 6) : 1m,
            GrossAmount = gross,
            Fee = fee,
            Tax = tax,
            Currency = currency,
            Note = Text(schema.Columns.Note),
        };
    }

    // ---------------------------------------------------------------- CSV i arkusze

    private List<string[]> SheetRows(byte[] bytes)
    {
        var sheets = SpreadsheetReader.AllSheets(bytes);
        if (schema.File.Sheet is { } name)
        {
            return sheets.FirstOrDefault(s => string.Equals(s.Name.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase)).Rows
                   ?? throw new DomainException($"Brak arkusza „{name}”. Arkusze w pliku: {string.Join(", ", sheets.Select(s => $"„{s.Name}”"))}.");
        }

        return sheets.Select(s => s.Rows).FirstOrDefault(r => FindHeader(r) is not null) ?? sheets.FirstOrDefault().Rows ?? [];
    }

    private List<string[]> CsvRows(byte[] bytes)
    {
        var lines = CsvTools.Lines(CsvTools.Decode(bytes)).ToList();
        var delimiter = schema.File.Delimiter is { } configured ? ImportSchemas.Delimiter(configured) ?? ';' : Detect(lines);
        return lines.Select(l => CsvTools.Split(l, delimiter).Select(c => c.Trim()).ToArray()).ToList();
    }

    /// <summary>Separator z wiersza nagłówka (pierwszy z nazwą kolumny daty) - w danych przecinek bywa też separatorem dziesiętnym.</summary>
    private char Detect(List<string> lines)
    {
        var date = Normalize(schema.Columns.Date ?? string.Empty);
        var header = lines.FirstOrDefault(l => Normalize(l).Contains(date, StringComparison.Ordinal)) ?? lines.FirstOrDefault() ?? string.Empty;
        return Delimiters.MaxBy(d => header.Count(c => c == d));
    }

    /// <summary>Kolumny (pola) ze schematu: przypisane polom operacji i sprawdzane przez reguły rodzaju.</summary>
    private IReadOnlyList<string> Required() =>
        schema.Columns.Mapped().Select(c => c.Header).Concat(schema.Types.Where(t => t.Column is not null).Select(t => t.Column!.Trim()))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Wiersz nagłówka: wskazany w schemacie albo pierwszy ze wszystkimi kolumnami schematu.</summary>
    private int? FindHeader(List<string[]> rows)
    {
        if (schema.File.HeaderRow > 0)
        {
            return schema.File.HeaderRow <= rows.Count ? schema.File.HeaderRow - 1 : null;
        }

        var required = Required().Select(Normalize).ToList();
        for (var i = 0; i < Math.Min(rows.Count, 500); i++)
        {
            var cells = rows[i].Select(Normalize).ToHashSet(StringComparer.Ordinal);
            if (required.All(cells.Contains))
            {
                return i;
            }
        }

        return null;
    }

    private ColumnMap Columns(string[] header)
    {
        var map = new ColumnMap(header);
        var missing = Required().Where(h => map.Find(h) is null).ToList();
        return missing.Count == 0
            ? map
            : throw new DomainException($"W pliku nie ma kolumn ze schematu: {string.Join(", ", missing.Select(m => $"„{m}”"))}. Nagłówek pliku: "
                                        + string.Join(", ", header.Where(h => h.Length > 0).Select(h => $"„{h}”")) + ".");
    }

    /// <summary>Nazwa kolumny do porównań: bez znaku BOM, odstępów na brzegach i podwójnych, bez wielkości liter.</summary>
    private static string Normalize(string header) =>
        string.Join(' ', header.Trim().TrimStart('﻿').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

    // ---------------------------------------------------------------- XML i JSON: elementy operacji jako wiersze tabeli z kolumnami schematu

    /// <summary>Tabela z pól elementów: pierwszy wiersz - nazwy pól ze schematu, dalej po wierszu na element (w kolejności z pliku).</summary>
    private List<string[]> Table<T>(IReadOnlyList<T> elements, Func<string, Func<T, string>> reader)
    {
        if (elements.Count == 0)
        {
            throw new DomainException($"W pliku nie ma elementów wskazanych w „file.rows”: {string.Join(", ", schema.File.Rows.Select(r => $"„{r}”"))}.");
        }

        var fields = Required();
        var readers = fields.Select(reader).ToList();
        return [[.. fields], .. elements.Select(e => readers.Select(read => read(e)).ToArray())];
    }

    private List<string[]> XmlRows(byte[] bytes)
    {
        XDocument document;
        try
        {
            using var stream = new MemoryStream(bytes);
            // Plik z zewnątrz: bez DTD i zewnętrznych zasobów (XXE, „miliard uśmiechów”), z limitem rozmiaru.
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true, IgnoreProcessingInstructions = true,
                MaxCharactersInDocument = MaxXmlCharacters,
            });
            document = XDocument.Load(reader);
        }
        catch (XmlException ex)
        {
            throw new DomainException($"Plik nie jest poprawnym XML: {ex.Message}");
        }

        // Nazwy bez przestrzeni nazw - wyrażenia XPath ze schematu nie potrzebują prefiksów.
        foreach (var element in document.Root?.DescendantsAndSelf() ?? [])
        {
            element.Name = element.Name.LocalName;
            if (element.HasAttributes)
            {
                element.ReplaceAttributes(element.Attributes().Where(a => !a.IsNamespaceDeclaration).DistinctBy(a => a.Name.LocalName)
                    .Select(a => new XAttribute(a.Name.LocalName, a.Value)).ToList());
            }
        }

        var elements = schema.File.Rows.SelectMany(path => XmlEvaluate(document, path, ImportSchemas.XPath(path)) is IEnumerable<object> nodes
                ? nodes.OfType<XElement>()
                : throw new DomainException($"„file.rows”: „{path}” musi wskazywać elementy (np. „//Trade”)."))
            .Distinct().InDocumentOrder().ToList();
        return Table(elements, field =>
        {
            var expression = XPathExpression.Compile(ImportSchemas.XPath(field));
            return element => XmlText(XmlEvaluate(element, field, expression));
        });
    }

    /// <summary>Wynik wyrażenia XPath; błąd wyrażenia (np. nieznany prefiks albo zmienna) przerywa import z wyjaśnieniem.</summary>
    private static object XmlEvaluate(XNode node, string field, string expression)
    {
        try
        {
            return node.XPathEvaluate(expression);
        }
        catch (XPathException ex)
        {
            throw new DomainException($"Wyrażenie XPath „{field}” nie działa: {ex.Message}");
        }
    }

    private static object XmlEvaluate(XElement element, string field, XPathExpression expression)
    {
        try
        {
            return element.CreateNavigator().Evaluate(expression);
        }
        catch (XPathException ex)
        {
            throw new DomainException($"Wyrażenie XPath „{field}” nie działa: {ex.Message}");
        }
    }

    /// <summary>Tekst wyniku XPath: pierwszy węzeł (atrybut, element, tekst), liczba w zapisie niezależnym od kultury albo tekst.</summary>
    private static string XmlText(object result) => result switch
    {
        XPathNodeIterator nodes => nodes.MoveNext() ? nodes.Current!.Value.Trim() : string.Empty,
        double number => double.IsFinite(number) ? number.ToString("R", CultureInfo.InvariantCulture) : string.Empty,
        bool flag => flag ? "true" : "false",
        string text => text.Trim(),
        _ => string.Empty,
    };

    /// <summary>Obiekt operacji z JSON: wartość, obiekty nadrzędne (od korzenia) i nazwa właściwości z listą (do „#element”).</summary>
    private sealed record JsonRow(JsonElement Value, IReadOnlyList<JsonElement> Ancestors, string Name);

    private List<string[]> JsonRows(byte[] bytes)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(CsvTools.Decode(bytes), JsonOptions);
        }
        catch (JsonException ex)
        {
            throw new DomainException($"Plik nie jest poprawnym JSON: {ex.Message}");
        }

        using (document)
        {
            return Table(schema.File.Rows.SelectMany(path => JsonSelect(document.RootElement, path)).ToList(), field =>
            {
                var path = JsonPath(field);
                return row => JsonValue(row, field, path);
            });
        }
    }

    /// <summary>Segmenty ścieżki JSON: rozdzielone „.” albo „/” („..” przed „/” - obiekt nadrzędny), „[n]” - element listy; „$”, „[*]” i „[]” pomijane.</summary>
    private static string[] JsonPath(string path) =>
        path.Trim().TrimStart('$').Replace("[*]", "/", StringComparison.Ordinal).Replace("[]", "/", StringComparison.Ordinal)
            .Replace("[", "/", StringComparison.Ordinal).Replace("]", string.Empty, StringComparison.Ordinal)
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .SelectMany(s => s == ".." ? [s] : s.Split('.', StringSplitOptions.RemoveEmptyEntries)).ToArray();

    /// <summary>Obiekty operacji ze ścieżki z „file.rows”: lista na końcu ścieżki - jej obiekty, obiekt - on sam.</summary>
    private static List<JsonRow> JsonSelect(JsonElement root, string path)
    {
        var text = path.Trim().TrimStart('$');
        var anywhere = text.StartsWith("//", StringComparison.Ordinal) || text.StartsWith("..", StringComparison.Ordinal);
        var segments = JsonPath(text);
        IEnumerable<JsonRow> current = [new JsonRow(root, [], string.Empty)];
        for (var i = 0; i < segments.Length; i++)
        {
            var segment = segments[i];
            current = i == 0 && anywhere ? current.SelectMany(c => JsonDescendants(c, segment)) : current.SelectMany(c => JsonChildren(c, segment));
        }

        return current.SelectMany(item => item.Value.ValueKind switch
        {
            JsonValueKind.Array => item.Value.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).Select(e => item with { Value = e }).ToList(),
            JsonValueKind.Object => [item],
            _ => [],
        }).ToList();
    }

    /// <summary>Właściwości o tej nazwie („*” - każda); lista po drodze rozwija się w swoje elementy, „n” na liście - jej element.</summary>
    private static List<JsonRow> JsonChildren(JsonRow parent, string name) => parent.Value.ValueKind switch
    {
        JsonValueKind.Array when int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var index) =>
            index < parent.Value.GetArrayLength() ? [parent with { Value = parent.Value[index] }] : [],
        JsonValueKind.Array => parent.Value.EnumerateArray().SelectMany(e => JsonChildren(parent with { Value = e }, name)).ToList(),
        JsonValueKind.Object => parent.Value.EnumerateObject().Where(p => name == "*" || string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            .Select(p => new JsonRow(p.Value, [.. parent.Ancestors, parent.Value], p.Name)).ToList(),
        _ => [],
    };

    /// <summary>Właściwości o tej nazwie na dowolnym poziomie, w kolejności z pliku.</summary>
    private static List<JsonRow> JsonDescendants(JsonRow parent, string name)
    {
        if (parent.Value.ValueKind == JsonValueKind.Array)
        {
            return parent.Value.EnumerateArray().SelectMany(e => JsonDescendants(parent with { Value = e }, name)).ToList();
        }

        var found = new List<JsonRow>();
        if (parent.Value.ValueKind != JsonValueKind.Object)
        {
            return found;
        }

        foreach (var property in parent.Value.EnumerateObject())
        {
            var child = new JsonRow(property.Value, [.. parent.Ancestors, parent.Value], property.Name);
            if (name == "*" || string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                found.Add(child);
            }

            found.AddRange(JsonDescendants(child, name));
        }

        return found;
    }

    /// <summary>
    /// Pole obiektu: właściwość o pełnej nazwie (także z kropką), inaczej ścieżka - „a.b” albo „a/b” zagnieżdżone, „../x” - obiektu nadrzędnego
    /// (z listą operacji), „#element” - nazwa listy.
    /// </summary>
    private static string JsonValue(JsonRow row, string field, string[] path)
    {
        var name = field.Trim();
        if (name.Equals("#element", StringComparison.OrdinalIgnoreCase))
        {
            return row.Name;
        }

        if (!JsonChild(row.Value, name, out var current))
        {
            current = row.Value;
            var level = row.Ancestors.Count;
            foreach (var part in path)
            {
                if (part == "..")
                {
                    if (level == 0)
                    {
                        return string.Empty;
                    }

                    current = row.Ancestors[--level];
                }
                else if (!JsonChild(current, part, out current))
                {
                    return string.Empty;
                }
            }
        }

        return current.ValueKind switch
        {
            JsonValueKind.String => current.GetString()?.Trim() ?? string.Empty,
            JsonValueKind.Number => current.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => string.Empty,
        };
    }

    private static bool JsonChild(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Array && int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                                                     && index < element.GetArrayLength())
        {
            value = element[index];
            return true;
        }

        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    // ---------------------------------------------------------------- wartości

    /// <summary>Data z pliku według formatów schematu (i popularnych); z oznaczeniem strefy („Z”, „+02:00”) i uniksowa - w czasie polskim.</summary>
    private DateTime ParseDate(string text, string? time, string[] formats)
    {
        var value = time is null ? text.Trim() : $"{text.Trim()} {time.Trim()}";
        if (UnixUnit() is { } unit && decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var unix))
        {
            var milliseconds = unit == UnixMilliseconds ? unix : unix * 1000m;
            return milliseconds <= MaxUnixMilliseconds
                ? TimeZoneInfo.ConvertTimeFromUtc(DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(milliseconds)).UtcDateTime, Zone)
                : throw new FormatException($"nieprawidłowa data „{value}” - liczba spoza zakresu dat");
        }

        foreach (var culture in new[] { CultureInfo.InvariantCulture, Pl })
        {
            if (DateTime.TryParseExact(value, formats, culture, DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.RoundtripKind, out var date))
            {
                return date.Kind switch
                {
                    DateTimeKind.Utc => TimeZoneInfo.ConvertTimeFromUtc(date, Zone),
                    DateTimeKind.Local => TimeZoneInfo.ConvertTime(date, Zone),
                    _ => date,
                };
            }
        }

        throw new FormatException($"nieprawidłowa data „{value}” - dopisz jej format w „file.dateFormats”");
    }

    private static readonly Regex SlashDate = new(@"^\s*(\d{1,2})/(\d{1,2})/\d{4}", RegexOptions.CultureInvariant);

    /// <summary>
    /// Formaty dat: ze schematu, potem domyślne. Daty z ukośnikiem bez takiego formatu w schemacie - kolejność dnia i miesiąca z dat całego
    /// pliku: liczba ponad 12 tylko na drugim miejscu (np. 04/23/2026) to zapis amerykański (miesiąc/dzień), inaczej dzień/miesiąc.
    /// </summary>
    private string[] DateFormats(IEnumerable<string[]> rows, ColumnMap columns)
    {
        var defaults = DefaultDateFormats;
        if (schema.Columns.Date is { } column && !schema.File.DateFormats.Any(f => f.Contains('/', StringComparison.Ordinal)))
        {
            var (monthFirst, dayFirst) = (false, false);
            foreach (var row in rows)
            {
                if (SlashDate.Match(columns.Cell(row, column)) is { Success: true } match)
                {
                    var (first, second) = (int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture));
                    monthFirst |= second > 12 && first <= 12;
                    dayFirst |= first > 12 && second <= 12;
                }
            }

            if (monthFirst && !dayFirst)
            {
                defaults = [.. DefaultDateFormats.Where(f => !f.Contains('/', StringComparison.Ordinal)), "MM/dd/yyyy HH:mm:ss", "MM/dd/yyyy HH:mm", "MM/dd/yyyy",
                    "M/d/yyyy h:mm:ss tt", "M/d/yyyy", "yyyy/MM/dd"];
            }
        }

        return schema.File.DateFormats.Where(f => !IsUnix(f)).Concat(defaults).ToArray();
    }

    /// <summary>
    /// Skrót wiersza tak, jak liczyły go wersje sprzed 18.11.2026: separator dziesiętny rozpoznawany z każdej wartości osobno, domyślne formaty
    /// dat bez rozpoznania zapisu amerykańskiego i odsetki z ujemną kwotą jako odsetki. Null - starsza wersja wiersza nie przyjęła.
    /// </summary>
    private string? LegacyHash(Func<string?, string?> text, string kind, TransactionType type, bool invariantNumbers, string? instrumentKey, string currency)
    {
        decimal? Number(string? column) => text(column) is { } value ? ParseNumber(value, invariantNumbers, schema.File.DecimalSeparator) ?? throw new FormatException() : null;
        try
        {
            var date = ParseDate(text(schema.Columns.Date)!, text(schema.Columns.Time), [.. schema.File.DateFormats.Where(f => !IsUnix(f)), .. DefaultDateFormats]);
            var oldType = kind == ImportSchemaTypes.Interest ? TransactionType.Interest : type;
            return CsvTools.Hash(date, oldType, instrumentKey, Math.Abs(Number(schema.Columns.Quantity) ?? 0m), Math.Abs(Number(schema.Columns.Price) ?? 0m),
                currency, Number(schema.Columns.Amount), Math.Abs(Number(schema.Columns.Fee) ?? 0m), Math.Abs(Number(schema.Columns.Tax) ?? 0m));
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static bool IsUnix(string format) => format.Trim().ToLowerInvariant() is UnixSeconds or UnixMilliseconds;

    private string? UnixUnit() => schema.File.DateFormats.Where(IsUnix).Select(f => f.Trim().ToLowerInvariant()).FirstOrDefault();

    /// <summary>
    /// Liczba z pliku: z separatorem dziesiętnym ze schematu albo rozpoznanym; bez symboli walut i odstępów, „(12,30)” jako ujemna.
    /// Liczba z komórki arkusza i z JSON jest już w zapisie niezależnym od kultury.
    /// </summary>
    private static decimal? ParseNumber(string text, bool invariant, string? separator)
    {
        var negative = text.StartsWith('(') && text.EndsWith(')');
        var s = new string(text.Where(c => char.IsAsciiDigit(c) || c is ',' or '.' or '-' or '+' or 'e' or 'E').ToArray()).Trim('e', 'E');
        if (s.Length == 0)
        {
            return null;
        }

        decimal? value;
        if (invariant && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var cell) && !s.Contains(',', StringComparison.Ordinal))
        {
            value = cell;
        }
        else
        {
            value = separator switch
            {
                "," => decimal.TryParse(s.Replace(".", "", StringComparison.Ordinal).Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var pl) ? pl : null,
                "." => decimal.TryParse(s.Replace(",", "", StringComparison.Ordinal), NumberStyles.Float, CultureInfo.InvariantCulture, out var en) ? en : null,
                _ => CsvTools.Number(s),
            };
        }

        return negative && value is { } v ? -Math.Abs(v) : value;
    }

    /// <summary>
    /// Separator dziesiętny z liczb pliku (kolumny kwoty, liczby, ceny, prowizji i podatku): wartość z oboma znakami - ostatni jest dziesiętny;
    /// z jednym znakiem i inną liczbą cyfr po nim niż trzy - to on; same „x,ddd” albo „x.ddd” niczego nie rozstrzygają. Więcej wskazań
    /// wygrywa; bez rozstrzygnięcia - null (rozpoznanie każdej wartości osobno, jak dotąd).
    /// </summary>
    private string? DetectSeparator(IEnumerable<string[]> rows, ColumnMap columns)
    {
        var numeric = new[] { schema.Columns.Amount, schema.Columns.Quantity, schema.Columns.Price, schema.Columns.Fee, schema.Columns.Tax }.OfType<string>().ToList();
        var (comma, dot) = (0, 0);
        foreach (var row in rows)
        {
            foreach (var column in numeric)
            {
                var s = new string(columns.Cell(row, column).Where(c => char.IsAsciiDigit(c) || c is ',' or '.').ToArray());
                var (lastComma, lastDot) = (s.LastIndexOf(','), s.LastIndexOf('.'));
                if (lastComma >= 0 && lastDot >= 0)
                {
                    _ = lastComma > lastDot ? comma++ : dot++;
                }
                else if (lastComma >= 0 && s.Count(c => c == ',') == 1 && s.Length - lastComma - 1 != 3)
                {
                    comma++;
                }
                else if (lastDot >= 0 && s.Count(c => c == '.') == 1 && s.Length - lastDot - 1 != 3)
                {
                    dot++;
                }
                else if (s.Count(c => c == ',') > 1)
                {
                    dot++; // „1,234,567” - przecinki tysięcy
                }
                else if (s.Count(c => c == '.') > 1)
                {
                    comma++; // „1.234.567” - kropki tysięcy
                }
            }
        }

        return comma > dot ? "," : dot > comma ? "." : null;
    }

    private static string Currency(string code)
    {
        var currency = Currencies.Normalize(code.Trim());
        return currency.Length == 3 && currency.All(char.IsAsciiLetter) ? currency : throw new FormatException($"nieprawidłowa waluta „{code}”");
    }

    private static string Count(int rows, bool elements)
    {
        var (one, few, many) = elements ? ("element", "elementy", "elementów") : ("wiersz", "wiersze", "wierszy");
        return rows == 1 ? $"1 {one}" : rows % 10 is >= 2 and <= 4 && rows % 100 is < 12 or > 14 ? $"{rows} {few}" : $"{rows} {many}";
    }

    /// <summary>Kolumny pliku po nazwach z nagłówka (pierwsza o danej nazwie).</summary>
    private sealed class ColumnMap(string[] header)
    {
        private readonly Dictionary<string, int> _indexes = header.Select((h, i) => (Name: Normalize(h), i)).Where(x => x.Name.Length > 0)
            .GroupBy(x => x.Name).ToDictionary(g => g.Key, g => g.First().i, StringComparer.Ordinal);

        public int? Find(string column) => _indexes.TryGetValue(Normalize(column), out var i) ? i : null;

        public int Index(string column) => Find(column) ?? throw new DomainException($"W pliku nie ma kolumny „{column}”.");

        public string Cell(string[] row, string column) => Find(column) is { } i && i < row.Length ? row[i].Trim() : string.Empty;
    }

    /// <summary>Reguła rodzaju operacji z gotowym wzorcem; <see cref="Column"/> null - reguła bez warunku.</summary>
    private sealed record Rule(ImportSchemaTypeRule Definition, Regex? Pattern, int? Column)
    {
        public bool Applies(string[] row)
        {
            if (Column is not { } column)
            {
                return true;
            }

            var value = column < row.Length ? row[column].Trim() : string.Empty;
            return Pattern?.IsMatch(value) ?? string.Equals(value, Definition.Is?.Trim(), StringComparison.CurrentCultureIgnoreCase);
        }
    }
}
