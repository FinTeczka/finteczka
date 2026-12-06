using System.Globalization;
using System.Text;
using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Calendar;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Market;
using FinTeczka.Infrastructure.Import.Common;

namespace FinTeczka.Infrastructure.MarketData.Custom;

/// <summary>
/// Uniwersalny odczyt pliku z kursami wielu walorów (Opis.txt pkt 86) - bez wiedzy o konkretnym dostawcy: format po zawartości (JSON, tabela HTML,
/// arkusz XLS/XLSX, CSV), w JSON największa lista obiektów, w tabelach wiersz nagłówka, kolumny po typowych nazwach (polskich i angielskich, bez
/// znaczenia wielkości liter, znaków diakrytycznych i interpunkcji) albo wskazane ręcznie przy źródle (<see cref="CustomQuoteColumns"/>).
/// </summary>
public static class QuoteTableParser
{
    /// <summary>Najwięcej wierszy z kursem z jednego pliku.</summary>
    public const int MaxRows = 50_000;

    /// <summary>Separatory CSV - wybrany ten, który występuje najczęściej w pierwszych wierszach.</summary>
    private static readonly char[] Separators = [';', '\t', ',', '|'];

    /// <summary>Wiersz nagłówka szukany w tylu pierwszych wierszach tabeli.</summary>
    private const int HeaderSearchRows = 30;

    /// <summary>Typowe nazwy kolumn (po <see cref="Normalize"/>) w kolejności pierwszeństwa - najpierw dokładne, potem początek nazwy.</summary>
    private static readonly (CustomQuoteField Field, string[] Names)[] KnownColumns =
    [
        (CustomQuoteField.Isin, ["isin", "kodisin"]),
        (CustomQuoteField.Ticker, ["ticker", "symbol", "skrot", "instrument", "kod", "code", "walor", "nazwaskrocona", "profil", "spolka"]),
        (CustomQuoteField.Price, ["lastprice", "kursosttranszamk", "kursosttrans", "kursostatni", "ostatnikurs", "kurszamkniecia", "lasttradeprice",
            "closeprice", "zamkniecie", "last", "close", "price", "cena", "kurs", "ostatni"]),
        (CustomQuoteField.PreviousClose, ["referenceprice", "kursodn", "kursodniesienia", "previousclose", "prevclose", "poprzedniezamkniecie",
            "zamknieciepoprz", "reference", "odn"]),
        (CustomQuoteField.Open, ["openprice", "kursotw", "kursotwarcia", "open", "otwarcie", "otw"]),
        (CustomQuoteField.High, ["highprice", "kursmaks", "kursmax", "high", "maks", "max"]),
        (CustomQuoteField.Low, ["lowprice", "kursmin", "low", "min"]),
        (CustomQuoteField.Volume, ["volume", "wolobrskumul", "wolumen", "wolobr", "wol"]),
        (CustomQuoteField.Time, ["lastupdatetime", "czasosttrans", "lasttradetime", "time", "czas", "datetime", "timestamp", "lastupdate", "data", "date"]),
        (CustomQuoteField.Currency, ["currency", "waluta"]),
        (CustomQuoteField.Name, ["name", "nazwa", "longname"]),
    ];

