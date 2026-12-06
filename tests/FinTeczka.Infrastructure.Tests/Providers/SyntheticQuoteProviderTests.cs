using FinTeczka.Infrastructure.MarketData;
using Microsoft.Extensions.Time.Testing;

namespace FinTeczka.Infrastructure.Tests.Providers;

public class SyntheticQuoteProviderTests
{
    private static readonly DateTimeOffset Now = new(2025, 10, 15, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Quotes_are_deterministic_for_the_same_symbol_and_day()
    {
        var a = new SyntheticQuoteProvider(new FakeTimeProvider(Now));
        var b = new SyntheticQuoteProvider(new FakeTimeProvider(Now));

        var first = await a.GetQuotesAsync(["PKN.WA", "AAPL", "VWCE.DE", "^GSPC", "USDPLN=X"]);
        var second = await b.GetQuotesAsync(["PKN.WA", "AAPL", "VWCE.DE", "^GSPC", "USDPLN=X"]);

        Assert.Equal(first.Select(q => (q.Symbol, q.Price, q.PreviousClose)), second.Select(q => (q.Symbol, q.Price, q.PreviousClose)));
        Assert.All(first, q => Assert.True(q.Price > 0));
        Assert.Equal(["PLN", "USD", "EUR", "USD", "PLN"], first.Select(q => q.Currency));
        Assert.Equal(["EQUITY", "EQUITY", "EQUITY", "INDEX", "CURRENCY"], first.Select(q => q.InstrumentType));
        Assert.Equal("WSE", first[0].Exchange);
        Assert.Equal(Now.UtcDateTime, first[0].MarketTimeUtc);

        var pkn = first[0];
        Assert.Equal(SyntheticQuoteProvider.PriceAt("PKN.WA", new DateOnly(2025, 10, 15)), pkn.Price);
        Assert.Equal(SyntheticQuoteProvider.PriceAt("PKN.WA", new DateOnly(2025, 10, 14)), pkn.PreviousClose);
    }

    [Fact]
    public async Task History_skips_weekends_and_matches_quotes()
    {
        var provider = new SyntheticQuoteProvider(new FakeTimeProvider(Now));

        var bars = await provider.GetHistoryAsync("AAPL", new DateOnly(2025, 10, 10), new DateOnly(2025, 10, 15));
        var again = await provider.GetHistoryAsync("AAPL", new DateOnly(2025, 10, 10), new DateOnly(2025, 10, 15));

        Assert.Equal([new DateOnly(2025, 10, 10), new DateOnly(2025, 10, 13), new DateOnly(2025, 10, 14), new DateOnly(2025, 10, 15)],
            bars.Select(b => b.Date));
        Assert.Equal(bars.Select(b => b.Close), again.Select(b => b.Close));
        Assert.Equal((await provider.GetQuotesAsync(["AAPL"]))[0].Price, bars[^1].Close);
        Assert.NotEqual(SyntheticQuoteProvider.PriceAt("AAPL", new DateOnly(2025, 10, 15)), SyntheticQuoteProvider.PriceAt("MSFT", new DateOnly(2025, 10, 15)));
    }

    [Fact]
    public async Task Search_echoes_query()
    {
        var provider = new SyntheticQuoteProvider(new FakeTimeProvider(Now));
        var result = Assert.Single(await provider.SearchAsync("cdr.wa"));
        Assert.Equal("CDR.WA", result.Symbol);
    }
}
