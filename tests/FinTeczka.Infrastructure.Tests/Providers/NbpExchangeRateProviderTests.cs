using System.Net;
using System.Text.Json;
using FinTeczka.Infrastructure.Fx;
using FinTeczka.Infrastructure.Tests.TestSupport;

namespace FinTeczka.Infrastructure.Tests.Providers;

public class NbpExchangeRateProviderTests
{
    private const string SeriesJson = """
        {"table":"A","currency":"dolar amerykański","code":"usd","rates":[
          {"no":"001/A/NBP/2025","effectiveDate":"2025-01-02","mid":4.1012},
          {"no":"002/A/NBP/2025","effectiveDate":"2025-01-03","mid":4.1219}
        ]}
        """;

    private const string TableJson = """
        [{"table":"A","no":"200/A/NBP/2025","effectiveDate":"2025-10-15","rates":[
          {"currency":"dolar amerykański","code":"USD","mid":3.6512},
          {"currency":"euro","code":"EUR","mid":4.2551},
          {"currency":"frank szwajcarski","code":"CHF","mid":4.5810}
        ]}]
        """;

    [Fact]
    public void ParseSeries_reads_mid_rates_with_table_numbers()
    {
        var rates = NbpExchangeRateProvider.ParseSeries(JsonDocument.Parse(SeriesJson).RootElement);

        Assert.Equal(2, rates.Count);
        Assert.All(rates, r => Assert.Equal("USD", r.Currency));
        Assert.Equal(new DateOnly(2025, 1, 2), rates[0].Date);
        Assert.Equal(4.1012m, rates[0].Rate);
        Assert.Equal("001/A/NBP/2025", rates[0].TableNumber);
        Assert.Equal(4.1219m, rates[1].Rate);
    }

    [Fact]
    public void ParseTable_reads_all_currencies_of_the_table()
    {
        var rates = NbpExchangeRateProvider.ParseTable(JsonDocument.Parse(TableJson).RootElement);

        Assert.Equal(["USD", "EUR", "CHF"], rates.Select(r => r.Currency));
        Assert.All(rates, r => Assert.Equal(new DateOnly(2025, 10, 15), r.Date));
        Assert.All(rates, r => Assert.Equal("200/A/NBP/2025", r.TableNumber));
        Assert.Equal(4.2551m, rates[1].Rate);
    }

    [Fact]
    public async Task GetRates_builds_nbp_url_and_parses_response()
    {
        var handler = new FakeHttpMessageHandler(_ => FakeHttpMessageHandler.Json(SeriesJson));
        var provider = new NbpExchangeRateProvider(handler.CreateClient());

        var rates = await provider.GetRatesAsync("USD", new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31));

        Assert.Equal(2, rates.Count);
        var uri = Assert.Single(handler.Requests);
        Assert.Equal("https://api.nbp.pl/api/exchangerates/rates/a/usd/2025-01-01/2025-01-31/?format=json", uri.AbsoluteUri);
    }

    [Fact]
    public async Task GetRates_returns_empty_list_when_nbp_has_no_data()
    {
        var handler = new FakeHttpMessageHandler(_ => FakeHttpMessageHandler.Status(HttpStatusCode.NotFound));
        var provider = new NbpExchangeRateProvider(handler.CreateClient());

        Assert.Empty(await provider.GetRatesAsync("USD", new DateOnly(2025, 1, 4), new DateOnly(2025, 1, 5)));
    }

    [Fact]
    public async Task Rejected_request_is_an_error_not_days_without_rates()
    {
        // Pusta lista trafiłaby do zbioru dni bez tabel (FxService) - a to tylko odrzucone zapytanie.
        var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("400 BadRequest - Przekroczony limit 367 dni / Limit of 367 days has been exceeded"),
        });
        var provider = new NbpExchangeRateProvider(handler.CreateClient());

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => provider.GetRatesAsync("USD", new DateOnly(2024, 1, 1), new DateOnly(2025, 6, 30)));
        Assert.Equal(HttpStatusCode.BadRequest, error.StatusCode);
        Assert.Contains("367 dni", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetRates_throws_on_server_error()
    {
        var handler = new FakeHttpMessageHandler(_ => FakeHttpMessageHandler.Status(HttpStatusCode.InternalServerError));
        var provider = new NbpExchangeRateProvider(handler.CreateClient());

        await Assert.ThrowsAsync<HttpRequestException>(() => provider.GetRatesAsync("USD", new DateOnly(2025, 1, 1), new DateOnly(2025, 1, 31)));
    }

    [Fact]
    public async Task GetCurrentTable_parses_table_a()
    {
        var handler = new FakeHttpMessageHandler(_ => FakeHttpMessageHandler.Json(TableJson));
        var provider = new NbpExchangeRateProvider(handler.CreateClient());

        var rates = await provider.GetCurrentTableAsync();

        Assert.Equal(3, rates.Count);
        Assert.Equal("https://api.nbp.pl/api/exchangerates/tables/a/?format=json", Assert.Single(handler.Requests).AbsoluteUri);
    }
}
