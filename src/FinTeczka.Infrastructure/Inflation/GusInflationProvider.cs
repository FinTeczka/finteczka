using System.Globalization;
using System.Text;
using System.Net;
using System.Text.RegularExpressions;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Market;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Infrastructure.Inflation;

/// <summary>
/// Miesięczne wskaźniki CPI r/r z GUS - logika jak w calculate-polish-bond-interest.php:
/// <list type="number">
/// <item>znany adres CSV (jedno żądanie),</item>
/// <item>gdy dane są nieświeże - aktualny link wyszukany na stronie GUS (nazwa pliku się zmienia,
/// a stary URL potrafi zwracać HTTP 200 z danymi zamrożonymi),</item>
/// <item>ostatecznie lokalna kopia dołączona do aplikacji.</item>
/// </list>
/// Wybierany jest zbiór z NAJNOWSZYM odczytem.
/// </summary>
public sealed partial class GusInflationProvider(HttpClient http, ILogger<GusInflationProvider> logger) : IInflationProvider
{
    public const string HttpClientName = "gus";

    public const string GusPage = "https://stat.gov.pl/obszary-tematyczne/ceny-handel/wskazniki-cen/"
        + "wskazniki-cen-towarow-i-uslug-konsumpcyjnych-pot-inflacja-/"
        + "miesieczne-wskazniki-cen-towarow-i-uslug-konsumpcyjnych-od-1982-roku/";

    public const string GusCsvFallback = "https://stat.gov.pl/download/gfx/portalinformacyjny/pl/defaultstronaopisowa/4741/1/1/"
        + "miesieczne_wskazniki_cen_towarow_i_uslug_konsumpcyjnych_od_1982_roku__2_2.csv";

    private const string EmbeddedResource = "FinTeczka.Infrastructure.Data.cpi-gus.csv";

    [GeneratedRegex("href=\"([^\"]+\\.csv)\"", RegexOptions.IgnoreCase)]
    private static partial Regex CsvLinkRegex();

    public async Task<CpiDataResult> GetCpiAsync(CancellationToken ct = default)
    {
        // Wszystkie źródła, wybór zbioru z najnowszym odczytem: stały adres zapasowy bywa zamrożony (np. odczyty do lipca, gdy GUS
        // opublikował już wrzesień), więc „świeży” wg progu nie może zwalniać ze sprawdzenia aktualnego linku i kopii lokalnej.
        (IReadOnlyList<InflationRate> Data, string Source)? best = null;

        void Consider(IReadOnlyList<InflationRate> data, string source)
        {
            if (data.Count < 100)
            {
                return;
            }

            if (best is null || Latest(data) > Latest(best.Value.Data))
            {
                best = (data, source);
            }
        }

        if (await TryDownloadAsync(GusCsvFallback, ct) is { } raw)
        {
            Consider(Parse(raw), GusCsvFallback);
        }

        {
            var page = await TryDownloadAsync(GusPage, ct);
            if (page is not null)
            {
                var html = Encoding.UTF8.GetString(page);
                foreach (Match m in CsvLinkRegex().Matches(html))
                {
                    var href = WebUtility.HtmlDecode(m.Groups[1].Value);
                    if (!href.Contains("konsumpcyjn", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var url = href.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? href : "https://stat.gov.pl" + href;
                    if (url != GusCsvFallback && await TryDownloadAsync(url, ct) is { } csv)
                    {
                        Consider(Parse(csv), url);
                    }

                    break;
                }
            }
        }

        {
            await using var stream = typeof(GusInflationProvider).Assembly.GetManifestResourceStream(EmbeddedResource);
            if (stream is not null)
            {
                using var ms = new MemoryStream();
                await stream.CopyToAsync(ms, ct);
                Consider(Parse(ms.ToArray()), "kopia lokalna (dołączona do aplikacji)");
            }
        }

        if (best is null)
        {
            return new CpiDataResult([], "brak danych");
        }

        var latest = Latest(best.Value.Data);
        return new CpiDataResult(best.Value.Data, $"{best.Value.Source} (CPI do {latest / 100}-{latest % 100:00})");
    }

    private async Task<byte[]?> TryDownloadAsync(string url, CancellationToken ct)
    {
        try
        {
            using var response = await http.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogDebug("GUS {Url}: HTTP {Status}", url, (int)response.StatusCode);
                return null;
            }

            return await response.Content.ReadAsByteArrayAsync(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogDebug(ex, "GUS {Url}", url);
            return null;
        }
    }

    private static int Latest(IReadOnlyList<InflationRate> data) => data.Count == 0 ? 0 : data.Max(r => r.Year * 100 + r.Month);

    /// <summary>
    /// Parser CSV GUS. Celowo bez konwersji kodowania: potrzebne są tylko kolumny liczbowe, a właściwy wiersz
    /// rozpoznajemy po ASCII-owym fragmencie etykiety ("Analogiczny mies..." - r/r, "Poprzedni mies..." - m/m),
    /// dzięki czemu działa dla Windows-1250 i UTF-8. Miesiące bez odczytu r/r są pomijane (nie wolno traktować ich jak 0%).
    /// </summary>
    public static IReadOnlyList<InflationRate> Parse(byte[] raw)
    {
        var text = Encoding.Latin1.GetString(raw);
        var result = new Dictionary<(int, int), InflationRate>();
        var monthly = new Dictionary<(int, int), decimal>();
        var first = true;
        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (first)
            {
                first = false;
                continue;
            }

            var f = line.Split(';');
            if (f.Length < 6)
            {
                continue;
            }

            var label = new string(f[2].Where(c => c is >= ' ' and <= '~').ToArray());
            var yearOverYear = label.StartsWith("Analogiczny mies", StringComparison.Ordinal);
            if (!yearOverYear && !label.StartsWith("Poprzedni mies", StringComparison.Ordinal))
            {
                continue;
            }

            var value = f[5].Trim().Replace(',', '.');
            if (value.Length == 0
                || !decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var index)
                || !int.TryParse(f[3].Trim(), out var year) || !int.TryParse(f[4].Trim(), out var month))
            {
                continue;
            }

            if (yearOverYear)
            {
                result[(year, month)] = new InflationRate { Year = year, Month = month, CpiIndex = index };
            }
            else
            {
                monthly[(year, month)] = index;
            }
        }

        foreach (var (key, rate) in result)
        {
            rate.MonthIndex = monthly.TryGetValue(key, out var m) ? m : null;
        }

        return result.Values.OrderBy(r => r.Year).ThenBy(r => r.Month).ToList();
    }
}
