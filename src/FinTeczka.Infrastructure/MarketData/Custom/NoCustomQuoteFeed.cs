using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Market;

namespace FinTeczka.Infrastructure.MarketData.Custom;

/// <summary>Własne źródła notowań w trybie bez sieci (<c>MarketData:Provider=Synthetic</c>) - żadnych zapytań, odpowiedź z wyjaśnieniem.</summary>
public sealed class NoCustomQuoteFeed : ICustomQuoteFeed
{
    public Task<CustomFeedResponse> FetchAsync(CustomQuoteSource source, string? etag, string? lastModified, CancellationToken ct = default) =>
        Offline();

    public Task<CustomFeedResponse> FetchDayAsync(CustomQuoteSource source, DateOnly day, CancellationToken ct = default) => Offline();

    public Task<CustomIntradayResponse> FetchIntradayAsync(CustomQuoteSource source, string symbol, IntradaySpan span, CancellationToken ct = default) =>
        Task.FromResult(new CustomIntradayResponse([], "tryb bez sieci (MarketData:Provider=Synthetic)"));

    public Task<CustomPageResponse> FetchPageAsync(string url, CancellationToken ct = default) =>
        Task.FromResult(new CustomPageResponse(false, null, null, "tryb bez sieci (MarketData:Provider=Synthetic)"));

    private static Task<CustomFeedResponse> Offline() =>
        Task.FromResult(new CustomFeedResponse(CustomFeedStatus.Failed, null, null, null, null, "tryb bez sieci (MarketData:Provider=Synthetic)"));
}
