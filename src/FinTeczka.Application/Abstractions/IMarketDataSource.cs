using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;

namespace FinTeczka.Application.Abstractions;

/// <summary>
/// Źródło danych rynkowych dla serwisów aplikacji - jedno miejsce wymiany źródeł. Mówi, co i skąd pobrać; serwisy decydują, dla których walorów
/// pytać, i zapisują wynik. W procesie: <c>LocalMarketDataSource</c> (Yahoo, Eulerpool, własne źródła administratora, arkusz zapasowy).
/// Wyniki to struktury niezależne od dostawcy (<see cref="QuoteDto"/>, <c>MarketDataModels.cs</c>), pochodzenie danych idzie obok.
/// </summary>
public interface IMarketDataSource
{
    /// <summary>Bieżące kursy walorów (identyfikator waloru aplikacji → kurs); walor bez kursu w żadnym źródle - brak wpisu.</summary>
    Task<QuoteBatch> GetQuotesAsync(IReadOnlyList<Instrument> instruments, CancellationToken ct = default);

    /// <summary>Historia dzienna jednego waloru od <paramref name="from"/> do dziś - na żądanie (wykres, analiza).</summary>
    Task<HistoryFetchResult> GetHistoryAsync(Instrument instrument, DateOnly from, CancellationToken ct = default);

    /// <summary>
    /// Historia wielu walorów w jednym przebiegu (zadania w tle) - wyniki po kolei, w miarę pobierania, żeby serwis zapisywał każdy od razu.
    /// Źródło pilnuje przerw między zapytaniami, po awarii dostawcy przechodzi na zapas, przerywa przebieg, gdy nic nie odpowiada,
    /// a na końcu zapisuje stan źródeł w dzienniku.
    /// </summary>
    IAsyncEnumerable<HistoryFetchResult> GetHistoriesAsync(IReadOnlyList<HistoryRequest> requests, CancellationToken ct = default);

    /// <summary>
    /// Przegląd dni bez notowań („zapychaczy” - płaska sesja bez obrotu powtarzająca poprzednie zamknięcie) w zapisanej historii walorów:
    /// poprawione świece do zapisu, po kolei. Walor najwyżej raz na kilka dni.
    /// </summary>
    IAsyncEnumerable<HistoryFetchResult> RepairFillersAsync(IReadOnlyList<Instrument> instruments, CancellationToken ct = default);

    /// <summary>Notowania poza sesją regularną (pre-market / after-hours) - walor bez takiego notowania: brak wpisu.</summary>
    Task<IReadOnlyDictionary<Guid, ExtendedQuoteDto>> GetExtendedQuotesAsync(IReadOnlyList<Instrument> instruments, CancellationToken ct = default);

    /// <summary>Sektory spółek w nazwach źródła (przed tłumaczeniem) - walor bez znanego sektora: brak wpisu. Ten sam walor najwyżej raz na dobę.</summary>
    Task<IReadOnlyDictionary<Guid, string>> GetSectorsAsync(IReadOnlyList<Instrument> instruments, CancellationToken ct = default);

    /// <summary>Wykres z dnia („1D”, „1T”); null - źródło go nie ma albo chwilowo nie odpowiada.</summary>
    Task<SourcedIntraday?> GetIntradayAsync(Instrument instrument, IntradaySpan span, CancellationToken ct = default);

    /// <summary>Podziały akcji od <paramref name="from"/>; null - żadne źródło nie odpowiedziało (podziały nieznane, a nie „bez podziałów”).</summary>
    Task<IReadOnlyList<SplitDto>?> GetSplitsAsync(Instrument instrument, DateOnly from, CancellationToken ct = default);

    /// <summary>
    /// Wyszukiwanie walorów u źródła - do dodania do katalogu i potwierdzenia ISIN-u. Wyniki w kształcie dostawcy (symbol notowań, giełda, rodzaj).
    /// Błąd źródła przechodzi do wołającego.
    /// </summary>
    Task<IReadOnlyList<SymbolSearchResult>> SearchAsync(string query, CancellationToken ct = default);

    /// <summary>Notowanie i dane waloru o tym symbolu notowań (nazwa, waluta, giełda, rodzaj) - do założenia waloru; null - źródło go nie zna.</summary>
    Task<QuoteResult?> LookupAsync(string quoteSymbol, CancellationToken ct = default);

    // --- Dane spółek i funduszy - typy domeny. ---

    /// <summary>
    /// Wydarzenia spółek (wyniki z prognozami, dywidendy) w jednym przebiegu: walor bez danych albo niezapytany (limit zapytań, awaria wszystkich
    /// źródeł - reszta w kolejnym przebiegu) - brak wpisu. Źródło zapisuje swój stan w dzienniku źródeł.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, CorporateEvents>> GetCorporateEventsAsync(IReadOnlyList<Instrument> instruments, CancellationToken ct = default);

    /// <summary>Wydarzenia jednego waloru na żądanie (karta waloru); null - żadne źródło ich nie dało, błędy nie przerywają strony.</summary>
    Task<CorporateEvents?> GetCorporateEventsAsync(Instrument instrument, CancellationToken ct = default);

