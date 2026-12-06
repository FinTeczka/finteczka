using System.Text;
using FinTeczka.Infrastructure.Reports;
using FinTeczka.Infrastructure.Reports.Pdf;
using FinTeczka.Infrastructure.Tests.TestSupport;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Exceptions;

namespace FinTeczka.Infrastructure.Tests.Reports;

/// <summary>
/// Własny generator PDF (etap 7 migracji, docs/plan-migracji-radzen.md): tekst z polskimi znakami we wszystkich czcionkach raportów,
/// podzbiór glifów i szyfrowanie AES-256 - sprawdzane niezależną implementacją czytnika PDF (PdfPig).
/// </summary>
public class PdfDocumentWriterTests
{
    private const string Password = "burekkrakowzielony";

    /// <summary>Polskie litery małe i wielkie, twarda spacja tysięcy (jak w <c>Fmt</c>), półpauza, punktor i kropka środkowa.</summary>
    private const string Sample = "Zażółć gęślą jaźń – ZAŻÓŁĆ GĘŚLĄ JAŹŃ: 1 234,56 zł • 7,5% · 03.11.2026";

    private static readonly string[] FontFiles =
        ["Barlow-Regular.ttf", "Barlow-SemiBold.ttf", "BarlowSemiCondensed-SemiBold.ttf", "IBMPlexMono-Regular.ttf", "IBMPlexMono-SemiBold.ttf"];

    [Fact]
    public void Report_fonts_have_glyphs_for_every_character_of_the_sample()
    {
        foreach (var file in FontFiles)
        {
            var font = LoadFont(file);
            var missing = Sample.EnumerateRunes().Where(r => font.GlyphOf(r.Value) == 0).Select(r => r.ToString()).ToList();
            Assert.True(missing.Count == 0, $"{file}: brak glifów {string.Join(' ', missing)}");
        }
    }

    [Fact]
    public void Text_in_every_report_font_is_read_back_with_polish_characters()
    {
        using var document = PdfDocument.Open(Build().Save());

        Assert.Equal(2, document.NumberOfPages);
        Assert.Equal(FontFiles.Length, Occurrences(PageText(document, 1), Sample));
        Assert.Contains("Strona pozioma", PageText(document, 2), StringComparison.Ordinal);
        var landscape = document.GetPage(2);
        Assert.True(landscape.Width > landscape.Height);
        Assert.Equal("Próba generatora", document.Information.Title);
    }

    [Fact]
    public void Encrypted_document_opens_only_with_the_password()
    {
        var pdf = Build().Save(Password);

        Assert.Throws<PdfDocumentEncryptedException>(() => PdfDocument.Open(pdf).Dispose());
        Assert.ThrowsAny<Exception>(() => PdfDocument.Open(pdf, new ParsingOptions { Password = "burekkrakow" }).Dispose());
        using var document = PdfDocument.Open(pdf, new ParsingOptions { Password = Password });
        Assert.Equal(FontFiles.Length, Occurrences(PageText(document, 1), Sample));
        Assert.Equal("Próba generatora", document.Information.Title);
        // Tytuł w metadanych jest zaszyfrowany - w pliku nie ma go otwartym tekstem (UTF-16BE).
        Assert.Equal(-1, pdf.AsSpan().IndexOf(Encoding.BigEndianUnicode.GetBytes("Próba")));
    }

    [Fact]
    public void Font_subset_keeps_the_document_small()
    {
        var fontsSize = FontFiles.Sum(f => FontBytes(f).Length);

        var pdf = Build().Save();

        // Pięć pełnych czcionek to ok. 600 KB; podzbiór kilkudziesięciu glifów z tabelami szerokości i hintingu - ok. 10 KB na czcionkę.
        Assert.True(pdf.Length < fontsSize / 6, $"PDF ma {pdf.Length} B przy czcionkach {fontsSize} B");
    }

    [Fact]
    public void Password_hash_depends_on_password_and_salt()
    {
        byte[] salt = [1, 2, 3, 4, 5, 6, 7, 8];
        var hash = PdfAes256Encryption.Hash(PdfAes256Encryption.PreparePassword(Password), salt, []);

        Assert.Equal(32, hash.Length);
        Assert.Equal(hash, PdfAes256Encryption.Hash(PdfAes256Encryption.PreparePassword(Password), salt, []));
        Assert.NotEqual(hash, PdfAes256Encryption.Hash(PdfAes256Encryption.PreparePassword(Password + "x"), salt, []));
        Assert.NotEqual(hash, PdfAes256Encryption.Hash(PdfAes256Encryption.PreparePassword(Password), [8, 7, 6, 5, 4, 3, 2, 1], []));
    }

