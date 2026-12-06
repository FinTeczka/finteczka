using System.Text.Json;
using System.Text.RegularExpressions;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;

namespace FinTeczka.Infrastructure.MarketData.Funds;

/// <summary>
/// Vanguard (fundusze UCITS): lista funduszy ze strony produktów, ich ISIN-y i pozycje z interfejsu GraphQL strony. Pozycja ma kraj
/// (kod ISO), sektor i rodzaj papieru. Fundusz funduszy (LifeStrategy) składa się z funduszy Vanguarda - są rozwijane na własne pozycje.
/// </summary>
public sealed partial class VanguardFundSource(HttpClient http, FundSourceCache cache) : IFundIssuerSource
{
    public const string HttpClientName = "fund-vanguard";
    private const string ProductsUrl = "https://www.de.vanguard/professionell/anlageprodukte";
    private const string GraphQlUrl = "https://www.de.vanguard/gpx/graphql";
    private const string FundsQuery =
        "query FundsQuery($portIds: [String!]!) { funds(portIds: $portIds) { portId profile { fundFullName identifiers(altIds: [\"ISIN\"]) { altIdValue } } } }";
    private const string HoldingsQuery =
        "query FundsHoldingsQuery($portIds: [String!], $securityTypes: [String!], $lastItemKey: String) { borHoldings(portIds: $portIds) { "
        + "holdings(limit: 1500, securityTypes: $securityTypes, lastItemKey: $lastItemKey) { items { issuerName securityLongDescription "
        + "gicsSectorDescription icbSectorDescription marketValuePercentage ticker securityType effectiveDate bloombergIsoCountry } "
        + "totalHoldings lastItemKey } } }";
    /// <summary>Najwięcej stron po 1500 pozycji (fundusze obligacji mają kilkanaście tysięcy pozycji).</summary>
    private const int MaxPages = 20;
    private static readonly TimeSpan ListLifetime = TimeSpan.FromHours(24);
    private static readonly TimeSpan HoldingsLifetime = TimeSpan.FromHours(6);
    public sealed record VanguardFund(string PortId, string Name, IReadOnlyList<string> Isins);

    public string Name => "Vanguard";

    public bool Matches(string fundName) => fundName.Contains("Vanguard", StringComparison.OrdinalIgnoreCase);

    public async Task<IssuerHoldings?> GetAsync(string isin, CancellationToken ct = default)
    {
        var funds = await FundsAsync(ct);
        return funds.FirstOrDefault(f => f.Isins.Contains(isin, StringComparer.OrdinalIgnoreCase)) is { } fund ? await UnfoldAsync(fund, funds, ct) : null;
    }

    public async Task<IssuerHoldings?> GetByNameAsync(string fundName, CancellationToken ct = default)
    {
        var funds = await FundsAsync(ct);
        var name = FundNames.Base(fundName);
        return funds.FirstOrDefault(f => FundNames.Base(f.Name) == name) is { } fund ? await UnfoldAsync(fund, funds, ct) : null;
    }

    /// <summary>Pozycje funduszu; pozycje będące funduszami Vanguarda (fundusz funduszy) zastąpione ich własnymi pozycjami.</summary>
    private async Task<IssuerHoldings> UnfoldAsync(VanguardFund fund, IReadOnlyList<VanguardFund> funds, CancellationToken ct)
    {
        var own = await HoldingsAsync(fund.PortId, ct);
        var items = new List<FundPosition>(own.Items.Count);
        foreach (var item in own.Items)
        {
            if (item.Class == FundAssetClass.Fund && FindByName(funds, item.Name) is { } inner && inner.PortId != fund.PortId)
            {
                items.AddRange((await HoldingsAsync(inner.PortId, ct)).Items.Where(x => x.Class != FundAssetClass.Fund)
                    .Select(x => x with { Weight = x.Weight * item.Weight }));
            }
            else
            {
                items.Add(item);
            }
        }

        return own with { Items = items };
    }

    /// <summary>Fundusz składowy po nazwie z pozycji („Vanguard FTSE All-World UCITS ETF”) - dowolna jego klasa udziałów ma te same pozycje.</summary>
    public static VanguardFund? FindByName(IReadOnlyList<VanguardFund> funds, string name) =>
        name.Length < 8 ? null : funds.FirstOrDefault(f => f.Name.StartsWith(name.Trim(), StringComparison.OrdinalIgnoreCase));

    private Task<IReadOnlyList<VanguardFund>> FundsAsync(CancellationToken ct) => cache.GetAsync("vanguard:funds", ListLifetime, async () =>
    {
        var page = await http.GetBytesAsync(ProductsUrl, ct) ?? throw new HttpRequestException("Vanguard: brak strony z listą funduszy.");
        var portIds = ParsePortIds(System.Text.Encoding.UTF8.GetString(page));
        using var document = await QueryAsync("FundsQuery", FundsQuery, new { portIds }, ct);
        return ParseFunds(document.RootElement);
    });

