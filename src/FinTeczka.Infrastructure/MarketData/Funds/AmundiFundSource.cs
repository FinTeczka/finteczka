using System.Globalization;
using System.Text.Json;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;

namespace FinTeczka.Infrastructure.MarketData.Funds;

/// <summary>
/// Amundi (także dawne fundusze Lyxor): pozycje funduszu po ISIN z interfejsu strony produktów. Pozycja ma ISIN, kraj, sektor i rodzaj papieru.
/// Fundusze syntetyczne („Swap”) zwracają koszyk zastępczy - pomija je dostawca nadrzędny.
/// </summary>
public sealed class AmundiFundSource(HttpClient http) : IFundIssuerSource
{
    public const string HttpClientName = "fund-amundi";
    private const string Url = "https://www.amundietf.de/mapi/ProductAPI/getProductsData";
    private static readonly string[] Characteristics = ["SHARE_MARKETING_NAME"];
    private static readonly string[] CompositionFields = ["date", "type", "isin", "name", "weight", "currency", "sector", "countryOfRisk"];

    public string Name => "Amundi";

    public bool Matches(string fundName) =>
        fundName.Contains("Amundi", StringComparison.OrdinalIgnoreCase) || fundName.Contains("Lyxor", StringComparison.OrdinalIgnoreCase);

    public async Task<IssuerHoldings?> GetAsync(string isin, CancellationToken ct = default)
    {
        var body = JsonSerializer.Serialize(new
        {
            context = new { countryCode = "DEU", languageCode = "de", userProfileName = "RETAIL" },
            productIds = new[] { isin },
            productType = "PRODUCT",
            characteristics = Characteristics,
            composition = new { compositionFields = CompositionFields },
        });
        var response = await http.PostJsonAsync(Url, body, ct);
        if (response is null)
        {
            return null;
        }

        using var document = JsonDocument.Parse(response);
        return ParseHoldings(document.RootElement);
    }

    /// <summary>Pozycje pierwszego produktu z odpowiedzi; null - emitent nie zna ISIN (pusta lista produktów).</summary>
    public static IssuerHoldings? ParseHoldings(JsonElement root)
    {
        if (!root.TryGetProperty("products", out var products) || products.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Amundi: odpowiedź bez listy produktów.");
        }

        if (products.GetArrayLength() == 0)
        {
            return null;
        }

        if (!products[0].TryGetProperty("composition", out var composition) || composition.ValueKind != JsonValueKind.Object
            || !composition.TryGetProperty("compositionData", out var rows) || rows.ValueKind != JsonValueKind.Array)
        {
            return null; // produkt bez opublikowanego składu
        }

        var items = new List<FundPosition>();
        DateOnly? asOf = null;
        foreach (var row in rows.EnumerateArray())
        {
            if (!row.TryGetProperty("compositionCharacteristics", out var cells) || cells.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            string? Text(string name) => cells.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                && value.GetString() is { Length: > 0 } text ? text : null;
            var type = Text("type");
            if (Text("name") is not { } holdingName || !cells.TryGetProperty("weight", out var weight) || weight.ValueKind != JsonValueKind.Number
                || FundProfile.IsDerivative(type))
            {
                continue;
            }

            if (Text("date") is { } date && DateOnly.TryParse(date, CultureInfo.InvariantCulture, out var day) && (asOf is null || day > asOf))
            {
                asOf = day;
            }

            var kind = FundProfile.ParseClass(type, FundAssetClass.Stock);
            items.Add(new FundPosition(holdingName, weight.GetDecimal()) // udział podany jako ułamek
            {
                Isin = Text("isin") is { Length: 12 } isin ? isin : null,
                Country = Countries.ToIso(Text("countryOfRisk")),
                Sector = kind == FundAssetClass.Stock && Text("sector") is { } sector ? InstrumentSectors.ToPolish(sector) : null,
                Class = kind,
            });
        }

        return new IssuerHoldings("Amundi", asOf, items);
    }
}
