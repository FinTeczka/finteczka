using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using System.Xml.XPath;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Instruments;

namespace FinTeczka.Application.Import;

/// <summary>
/// Schemat importu (Opis.txt pkt 49): opis przekształcenia pliku nieobsługiwanego brokera (CSV, arkusz, XML albo JSON) w operacje FinTeczka - przygotowany
/// zwykle przez zewnętrzne AI z instrukcji (<see cref="ImportSchemaInstruction"/>) i przykładowego pliku. Same deklaracje (kolumny, wzorce,
/// formaty) - bez kodu, więc schemat z zewnątrz niczego nie wykona.
/// </summary>
public sealed record ImportSchema
{
    public const string FormatName = "finteczka-import-schema";
    public const int CurrentVersion = 1;

    public string Format { get; init; } = FormatName;
    public int Version { get; init; } = CurrentVersion;
    /// <summary>Identyfikator nadawany przez FinTeczka przy zapisie (w pliku od AI pusty).</summary>
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    /// <summary>Instytucja: nazwa z <see cref="BrokerKind"/> (np. „Xtb”) albo dowolna - wtedy „Inna”.</summary>
    public string? Broker { get; init; }
    public ImportSchemaFile File { get; init; } = new();
    public ImportSchemaColumns Columns { get; init; } = new();
    /// <summary>Rodzaj operacji wiersza: pierwsza pasująca reguła; wiersz bez pasującej reguły jest pomijany z ostrzeżeniem.</summary>
    public IReadOnlyList<ImportSchemaTypeRule> Types { get; init; } = [];
    /// <summary>Kwota dywidendy i odsetek jest już po potrąceniu podatku (brutto = kwota + podatek).</summary>
    public bool AmountIsNet { get; init; }
    public ImportSchemaAccount Account { get; init; } = new();
    public ImportSchemaInstruments Instruments { get; init; } = new();
}

public sealed record ImportSchemaFile
{
    /// <summary>„csv”, „spreadsheet” (arkusz .xlsx / .xls), „xml” albo „json”.</summary>
    public string Type { get; init; } = "csv";
    /// <summary>
    /// XML i JSON: gdzie są elementy (obiekty), z których każdy to jedna operacja. XML - wyrażenia XPath 1.0 od początku dokumentu
    /// (np. „//Trade”, „/Statement/Trades/Trade”; nazwy bez przestrzeni nazw). JSON - ścieżki do list obiektów: segmenty rozdzielone „.” albo „/”
    /// (np. „transactions”, „data.items”, „$.data.items[*]”), „..nazwa” albo „//nazwa” - właściwość w dowolnym miejscu, „$” - lista w korzeniu.
    /// </summary>
    public IReadOnlyList<string> Rows { get; init; } = [];
    /// <summary>Separator CSV: „;”, „,”, „tab”, „|”; null - rozpoznany z wiersza nagłówka.</summary>
    public string? Delimiter { get; init; }
    /// <summary>Arkusz o tej nazwie; null - pierwszy z wierszem nagłówka.</summary>
    public string? Sheet { get; init; }
    /// <summary>Numer niepustego wiersza z nagłówkami (1 - pierwszy); 0 - pierwszy wiersz ze wszystkimi kolumnami ze schematu.</summary>
    public int HeaderRow { get; init; }
    /// <summary>„,” albo „.”; null - rozpoznany z liczby (ostatni z przecinka i kropki).</summary>
    public string? DecimalSeparator { get; init; }
    /// <summary>Formaty dat .NET (np. „dd.MM.yyyy HH:mm:ss”) albo „unix” / „unixms” (sekundy / milisekundy od 1970 r.); bez nich - popularne formaty.</summary>
    public IReadOnlyList<string> DateFormats { get; init; } = [];
    /// <summary>Wiersze do pominięcia: wyrażenia regularne sprawdzane na wierszu z komórkami połączonymi „ | ” (np. podsumowania).</summary>
    public IReadOnlyList<string> SkipRowsMatching { get; init; } = [];
}

