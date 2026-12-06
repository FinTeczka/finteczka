using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Infrastructure.MarketData;
using FinTeczka.Infrastructure.Tests.TestSupport;

namespace FinTeczka.Infrastructure.Tests.Providers;

public class AlphaVantageFundamentalsProviderTests
{
    private const string Earnings = """
        {"symbol":"ABC","annualEarnings":[{"fiscalDateEnding":"2025-12-31","reportedEPS":"4.10"}],
         "quarterlyEarnings":[
           {"fiscalDateEnding":"2026-09-30","reportedDate":"2026-10-21","reportedEPS":"1.25","estimatedEPS":"1.2","surprise":"0.05","surprisePercentage":"4.1","reportTime":"post-market"},
           {"fiscalDateEnding":"2026-06-30","reportedDate":"2026-07-22","reportedEPS":"None","estimatedEPS":"1.1"},
           {"fiscalDateEnding":"2026-03-31","reportedDate":"2026-04-22","reportedEPS":"-0.40","estimatedEPS":"0.9"}]}
        """;

    private const string Estimates = """
        {"symbol":"ABC","estimates":[
          {"date":"2027-12-31","horizon":"fiscal year","eps_estimate_average":"6.20","revenue_estimate_average":"9000000000.00","eps_estimate_analyst_count":"18"},
          {"date":"2026-12-31","horizon":"fiscal year","eps_estimate_average":"4.80","revenue_estimate_average":"8100000000.00","eps_estimate_analyst_count":"20"},
          {"date":"2026-12-31","horizon":"fiscal quarter","eps_estimate_average":"1.40","revenue_estimate_average":"2100000000.00","eps_estimate_analyst_count":"15"},
          {"date":"2026-12-31","horizon":"something else","eps_estimate_average":"9.99"}]}
        """;

    private const string Income = """
        {"symbol":"ABC","quarterlyReports":[
          {"fiscalDateEnding":"2026-09-30","reportedCurrency":"USD","totalRevenue":"2050000000"},
          {"fiscalDateEnding":"2026-06-30","reportedCurrency":"USD","totalRevenue":"1990000000"},
          {"fiscalDateEnding":"2025-12-31","reportedCurrency":"USD","totalRevenue":"None"}]}
        """;

    private const string Shares = """
        {"symbol":"ABC","status":"success","data":[
          {"date":"2026-09-30","shares_outstanding_diluted":"500000000","shares_outstanding_basic":"490000000"},
          {"date":"2026-06-30","shares_outstanding_diluted":"None","shares_outstanding_basic":"495000000"}]}
        """;

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public void Parse_reads_quarters_estimates_revenue_currency_and_diluted_shares()
    {
        var data = AlphaVantageFundamentalsProvider.Parse(Json(Earnings), Json(Estimates), Json(Income), Json(Shares));

        Assert.Equal("USD", data.Currency);
        Assert.Equal([new DateOnly(2025, 12, 31), new DateOnly(2026, 3, 31), new DateOnly(2026, 6, 30), new DateOnly(2026, 9, 30)], data.Quarters.Select(q => q.FiscalEnd));
        var q3 = data.Quarters[^1];
        Assert.Equal((1.25m, 2_050_000_000m, new DateOnly(2026, 10, 21)), (q3.Eps!.Value, q3.Revenue!.Value, q3.ReportedDate!.Value));
        Assert.Equal(-0.40m, data.Quarters[1].Eps);
        Assert.Null(data.Quarters[2].Eps); // „None”
        Assert.Equal(1_990_000_000m, data.Quarters[2].Revenue);
        Assert.Null(data.Quarters[0].Eps); // kwartał tylko z rachunku wyników, bez przychodu („None”)

        Assert.Equal(3, data.Estimates.Count); // inny horyzont pominięty
        var year = data.Estimates.Single(e => e.FiscalYear && e.FiscalEnd == new DateOnly(2026, 12, 31));
        Assert.Equal((4.80m, 8_100_000_000m, 20), (year.Eps!.Value, year.Revenue!.Value, year.EpsAnalysts!.Value));
        Assert.Single(data.Estimates, e => !e.FiscalYear);

        // Rozwodniona liczba akcji, a gdy jej brak - podstawowa.
        Assert.Equal([495_000_000m, 500_000_000m], data.Shares.Select(s => s.Diluted));
    }

    [Theory]
    [InlineData("""{"Information":"We have detected your API key as XYZ and our standard API rate limit is 25 requests per day."}""", FundamentalsFailure.RateLimit)]
    [InlineData("""{"Note":"Thank you for using Alpha Vantage! Our standard API call frequency is 5 calls per minute."}""", FundamentalsFailure.RateLimit)]
    [InlineData("""{"Error Message":"the parameter apikey is invalid or missing."}""", FundamentalsFailure.InvalidKey)]
    [InlineData("""{"Information":"This is a premium endpoint."}""", FundamentalsFailure.NoData)]
    public void Refusals_are_classified(string json, FundamentalsFailure expected)
    {
        var ex = Assert.Throws<FundamentalsProviderException>(() => AlphaVantageFundamentalsProvider.ThrowIfRefused(Json(json)));
        Assert.Equal(expected, ex.Failure);
    }

