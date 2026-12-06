using System.Collections.Concurrent;
using System.Globalization;
using FinTeczka.Infrastructure.Reports.Pdf;

namespace FinTeczka.Infrastructure.Reports;

/// <summary>
/// Kroje raportów PDF - te same co w aplikacji (wwwroot/app.css): Barlow (tekst), Barlow Semi Condensed (tytuły, nagłówki sekcji i kolumn),
/// IBM Plex Mono (kwoty). Pliki TTF są zasobami zestawu (licencje OFL obok, w Data/Fonts), wczytywane raz na proces.
/// </summary>
public sealed class PdfFonts
{
    private static readonly ConcurrentDictionary<string, TrueTypeFont> Programs = new(StringComparer.Ordinal);

    public PdfFonts(float size)
    {
        var heading = Load("BarlowSemiCondensed-SemiBold.ttf");
        Body = new PdfFont(Load("Barlow-Regular.ttf"), size);
        Bold = new PdfFont(Load("Barlow-SemiBold.ttf"), size);
        Small = Body with { Size = size - 1.5f };
        Title = new PdfFont(heading, 21f);
        Heading = new PdfFont(heading, 12.5f);
        TableHeader = new PdfFont(heading, size - 0.5f);
        Number = new PdfFont(Load("IBMPlexMono-Regular.ttf"), size - 0.5f);
        NumberBold = new PdfFont(Load("IBMPlexMono-SemiBold.ttf"), size - 0.5f);
    }

    /// <summary>Tekst.</summary>
    public PdfFont Body { get; }

    /// <summary>Tekst wyróżniony (nagłówki wpisów, wiersze sum).</summary>
    public PdfFont Bold { get; }

    /// <summary>Opisy i uwagi drobnym drukiem.</summary>
    public PdfFont Small { get; }

    /// <summary>Tytuł dokumentu.</summary>
    public PdfFont Title { get; }

    /// <summary>Nagłówek sekcji.</summary>
    public PdfFont Heading { get; }

    /// <summary>Nagłówki kolumn tabel i wiersze grup.</summary>
    public PdfFont TableHeader { get; }

    /// <summary>Kwoty i liczby w tabelach - krój o stałej szerokości.</summary>
    public PdfFont Number { get; }

    /// <summary>Kwoty w wierszach sum.</summary>
    public PdfFont NumberBold { get; }

    public static PdfFont Sized(PdfFont font, float size) => font with { Size = size };

    private static TrueTypeFont Load(string name) => Programs.GetOrAdd(name, static file =>
    {
        using var stream = typeof(PdfFonts).Assembly.GetManifestResourceStream($"FinTeczka.Infrastructure.Data.Fonts.{file}")
                           ?? throw new InvalidOperationException($"Brak czcionki {file}.");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return TrueTypeFont.Load(memory.ToArray());
    });
}

/// <summary>
/// Dokument raportu: strony A4 (pionowe albo poziome) z marginesami, stopka każdej strony z numerem i liczbą stron (dopisywana przy zapisie,
/// gdy liczba stron jest już znana), metadane i zapis - z hasłem zaszyfrowany AES-256.
/// </summary>
public sealed class PdfReportDocument
{
    /// <summary>Wysokość stopki pod obszarem treści.</summary>
    private const float FooterHeight = 24;

    private readonly PdfDocumentWriter writer;
    private (PdfFonts Fonts, string Text)? footer;

    public PdfReportDocument(string title, bool landscape = false, float margin = 36)
    {
        writer = new PdfDocumentWriter { Title = title, Author = "FinTeczka" };
        (PageWidth, PageHeight) = landscape ? ((float)PdfDocumentWriter.A4Height, (float)PdfDocumentWriter.A4Width)
            : ((float)PdfDocumentWriter.A4Width, (float)PdfDocumentWriter.A4Height);
        Margin = margin;
    }

    public float PageWidth { get; }
    public float PageHeight { get; }
    public float Margin { get; }

    /// <summary>Szerokość obszaru treści.</summary>
    public float Width => PageWidth - 2 * Margin;

