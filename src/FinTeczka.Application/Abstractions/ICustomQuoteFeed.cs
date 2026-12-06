using FinTeczka.Domain.Market;

namespace FinTeczka.Application.Abstractions;

/// <summary>Kurs jednego waloru z pliku własnego źródła notowań (Opis.txt pkt 86).</summary>
/// <param name="Price">Ostatni kurs, a gdy w danym dniu nie było transakcji - kurs odniesienia (poprzednie zamknięcie).</param>
/// <param name="TimeUtc">Czas ostatniej transakcji albo aktualizacji kursu; null - plik go nie podaje.</param>
public sealed record CustomQuoteRow(string? Ticker, string? Isin, string Currency, decimal Price, decimal? PreviousClose, decimal? Open, decimal? High,
    decimal? Low, long? Volume, DateTime? TimeUtc, string? Name);

/// <summary>
/// Odczytany plik własnego źródła: rozpoznany format, kolumny (pole → nagłówek z pliku), wszystkie nagłówki (do ręcznego wskazania kolumn)
/// i wiersze z kursem; <paramref name="Problems"/> - czego nie udało się rozpoznać.
/// </summary>
public sealed record CustomQuoteTable(string Format, IReadOnlyDictionary<CustomQuoteField, string> Columns, IReadOnlyList<string> Headers,
    IReadOnlyList<CustomQuoteRow> Rows, IReadOnlyList<string> Problems);

/// <summary>Pola wiersza rozpoznawane w pliku własnego źródła.</summary>
public enum CustomQuoteField
{
    Ticker,
    Isin,
    Price,
    PreviousClose,
    Open,
    High,
    Low,
    Volume,
    Time,
    Currency,
    Name,
}

public enum CustomFeedStatus
{
    /// <summary>Plik pobrany i odczytany - są wiersze z kursem.</summary>
    Ok,
    /// <summary>Serwer odpowiedział, że plik się nie zmienił od poprzedniego pobrania (zapytanie warunkowe).</summary>
    NotModified,
    Failed,
}

/// <summary>Wynik pobrania: przy błędzie odczytany plik (gdy był) do podglądu kolumn i czas z nagłówka Retry-After.</summary>
public sealed record CustomFeedResponse(CustomFeedStatus Status, CustomQuoteTable? Table, string? ETag, string? LastModified, TimeSpan? RetryAfter, string? Error);

/// <summary>Świeca z ciągu dnia (czas początku świecy w UTC).</summary>
public sealed record CustomCandle(DateTime TimeUtc, decimal? Open, decimal? High, decimal? Low, decimal Close, decimal? Volume);

/// <summary>Świece waloru z adresu wykresu z dnia (od najstarszej); <paramref name="Error"/> - błąd pobrania albo odczytu (wtedy bez świec).</summary>
public sealed record CustomIntradayResponse(IReadOnlyList<CustomCandle> Candles, string? Error);

/// <summary>Pobrana strona HTML (do jednorazowego wykrywania adresów plików z kursami przez administratora).</summary>
public sealed record CustomPageResponse(bool Ok, string? Content, string? FinalUrl, string? Error);

/// <summary>Pobieranie i odczyt pliku własnego źródła notowań (jedno zapytanie HTTP na wywołanie; harmonogram pilnuje wołający).</summary>
public interface ICustomQuoteFeed
{
    /// <param name="etag">Znacznik z poprzedniego pobrania - zapytanie warunkowe (If-None-Match); null - pobranie bez warunku.</param>
    /// <param name="lastModified">Data z poprzedniego pobrania (If-Modified-Since); null - bez warunku.</param>
    Task<CustomFeedResponse> FetchAsync(CustomQuoteSource source, string? etag, string? lastModified, CancellationToken ct = default);

    /// <summary>
    /// Plik z kursami na dzień <paramref name="day"/> z adresu z datą (<see cref="CustomQuoteSource.HistoryUrl"/>); czas bez daty w pliku liczy się
    /// jako czas tego dnia. Bez zapytania warunkowego - każdy dzień pobiera się raz.
    /// </summary>
    Task<CustomFeedResponse> FetchDayAsync(CustomQuoteSource source, DateOnly day, CancellationToken ct = default);

    /// <summary>
    /// Świece waloru <paramref name="symbol"/> z adresu wykresu z dnia (<see cref="CustomQuoteSource.IntradayUrl"/>): „1D” - świece 5-minutowe
    /// z ostatnich dni (do wybrania ostatniej sesji), „1T” - 30-minutowe z ostatnich dwóch tygodni (do wybrania 5 sesji).
    /// </summary>
    Task<CustomIntradayResponse> FetchIntradayAsync(CustomQuoteSource source, string symbol, IntradaySpan span, CancellationToken ct = default);

    /// <summary>Pobiera stronę tekstową/HTML z podanego adresu - do jednorazowego wykrywania źródeł na żądanie administratora.</summary>
    Task<CustomPageResponse> FetchPageAsync(string url, CancellationToken ct = default);
}
