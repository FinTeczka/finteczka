using System.Globalization;
using System.IO.Compression;
using System.Text;
using ExcelDataReader;
using FinTeczka.Domain.Common;

namespace FinTeczka.Infrastructure.Import.Common;

/// <summary>
/// Arkusze Excela w obu formatach - starszym .xls (BIFF8, kontener OLE2) i .xlsx - jako wiersze tekstowe.
/// Daty jako "yyyy-MM-dd[ HH:mm:ss]", liczby w zapisie niezależnym od kultury.
/// </summary>
public static class SpreadsheetReader
{
    /// <summary>Najwięcej kolumn - zestawienia mają ich kilkadziesiąt; więcej to uszkodzony albo złośliwy plik (np. jedna komórka w kolumnie XFD).</summary>
    public const int MaxColumns = 1024;

    /// <summary>Najwięcej wierszy arkusza (także pustych) - tyle mieści Excel; dalszy numer wiersza to uszkodzony albo złośliwy plik.</summary>
    public const int MaxRows = 1_048_576;

    /// <summary>Najwięcej przejrzanych komórek (wiersze × kolumny, także puste; wiersz bez kolumn liczy się jak jedna) - czas i pamięć odczytu.</summary>
    public const long MaxCells = 10_000_000;

    /// <summary>Najwięcej danych po rozpakowaniu .xlsx - deflate kompresuje nawet 1000:1.</summary>
    public const long MaxUncompressedBytes = 100L * 1024 * 1024;

    static SpreadsheetReader() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); // strony kodowe plików BIFF

    /// <summary>Czy zawartość to arkusz (.xls: sygnatura OLE2, .xlsx: archiwum ZIP).</summary>
    public static bool IsSpreadsheet(byte[] content) =>
        content.Length > 8 && (content[0] == 0xD0 && content[1] == 0xCF && content[2] == 0x11 && content[3] == 0xE0 || content[0] == 'P' && content[1] == 'K');

    /// <summary>Niepuste wiersze pierwszego arkusza.</summary>
    public static List<string[]> FirstSheet(byte[] content)
    {
        using var stream = new MemoryStream(content);
        using var reader = Open(content, stream);
        var scanned = 0L;
        return Rows(reader, ref scanned);
    }

    /// <summary>Wszystkie arkusze: nazwa i niepuste wiersze.</summary>
    public static List<(string Name, List<string[]> Rows)> AllSheets(byte[] content)
    {
        using var stream = new MemoryStream(content);
        using var reader = Open(content, stream);
        var sheets = new List<(string, List<string[]>)>();
        var scanned = 0L;
        do
        {
            sheets.Add((reader.Name, Rows(reader, ref scanned)));
        }
        while (reader.NextResult());

        return sheets;
    }

    /// <summary>Plik .xlsx (archiwum ZIP) najpierw sprawdzony po rozpakowaniu - ExcelDataReader rozpakowuje go bez limitu.</summary>
    private static IExcelDataReader Open(byte[] content, Stream stream)
    {
        if (content.Length > 1 && content[0] == 'P' && content[1] == 'K')
        {
            using var zip = new ZipArchive(new MemoryStream(content), ZipArchiveMode.Read);
            var total = 0L;
            var buffer = new byte[81_920];
            foreach (var entry in zip.Entries)
            {
                using var data = LimitedReadStream.Open(entry, "Arkusz XLSX", MaxUncompressedBytes - total);
                int read;
                while ((read = data.Read(buffer)) > 0)
                {
                    total += read;
                }
            }
        }

        return ExcelReaderFactory.CreateReader(stream);
    }

    private static List<string[]> Rows(IExcelDataReader reader, ref long scanned)
    {
        var rows = new List<string[]>();
        var read = 0;
        while (reader.Read())
        {
            // Lukę przed odległym numerem wiersza (np. sam r="2000000000" w pliku 1 KB) ExcelDataReader wypełnia pustymi wierszami bez
            // kolumn - bez limitu wierszy i bez liczenia ich w komórkach odczyt zajmował procesor na minuty.
            if (++read > MaxRows)
            {
                throw new DomainException($"Arkusz „{reader.Name}” ma ponad {MaxRows:N0} wierszy (także pustych) - więcej, niż mieści Excel. Zapisz same dane (bez pustych wierszy na końcu).");
            }

            if (reader.FieldCount > MaxColumns)
            {
                throw new DomainException($"Arkusz „{reader.Name}” ma {reader.FieldCount} kolumn - najwyżej {MaxColumns}. Zapisz same dane (bez pustych kolumn na końcu).");
            }

            scanned += Math.Max(1, reader.FieldCount);
            if (scanned > MaxCells)
            {
                throw new DomainException($"Arkusz jest za duży (ponad {MaxCells:N0} komórek) - podziel go na mniejsze pliki.");
            }

            var row = new string[reader.FieldCount];
            for (var i = 0; i < row.Length; i++)
            {
                row[i] = Cell(reader.GetValue(i));
            }

            if (row.Any(c => c.Length > 0))
            {
                rows.Add(row);
            }
        }

        return rows;
    }

    private static string Cell(object? value) => value switch
    {
        null => string.Empty,
        DateTime d => d.ToString(d.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        double x => x.ToString("R", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString()?.Trim() ?? string.Empty,
    };
}