/// <summary>
/// Kolumny pliku (nagłówki dokładnie jak w pliku) dla pól operacji FinTeczka. XML - wyrażenia XPath względem elementu operacji („@symbol”,
/// „Symbol”, „../../@currency”, „name()” - nazwa elementu). JSON - ścieżki pól obiektu operacji („symbol”, „asset.isin”, „../account/currency”
/// - pole obiektu z listą operacji, „#element” - nazwa listy).
/// </summary>
public sealed record ImportSchemaColumns
{
    public string? Date { get; init; }
    public string? Time { get; init; }
    public string? Type { get; init; }
    public string? Symbol { get; init; }
    public string? Isin { get; init; }
    public string? Name { get; init; }
    public string? Quantity { get; init; }
    public string? Price { get; init; }
    public string? PriceCurrency { get; init; }
    public string? Amount { get; init; }
    public string? Currency { get; init; }
    public string? Fee { get; init; }
    public string? Tax { get; init; }
    public string? Id { get; init; }
    public string? Note { get; init; }

    public IEnumerable<(string Field, string Header)> Mapped() =>
        new[]
        {
            (nameof(Date), Date), (nameof(Time), Time), (nameof(Type), Type), (nameof(Symbol), Symbol), (nameof(Isin), Isin), (nameof(Name), Name),
            (nameof(Quantity), Quantity), (nameof(Price), Price), (nameof(PriceCurrency), PriceCurrency), (nameof(Amount), Amount),
            (nameof(Currency), Currency), (nameof(Fee), Fee), (nameof(Tax), Tax), (nameof(Id), Id), (nameof(Note), Note),
        }.Where(c => !string.IsNullOrWhiteSpace(c.Item2)).Select(c => (c.Item1, c.Item2!.Trim()));
}

/// <summary>Reguła rodzaju operacji: wartość kolumny (domyślnie kolumny rodzaju) pasuje do wzorca albo jest równa tekstowi; bez warunku - każdy wiersz.</summary>
public sealed record ImportSchemaTypeRule
{
    public string? Column { get; init; }
    /// <summary>Wyrażenie regularne (.NET), bez rozróżniania wielkości liter.</summary>
    public string? Matches { get; init; }
    /// <summary>Równe tekstowi (bez rozróżniania wielkości liter i odstępów na brzegach).</summary>
    public string? Is { get; init; }
    /// <summary>Nazwa z <see cref="ImportSchemaTypes"/>.</summary>
    public string Type { get; init; } = string.Empty;
}

public sealed record ImportSchemaAccount
{
    /// <summary>Nazwa nowego konta (bez niej - nazwa schematu); przy imporcie można wskazać istniejące konto.</summary>
    public string? Name { get; init; }
    /// <summary>Waluta konta i operacji bez kolumny waluty.</summary>
    public string BaseCurrency { get; init; } = "PLN";
}

public sealed record ImportSchemaInstruments
{
    /// <summary>Końcówka symbolu do notowań (np. „.WA” dla GPW w notacji Yahoo).</summary>
    public string? QuoteSuffix { get; init; }
    public string? Exchange { get; init; }
    /// <summary>Kraj emitenta (kod ISO, np. „PL”) - bez ISIN.</summary>
    public string? Country { get; init; }
    /// <summary>Rodzaj nowych walorów: nazwa z <see cref="InstrumentType"/> (np. „Stock”, „Etf”).</summary>
    public string Type { get; init; } = nameof(InstrumentType.Stock);
}

/// <summary>Rodzaje operacji w schemacie - nazwy z instrukcji dla AI.</summary>
public static class ImportSchemaTypes
{
    public const string Buy = "Buy";
    public const string Sell = "Sell";
    /// <summary>Kupno albo sprzedaż według znaku liczby sztuk (dodatnia - kupno, ujemna - sprzedaż).</summary>
    public const string BuyOrSell = "BuyOrSell";
    /// <summary>Kupno albo sprzedaż według znaku kwoty (ujemna - kupno, dodatnia - sprzedaż) - gdy liczba sztuk jest zawsze dodatnia.</summary>
    public const string BuyOrSellByAmount = "BuyOrSellByAmount";
    public const string Deposit = "Deposit";
    public const string Withdrawal = "Withdrawal";
    /// <summary>Wpłata albo wypłata według znaku kwoty.</summary>
    public const string DepositOrWithdrawal = "DepositOrWithdrawal";
    public const string Dividend = "Dividend";
    public const string Interest = "Interest";
    public const string Fee = "Fee";
    public const string Tax = "Tax";
    public const string TaxRefund = "TaxRefund";
    public const string Skip = "Skip";