    /// <summary>Wysokość obszaru treści - bez stopki.</summary>
    public float Height => PageHeight - 2 * Margin - (footer is null ? 0 : FooterHeight);

    public PdfPage AddPage() => writer.AddPage(PageWidth, PageHeight, Margin);

    /// <summary>Stopka każdej strony; ustawiana przed treścią - zmniejsza obszar treści.</summary>
    public void SetFooter(PdfFonts fonts, string text) => footer = (fonts, text);

    public byte[] Save(string? password = null)
    {
        if (footer is { } f)
        {
            var count = writer.Pages.Count;
            for (var i = 0; i < count; i++)
            {
                var page = writer.Pages[i];
                page.DrawLine(PdfLayout.Border, 0.5, 0, Height + 4, Width, Height + 4);
                page.DrawText(f.Fonts.Small, PdfLayout.Muted, 0, Height + 9, PdfLayout.Clean(f.Text));
                page.DrawText(f.Fonts.Small, PdfLayout.Muted, Width - 60, Height + 9, $"Strona {i + 1} z {count}");
            }
        }

        return writer.Save(password);
    }
}

/// <summary>Krawędź komórki: grubość i kolor (bez koloru - niewidoczna, ale jak w dotychczasowym układzie zajmuje miejsce w wysokości wiersza).</summary>
public readonly record struct PdfBorder(float Width, PdfColor? Color)
{
    /// <summary>Niewidoczna krawędź o grubości 1 pt - domyślna.</summary>
    public static readonly PdfBorder Transparent = new(1, null);
}

/// <summary>Komórka tabeli: tekst (\n - nowa linia), krój, kolor, tło, wyrównanie i krawędzie górna i dolna.</summary>
public sealed class PdfTableCell(PdfFont font)
{
    public string Value { get; set; } = string.Empty;
    public PdfFont Font { get; set; } = font;
    public PdfColor TextColor { get; set; } = PdfLayout.Text;
    public PdfColor? Background { get; set; }
    public bool AlignRight { get; set; }
    public PdfBorder Top { get; set; } = PdfBorder.Transparent;
    public PdfBorder Bottom { get; set; } = PdfBorder.Transparent;
}

public sealed class PdfTableRow
{
    public PdfTableRow(int columns, PdfFont font) => Cells = Enumerable.Range(0, columns).Select(_ => new PdfTableCell(font)).ToArray();

    public PdfTableCell[] Cells { get; }
}

/// <summary>Kolumna tabeli; bez szerokości - dzieli z innymi takimi kolumnami miejsce, którego nie zajęły kolumny o podanej szerokości.</summary>
public sealed class PdfTableColumn
{
    public float? Width { get; set; }
}

/// <summary>Tabela raportu: kolumny, nagłówek kolumn (powtarzany na każdej stronie) i wiersze; dopełnienie komórek w punktach.</summary>
public sealed class PdfTable
{
    public PdfTable(int columns, PdfFont font) => (Columns, Font) = (Enumerable.Range(0, columns).Select(_ => new PdfTableColumn()).ToList(), font);

    public List<PdfTableColumn> Columns { get; }

    /// <summary>Krój pustych komórek nowych wierszy.</summary>
    public PdfFont Font { get; }

    public PdfTableRow? Header { get; set; }

    public List<PdfTableRow> Rows { get; } = [];

    public (float Left, float Right, float Top, float Bottom) Padding { get; set; } = (2, 2, 2, 2);

    public PdfTableRow AddRow()
    {
        var row = new PdfTableRow(Columns.Count, Font);
        Rows.Add(row);
        return row;
    }
}

