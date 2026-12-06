using System.Globalization;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Utilities;
using FinTeczka.Infrastructure.Import.Common;

namespace FinTeczka.Infrastructure.Import.Utilities;

/// <summary>
/// Arkusz z odczytami liczników: w każdym arkuszu wiersz nagłówków z kolumną „Data” i kolumnami liczników (pierwsze wystąpienie nazwy -
/// dalsze kolumny o tej samej nazwie to zwykle wyliczone średnie; kolumny wyliczone - średnie „/dzień” i licznik „bez podliczników” z eksportu -
/// są pomijane). Arkusz z wierszami „Razem” (np. „Zestawienie latami”: stan na koniec
/// roku i zużycie roczne) wyznacza szkielet - z niego wynikają wymiany liczników: gdy stan spadł, nowy licznik startuje od stanu minus
/// zużycie roczne. Częstsze odczyty z innych arkuszy uzupełniają lata bez wymiany.
/// </summary>
public sealed class UtilityWorkbookParser : IUtilityImportParser
{
    private sealed record Column(string Key, string Name, int Index);

    private sealed class Series
    {
        public string Name = "";
        public List<(DateOnly Date, decimal Value)> Ends = [];
        public Dictionary<int, decimal> Totals = [];
        public List<(DateOnly Date, decimal Value, decimal? NewMeterValue)> Detail = [];
    }

    public UtilityImportData Parse(byte[] content, string fileName)
    {
        if (!SpreadsheetReader.IsSpreadsheet(content))
        {
            throw new Domain.Common.DomainException("Plik zużycia mediów to arkusz Excela (.xlsx albo .xls).");
        }

        var series = new Dictionary<string, Series>();
        var warnings = new List<string>();
        foreach (var (_, rows) in SpreadsheetReader.AllSheets(content))
        {
            ReadSheet(rows, series);
        }

        var meters = new List<ImportedMeter>();
        foreach (var s in series.Values.Where(s => s.Ends.Count > 0 || s.Detail.Count > 0))
        {
            var readings = s.Ends.Count > 0 ? FromYearEnds(s, warnings) : FromDetail(s.Name, s.Detail, warnings);
            var (medium, role) = Guess(s.Name);
            meters.Add(new ImportedMeter(s.Name, medium, medium.DefaultUnit(), role, readings));
        }

        return new UtilityImportData(meters, warnings);
    }