    /// <param name="localNow">Teraz w czasie polskim - dzień dla czasu bez daty (np. „16:49:06” z pliku giełdy).</param>
    /// <param name="toUtc">Czas polski → UTC.</param>
    public static CustomQuoteTable Parse(byte[] content, CustomQuoteSource source, DateTime localNow, Func<DateTime, DateTime> toUtc)
    {
        var manual = new[] { source.Columns.Ticker, source.Columns.Isin, source.Columns.Price, source.Columns.PreviousClose, source.Columns.Currency,
                source.Columns.Time }
            .Where(n => !string.IsNullOrWhiteSpace(n)).Select(Normalize).ToHashSet(StringComparer.Ordinal);
        var (format, headers, rows) = Read(content, manual);
        var problems = new List<string>();
        if (headers.Count == 0)
        {
            problems.Add(format is "JSON" ? "W pliku nie ma listy obiektów z kursami." : "W pliku nie znaleziono tabeli z wierszem nagłówka.");
            return new CustomQuoteTable(format, new Dictionary<CustomQuoteField, string>(), headers, [], problems);
        }

        var columns = Columns(headers, source.Columns, problems);
        if (!columns.ContainsKey(CustomQuoteField.Price) && !columns.ContainsKey(CustomQuoteField.PreviousClose))
        {
            problems.Add("Nie rozpoznano kolumny kursu - wskaż ją przy źródle (Kolumny → Kurs).");
        }

        if (!columns.ContainsKey(CustomQuoteField.Isin) && !columns.ContainsKey(CustomQuoteField.Ticker))
        {
            problems.Add("Nie rozpoznano kolumny symbolu ani ISIN - wskaż ją przy źródle (Kolumny → Symbol albo ISIN).");
        }

        var result = new List<CustomQuoteRow>();
        if (problems.Count == 0)
        {
            var index = columns.ToDictionary(c => c.Key, c => headers.IndexOf(c.Value));
            string? Cell(string?[] row, CustomQuoteField field) =>
                index.TryGetValue(field, out var i) && i >= 0 && i < row.Length && row[i]?.Trim() is { Length: > 0 } text ? text : null;
            foreach (var row in rows)
            {
                var price = CsvTools.Number(Cell(row, CustomQuoteField.Price));
                var previous = CsvTools.Number(Cell(row, CustomQuoteField.PreviousClose));
                var (ticker, extractedName) = SplitTickerAndName(Cell(row, CustomQuoteField.Ticker));
                var isin = Cell(row, CustomQuoteField.Isin)?.ToUpperInvariant();
                // Bez transakcji w danym dniu kursem jest kurs odniesienia (poprzednie zamknięcie).
                if ((price ?? previous) is not > 0 || ticker is null && isin is null)
                {
                    continue;
                }

                // Jednostka podrzędna (pensy GBX, centy ZAc, agory ILA) - kursy w walucie głównej, jak walory w programie.
                var (currency, divisor) = Currencies.ToMajor(Cell(row, CustomQuoteField.Currency) is { Length: 3 } code && code.All(char.IsAsciiLetter)
                    ? code : source.Currency);
                decimal? Major(decimal? value) => value / divisor;
                result.Add(new CustomQuoteRow(ticker, isin, currency, Major(price ?? previous)!.Value, previous is > 0 ? Major(previous) : null,
                    Major(Positive(Cell(row, CustomQuoteField.Open))), Major(Positive(Cell(row, CustomQuoteField.High))), Major(Positive(Cell(row, CustomQuoteField.Low))),
                    CsvTools.Number(Cell(row, CustomQuoteField.Volume)) is { } volume and >= 0 and <= long.MaxValue ? (long)volume : null,
                    Time(Cell(row, CustomQuoteField.Time), localNow, toUtc), Cell(row, CustomQuoteField.Name) ?? extractedName));
                if (result.Count >= MaxRows)
                {
                    problems.Add($"Plik ma więcej niż {MaxRows} wierszy z kursem - odczytano pierwsze {MaxRows}.");
                    break;
                }
            }

            if (result.Count == 0)
            {
                problems.Add("Żaden wiersz nie ma kursu i symbolu (albo ISIN).");
            }
        }

        return new CustomQuoteTable(format, columns, headers, result, problems);
    }

