using System.Globalization;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Common;
using FinTeczka.Infrastructure.Import.Common;

namespace FinTeczka.Infrastructure.Import.Prices;

/// <summary>
/// Plik kursów: CSV (separator z wiersza nagłówka albo pierwszego - średnik, tabulator albo przecinek;
/// kodowanie UTF-8 albo Windows-1250) albo pierwszy arkusz XLSX - tymi samymi narzędziami co schematy importu.
/// </summary>
public sealed class PriceFileReader : IPriceFileReader
{
    /// <summary>Najwyżej tyle wierszy - plik kursów to kursy na kilka dni, nie historia całej giełdy.</summary>
    public const int MaxRows = 20_000;

    private static readonly string[] DateNames = ["data", "dzień", "dzien", "date", "day", "dzień kursu", "data kursu"];
    private static readonly string[] KeyNames = ["symbol", "ticker", "isin", "walor", "instrument", "kod", "symbol albo isin"];
    private static readonly string[] PriceNames = ["kurs", "cena", "close", "price", "zamknięcie", "zamkniecie", "kurs zamknięcia", "cena zamknięcia"];
    private static readonly string[] CurrencyNames = ["waluta", "currency", "wal."];
    private static readonly char[] Delimiters = [';', '\t', ','];

    public IReadOnlyList<PriceFileRow> Read(byte[] content)
    {
        var rows = (SpreadsheetReader.IsSpreadsheet(content) ? SpreadsheetReader.FirstSheet(content) : CsvRows(content))
            .Select((cells, index) => (Line: index + 1, Cells: cells))
            .Where(r => r.Cells.Any(c => !string.IsNullOrWhiteSpace(c)))
            .ToList();
        if (rows.Count == 0)
        {
            throw new DomainException("Plik nie zawiera kursów.");
        }

        if (rows.Count > MaxRows + 1)
        {
            throw new DomainException($"Plik ma ponad {MaxRows:N0} wierszy - podziel go na mniejsze.");
        }

        // Nagłówek: pierwszy wiersz z kolumną dnia i kursu; bez niego - kolejność dzień; symbol albo ISIN; kurs; waluta.
        var (date, key, price, currency) = (0, 1, 2, 3);
        var data = rows;
        if (Column(rows[0].Cells, DateNames) is { } d && Column(rows[0].Cells, PriceNames) is { } p)
        {
            (date, price) = (d, p);
            key = Column(rows[0].Cells, KeyNames) ?? throw new DomainException("Brak kolumny z symbolem albo ISIN-em („Symbol”, „ISIN”).");
            currency = Column(rows[0].Cells, CurrencyNames) ?? -1;
            data = rows.Skip(1).ToList();
        }

        return data.Select(r => Row(r.Line, r.Cells, date, key, price, currency)).ToList();
    }

    private static PriceFileRow Row(int line, string[] cells, int dateColumn, int keyColumn, int priceColumn, int currencyColumn)
    {
        string? Cell(int column) => column >= 0 && column < cells.Length && cells[column].Trim() is { Length: > 0 } text ? text : null;
        var date = Date(Cell(dateColumn));
        var key = Cell(keyColumn) ?? string.Empty;
        var price = CsvTools.Number(Cell(priceColumn));
        var currency = Cell(currencyColumn)?.ToUpperInvariant();
        var problem = date is null ? $"Nie rozpoznano dnia „{Cell(dateColumn)}” (np. 16.11.2026 albo 2026-11-16)."
            : key.Length == 0 ? "Brak symbolu albo ISIN-u."
            : price is not > 0 ? $"Kurs „{Cell(priceColumn)}” nie jest liczbą większą od zera."
            : null;
        return new PriceFileRow(line, date, key, price, currency, problem);
    }

    private static DateOnly? Date(string? text)
    {
        if (text is null)
        {
            return null;
        }

        if (CsvTools.TryDate(text, out var parsed)
            || DateTime.TryParseExact(text, ["d.M.yyyy", "d/M/yyyy", "dd/MM/yyyy", "yyyy/MM/dd", "yyyy.MM.dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out parsed))
        {
            return DateOnly.FromDateTime(parsed);
        }

        // Arkusz: dzień jako liczba seryjna Excela.
        return XlsxReader.FromSerial(text) is { } serial ? DateOnly.FromDateTime(serial) : null;
    }

    private static int? Column(string[] header, string[] names)
    {
        for (var i = 0; i < header.Length; i++)
        {
            var cell = header[i].Trim().TrimEnd(':').ToLowerInvariant();
            if (names.Contains(cell))
            {
                return i;
            }
        }

        return null;
    }

    private static List<string[]> CsvRows(byte[] content)
    {
        // Bez pomijania pustych wierszy (CsvTools.Lines) - numer wiersza w podglądzie zgadza się z plikiem.
        var lines = CsvTools.Decode(content).TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n', '\r').ToList();
        var header = lines.FirstOrDefault(l => l.Trim().Length > 0) ?? string.Empty;
        var delimiter = Delimiters.MaxBy(d => header.Count(c => c == d));
        return lines.Select(l => CsvTools.Split(l, delimiter).Select(c => c.Trim()).ToArray()).ToList();
    }
}
