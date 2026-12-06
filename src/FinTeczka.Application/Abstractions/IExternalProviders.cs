using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Bonds;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.Valuation;

namespace FinTeczka.Application.Abstractions;

public sealed record QuoteResult(
    string Symbol,
    decimal Price,
    decimal? PreviousClose,
    decimal? DayHigh,
    decimal? DayLow,
    long? Volume,
    string? Currency,
    DateTime? MarketTimeUtc,
    string? Name,
    string? Exchange,
    string? InstrumentType);

public sealed record PriceBar(DateOnly Date, decimal Close, decimal? Open = null, decimal? High = null, decimal? Low = null, long? Volume = null);

/// <summary>Odczyt źródła zapasowego: znalezione ceny i opis braków (np. "#N/A" w arkuszu, inna waluta).</summary>
/// <summary>Ikona brokera (favicona jego strony) przy nazwach kont.</summary>
public interface IBrokerIconSource
{
    Task<LogoResult?> GetAsync(BrokerKind broker, CancellationToken ct = default);

    /// <summary>Ikona strony o tej domenie (favicona) - instytucje z listy użytkownika; domena spoza <see cref="Domain.Accounts.InstitutionNames.IsDomain"/> - null.</summary>
    Task<LogoResult?> GetByDomainAsync(string domain, CancellationToken ct = default);
}

public sealed record BackupQuoteReadout(IReadOnlyList<QuoteResult> Quotes, IReadOnlyList<string> Problems);

/// <summary>
/// Zapasowe źródło bieżących cen, używane gdy podstawowy dostawca nie zwrócił notowania - np. opublikowany arkusz Google
/// z formułami GOOGLEFINANCE. Daje tylko cenę bieżącą (bez historii); historię uzupełni dostawca podstawowy, gdy wróci.
/// </summary>
public interface IBackupQuoteSource
{
    string Name { get; }

    /// <summary>Ceny dla instrumentów (wynik po symbolu notowań instrumentu); instrumenty bez ceny są w <see cref="BackupQuoteReadout.Problems"/>.</summary>
    Task<BackupQuoteReadout> ReadAsync(string url, IReadOnlyCollection<Instrument> instruments, CancellationToken ct = default);

    /// <summary>Zawartość do wklejenia w arkusz (TSV z formułami); <paramref name="argumentSeparator"/> ';' dla arkusza po polsku, ',' po angielsku.</summary>
    string BuildTemplate(IReadOnlyCollection<Instrument> instruments, char argumentSeparator);

    /// <summary>Symbole, które lista do arkusza użyje automatycznie (bez formuły zapasowej); null, gdy brak odpowiednika.</summary>
    string? AutomaticMapping(Instrument instrument);
}

public sealed record SymbolSearchResult(string Symbol, string Name, string? Exchange, string? Type, string? ExchangeDisplay = null);

/// <summary>Dostawca notowań (domyślnie Yahoo Finance; w testach/offline - generator syntetyczny).</summary>
public interface IQuoteProvider
{
    string Name { get; }
    Task<IReadOnlyList<QuoteResult>> GetQuotesAsync(IReadOnlyCollection<string> symbols, CancellationToken ct = default);
    Task<IReadOnlyList<PriceBar>> GetHistoryAsync(string symbol, DateOnly from, DateOnly to, CancellationToken ct = default);
    Task<IReadOnlyList<SymbolSearchResult>> SearchAsync(string query, CancellationToken ct = default);

    /// <summary>Ostatnie notowanie poza sesją regularną (pre-market / after-hours); null - giełda ich nie ma albo w tej fazie nie było transakcji.</summary>
    Task<ExtendedQuote?> GetExtendedHoursQuoteAsync(string symbol, CancellationToken ct = default);

    /// <summary>
    /// Notowania z ciągu dnia (<see cref="IntradayRange"/>): bieżąca (ostatnia) sesja co 5 minut z fazami przed i po sesji albo 5 ostatnich
    /// sesji co 30 minut (sama sesja regularna); null - dostawca ich nie ma.
    /// </summary>
    Task<IntradaySeries?> GetIntradayAsync(string symbol, IntradayRange range, CancellationToken ct = default);

