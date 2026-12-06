using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace FinTeczka.Infrastructure.Reports.Pdf;

/// <summary>Kolor RGB (0-255) - wypełnienia, linie i tekst.</summary>
public readonly record struct PdfColor(byte R, byte G, byte B)
{
    internal string Operands => string.Create(CultureInfo.InvariantCulture, $"{R / 255.0:0.###} {G / 255.0:0.###} {B / 255.0:0.###}");
}

/// <summary>Krój w rozmiarze (punkty): wysokość linii i szerokości tekstu do układu.</summary>
public sealed record PdfFont(TrueTypeFont Program, float Size)
{
    /// <summary>Nazwa rodziny kroju (np. „Barlow Semi Condensed”).</summary>
    public string Name => Program.FamilyName;

    /// <summary>Wysokość linii: wydłużenia górne i dolne z odstępem między liniami (tabela hhea) - jak w dotychczasowych raportach.</summary>
    public float Height => (Program.Ascender - Program.Descender + Program.LineGap) * Size / Program.UnitsPerEm;

    /// <summary>Odległość linii bazowej od górnej krawędzi linii.</summary>
    public float Ascent => Program.Ascender * Size / Program.UnitsPerEm;

    public float Width(string text) => (float)Program.Width(Program.Printable(text), Size);
}

/// <summary>Czcionka dokumentu: program TrueType i glify użyte na stronach (do podzbioru, szerokości /W i mapy ToUnicode).</summary>
public sealed class PdfFontResource
{
    private readonly SortedDictionary<ushort, string> used = [];

    internal PdfFontResource(TrueTypeFont font, string resourceName) => (Font, ResourceName) = (font, resourceName);

    public TrueTypeFont Font { get; }

    internal string ResourceName { get; }

    internal IReadOnlyDictionary<ushort, string> Used => used;

    /// <summary>Tekst jako numery glifów (kodowanie Identity-H, po dwa bajty) w zapisie szesnastkowym.</summary>
    internal string Encode(string text)
    {
        var hex = new StringBuilder(text.Length * 4 + 2).Append('<');
        foreach (var rune in text.EnumerateRunes())
        {
            var glyph = Font.GlyphOf(rune.Value);
            used.TryAdd(glyph, rune.ToString());
            hex.Append(glyph.ToString("X4", CultureInfo.InvariantCulture));
        }

        return hex.Append('>').ToString();
    }
}

/// <summary>
/// Strona dokumentu: współrzędne od lewego górnego rogu obszaru treści w punktach (1/72 cala), y rośnie w dół - jak na ekranie i w dotychczasowym
/// układzie raportów; obszar treści zaczyna się w <see cref="OffsetX"/>, <see cref="OffsetY"/> (marginesy), zapis w PDF odwraca oś y.
/// </summary>
public sealed class PdfPage
{
    private readonly StringBuilder content = new();
    private readonly HashSet<PdfFontResource> fonts = [];
    private readonly PdfDocumentWriter owner;

    internal PdfPage(PdfDocumentWriter owner, double width, double height) => (this.owner, Width, Height) = (owner, width, height);

    /// <summary>Pełny rozmiar strony.</summary>
    public double Width { get; }
    public double Height { get; }

    /// <summary>Początek obszaru treści (marginesy strony).</summary>
    public double OffsetX { get; init; }
    public double OffsetY { get; init; }

    internal string Content => content.ToString();

    internal IReadOnlyCollection<PdfFontResource> Fonts => fonts;

    public void FillRectangle(PdfColor color, double x, double y, double width, double height) =>
        Append($"{color.Operands} rg {N(OffsetX + x)} {N(Height - OffsetY - y - height)} {N(width)} {N(height)} re f");

    public void DrawLine(PdfColor color, double lineWidth, double x1, double y1, double x2, double y2) =>
        Append($"{color.Operands} RG {N(lineWidth)} w {N(OffsetX + x1)} {N(Height - OffsetY - y1)} m {N(OffsetX + x2)} {N(Height - OffsetY - y2)} l S");

