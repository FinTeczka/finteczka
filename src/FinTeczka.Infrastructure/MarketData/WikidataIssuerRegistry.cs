using System.Text.Json;
using System.Text.RegularExpressions;
using FinTeczka.Application.Abstractions;

namespace FinTeczka.Infrastructure.MarketData;

/// <summary>
/// Rejestr spółek z Wikidata (licencja CC0, bez klucza): spółka notowana pod symbolem na giełdzie (właściwość P414 z kwalifikatorem P249)
/// albo o podobnej nazwie - jej ISIN-y (P946) i kraj (P17 → kod ISO P297). Zapytania SPARQL z własnym User-Agentem, jak wymagają zasady
/// Wikimedia; wyniki potwierdza dopiero wyszukiwarka notowań (<see cref="Application.Services.IsinService"/>).
/// </summary>
public sealed partial class WikidataIssuerRegistry(HttpClient http) : IIssuerRegistry
{
    public const string HttpClientName = "Wikidata";
    public const string UserAgent = "FinTeczka/1.0 (samodzielnie hostowany portfel inwestycyjny; ISIN i kraj emitenta)";
    private const string SparqlEndpoint = "https://query.wikidata.org/sparql";
    private const string ApiEndpoint = "https://www.wikidata.org/w/api.php";

    /// <summary>Kody giełd z wyszukiwarki notowań → giełdy w Wikidata (te z symbolami spółek; Euronext także jako całość).</summary>
    private static readonly Dictionary<string, string[]> Exchanges = new(StringComparer.OrdinalIgnoreCase)
    {
        ["WSE"] = ["Q59551"],
        ["NMS"] = ["Q82059"], ["NGM"] = ["Q82059"], ["NCM"] = ["Q82059"], ["NAS"] = ["Q82059"],
        ["NYQ"] = ["Q13677"], ["NYS"] = ["Q13677"],
        ["LSE"] = ["Q171240"], ["IOB"] = ["Q171240"],
        ["GER"] = ["Q151139"], ["FRA"] = ["Q151139"], ["ETR"] = ["Q151139"],
        ["PAR"] = ["Q2385849", "Q842108"], ["AMS"] = ["Q478720", "Q842108"], ["BRU"] = ["Q1146518", "Q842108"], ["LIS"] = ["Q842108"],
        ["MIL"] = ["Q936563"], ["MCE"] = ["Q617426"], ["EBS"] = ["Q661834"], ["SWX"] = ["Q661834"],
        ["TOR"] = ["Q818723"], ["TYO"] = ["Q217475"], ["JPX"] = ["Q217475"], ["HKG"] = ["Q496672"],
        ["CPH"] = ["Q1019983"], ["STO"] = ["Q1019992"], ["HEL"] = ["Q581755"], ["OSL"] = ["Q909158"],
    };

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<IssuerInfo>>> FindByTickersAsync(string exchange, IReadOnlyCollection<string> tickers,
        CancellationToken ct = default)
    {
        var safe = tickers.Select(t => t.Trim().ToUpperInvariant()).Where(t => Ticker().IsMatch(t)).Distinct().ToList();
        if (!Exchanges.TryGetValue(exchange, out var items) || safe.Count == 0)
        {
            return new Dictionary<string, IReadOnlyList<IssuerInfo>>();
        }

        var query = $$"""
            SELECT ?c ?cLabel ?ticker ?isin ?cc WHERE {
              VALUES ?ticker { {{string.Join(' ', safe.Select(t => $"\"{t}\""))}} }
              VALUES ?ex { {{string.Join(' ', items.Select(q => $"wd:{q}"))}} }
              ?c p:P414 ?st . ?st ps:P414 ?ex ; pq:P249 ?ticker .
              OPTIONAL { ?c wdt:P946 ?isin }
              OPTIONAL { ?c wdt:P17 ?co . ?co wdt:P297 ?cc }
              SERVICE wikibase:label { bd:serviceParam wikibase:language "en". }
            }
            """;
        var rows = await SparqlAsync(query, ct);
        return rows.GroupBy(r => r.GetValueOrDefault("ticker") ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Key.Length > 0)
            .ToDictionary(g => g.Key.ToUpperInvariant(), g => (IReadOnlyList<IssuerInfo>)Issuers(g), StringComparer.OrdinalIgnoreCase);
    }

