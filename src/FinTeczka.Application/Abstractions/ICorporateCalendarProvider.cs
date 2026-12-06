using FinTeczka.Domain.Market;

namespace FinTeczka.Application.Abstractions;

/// <summary>Źródło wydarzeń spółek: terminy wyników z prognozami i dywidendy (implementacja: Yahoo Finance).</summary>
public interface ICorporateCalendarProvider
{
    /// <summary>Nazwa źródła w dzienniku źródeł danych; null - atrapa bez sieci (tryb Synthetic, testy), której stanu się nie śledzi.</summary>
    string? Name => null;

    /// <summary>Wydarzenia waloru o symbolu notowań <paramref name="quoteSymbol"/>; null - źródło nie zna waloru albo chwilowo nie odpowiada.</summary>
    Task<CorporateEvents?> GetAsync(string quoteSymbol, CancellationToken ct = default);

    /// <summary>
    /// Skład funduszu albo ETF-u według źródła: klasa składnika (nazwy rodzajów walorów i „Cash”) → procent, razem 100; null - źródło
    /// nie podaje składu.
    /// </summary>
    Task<IReadOnlyDictionary<string, decimal>?> GetFundCompositionAsync(string quoteSymbol, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyDictionary<string, decimal>?>(null);

    /// <summary>
    /// Skład funduszu albo ETF-u według źródła notowań: sektory, klasy aktywów i największe pozycje (bez krajów) - zapas, gdy emitent
    /// nie udostępnia pełnej listy pozycji; null - źródło nie podaje składu.
    /// </summary>
    Task<FundProfile?> GetFundBreakdownAsync(string quoteSymbol, CancellationToken ct = default) => Task.FromResult<FundProfile?>(null);
}
