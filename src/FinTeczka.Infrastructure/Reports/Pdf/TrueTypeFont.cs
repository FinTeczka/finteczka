using System.Buffers.Binary;
using System.Text;

namespace FinTeczka.Infrastructure.Reports.Pdf;

/// <summary>
/// Czcionka TrueType do PDF: metryki do układu tekstu (szerokości znaków, wysokości), mapa znak → glif i podzbiór glifów do osadzenia
/// (Apple TrueType Reference, OpenType 1.9: tabele head, hhea, hmtx, maxp, cmap, loca, glyf, OS/2, post, name).
/// </summary>
public sealed class TrueTypeFont
{
    /// <summary>Tabele przenoszone do podzbioru - wymagane w PDF dla CIDFontType2 (ISO 32000-2, 9.9) i drobne opisowe; bez GSUB/GPOS/kern itp.</summary>
    private static readonly string[] SubsetTables = ["OS/2", "cmap", "cvt ", "fpgm", "glyf", "head", "hhea", "hmtx", "loca", "maxp", "name", "prep"];

    private readonly byte[] data;
    private readonly Dictionary<string, (int Offset, int Length)> tables;
    private readonly Dictionary<int, ushort> glyphs;
    private readonly ushort[] advances;
    private readonly bool longOffsets;

    private TrueTypeFont(byte[] data)
    {
        this.data = data;
        tables = ReadTableDirectory(data);
        var head = Table("head");
        UnitsPerEm = U16(head, 18);
        BoundingBox = (S16(head, 36), S16(head, 38), S16(head, 40), S16(head, 42));
        longOffsets = S16(head, 50) == 1;
        GlyphCount = U16(Table("maxp"), 4);
        var hhea = Table("hhea");
        Ascender = S16(hhea, 4);
        Descender = S16(hhea, 6);
        LineGap = S16(hhea, 8);
        advances = ReadAdvances(Table("hmtx"), U16(hhea, 34), GlyphCount);
        glyphs = ReadCharacterMap(Table("cmap"));
        if (tables.ContainsKey("OS/2"))
        {
            var os2 = Table("OS/2");
            WeightClass = U16(os2, 4);
            CapHeight = U16(os2, 0) >= 2 && os2.Length >= 90 ? S16(os2, 88) : (short)(Ascender * 0.7);
        }
        else
        {
            WeightClass = 400;
            CapHeight = (short)(Ascender * 0.7);
        }

        if (tables.ContainsKey("post"))
        {
            var post = Table("post");
            ItalicAngle = BinaryPrimitives.ReadInt32BigEndian(post[4..]) / 65536.0;
            IsFixedPitch = BinaryPrimitives.ReadUInt32BigEndian(post[12..]) != 0;
        }

        PostScriptName = ReadName(6, postScript: true) ?? "Font";
        // Rodzina typograficzna (16), a bez niej rodzina (1) - „Barlow” także dla odmiany SemiBold.
        FamilyName = ReadName(16, postScript: false) ?? ReadName(1, postScript: false) ?? PostScriptName;
    }

    /// <summary>Nazwa rodziny kroju (tabela name, identyfikator 16 albo 1).</summary>
    public string FamilyName { get; }

    /// <summary>Nazwa PostScript (tabela name, identyfikator 6) - podstawa nazwy czcionki w PDF.</summary>
    public string PostScriptName { get; }

    public int UnitsPerEm { get; }
    public int GlyphCount { get; }
    public short Ascender { get; }
    public short Descender { get; }
    public short LineGap { get; }
    public short CapHeight { get; }
    public int WeightClass { get; }
    public double ItalicAngle { get; }
    public bool IsFixedPitch { get; }
    public (short XMin, short YMin, short XMax, short YMax) BoundingBox { get; }

    public static TrueTypeFont Load(byte[] data) => new(data);

    /// <summary>Glif znaku (0 - brak znaku w czcionce, rysowany jako pusty prostokąt).</summary>
    public ushort GlyphOf(int codePoint) => glyphs.GetValueOrDefault(codePoint);

    /// <summary>
    /// Tekst do narysowania tą czcionką: złożone znaki (NFC - „ą” z „a” i ogonka z tekstu z Maca), tabulator jako spacja, bez znaków sterujących,
    /// a znak, którego czcionka nie ma (np. emotikona), jako „?” - zamiast pustego prostokąta i błędnego tekstu przy kopiowaniu (glif 0 w ToUnicode).
    /// Ten sam tekst do mierzenia i rysowania, więc szerokości się zgadzają.
    /// </summary>
    public string Printable(string text)
    {
        if (text.Length == 0)
        {
            return text;
        }

        var normalized = text.IsNormalized(NormalizationForm.FormC) ? text : text.Normalize(NormalizationForm.FormC);
        StringBuilder? result = null;
        var index = 0;
        foreach (var rune in normalized.EnumerateRunes())
        {
            Rune? replacement = rune.Value == '\t' ? new Rune(' ')
                : Rune.IsControl(rune) ? null
                : GlyphOf(rune.Value) == 0 && GlyphOf('?') != 0 ? new Rune('?')
                : rune;
            if (replacement != rune && result is null)
            {
                result = new StringBuilder(normalized.Length).Append(normalized, 0, index);
            }

            if (result is not null && replacement is { } kept)
            {
                result.Append(kept.ToString());
            }

            index += rune.Utf16SequenceLength;
        }

        return result?.ToString() ?? normalized;
    }

