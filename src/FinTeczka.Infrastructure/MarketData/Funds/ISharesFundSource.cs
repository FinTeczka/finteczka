using System.Globalization;
using System.Text.Json;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;

namespace FinTeczka.Infrastructure.MarketData.Funds;

/// <summary>
/// iShares (BlackRock): spis funduszy z wyszukiwarki produktów (ISIN → identyfikator portfela) i pozycje z danych strony produktu.
/// Pozycja ma ISIN, kraj, sektor i klasę aktywów. Serwis odrzuca zapytania z adresów serwerowni - z łącza domowego odpowiada.
/// </summary>
public sealed class ISharesFundSource(HttpClient http, FundSourceCache cache) : IFundIssuerSource
{
    public const string HttpClientName = "fund-ishares";
    private const string IndexUrl = "https://www.ishares.com/varnish-api/blk-product-screener-server/api/v1/product-screener/product-data"
                                    + "?country=de&language=de&siteName=de-ishares-v2&userType=individual";
    private const string HoldingsUrl = "https://www.ishares.com/varnish-api/uk-retail01-product-data/product-data/api/v2/get-product-data"
                                       + "?appSubType=ISHARES&appType=PRODUCT_PAGE&component=holdings&locale=en_GB&targetSite=ishares-uk&userType=individual"
                                       + "&excludeContent=true&includeConfig=false&portfolioId=";
    private static readonly TimeSpan IndexLifetime = TimeSpan.FromHours(24);

    public string Name => "iShares";

    public bool Matches(string fundName) => fundName.Contains("iShares", StringComparison.OrdinalIgnoreCase);

    /// <summary>Spis funduszy: identyfikator portfela po ISIN i po nazwie funduszu bez klasy udziałów.</summary>
    public sealed record FundIndex(IReadOnlyDictionary<string, string> ByIsin, IReadOnlyDictionary<string, string> ByName);

    public async Task<IssuerHoldings?> GetAsync(string isin, CancellationToken ct = default) =>
        (await IndexAsync(ct)).ByIsin.TryGetValue(isin, out var portfolioId) ? await HoldingsAsync(portfolioId, ct) : null;

    public async Task<IssuerHoldings?> GetByNameAsync(string fundName, CancellationToken ct = default) =>
        (await IndexAsync(ct)).ByName.TryGetValue(FundNames.Base(fundName), out var portfolioId) ? await HoldingsAsync(portfolioId, ct) : null;

    private async Task<IssuerHoldings?> HoldingsAsync(string portfolioId, CancellationToken ct)
    {
        var response = await http.GetBytesAsync(HoldingsUrl + Uri.EscapeDataString(portfolioId), ct);
        if (response is null)
        {
            return null;
        }

        using var document = JsonDocument.Parse(response);
        return ParseHoldings(document.RootElement);
    }

    private Task<FundIndex> IndexAsync(CancellationToken ct) => cache.GetAsync("ishares:index", IndexLifetime, async () =>
    {
        var response = await http.GetBytesAsync(IndexUrl, ct) ?? throw new HttpRequestException("iShares: brak spisu funduszy.");
        using var document = JsonDocument.Parse(response);
        return ParseIndex(document.RootElement);
    });

    /// <summary>Spis funduszy: obiekt, którego wartości (czasem opakowane w pole „r”) mają ISIN, nazwę i identyfikator portfela.</summary>
    public static FundIndex ParseIndex(JsonElement root)
    {
        var byIsin = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var byName = new Dictionary<string, string>(StringComparer.Ordinal);
        if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (var entry in root.EnumerateObject())
            {
                var fund = entry.Value.ValueKind == JsonValueKind.Object && entry.Value.TryGetProperty("r", out var wrapped) ? wrapped : entry.Value;
                if (fund.ValueKind == JsonValueKind.Object && fund.TryGetProperty("isin", out var isin) && isin.ValueKind == JsonValueKind.String
                    && isin.GetString() is { Length: 12 } code)
                {
                    var portfolioId = fund.TryGetProperty("portfolioId", out var id) && id.ValueKind is JsonValueKind.Number or JsonValueKind.String
                        ? id.ToString() : entry.Name;
                    byIsin[code] = portfolioId;
                    if (fund.TryGetProperty("fundName", out var name) && name.ValueKind == JsonValueKind.String && name.GetString() is { Length: > 0 } fundName)
                    {
                        byName.TryAdd(FundNames.Base(fundName), portfolioId); // klasy udziałów jednego funduszu mają te same pozycje
                    }
                }
            }
        }

        return byIsin.Count > 0 ? new FundIndex(byIsin, byName) : throw new InvalidDataException("iShares: pusty spis funduszy.");
    }

    /// <summary>Pozycje zapisane kolumnami: każda kolumna to tablica wartości kolejnych pozycji.</summary>
    public static IssuerHoldings ParseHoldings(JsonElement root)
    {
        if (!root.TryGetProperty("componentsByNameMap", out var components) || !components.TryGetProperty("holdings", out var holdings)
            || !holdings.TryGetProperty("containersByNameMap", out var containers) || !containers.TryGetProperty("all", out var all)
            || !all.TryGetProperty("dataPointsByNameMap", out var columns) || columns.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("iShares: odpowiedź bez listy pozycji.");
        }

        JsonElement? Column(string name) => columns.TryGetProperty(name, out var column) && column.ValueKind == JsonValueKind.Object
            && column.TryGetProperty("value", out var value) ? value : null;
        string? Cell(JsonElement? column, int row) => column is { ValueKind: JsonValueKind.Array } values && row < values.GetArrayLength()
            && values[row].ValueKind == JsonValueKind.String && values[row].GetString() is { Length: > 0 } text && text != "-" ? text : null;

        var names = Column("issueName");
        var weights = Column("holdingPercent");
        if (names is not { ValueKind: JsonValueKind.Array } || weights is not { ValueKind: JsonValueKind.Array })
        {
            throw new InvalidDataException("iShares: brak kolumn nazwy i udziału.");
        }

        var (isins, tickers, countries, sectors, classes) = (Column("isin"), Column("ticker"), Column("countryOfRisk"), Column("sectorName"), Column("assetClass"));
        var items = new List<FundPosition>();
        for (var row = 0; row < Math.Min(names.Value.GetArrayLength(), weights.Value.GetArrayLength()); row++)
        {
            var type = Cell(classes, row);
            if (Cell(names, row) is not { } name || weights.Value[row].ValueKind != JsonValueKind.Number || FundProfile.IsDerivative(type))
            {
                continue;
            }

            var kind = FundProfile.ParseClass(type, FundAssetClass.Stock);
            items.Add(new FundPosition(name, FundHttp.FromPercent(weights.Value[row].GetDecimal()))
            {
                Isin = Cell(isins, row) is { Length: 12 } isin ? isin : null,
                Ticker = Cell(tickers, row),
                Country = Countries.ToIso(Cell(countries, row)),
                Sector = kind == FundAssetClass.Stock && Cell(sectors, row) is { } sector ? InstrumentSectors.ToPolish(sector) : null,
                Class = kind,
            });
        }

        // Dzień składu: liczba w postaci 20261111.
        DateOnly? asOf = Column("asOfDate") is { } date && DateOnly.TryParseExact(date.ToString(), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? day : null;
        return new IssuerHoldings("iShares", asOf, items);
    }
}
