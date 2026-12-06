using System.Globalization;
using System.IO.Compression;
using System.Security;
using System.Text;

namespace FinTeczka.Infrastructure.Tests.TestSupport;

/// <summary>
/// Buduje minimalny plik XLSX do testów: teksty jako współdzielone napisy, liczby i daty (seryjne) jako wartości,
/// <c>null</c> = pusta komórka (pominięta w XML, jak robi to Excel).
/// </summary>
internal static class XlsxBuilder
{
    public static byte[] Build(params (string Name, object?[][] Rows)[] sheets)
    {
        var shared = new List<string>();
        int Shared(string value)
        {
            var index = shared.IndexOf(value);
            if (index < 0)
            {
                shared.Add(value);
                index = shared.Count - 1;
            }

            return index;
        }

        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var workbook = new StringBuilder("""<?xml version="1.0" encoding="UTF-8"?><workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets>""");
            var rels = new StringBuilder("""<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">""");
            for (var s = 0; s < sheets.Length; s++)
            {
                workbook.Append(CultureInfo.InvariantCulture, $"""<sheet name="{SecurityElement.Escape(sheets[s].Name)}" sheetId="{s + 1}" r:id="rId{s + 1}"/>""");
                rels.Append(CultureInfo.InvariantCulture, $"""<Relationship Id="rId{s + 1}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet{s + 1}.xml"/>""");

                var sheet = new StringBuilder("""<?xml version="1.0" encoding="UTF-8"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData>""");
                for (var r = 0; r < sheets[s].Rows.Length; r++)
                {
                    sheet.Append(CultureInfo.InvariantCulture, $"""<row r="{r + 1}">""");
                    var row = sheets[s].Rows[r];
                    for (var c = 0; c < row.Length; c++)
                    {
                        var reference = $"{Column(c)}{r + 1}";
                        switch (row[c])
                        {
                            case null:
                                break;
                            case string text:
                                sheet.Append(CultureInfo.InvariantCulture, $"""<c r="{reference}" t="s"><v>{Shared(text)}</v></c>""");
                                break;
                            case DateTime date:
                                sheet.Append(CultureInfo.InvariantCulture, $"""<c r="{reference}"><v>{date.ToOADate().ToString("R", CultureInfo.InvariantCulture)}</v></c>""");
                                break;
                            case IFormattable number:
                                sheet.Append(CultureInfo.InvariantCulture, $"""<c r="{reference}"><v>{number.ToString(null, CultureInfo.InvariantCulture)}</v></c>""");
                                break;
                        }
                    }

                    sheet.Append("</row>");
                }

                sheet.Append("</sheetData></worksheet>");
                Write(zip, $"xl/worksheets/sheet{s + 1}.xml", sheet.ToString());
            }

            workbook.Append("</sheets></workbook>");
            rels.Append(CultureInfo.InvariantCulture, $"""<Relationship Id="rId{sheets.Length + 1}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/sharedStrings" Target="sharedStrings.xml"/>""");
            rels.Append("</Relationships>");
            Write(zip, "[Content_Types].xml",
                """<?xml version="1.0" encoding="UTF-8"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">"""
                + """<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/>"""
                + """<Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>"""
                + """<Override PartName="/xl/sharedStrings.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sharedStrings+xml"/>"""
                + string.Concat(sheets.Select((_, i) => $"""<Override PartName="/xl/worksheets/sheet{i + 1}.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>"""))
                + "</Types>");
            Write(zip, "_rels/.rels",
                """<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>""");
            Write(zip, "xl/workbook.xml", workbook.ToString());
            Write(zip, "xl/_rels/workbook.xml.rels", rels.ToString());
            Write(zip, "xl/sharedStrings.xml",
                """<?xml version="1.0" encoding="UTF-8"?><sst xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">"""
                + string.Concat(shared.Select(v => $"<si><t xml:space=\"preserve\">{SecurityElement.Escape(v)}</t></si>")) + "</sst>");
        }

        return ms.ToArray();
    }

    private static string Column(int index)
    {
        var name = string.Empty;
        for (index++; index > 0; index = (index - 1) / 26)
        {
            name = (char)('A' + (index - 1) % 26) + name;
        }

        return name;
    }

    private static void Write(ZipArchive zip, string path, string content)
    {
        using var writer = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
        writer.Write(content);
    }
}