    /// <summary>Szerokość glifu w jednostkach czcionki.</summary>
    public int AdvanceOf(ushort glyph) => advances[Math.Min(glyph, advances.Length - 1)];

    /// <summary>Szerokość tekstu w punktach przy danym rozmiarze.</summary>
    public double Width(string text, double size)
    {
        long units = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            units += AdvanceOf(GlyphOf(rune.Value));
        }

        return units * size / UnitsPerEm;
    }

    /// <summary>
    /// Program czcionki tylko z podanymi glifami (i ich składnikami w glifach złożonych): numery glifów bez zmian, pozostałe glify puste -
    /// dzięki temu CIDToGIDMap zostaje „Identity”, a plik maleje do kilku-kilkunastu KB.
    /// </summary>
    public byte[] Subset(IEnumerable<ushort> used)
    {
        var glyf = Table("glyf");
        var loca = ReadLocations();
        var keep = new HashSet<ushort>();
        var pending = new Stack<ushort>(used.Append((ushort)0));
        while (pending.TryPop(out var glyph))
        {
            if (glyph >= GlyphCount || !keep.Add(glyph))
            {
                continue;
            }

            foreach (var component in Components(glyf, loca, glyph))
            {
                if (!keep.Contains(component))
                {
                    pending.Push(component);
                }
            }
        }

        // Glify po kolei, każdy wyrównany do 4 bajtów; loca w formacie długim (head.indexToLocFormat = 1).
        using var glyfOut = new MemoryStream();
        var newLoca = new byte[(GlyphCount + 1) * 4];
        for (var g = 0; g < GlyphCount; g++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(newLoca.AsSpan(g * 4), (uint)glyfOut.Length);
            if (keep.Contains((ushort)g) && loca[g + 1] > loca[g])
            {
                glyfOut.Write(glyf[loca[g]..loca[g + 1]]);
                while (glyfOut.Length % 4 != 0)
                {
                    glyfOut.WriteByte(0);
                }
            }
        }

        BinaryPrimitives.WriteUInt32BigEndian(newLoca.AsSpan(GlyphCount * 4), (uint)glyfOut.Length);
        var head = Table("head").ToArray();
        BinaryPrimitives.WriteInt16BigEndian(head.AsSpan(50), 1);
        BinaryPrimitives.WriteUInt32BigEndian(head.AsSpan(8), 0);

        var output = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var tag in SubsetTables)
        {
            if (tables.ContainsKey(tag))
            {
                output[tag] = tag switch
                {
                    "glyf" => glyfOut.ToArray(),
                    "loca" => newLoca,
                    "head" => head,
                    _ => Table(tag).ToArray(),
                };
            }
        }

        var font = WriteFont(output);
        // Suma kontrolna całego pliku w head.checkSumAdjustment (OpenType, tabela head).
        var headOffset = FindTableOffset(font, "head");
        BinaryPrimitives.WriteUInt32BigEndian(font.AsSpan(headOffset + 8), unchecked(0xB1B0AFBA - Checksum(font)));
        return font;
    }

    private ReadOnlySpan<byte> Table(string tag) => tables.TryGetValue(tag, out var t)
        ? data.AsSpan(t.Offset, t.Length)
        : throw new InvalidDataException($"Czcionka nie ma tabeli {tag}.");

    private static Dictionary<string, (int, int)> ReadTableDirectory(byte[] data)
    {
        var version = BinaryPrimitives.ReadUInt32BigEndian(data);
        if (version != 0x00010000 && version != 0x74727565)
        {
            throw new InvalidDataException("To nie jest czcionka TrueType (glify w tabeli glyf).");
        }

        var count = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(4));
        var result = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
        for (var i = 0; i < count; i++)
        {
            var record = data.AsSpan(12 + i * 16, 16);
            var tag = Encoding.ASCII.GetString(record[..4]);
            result[tag] = ((int)BinaryPrimitives.ReadUInt32BigEndian(record[8..]), (int)BinaryPrimitives.ReadUInt32BigEndian(record[12..]));
        }

        return result;
    }

    private static ushort[] ReadAdvances(ReadOnlySpan<byte> hmtx, int metrics, int glyphCount)
    {
        var result = new ushort[Math.Max(1, Math.Min(metrics, glyphCount))];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = BinaryPrimitives.ReadUInt16BigEndian(hmtx[(i * 4)..]);
        }

        return result;
    }

    /// <summary>Mapa znaków z podtabeli Unicode: format 12 (pełny Unicode), a bez niej format 4 (BMP).</summary>
    private static Dictionary<int, ushort> ReadCharacterMap(ReadOnlySpan<byte> cmap)
    {
        var count = BinaryPrimitives.ReadUInt16BigEndian(cmap[2..]);
        int? format4 = null, format12 = null;
        for (var i = 0; i < count; i++)
        {
            var record = cmap.Slice(4 + i * 8, 8);
            var (platform, encoding) = (BinaryPrimitives.ReadUInt16BigEndian(record), BinaryPrimitives.ReadUInt16BigEndian(record[2..]));
            var offset = (int)BinaryPrimitives.ReadUInt32BigEndian(record[4..]);
            var format = BinaryPrimitives.ReadUInt16BigEndian(cmap[offset..]);
            if (format == 12 && (platform == 3 && encoding == 10 || platform == 0))
            {
                format12 ??= offset;
            }
            else if (format == 4 && (platform == 3 && encoding == 1 || platform == 0))
            {
                format4 ??= offset;
            }
        }

        var map = new Dictionary<int, ushort>();
        if (format12 is { } f12)
        {
            var groups = BinaryPrimitives.ReadUInt32BigEndian(cmap[(f12 + 12)..]);
            for (var g = 0; g < groups; g++)
            {
                var group = cmap.Slice(f12 + 16 + g * 12, 12);
                var (start, end, glyph) = (BinaryPrimitives.ReadUInt32BigEndian(group), BinaryPrimitives.ReadUInt32BigEndian(group[4..]),
                    BinaryPrimitives.ReadUInt32BigEndian(group[8..]));
                for (var c = start; c <= end; c++)
                {
                    map[(int)c] = (ushort)(glyph + (c - start));
                }
            }

            return map;
        }

        if (format4 is not { } f4)
        {
            throw new InvalidDataException("Czcionka nie ma mapy znaków Unicode.");
        }

        var segments = BinaryPrimitives.ReadUInt16BigEndian(cmap[(f4 + 6)..]) / 2;
        var ends = f4 + 14;
        var starts = ends + segments * 2 + 2;
        var deltas = starts + segments * 2;
        var rangeOffsets = deltas + segments * 2;
        for (var s = 0; s < segments; s++)
        {
            var end = BinaryPrimitives.ReadUInt16BigEndian(cmap[(ends + s * 2)..]);
            var start = BinaryPrimitives.ReadUInt16BigEndian(cmap[(starts + s * 2)..]);
            var delta = BinaryPrimitives.ReadInt16BigEndian(cmap[(deltas + s * 2)..]);
            var rangeOffset = BinaryPrimitives.ReadUInt16BigEndian(cmap[(rangeOffsets + s * 2)..]);
            for (var c = start; c <= end && c != 0xFFFF; c++)
            {
                int glyph;
                if (rangeOffset == 0)
                {
                    glyph = (c + delta) & 0xFFFF;
                }
                else
                {
                    var at = rangeOffsets + s * 2 + rangeOffset + (c - start) * 2;
                    glyph = BinaryPrimitives.ReadUInt16BigEndian(cmap[at..]);
                    glyph = glyph == 0 ? 0 : (glyph + delta) & 0xFFFF;
                }

                if (glyph != 0)
                {
                    map[c] = (ushort)glyph;
                }
            }
        }

        return map;
    }

    private int[] ReadLocations()
    {
        var loca = Table("loca");
        var result = new int[GlyphCount + 1];
        for (var i = 0; i <= GlyphCount; i++)
        {
            result[i] = longOffsets ? (int)BinaryPrimitives.ReadUInt32BigEndian(loca[(i * 4)..]) : BinaryPrimitives.ReadUInt16BigEndian(loca[(i * 2)..]) * 2;
        }

        return result;
    }

    /// <summary>Glify składowe glifu złożonego (numberOfContours &lt; 0) - muszą trafić do podzbioru razem z nim.</summary>
    private static List<ushort> Components(ReadOnlySpan<byte> glyf, int[] loca, ushort glyph)
    {
        var result = new List<ushort>();
        if (loca[glyph + 1] <= loca[glyph])
        {
            return result;
        }

        var g = glyf[loca[glyph]..loca[glyph + 1]];
        if (BinaryPrimitives.ReadInt16BigEndian(g) >= 0)
        {
            return result;
        }

        const int ArgsAreWords = 0x0001, HasScale = 0x0008, MoreComponents = 0x0020, HasXyScale = 0x0040, HasTwoByTwo = 0x0080;
        var at = 10;
        int flags;
        do
        {
            flags = BinaryPrimitives.ReadUInt16BigEndian(g[at..]);
            result.Add(BinaryPrimitives.ReadUInt16BigEndian(g[(at + 2)..]));
            at += 4 + ((flags & ArgsAreWords) != 0 ? 4 : 2);
            at += (flags & HasScale) != 0 ? 2 : (flags & HasXyScale) != 0 ? 4 : (flags & HasTwoByTwo) != 0 ? 8 : 0;
        }
        while ((flags & MoreComponents) != 0);

        return result;
    }

    /// <summary>Napis z tabeli name (Windows Unicode albo Macintosh); nazwa PostScript bez spacji i znaków spoza ASCII (ISO 32000-2, 9.6.2.1).</summary>
    private string? ReadName(int nameId, bool postScript)
    {
        if (!tables.ContainsKey("name"))
        {
            return null;
        }

        var name = Table("name");
        var count = BinaryPrimitives.ReadUInt16BigEndian(name[2..]);
        var storage = BinaryPrimitives.ReadUInt16BigEndian(name[4..]);
        string? result = null;
        for (var i = 0; i < count; i++)
        {
            var record = name.Slice(6 + i * 12, 12);
            if (BinaryPrimitives.ReadUInt16BigEndian(record[6..]) != nameId)
            {
                continue;
            }

            var platform = BinaryPrimitives.ReadUInt16BigEndian(record);
            var length = BinaryPrimitives.ReadUInt16BigEndian(record[8..]);
            var offset = BinaryPrimitives.ReadUInt16BigEndian(record[10..]);
            var bytes = name.Slice(storage + offset, length);
            result = platform == 1 ? Encoding.ASCII.GetString(bytes) : Encoding.BigEndianUnicode.GetString(bytes);
            if (platform == 3)
            {
                break; // Windows (Unicode) przed Macintosh
            }
        }

        return result is null || !postScript
            ? result
            : new string(result.Where(c => c is > ' ' and < '\u007F' and not ('(' or ')' or '<' or '>' or '[' or ']' or '{' or '}' or '/' or '%')).ToArray());
    }

    private static byte[] WriteFont(SortedDictionary<string, byte[]> output)
    {
        var count = output.Count;
        var entrySelector = (int)Math.Floor(Math.Log2(count));
        var searchRange = (1 << entrySelector) * 16;
        var headerLength = 12 + count * 16;
        var font = new byte[headerLength + output.Values.Sum(t => (t.Length + 3) & ~3)];
        BinaryPrimitives.WriteUInt32BigEndian(font, 0x00010000);
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(4), (ushort)count);
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(6), (ushort)searchRange);
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(8), (ushort)entrySelector);
        BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(10), (ushort)(count * 16 - searchRange));
        var (index, offset) = (0, headerLength);
        foreach (var (tag, table) in output)
        {
            var record = font.AsSpan(12 + index * 16, 16);
            Encoding.ASCII.GetBytes(tag, record);
            BinaryPrimitives.WriteUInt32BigEndian(record[4..], Checksum(table));
            BinaryPrimitives.WriteUInt32BigEndian(record[8..], (uint)offset);
            BinaryPrimitives.WriteUInt32BigEndian(record[12..], (uint)table.Length);
            table.CopyTo(font, offset);
            offset += (table.Length + 3) & ~3;
            index++;
        }

        return font;
    }

    private static int FindTableOffset(byte[] font, string tag)
    {
        var count = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(4));
        for (var i = 0; i < count; i++)
        {
            if (Encoding.ASCII.GetString(font, 12 + i * 16, 4) == tag)
            {
                return (int)BinaryPrimitives.ReadUInt32BigEndian(font.AsSpan(12 + i * 16 + 8));
            }
        }

        throw new InvalidDataException($"Brak tabeli {tag}.");
    }

    private static uint Checksum(ReadOnlySpan<byte> table)
    {
        uint sum = 0;
        for (var i = 0; i < table.Length; i += 4)
        {
            uint word = 0;
            for (var b = 0; b < 4; b++)
            {
                word = (word << 8) | (i + b < table.Length ? table[i + b] : 0u);
            }

            sum = unchecked(sum + word);
        }

        return sum;
    }

    private static ushort U16(ReadOnlySpan<byte> span, int offset) => BinaryPrimitives.ReadUInt16BigEndian(span[offset..]);

    private static short S16(ReadOnlySpan<byte> span, int offset) => BinaryPrimitives.ReadInt16BigEndian(span[offset..]);
}