    public async Task<IReadOnlyList<IssuerInfo>> FindByNameAsync(string name, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return [];
        }

        var url = $"{ApiEndpoint}?action=wbsearchentities&format=json&language=en&type=item&limit=5&search={Uri.EscapeDataString(name.Trim())}";
        using var search = JsonDocument.Parse(await http.GetStringAsync(url, ct));
        var ids = search.RootElement.TryGetProperty("search", out var hits)
            ? hits.EnumerateArray().Select(h => h.GetProperty("id").GetString()).Where(id => id is not null && EntityId().IsMatch(id)).ToList()
            : [];
        if (ids.Count == 0)
        {
            return [];
        }

        var query = $$"""
            SELECT ?c ?cLabel ?isin ?cc WHERE {
              VALUES ?c { {{string.Join(' ', ids.Select(id => $"wd:{id}"))}} }
              ?c wdt:P946 ?isin .
              OPTIONAL { ?c wdt:P17 ?co . ?co wdt:P297 ?cc }
              SERVICE wikibase:label { bd:serviceParam wikibase:language "en". }
            }
            """;
        // Kolejność trafień wyszukiwarki (najlepsze pierwsze).
        var issuers = (await SparqlAsync(query, ct)).GroupBy(r => r.GetValueOrDefault("c") ?? string.Empty)
            .ToDictionary(g => g.Key, g => Issuers(g).Single());
        return ids.Select(id => issuers.GetValueOrDefault($"http://www.wikidata.org/entity/{id}")).OfType<IssuerInfo>().ToList();
    }

    private static List<IssuerInfo> Issuers(IEnumerable<Dictionary<string, string>> rows) => rows
        .GroupBy(r => r.GetValueOrDefault("c") ?? string.Empty)
        .Select(c => new IssuerInfo(
            c.Select(r => r.GetValueOrDefault("cLabel")).FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? string.Empty,
            c.Select(r => r.GetValueOrDefault("isin")?.Trim().ToUpperInvariant()).OfType<string>().Distinct().ToList(),
            c.Select(r => r.GetValueOrDefault("cc")?.Trim().ToUpperInvariant()).OfType<string>().Distinct().ToList()))
        .ToList();

    private async Task<List<Dictionary<string, string>>> SparqlAsync(string query, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{SparqlEndpoint}?format=json&query={Uri.EscapeDataString(query)}");
        request.Headers.Accept.ParseAdd("application/sparql-results+json");
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct));
        return json.RootElement.GetProperty("results").GetProperty("bindings").EnumerateArray()
            .Select(b => b.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetProperty("value").GetString() ?? string.Empty))
            .ToList();
    }

    /// <summary>Symbol giełdowy bez znaków, które mogłyby zmienić zapytanie SPARQL.</summary>
    [GeneratedRegex("^[A-Z0-9][A-Z0-9.\\-&]{0,14}$")]
    private static partial Regex Ticker();

    [GeneratedRegex("^Q[0-9]{1,12}$")]
    private static partial Regex EntityId();
}

/// <summary>Rejestr spółek bez dostępu do sieci (notowania syntetyczne) - niczego nie znajduje.</summary>
public sealed class NoIssuerRegistry : IIssuerRegistry
{
    public Task<IReadOnlyDictionary<string, IReadOnlyList<IssuerInfo>>> FindByTickersAsync(string exchange, IReadOnlyCollection<string> tickers,
        CancellationToken ct = default) => Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<IssuerInfo>>>(new Dictionary<string, IReadOnlyList<IssuerInfo>>());

    public Task<IReadOnlyList<IssuerInfo>> FindByNameAsync(string name, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<IssuerInfo>>([]);
}