/// <summary>
/// Wspólne elementy raportów PDF (PIT-38, raport roczny, czerwona teczka) w stylu dokumentowym aplikacji: tytuł z paskiem akcentu, nagłówki sekcji
/// wersalikami w kolorze akcentu, tabele jak <c>table.simple</c> (nagłówek na tle, linia akcentu pod nim, poziome linie i pasy wierszy, kwoty
/// w kroju o stałej szerokości). Wiersz tabeli nie dzieli się między strony, a nagłówek kolumn powtarza się na każdej stronie. Odstępy, dopełnienia
/// i wysokości wierszy jak w raportach z biblioteki Syncfusion (zmierzone z wygenerowanych plików) - wygląd bez zmian po przejściu na własny generator.
/// </summary>
public static class PdfLayout
{
    // Kolory jasnego motywu aplikacji (app.css, :root) - druk na białym papierze.
    public static readonly PdfColor Text = new(0x1C, 0x1E, 0x21);
    public static readonly PdfColor Text2 = new(0x4A, 0x4F, 0x55);
    public static readonly PdfColor Muted = new(0x5E, 0x63, 0x68);
    public static readonly PdfColor Accent = new(0x1D, 0x3B, 0x6E);
    public static readonly PdfColor Positive = new(0x16, 0x5B, 0x3F);
    public static readonly PdfColor Negative = new(0x8F, 0x24, 0x24);
    /// <summary>Kolor czerwonej teczki (--red-folder).</summary>
    public static readonly PdfColor RedFolder = new(0x8F, 0x24, 0x24);
    public static readonly PdfColor Border = new(0xCF, 0xCB, 0xC2);
    private static readonly PdfColor Surface = new(0xF0, 0xEF, 0xEA);
    private static readonly PdfColor Surface2 = new(0xE6, 0xE4, 0xDD);
    /// <summary>Pas co drugiego wiersza: --surface-2 w 45% na białym tle (jak w tabelach aplikacji).</summary>
    private static readonly PdfColor Stripe = new(0xF4, 0xF3, 0xEF);

    /// <summary>Pierwsza kolumna tabeli zaczyna się pół punktu od lewej krawędzi (jak w dotychczasowym układzie).</summary>
    private const float TableInset = 0.5f;

    private static readonly CultureInfo Pl = new("pl-PL");

    /// <summary>
    /// Znaki, których nie ma w osadzonych krojach, zastąpione najbliższymi - inaczej w PDF zostałby pusty prostokąt (np. „Podatki → Stawki z umów”
    /// w uwagach rozliczenia).
    /// </summary>
    public static string Clean(string text) => text.Replace('→', '›').Replace('←', '‹').Replace("☐", "•").Replace("□", "•");

    /// <summary>Tytuł dokumentu jak nagłówek raportu w aplikacji: na tle karty z paskiem akcentu po lewej, pod nim opis szarym tekstem.</summary>
    public static float Title(PdfReportDocument document, PdfPage page, PdfFonts fonts, string title, string subtitle, PdfColor accent)
    {
        page.FillRectangle(Surface, 0, 0, document.Width, 40);
        page.FillRectangle(accent, 0, 0, 4, 40);
        page.DrawText(fonts.Title, Text, 14, 8, Clean(title));
        var (_, y) = Paragraph(document, page, 48, fonts.Body, subtitle, Muted);
        return y + 2;
    }

    /// <summary>Nagłówek sekcji: wersalikami w kolorze akcentu z linią pod spodem; za blisko dołu strony - od nowej strony, żeby nie został sam.</summary>
    public static (PdfPage, float) Section(PdfReportDocument document, PdfPage page, float y, PdfFonts fonts, string title, PdfColor accent)
    {
        if (y > document.Height - 100)
        {
            page = document.AddPage();
            y = 0;
        }

        y += 12;
        page.DrawText(fonts.Heading, accent, 0, y, Clean(title).ToUpper(Pl));
        y += 19;
        page.DrawLine(Border, 0.8, 0, y, document.Width, y);
        return (page, y + 6);
    }

    /// <summary>Akapit zawijany do szerokości strony; linie, które się nie mieszczą, przechodzą na następną stronę.</summary>
    public static (PdfPage, float) Paragraph(PdfReportDocument document, PdfPage page, float y, PdfFont font, string text, PdfColor? color = null)
    {
        foreach (var line in Wrap(Clean(text), font, document.Width))
        {
            if (y + font.Height > document.Height)
            {
                page = document.AddPage();
                y = 0;
            }

            page.DrawText(font, color ?? Text, 0, y, line);
            y += font.Height;
        }

        return (page, y + 3);
    }