    /// <summary>Tekst w jednej linii; <paramref name="top"/> - górna krawędź linii (linia bazowa niżej o wysokość wydłużeń górnych kroju).</summary>
    public void DrawText(PdfFont font, PdfColor color, double x, double top, string text)
    {
        if (text.Length == 0)
        {
            return; // pusty tekst nie dodaje kroju do zasobów strony - krój bez użytych glifów nie ma podzbioru ani szerokości
        }

        var resource = owner.ResourceFor(font.Program);
        fonts.Add(resource);
        Append($"BT {color.Operands} rg /{resource.ResourceName} {N(font.Size)} Tf 1 0 0 1 {N(OffsetX + x)} {N(Height - OffsetY - top - font.Ascent)} Tm " +
               $"{resource.Encode(font.Program.Printable(text))} Tj ET");
    }

    private void Append(string operators) => content.Append(operators).Append('\n');

    internal static string N(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
}

/// <summary>
/// Własny zapis PDF (bez bibliotek - decyzja w planie migracji, „Etap 7: własny generator PDF”): strony z tekstem, prostokątami i liniami,
/// osadzone czcionki TrueType z podzbiorem glifów (Type0 / CIDFontType2, kodowanie Identity-H, mapa ToUnicode - tekst da się kopiować
/// i przeszukiwać), strumienie kompresowane FlateDecode i opcjonalne szyfrowanie hasłem AES-256 (<see cref="PdfAes256Encryption"/>).
/// Struktura pliku: nagłówek, obiekty, tabela odnośników i stopka (ISO 32000-2, 7.5).
/// </summary>
public sealed class PdfDocumentWriter
{
    /// <summary>A4 w punktach (zaokrąglone jak w dotychczasowych raportach).</summary>
    public const double A4Width = 595, A4Height = 842;

    private readonly List<PdfPage> pages = [];
    private readonly Dictionary<TrueTypeFont, PdfFontResource> fonts = [];

    public string? Title { get; init; }

    public string? Author { get; init; }

    /// <summary>Data utworzenia w metadanych (z zegara aplikacji); bez niej - brak daty.</summary>
    public DateTimeOffset? Created { get; init; }

    public IReadOnlyList<PdfPage> Pages => pages;

    /// <summary>Nowa strona; <paramref name="margin"/> - przesunięcie obszaru treści od lewego i górnego brzegu.</summary>
    public PdfPage AddPage(double width = A4Width, double height = A4Height, double margin = 0)
    {
        var page = new PdfPage(this, width, height) { OffsetX = margin, OffsetY = margin };
        pages.Add(page);
        return page;
    }

    internal PdfFontResource ResourceFor(TrueTypeFont font)
    {
        if (!fonts.TryGetValue(font, out var resource))
        {
            fonts[font] = resource = new PdfFontResource(font, $"F{fonts.Count + 1}");
        }

        return resource;
    }

    /// <summary>Plik PDF; z hasłem - zaszyfrowany AES-256, otwiera się tylko po podaniu hasła.</summary>
    public byte[] Save(string? password = null) => new Serializer(password is null ? null : PdfAes256Encryption.Create(password)).Write(this);

    private sealed class Serializer(PdfAes256Encryption? encryption)
    {
        private readonly List<byte[]?> objects = [];

