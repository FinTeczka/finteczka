using FinTeczka.Infrastructure.MarketData;
using FinTeczka.Infrastructure.Tests.TestSupport;

namespace FinTeczka.Infrastructure.Tests.Providers;

/// <summary>Rejestr spółek z Wikidata - odpowiedzi SPARQL i wyszukiwarki podstawione (dane zgodne z Wikidata z 03.11.2026).</summary>
public class WikidataIssuerRegistryTests
{
    private const string TickerRows = """
        {"head":{"vars":["c","cLabel","ticker","isin","cc"]},"results":{"bindings":[
          {"c":{"type":"uri","value":"http://www.wikidata.org/entity/Q713418"},"cLabel":{"type":"literal","value":"TSMC"},"ticker":{"type":"literal","value":"TSM"},"isin":{"type":"literal","value":"US8740391003"},"cc":{"type":"literal","value":"TW"}},
          {"c":{"type":"uri","value":"http://www.wikidata.org/entity/Q713418"},"cLabel":{"type":"literal","value":"TSMC"},"ticker":{"type":"literal","value":"TSM"},"isin":{"type":"literal","value":"TW0002330008"},"cc":{"type":"literal","value":"TW"}},
          {"c":{"type":"uri","value":"http://www.wikidata.org/entity/Q20800404"},"cLabel":{"type":"literal","value":"Alphabet Inc."},"ticker":{"type":"literal","value":"GOOG"},"isin":{"type":"literal","value":"US02079K1079"},"cc":{"type":"literal","value":"US"}},
          {"c":{"type":"uri","value":"http://www.wikidata.org/entity/Q95"},"cLabel":{"type":"literal","value":"Google"},"ticker":{"type":"literal","value":"GOOG"},"cc":{"type":"literal","value":"US"}}
        ]}}
        """;

    [Fact]
    public async Task Companies_listed_under_tickers_are_grouped_with_their_isins_and_countries()
    {
        var handler = new FakeHttpMessageHandler(_ => FakeHttpMessageHandler.Json(TickerRows));
        var registry = new WikidataIssuerRegistry(handler.CreateClient());

        var found = await registry.FindByTickersAsync("NYQ", ["TSM", "GOOG", "BAD\"}"]);

        var tsmc = Assert.Single(found["TSM"]);
        Assert.Equal("TSMC", tsmc.Name);
        Assert.Equal(["US8740391003", "TW0002330008"], tsmc.Isins);
        Assert.Equal(["TW"], tsmc.Countries);
        Assert.Equal(2, found["GOOG"].Count); // Alphabet i Google (bez ISIN-u)
        var query = Uri.UnescapeDataString(Assert.Single(handler.Requests).Query);
        Assert.Contains("\"TSM\" \"GOOG\"", query, StringComparison.Ordinal);
        Assert.Contains("wd:Q13677", query, StringComparison.Ordinal); // NYSE
        Assert.DoesNotContain("BAD", query, StringComparison.Ordinal); // symbol, który mógłby zmienić zapytanie, pominięty
    }

    [Fact]
    public async Task Exchange_without_a_registry_counterpart_is_not_queried()
    {
        var handler = new FakeHttpMessageHandler(_ => throw new InvalidOperationException("Bez zapytań."));

        Assert.Empty(await new WikidataIssuerRegistry(handler.CreateClient()).FindByTickersAsync("PNK", ["XYZ"]));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Name_search_returns_companies_with_an_isin_in_the_order_of_the_search()
    {
        var handler = new FakeHttpMessageHandler(r => r.RequestUri!.Host == "www.wikidata.org"
            ? FakeHttpMessageHandler.Json("""{"search":[{"id":"Q9148395","label":"Alior Bank"},{"id":"Q138411838","label":"Alior Bank Romania"}]}""")
            : FakeHttpMessageHandler.Json("""
                {"results":{"bindings":[
                  {"c":{"value":"http://www.wikidata.org/entity/Q9148395"},"cLabel":{"value":"Alior Bank"},"isin":{"value":"PLALIOR00045"},"cc":{"value":"PL"}}
                ]}}
                """));

        var found = await new WikidataIssuerRegistry(handler.CreateClient()).FindByNameAsync("Alior Bank");

        var alior = Assert.Single(found);
        Assert.Equal(("Alior Bank", "PLALIOR00045", "PL"), (alior.Name, alior.Isins.Single(), alior.Countries.Single()));
        Assert.Contains("search=Alior%20Bank", handler.Requests[0].Query, StringComparison.Ordinal);
    }
}