    /// <summary>Tabela z nagłówkiem kolumn, który powtarza się na każdej kolejnej stronie.</summary>
    public static PdfTable Table(PdfFonts fonts, params string[] titles)
    {
        var table = new PdfTable(titles.Length, fonts.Body) { Header = new PdfTableRow(titles.Length, fonts.TableHeader) };
        for (var i = 0; i < titles.Length; i++)
        {
            var cell = table.Header.Cells[i];
            (cell.Value, cell.TextColor, cell.Background) = (Clean(titles[i]).ToUpper(Pl), Text2, Surface2);
        }

        return table;
    }

    /// <summary>Tabela bez nagłówka kolumn (np. rozpiska: etykieta i kwota).</summary>
    public static PdfTable Table(PdfFonts fonts, int columns) => new(columns, fonts.Body);

    /// <summary>Wiersz grupy w tabeli (np. „Część C …” w rozpisce) - na tle karty, krojem nagłówków.</summary>
    public static PdfTableRow AddGroupRow(PdfTable table, PdfFonts fonts, string label)
    {
        var row = table.AddRow();
        for (var i = 0; i < row.Cells.Length; i++)
        {
            (row.Cells[i].Value, row.Cells[i].Font, row.Cells[i].Background) = (i == 0 ? Clean(label) : string.Empty, fonts.TableHeader, Surface);
        }

        return row;
    }

    public static PdfTableRow AddRow(PdfTable table, PdfFont font, params string[] values)
    {
        var row = table.AddRow();
        for (var i = 0; i < values.Length; i++)
        {
            (row.Cells[i].Value, row.Cells[i].Font) = (Clean(values[i]), font);
        }

        return row;
    }

    /// <summary>
    /// Kolumny liczb (kwoty, ilości, kursy): do prawej i krojem o stałej szerokości - pogrubione w wierszach sum. Nagłówki tych kolumn też do prawej.
    /// Wywoływać po dodaniu wszystkich wierszy.
    /// </summary>
    public static void Numbers(PdfTable table, PdfFonts fonts, params int[] columns)
    {
        foreach (var column in columns)
        {
            if (table.Header is { } header)
            {
                header.Cells[column].AlignRight = true;
            }

            foreach (var row in table.Rows)
            {
                var cell = row.Cells[column];
                cell.AlignRight = true;
                if (cell.Font != fonts.TableHeader)
                {
                    cell.Font = cell.Font == fonts.Bold ? fonts.NumberBold : fonts.Number;
                }
            }
        }
    }

    /// <summary>
    /// Wygląd tabeli jak w aplikacji: poziome linie, pasy co drugiego wiersza, linia akcentu pod nagłówkiem kolumn. Wiersz nie dzieli się między
    /// strony - przeniesiony w całości, nie urwany na dole strony.
    /// </summary>
    public static void StyleTable(PdfTable table)
    {
        table.Padding = (5, 5, 3, 3);
        var line = new PdfBorder(0.5f, Border);
        if (table.Header is { } header)
        {
            foreach (var cell in header.Cells)
            {
                (cell.Top, cell.Bottom) = (line, new PdfBorder(1.2f, Accent));
            }
        }

        var index = 0;
        foreach (var row in table.Rows)
        {
            // Wiersz grupy (z własnym tłem) zaczyna pasy od nowa - pierwszy wiersz pod nim jest jasny.
            if (row.Cells[0].Background is not null)
            {
                index = 0;
                foreach (var cell in row.Cells)
                {
                    (cell.Top, cell.Bottom) = (PdfBorder.Transparent, line);
                }

                continue;
            }

            var stripe = index++ % 2 == 1;
            foreach (var cell in row.Cells)
            {
                (cell.Top, cell.Bottom) = (PdfBorder.Transparent, line);
                if (stripe && cell.Background is null)
                {
                    cell.Background = Stripe;
                }
            }
        }
    }