        public byte[] Write(PdfDocumentWriter document)
        {
            var catalog = Reserve();
            var pagesNode = Reserve();
            var fontRefs = new Dictionary<PdfFontResource, int>();
            foreach (var font in document.fonts.Values.Where(f => f.Used.Count > 0))
            {
                fontRefs[font] = WriteFont(font);
            }

            var kids = new List<int>();
            foreach (var page in document.pages)
            {
                var contents = Add(Stream(string.Empty, Encoding.ASCII.GetBytes(page.Content)));
                var fontEntries = string.Join(' ', page.Fonts.Select(f => $"/{f.ResourceName} {fontRefs[f]} 0 R"));
                kids.Add(Add(Ascii($"<< /Type /Page /Parent {pagesNode} 0 R /MediaBox [0 0 {PdfPage.N(page.Width)} {PdfPage.N(page.Height)}] " +
                                   $"/Resources << /Font << {fontEntries} >> /ProcSet [/PDF /Text] >> /Contents {contents} 0 R >>")));
            }

            Set(pagesNode, Ascii($"<< /Type /Pages /Kids [{string.Join(' ', kids.Select(k => $"{k} 0 R"))}] /Count {kids.Count} >>"));
            // AES-256 (rewizja 6) to rozszerzenie ADBE poziomu 8 do PDF 1.7 (w PDF 2.0 - standard); znacznik dla starszych czytników.
            var extensions = encryption is null ? string.Empty : " /Extensions << /ADBE << /BaseVersion /1.7 /ExtensionLevel 8 >> >>";
            Set(catalog, Ascii($"<< /Type /Catalog /Pages {pagesNode} 0 R{extensions} >>"));

            var info = new StringBuilder("<< /Producer ").Append(Text("FinTeczka"));
            if (document.Title is { } title)
            {
                info.Append(" /Title ").Append(Text(title));
            }

            if (document.Author is { } author)
            {
                info.Append(" /Author ").Append(Text(author));
            }

            if (document.Created is { } created)
            {
                var offset = created.Offset;
                info.Append(" /CreationDate ").Append(Text(string.Create(CultureInfo.InvariantCulture,
                    $"D:{created:yyyyMMddHHmmss}{(offset < TimeSpan.Zero ? '-' : '+')}{Math.Abs(offset.Hours):00}'{Math.Abs(offset.Minutes):00}'")));
            }

            var infoRef = Add(Ascii(info.Append(" >>").ToString()));
            var encryptRef = encryption is null ? 0 : Add(Ascii(encryption.Dictionary()));
            return Serialize(catalog, infoRef, encryptRef);
        }

        private int WriteFont(PdfFontResource resource)
        {
            var font = resource.Font;
            var scale = 1000.0 / font.UnitsPerEm;
            var subset = font.Subset(resource.Used.Keys);
            // Znacznik podzbioru: 6 wielkich liter przed nazwą (ISO 32000-2, 9.9.2), z użytych glifów - ten sam tekst daje ten sam plik.
            var digest = SHA256.HashData(Encoding.UTF8.GetBytes(font.PostScriptName + string.Join(',', resource.Used.Keys)));
            var name = new string(digest[..6].Select(b => (char)('A' + b % 26)).ToArray()) + "+" + font.PostScriptName;

            var fontFile = Add(Stream($"/Length1 {subset.Length}", subset));
            var (xMin, yMin, xMax, yMax) = font.BoundingBox;
            var flags = 32 | (font.IsFixedPitch ? 1 : 0) | (font.ItalicAngle != 0 ? 64 : 0);
            var stemV = (int)(50 + Math.Pow(font.WeightClass / 65.0, 2));
            var descriptor = Add(Ascii(string.Create(CultureInfo.InvariantCulture,
                $"<< /Type /FontDescriptor /FontName /{name} /Flags {flags} /FontBBox [{Scaled(xMin)} {Scaled(yMin)} {Scaled(xMax)} {Scaled(yMax)}] " +
                $"/ItalicAngle {font.ItalicAngle:0.###} /Ascent {Scaled(font.Ascender)} /Descent {Scaled(font.Descender)} " +
                $"/CapHeight {Scaled(font.CapHeight)} /StemV {stemV} /FontFile2 {fontFile} 0 R >>")));

            var widths = new StringBuilder();
            ushort? previous = null;
            foreach (var glyph in resource.Used.Keys)
            {
                var width = Scaled(font.AdvanceOf(glyph));
                widths.Append(previous == glyph - 1 ? $" {width}" : $"{(previous is null ? "" : "] ")}{glyph} [{width}");
                previous = glyph;
            }

            var cidFont = Add(Ascii($"<< /Type /Font /Subtype /CIDFontType2 /BaseFont /{name} " +
                                    $"/CIDSystemInfo << /Registry {Text("Adobe", unicode: false)} /Ordering {Text("Identity", unicode: false)} /Supplement 0 >> " +
                                    $"/FontDescriptor {descriptor} 0 R /W [{widths}]] /CIDToGIDMap /Identity >>"));
            var toUnicode = Add(Stream(string.Empty, Encoding.ASCII.GetBytes(ToUnicodeMap(resource.Used))));
            return Add(Ascii($"<< /Type /Font /Subtype /Type0 /BaseFont /{name} /Encoding /Identity-H /DescendantFonts [{cidFont} 0 R] " +
                             $"/ToUnicode {toUnicode} 0 R >>"));

