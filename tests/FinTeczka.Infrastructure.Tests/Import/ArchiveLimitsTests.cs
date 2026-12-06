using System.IO.Compression;
using System.Text;
using FinTeczka.Application.Import;
using FinTeczka.Domain.Common;
using FinTeczka.Infrastructure.Import.Brokers;
using FinTeczka.Infrastructure.Import.Common;

namespace FinTeczka.Infrastructure.Tests.Import;

/// <summary>Pliki skompresowane z importu (XLSX, ZIP z Portfolio Performance) nie mogą wyczerpać pamięci serwera.</summary>
public class ArchiveLimitsTests
{
    [Fact]
    public void Reading_past_the_limit_stops_with_a_readable_error()
    {
        using var stream = new LimitedReadStream(new MemoryStream(new byte[1000]), 100, "Plik testowy");
        using var reader = new StreamReader(stream);

        var error = Assert.Throws<DomainException>(() => reader.ReadToEnd());
        Assert.StartsWith("Plik testowy: rozpakowane dane przekraczają", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Xlsx_cell_address_beyond_the_last_column_is_rejected_instead_of_allocating_millions_of_cells()
    {
        var xlsx = Zip(
            ("xl/workbook.xml", """<workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="Cash Operations" r:id="rId1"/></sheets></workbook>"""),
            ("xl/_rels/workbook.xml.rels", """<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Target="worksheets/sheet1.xml"/></Relationships>"""),
            ("xl/worksheets/sheet1.xml", """<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData><row r="1"><c r="ZZZZZZ1"><v>1</v></c></row></sheetData></worksheet>"""));

        Assert.Throws<InvalidDataException>(() => new XlsxReader(xlsx));
        Assert.Throws<DomainException>(() => new XtbImporter().Parse([new ImportFile("PLN_1_2025-01-01_2025-03-31.xlsx", xlsx)]));
    }

    [Fact]
    public async Task Xlsx_row_number_far_beyond_the_last_excel_row_is_rejected_quickly_instead_of_reading_billions_of_empty_rows()
    {
        // Plik ok. 1 KB z samym wierszem r="2000000000": ExcelDataReader uzupełnia lukę pustymi wierszami bez kolumn, których limit komórek
        // nie liczył - wcześniej odczyt (import mediów i obligacji) zajmował rdzeń procesora na minuty.
        var xlsx = Workbook("""<row r="2000000000"/>""");

        var errors = await Task.Run(() => new[]
        {
            Assert.Throws<DomainException>(() => SpreadsheetReader.FirstSheet(xlsx)),
            Assert.Throws<DomainException>(() => SpreadsheetReader.AllSheets(xlsx)),
        }).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.All(errors, e => Assert.Contains("wierszy", e.Message, StringComparison.Ordinal));
        // Ostatni wiersz, jaki mieści Excel, jeszcze się czyta.
        var last = await Task.Run(() => SpreadsheetReader.FirstSheet(Workbook($"""<row r="{SpreadsheetReader.MaxRows}"><c r="A{SpreadsheetReader.MaxRows}"><v>5</v></c></row>""")))
            .WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(["5"], Assert.Single(last));
    }

    /// <summary>Minimalny plik XLSX z jednym arkuszem o podanych wierszach.</summary>
    private static byte[] Workbook(string rows) => Zip(
        ("[Content_Types].xml", """<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/></Types>"""),
        ("_rels/.rels", """<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>"""),
        ("xl/workbook.xml", """<workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="Odczyty" sheetId="1" r:id="rId1"/></sheets></workbook>"""),
        ("xl/_rels/workbook.xml.rels", """<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/></Relationships>"""),
        ("xl/worksheets/sheet1.xml", $"""<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData>{rows}</sheetData></worksheet>"""));

    private static byte[] Zip(params (string Path, string Content)[] entries)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in entries)
            {
                using var writer = new StreamWriter(zip.CreateEntry(path).Open(), Encoding.UTF8);
                writer.Write(content);
            }
        }

        return buffer.ToArray();
    }
}