    /// <summary>Gdy komórka symbolu ma postać „KOD (NAZWA)” (np. „11B (11BIT)”), rozdziela krótki symbol przed nawiasem i nazwę.</summary>
    private static (string? Ticker, string? Name) SplitTickerAndName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return (null, null);
        }

        var trimmed = value.Trim();
        var open = trimmed.IndexOf(" (", StringComparison.Ordinal);
        if (open is > 0 and <= 12 && trimmed.EndsWith(')') && !trimmed[..open].Any(char.IsWhiteSpace))
        {
            var code = trimmed[..open];
            var name = trimmed[(open + 2)..^1].Trim();
            return (code, name.Length > 0 ? name : null);
        }

        return (trimmed, null);
    }

    /// <summary>Nazwa kolumny do porównań: małe litery bez znaków diakrytycznych, same litery i cyfry („Kurs ost. trans. / zamk.” → „kursosttranszamk”).</summary>
    public static string Normalize(string? name)
    {
        var text = (name ?? string.Empty).Replace('ł', 'l').Replace('Ł', 'L').Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (char.IsAsciiLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }

        return sb.ToString();
    }

    private static decimal? Positive(string? value) => CsvTools.Number(value) is > 0 and var number ? number : null;

    /// <summary>Kolumny: wskazane ręcznie, a pozostałe po typowych nazwach - każdy nagłówek najwyżej dla jednego pola.</summary>
    private static Dictionary<CustomQuoteField, string> Columns(List<string> headers, CustomQuoteColumns manual, List<string> problems)
    {
        var normalized = headers.Select(Normalize).ToList();
        var result = new Dictionary<CustomQuoteField, string>();
        var used = new HashSet<int>();
        foreach (var (field, name) in new (CustomQuoteField, string?)[]
                 {
                     (CustomQuoteField.Ticker, manual.Ticker), (CustomQuoteField.Isin, manual.Isin), (CustomQuoteField.Price, manual.Price),
                     (CustomQuoteField.PreviousClose, manual.PreviousClose), (CustomQuoteField.Currency, manual.Currency), (CustomQuoteField.Time, manual.Time),
                 })
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var i = normalized.IndexOf(Normalize(name));
            if (i < 0)
            {
                problems.Add($"W pliku nie ma kolumny „{name}”.");
                continue;
            }

            result[field] = headers[i];
            used.Add(i);
        }

        foreach (var exact in new[] { true, false })
        {
            foreach (var (field, names) in KnownColumns)
            {
                if (result.ContainsKey(field))
                {
                    continue;
                }

                foreach (var name in names)
                {
                    // Początek nazwy tylko dla dłuższych wzorców - „kurs” nie może złapać „Kurs odn.”.
                    var i = Enumerable.Range(0, normalized.Count).FirstOrDefault(j => !used.Contains(j)
                        && (exact ? normalized[j] == name : name.Length >= 6 && normalized[j].StartsWith(name, StringComparison.Ordinal)), -1);
                    if (i >= 0)
                    {
                        result[field] = headers[i];
                        used.Add(i);
                        break;
                    }
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Czas notowania: z datą (ISO 8601, ze strefą albo bez - wtedy czas polski) albo sama godzina (dzień sesji: dziś, a gdy godzina jest jeszcze
    /// przed nami - poprzedni dzień sesji GPW).
    /// </summary>
    private static DateTime? Time(string? value, DateTime localNow, Func<DateTime, DateTime> toUtc)
    {
        if (value is null)
        {
            return null;
        }

        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var stamp)
            && (value.EndsWith('Z') || value.Contains('+') || value.LastIndexOf('-') > 9))
        {
            return stamp.UtcDateTime;
        }

        if (CsvTools.TryDate(value, out var local) || DateTime.TryParseExact(value, ["yyyy-MM-ddTHH:mm:ss", "yyyy.MM.dd HH:mm:ss", "yyyy.MM.dd HH:mm"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out local))
        {
            // Komórka arkusza z samą godziną (format „czas”) przychodzi z datą zerową arkusza - 30 albo 31.12.1899: to godzina, nie data.
            return local.Year == 1899 && local is { Month: 12, Day: 30 or 31 } ? TimeOfDay(TimeOnly.FromDateTime(local)) : toUtc(local);
        }

        return TimeOnly.TryParseExact(value, ["HH:mm:ss", "H:mm:ss", "HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? TimeOfDay(time)
            : null;

        DateTime TimeOfDay(TimeOnly time)
        {
            var day = DateOnly.FromDateTime(localNow);
            if (day.ToDateTime(time) > localNow.AddMinutes(5) || !HolidayCalendars.IsWseSessionDay(day))
            {
                do
                {
                    day = day.AddDays(-1);
                }
                while (!HolidayCalendars.IsWseSessionDay(day));
            }

            return toUtc(day.ToDateTime(time));
        }
    }

    /// <summary>Format pliku i jego tabela: nagłówki i wiersze (wartości jako tekst, liczby JSON w zapisie niezależnym od kultury).</summary>
    /// <param name="manual">Nazwy kolumn wskazanych ręcznie (po <see cref="Normalize"/>) - też rozpoznają wiersz nagłówka.</param>
    private static (string Format, List<string> Headers, List<string?[]> Rows) Read(byte[] content, IReadOnlySet<string> manual)
    {
        if (SpreadsheetReader.IsSpreadsheet(content))
        {
            var format = content[0] == 'P' ? "XLSX" : "XLS";
            var (headers, rows) = WithHeader(SpreadsheetReader.FirstSheet(content).Select(r => r.Select(c => (string?)c).ToArray()).ToList(), manual);
            return (format, headers, rows);
        }

        var text = CsvTools.Decode(content).TrimStart('﻿', ' ', '\t', '\r', '\n');
        if (text.StartsWith('{') || text.StartsWith('['))
        {
            var (headers, rows) = FromJson(text);
            return ("JSON", headers, rows);
        }

        if (text.Contains("<table", StringComparison.OrdinalIgnoreCase))
        {
            // Tabela z największą liczbą wierszy; bez nagłówka z komórek <th> - wiersz nagłówka jak w arkuszu.
            var table = HtmlTableReader.Tables(text).OrderByDescending(t => t.Rows.Count).FirstOrDefault();
            if (table is null)
            {
                return ("HTML", [], []);
            }

            var cells = table.Rows.Select(r => r.Select(c => (string?)c).ToArray()).ToList();
            var (headers, rows) = KnownCount(table.Headers, manual) >= 2 ? (table.Headers.ToList(), cells) : WithHeader(cells, manual);
            return ("HTML", headers, rows);
        }

        var lines = CsvTools.Lines(text).ToList();
        var separator = Separators.OrderByDescending(s => lines.Take(HeaderSearchRows).Sum(l => l.Count(c => c == s))).First();
        var csv = WithHeader(lines.Select(l => CsvTools.Split(l, separator).Select(c => (string?)c.Trim()).ToArray()).ToList(), manual);
        return ("CSV", csv.Headers, csv.Rows);
    }

    /// <summary>Wiersz nagłówka: pierwszy z co najmniej dwiema rozpoznanymi kolumnami wśród pierwszych wierszy; dalsze wiersze - dane.</summary>
    private static (List<string> Headers, List<string?[]> Rows) WithHeader(List<string?[]> rows, IReadOnlySet<string> manual)
    {
        var index = rows.Take(HeaderSearchRows).ToList().FindIndex(r => KnownCount(r.Select(c => c ?? string.Empty), manual) >= 2);
        // Nagłówek z arkusza bywa łamany w kilku liniach („Czas\nost.\ntrans.”) - jedna linia do podglądu i ręcznego wskazania kolumn.
        return index < 0 ? ([], [])
            : (rows[index].Select(c => string.Join(' ', (c ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))).ToList(),
                rows.Skip(index + 1).ToList());
    }

    private static int KnownCount(IEnumerable<string> headers, IReadOnlySet<string> manual) =>
        headers.Select(Normalize).Count(h => h.Length > 0 && (manual.Contains(h)
            || KnownColumns.Any(k => k.Names.Any(n => h == n || n.Length >= 6 && h.StartsWith(n, StringComparison.Ordinal)))));

    /// <summary>JSON: największa lista obiektów w dokumencie (np. „components”) - kolumny to pola proste obiektów w kolejności pierwszego wystąpienia.</summary>
    private static (List<string> Headers, List<string?[]> Rows) FromJson(string text)
    {
        using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 32 });
        JsonElement? best = null;
        var bestCount = 0;
        void Visit(JsonElement element, int depth)
        {
            if (depth > 10)
            {
                return;
            }

            if (element.ValueKind == JsonValueKind.Array)
            {
                var objects = element.EnumerateArray().Count(e => e.ValueKind == JsonValueKind.Object);
                if (objects > bestCount)
                {
                    (best, bestCount) = (element, objects);
                }

                foreach (var item in element.EnumerateArray().Take(5))
                {
                    Visit(item, depth + 1);
                }
            }
            else if (element.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in element.EnumerateObject())
                {
                    Visit(property.Value, depth + 1);
                }
            }
        }

        Visit(document.RootElement, 0);
        if (best is not { } list)
        {
            return ([], []);
        }

        var headers = new List<string>();
        var known = new HashSet<string>(StringComparer.Ordinal);
        var items = list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).ToList();
        foreach (var property in items.SelectMany(i => i.EnumerateObject()))
        {
            if (property.Value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array) && known.Add(property.Name))
            {
                headers.Add(property.Name);
            }
        }

        var rows = items.Select(item => headers.Select(h => item.TryGetProperty(h, out var value) ? value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
            _ => null,
        } : null).ToArray()).ToList();
        return (headers, rows);
    }
}
