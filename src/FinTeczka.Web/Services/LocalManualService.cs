using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace FinTeczka.Web.Services;

/// <summary>Wycięty fragment lokalnej instrukcji użytkownika do pokazania w oknie podpowiedzi („?”).</summary>
public sealed record ManualSnippet(string Title, string BodyHtml, string FullUrl);

/// <summary>Najnowsze wydanie opisane w lokalnym rozdziale „Co nowego” (<c>nowosci.html</c>).</summary>
public sealed record ManualRelease(string Id, string Title, string Href);

/// <summary>
/// Czyta lokalne pliki instrukcji z katalogu <c>manual/instrukcja/</c> obok programu i wyciąga samo kliknięte hasło
/// (<c>&lt;div class="ind" id="…"&gt;</c>, sekcję, rozdział albo definicję ze słownika) do szybkiego podglądu w oknie
/// z linkiem „Więcej w instrukcji”. Zero wyjść w sieć i jedno źródło treści (<c>website/instrukcja/</c>).
/// </summary>
public sealed partial class LocalManualService
{
    private readonly string manualDir;
    private readonly ConcurrentDictionary<string, ManualSnippet?> cache = new(StringComparer.Ordinal);
    private readonly Lazy<ManualRelease?> latestRelease;

    public LocalManualService()
        : this(Path.Combine(AppContext.BaseDirectory, "manual", "instrukcja"))
    {
    }

    public LocalManualService(string manualDirectory)
    {
        manualDir = manualDirectory;
        latestRelease = new Lazy<ManualRelease?>(LoadLatestRelease);
    }

