using System.Globalization;
using System.IO.Compression;
using System.Security;
using System.Text;

namespace FinTeczka.Infrastructure.Reports;

/// <summary>Nagłówek kolumny (pogrubiony).</summary>
public readonly record struct XlsxHeader(string Text);

/// <summary>Kurs waluty - 4 miejsca po przecinku.</summary>
public readonly record struct XlsxRate(decimal Value);

/// <summary>Liczba bez stałej liczby miejsc (ilość papierów, także ułamkowa).</summary>
public readonly record struct XlsxQuantity(decimal Value);

/// <summary>
/// Wykres liniowy na arkuszu: kategorie (oś X) i serie to kolumny tabeli - wiersz 1 to nagłówki (nazwy serii), dane od wiersza 2.
/// Puste komórki linia przeskakuje (serie z odczytów w różne dni łączą się mimo przerw w kolumnie); serie z <paramref name="EmphasizedColumns"/> (np. sumy) mają grubszą, ciemną linię.
/// </summary>
public sealed record XlsxLineChart(string Title, int CategoryColumn, IReadOnlyList<int> SeriesColumns, string? AxisTitle = null, IReadOnlyCollection<int>? EmphasizedColumns = null);

/// <summary>
/// Minimalny zapis skoroszytu XLSX (SpreadsheetML w archiwum ZIP) bez bibliotek Excela: arkusze z tekstem, liczbami (format „#,##0.00”),
/// kursami i datami jako prawdziwymi wartościami - w Excelu można je sumować i sortować - oraz wykresy liniowe obok tabel.
/// </summary>
public sealed class XlsxWriter
{
    private const int TextStyle = 0, HeaderStyle = 1, AmountStyle = 2, DateStyle = 3, RateStyle = 4, DateTimeStyle = 5;
    private static readonly DateTime ExcelEpoch = new(1899, 12, 30);

    // Kolory serii podane wprost - bez motywu skoroszytu LibreOffice nie dobiera kolorów i linii automatycznie.
    private static readonly string[] SeriesColors = ["4472C4", "ED7D31", "70AD47", "FFC000", "5B9BD5", "A5A5A5", "9E480E", "264478"];
    private const string EmphasisColor = "1F2937";
    private readonly List<(string Name, IReadOnlyList<object?[]> Rows, IReadOnlyList<XlsxLineChart> Charts)> _sheets = [];
    private readonly bool _fitColumns;

    /// <param name="fitColumns">Szerokość każdej kolumny dopasowana do najdłuższej wartości (do 60 znaków) zamiast stałych 34/16 - tekst nie wychodzi
    /// poza swoją kolumnę, więc nie wchodzi pod wykresy stojące obok tabeli.</param>
    public XlsxWriter(bool fitColumns = false) => _fitColumns = fitColumns;

    /// <summary>
    /// Arkusz z wierszami: string, decimal (kwota), int, DateOnly, DateTime, <see cref="XlsxHeader"/>, <see cref="XlsxRate"/>,
    /// <see cref="XlsxQuantity"/> albo null (pusta komórka); wykresy stają obok tabeli, jeden pod drugim.
    /// </summary>
    public XlsxWriter AddSheet(string name, IReadOnlyList<object?[]> rows, params XlsxLineChart[] charts)
    {
        // Nazwa arkusza: do 31 znaków, bez []:*?/\.
        var clean = new string(name.Where(c => "[]:*?/\\".IndexOf(c) < 0).ToArray());
        _sheets.Add((clean.Length > 31 ? clean[..31] : clean, rows, charts.Where(c => c.SeriesColumns.Count > 0 && rows.Count > 1).ToList()));
        return this;
    }

