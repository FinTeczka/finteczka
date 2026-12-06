using System.Net;
using System.Text.RegularExpressions;

namespace FinTeczka.Application.DataService;

/// <summary>
/// Wynik analizy jednej pobranej strony HTML podczas wykrywania własnych źródeł notowań.
/// Mechanizm jest w pełni ogólny - nie zna nazw ani adresów żadnego dostawcy.
/// </summary>
internal sealed record PageDiscovery(
    IReadOnlyList<string> Subpages,
    IReadOnlyList<string> QuoteEndpoints,
    IReadOnlyList<string> IntradayTemplates,
    IReadOnlyList<string> SymbolPageTemplates,
    IReadOnlyList<string> RelatedSites,
    bool HasHtmlTable);

/// <summary>
/// Ogólny ekstraktor kandydatów na adresy plików z kursami, wykresów świecowych (TradingView UDF i szablony z <c>{symbol}</c>)
/// oraz podstron notowań z dowolnej strony WWW podanej przez administratora.
/// </summary>
internal static partial class CustomQuoteDiscovery
{
    private static readonly string[] MarketPathKeywords =
    [
        "notowani", "akcj", "obligac", "etf", "indeks", "kontrakt", "opcj", "jednolit",
        "newconnect", "globalconnect", "certyfikat", "wykres", "quote", "market", "stock",
        "bond", "chart", "share", "price", "kurs", "rynek", "gield",
    ];

    private static readonly string[] IgnoredPathKeywords =
    [
        "regulac", "biuletyn", "doradc", "alert", "kontakt", "logow", "pomoc", "statystyk",
        "kariera", "o-nas", "polityk", "faq", "komunikat", "aktualnosci", "kalendarz",
        "wspierania", "szczegolnym", "pakietow", "zmiana-kroku", "biso", "rodzinne",
        "sklad-", "pelna-wersja", "changelang=", "segment=", "wyszukiwark", "edukacj",
        "szkolen", "promocj", "oferta", "cennik", "rachun", "login", "register", "cookie",
        "/a/", "/wiadomosc", "/artykul", "/news/", "/dywidend", "stopy-zwrotu", "kalendarium",
        "/ranking", "/portfel", "kapitalizacja", "obserwowane", "indeks-strachu", "/fundusze/",
    ];

    private static readonly string[] StaticExtensions =
    [
        ".js", ".css", ".png", ".jpg", ".jpeg", ".gif", ".webp", ".svg", ".ico",
        ".woff", ".woff2", ".ttf", ".eot", ".pdf", ".mp4", ".mp3", ".zip", ".mst",
    ];

    private static readonly string[] DataFileExtensions = [".xls", ".xlsx", ".csv", ".json"];

    private static readonly string[] ExportQueryMarkers = ["download", "export", "format=", "xls", "csv", "json"];

    private static readonly string[] RelatedSiteKeywords =
    [
        "notowani", "quote", "market", "kurs",
    ];