    [Fact]
    public void Company_without_results_and_estimates_has_no_data()
    {
        var ex = Assert.Throws<FundamentalsProviderException>(() => AlphaVantageFundamentalsProvider.Parse(Json("{}"), Json("{}"), Json("{}"), Json("{}")));
        Assert.Equal(FundamentalsFailure.NoData, ex.Failure);
    }

    [Theory]
    [InlineData("MU", "MU")]
    [InlineData("brk-b", "BRK.B")]
    [InlineData("PKN.WA", null)]
    [InlineData("SAP.DE", null)]
    [InlineData("^GSPC", null)]
    [InlineData("EURUSD=X", null)]
    public void Only_us_listings_are_mapped(string quoteSymbol, string? expected) =>
        Assert.Equal(expected, new AlphaVantageFundamentalsProvider(new HttpClient()).MapSymbol(quoteSymbol));

    [Theory]
    [InlineData("""{"Symbol":"ABC","AnalystTargetPrice":"412.50","AnalystRatingBuy":"20"}""", 412.50, false)]
    [InlineData("""{"Information":"This is a premium endpoint. You may subscribe to any of the premium plans."}""", null, true)]
    public async Task Analyst_target_is_an_optional_fifth_request(string overview, double? expected, bool unavailable)
    {
        var handler = new FakeHttpMessageHandler(request => FakeHttpMessageHandler.Json(request.RequestUri!.Query switch
        {
            var q when q.Contains("function=OVERVIEW", StringComparison.Ordinal) => overview,
            var q when q.Contains("function=EARNINGS_ESTIMATES", StringComparison.Ordinal) => Estimates,
            var q when q.Contains("function=EARNINGS", StringComparison.Ordinal) => Earnings,
            var q when q.Contains("function=INCOME_STATEMENT", StringComparison.Ordinal) => Income,
            _ => Shares,
        }));
        var provider = new AlphaVantageFundamentalsProvider(handler.CreateClient()) { Pause = TimeSpan.Zero };

        var data = await provider.GetAsync("ABC", "KLUCZ1234TEST", withAnalystTarget: true);

        Assert.Equal(5, handler.Requests.Count);
        Assert.Equal((expected is null ? null : (decimal)expected.Value, unavailable), (data.AnalystTargetPrice, data.AnalystTargetUnavailable));
        Assert.Equal(4, data.Quarters.Count); // odmowa celu analityków nie psuje reszty danych
    }

    [Fact]
    public async Task GetAsync_asks_four_functions_and_a_refusal_does_not_reveal_the_key()
    {
        var handler = new FakeHttpMessageHandler(request => FakeHttpMessageHandler.Json(request.RequestUri!.Query switch
        {
            var q when q.Contains("function=EARNINGS_ESTIMATES", StringComparison.Ordinal) => Estimates,
            var q when q.Contains("function=EARNINGS", StringComparison.Ordinal) => Earnings,
            var q when q.Contains("function=INCOME_STATEMENT", StringComparison.Ordinal) => Income,
            _ => Shares,
        }));
        var provider = new AlphaVantageFundamentalsProvider(handler.CreateClient()) { Pause = TimeSpan.Zero };

        var data = await provider.GetAsync("ABC", "KLUCZ1234TEST", withAnalystTarget: false);

        Assert.Equal(provider.Requests(withAnalystTarget: false), handler.Requests.Count);
        Assert.All(handler.Requests, r => Assert.Contains("symbol=ABC&apikey=KLUCZ1234TEST", r.Query, StringComparison.Ordinal));
        Assert.Equal(4, data.Quarters.Count);

        // Liczba akcji niedostępna (np. klucz demo) - wyniki i prognozy zostają, bez danych do P/S.
        var noShares = new FakeHttpMessageHandler(request => FakeHttpMessageHandler.Json(request.RequestUri!.Query switch
        {
            var q when q.Contains("function=EARNINGS_ESTIMATES", StringComparison.Ordinal) => Estimates,
            var q when q.Contains("function=EARNINGS", StringComparison.Ordinal) => Earnings,
            var q when q.Contains("function=INCOME_STATEMENT", StringComparison.Ordinal) => Income,
            _ => """{"Information":"The demo API key is for demo purposes only."}""",
        }));
        var partial = await new AlphaVantageFundamentalsProvider(noShares.CreateClient()) { Pause = TimeSpan.Zero }.GetAsync("ABC", "KLUCZ1234TEST", withAnalystTarget: false);
        Assert.Empty(partial.Shares);
        Assert.Equal(4, partial.Quarters.Count);

        var refusing = new FakeHttpMessageHandler(_ => FakeHttpMessageHandler.Json("""{"Information":"Our standard API rate limit is 25 requests per day."}"""));
        var ex = await Assert.ThrowsAsync<FundamentalsProviderException>(() =>
            new AlphaVantageFundamentalsProvider(refusing.CreateClient()) { Pause = TimeSpan.Zero }.GetAsync("ABC", "KLUCZ1234TEST", withAnalystTarget: false));
        Assert.Single(refusing.Requests); // po odmowie bez kolejnych zapytań
        Assert.DoesNotContain("KLUCZ1234TEST", ex.Message, StringComparison.Ordinal);
    }
}
