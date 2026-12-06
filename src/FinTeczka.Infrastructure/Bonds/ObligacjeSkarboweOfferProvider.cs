using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Bonds;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Infrastructure.Bonds;

/// <summary>
/// Parametry serii obligacji z bieżącej oferty na obligacjeskarbowe.pl (kod serii, oprocentowanie
/// pierwszego okresu, marża, opłata za przedterminowy wykup).
/// </summary>
public sealed partial class ObligacjeSkarboweOfferProvider(HttpClient http, ILogger<ObligacjeSkarboweOfferProvider> logger) : IBondOfferProvider
{
    public const string HttpClientName = "obligacje";

    private static readonly (TreasuryBondType Type, string Path)[] Pages =
    [
        (TreasuryBondType.Edo, "obligacje-10-letnie-edo"),
        (TreasuryBondType.Coi, "obligacje-4-letnie-coi"),
        (TreasuryBondType.Ros, "obligacje-6-letnie-ros"),
        (TreasuryBondType.Rod, "obligacje-12-letnie-rod"),
        (TreasuryBondType.Tos, "obligacje-3-letnie-tos"),
        (TreasuryBondType.Ots, "obligacje-3-miesieczne-ots"),
    ];

    [GeneratedRegex(@"<title>\s*([A-Z]{3}\d{4})", RegexOptions.IgnoreCase)]
    private static partial Regex TitleRegex();

    [GeneratedRegex(@"Oprocentowanie:\s*(?<rest>.{0,400})", RegexOptions.Singleline)]
    private static partial Regex RateBlockRegex();