            long Scaled(int units) => (long)Math.Round(units * scale);
        }

        /// <summary>Mapa glif → tekst Unicode (CMap typu 2, ISO 32000-2, 9.10.3) - kopiowanie, wyszukiwanie i czytniki ekranu.</summary>
        private static string ToUnicodeMap(IReadOnlyDictionary<ushort, string> used)
        {
            var map = new StringBuilder("/CIDInit /ProcSet findresource begin\n12 dict begin\nbegincmap\n")
                .Append("/CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def\n/CMapName /Adobe-Identity-UCS def\n/CMapType 2 def\n")
                .Append("1 begincodespacerange\n<0000> <FFFF>\nendcodespacerange\n");
            foreach (var chunk in used.Chunk(100))
            {
                map.Append(CultureInfo.InvariantCulture, $"{chunk.Length} beginbfchar\n");
                foreach (var (glyph, text) in chunk)
                {
                    map.Append(CultureInfo.InvariantCulture, $"<{glyph:X4}> <{Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(text))}>\n");
                }

                map.Append("endbfchar\n");
            }

            return map.Append("endcmap\nCMapName currentdict /CMap defineresource pop\nend\nend\n").ToString();
        }

        /// <summary>Napis: UTF-16BE ze znacznikiem kolejności bajtów (dowolny tekst) albo ASCII; w dokumencie zaszyfrowanym - zaszyfrowany.</summary>
        private string Text(string text, bool unicode = true)
        {
            byte[] bytes = unicode ? [0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes(text)] : Encoding.ASCII.GetBytes(text);
            return $"<{Convert.ToHexString(encryption?.Encrypt(bytes) ?? bytes)}>";
        }

        private byte[] Stream(string entries, byte[] data)
        {
            using var compressed = new MemoryStream();
            using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            {
                zlib.Write(data);
            }

            var body = compressed.ToArray();
            if (encryption is not null)
            {
                body = encryption.Encrypt(body);
            }

            var separator = entries.Length > 0 ? " " : string.Empty;
            return [.. Ascii($"<< {entries}{separator}/Filter /FlateDecode /Length {body.Length} >>\nstream\n"), .. body, .. "\nendstream"u8];
        }

        private byte[] Serialize(int catalog, int info, int encrypt)
        {
            using var output = new MemoryStream();
            // Komentarz z bajtami powyżej 127 w drugiej linii - znak dla programów przesyłających plik, że to dane binarne.
            output.Write(Latin1("%PDF-1.7\n%âãÏÓ\n"));
            var offsets = new long[objects.Count];
            for (var i = 0; i < objects.Count; i++)
            {
                offsets[i] = output.Position;
                output.Write(Ascii($"{i + 1} 0 obj\n"));
                output.Write(objects[i] ?? throw new InvalidOperationException($"Obiekt {i + 1} nie został zapisany."));
                output.Write("\nendobj\n"u8);
            }

            var xref = output.Position;
            var table = new StringBuilder().Append(CultureInfo.InvariantCulture, $"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
            foreach (var offset in offsets)
            {
                table.Append(CultureInfo.InvariantCulture, $"{offset:0000000000} 00000 n \n");
            }

            var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            table.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {objects.Count + 1} /Root {catalog} 0 R /Info {info} 0 R /ID [<{id}> <{id}>]")
                .Append(encrypt > 0 ? string.Create(CultureInfo.InvariantCulture, $" /Encrypt {encrypt} 0 R") : string.Empty)
                .Append(CultureInfo.InvariantCulture, $" >>\nstartxref\n{xref}\n%%EOF\n");
            output.Write(Ascii(table.ToString()));
            return output.ToArray();
        }

        private int Reserve()
        {
            objects.Add(null);
            return objects.Count;
        }

        private int Add(byte[] body)
        {
            objects.Add(body);
            return objects.Count;
        }

        private void Set(int reference, byte[] body) => objects[reference - 1] = body;

        private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);

        private static byte[] Latin1(string text) => Encoding.Latin1.GetBytes(text);
    }
}