    /// <summary>Próbki do ręcznego sprawdzenia w przeglądarkach PDF (qpdf, poppler, pdf.js, telefon) - <see cref="PdfSamples"/>.</summary>
    [Fact]
    public void Writes_pdf_samples_when_requested()
    {
        PdfSamples.Write("proba-generatora.pdf", Build().Save());
        PdfSamples.Write("proba-generatora-haslo.pdf", Build().Save(Password));
    }

    private static PdfDocumentWriter Build()
    {
        var writer = new PdfDocumentWriter { Title = "Próba generatora", Created = new DateTimeOffset(2026, 11, 18, 10, 0, 0, TimeSpan.FromHours(1)) };
        var text = new PdfColor(0x1C, 0x1E, 0x21);
        var page = writer.AddPage();
        page.FillRectangle(new PdfColor(0xF0, 0xEF, 0xEA), 40, 40, 515, 40 + FontFiles.Length * 28);
        page.FillRectangle(new PdfColor(0x1D, 0x3B, 0x6E), 40, 40, 4, 40 + FontFiles.Length * 28);
        var y = 56.0;
        foreach (var file in FontFiles)
        {
            page.DrawText(new PdfFont(LoadFont(file), 12), text, 54, y, Sample);
            page.DrawLine(new PdfColor(0xCF, 0xCB, 0xC2), 0.5, 54, y + 20, 545, y + 20);
            y += 28;
        }

        var landscape = writer.AddPage(PdfDocumentWriter.A4Height, PdfDocumentWriter.A4Width, margin: 36);
        landscape.DrawText(new PdfFont(LoadFont(FontFiles[0]), 14), new PdfColor(0x8F, 0x24, 0x24), 4, 4, "Strona pozioma - Zażółć gęślą jaźń");
        return writer;
    }

    [Fact]
    public void Table_row_taller_than_a_page_continues_on_the_next_pages()
    {
        // Wpis z bardzo długą notatką (np. instrukcja dla bliskich): wiersz w częściach na kolejnych stronach, a nie poza dolną krawędzią.
        var fonts = new PdfFonts(9f);
        var document = new PdfReportDocument("Długi wiersz");
        var table = new PdfTable(2, fonts.Body);
        var row = table.AddRow();
        row.Cells[0].Value = "Notatka";
        row.Cells[1].Value = string.Join("\n", Enumerable.Range(1, 150).Select(i => $"Linia {i}"));

        var (page, y) = PdfLayout.DrawGrid(document, table, document.AddPage(), 0);
        using var pdf = PdfDocument.Open(document.Save());

        Assert.True(pdf.NumberOfPages >= 3);
        Assert.InRange(y, 0, document.Height);
        var text = string.Concat(Enumerable.Range(1, pdf.NumberOfPages).Select(p => PageText(pdf, p)));
        Assert.Contains("Linia 1Linia 2", text, StringComparison.Ordinal);
        Assert.EndsWith("Linia 150", text, StringComparison.Ordinal); // wszystkie linie, ostatnia na ostatniej stronie
        Assert.NotNull(page);
    }

    [Fact]
    public void Text_outside_the_font_is_drawn_as_a_question_mark_and_decomposed_letters_are_composed()
    {
        var font = LoadFont("Barlow-Regular.ttf");

        // „ą” z „a” i ogonka (tekst z Maca), tabulator, znak sterujący i emotikona, której Barlow nie ma.
        Assert.Equal("ząb x ?", font.Printable("za\u0328b\tx\u0001 \U0001F600"));
        Assert.Equal("Zwykły tekst", font.Printable("Zwykły tekst"));
        Assert.Equal(font.Width("ząb", 10), font.Width(font.Printable("za\u0328b"), 10));
    }

    private static string PageText(PdfDocument document, int page) => string.Concat(document.GetPage(page).Letters.Select(l => l.Value));

    private static int Occurrences(string text, string value)
    {
        var (count, at) = (0, 0);
        while ((at = text.IndexOf(value, at, StringComparison.Ordinal)) >= 0)
        {
            (count, at) = (count + 1, at + value.Length);
        }

        return count;
    }

    private static TrueTypeFont LoadFont(string file) => TrueTypeFont.Load(FontBytes(file));

    private static byte[] FontBytes(string file)
    {
        using var stream = typeof(PdfDocumentWriter).Assembly.GetManifestResourceStream($"FinTeczka.Infrastructure.Data.Fonts.{file}")
                           ?? throw new InvalidOperationException($"Brak czcionki {file}.");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }
}