    /// <summary>
    /// Wartość pola „Oprocentowanie:” - element za etykietą (na stronie strong + span). Samo okno tekstu za etykietą sięgałoby dalej, np. do
    /// przykładu ze stopą innej serii, gdy w polu (starsze karty) jest tylko marża.
    /// </summary>
    [GeneratedRegex(@"Oprocentowanie:\s*</(?:strong|b)>\s*<(?<tag>span|p|div)\b[^>]*>(?<value>.*?)</\k<tag>>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex RateFieldRegex();

    [GeneratedRegex(@"(\d+,\d{2})\s*%")]
    private static partial Regex PercentRegex();

    [GeneratedRegex(@"marża\s*(\d+,\d{2})\s*%", RegexOptions.IgnoreCase)]
    private static partial Regex MarginRegex();

    /// <summary>
    /// Starsze karty mają pole „Oprocentowanie:” bez liczby, a stopę pierwszego okresu w opisie cech serii („W pierwszym rocznym okresie odsetkowym
    /// wynosi 1,30%”) - nie w przykładach na tej samej stronie, które dotyczą innych serii („oprocentowanie wynosi 2,30% w pierwszym okresie…”).
    /// </summary>
    [GeneratedRegex(@"W pierwszym (?:\w+ )?okresie odsetkowym wynosi\s*(\d+,\d{2})\s*%", RegexOptions.IgnoreCase)]
    private static partial Regex DescribedRateRegex();

    /// <summary>Stopa pierwszego okresu w nagłówku karty (podpis ilustracji, np. „1,30<sub>%</sub>”) - w starszych i nowych kartach.</summary>
    [GeneratedRegex(@"<figcaption>\s*<span[^>]*>\s*(\d+,\d{2})\s*<sub>\s*%\s*</sub>", RegexOptions.IgnoreCase)]
    private static partial Regex HeaderRateRegex();

    /// <summary>Od tej daty sprzedaży obowiązuje wyższa opłata za przedterminowy wykup (druga kwota w opisie).</summary>
    private static readonly DateOnly HigherFeeFrom = new(2024, 9, 1);

    [GeneratedRegex(@"opłata wynosi\s*(\d+,\d{2})\s*zł", RegexOptions.IgnoreCase)]
    private static partial Regex FeeRegex();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex TagRegex();

    public async Task<IReadOnlyList<TreasuryBondSeries>> GetCurrentOfferAsync(CancellationToken ct = default)
    {
        var result = new List<TreasuryBondSeries>();
        foreach (var (type, path) in Pages)
        {
            try
            {
                var html = await http.GetStringAsync($"https://www.obligacjeskarbowe.pl/oferta-obligacji/{path}/", ct);
                if (Parse(html, type) is { } series)
                {
                    result.Add(series);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                logger.LogDebug(ex, "Oferta {Type}", type);
            }
        }

        return result;
    }

    /// <summary>
    /// Karta serii: null, gdy strona serii nie zna (404 albo przekierowanie na kartę innej serii) albo nie podaje jej parametrów; błąd sieci,
    /// przekroczony czas, inna odpowiedź niż 200/404 i strona bez karty serii (przerwa techniczna, ochrona przed robotami) -
    /// <see cref="BondOfferUnavailableException"/>, bo wtedy nie wiadomo, czy seria jest.
    /// </summary>
    public async Task<TreasuryBondSeries?> GetSeriesAsync(string series, CancellationToken ct = default)
    {
        if (!TreasuryBondSeries.TryParse(series, out var type, out _) || Pages.FirstOrDefault(p => p.Type == type).Path is not { } path)
        {
            return null;
        }

        string html;
        try
        {
            html = await http.GetStringAsync($"https://www.obligacjeskarbowe.pl/oferta-obligacji/{path}/{series.Trim().ToLowerInvariant()}/", ct);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            logger.LogDebug(ex, "Seria {Series}", series);
            return null;
        }
        catch (HttpRequestException ex)
        {
            throw new BondOfferUnavailableException($"obligacjeskarbowe.pl nie odpowiada ({(ex.StatusCode is { } status ? $"HTTP {(int)status}" : ex.Message)}).", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new BondOfferUnavailableException("obligacjeskarbowe.pl nie odpowiedziało w wyznaczonym czasie.", ex);
        }

        var title = TitleRegex().Match(html);
        if (!title.Success)
        {
            throw new BondOfferUnavailableException("obligacjeskarbowe.pl zwróciło stronę bez karty serii.");
        }

        return title.Groups[1].Value.Equals(series.Trim(), StringComparison.OrdinalIgnoreCase) ? Parse(html, type) : null;
    }

    /// <summary>
    /// Parametry z karty serii. Oprocentowanie pierwszego okresu z pola „Oprocentowanie:”, a gdy go tam nie ma (starsze serie - jest tylko marża) -
    /// z opisu cech serii albo z nagłówka karty; bez niego <see cref="TreasuryBondSeries.FirstPeriodRate"/> = 0, a nie marża.
    /// </summary>
    public static TreasuryBondSeries? Parse(string html, TreasuryBondType type)
    {
        var title = TitleRegex().Match(html);
        if (!title.Success)
        {
            return null;
        }

        var text = PlainText(html);
        var block = RateBlockRegex().Match(text);
        if (!block.Success)
        {
            return null;
        }

        var field = RateFieldRegex().Match(html);
        var rest = field.Success ? PlainText(field.Groups["value"].Value) : block.Groups["rest"].Value;
        var margin = MarginRegex().Match(rest);
        // Pierwsza wartość procentowa, która nie jest marżą; w starszych kartach pole jej nie ma - wtedy opis cech serii albo nagłówek karty.
        var rate = PercentRegex().Matches(rest).FirstOrDefault(p => !margin.Success || p.Index < margin.Index || p.Index > margin.Index + margin.Length)
                   ?? (DescribedRateRegex().Match(text) is { Success: true } described ? described
                       : HeaderRateRegex().Match(html) is { Success: true } header ? header : null);
        if (rate is null && !margin.Success)
        {
            return null;
        }

        var fees = FeeRegex().Matches(text);
        var series = new TreasuryBondSeries
        {
            Series = title.Groups[1].Value.ToUpperInvariant(),
            BondType = type,
            FirstPeriodRate = rate is null ? 0m : Num(rate.Groups[1].Value),
            Margin = margin.Success ? Num(margin.Groups[1].Value) : 0m,
            Source = rate is null ? "obligacjeskarbowe.pl (bez oprocentowania I okresu)" : "obligacjeskarbowe.pl",
        };
        series.EarlyRedemptionFee = fees.Count == 0 ? series.StandardEarlyRedemptionFee
            : Num(fees[fees.Count > 1 && series.SaleMonth < HigherFeeFrom ? 0 : fees.Count - 1].Groups[1].Value);
        return series;
    }

    private static decimal Num(string s) => decimal.Parse(s.Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture);

    /// <summary>Tekst bez znaczników i encji, z pojedynczymi odstępami.</summary>
    private static string PlainText(string html) => Regex.Replace(WebUtility.HtmlDecode(TagRegex().Replace(html, " ")), @"\s+", " ");
}