    /// <summary>Sektor i branża spółki u dostawcy; null - brak profilu (ETF, indeks, waluta, nieznany symbol).</summary>
    Task<InstrumentProfile?> GetProfileAsync(string symbol, CancellationToken ct = default);

    /// <summary>Podziały akcji od podanej daty (notowania w bazie są faktyczne, sprzed splitu - wyższe).</summary>
    Task<IReadOnlyList<StockSplit>> GetSplitsAsync(string symbol, DateOnly from, CancellationToken ct = default);
}

/// <summary>Powód odmowy dostawcy danych spółek.</summary>
public enum FundamentalsFailure
{
    /// <summary>Wyczerpany limit zapytań (dzienny albo na minutę).</summary>
    RateLimit,
    /// <summary>Klucz odrzucony.</summary>
    InvalidKey,
    /// <summary>Dostawca nie ma danych tej spółki.</summary>
    NoData,
}

public sealed class FundamentalsProviderException(FundamentalsFailure failure, string message) : Exception(message)
{
    public FundamentalsFailure Failure { get; } = failure;
}

/// <summary>Dane spółki do ceny docelowej (wyniki kwartalne, konsensus prognoz, liczba akcji) - np. Alpha Vantage.</summary>
public interface IFundamentalsProvider
{
    string Name { get; }

    /// <summary>Liczba zapytań do dostawcy na jedno pobranie spółki (do pilnowania dziennego limitu).</summary>
    int Requests(bool withAnalystTarget);

    /// <summary>Symbol u dostawcy dla symbolu notowań Yahoo; null - giełda bez darmowych danych (np. GPW).</summary>
    string? MapSymbol(string quoteSymbol);

    /// <summary>Dane spółki; <paramref name="withAnalystTarget"/> - także średnia cena docelowa analityków (dodatkowe zapytanie).</summary>
    Task<CompanyFundamentals> GetAsync(string symbol, string apiKey, bool withAnalystTarget, CancellationToken ct = default);
}

/// <summary>Profil spółki u dostawcy notowań (nazwy w klasyfikacji dostawcy, po angielsku).</summary>
public sealed record InstrumentProfile(string? Sector, string? Industry);

/// <summary>
/// Świeca 5-minutowa z dnia: <see cref="Price"/> - zamknięcie, otwarcie, maksimum i minimum (null - dostawca ich nie podał);
/// <see cref="Session"/> null - sesja regularna.
/// </summary>
public sealed record IntradayPoint(DateTime TimeUtc, decimal Price, ExtendedSession? Session = null, decimal? Open = null, decimal? High = null, decimal? Low = null);

/// <summary>Zakres notowań z ciągu dnia - wykresy „1D” i „1T”.</summary>
public enum IntradayRange
{
    /// <summary>Bieżąca (ostatnia) sesja co 5 minut, z fazami przed i po sesji (USA).</summary>
    Day = 0,
    /// <summary>5 ostatnich sesji co 30 minut, sama sesja regularna.</summary>
    Week = 1,
}

/// <summary>
/// Notowania z ciągu dnia - wykresy „1D” i „1T”: świece, zamknięcie przed pierwszą sesją zakresu (poprzednie zamknięcie albo sprzed
/// tygodnia), waluta notowania i dzień pierwszej sesji w strefie giełdy (null - nieznany).
/// </summary>
public sealed record IntradaySeries(IReadOnlyList<IntradayPoint> Points, decimal? PreviousClose, string? Currency, DateOnly? FirstSessionDate = null)
{
    /// <summary>Źródło wykresu spoza dostawcy podstawowego (podpis pod wykresem); null - dostawca podstawowy (Yahoo).</summary>
    public string? Source { get; init; }
    /// <summary>Co ile minut wykres może się zmienić.</summary>
    public int RefreshMinutes { get; init; } = 1;
}

/// <summary>Notowanie poza sesją regularną: faza, cena w walucie instrumentu i chwila transakcji.</summary>
public sealed record ExtendedQuote(string Symbol, ExtendedSession Session, decimal Price, DateTime TimeUtc);