    [GeneratedRegex(@"^[a-z0-9-]+\.html$", RegexOptions.Compiled)]
    private static partial Regex SafeFileName();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.Compiled)]
    private static partial Regex HtmlTags();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"<(h[1-3])(?:\s[^>]*)?>(.*?)</\1>", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex FirstHeading();

    [GeneratedRegex(@"<p\s+class=""lead""[^>]*>.*?</p>", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex LeadParagraph();

    [GeneratedRegex(@"<p\s+class=""path""[^>]*>.*?</p>", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex PathParagraph();

    [GeneratedRegex(@"<figure\b[^>]*>.*?</figure>", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex FigureBlock();

    [GeneratedRegex(@"href=""#([^""]+)""", RegexOptions.Compiled)]
    private static partial Regex HashHref();

    [GeneratedRegex(@"href=""([a-z0-9-]+\.html(?:#[^""]+)?)""", RegexOptions.Compiled)]
    private static partial Regex RelativeHtmlHref();

    [GeneratedRegex(@"src=""\.\./img/", RegexOptions.Compiled)]
    private static partial Regex RelativeImgSrc();

    [GeneratedRegex(@"<section\b[^>]*\bid=""([a-z0-9-]+)""[^>]*>\s*<h2(?:\s[^>]*)?>(.*?)</h2>", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex FirstReleaseSection();

    /// <summary>Najnowsze (pierwsze od góry) wydanie z lokalnego pliku <c>nowosci.html</c>, albo null gdy plik nie istnieje.</summary>
    public ManualRelease? GetLatestRelease() => latestRelease.Value;

    private ManualRelease? LoadLatestRelease()
    {
        var path = Path.Combine(manualDir, "nowosci.html");
        if (!File.Exists(path))
        {
            return null;
        }

        var html = File.ReadAllText(path, Encoding.UTF8);
        var match = FirstReleaseSection().Match(html);
        if (!match.Success)
        {
            return null;
        }

        var id = match.Groups[1].Value;
        return new ManualRelease(id, CleanText(match.Groups[2].Value), $"nowosci.html#{id}");
    }

    /// <summary>Zwraca tytuł, treść HTML i pełny adres lokalny dla ścieżki typu „wskazniki.html#realny-xirr” lub „podatki.html”.</summary>
    public ManualSnippet? GetSnippet(string rawHref, string? fallbackText = null)
    {
        if (string.IsNullOrWhiteSpace(rawHref))
        {
            return null;
        }

        var normalized = rawHref.Trim().TrimStart('/');
        if (normalized.StartsWith("instrukcja/", StringComparison.Ordinal))
        {
            normalized = normalized["instrukcja/".Length..];
        }

        var cached = cache.GetOrAdd(normalized, Load);
        if (cached is not null)
        {
            return cached;
        }

        if (string.IsNullOrWhiteSpace(fallbackText))
        {
            return null;
        }

        var fullUrl = $"instrukcja/{normalized}";
        return new ManualSnippet("Instrukcja", $"<p>{WebUtility.HtmlEncode(fallbackText)}</p>", fullUrl);
    }

    private ManualSnippet? Load(string normalized)
    {
        var parts = normalized.Split('#', 2);
        var fileName = parts[0];
        var anchor = parts.Length == 2 ? parts[1] : null;
        if (!SafeFileName().IsMatch(fileName))
        {
            return null;
        }

        var path = Path.Combine(manualDir, fileName);
        if (!File.Exists(path))
        {
            return null;
        }

        var html = File.ReadAllText(path, Encoding.UTF8);
        var fullUrl = string.IsNullOrEmpty(anchor) ? $"instrukcja/{fileName}" : $"instrukcja/{fileName}#{anchor}";

        (string Title, string Body)? extracted = string.IsNullOrEmpty(anchor)
            ? ExtractChapterIntro(html)
            : ExtractByAnchor(html, anchor);

        if (extracted is null)
        {
            return null;
        }

        var body = RewriteLinks(StripPopupNoise(extracted.Value.Body), fileName);
        return new ManualSnippet(extracted.Value.Title, body, fullUrl);
    }

    private static string StripPopupNoise(string html) =>
        FigureBlock().Replace(PathParagraph().Replace(html, string.Empty), string.Empty).Trim();

    private static (string Title, string Body)? ExtractByAnchor(string html, string anchor)
    {
        // 1. Pojedynczy kafelek / pojęcie: <div class="ind" id="...">...</div>
        var ind = ExtractBalancedBlock(html, "div", anchor);
        if (ind is not null)
        {
            return SplitHeadingAndBody(ind);
        }

        // 2. Hasło słownika: <dt id="...">...</dt> + następujące <dd>...</dd>
        var glossary = ExtractGlossaryTerm(html, anchor);
        if (glossary is not null)
        {
            return glossary;
        }

        // 2b. Pojedynczy wiersz tabeli kafelków: <tr id="..."><td>Nazwa</td><td>Opis</td></tr>
        var row = ExtractTableRow(html, anchor);
        if (row is not null)
        {
            return row;
        }

        // 3. Sekcja rozdziału: <section id="...">...</section> (zwięzły wstęp bez pod-kafelków, pełna reszta pod „Więcej w instrukcji”)
        var section = ExtractBalancedBlock(html, "section", anchor);
        if (section is not null)
        {
            var (title, body) = SplitHeadingAndBody(section);
            return (title, TrimToOverview(body));
        }

        // 4. Nagłówek podsekcji: <h2/h3 id="...">... do następnego nagłówka lub końca sekcji
        var headingBlock = ExtractFromHeadingAnchor(html, anchor);
        if (headingBlock is not null)
        {
            return SplitHeadingAndBody(headingBlock);
        }

        return null;
    }

    private static (string Title, string Body)? ExtractChapterIntro(string html)
    {
        var h1Match = Regex.Match(html, @"<h1[^>]*>(.*?)</h1>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        if (!h1Match.Success)
        {
            return null;
        }

        var title = CleanText(h1Match.Groups[1].Value);
        var sb = new StringBuilder();
        var lead = LeadParagraph().Match(html, h1Match.Index);
        if (lead.Success)
        {
            sb.AppendLine(lead.Value);
        }

        // Pierwsza sekcja rozdziału (zwykle „O czym jest ta strona” / „Podstawy”) - tylko zwięzły wstęp.
        var secStart = html.IndexOf("<section", h1Match.Index, StringComparison.OrdinalIgnoreCase);
        if (secStart >= 0)
        {
            var sec = ExtractBalancedFromIndex(html, "section", secStart);
            if (sec is not null)
            {
                var (_, secBody) = SplitHeadingAndBody(sec);
                var overview = TrimToOverview(secBody);
                if (!string.IsNullOrWhiteSpace(overview))
                {
                    sb.AppendLine(overview);
                }
            }
        }

        return sb.Length > 0 ? (title, sb.ToString()) : null;
    }

    private static (string Title, string Body) SplitHeadingAndBody(string blockHtml)
    {
        var m = FirstHeading().Match(blockHtml);
        if (!m.Success)
        {
            return ("Instrukcja", blockHtml.Trim());
        }

        var title = CleanText(m.Groups[2].Value);
        var body = (blockHtml[..m.Index] + blockHtml[(m.Index + m.Length)..]).Trim();
        return (title, body);
    }

    /// <summary>
    /// Dla długich sekcji bierze wstęp przed pierwszym zagnieżdżonym blokiem (<c>.ind</c>, <c>&lt;h3&gt;</c>); jeśli przed nim nie ma treści
    /// (np. sekcja zaczyna się od „Gdzie:” i od razu od pierwszego <c>.ind</c>), pokazuje treść tego pierwszego bloku.
    /// </summary>
    private static string TrimToOverview(string rawBody)
    {
        var body = StripPopupNoise(rawBody);
        var cut = body.Length;
        foreach (var marker in new[] { "<div class=\"ind\"", "<h3" })
        {
            var idx = body.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0 && idx < cut)
            {
                cut = idx;
            }
        }

        var prefix = body[..cut].Trim();
        if (CleanText(prefix).Length >= 40)
        {
            return prefix;
        }

        // Brak wstępu przed pierwszą podsekcją - pokaż pierwszy blok .ind (albo pierwszą podsekcję <h3>).
        var indStart = body.IndexOf("<div class=\"ind\"", StringComparison.OrdinalIgnoreCase);
        if (indStart >= 0 && ExtractBalancedFromIndex(body, "div", indStart) is { } firstInd)
        {
            return firstInd.Trim();
        }

        var h3Match = Regex.Match(body, @"<h3\b[^>]*>", RegexOptions.IgnoreCase);
        if (h3Match.Success)
        {
            var after = h3Match.Index + h3Match.Length;
            var stop = Regex.Match(body[after..], @"<h[23]\b|<div\s+class=""ind""", RegexOptions.IgnoreCase);
            var slice = stop.Success ? body.Substring(h3Match.Index, h3Match.Length + stop.Index) : body[h3Match.Index..];
            return slice.Trim();
        }

        return body;
    }

    private static string? ExtractBalancedBlock(string html, string tagName, string anchor)
    {
        var pattern = $@"<{tagName}\b[^>]*\bid=""{Regex.Escape(anchor)}""[^>]*>";
        var m = Regex.Match(html, pattern, RegexOptions.IgnoreCase);
        return m.Success ? ExtractBalancedFromIndex(html, tagName, m.Index) : null;
    }

    private static string? ExtractBalancedFromIndex(string html, string tagName, int startIndex)
    {
        var openEnd = html.IndexOf('>', startIndex);
        if (openEnd < 0)
        {
            return null;
        }

        var tokenRegex = new Regex($@"<(/?){tagName}\b", RegexOptions.IgnoreCase);
        var depth = 1;
        var pos = openEnd + 1;
        while (depth > 0)
        {
            var next = tokenRegex.Match(html, pos);
            if (!next.Success)
            {
                return null;
            }

            if (next.Groups[1].Value == "/")
            {
                depth--;
                if (depth == 0)
                {
                    return html[(openEnd + 1)..next.Index];
                }
            }
            else
            {
                depth++;
            }

            pos = next.Index + next.Length;
        }

        return null;
    }

    private static (string Title, string Body)? ExtractGlossaryTerm(string html, string anchor)
    {
        var dtPattern = $@"<dt\b[^>]*\bid=""{Regex.Escape(anchor)}""[^>]*>(.*?)</dt>";
        var dt = Regex.Match(html, dtPattern, RegexOptions.Singleline | RegexOptions.IgnoreCase);
        if (!dt.Success)
        {
            return null;
        }

        var title = CleanText(dt.Groups[1].Value);
        var after = dt.Index + dt.Length;
        var endMatch = Regex.Match(html[after..], @"<dt\b|</dl>", RegexOptions.IgnoreCase);
        var chunk = endMatch.Success ? html.Substring(after, endMatch.Index) : html[after..];
        var dds = Regex.Matches(chunk, @"<dd(?:\s+class=""([^""]*)"")?[^>]*>(.*?)</dd>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        var sb = new StringBuilder();
        foreach (Match dd in dds)
        {
            var cls = dd.Groups[1].Value;
            if (cls.Contains("see", StringComparison.OrdinalIgnoreCase))
            {
                continue; // własny przycisk „Więcej w instrukcji” w stopce okna
            }

            sb.Append("<p>").Append(dd.Groups[2].Value.Trim()).AppendLine("</p>");
        }

        return sb.Length > 0 ? (title, sb.ToString()) : null;
    }

    private static (string Title, string Body)? ExtractTableRow(string html, string anchor)
    {
        var trPattern = $@"<tr\b[^>]*\bid=""{Regex.Escape(anchor)}""[^>]*>(.*?)</tr>";
        var tr = Regex.Match(html, trPattern, RegexOptions.Singleline | RegexOptions.IgnoreCase);
        if (!tr.Success)
        {
            return null;
        }

        var cells = Regex.Matches(tr.Groups[1].Value, @"<td\b[^>]*>(.*?)</td>", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        if (cells.Count < 2)
        {
            return null;
        }

        var title = CleanText(cells[0].Groups[1].Value);
        var body = $"<p>{cells[1].Groups[1].Value.Trim()}</p>";
        return string.IsNullOrEmpty(title) ? null : (title, body);
    }

    private static string? ExtractFromHeadingAnchor(string html, string anchor)
    {
        var pattern = $@"<h[23]\b[^>]*\bid=""{Regex.Escape(anchor)}""[^>]*>";
        var m = Regex.Match(html, pattern, RegexOptions.IgnoreCase);
        if (!m.Success)
        {
            return null;
        }

        var after = m.Index + m.Length;
        var stop = Regex.Match(html[after..], @"<h[23]\b|</section>|<div\s+class=""ind""", RegexOptions.IgnoreCase);
        return stop.Success ? html.Substring(m.Index, m.Length + stop.Index) : html[m.Index..];
    }

    private static string RewriteLinks(string bodyHtml, string currentFile)
    {
        // Wewnętrzne kotwice (#...) i odnośniki do innych rozdziałów (*.html) kierujemy do /instrukcja/... w nowej karcie.
        var step1 = HashHref().Replace(bodyHtml, m => $"href=\"instrukcja/{currentFile}#{m.Groups[1].Value}\" target=\"_blank\" rel=\"noopener\"");
        var step2 = RelativeHtmlHref().Replace(step1, m => $"href=\"instrukcja/{m.Groups[1].Value}\" target=\"_blank\" rel=\"noopener\"");
        return RelativeImgSrc().Replace(step2, "src=\"img/");
    }

    private static string CleanText(string raw) =>
        Whitespace().Replace(WebUtility.HtmlDecode(HtmlTags().Replace(raw, string.Empty)), " ").Trim();
}
