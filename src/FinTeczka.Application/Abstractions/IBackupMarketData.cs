using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.Valuation;

namespace FinTeczka.Application.Abstractions;

/// <summary>
/// Zapasowe źródło danych rynkowych zaraz po dostawcy podstawowym (Eulerpool, kluczem administratora): pytane tylko o to, czego dostawca
/// podstawowy nie dał - notowania walorów, których nie zwrócił, historię po jego błędzie, wydarzenia spółki, sektor, podziały i średnią cenę
/// docelową analityków, gdy dostawca prognoz jej nie daje. Akcje szuka
/// po ISIN; ETF tylko wtedy, gdy główne notowanie u źródła to symbol notowań waloru (inne giełdy mają inną walutę); kryptowaluty po symbolu
/// (np. BTC-EUR). Bez klucza (tryb
/// Synthetic, testy) niczego nie zwraca. Błędy sieci i odmowy idą wyjątkiem - wołający zapisuje je w dzienniku źródeł danych.
/// </summary>
public interface IBackupMarketData
{
    string Name { get; }

    /// <summary>
    /// Liczba faktycznych odpowiedzi sieciowych odebranych przez źródło w tej instancji (bez trafień w lokalnej pamięci podręcznej).
    /// Pozwala odróżnić prawdziwe połączenie od odczytu z cache przy zapisie stanu źródła w monitorze.
    /// </summary>
    long NetworkCalls { get; }

    /// <summary>Czy źródło jest włączone (administrator podał klucz) - bez tego nie ma czego pytać ani śledzić.</summary>
    Task<bool> IsEnabledAsync(CancellationToken ct = default);

    /// <summary>
    /// Próbne zapytanie sprawdzające klucz (przycisk w Ustawieniach, po zapisaniu klucza): odrzucony klucz - <see cref="ApiKeyRejectedException"/>,
    /// brak połączenia - <see cref="HttpRequestException"/>, źródło wyłączone - <see cref="InvalidOperationException"/>.
    /// </summary>
    Task CheckAsync(CancellationToken ct = default);

    /// <summary>
    /// Bieżące notowania walorów (klucz - identyfikator waloru) w walucie waloru; walory, których źródło nie zna albo nie potrafi dopasować
    /// do giełdy i waluty waloru, są pominięte. Walor pytany niedawno jest pomijany (darmowy klucz ma miesięczny limit zapytań).
    /// <paramref name="references"/> - kursy odniesienia walorów do rozstrzygania jednostki (pensy albo funty); bez wpisu - ostatni kurs waloru.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, QuoteResult>> GetQuotesAsync(IReadOnlyList<Instrument> instruments, IReadOnlyDictionary<Guid, decimal>? references = null,
        CancellationToken ct = default);

    /// <summary>Dzienne zamknięcia waloru (bez otwarcia, maksimum i minimum); pusto - źródło nie zna waloru albo jego notowania.</summary>
    Task<IReadOnlyList<PriceBar>> GetHistoryAsync(Instrument instrument, DateOnly from, DateOnly to, CancellationToken ct = default);

    /// <summary>Najbliższe wyniki z prognozami i (gdy <paramref name="needDividends"/>) dywidendy akcji; null - źródło nie zna spółki.</summary>
    Task<CorporateEvents?> GetEventsAsync(Instrument instrument, bool needDividends = true, CancellationToken ct = default);

    /// <summary>Sektor i branża spółki; null - brak profilu.</summary>
    Task<InstrumentProfile?> GetProfileAsync(Instrument instrument, CancellationToken ct = default);

    /// <summary>Podziały akcji od podanej daty; null - źródło nie zna spółki.</summary>
    Task<IReadOnlyList<StockSplit>?> GetSplitsAsync(Instrument instrument, DateOnly from, CancellationToken ct = default);

    /// <summary>Średnia cena docelowa analityków (konsensus na 12 miesięcy) z dniem, na który ją podano; null - brak.</summary>
    Task<AnalystTargetConsensus?> GetAnalystTargetAsync(Instrument instrument, CancellationToken ct = default);

    /// <summary>
    /// Dane spółki do ceny docelowej: wyniki kwartalne (zysk i przychód), liczba akcji, konsensus prognoz i waluta sprawozdań - dla akcji, których
    /// nie obsługuje dostawca prognoz (np. z GPW); null - źródło nie zna spółki.
    /// </summary>
    Task<CompanyFundamentals?> GetFundamentalsAsync(Instrument instrument, CancellationToken ct = default);
}

/// <summary>Średnia cena docelowa analityków w walucie notowania i dzień, na który źródło ją podało.</summary>
public sealed record AnalystTargetConsensus(
    decimal Price,
    DateOnly? AsOf,
    decimal? Low = null,
    decimal? High = null,
    IReadOnlyList<AnalystTargetHistoryPoint>? History = null);