    public byte[] Save()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            Entry(zip, "[Content_Types].xml", ContentTypes());
            Entry(zip, "_rels/.rels",
                """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>""");
            Entry(zip, "xl/workbook.xml", Workbook());
            Entry(zip, "xl/_rels/workbook.xml.rels", WorkbookRels());
            Entry(zip, "xl/styles.xml", Styles);
            var (drawing, chart) = (0, 0);
            for (var i = 0; i < _sheets.Count; i++)
            {
                var (name, rows, charts) = _sheets[i];
                Entry(zip, $"xl/worksheets/sheet{i + 1}.xml", Sheet(rows, charts.Count > 0, _fitColumns));
                if (charts.Count == 0)
                {
                    continue;
                }

                drawing++;
                Entry(zip, $"xl/worksheets/_rels/sheet{i + 1}.xml.rels",
                    Rels([("rId1", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/drawing", $"../drawings/drawing{drawing}.xml")]));
                var columns = rows.Max(r => r.Length);
                var anchors = new StringBuilder();
                var links = new List<(string, string, string)>();
                for (var k = 0; k < charts.Count; k++)
                {
                    chart++;
                    links.Add(($"rId{k + 1}", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/chart", $"../charts/chart{chart}.xml"));
                    anchors.Append(Anchor(columns + 1, 1 + k * 22, k + 2, $"rId{k + 1}"));
                    Entry(zip, $"xl/charts/chart{chart}.xml", Chart(name, rows, charts[k]));
                }

                Entry(zip, $"xl/drawings/drawing{drawing}.xml",
                    """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><xdr:wsDr xmlns:xdr="http://schemas.openxmlformats.org/drawingml/2006/spreadsheetDrawing" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main">"""
                    + anchors + "</xdr:wsDr>");
                Entry(zip, $"xl/drawings/_rels/drawing{drawing}.xml.rels", Rels(links));
            }
        }

        return ms.ToArray();
    }

    private static void Entry(ZipArchive zip, string path, string content)
    {
        using var writer = new StreamWriter(zip.CreateEntry(path, CompressionLevel.Optimal).Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private static string Rels(IEnumerable<(string Id, string Type, string Target)> links) =>
        """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">"""
        + string.Concat(links.Select(l => $"""<Relationship Id="{l.Id}" Type="{l.Type}" Target="{l.Target}"/>""")) + "</Relationships>";

    private string ContentTypes()
    {
        var sb = new StringBuilder("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">""");
        sb.Append("""<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/>""");
        sb.Append("""<Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>""");
        sb.Append("""<Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>""");
        for (var i = 1; i <= _sheets.Count; i++)
        {
            sb.Append($"""<Override PartName="/xl/worksheets/sheet{i}.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>""");
        }

        for (var d = 1; d <= _sheets.Count(s => s.Charts.Count > 0); d++)
        {
            sb.Append($"""<Override PartName="/xl/drawings/drawing{d}.xml" ContentType="application/vnd.openxmlformats-officedocument.drawing+xml"/>""");
        }

        for (var c = 1; c <= _sheets.Sum(s => s.Charts.Count); c++)
        {
            sb.Append($"""<Override PartName="/xl/charts/chart{c}.xml" ContentType="application/vnd.openxmlformats-officedocument.drawingml.chart+xml"/>""");
        }

        return sb.Append("</Types>").ToString();
    }

    private string Workbook()
    {
        var sb = new StringBuilder("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets>""");
        for (var i = 0; i < _sheets.Count; i++)
        {
            sb.Append($"""<sheet name="{Xml(_sheets[i].Name)}" sheetId="{i + 1}" r:id="rId{i + 1}"/>""");
        }

        return sb.Append("</sheets></workbook>").ToString();
    }

    private string WorkbookRels()
    {
        var sb = new StringBuilder("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">""");
        for (var i = 1; i <= _sheets.Count; i++)
        {
            sb.Append($"""<Relationship Id="rId{i}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet{i}.xml"/>""");
        }

        sb.Append($"""<Relationship Id="rId{_sheets.Count + 1}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/>""");
        return sb.Append("</Relationships>").ToString();
    }

    private static string Sheet(IReadOnlyList<object?[]> rows, bool drawing, bool fitColumns)
    {
        var columns = rows.Count == 0 ? 1 : rows.Max(r => r.Length);
        var sb = new StringBuilder("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">""");
        if (fitColumns)
        {
            sb.Append("<cols>");
            for (var c = 0; c < columns; c++)
            {
                var width = Math.Clamp(rows.Max(r => TextWidth(r.ElementAtOrDefault(c))) + 2, 8, 60);
                sb.Append(CultureInfo.InvariantCulture, $"""<col min="{c + 1}" max="{c + 1}" width="{width:0.#}" customWidth="1"/>""");
            }

            sb.Append("</cols><sheetData>");
        }
        else
        {
            sb.Append($"""<cols><col min="1" max="1" width="34" customWidth="1"/><col min="2" max="{Math.Max(2, columns)}" width="16" customWidth="1"/></cols><sheetData>""");
        }

        for (var r = 0; r < rows.Count; r++)
        {
            sb.Append($"<row r=\"{r + 1}\">");
            for (var c = 0; c < rows[r].Length; c++)
            {
                Cell(sb, $"{ColumnName(c)}{r + 1}", rows[r][c]);
            }

            sb.Append("</row>");
        }

        return sb.Append("</sheetData>").Append(drawing ? """<drawing r:id="rId1"/>""" : "").Append("</worksheet>").ToString();
    }

    /// <summary>Przybliżona szerokość wartości w znakach (pogrubiony nagłówek nieco szerszy, liczby w formacie arkusza).</summary>
    private static double TextWidth(object? value) => value switch
    {
        null => 0,
        XlsxHeader h => h.Text.Length * 1.1,
        string s => s.Length,
        decimal d => d.ToString("#,##0.00", CultureInfo.InvariantCulture).Length,
        XlsxQuantity q => q.Value.ToString("#,##0.###", CultureInfo.InvariantCulture).Length,
        XlsxRate r => r.Value.ToString("0.0000", CultureInfo.InvariantCulture).Length,
        DateOnly => 10,
        DateTime => 16,
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)?.Length ?? 0,
    };

    /// <summary>Miejsce wykresu obok tabeli: 12 kolumn szerokości, 20 wierszy wysokości.</summary>
    private static string Anchor(int column, int row, int id, string relationId) =>
        $"""<xdr:twoCellAnchor><xdr:from><xdr:col>{column}</xdr:col><xdr:colOff>0</xdr:colOff><xdr:row>{row}</xdr:row><xdr:rowOff>0</xdr:rowOff></xdr:from>"""
        + $"""<xdr:to><xdr:col>{column + 12}</xdr:col><xdr:colOff>0</xdr:colOff><xdr:row>{row + 20}</xdr:row><xdr:rowOff>0</xdr:rowOff></xdr:to>"""
        + $"""<xdr:graphicFrame macro=""><xdr:nvGraphicFramePr><xdr:cNvPr id="{id}" name="Wykres {id - 1}"/><xdr:cNvGraphicFramePr/></xdr:nvGraphicFramePr>"""
        + """<xdr:xfrm><a:off x="0" y="0"/><a:ext cx="0" cy="0"/></xdr:xfrm><a:graphic><a:graphicData uri="http://schemas.openxmlformats.org/drawingml/2006/chart">"""
        + $"""<c:chart xmlns:c="http://schemas.openxmlformats.org/drawingml/2006/chart" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships" r:id="{relationId}"/>"""
        + """</a:graphicData></a:graphic></xdr:graphicFrame><xdr:clientData/></xdr:twoCellAnchor>""";

    /// <summary>Wykres liniowy z odwołaniami do komórek arkusza i kopią wartości (Excel i LibreOffice pokazują go od razu, bez przeliczania).</summary>
    private static string Chart(string sheet, IReadOnlyList<object?[]> rows, XlsxLineChart chart)
    {
        var last = rows.Count;
        var prefix = $"'{sheet.Replace("'", "''", StringComparison.Ordinal)}'!";
        string Ref(int column, int from, int to) => Xml($"{prefix}${ColumnName(column)}${from}" + (to > from ? $":${ColumnName(column)}${to}" : ""));
        static string Text(string text) => $"<a:p><a:r><a:t>{Xml(text)}</a:t></a:r></a:p>";
        static string? Number(object? value) => value switch
        {
            decimal d => d.ToString(CultureInfo.InvariantCulture),
            XlsxQuantity q => q.Value.ToString(CultureInfo.InvariantCulture),
            XlsxRate r => r.Value.ToString(CultureInfo.InvariantCulture),
            int i => i.ToString(CultureInfo.InvariantCulture),
            _ => null,
        };

        var data = rows.Skip(1).ToList();
        var dates = data.All(r => r.ElementAtOrDefault(chart.CategoryColumn) is DateOnly or null);
        var categories = new StringBuilder();
        if (dates)
        {
            categories.Append($"""<c:cat><c:numRef><c:f>{Ref(chart.CategoryColumn, 2, last)}</c:f><c:numCache><c:formatCode>yyyy-mm-dd</c:formatCode><c:ptCount val="{data.Count}"/>""");
            for (var i = 0; i < data.Count; i++)
            {
                if (data[i].ElementAtOrDefault(chart.CategoryColumn) is DateOnly date)
                {
                    categories.Append($"""<c:pt idx="{i}"><c:v>{(date.ToDateTime(TimeOnly.MinValue) - ExcelEpoch).TotalDays.ToString(CultureInfo.InvariantCulture)}</c:v></c:pt>""");
                }
            }

            categories.Append("</c:numCache></c:numRef></c:cat>");
        }
        else
        {
            categories.Append($"""<c:cat><c:strRef><c:f>{Ref(chart.CategoryColumn, 2, last)}</c:f><c:strCache><c:ptCount val="{data.Count}"/>""");
            for (var i = 0; i < data.Count; i++)
            {
                var label = Convert.ToString(data[i].ElementAtOrDefault(chart.CategoryColumn), CultureInfo.InvariantCulture) ?? "";
                categories.Append($"""<c:pt idx="{i}"><c:v>{Xml(label)}</c:v></c:pt>""");
            }

            categories.Append("</c:strCache></c:strRef></c:cat>");
        }

        var sb = new StringBuilder("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><c:chartSpace xmlns:c="http://schemas.openxmlformats.org/drawingml/2006/chart" xmlns:a="http://schemas.openxmlformats.org/drawingml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><c:roundedCorners val="0"/><c:chart>""");
        sb.Append($"""<c:title><c:tx><c:rich><a:bodyPr/>{Text(chart.Title)}</c:rich></c:tx><c:overlay val="0"/></c:title><c:autoTitleDeleted val="0"/>""");
        sb.Append("""<c:plotArea><c:layout/><c:lineChart><c:grouping val="standard"/><c:varyColors val="0"/>""");
        for (var s = 0; s < chart.SeriesColumns.Count; s++)
        {
            var column = chart.SeriesColumns[s];
            var name = rows[0].ElementAtOrDefault(column) is XlsxHeader h ? h.Text : Convert.ToString(rows[0].ElementAtOrDefault(column), CultureInfo.InvariantCulture) ?? "";
            sb.Append($"""<c:ser><c:idx val="{s}"/><c:order val="{s}"/>""");
            sb.Append($"""<c:tx><c:strRef><c:f>{Ref(column, 1, 1)}</c:f><c:strCache><c:ptCount val="1"/><c:pt idx="0"><c:v>{Xml(name)}</c:v></c:pt></c:strCache></c:strRef></c:tx>""");
            var emphasized = chart.EmphasizedColumns?.Contains(column) == true;
            var color = emphasized ? EmphasisColor : SeriesColors[s % SeriesColors.Length];
            var fill = $"""<a:solidFill><a:srgbClr val="{color}"/></a:solidFill>""";
            sb.Append($"""<c:spPr><a:ln w="{(emphasized ? 34925 : 22225)}" cap="rnd">{fill}<a:round/></a:ln></c:spPr>""");
            sb.Append($"""<c:marker><c:symbol val="circle"/><c:size val="{(emphasized ? 6 : 5)}"/><c:spPr>{fill}<a:ln w="9525">{fill}</a:ln></c:spPr></c:marker>""").Append(categories);
            sb.Append($"""<c:val><c:numRef><c:f>{Ref(column, 2, last)}</c:f><c:numCache><c:formatCode>General</c:formatCode><c:ptCount val="{data.Count}"/>""");
            for (var i = 0; i < data.Count; i++)
            {
                if (Number(data[i].ElementAtOrDefault(column)) is { } v)
                {
                    sb.Append($"""<c:pt idx="{i}"><c:v>{v}</c:v></c:pt>""");
                }
            }

            sb.Append("""</c:numCache></c:numRef></c:val><c:smooth val="0"/></c:ser>""");
        }

        sb.Append("""<c:marker val="1"/><c:axId val="500100"/><c:axId val="500200"/></c:lineChart>""");
        sb.Append("""<c:catAx><c:axId val="500100"/><c:scaling><c:orientation val="minMax"/></c:scaling><c:delete val="0"/><c:axPos val="b"/>""");
        sb.Append(dates ? """<c:numFmt formatCode="mm.yyyy" sourceLinked="0"/>""" : """<c:numFmt formatCode="General" sourceLinked="1"/>""");
        sb.Append("""<c:tickLblPos val="nextTo"/><c:crossAx val="500200"/><c:crosses val="autoZero"/><c:auto val="1"/><c:lblAlgn val="ctr"/><c:lblOffset val="100"/><c:noMultiLvlLbl val="0"/></c:catAx>""");
        sb.Append("""<c:valAx><c:axId val="500200"/><c:scaling><c:orientation val="minMax"/></c:scaling><c:delete val="0"/><c:axPos val="l"/><c:majorGridlines/>""");
        if (chart.AxisTitle is { } axis)
        {
            sb.Append($"""<c:title><c:tx><c:rich><a:bodyPr rot="-5400000" vert="horz"/>{Text(axis)}</c:rich></c:tx><c:overlay val="0"/></c:title>""");
        }

        sb.Append("""<c:numFmt formatCode="General" sourceLinked="0"/><c:tickLblPos val="nextTo"/><c:crossAx val="500100"/><c:crosses val="autoZero"/><c:crossBetween val="between"/></c:valAx>""");
        sb.Append("""</c:plotArea><c:legend><c:legendPos val="b"/><c:overlay val="0"/></c:legend><c:plotVisOnly val="1"/><c:dispBlanksAs val="span"/></c:chart></c:chartSpace>""");
        return sb.ToString();
    }

    /// <summary>
    /// Tekst do XML skoroszytu: znaki specjalne zamienione na encje, a znaki, których XML 1.0 nie dopuszcza (sterujące poza tabulacją i końcami
    /// linii, samotne połówki par surogatów, U+FFFE/U+FFFF), usunięte - z opisu operacji z pliku brokera psułyby cały plik.
    /// </summary>
    internal static string Xml(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var clean = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                clean.Append(c).Append(text[++i]);
            }
            else if (System.Xml.XmlConvert.IsXmlChar(c))
            {
                clean.Append(c);
            }
        }

        return SecurityElement.Escape(clean.ToString());
    }

    private static void Cell(StringBuilder sb, string reference, object? value)
    {
        static string Number(decimal v) => v.ToString(CultureInfo.InvariantCulture);
        static string Text(string reference, string text, int style) =>
            $"<c r=\"{reference}\" t=\"inlineStr\" s=\"{style}\"><is><t xml:space=\"preserve\">{Xml(text)}</t></is></c>";

        sb.Append(value switch
        {
            null => "",
            XlsxHeader h => Text(reference, h.Text, HeaderStyle),
            XlsxRate rate => $"<c r=\"{reference}\" s=\"{RateStyle}\"><v>{Number(rate.Value)}</v></c>",
            XlsxQuantity q => $"<c r=\"{reference}\" s=\"{TextStyle}\"><v>{Number(q.Value)}</v></c>",
            decimal d => $"<c r=\"{reference}\" s=\"{AmountStyle}\"><v>{Number(d)}</v></c>",
            int i => $"<c r=\"{reference}\" s=\"{TextStyle}\"><v>{i.ToString(CultureInfo.InvariantCulture)}</v></c>",
            DateOnly date => $"<c r=\"{reference}\" s=\"{DateStyle}\"><v>{(date.ToDateTime(TimeOnly.MinValue) - ExcelEpoch).TotalDays.ToString(CultureInfo.InvariantCulture)}</v></c>",
            // Z godziną (operacje) - ułamek dnia i format z godziną; sama data - jak dotąd.
            DateTime dt => $"<c r=\"{reference}\" s=\"{(dt.TimeOfDay == TimeSpan.Zero ? DateStyle : DateTimeStyle)}\"><v>{(dt - ExcelEpoch).TotalDays.ToString(CultureInfo.InvariantCulture)}</v></c>",
            _ => Text(reference, Convert.ToString(value, CultureInfo.InvariantCulture) ?? "", TextStyle),
        });
    }

    internal static string ColumnName(int index)
    {
        var name = "";
        for (index++; index > 0; index = (index - 1) / 26)
        {
            name = (char)('A' + (index - 1) % 26) + name;
        }

        return name;
    }

    private const string Styles =
        """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">"""
        + """<numFmts count="4"><numFmt numFmtId="164" formatCode="#,##0.00"/><numFmt numFmtId="165" formatCode="yyyy-mm-dd"/><numFmt numFmtId="166" formatCode="0.0000"/><numFmt numFmtId="167" formatCode="yyyy-mm-dd hh:mm"/></numFmts>"""
        + """<fonts count="2"><font><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="11"/><name val="Calibri"/></font></fonts>"""
        + """<fills count="2"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill></fills>"""
        + """<borders count="1"><border><left/><right/><top/><bottom/><diagonal/></border></borders>"""
        + """<cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>"""
        + """<cellXfs count="6"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/>"""
        + """<xf numFmtId="0" fontId="1" fillId="0" borderId="0" xfId="0" applyFont="1"/>"""
        + """<xf numFmtId="164" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/>"""
        + """<xf numFmtId="165" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/>"""
        + """<xf numFmtId="166" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/>"""
        + """<xf numFmtId="167" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/></cellXfs>"""
        + """<cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles></styleSheet>""";
}
