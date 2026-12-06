using System.Net;
using System.Text.RegularExpressions;

namespace FinTeczka.Infrastructure.MarketData.Custom;

/// <summary>Tabela ze strony HTML: nagłówki kolumn (wiersze z samymi komórkami &lt;th&gt; złączone w pionie) i wiersze danych.</summary>
public sealed record HtmlTable(IReadOnlyList<string> Headers, IReadOnlyList<string[]> Rows);

/// <summary>
/// Tabele HTML bez parsera DOM (pliki giełd i domów maklerskich - np. „xls”, który jest tabelą HTML): komórki scalone w poziomie i w pionie
/// (colspan, rowspan) rozwinięte do siatki, więc wielowierszowy nagłówek („Najlepsza oferta kupna” nad „Limit”) daje po jednej nazwie na kolumnę.
/// </summary>
public static partial class HtmlTableReader
{
    /// <summary>Najwięcej kolumn jednej komórki scalonej i najwięcej wierszy w pionie - większe liczby to uszkodzony albo złośliwy plik.</summary>
    private const int MaxSpan = 100;

    public static IReadOnlyList<HtmlTable> Tables(string html)
    {
        html = CommentRegex().Replace(ScriptRegex().Replace(html, " "), " ");
        var tables = new List<HtmlTable>();
        foreach (Match table in TableRegex().Matches(html))
        {
            var grid = new List<(string[] Cells, bool Header)>();
            // Kolumna → (tekst, ile jeszcze wierszy niżej) dla komórek scalonych w pionie.
            var pending = new Dictionary<int, (string Text, int Rows)>();
            foreach (Match tr in RowRegex().Matches(table.Groups[1].Value))
            {
                var row = new List<string>();
                var (hasTh, hasTd) = (false, false);
                void FillPending()
                {
                    while (pending.TryGetValue(row.Count, out var above))
                    {
                        row.Add(above.Text);
                        pending[row.Count - 1] = above with { Rows = above.Rows - 1 };
                        if (above.Rows <= 1)
                        {
                            pending.Remove(row.Count - 1);
                        }
                    }
                }

                foreach (Match cell in CellRegex().Matches(tr.Groups[1].Value))
                {
                    FillPending();
                    var isTh = cell.Groups["tag"].Value.Equals("th", StringComparison.OrdinalIgnoreCase);
                    (hasTh, hasTd) = (hasTh || isTh, hasTd || !isTh);
                    var text = Text(cell.Groups["body"].Value);
                    var attributes = cell.Groups["attrs"].Value;
                    var columns = Span(attributes, "colspan");
                    var rows = Span(attributes, "rowspan");
                    for (var i = 0; i < columns; i++)
                    {
                        if (rows > 1)
                        {
                            pending[row.Count] = (text, rows - 1);
                        }

                        row.Add(text);
                    }
                }

                FillPending();
                if (row.Count > 0)
                {
                    grid.Add((row.ToArray(), hasTh && !hasTd));
                }
            }

            var headerRows = grid.TakeWhile(r => r.Header).Select(r => r.Cells).ToList();
            var width = grid.Count == 0 ? 0 : grid.Max(r => r.Cells.Length);
            var headers = Enumerable.Range(0, width)
                .Select(c => string.Join(' ', headerRows.Select(r => c < r.Length ? r[c] : string.Empty).Where(t => t.Length > 0).Distinct()))
                .ToList();
            tables.Add(new HtmlTable(headers, grid.Skip(headerRows.Count).Where(r => !r.Header).Select(r => r.Cells).ToList()));
        }

        return tables;
    }

    private static int Span(string attributes, string name) =>
        SpanRegex().Matches(attributes).FirstOrDefault(m => m.Groups["name"].Value.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } match
        && int.TryParse(match.Groups["value"].Value, out var span) ? Math.Clamp(span, 1, MaxSpan) : 1;

    private static string Text(string fragment) =>
        SpaceRegex().Replace(WebUtility.HtmlDecode(TagRegex().Replace(BreakRegex().Replace(fragment, " "), string.Empty)), " ").Trim();

    [GeneratedRegex(@"<table\b[^>]*>(.*?)</table\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline, matchTimeoutMilliseconds: 5000)]
    private static partial Regex TableRegex();

    [GeneratedRegex(@"<tr\b[^>]*>(.*?)(?=<tr\b|</tbody|</thead|</tfoot|$)", RegexOptions.IgnoreCase | RegexOptions.Singleline, matchTimeoutMilliseconds: 5000)]
    private static partial Regex RowRegex();

    [GeneratedRegex(@"<(?<tag>t[dh])\b(?<attrs>[^>]*)>(?<body>.*?)(?=<t[dh]\b|</tr|$)", RegexOptions.IgnoreCase | RegexOptions.Singleline, matchTimeoutMilliseconds: 5000)]
    private static partial Regex CellRegex();

    [GeneratedRegex(@"(?<name>colspan|rowspan)\s*=\s*[""']?(?<value>\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex SpanRegex();

    [GeneratedRegex(@"<script\b.*?</script\s*>|<style\b.*?</style\s*>|<svg\b.*?</svg\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline, matchTimeoutMilliseconds: 5000)]
    private static partial Regex ScriptRegex();

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline, matchTimeoutMilliseconds: 5000)]
    private static partial Regex CommentRegex();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex BreakRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex SpaceRegex();
}
