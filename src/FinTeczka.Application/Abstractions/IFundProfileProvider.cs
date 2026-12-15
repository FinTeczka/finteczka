using FinTeczka.Domain.Market;

namespace FinTeczka.Application.Abstractions;

/// <summary>
/// Fundusz, o którego skład pyta program: ISIN (po nim szukają emitenci), symbol notowań (źródło notowań), nazwa (wskazuje emitenta)
/// oraz <paramref name="IncludeMetadata"/> - czy dodatkowo dopytać Eulerpool o parametry ETF-u (TER, AUM, indeks) na ręczne żądanie.
/// </summary>
public sealed record FundQuery(string? Isin, string? QuoteSymbol, string Name, bool IncludeMetadata = false);

/// <summary>
/// Źródło składu funduszy i ETF-ów „na wskroś” (kraje, sektory, pozycje): publiczne dane emitentów, a gdy emitent funduszu nie jest
/// obsługiwany - sektory i największe pozycje ze źródła notowań.
/// </summary>
public interface IFundProfileProvider
{
    /// <summary>Skład funduszu; null - żadne źródło go nie zna. Błędy sieci idą wyjątkiem <see cref="HttpRequestException"/>.</summary>
    Task<FundProfile?> GetAsync(FundQuery fund, CancellationToken ct = default);
}
