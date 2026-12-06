using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Valuation;

namespace FinTeczka.Infrastructure.MarketData;

/// <summary>
/// Alpha Vantage (darmowy klucz - 25 zapytań dziennie): konsensus prognoz EPS i przychodów (EARNINGS_ESTIMATES), wyniki kwartalne
/// (EARNINGS - zysk skorygowany, porównywalny z prognozami), przychody (INCOME_STATEMENT) i rozwodniona liczba akcji
/// (SHARES_OUTSTANDING), na życzenie także średnia cena docelowa analityków (OVERVIEW - bywa tylko w płatnym planie). Tylko spółki
/// z giełd amerykańskich. Klucz trafia wyłącznie do zapytań - nie do logów ani wyjątków.
/// </summary>
public sealed partial class AlphaVantageFundamentalsProvider(HttpClient http) : IFundamentalsProvider
{
    public const string HttpClientName = "AlphaVantage";
    /// <summary>Wyniki i prognozy są niezbędne; przychody i liczba akcji - tylko do metody P/S (bez nich zostaje P/E).</summary>
    private static readonly (string Name, bool Required)[] Functions =
        [("EARNINGS", true), ("EARNINGS_ESTIMATES", true), ("INCOME_STATEMENT", false), ("SHARES_OUTSTANDING", false)];
    private static readonly string[] RefusalFields = ["Information", "Note", "Error Message"];

    /// <summary>Przerwa między zapytaniami - darmowy klucz nie przyjmuje serii zapytań w tej samej sekundzie.</summary>
    internal TimeSpan Pause { get; init; } = TimeSpan.FromSeconds(1.2);

    public string Name => "Alpha Vantage";

    public int Requests(bool withAnalystTarget) => Functions.Length + (withAnalystTarget ? 1 : 0);

    /// <summary>Symbol Yahoo spółki z USA (MU, BRK-B) → Alpha Vantage (MU, BRK.B); z sufiksem giełdy (PKN.WA, SAP.DE) - null.</summary>
    public string? MapSymbol(string quoteSymbol) => UsSymbol().IsMatch(quoteSymbol) ? quoteSymbol.Replace('-', '.').ToUpperInvariant() : null;

    [GeneratedRegex("^[A-Za-z]{1,5}(-[A-Za-z]{1,2})?$")]
    private static partial Regex UsSymbol();

    public async Task<CompanyFundamentals> GetAsync(string symbol, string apiKey, bool withAnalystTarget, CancellationToken ct = default)
    {
        var documents = new List<JsonDocument>();
        var analystTargetRefused = false;
        try
        {
            foreach (var (function, required) in withAnalystTarget ? [.. Functions, ("OVERVIEW", false)] : Functions)
            {
                if (documents.Count > 0)
                {
                    await Task.Delay(Pause, ct);
                }

                var url = $"https://www.alphavantage.co/query?function={function}&symbol={Uri.EscapeDataString(symbol)}&apikey={Uri.EscapeDataString(apiKey)}";
                using var response = await http.GetAsync(url, ct);
                response.EnsureSuccessStatusCode();
                await using var stream = await response.Content.ReadAsStreamAsync(ct);
                var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
                documents.Add(doc);
                try
                {
                    ThrowIfRefused(doc.RootElement);
                }
                catch (FundamentalsProviderException ex) when (!required && ex.Failure != FundamentalsFailure.RateLimit)
                {
                    documents[^1] = JsonDocument.Parse("{}"); // bez tych danych - sama metoda P/E albo bez celu analityków
                    doc.Dispose();
                    analystTargetRefused |= function == "OVERVIEW";
                }
            }

            var data = Parse(documents[0].RootElement, documents[1].RootElement, documents[2].RootElement, documents[3].RootElement);
            if (withAnalystTarget)
            {
                data.AnalystTargetPrice = Dec(documents[4].RootElement, "AnalystTargetPrice") is > 0 and var target ? target : null;
                data.AnalystTargetUnavailable = analystTargetRefused;
            }

            return data;
        }
        finally
        {
            documents.ForEach(d => d.Dispose());
        }
    }