    /// <summary>Kolumny i wiersze arkusza (drugi wiersz nagłówków w arkuszu kończy tabelę - dalej bywa osobne zestawienie).</summary>
    private static void ReadSheet(List<string[]> rows, Dictionary<string, Series> series)
    {
        var headerIndex = rows.FindIndex(r => r.Any(c => Key(c) == "data"));
        if (headerIndex < 0)
        {
            return;
        }

        var header = rows[headerIndex];
        var dateColumn = Array.FindIndex(header, c => Key(c) == "data");
        var yearColumn = Array.FindIndex(header, c => Key(c) == "rok");
        var notesColumn = Array.FindIndex(header, c => Key(c) == "uwagi");
        var columns = new List<Column>();
        for (var i = dateColumn + 1; i < header.Length; i++)
        {
            var name = WithoutUnit(header[i]);
            var key = Key(name);
            if (key.Length == 0 || key.StartsWith('%') || key.Contains("razem", StringComparison.Ordinal) || key == "uwagi" || columns.Any(c => c.Key == key)
                || Key(header[i]).Contains("/dzien", StringComparison.Ordinal) || key.Contains("bez podlicznikow", StringComparison.Ordinal))
            {
                continue;
            }

            columns.Add(new Column(key, Display(name), i));
        }

        int? year = null;
        foreach (var row in rows.Skip(headerIndex + 1))
        {
            var dateCell = dateColumn < row.Length ? row[dateColumn].Trim() : "";
            if (Key(dateCell) == "data")
            {
                break;
            }

            if (yearColumn >= 0 && yearColumn < row.Length && int.TryParse(row[yearColumn], NumberStyles.Integer, CultureInfo.InvariantCulture, out var y))
            {
                year = y;
            }

            var isTotal = Key(dateCell) == "razem";
            var isDate = DateOnly.TryParseExact(dateCell.Length >= 10 ? dateCell[..10] : dateCell, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date);
            if (!isTotal && !isDate)
            {
                continue;
            }

            // Eksport FinTeczka zapisuje wymiany w uwagach: „Gaz: wymiana licznika, nowy od 253”.
            var swaps = notesColumn >= 0 && notesColumn < row.Length ? Swaps(row[notesColumn]) : [];
            foreach (var column in columns.Where(c => c.Index < row.Length))
            {
                if (!decimal.TryParse(row[column.Index], NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                {
                    continue;
                }

                if (!series.TryGetValue(column.Key, out var s))
                {
                    series[column.Key] = s = new Series { Name = column.Name };
                }

                if (isTotal && (year ?? 0) > 0)
                {
                    s.Totals[year!.Value] = value;
                    s.Name = column.Name; // nazwa z arkusza zestawienia (zwykle staranniejsza)
                }
                else if (isDate && rows.Any(r => r.Length > dateColumn && Key(r[dateColumn]) == "razem"))
                {
                    s.Ends.Add((date, value));
                    s.Name = column.Name;
                }
                else if (isDate)
                {
                    s.Detail.Add((date, value, swaps.TryGetValue(column.Key, out var start) ? start : null));
                }
            }
        }
    }

    /// <summary>
    /// Szkielet ze stanów na koniec roku: spadek stanu to wymiana licznika (nowy startuje od stanu minus zużycie roczne), pierwszy rok ze
    /// zużyciem rocznym wyznacza stan początkowy. Odczyty szczegółowe uzupełniają lata bez wymiany (stan między sąsiednimi stanami rocznymi).
    /// </summary>
    private static List<ImportedReading> FromYearEnds(Series s, List<string> warnings)
    {
        var ends = s.Ends.GroupBy(e => e.Date).Select(g => g.First()).OrderBy(e => e.Date).ToList();
        var readings = new List<ImportedReading>();
        var detail = s.Detail.OrderBy(d => d.Date).ToList();
        void AddDetail(DateOnly after, decimal low, DateOnly until, decimal high)
        {
            var last = low;
            foreach (var (date, value, _) in detail.Where(d => d.Date > after && d.Date < until))
            {
                var nearEdge = Math.Abs(date.DayNumber - until.DayNumber) <= 3 && value == high || Math.Abs(date.DayNumber - after.DayNumber) <= 3 && value == low;
                if (!nearEdge && value >= last && value <= high)
                {
                    readings.Add(new ImportedReading(date, value));
                    last = value;
                }
            }
        }

        // Zużycie roczne większe niż stan na koniec roku - licznik wymieniono w ciągu roku, a nowy nie mógł startować od stanu ujemnego:
        // wymiana w dniu stanu rocznego (stary licznik doliczony o zużycie roczne, nowy od stanu z pliku), zużycie roku jak w pliku.
        ImportedReading SwapAtYearEnd(DateOnly date, decimal oldMeterStart, decimal yearly, decimal value)
        {
            warnings.Add($"{s.Name}: zużycie {date.Year} r. ({yearly:0.##}) jest większe niż stan licznika na koniec roku ({value:0.##}) - przyjęto wymianę " +
                         $"licznika w dniu {date:dd.MM.yyyy}; jeśli znasz dzień wymiany, popraw go w odczytach.");
            return new ImportedReading(date, oldMeterStart + yearly, value);
        }

        for (var i = 0; i < ends.Count; i++)
        {
            var (date, value) = ends[i];
            var total = s.Totals.TryGetValue(date.Year, out var t) ? t : (decimal?)null;
            var end = new ImportedReading(date, value);
            if (i == 0)
            {
                if (total is { } first && detail.All(d => d.Date >= date))
                {
                    // Stan na początku pierwszego roku (przy wymianie w tym roku stan dawnego licznika nie jest znany - od zera).
                    readings.Add(new ImportedReading(new DateOnly(date.Year - 1, 12, 31), Math.Max(value - first, 0)));
                    if (value < first)
                    {
                        end = SwapAtYearEnd(date, 0, first, value);
                    }
                }
                else
                {
                    AddDetail(DateOnly.MinValue, decimal.MinValue, date, value);
                }
            }
            else
            {
                var previous = ends[i - 1];
                if (value < previous.Value && total is { } yearlyAboveEnd && yearlyAboveEnd > value)
                {
                    end = SwapAtYearEnd(date, previous.Value, yearlyAboveEnd, value);
                }
                else if (value < previous.Value)
                {
                    // Wymiana licznika w roku: nowy licznik od stanu minus zużycie roczne (bez zużycia rocznego - od zera).
                    var start = total is { } swapped ? value - swapped : 0m;
                    if (total is null)
                    {
                        warnings.Add($"{s.Name}: stan spadł w {date.Year} r. ({previous.Value:0.##} → {value:0.##}), a brak zużycia rocznego - przyjęto nowy licznik od zera.");
                    }

                    var index = readings.FindLastIndex(r => r.Date == previous.Date);
                    readings[index] = readings[index] with { NewMeterValue = start };
                }
                else
                {
                    if (total is { } yearly && Math.Abs(value - previous.Value - yearly) > 0.5m)
                    {
                        warnings.Add($"{s.Name}: zużycie {date.Year} r. w pliku ({yearly:0.##}) nie zgadza się z różnicą stanów ({value - previous.Value:0.##}) - przyjęto stany liczników.");
                    }

                    AddDetail(previous.Date, previous.Value, date, value);
                }
            }

            readings.Add(end);
        }

        var lastEnd = ends[^1];
        AddDetail(lastEnd.Date, lastEnd.Value, DateOnly.MaxValue, decimal.MaxValue);
        return readings.OrderBy(r => r.Date).ToList();
    }

    /// <summary>
    /// Same odczyty: wymiana licznika z uwag (eksport FinTeczka) albo - gdy stan spadł bez takiej uwagi - wymiana bez zużycia od poprzedniego
    /// odczytu (przyjęte zero).
    /// </summary>
    private static List<ImportedReading> FromDetail(string name, List<(DateOnly Date, decimal Value, decimal? NewMeterValue)> detail, List<string> warnings)
    {
        var readings = new List<ImportedReading>();
        foreach (var (date, value, newMeter) in detail.GroupBy(d => d.Date).Select(g => g.First()).OrderBy(d => d.Date))
        {
            if (readings.Count > 0 && value < readings[^1].StartValue())
            {
                warnings.Add($"{name}: stan spadł {date:dd.MM.yyyy} ({readings[^1].Value:0.##} → {value:0.##}) - przyjęto wymianę licznika bez zużycia od poprzedniego odczytu.");
                readings[^1] = readings[^1] with { NewMeterValue = value };
            }

            readings.Add(new ImportedReading(date, value, newMeter));
        }

        return readings;
    }

    /// <summary>Wymiany liczników z uwag: klucz licznika → stan nowego licznika.</summary>
    private static Dictionary<string, decimal> Swaps(string notes)
    {
        var result = new Dictionary<string, decimal>();
        foreach (var part in notes.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            // Ze znakiem minus - stan zapisany przez starszą wersję importu (ponowny import kopii nie gubi wymiany).
            var match = System.Text.RegularExpressions.Regex.Match(part, @"^(?<name>.+?):\s*wymiana licznika, nowy od\s*(?<value>-?[0-9]+(?:[.,][0-9]+)?)");
            if (match.Success && decimal.TryParse(match.Groups["value"].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            {
                result[Key(match.Groups["name"].Value)] = value;
            }
        }

        return result;
    }

    /// <summary>Nagłówek bez jednostki w nawiasach (eksport FinTeczka: „Gaz [m³]”).</summary>
    private static string WithoutUnit(string header) =>
        System.Text.RegularExpressions.Regex.Replace(header ?? "", @"\s*\[[^\]]*\]\s*$", "").Trim();

    private static (UtilityMedium, UtilityMeterRole) Guess(string name)
    {
        var key = Key(name);
        var medium = key.Contains("prad", StringComparison.Ordinal) || key.Contains("energia", StringComparison.Ordinal) ? UtilityMedium.Electricity
            : key.Contains("gaz", StringComparison.Ordinal) ? UtilityMedium.Gas
            : key.Contains("woda", StringComparison.Ordinal) ? UtilityMedium.Water
            : key.Contains("cieplo", StringComparison.Ordinal) || key.Contains("ogrzewanie", StringComparison.Ordinal) ? UtilityMedium.Heat
            : UtilityMedium.Other;
        var role = key.Contains("oddan", StringComparison.Ordinal) || key.Contains("eksport", StringComparison.Ordinal) ? UtilityMeterRole.Export
            : key.Contains("ogrod", StringComparison.Ordinal) || key.Contains("podlicznik", StringComparison.Ordinal) ? UtilityMeterRole.SubMeter
            : key.Contains("magazyn", StringComparison.Ordinal) || key.Contains("rozladow", StringComparison.Ordinal) ? UtilityMeterRole.StorageDischarge
            : key.Contains("produkcj", StringComparison.Ordinal) || key.Contains("falownik", StringComparison.Ordinal) ? UtilityMeterRole.Production
            : UtilityMeterRole.Consumption;
        // Produkcja z falownika i rozładowanie magazynu to zawsze prąd - także bez słowa „prąd” w nazwie („Produkcja PV”) i mimo „gaz” w „magazyn”.
        return (role is UtilityMeterRole.Production or UtilityMeterRole.StorageDischarge ? UtilityMedium.Electricity : medium, role);
    }

    private static string Key(string? text) => BankTransactionClassifier.Normalize(text);

    /// <summary>Nazwa licznika z nagłówka - pierwsza litera wielka, polskie znaki bez zmian (np. „woda” → „Woda”).</summary>
    private static string Display(string header)
    {
        var name = string.Join(' ', header.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return name.Length == 0 ? name : char.ToUpper(name[0], CultureInfo.CurrentCulture) + name[1..];
    }
}