    // Pozycje funduszy składowych zostają w pamięci: LifeStrategy 60 i 80 mają te same fundusze - drugi korzysta z pobranych dla pierwszego.
    private Task<IssuerHoldings> HoldingsAsync(string portId, CancellationToken ct) => cache.GetAsync("vanguard:holdings:" + portId, HoldingsLifetime, async () =>
    {
        var items = new List<FundPosition>();
        DateOnly? asOf = null;
        string? lastItemKey = null;
        for (var page = 0; page < MaxPages; page++)
        {
            // Klucz kolejnej strony wraca do źródła dokładnie w otrzymanej postaci (tekst z zagnieżdżonym JSON).
            using var document = await QueryAsync("FundsHoldingsQuery", HoldingsQuery, new { portIds = new[] { portId }, lastItemKey }, ct);
            var (pageItems, next, date) = ParseHoldings(document.RootElement);
            items.AddRange(pageItems);
            asOf ??= date;
            lastItemKey = next;
            if (string.IsNullOrEmpty(lastItemKey))
            {
                break;
            }
        }

        return new IssuerHoldings(Name, asOf, items);
    });

    private async Task<JsonDocument> QueryAsync(string operation, string query, object variables, CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(new { operationName = operation, variables, query });
        var response = await http.PostJsonAsync(GraphQlUrl, body, ct, r => r.Headers.TryAddWithoutValidation("X-Consumer-ID", "de7"))
                       ?? throw new HttpRequestException("Vanguard: brak odpowiedzi interfejsu.");
        var document = JsonDocument.Parse(response);
        if (document.RootElement.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
        {
            document.Dispose();
            throw new InvalidDataException("Vanguard: interfejs zwrócił błąd zapytania.");
        }

        return document;
    }

    /// <summary>Identyfikatory funduszy ze strony produktów (stan aplikacji zapisany w kodzie strony).</summary>
    public static IReadOnlyList<string> ParsePortIds(string html)
    {
        var match = PortIdsRegex().Match(html.Replace("&q;", "\"", StringComparison.Ordinal));
        return match.Success
            ? match.Groups["ids"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : throw new InvalidDataException("Vanguard: na stronie produktów nie ma listy funduszy.");
    }

    public static IReadOnlyList<VanguardFund> ParseFunds(JsonElement root)
    {
        var funds = new List<VanguardFund>();
        if (root.TryGetProperty("data", out var data) && data.TryGetProperty("funds", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var fund in list.EnumerateArray())
            {
                if (Text(fund, "portId") is { } portId && fund.TryGetProperty("profile", out var profile) && profile.ValueKind == JsonValueKind.Object
                    && Text(profile, "fundFullName") is { } name)
                {
                    var isins = profile.TryGetProperty("identifiers", out var ids) && ids.ValueKind == JsonValueKind.Array
                        ? ids.EnumerateArray().Select(i => Text(i, "altIdValue")).OfType<string>().ToList() : [];
                    funds.Add(new VanguardFund(portId, name, isins));
                }
            }
        }

        return funds.Count > 0 ? funds : throw new InvalidDataException("Vanguard: pusta lista funduszy.");
    }

    /// <summary>Jedna strona pozycji: pozycje (bez kontraktów walutowych i pochodnych), klucz kolejnej strony i dzień składu.</summary>
    public static (IReadOnlyList<FundPosition> Items, string? LastItemKey, DateOnly? AsOf) ParseHoldings(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var data) || !data.TryGetProperty("borHoldings", out var bor) || bor.ValueKind != JsonValueKind.Array
            || bor.GetArrayLength() == 0 || !bor[0].TryGetProperty("holdings", out var holdings) || holdings.ValueKind != JsonValueKind.Object
            || !holdings.TryGetProperty("items", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("Vanguard: odpowiedź bez listy pozycji.");
        }

        var items = new List<FundPosition>();
        DateOnly? asOf = null;
        foreach (var item in list.EnumerateArray())
        {
            var type = Text(item, "securityType");
            var name = Text(item, "issuerName") ?? Text(item, "securityLongDescription");
            if (name is null || FundProfile.IsDerivative(type) || !item.TryGetProperty("marketValuePercentage", out var percent)
                || percent.ValueKind != JsonValueKind.Number)
            {
                continue;
            }

            if (asOf is null && Text(item, "effectiveDate") is { } day && DateOnly.TryParse(day, System.Globalization.CultureInfo.InvariantCulture, out var date))
            {
                asOf = date;
            }

            var kind = FundProfile.ParseClass(type);
            items.Add(new FundPosition(name, FundHttp.FromPercent(percent.GetDecimal()))
            {
                Ticker = Text(item, "ticker"),
                Country = Countries.ToIso(Text(item, "bloombergIsoCountry")),
                Sector = kind == FundAssetClass.Stock && (Text(item, "gicsSectorDescription") ?? Text(item, "icbSectorDescription")) is { } sector
                    ? InstrumentSectors.ToPolish(sector) : null,
                Class = kind,
            });
        }

        return (items, Text(holdings, "lastItemKey"), asOf);
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
        && value.GetString() is { Length: > 0 } text ? text : null;

    [GeneratedRegex("\"portIds\"\\s*:\\s*\"(?<ids>[A-Za-z0-9,]+)\"", RegexOptions.CultureInvariant)]
    private static partial Regex PortIdsRegex();
}