    /// <summary>Odmowa przychodzi z kodem 200 i jednym polem tekstowym (Information / Note / Error Message).</summary>
    internal static void ThrowIfRefused(JsonElement root)
    {
        var message = root.ValueKind != JsonValueKind.Object ? null
            : RefusalFields.Select(k => root.TryGetProperty(k, out var v) ? v.GetString() : null).FirstOrDefault(m => m is not null);
        if (message is null)
        {
            return;
        }

        if (message.Contains("rate limit", StringComparison.OrdinalIgnoreCase) || message.Contains("requests per day", StringComparison.OrdinalIgnoreCase)
            || message.Contains("call frequency", StringComparison.OrdinalIgnoreCase) || message.Contains("spreading out", StringComparison.OrdinalIgnoreCase))
        {
            throw new FundamentalsProviderException(FundamentalsFailure.RateLimit, "Wyczerpany limit zapytań Alpha Vantage.");
        }

        if (message.Contains("apikey", StringComparison.OrdinalIgnoreCase) || message.Contains("api key", StringComparison.OrdinalIgnoreCase))
        {
            throw new FundamentalsProviderException(FundamentalsFailure.InvalidKey, "Alpha Vantage odrzucił klucz API.");
        }

        throw new FundamentalsProviderException(FundamentalsFailure.NoData, "Alpha Vantage nie udostępnia danych tej spółki.");
    }

    internal static CompanyFundamentals Parse(JsonElement earnings, JsonElement estimates, JsonElement income, JsonElement shares)
    {
        var result = new CompanyFundamentals();
        var quarters = new Dictionary<DateOnly, QuarterlyFigure>();
        foreach (var q in Items(earnings, "quarterlyEarnings"))
        {
            if (Date(q, "fiscalDateEnding") is { } end)
            {
                quarters[end] = new QuarterlyFigure { FiscalEnd = end, ReportedDate = Date(q, "reportedDate"), Eps = Dec(q, "reportedEPS") };
            }
        }

        foreach (var q in Items(income, "quarterlyReports"))
        {
            if (Date(q, "fiscalDateEnding") is not { } end)
            {
                continue;
            }

            result.Currency ??= Text(q, "reportedCurrency");
            if (!quarters.TryGetValue(end, out var figure))
            {
                quarters[end] = figure = new QuarterlyFigure { FiscalEnd = end };
            }

            figure.Revenue = Dec(q, "totalRevenue");
        }

        result.Quarters = quarters.Values.OrderBy(q => q.FiscalEnd).ToList();
        foreach (var e in Items(estimates, "estimates"))
        {
            var horizon = Text(e, "horizon") ?? string.Empty;
            var fiscalYear = horizon.Contains("year", StringComparison.OrdinalIgnoreCase);
            if (Date(e, "date") is { } end && (fiscalYear || horizon.Contains("quarter", StringComparison.OrdinalIgnoreCase)))
            {
                result.Estimates.Add(new ConsensusEstimate
                {
                    FiscalEnd = end,
                    FiscalYear = fiscalYear,
                    Eps = Dec(e, "eps_estimate_average"),
                    Revenue = Dec(e, "revenue_estimate_average"),
                    EpsAnalysts = Dec(e, "eps_estimate_analyst_count") is { } n ? (int)n : null,
                });
            }
        }

        result.Estimates = result.Estimates.OrderBy(e => e.FiscalEnd).ThenBy(e => e.FiscalYear).ToList();
        result.Shares = Items(shares, "data")
            .Select(s => (Date: Date(s, "date"), Diluted: Dec(s, "shares_outstanding_diluted") ?? Dec(s, "shares_outstanding_basic")))
            .Where(s => s.Date is not null && s.Diluted is > 0)
            .Select(s => new SharesFigure { Date = s.Date!.Value, Diluted = s.Diluted!.Value })
            .OrderBy(s => s.Date)
            .ToList();

        if (result.Quarters.All(q => q.Eps is null) && result.Estimates.Count == 0)
        {
            throw new FundamentalsProviderException(FundamentalsFailure.NoData, "Alpha Vantage nie ma wyników ani prognoz tej spółki.");
        }

        return result;
    }

    private static IEnumerable<JsonElement> Items(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object)
            : [];

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s && s != "None" ? s : null;

    /// <summary>Liczby jako tekst („2.95”, „None”, czasem liczba JSON).</summary>
    private static decimal? Dec(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var n) ? n
        : Text(e, name) is { } s && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed
        : null;

    private static DateOnly? Date(JsonElement e, string name) =>
        Text(e, name) is { } s && DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
}