    /// <summary>Skład funduszu (kraje, sektory, pozycje); null - źródła go nie znają. Błąd źródła przechodzi do wołającego.</summary>
    Task<FundProfile?> GetFundProfileAsync(FundQuery fund, CancellationToken ct = default);

    /// <summary>Podpowiedź składu funduszu w klasach aktywów (do sprawdzenia przez użytkownika); null - źródło go nie zna. Błąd przechodzi.</summary>
    Task<IReadOnlyDictionary<string, decimal>?> GetFundCompositionAsync(Instrument instrument, CancellationToken ct = default);

    /// <summary>Logo waloru z pierwszego źródła, które je ma (ostatnie - awatar z inicjałami); null - żadne. Błąd źródła - kolejne źródło.</summary>
    Task<LogoResult?> FindLogoAsync(Instrument instrument, CancellationToken ct = default);

    /// <summary>Emitenci spółek notowanych na giełdzie pod podanymi symbolami (klucz - symbol). Błąd przechodzi.</summary>
    Task<IReadOnlyDictionary<string, IReadOnlyList<IssuerInfo>>> FindIssuersByTickersAsync(string exchange, IReadOnlyCollection<string> tickers,
        CancellationToken ct = default);

    /// <summary>Emitenci o podobnej nazwie, z ISIN-ami w rejestrze. Błąd przechodzi.</summary>
    Task<IReadOnlyList<IssuerInfo>> FindIssuersByNameAsync(string name, CancellationToken ct = default);

    /// <summary>Czy źródło podaje analizy spółek i puls rynku (klucz administratora) - bez tego serwis nie pyta.</summary>
    Task<bool> HasInsightsAsync(CancellationToken ct = default);

    /// <summary>
    /// Pakiet danych analitycznych spółki po ISIN (ocena jakości, wskaźniki, sprawozdania, rekomendacje, insiderzy). Błąd części zapytań
    /// idzie w wyniku obok tego, co się pobrało; odrzucony klucz i wyczerpany limit przechodzą jako wyjątki. Źródło zapisuje swój stan
    /// w dzienniku źródeł.
    /// </summary>
    Task<SourceFetch<CompanyInsights>> GetCompanyInsightsAsync(string isin, string? quoteSymbol, CancellationToken ct = default);

    /// <summary>Puls rynku (wskaźnik nastrojów, kalendarz makro) - na tych samych zasadach co pakiet spółki.</summary>
    Task<SourceFetch<MarketPulse>> GetMarketPulseAsync(DateOnly today, CancellationToken ct = default);
}

/// <summary>Historia waloru do pobrania od <paramref name="From"/> do dziś.</summary>
public sealed record HistoryRequest(Instrument Instrument, DateOnly From);

/// <summary>
/// Pobrana historia waloru. <see cref="Bars"/> - ciągłe świece od <see cref="From"/> (bez zapychaczy), <see cref="PrimaryCount"/> &gt; 0: historia od
/// <see cref="From"/> jest pobrana; <see cref="BackupCloses"/> - same zamknięcia z zapasu za dni po pobranej historii (historii nie uzupełniają -
/// pełne świece dojdą później).
/// </summary>
/// <param name="PrimaryCount">Ile świec dał dostawca podstawowy (przed usunięciem zapychaczy) - licznik pobranych notowań.</param>
public sealed record HistoryFetchResult(Instrument Instrument, DateOnly From, IReadOnlyList<BarDto> Bars, int PrimaryCount, IReadOnlyList<BarDto> BackupCloses)
{
    /// <summary>Pochodzenie świec <see cref="Bars"/>; zamknięcia z zapasu - zawsze z wbudowanych źródeł.</summary>
    public DataOrigin DataOrigin { get; init; }

    public static HistoryFetchResult Empty(Instrument instrument, DateOnly from) => new(instrument, from, [], 0, []);
}

/// <summary>
/// Kurs z pochodzeniem do pokazania przy walorze: <paramref name="Origin"/> null - źródło podstawowe, inaczej nazwa źródła zapasowego;
/// <see cref="DataOrigin"/> - skąd kurs trafia do bazy.
/// </summary>
/// <summary>
/// Wykres z dnia z pochodzeniem: <paramref name="Origin"/> - nazwa źródła spoza dostawcy podstawowego (własne źródło administratora; null - dostawca
/// podstawowy), <paramref name="RefreshMinutes"/> - co ile minut wykres może się zmienić (własne źródło pamięta go dłużej, żeby oszczędzać serwer).
/// </summary>
public sealed record SourcedIntraday(IntradayResponse Response, string? Origin = null, int RefreshMinutes = 1);

public sealed record SourcedQuote(QuoteDto Quote, string? Origin)
{
    public DataOrigin DataOrigin { get; init; }
}

/// <summary>Kursy paczki walorów, opisy błędów źródeł (po ręcznym odświeżeniu) i liczba kursów z arkusza zapasowego.</summary>
public sealed record QuoteBatch(IReadOnlyDictionary<Guid, SourcedQuote> Quotes, IReadOnlyList<string> Errors, int FromBackupSheet);
