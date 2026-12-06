using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;

namespace FinTeczka.Infrastructure.Import.Common;

/// <summary>
/// Minimalny czytnik XLSX (Office Open XML): arkusze jako wiersze tekstowych wartości komórek.
/// Wystarcza do raportów brokerów - bez zależności od bibliotek arkuszy.
/// </summary>
public sealed class XlsxReader
{
    private static readonly XNamespace Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PkgRel = "http://schemas.openxmlformats.org/package/2006/relationships";

    /// <summary>Najwięcej kolumn arkusza Excela (XFD) - adres komórki spoza zakresu (np. „ZZZZZZ1”) nie może zaalokować setek milionów pól.</summary>
    private const int MaxColumns = 16384;

    private readonly Dictionary<string, List<string[]>> _sheets = new(StringComparer.OrdinalIgnoreCase);

    public XlsxReader(byte[] content)
    {
        using var zip = new ZipArchive(new MemoryStream(content), ZipArchiveMode.Read);
        var shared = LoadSharedStrings(zip);
        var workbook = Load(zip, "xl/workbook.xml") ?? throw new InvalidDataException("To nie jest plik XLSX (brak xl/workbook.xml).");
        var rels = Load(zip, "xl/_rels/workbook.xml.rels");
        var targets = rels?.Root?.Elements(PkgRel + "Relationship")
            .ToDictionary(r => (string)r.Attribute("Id")!, r => (string)r.Attribute("Target")!) ?? [];

        var index = 0;
        foreach (var sheet in workbook.Root!.Element(Main + "sheets")?.Elements(Main + "sheet") ?? [])
        {
            index++;
            var name = (string?)sheet.Attribute("name") ?? $"Sheet{index}";
            var relId = (string?)sheet.Attribute(Rel + "id");
            var target = relId is not null && targets.TryGetValue(relId, out var t) ? t : $"worksheets/sheet{index}.xml";
            var path = target.StartsWith('/') ? target.TrimStart('/') : "xl/" + target;
            var doc = Load(zip, path);
            if (doc is not null)
            {
                _sheets[name] = ReadRows(doc, shared);
            }
        }
    }

    public IReadOnlyCollection<string> SheetNames => _sheets.Keys;

    public IReadOnlyList<string[]> Sheet(string name) => _sheets.TryGetValue(name, out var rows) ? rows : [];

    /// <summary>Data seryjna Excela (dni od 1899-12-30) w UTC.</summary>
    public static DateTime? FromSerial(string? value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0
            ? DateTime.SpecifyKind(DateTime.FromOADate(d), DateTimeKind.Utc)
            : null;

    private static XDocument? Load(ZipArchive zip, string path)
    {
        var entry = zip.GetEntry(path);
        if (entry is null)
        {
            return null;
        }

        using var stream = LimitedReadStream.Open(entry, "Arkusz XLSX");
        return XDocument.Load(stream);
    }

    private static List<string> LoadSharedStrings(ZipArchive zip)
    {
        var doc = Load(zip, "xl/sharedStrings.xml");
        return doc?.Root?.Elements(Main + "si").Select(si => string.Concat(si.Descendants(Main + "t").Select(t => t.Value))).ToList() ?? [];
    }

    private static List<string[]> ReadRows(XDocument doc, List<string> shared)
    {
        var rows = new List<string[]>();
        foreach (var row in doc.Descendants(Main + "row"))
        {
            var cells = new SortedDictionary<int, string>();
            var position = 0;
            foreach (var c in row.Elements(Main + "c"))
            {
                var reference = (string?)c.Attribute("r");
                var column = reference is null ? position : ColumnIndex(reference);
                if (column >= MaxColumns)
                {
                    throw new InvalidDataException($"adres komórki {reference} poza zakresem arkusza");
                }

                position = column + 1;
                var type = (string?)c.Attribute("t");
                var raw = c.Element(Main + "v")?.Value;
                var value = type switch
                {
                    "s" when int.TryParse(raw, out var i) && i < shared.Count => shared[i],
                    "inlineStr" => string.Concat(c.Descendants(Main + "t").Select(t => t.Value)),
                    _ => raw ?? string.Empty,
                };
                cells[column] = value;
            }

            if (cells.Count == 0)
            {
                continue;
            }

            var array = new string[cells.Keys.Max() + 1];
            for (var i = 0; i < array.Length; i++)
            {
                array[i] = cells.TryGetValue(i, out var v) ? v : string.Empty;
            }

            rows.Add(array);
        }

        return rows;
    }

    private static int ColumnIndex(string reference)
    {
        var n = 0;
        foreach (var ch in reference)
        {
            if (!char.IsLetter(ch))
            {
                break;
            }

            n = n * 26 + (char.ToUpperInvariant(ch) - 'A' + 1);
        }

        return n - 1;
    }
}