    /// <summary>Tabela bez linii (podsumowania: etykieta i kwota); wiersz też nie dzieli się między strony.</summary>
    public static void StyleBorderless(PdfTable table)
    {
        table.Padding = (2, 6, 2, 2);
        foreach (var cell in table.Rows.SelectMany(r => r.Cells))
        {
            (cell.Top, cell.Bottom) = (PdfBorder.Transparent, PdfBorder.Transparent);
        }
    }

    /// <summary>Tabela od <paramref name="y"/>; wiersz, który nie mieści się na stronie, idzie na następną - z nagłówkiem kolumn.</summary>
    public static (PdfPage, float) DrawGrid(PdfReportDocument document, PdfTable table, PdfPage page, float y)
    {
        var widths = ColumnWidths(table, document.Width);
        var header = table.Header is { } h ? Layout(table, h, widths) : null;
        var first = true;
        foreach (var row in table.Rows)
        {
            // Wiersz wyższy niż cała strona (bardzo długi opis) - w częściach na kolejnych stronach, a nie poza dolną krawędzią.
            foreach (var layout in Split(table, Layout(table, row, widths), document.Height - (header?.Height ?? 0)))
            {
                var needed = layout.Height + (first && header is not null ? header.Height : 0);
                if (y + needed > document.Height && y > 0)
                {
                    page = document.AddPage();
                    y = 0;
                    first = true;
                }

                if (first && header is not null)
                {
                    y = Draw(page, table, header, y);
                }

                y = Draw(page, table, layout, y);
                first = false;
            }
        }

        if (table.Rows.Count == 0 && header is not null)
        {
            y = Draw(page, table, header, y);
        }

        return (page, y + 4);
    }

    public static void AddFooter(PdfReportDocument document, PdfFonts fonts, string text) => document.SetFooter(fonts, text);

    /// <summary>Szerokości kolumn: podane wprost, a reszta miejsca po równo między kolumny bez szerokości.</summary>
    private static float[] ColumnWidths(PdfTable table, float width)
    {
        var free = table.Columns.Count(c => c.Width is null);
        var rest = free == 0 ? 0 : (width - table.Columns.Sum(c => c.Width ?? 0)) / free;
        return table.Columns.Select(c => c.Width ?? rest).ToArray();
    }

    private sealed record RowLayout(PdfTableRow Row, float[] X, float[] Widths, List<string>[] Lines, PdfFont[] Fonts, float Height);

    /// <summary>Wiersz mieszczący się na stronie - bez zmian; wyższy - części po tyle linii, ile zmieści pusta strona (z nagłówkiem kolumn).</summary>
    private static IEnumerable<RowLayout> Split(PdfTable table, RowLayout layout, float available)
    {
        if (layout.Height <= available)
        {
            yield return layout;
            yield break;
        }

        var cells = layout.Row.Cells;
        var borders = cells.Max(c => 2 * (c.Top.Width + c.Bottom.Width));
        var lineHeight = layout.Fonts.Max(f => f.Height);
        var perPart = Math.Max(1, (int)((available - table.Padding.Top - table.Padding.Bottom - borders) / lineHeight));
        var longest = layout.Lines.Max(l => l.Count);
        for (var start = 0; start < longest; start += perPart)
        {
            var lines = layout.Lines.Select(l => l.Skip(start).Take(perPart).ToList()).ToArray();
            var height = lines.Select((l, i) => l.Count * layout.Fonts[i].Height + 2 * (cells[i].Top.Width + cells[i].Bottom.Width)).Max();
            yield return layout with { Lines = lines, Height = height + table.Padding.Top + table.Padding.Bottom };
        }
    }

    /// <summary>Najmniejszy rozmiar liczby zmniejszanej, żeby zmieściła się w kolumnie (ułamek rozmiaru komórki).</summary>
    private const float MinNumberScale = 0.75f;