/// <summary>Kursy średnie NBP (tabela A).</summary>
public interface IExchangeRateProvider
{
    Task<IReadOnlyList<FxRate>> GetRatesAsync(string currency, DateOnly from, DateOnly to, CancellationToken ct = default);
    Task<IReadOnlyList<FxRate>> GetCurrentTableAsync(CancellationToken ct = default);
}

public sealed record CpiDataResult(IReadOnlyList<InflationRate> Rates, string Source);

/// <summary>Wskaźniki CPI GUS (miesięczne, r/r).</summary>
public interface IInflationProvider
{
    Task<CpiDataResult> GetCpiAsync(CancellationToken ct = default);
}

public sealed record LogoResult(byte[] Data, string ContentType, string Source)
{
    /// <summary>Pochodzenie logotypu.</summary>
    public DataOrigin DataOrigin { get; init; }
}

/// <summary>Źródło ikony tickera. Kolejne źródła są próbowane według <see cref="Order"/>.</summary>
public interface ILogoSource
{
    int Order { get; }
    string Name { get; }
    Task<LogoResult?> TryFetchAsync(Instrument instrument, CancellationToken ct = default);
}

/// <summary>Bieżąca oferta obligacji detalicznych (parametry serii w sprzedaży).</summary>
public interface IBondOfferProvider
{
    Task<IReadOnlyList<TreasuryBondSeries>> GetCurrentOfferAsync(CancellationToken ct = default);

    /// <summary>
    /// Parametry dowolnej (także archiwalnej) serii, np. "EDO1035". Oprocentowanie pierwszego okresu = 0, gdy źródło go nie podaje
    /// (starsze serie); null, gdy źródło nie zna serii albo nie podaje jej parametrów. Gdy źródło jest chwilowo niedostępne (błąd sieci,
    /// przekroczony czas, strona bez karty serii) - <see cref="BondOfferUnavailableException"/>: parametry warto pobrać ponownie później.
    /// </summary>
    Task<TreasuryBondSeries?> GetSeriesAsync(string series, CancellationToken ct = default) => Task.FromResult<TreasuryBondSeries?>(null);
}

/// <summary>Źródło parametrów serii obligacji chwilowo niedostępne - nie wiadomo, czy zna serię (inaczej niż przy braku serii).</summary>
public sealed class BondOfferUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

public interface IPasswordHasher
{
    string Hash(string password);
    bool Verify(string hash, string password, out bool needsRehash);
}

/// <summary>Bieżący czas w strefie Europe/Warsaw.</summary>
public interface IAppClock
{
    DateTime UtcNow { get; }
    DateTime LocalNow { get; }
    DateOnly Today { get; }

    /// <summary>Czas lokalny (Europe/Warsaw) wybrany przez użytkownika jako UTC - z uwzględnieniem czasu letniego w tym dniu.</summary>
    DateTime ToUtc(DateTime local);

    DateTime ToLocal(DateTime utc);
}

/// <summary>Spółka z rejestru spółek: numery ISIN jej papierów i kraje (kody ISO 3166 alfa-2) - kraj siedziby bywa podany obok innych.</summary>
public sealed record IssuerInfo(string Name, IReadOnlyList<string> Isins, IReadOnlyList<string> Countries);

/// <summary>Rejestr spółek (Wikidata) do uzupełniania ISIN i kraju emitenta walorów.</summary>
public interface IIssuerRegistry
{
    /// <summary>
    /// Spółki notowane na giełdzie (kod giełdy z wyszukiwarki notowań, np. WSE, NMS, LSE) pod podanymi symbolami; klucz - symbol.
    /// Giełda bez odpowiednika w rejestrze - pusto.
    /// </summary>
    Task<IReadOnlyDictionary<string, IReadOnlyList<IssuerInfo>>> FindByTickersAsync(string exchange, IReadOnlyCollection<string> tickers,
        CancellationToken ct = default);

    /// <summary>Spółki o podobnej nazwie, które mają w rejestrze ISIN (kilka najlepszych trafień).</summary>
    Task<IReadOnlyList<IssuerInfo>> FindByNameAsync(string name, CancellationToken ct = default);
}
