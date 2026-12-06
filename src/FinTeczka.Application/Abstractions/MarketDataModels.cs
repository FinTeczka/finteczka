namespace FinTeczka.Application.Abstractions;

// Struktury wyników źródła danych rynkowych (IMarketDataSource): kursy, świece, wykres z dnia i podziały akcji - niezależne od dostawcy.
// Zamiana na typy domeny i z powrotem: Application/DataService/MarketDataMapping.

/// <summary>Faza notowań poza sesją regularną.</summary>
public enum MarketSession
{
    /// <summary>Przed sesją (w USA 4:00-9:30 czasu nowojorskiego).</summary>
    PreMarket,
    /// <summary>Po sesji (w USA 16:00-20:00 czasu nowojorskiego).</summary>
    AfterHours,
}

/// <summary>Zakres wykresu z dnia.</summary>
public enum IntradaySpan
{
    /// <summary>„1D”: bieżąca (ostatnia) sesja co 5 minut, z fazami przed i po sesji.</summary>
    Day,
    /// <summary>„1T”: 5 ostatnich sesji co 30 minut, sama sesja regularna.</summary>
    Week,
}

/// <summary>Notowanie poza sesją regularną: faza, cena w walucie waloru, chwila transakcji.</summary>
public sealed record ExtendedQuoteDto(MarketSession Session, decimal Price, DateTimeOffset Time);

/// <summary>Bieżący kurs waloru (w jego walucie) z danymi sesji; <see cref="MarketTime"/> null - źródło nie podało chwili notowania.</summary>
public sealed record QuoteDto(decimal Price, decimal? PreviousClose = null, decimal? DayHigh = null, decimal? DayLow = null, long? Volume = null,
    DateTimeOffset? MarketTime = null, ExtendedQuoteDto? Extended = null);

/// <summary>Dzienna świeca; otwarcie, maksimum, minimum i wolumen null - źródło podało samo zamknięcie.</summary>
public sealed record BarDto(DateOnly Date, decimal Close, decimal? Open = null, decimal? High = null, decimal? Low = null, long? Volume = null);

/// <summary>Punkt wykresu z dnia: zamknięcie świecy i (gdy znane) otwarcie, maksimum, minimum; faza null - sesja regularna.</summary>
public sealed record IntradayPointDto(DateTimeOffset Time, decimal Price, MarketSession? Session = null, decimal? Open = null, decimal? High = null,
    decimal? Low = null);

/// <summary>
/// Wykres z dnia: punkty, zamknięcie przed pierwszą sesją zakresu, waluta notowania i dzień pierwszej sesji w strefie giełdy.
/// </summary>
public sealed record IntradayResponse(IReadOnlyList<IntradayPointDto> Points, decimal? PreviousClose, string? Currency, DateOnly? FirstSessionDate);

/// <summary>Podział akcji: dzień i mnożnik liczby akcji (2 - jedna akcja staje się dwiema).</summary>
public sealed record SplitDto(DateOnly Date, decimal Ratio);