    /// <summary>
    /// Krój komórki: liczba (komórka do prawej, jedno słowo - polski zapis rozdziela tysiące twardą spacją) szersza niż kolumna dostaje
    /// mniejszy rozmiar zamiast łamania w środku („-12,3” i „4%” w dwóch liniach); dopiero gdy i to nie wystarcza - łamanie jak dotąd.
    /// </summary>
    private static PdfFont CellFont(PdfTableCell cell, float available)
    {
        var width = cell.Font.Width(cell.Value);
        return cell.AlignRight && width > available && available > 0 && !cell.Value.Contains(' ', StringComparison.Ordinal)
               && !cell.Value.Contains('\n', StringComparison.Ordinal)
            ? cell.Font with { Size = cell.Font.Size * Math.Max(MinNumberScale, available / width) }
            : cell.Font;
    }

    /// <summary>
    /// Wiersz: linie tekstu w komórkach i wysokość - najwyższa treść z dopełnieniem góra i dół oraz podwójną grubością krawędzi górnej
    /// i dolnej (tak liczył wysokość wiersza dotychczasowy układ, więc odstępy w tabelach zostają te same).
    /// </summary>
    private static RowLayout Layout(PdfTable table, PdfTableRow row, float[] widths)
    {
        var (x, cellWidths) = (new float[widths.Length], new float[widths.Length]);
        var lines = new List<string>[widths.Length];
        var fonts = new PdfFont[widths.Length];
        var (left, height) = (0f, 0f);
        for (var i = 0; i < widths.Length; i++)
        {
            (x[i], cellWidths[i]) = i == 0 ? (TableInset, widths[0] - TableInset) : (left, widths[i]);
            left += widths[i];
            var cell = row.Cells[i];
            var available = cellWidths[i] - table.Padding.Left - table.Padding.Right;
            fonts[i] = CellFont(cell, available);
            lines[i] = Wrap(cell.Value, fonts[i], available);
            var content = (cell.Value.Length == 0 ? 0 : lines[i].Count * fonts[i].Height) + 2 * (cell.Top.Width + cell.Bottom.Width);
            height = Math.Max(height, content);
        }

        return new RowLayout(row, x, cellWidths, lines, fonts, height + table.Padding.Top + table.Padding.Bottom);
    }

    private static float Draw(PdfPage page, PdfTable table, RowLayout layout, float y)
    {
        for (var i = 0; i < layout.X.Length; i++)
        {
            var cell = layout.Row.Cells[i];
            var (x, width) = (layout.X[i], layout.Widths[i]);
            if (cell.Background is { } background)
            {
                page.FillRectangle(background, x, y, width, layout.Height);
            }

            var top = y + table.Padding.Top;
            var font = layout.Fonts[i];
            foreach (var line in layout.Lines[i])
            {
                var left = cell.AlignRight ? x + width - table.Padding.Right - font.Width(line) : x + table.Padding.Left;
                page.DrawText(font, cell.TextColor, left, top, line);
                top += font.Height;
            }

            if (cell.Top.Color is { } topColor)
            {
                page.DrawLine(topColor, cell.Top.Width, x, y, x + width, y);
            }

            if (cell.Bottom.Color is { } bottomColor)
            {
                page.DrawLine(bottomColor, cell.Bottom.Width, x, y + layout.Height, x + width, y + layout.Height);
            }
        }

        return y + layout.Height;
    }

    /// <summary>Tekst w liniach do szerokości: znak nowej linii zaczyna linię, słowa przenoszone w całości, za długie słowo dzielone na znaki.</summary>
    internal static List<string> Wrap(string text, PdfFont font, float width)
    {
        var lines = new List<string>();
        foreach (var paragraph in text.Split('\n'))
        {
            var line = string.Empty;
            foreach (var word in paragraph.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = line.Length == 0 ? word : line + " " + word;
                if (font.Width(candidate) <= width)
                {
                    line = candidate;
                    continue;
                }

                if (line.Length > 0)
                {
                    lines.Add(line);
                }

                line = word;
                while (font.Width(line) > width && line.Length > 1)
                {
                    var fit = 1;
                    while (fit < line.Length && font.Width(line[..(fit + 1)]) <= width)
                    {
                        fit++;
                    }

                    lines.Add(line[..fit]);
                    line = line[fit..];
                }
            }

            lines.Add(line);
        }

        return lines;
    }
}