    [GeneratedRegex(@"(?:href|action|data-url)\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Compiled, matchTimeoutMilliseconds: 3000)]
    private static partial Regex HtmlLinkRegex();

    [GeneratedRegex(@"""(?<key>path|index_path|endpoint|data_url|quotes_url|api_url|datafeed_url|stock_page|url)""\s*:\s*""(?<val>(?:\\.|[^""\\])+)""", RegexOptions.IgnoreCase | RegexOptions.Compiled, matchTimeoutMilliseconds: 3000)]
    private static partial Regex JsonUrlPropertyRegex();

    [GeneratedRegex(@"(?:[?&])(?<param>[a-z0-9_]*(?:xls|csv|export|download|tab|type)[a-z0-9_]*)=1(?:$|&)", RegexOptions.IgnoreCase | RegexOptions.Compiled, matchTimeoutMilliseconds: 3000)]
    private static partial Regex NumberedExportParamRegex();

    [GeneratedRegex(@"^https?://", RegexOptions.IgnoreCase | RegexOptions.Compiled, matchTimeoutMilliseconds: 1000)]
    private static partial Regex HttpSchemeRegex();

    /// <summary>Normalizuje adres wpisany przez użytkownika - dopisuje https:// gdy pominięto schemat.</summary>
    internal static string NormalizeSiteUrl(string? input)
    {
        var trimmed = input?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        return HttpSchemeRegex().IsMatch(trimmed) ? trimmed : "https://" + trimmed;
    }

    /// <summary>Porównuje domeny z pominięciem prefiksu „www.” (np. example.com i www.example.com to ta sama witryna).</summary>
    internal static bool IsSameSite(Uri a, Uri b) =>
        string.Equals(StripWww(a.Host), StripWww(b.Host), StringComparison.OrdinalIgnoreCase);

    internal static string StripWww(string host) =>
        host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;

    internal static PageDiscovery ExtractFromPage(string html, Uri pageUri)
    {
        var subpages = new List<string>();
        var quoteEndpoints = new List<string>();
        var intradayTemplates = new List<string>();
        var symbolPageTemplates = new List<string>();
        var relatedSites = new List<string>();

        var seenSub = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenEnd = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenIntraday = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenSymPage = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenRelated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddSubpage(Uri uri)
        {
            var clean = StripFragment(uri);
            if (clean is not null && !string.Equals(clean, StripFragment(pageUri), StringComparison.OrdinalIgnoreCase) && seenSub.Add(clean))
            {
                subpages.Add(clean);
            }
        }

        void AddEndpoint(Uri uri)
        {
            var clean = StripFragment(uri);
            if (clean is not null && seenEnd.Add(clean))
            {
                quoteEndpoints.Add(clean);
            }
        }

        void AddIntraday(string template)
        {
            if (seenIntraday.Add(template))
            {
                intradayTemplates.Add(template);
            }
        }

        // 1. Zwykłe linki w HTML (<a href>, form action, data-url).
        try
        {
            foreach (Match match in HtmlLinkRegex().Matches(html))
            {
                var raw = WebUtility.HtmlDecode(match.Groups[1].Value).Trim();
                if (raw.Length == 0 || raw.StartsWith('#') || raw.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
                    || raw.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("tel:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (raw.Contains("--symbol--", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryResolveTemplate(pageUri, raw) is { } symTpl && seenSymPage.Add(symTpl))
                    {
                        symbolPageTemplates.Add(symTpl);
                    }

                    continue;
                }

                if (!Uri.TryCreate(pageUri, raw, out var target) || target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps)
                {
                    continue;
                }

                if (HasStaticExtension(target.AbsolutePath))
                {
                    continue;
                }

                if (IsSameSite(pageUri, target))
                {
                    if (LooksLikeExportEndpoint(target))
                    {
                        AddEndpoint(target);
                    }
                    else if (LooksLikeMarketSubpage(target.PathAndQuery))
                    {
                        AddSubpage(target);
                    }
                }
                else if (LooksLikeRelatedMarketSite(target))
                {
                    var clean = StripFragment(target);
                    if (clean is not null && seenRelated.Add(clean))
                    {
                        relatedSites.Add(clean);
                    }
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
        }

        // 2. Ścieżki i konfiguracje w osadzonych blokach JSON (np. datafeed_url TradingView UDF, endpointy JSON).
        try
        {
            foreach (Match match in JsonUrlPropertyRegex().Matches(html))
            {
                var key = match.Groups["key"].Value;
                var val = UnescapeJsonString(match.Groups["val"].Value).Trim();
                if (val.Length < 2 || val.Contains('\n') || val.Contains('\r'))
                {
                    continue;
                }

                if (val.Contains("--symbol--", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryResolveTemplate(pageUri, val) is { } symTpl && seenSymPage.Add(symTpl))
                    {
                        symbolPageTemplates.Add(symTpl);
                    }

                    continue;
                }

                // Standard TradingView UDF: pole „datafeed_url” oznacza adres bazowy z końcówką /history?symbol=…&resolution=…&from=…&to=…
                if (key.Equals("datafeed_url", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryResolveSameSite(pageUri, val) is { } baseUri)
                    {
                        var trimmed = baseUri.AbsoluteUri.TrimEnd('/');
                        AddIntraday($"{trimmed}/history?symbol={{symbol}}&resolution={{interwal}}&from={{od}}&to={{do}}");
                    }

                    continue;
                }

                // Szablon świec z placeholderem {symbol} (np. /.../Charts/{symbol}/15T).
                if (val.Contains("{symbol}", StringComparison.OrdinalIgnoreCase))
                {
                    if ((val.Contains("chart", StringComparison.OrdinalIgnoreCase)
                         || val.Contains("candle", StringComparison.OrdinalIgnoreCase)
                         || val.Contains("intraday", StringComparison.OrdinalIgnoreCase)
                         || val.Contains("tick", StringComparison.OrdinalIgnoreCase))
                        && !val.Contains("{itemsLimit}", StringComparison.OrdinalIgnoreCase)
                        && !val.Contains("/trades", StringComparison.OrdinalIgnoreCase)
                        && TryResolveTemplate(pageUri, val) is { } intradayTpl)
                    {
                        AddIntraday(intradayTpl);
                    }

                    continue;
                }

                if (val.Contains('{') || val.Contains('}'))
                {
                    continue;
                }

                if (TryResolveSameSite(pageUri, val) is not { } target || HasStaticExtension(target.AbsolutePath))
                {
                    continue;
                }

                var pq = target.PathAndQuery;
                if (LooksLikeApiQuoteEndpoint(pq))
                {
                    AddEndpoint(target);
                }
                else if (LooksLikeMarketSubpage(pq))
                {
                    AddSubpage(target);
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
        }

        // 3. Dodatkowo linki do podstron notowań zapisane w JSON-ach menu (np. „/notowania\/akcje”).
        try
        {
            foreach (Match match in JsonPathMenuRegex().Matches(html))
            {
                var val = UnescapeJsonString(match.Groups[1].Value).Trim();
                if (val.Contains("--symbol--", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryResolveTemplate(pageUri, val) is { } symTpl && seenSymPage.Add(symTpl))
                    {
                        symbolPageTemplates.Add(symTpl);
                    }

                    continue;
                }

                if (TryResolveSameSite(pageUri, val) is { } target && !HasStaticExtension(target.AbsolutePath) && LooksLikeMarketSubpage(target.PathAndQuery))
                {
                    AddSubpage(target);
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
        }

        var hasHtmlTable = html.Contains("<table", StringComparison.OrdinalIgnoreCase);
        return new PageDiscovery(subpages, quoteEndpoints, intradayTemplates, symbolPageTemplates, relatedSites, hasHtmlTable);
    }

    [GeneratedRegex(@"""(\\/[a-z0-9_-]+(?:\\/[a-z0-9_.-]+){0,3})""", RegexOptions.IgnoreCase | RegexOptions.Compiled, matchTimeoutMilliseconds: 3000)]
    private static partial Regex JsonPathMenuRegex();

    /// <summary>Jeśli adres ma numerowany parametr pobierania (np. download_xls=1), generuje wariant z kolejnym numerem (=2, =3…).</summary>
    internal static string? NumberedVariant(string url, int number)
    {
        var match = NumberedExportParamRegex().Match(url);
        if (!match.Success)
        {
            return null;
        }

        var param = match.Groups["param"].Value;
        var prefix = url[..match.Index];
        var sep = url[match.Index];
        var suffix = url[(match.Index + match.Length)..];
        var trailing = match.Value.EndsWith('&') ? "&" : string.Empty;
        return $"{prefix}{sep}{param}={number}{trailing}{suffix}";
    }

    /// <summary>Klucz grupy ścieżki API (bez ostatniego segmentu) - pozwala sprawdzić obsługę ?date={data} raz na grupę, zamiast pytać o każdy plik osobno.</summary>
    internal static string? HistoryGroupKey(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !string.IsNullOrEmpty(uri.Query))
        {
            return null;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        var slash = path.LastIndexOf('/');
        return slash > 0 ? $"{uri.Scheme}://{uri.Authority}{path[..slash]}" : null;
    }

    /// <summary>Czytelna, krótka nazwa proponowana dla wykrytego źródła (domena + dział/parametr).</summary>
    internal static string SuggestName(string url, int maxLength)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return "Własne źródło";
        }

        var host = StripWww(uri.Host);
        var label = ExtractLabel(uri);
        var full = string.IsNullOrWhiteSpace(label) ? host : $"{host} - {label}";
        return full.Length <= maxLength ? full : full[..maxLength].TrimEnd();
    }

    /// <summary>Priorytet podstrony do odwiedzenia: krótsze, czyste adresy działów i wykresów idą przed długimi ścieżkami.</summary>
    internal static int SubpagePriority(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return 100;
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var score = segments.Length * 10 + (string.IsNullOrEmpty(uri.Query) ? 0 : 25) + (uri.AbsolutePath.Contains(':') ? 15 : 0);
        var path = uri.AbsolutePath.ToLowerInvariant();
        if (path.Contains("akcj") || path.Contains("etf") || path.Contains("wykres") || path.Contains("chart")
            || path.Contains("obligac") || path.Contains("newconnect") || path.Contains("notowania"))
        {
            score -= 5;
        }

        return score;
    }

    /// <summary>Priorytet końcówki do sprawdzenia: pełne zestawienia (tab=all, type=ALL, showTable, group/) przed zawężonymi filtrami.</summary>
    internal static int EndpointPriority(string url)
    {
        var lower = url.ToLowerInvariant();
        var score = 50;
        if (lower.Contains("/group/")) score -= 20;
        if (lower.Contains("tab=all")) score -= 15;
        if (lower.Contains("type=all") || lower.Contains("type=&")) score -= 10;
        if (lower.Contains("start=showtable")) score -= 10;
        if (lower.Contains("download_xls=1")) score -= 8;
        if (lower.Contains("fix1") || lower.Contains("fix2") || lower.Contains("type=ns") || lower.Contains("type=notc")) score += 15;
        return score;
    }

    private static string ExtractLabel(Uri uri)
    {
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var last = segments.LastOrDefault() ?? string.Empty;
        if (last.Equals("ajaxindex.php", StringComparison.OrdinalIgnoreCase) || last.EndsWith(".php", StringComparison.OrdinalIgnoreCase))
        {
            var q = ParseQuery(uri.Query);
            var parts = new List<string>();
            if (q.TryGetValue("type", out var type) && type.Length > 0 && !type.Equals("ALL", StringComparison.OrdinalIgnoreCase))
            {
                parts.Add(type);
            }
            else if (q.TryGetValue("start", out var start) && start.Equals("showTable", StringComparison.OrdinalIgnoreCase))
            {
                parts.Add("notowania");
            }
            else if (q.TryGetValue("action", out var action) && action.Length > 0)
            {
                parts.Add(action);
            }

            if (q.TryGetValue("system_type", out var sys) && sys.Length > 0)
            {
                parts.Add(sys);
            }

            return parts.Count > 0 ? string.Join(" ", parts) : "notowania";
        }

        var cleanLast = Path.GetFileNameWithoutExtension(last);
        if (string.IsNullOrWhiteSpace(cleanLast))
        {
            cleanLast = last;
        }

        var query = ParseQuery(uri.Query);
        foreach (var (k, v) in query)
        {
            if ((k.Contains("xls", StringComparison.OrdinalIgnoreCase) || k.Contains("csv", StringComparison.OrdinalIgnoreCase)
                 || k.Contains("tab", StringComparison.OrdinalIgnoreCase)) && int.TryParse(v, out var n) && n > 0)
            {
                return n > 1 ? $"{cleanLast} ({n})" : cleanLast;
            }
        }

        return cleanLast;
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = eq < 0 ? pair : pair[..eq];
            var value = eq < 0 ? string.Empty : Uri.UnescapeDataString(pair[(eq + 1)..]);
            result[key] = value;
        }

        return result;
    }

    /// <summary>
    /// Czy link wygląda na eksport pliku danych (np. .xls/.csv/.json, ajaxindex albo parametr zapytania download/export/format=).
    /// Nie dopasowuje słów „export”/„download” w środku zwykłej ścieżki (np. nazwy spółki „STALEXPORT”) ani manifestu aplikacji.
    /// </summary>
    private static bool LooksLikeExportEndpoint(Uri target)
    {
        var path = target.AbsolutePath;
        var query = target.Query;
        if (query.Contains("changelang=", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/manifest.json", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith("/site.webmanifest", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (DataFileExtensions.Any(ext => path.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (path.Contains("ajaxindex", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (query.Length > 1 && ExportQueryMarkers.Any(m => query.Contains(m, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        // Osobny segment ścieżki równy „export” albo „download” (np. /notowania/export), nigdy podciąg w nazwie spółki.
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Any(s => s.Equals("export", StringComparison.OrdinalIgnoreCase) || s.Equals("download", StringComparison.OrdinalIgnoreCase));
    }

    private static bool LooksLikeApiQuoteEndpoint(string pathAndQuery)
    {
        var lower = pathAndQuery.ToLowerInvariant();
        if (!lower.Contains("/api/") && !lower.Contains(".json") && !lower.Contains("quotes") && !lower.Contains("market"))
        {
            return false;
        }

        // Odrzucamy pojedyncze zapytania wyszukiwarki, transakcji jednego symbolu i pusty adres bazowy bez grupy/symbolu.
        if (lower.EndsWith("/quotes", StringComparison.Ordinal) || lower.Contains("tickers=") || lower.Contains("symbols=")
            || lower.Contains("/trades") || lower.Contains("attachment") || lower.Contains("login") || lower.Contains("search"))
        {
            return false;
        }

        return lower.Contains("/group/") || lower.Contains("/quotes/") || lower.Contains("/market/") || lower.EndsWith(".json", StringComparison.Ordinal);
    }

    private static bool LooksLikeMarketSubpage(string pathAndQuery)
    {
        var lower = pathAndQuery.ToLowerInvariant();
        // Odrzucamy linki do artykułów (długie tytuły z wieloma myślnikami) i warianty sortowania tabeli z przecinkami (np. ,0,2).
        if (lower.Length > 100 || lower.Contains(',') || lower.Count(c => c == '-') >= 4
            || IgnoredPathKeywords.Any(k => lower.Contains(k, StringComparison.Ordinal)))
        {
            return false;
        }

        return MarketPathKeywords.Any(k => lower.Contains(k, StringComparison.Ordinal));
    }

    /// <summary>Serwisy społecznościowe i sklepy z aplikacjami (człon nazwy domeny) - odnośniki do nich nie są stronami notowań.</summary>
    private static readonly string[] UnrelatedSiteLabels = ["facebook", "twitter", "linkedin", "youtube", "instagram", "google", "apple"];

    private static bool LooksLikeRelatedMarketSite(Uri target)
    {
        // Serwis rozpoznaje się po nazwie hosta, nie po fragmencie adresu: tekst „x.com/” pasował do każdej domeny zakończonej na „x.com”,
        // a „apple.” - także do ścieżki albo cudzej domeny z takim fragmentem.
        var host = target.Host.ToLowerInvariant();
        if (host == "x.com" || host.EndsWith(".x.com", StringComparison.Ordinal) || host.Split('.').Any(label => UnrelatedSiteLabels.Contains(label)))
        {
            return false;
        }

        return RelatedSiteKeywords.Any(k => target.AbsolutePath.Contains(k, StringComparison.OrdinalIgnoreCase));
    }

    private static bool HasStaticExtension(string path) =>
        StaticExtensions.Any(ext => path.EndsWith(ext, StringComparison.OrdinalIgnoreCase));

    private static Uri? TryResolveSameSite(Uri baseUri, string raw)
    {
        if (!Uri.TryCreate(baseUri, raw, out var target) || target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps)
        {
            return null;
        }

        return IsSameSite(baseUri, target) ? target : null;
    }

    private static string? TryResolveTemplate(Uri baseUri, string raw)
    {
        // Tymczasowa zamiana nawiasów klamrowych, żeby Uri.TryCreate ich nie zakodował jako %7B / %7D.
        const string Open = "__FT_OPEN__";
        const string Close = "__FT_CLOSE__";
        var masked = raw.Replace("{", Open, StringComparison.Ordinal).Replace("}", Close, StringComparison.Ordinal);
        if (TryResolveSameSite(baseUri, masked) is not { } uri)
        {
            return null;
        }

        return uri.AbsoluteUri.Replace(Open, "{", StringComparison.Ordinal).Replace(Close, "}", StringComparison.Ordinal);
    }

    private static string? StripFragment(Uri uri)
    {
        var builder = new UriBuilder(uri) { Fragment = string.Empty };
        return builder.Uri.AbsoluteUri;
    }

    private static string UnescapeJsonString(string raw) =>
        raw.Replace(@"\/", "/", StringComparison.Ordinal)
            .Replace(@"\u0026", "&", StringComparison.OrdinalIgnoreCase)
            .Replace(@"\u003d", "=", StringComparison.OrdinalIgnoreCase)
            .Replace(@"\u003f", "?", StringComparison.OrdinalIgnoreCase)
            .Replace(@"\\", @"\", StringComparison.Ordinal);
}