    public static readonly IReadOnlyList<string> All =
        [Buy, Sell, BuyOrSell, BuyOrSellByAmount, Deposit, Withdrawal, DepositOrWithdrawal, Dividend, Interest, Fee, Tax, TaxRefund, Skip];

    public static bool IsTrade(string type) => type is Buy or Sell or BuyOrSell or BuyOrSellByAmount;
}

/// <summary>Odczyt i sprawdzenie schematu z tekstu JSON (także w bloku kodu z odpowiedzi AI, z komentarzami i przecinkami na końcu).</summary>
public static class ImportSchemas
{
    public const int MaxJsonChars = 64_000;
    public static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string ToJson(ImportSchema schema) => JsonSerializer.Serialize(schema, WriteOptions);

    /// <summary>Wyrażenie regularne ze schematu: bez rozróżniania wielkości liter, z limitem czasu (wzorzec z zewnątrz).</summary>
    public static Regex Pattern(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);

    /// <summary>Schemat z tekstu albo lista błędów (po polsku, do pokazania użytkownikowi).</summary>
    public static (ImportSchema? Schema, IReadOnlyList<string> Errors) Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return (null, ["Wklej schemat JSON otrzymany od AI."]);
        }

        if (text.Length > MaxJsonChars)
        {
            return (null, [$"Schemat jest za długi (najwyżej {MaxJsonChars / 1000} tys. znaków) - to raczej nie schemat, tylko dane."]);
        }

        // Odpowiedź AI bywa w bloku ```json … ``` albo z tekstem dookoła - liczy się obiekt od pierwszej do ostatniej klamry.
        var (start, end) = (text.IndexOf('{', StringComparison.Ordinal), text.LastIndexOf('}'));
        if (start < 0 || end <= start)
        {
            return (null, ["To nie jest schemat JSON - brak obiektu { … }."]);
        }

        ImportSchema? schema;
        try
        {
            schema = JsonSerializer.Deserialize<ImportSchema>(text[start..(end + 1)], ReadOptions);
        }
        catch (JsonException ex)
        {
            return (null, [$"Nieprawidłowy JSON: {ex.Message}"]);
        }

        if (schema is null)
        {
            return (null, ["Pusty schemat."]);
        }

        schema = Normalize(schema);
        return (schema, Validate(schema));
    }

    /// <summary>„null” jak pominięte pole - odpowiedzi AI bywają pełne „null” (np. „rows” w schemacie CSV); brak sekcji zgłasza sprawdzenie.</summary>
    private static ImportSchema Normalize(ImportSchema s) => s with
    {
        Name = s.Name ?? string.Empty,
        File = s.File is null ? null! : s.File with
        {
            Rows = s.File.Rows ?? [], DateFormats = s.File.DateFormats ?? [], SkipRowsMatching = s.File.SkipRowsMatching ?? [],
        },
        Types = s.Types?.Where(t => t is not null).ToList()!,
    };

    public static IReadOnlyList<string> Validate(ImportSchema s)
    {
        var errors = new List<string>();
        if (!string.Equals(s.Format, ImportSchema.FormatName, StringComparison.OrdinalIgnoreCase) || s.Version != ImportSchema.CurrentVersion)
        {
            errors.Add($"Oczekiwany „format”: „{ImportSchema.FormatName}” i „version”: {ImportSchema.CurrentVersion}.");
        }

        if (s.Name.Trim().Length is < 2 or > 80)
        {
            errors.Add("„name” - nazwa schematu od 2 do 80 znaków.");
        }

        if (s.File is null || s.Columns is null || s.Account is null || s.Instruments is null || s.Types is null)
        {
            errors.Add("Brak sekcji „file”, „columns”, „types”, „account” albo „instruments”.");
            return errors;
        }

        if (Kind(s.File) is null)
        {
            errors.Add("„file.type” - „csv”, „spreadsheet”, „xml” albo „json”.");
        }
        else if (IsStructured(s.File) && (s.File.Rows.Count is 0 or > 20 || s.File.Rows.Any(r => string.IsNullOrWhiteSpace(r) || r.Length > 300)))
        {
            errors.Add(Kind(s.File) == "xml"
                ? "„file.rows” - od 1 do 20 wyrażeń XPath wskazujących elementy z operacjami (np. „//Trade”)."
                : "„file.rows” - od 1 do 20 ścieżek do list operacji (np. „transactions” albo „data.items”).");
        }
        else if (Kind(s.File) == "xml")
        {
            foreach (var path in s.File.Rows)
            {
                CheckXPath(path, "file.rows", errors, elements: true);
            }

            foreach (var field in s.Columns.Mapped().Select(c => c.Header).Concat(s.Types.Where(t => t.Column is not null).Select(t => t.Column!)).Distinct())
            {
                CheckXPath(field, "columns", errors, elements: false);
            }
        }

        if (s.File.Delimiter is { } delimiter && Delimiter(delimiter) is null)
        {
            errors.Add("„file.delimiter” - „;”, „,”, „tab” albo „|”.");
        }

        if (s.File.DecimalSeparator is { } separator && separator is not ("," or "."))
        {
            errors.Add("„file.decimalSeparator” - „,” albo „.”.");
        }

        if (s.File.HeaderRow is < 0 or > 1000)
        {
            errors.Add("„file.headerRow” - od 0 (znajdź sam) do 1000.");
        }

        if (s.File.DateFormats.Count > 20 || s.File.DateFormats.Any(string.IsNullOrWhiteSpace))
        {
            errors.Add("„file.dateFormats” - najwyżej 20 niepustych formatów.");
        }

        foreach (var pattern in s.File.SkipRowsMatching)
        {
            CheckPattern(pattern, "file.skipRowsMatching", errors);
        }

        var columns = s.Columns.Mapped().ToList();
        if (s.Columns.Date is null)
        {
            errors.Add("„columns.date” - kolumna z datą operacji jest wymagana.");
        }

        if (columns.Any(c => c.Header.Length > 200))
        {
            errors.Add("Nazwa kolumny może mieć najwyżej 200 znaków.");
        }

        if (s.Types.Count is 0 or > 100)
        {
            errors.Add("„types” - od 1 do 100 reguł rodzaju operacji.");
        }

        foreach (var (rule, i) in s.Types.Select((r, i) => (r, i + 1)))
        {
            if (!ImportSchemaTypes.All.Contains(rule.Type))
            {
                errors.Add($"„types” {i}: nieznany rodzaj „{rule.Type}” - dozwolone: {string.Join(", ", ImportSchemaTypes.All)}.");
            }

            if ((rule.Matches is not null || rule.Is is not null) && rule.Column is null && s.Columns.Type is null)
            {
                errors.Add($"„types” {i}: warunek bez kolumny - podaj „column” albo „columns.type”.");
            }

            if (rule.Matches is { } pattern)
            {
                CheckPattern(pattern, $"types {i}", errors);
            }
        }

        var used = s.Types.Select(t => t.Type).ToHashSet();
        if (used.Any(ImportSchemaTypes.IsTrade) && (s.Columns.Symbol is null && s.Columns.Isin is null || s.Columns.Quantity is null
                                                    || s.Columns.Price is null && s.Columns.Amount is null))
        {
            errors.Add("Kupno i sprzedaż wymagają kolumn: symbol albo isin, quantity oraz price albo amount.");
        }

        if (used.Contains(ImportSchemaTypes.BuyOrSellByAmount) && s.Columns.Amount is null)
        {
            errors.Add("„BuyOrSellByAmount” wymaga kolumny „amount” (kwota ze znakiem).");
        }

        if (used.Contains(ImportSchemaTypes.Dividend) && (s.Columns.Symbol is null && s.Columns.Isin is null || s.Columns.Amount is null))
        {
            errors.Add("Dywidenda wymaga kolumn: symbol albo isin oraz amount.");
        }

        if (used.Any(t => t is not ImportSchemaTypes.Skip && !ImportSchemaTypes.IsTrade(t)) && s.Columns.Amount is null)
        {
            errors.Add("Wpłaty, wypłaty, odsetki, opłaty i podatki wymagają kolumny „amount”.");
        }

        if (s.Account.BaseCurrency is not { Length: 3 } currency || !currency.All(char.IsAsciiLetter))
        {
            errors.Add("„account.baseCurrency” - trzyliterowy kod waluty, np. „PLN”.");
        }

        if (!Enum.TryParse<InstrumentType>(s.Instruments.Type, ignoreCase: true, out _))
        {
            errors.Add($"„instruments.type” - jedna z wartości: {string.Join(", ", Enum.GetNames<InstrumentType>())}.");
        }

        return errors;
    }

    /// <summary>Rodzaj pliku: „csv”, „spreadsheet”, „xml”, „json”; null - nieobsługiwany.</summary>
    public static string? Kind(ImportSchemaFile file) => file.Type?.Trim().ToLowerInvariant() switch
    {
        "csv" or "txt" => "csv",
        "spreadsheet" or "xlsx" or "xls" or "excel" => "spreadsheet",
        "xml" => "xml",
        "json" => "json",
        _ => null,
    };

    public static bool IsSpreadsheet(ImportSchemaFile file) => Kind(file) == "spreadsheet";

    /// <summary>XML albo JSON - operacje to elementy z <see cref="ImportSchemaFile.Rows"/>, a kolumny to ich pola.</summary>
    public static bool IsStructured(ImportSchemaFile file) => Kind(file) is "xml" or "json";

    /// <summary>Rodzaj pliku do wyświetlenia.</summary>
    public static string FileLabel(ImportSchemaFile file) => Kind(file) switch
    {
        "spreadsheet" => "arkusz",
        "xml" => "XML",
        "json" => "JSON",
        _ => "CSV",
    };

    /// <summary>Znak separatora CSV ze schematu; null - nieobsługiwany.</summary>
    public static char? Delimiter(string value) => value.Trim().ToLowerInvariant() switch
    {
        ";" => ';',
        "," => ',',
        "|" => '|',
        "tab" or "\t" or "\\t" => '\t',
        _ => null,
    };

    /// <summary>Instytucja schematu: rozpoznana nazwa z listy, inaczej „Inna”.</summary>
    public static BrokerKind Broker(ImportSchema schema) =>
        Enum.TryParse<BrokerKind>(schema.Broker?.Replace(" ", "", StringComparison.Ordinal), ignoreCase: true, out var broker) ? broker : BrokerKind.Other;

    /// <summary>Wyrażenie XPath pola elementu XML; „#element” (jak w JSON) to nazwa elementu.</summary>
    public static string XPath(string field) => field.Trim().Equals("#element", StringComparison.OrdinalIgnoreCase) ? "name()" : field.Trim();

    private static void CheckXPath(string expression, string where, List<string> errors, bool elements)
    {
        try
        {
            var compiled = XPathExpression.Compile(XPath(expression));
            // Próba na pustym elemencie: zmienne, nieznane funkcje i prefiksy przestrzeni nazw zawodzą dopiero przy obliczaniu.
            _ = new XElement("finteczka").CreateNavigator().Evaluate(compiled);
            if (elements && compiled.ReturnType != XPathResultType.NodeSet)
            {
                errors.Add($"„{where}”: „{expression}” musi wskazywać elementy (np. „//Trade”).");
            }
        }
        catch (XPathException ex)
        {
            errors.Add($"„{where}”: nieprawidłowe wyrażenie XPath „{expression}” ({ex.Message}).");
        }
    }

    private static void CheckPattern(string pattern, string where, List<string> errors)
    {
        try
        {
            _ = Pattern(pattern);
        }
        catch (ArgumentException ex)
        {
            errors.Add($"„{where}”: nieprawidłowe wyrażenie regularne „{pattern}” ({ex.Message}).");
        }
    }
}
