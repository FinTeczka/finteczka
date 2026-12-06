using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.DataService;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Settings;
using FinTeczka.Domain.Valuation;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Application.Services;

public enum ValuationInputKind
{
    Eps,
    RevenuePerShare,
    PeMedian,
    PeHigh,
    PeLow,
    PsMedian,
    PsHigh,
}

/// <summary>Jedna z siedmiu liczb ceny docelowej: użyta wartość, wartość wyliczona z danych dostawcy i czy użytkownik ją nadpisał.</summary>
public sealed record ValuationInput(ValuationInputKind Kind, decimal? Value, decimal? AutoValue, bool Manual);

public enum ValuationDataStatus
{
    /// <summary>Dane spółki pobrane.</summary>
    Ready,
    /// <summary>Administrator nie podał klucza Alpha Vantage (spółka z USA bez klucza Eulerpool).</summary>
    NoKey,
    /// <summary>Walor bez źródła prognoz (np. ETF, akcja bez ISIN poza USA, brak klucza Eulerpool) - tylko założenia wpisane ręcznie.</summary>
    Unsupported,
    /// <summary>Danych jeszcze nie pobrano.</summary>
    NotFetched,
    /// <summary>Dostawca nie ma danych spółki.</summary>
    NoData,
}

/// <summary>Obecny mnożnik (kurs ÷ prognoza na 12 mies.) i odsetek sesji z okresu historii z mnożnikiem nie wyższym (0-1).</summary>
public sealed record CurrentMultiple(decimal Value, decimal? Rank);

/// <summary>Zapisane przewidywania cen docelowych analityków na 12 miesięcy - do pokazania na wykresie waloru.</summary>
public sealed record AnalystTargetOverlay(
    decimal? Low,
    decimal? Mean,
    decimal? High,
    int? Analysts,
    string? Source,
    IReadOnlyList<Domain.Market.AnalystTargetHistoryPoint>? History = null);

/// <param name="Company">Dane spółki (wyniki kwartalne, prognozy), z których wyliczono wycenę; null - jeszcze nie pobrane albo dla innego symbolu.</param>
public sealed record TargetPriceView(
    Instrument Instrument,
    decimal? Price,
    ValuationDataStatus DataStatus,
    string? Source,
    DateTime? FetchedAtUtc,
    string? FetchError,
    bool CanRefresh,
    bool RefreshDue,
    IReadOnlyList<ValuationInput> Inputs,
    TargetPriceResult Result,
    ValuationAnalysis? Analysis,
    MultipleMethod Method,
    int HistoryYears,
    IReadOnlyDictionary<int, ValuationAnalysis> Analyses,
    CurrentMultiple? CurrentPe,
    CurrentMultiple? CurrentPs,
    decimal? AnalystTarget,
    bool AnalystTargetUnavailable,
    bool AnalystTargetRequested,
    bool HasAssumption,
    int UsageToday,
    int DailyLimit,
    int RequestsPerCompany,
    bool SplitsUnknown = false,
    CompanyFundamentals? Company = null,
    string? Provider = null)
{
    public ValuationInput Input(ValuationInputKind kind) => Inputs.Single(i => i.Kind == kind);
}

/// <summary>
/// Cena docelowa na 12 miesięcy (jak arkusz „Cena docelowa”): prognozy i historyczne mnożniki z danych dostawcy - Alpha Vantage dla spółek
/// z USA (darmowy klucz: dzienny limit zapytań), a dla akcji z innych giełd (i spółek z USA bez klucza Alpha Vantage) Eulerpool po ISIN
/// (wyniki kwartalne, liczba akcji, konsensus) - kurs z notowań, a każdą z siedmiu liczb użytkownik może nadpisać własnym założeniem.
/// Dane spółki są wspólne i odświeżane najwyżej raz w miesiącu.
/// </summary>
public sealed class ValuationService(
    IValuationRepository repository,
    IInstrumentRepository instruments,
    InstrumentCatalog catalog,
    IPriceHistoryRepository prices,
    IFundamentalsProvider provider,
    IMarketDataSource source,
    IBackupMarketData backup,
    SettingsService settings,
    IUserRepository users,
    IAppClock clock,
    ILogger<ValuationService> logger)
{
    /// <summary>Darmowy klucz Alpha Vantage: 25 zapytań dziennie.</summary>
    public const int DailyLimit = 25;
    /// <summary>Prognozy zmieniają się wolno - jak w arkuszu, odświeżenie raz w miesiącu.</summary>
    public const int MaxAgeDays = 30;
    /// <summary>Po odpowiedzi „brak danych” kolejna próba po tygodniu.</summary>
    public const int NoDataRetryDays = 7;
    /// <summary>Klucz bez dostępu do średniej ceny docelowej analityków - ponowna próba po miesiącu (każda to zapytanie z limitu).</summary>
    public const int AnalystTargetRetryDays = 30;
    /// <summary>Po błędzie pobrania podziałów akcji kolejna próba (przy otwarciu karty) najwcześniej po tylu godzinach.</summary>
    public const int SplitsRetryHours = 6;
    /// <summary>Okresy historii mnożników do wyboru; pierwszy - domyślny.</summary>
    public static IReadOnlyList<int> HistoryYearOptions { get; } = [10, 5];

    private static readonly SemaphoreSlim FetchLock = new(1, 1);

    public Task<TargetPriceView> GetAsync(Guid userId, Guid instrumentId, CancellationToken ct = default) => GetAsync(userId, instrumentId, null, ct);

    /// <summary>
    /// Odczytuje zapisane już w bazie przewidywania analityków (z Eulerpool albo Alpha Vantage) bez wykonywania zapytań sieciowych -
    /// używane jako zapas dla wykresu instrumentu, gdy Yahoo Finance nie podało cen docelowych.
    /// </summary>
    public async Task<AnalystTargetOverlay?> GetCachedAnalystTargetAsync(Guid instrumentId, string? expectedCurrency = null, CancellationToken ct = default)
    {
        var record = await repository.GetFundamentalsAsync(instrumentId, ct);
        if (record?.DataJson is not { Length: > 0 } json)
        {
            return null;
        }

        var instrument = await instruments.GetByIdAsync(instrumentId, ct);
        var targetCurrency = string.IsNullOrWhiteSpace(expectedCurrency) ? instrument?.Currency : expectedCurrency;
        if (instrument is not null && !string.IsNullOrWhiteSpace(record.Symbol) && !IsOwnFundamentalsSymbol(record.Symbol, instrument))
        {
            return null;
        }

        try
        {
            var data = JsonSerializer.Deserialize<CompanyFundamentals>(json);
            if (data is null || (data.AnalystTargetPrice is not > 0 && data.AnalystTargetLow is not > 0 && data.AnalystTargetHigh is not > 0))
            {
                return null;
            }

            // Nie mieszamy walut (np. dane w USD dla waloru wycenianego w EUR/PLN albo GBp).
            if (!string.IsNullOrWhiteSpace(targetCurrency) && !string.IsNullOrWhiteSpace(data.Currency)
                && !string.Equals(Currencies.ToMajor(data.Currency).Currency, Currencies.ToMajor(targetCurrency).Currency, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return new AnalystTargetOverlay(
                data.AnalystTargetLow is > 0 ? data.AnalystTargetLow : null,
                data.AnalystTargetPrice is > 0 ? data.AnalystTargetPrice : null,
                data.AnalystTargetHigh is > 0 ? data.AnalystTargetHigh : null,
                null,
                data.AnalystTargetSource ?? record.Source,
                data.AnalystTargetHistory);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Wycena jak <see cref="GetAsync(Guid, Guid, CancellationToken)"/>; gdy walor wycenia jego własna historia, a <paramref name="history"/>
    /// (historia waloru w widoku użytkownika, przeczytana już przez wywołującego od podanego dnia) sięga początku okresu mnożników - bez
    /// ponownego odczytu notowań (zestaw danych dla AI czyta 10 lat notowań raz).
    /// </summary>
    internal async Task<TargetPriceView> GetAsync(Guid userId, Guid instrumentId, (DateOnly From, IReadOnlyList<PricePoint> Points)? history,
        CancellationToken ct)
    {
        var (subject, symbol, source) = await SubjectAsync(userId, instrumentId, ct);
        // Kurs i historia waloru tak, jak widzi je użytkownik (z wybranego źródła notowań, w walucie waloru); wycena ze źródła - jego własne.
        var own = subject.Id == instrumentId;
        var instrument = own ? await catalog.GetAsync(userId, subject.Id, ct) ?? subject : subject;
        var key = await settings.GetAlphaVantageKeyAsync(ct);
        var fundamentals = await repository.GetFundamentalsAsync(subject.Id, ct);
        var current = fundamentals is not null && fundamentals.Symbol == symbol ? fundamentals : null;
        var today = clock.Today;
        var usage = await settings.GetAlphaVantageUsageAsync(DateOnly.FromDateTime(clock.UtcNow), ct);
        var assumption = await repository.GetAssumptionAsync(userId, instrumentId, ct);
        var method = assumption?.Method ?? MultipleMethod.Trend;
        var years = assumption?.HistoryYears ?? HistoryYearOptions[0];

        // Obie długości historii naraz - okno założeń pokazuje wartości automatyczne dla każdego wyboru bez ponownego wczytywania.
        var analyses = new Dictionary<int, ValuationAnalysis>();
        CompanyFundamentals? data = null;
        if (current?.DataJson is { Length: > 0 } json && (data = JsonSerializer.Deserialize<CompanyFundamentals>(json)) is not null)
        {
            await RetrySplitsAsync(current, data, subject, ct);
            var from = today.AddYears(-HistoryYearOptions.Max()).AddDays(-7);
            var points = !own ? await prices.GetAsync(subject.Id, from, null, ct)
                : history is { } read && read.From <= from ? read.Points.Where(p => p.Date >= from)
                : await catalog.GetHistoryAsync(userId, subject.Id, from, null, ct);
            var closes = points.Select(p => (p.Date, p.Close)).ToList();
            foreach (var option in HistoryYearOptions)
            {
                analyses[option] = ValuationAnalyzer.Analyze(data, closes, instrument.Currency, today, option);
            }
        }

        var analysis = analyses.GetValueOrDefault(years);
        var eulerpool = source == ForecastSource.Eulerpool;
        var requests = eulerpool ? EulerpoolRequests : provider.Requests(await AnalystTargetWantedAsync(ct));

        var status = symbol is null ? ValuationDataStatus.Unsupported
            : analysis is not null ? ValuationDataStatus.Ready
            : current?.Error is not null ? ValuationDataStatus.NoData
            : !eulerpool && key is null ? ValuationDataStatus.NoKey
            : ValuationDataStatus.NotFetched;
        // Eulerpool bez dziennego limitu (miesięczny pilnuje jego klient); Alpha Vantage - 25 zapytań dziennie.
        var canRefresh = symbol is not null && (eulerpool || key is not null && usage + requests <= DailyLimit)
                         && await users.GetByIdAsync(userId, ct) is { IsDemo: false };
        var refreshDue = canRefresh && (current is null
                                        || clock.UtcNow - current.FetchedAtUtc > TimeSpan.FromDays(current.Error is null ? MaxAgeDays : NoDataRetryDays));

        var inputs = BuildInputs(analysis, assumption, method);
        decimal? Value(ValuationInputKind kind) => inputs.Single(i => i.Kind == kind).Value;
        var result = TargetPriceCalculator.Calculate(new TargetPriceInputs(Value(ValuationInputKind.Eps), Value(ValuationInputKind.RevenuePerShare),
            Value(ValuationInputKind.PeMedian), Value(ValuationInputKind.PeHigh), Value(ValuationInputKind.PeLow),
            Value(ValuationInputKind.PsMedian), Value(ValuationInputKind.PsHigh)));

        // Wycena dziś na tle historii: kurs ÷ użyta prognoza, pozycja wśród sesji z wybranego okresu.
        var price = instrument.LastPrice is > 0 ? instrument.LastPrice : null;
        CurrentMultiple? Current(decimal? perShare, MultipleStats? stats) =>
            price is { } p && perShare is > 0 ? new CurrentMultiple(p / perShare.Value, stats?.Rank(p / perShare.Value)) : null;

        return new TargetPriceView(instrument, price, status, current?.Source, current?.FetchedAtUtc, current?.Error,
            canRefresh, refreshDue, inputs, result, analysis, method, years, analyses,
            Current(Value(ValuationInputKind.Eps), analysis?.Pe), Current(Value(ValuationInputKind.RevenuePerShare), analysis?.Ps),
            data?.AnalystTargetPrice, data?.AnalystTargetUnavailable ?? false, data?.AnalystTargetRequested ?? false, assumption is not null, usage, DailyLimit, requests,
            data?.SplitsRetryAfterUtc is not null, data,
            source switch { ForecastSource.AlphaVantage => provider.Name, ForecastSource.Eulerpool => backup.Name, _ => null });
    }

    /// <summary>Czy pytać o średnią cenę docelową analityków - nie, gdy niedawno okazało się, że klucz jej nie dostaje.</summary>
    private async Task<bool> AnalystTargetWantedAsync(CancellationToken ct) =>
        await settings.GetTimestampAsync(SettingKeys.AlphaVantageAnalystTargetSkipUntilUtc, ct) is not { } until || clock.UtcNow >= until;

    /// <summary>Pobiera dane spółki od dostawcy (prognozy, wyniki, liczba akcji) i podziały akcji z notowań.</summary>
    public async Task<TargetPriceView> RefreshAsync(Guid userId, Guid instrumentId, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        var (instrument, providerSymbol, source) = await SubjectAsync(userId, instrumentId, ct);
        var symbol = providerSymbol ?? throw new DomainException("Dla tego waloru nie ma darmowego źródła prognoz - wpisz założenia ręcznie.");
        if (source == ForecastSource.Eulerpool)
        {
            await RefreshFromBackupAsync(instrument, symbol, ct);
            return await GetAsync(userId, instrumentId, ct);
        }

        var key = await settings.GetAlphaVantageKeyAsync(ct)
                  ?? throw new DomainException("Administrator nie podał klucza Alpha Vantage (Ustawienia → Prognozy analityków).");

        await FetchLock.WaitAsync(ct);
        try
        {
            var day = DateOnly.FromDateTime(clock.UtcNow);
            var used = await settings.GetAlphaVantageUsageAsync(day, ct);
            var withAnalystTarget = await AnalystTargetWantedAsync(ct);
            var requests = provider.Requests(withAnalystTarget);
            if (used + requests > DailyLimit)
            {
                throw new DomainException($"Dzienny limit Alpha Vantage ({DailyLimit} zapytań) jest wykorzystany - dane spółki pobierzesz jutro.");
            }

            // Liczone przed zapytaniem - dostawca liczy też zapytania nieudane.
            await settings.SetAlphaVantageUsageAsync(day, used + requests, ct);
            var existing = await repository.GetFundamentalsAsync(instrument.Id, ct);
            var knownSplits = existing?.DataJson is { Length: > 0 } previous ? JsonSerializer.Deserialize<CompanyFundamentals>(previous)?.Splits ?? [] : [];
            var record = existing ?? new InstrumentFundamentals { InstrumentId = instrument.Id };
            (record.Symbol, record.Source, record.FetchedAtUtc) = (symbol, provider.Name, clock.UtcNow);
            try
            {
                var data = await provider.GetAsync(symbol, key, withAnalystTarget, ct);
                await FillSplitsAsync(data, instrument, knownSplits, ct);
                if (withAnalystTarget && data.AnalystTargetUnavailable)
                {
                    await settings.SetTimestampAsync(SettingKeys.AlphaVantageAnalystTargetSkipUntilUtc, clock.UtcNow.AddDays(AnalystTargetRetryDays), ct);
                }

                data.AnalystTargetUnavailable |= !withAnalystTarget; // pominięte - wiadomo, że klucz tego nie dostaje
                data.AnalystTargetRequested = true;
                await FillAnalystTargetAsync(data, instrument, ct);
                (record.DataJson, record.Error) = (JsonSerializer.Serialize(data), null);
            }
            catch (FundamentalsProviderException ex) when (ex.Failure == FundamentalsFailure.NoData)
            {
                (record.DataJson, record.Error) = (null, ex.Message);
            }
            catch (FundamentalsProviderException ex) when (ex.Failure == FundamentalsFailure.RateLimit)
            {
                await settings.SetAlphaVantageUsageAsync(day, DailyLimit, ct); // klucz bywa używany także gdzie indziej - dziś już nie pytamy
                throw new DomainException($"Alpha Vantage odrzuca zapytania - limit klucza na dziś jest wyczerpany. {ex.Message}".Trim());
            }
            catch (FundamentalsProviderException ex) when (ex.Failure == FundamentalsFailure.InvalidKey)
            {
                throw new DomainException("Alpha Vantage odrzucił klucz API - sprawdź go w Ustawieniach.");
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException && !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Nie udało się pobrać danych spółki {Symbol} z {Provider}", symbol, provider.Name);
                throw new DomainException($"Nie udało się pobrać danych z {provider.Name} - spróbuj ponownie później.");
            }

            await repository.UpsertFundamentalsAsync(record, ct);
        }
        finally
        {
            FetchLock.Release();
        }

        return await GetAsync(userId, instrumentId, ct);
    }

    /// <summary>
    /// Własne założenia do ceny docelowej waloru oraz sposób i okres odczytu historycznych mnożników; wszystko puste lub domyślne -
    /// powrót do wartości automatycznych.
    /// </summary>
    public async Task SaveAssumptionAsync(Guid userId, Guid instrumentId, TargetPriceInputs input, MultipleMethod method = MultipleMethod.Trend,
        int? historyYears = null, CancellationToken ct = default)
    {
        if (historyYears is { } y && !HistoryYearOptions.Contains(y))
        {
            throw new DomainException($"Okres historii: {string.Join(" albo ", HistoryYearOptions)} lat.");
        }

        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        _ = await catalog.GetAsync(userId, instrumentId, ct) ?? throw new DomainException("Walor nie istnieje.");
        static decimal? Multiple(decimal? value, string label) => value switch
        {
            null => null,
            <= 0 or > 1000 => throw new DomainException($"{label} musi być większe od zera (najwyżej 1000)."),
            _ => Math.Round(value.Value, 4),
        };
        static decimal? PerShare(decimal? value, string label, bool positive) => value switch
        {
            null => null,
            _ when positive && value <= 0 => throw new DomainException($"{label} musi być większa od zera."),
            _ when Math.Abs(value.Value) > 1_000_000 => throw new DomainException($"{label} poza zakresem."),
            _ => Math.Round(value.Value, 4),
        };

        var assumption = new TargetPriceAssumption
        {
            UserId = userId,
            InstrumentId = instrumentId,
            Eps = PerShare(input.Eps, "Prognoza EPS", positive: false),
            RevenuePerShare = PerShare(input.RevenuePerShare, "Prognoza sprzedaży na akcję", positive: true),
            PeMedian = Multiple(input.PeMedian, "Mediana P/E"),
            PeHigh = Multiple(input.PeHigh, "Wysokie P/E"),
            PeLow = Multiple(input.PeLow, "Niskie P/E"),
            PsMedian = Multiple(input.PsMedian, "Mediana P/S"),
            PsHigh = Multiple(input.PsHigh, "Wysokie P/S"),
            Method = method == MultipleMethod.Trend ? null : method,
            HistoryYears = historyYears == HistoryYearOptions[0] ? null : historyYears,
            UpdatedAtUtc = clock.UtcNow,
        };
        if (assumption.IsEmpty)
        {
            await repository.DeleteAssumptionAsync(userId, instrumentId, ct);
            return;
        }

        await repository.UpsertAssumptionAsync(assumption, ct);
    }

    /// <summary>Skąd są prognozy waloru.</summary>
    private enum ForecastSource
    {
        None,
        /// <summary>Spółki z USA - klucz administratora, dzienny limit zapytań.</summary>
        AlphaVantage,
        /// <summary>Akcje z ISIN (np. z GPW) i spółki z USA bez klucza Alpha Vantage - klucz Eulerpool, limit miesięczny.</summary>
        Eulerpool,
    }

    /// <summary>Zapytania do Eulerpool na jedno pobranie danych spółki (wyniki kwartalne, konsensus, cena docelowa analityków).</summary>
    public const int EulerpoolRequests = 3;

    /// <summary>
    /// Spółka, której dane (prognozy, wyniki) wycenia walor użytkownika, i ich źródło: spółka z USA - Alpha Vantage, gdy jest jego klucz;
    /// akcja z ISIN (np. z GPW, albo z USA bez klucza Alpha Vantage) - Eulerpool, gdy jest jego klucz; inaczej źródło notowań z wersji
    /// użytkownika (np. ten sam papier notowany w USA). Symbol danych Eulerpool ma prefiks, żeby nie pomylić zapisu z danymi Alpha Vantage.
    /// </summary>
    private async Task<(Instrument Subject, string? Symbol, ForecastSource Source)> SubjectAsync(Guid userId, Guid instrumentId, CancellationToken ct)
    {
        var own = await instruments.GetByIdAsync(instrumentId, ct) is { } found && found.IsVisibleTo(userId) ? found : throw new DomainException("Walor nie istnieje.");
        var avSymbol = ProviderSymbol(own);
        if (avSymbol is not null && await settings.GetAlphaVantageKeyAsync(ct) is not null)
        {
            return (own, avSymbol, ForecastSource.AlphaVantage);
        }

        if (own is { Type: InstrumentType.Stock, Isin.Length: 12 } && await backup.IsEnabledAsync(ct))
        {
            return (own, EulerpoolSymbolPrefix + own.Isin.ToUpperInvariant(), ForecastSource.Eulerpool);
        }

        if (avSymbol is not null)
        {
            return (own, avSymbol, ForecastSource.AlphaVantage); // bez klucza - karta podpowiada, skąd go wziąć
        }

        var source = await catalog.GetQuoteSourceAsync(userId, instrumentId, ct);
        return source is not null && source.Id != own.Id && ProviderSymbol(source) is { } sourceSymbol
            ? (source, sourceSymbol, ForecastSource.AlphaVantage)
            : (own, null, ForecastSource.None);
    }

    /// <summary>
    /// Dane spółki z Eulerpool (wyniki kwartalne, liczba akcji, konsensus), podziały akcji i średnia cena docelowa analityków - zapisane jak dane
    /// z Alpha Vantage. Odrzucony klucz, wyczerpany zapas i awaria źródła to komunikat dla użytkownika; dotychczasowe dane zostają.
    /// </summary>
    private async Task RefreshFromBackupAsync(Instrument instrument, string symbol, CancellationToken ct)
    {
        await FetchLock.WaitAsync(ct);
        try
        {
            var existing = await repository.GetFundamentalsAsync(instrument.Id, ct);
            var knownSplits = existing?.DataJson is { Length: > 0 } previous ? JsonSerializer.Deserialize<CompanyFundamentals>(previous)?.Splits ?? [] : [];
            CompanyFundamentals? data;
            try
            {
                data = await backup.GetFundamentalsAsync(instrument, ct);
                if (data is not null)
                {
                    await FillSplitsAsync(data, instrument, knownSplits, ct);
                    data.AnalystTargetRequested = true;
                    await FillAnalystTargetAsync(data, instrument, ct);
                }
            }
            catch (ApiKeyRejectedException)
            {
                throw new DomainException($"{backup.Name} odrzucił klucz API - sprawdź go w Ustawieniach.");
            }
            catch (ApiQuotaExhaustedException ex)
            {
                throw new DomainException($"{backup.Name}: {ex.Message}.");
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException && !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Nie udało się pobrać danych spółki {Symbol} z {Provider}", symbol, backup.Name);
                throw new DomainException($"Nie udało się pobrać danych z {backup.Name} - spróbuj ponownie później.");
            }

            var record = existing ?? new InstrumentFundamentals { InstrumentId = instrument.Id };
            (record.Symbol, record.Source, record.FetchedAtUtc) = (symbol, backup.Name, clock.UtcNow);
            (record.DataJson, record.Error) = data is null
                ? ((string?)null, (string?)$"{backup.Name} nie ma wyników i prognoz tej spółki.")
                : (JsonSerializer.Serialize(data), null);
            await repository.UpsertFundamentalsAsync(record, ct);
        }
        finally
        {
            FetchLock.Release();
        }
    }

    /// <summary>Prefiks symbolu zapisu danych spółki z Eulerpool (po nim ISIN) - odróżnia zapis od danych Alpha Vantage.</summary>
    private const string EulerpoolSymbolPrefix = "EP:";

    /// <summary>
    /// Zapis danych spółki należy do tego waloru: symbol z <see cref="SubjectAsync"/> (Alpha Vantage - <see cref="ProviderSymbol"/>, Eulerpool -
    /// „EP:” i ISIN) albo symbol notowań, symbol lub ISIN waloru. Inny symbol - dane innej spółki (np. sprzed zmiany symbolu notowań waloru).
    /// </summary>
    private bool IsOwnFundamentalsSymbol(string symbol, Instrument instrument)
    {
        bool Is(string? candidate) => !string.IsNullOrWhiteSpace(candidate) && string.Equals(symbol, candidate, StringComparison.OrdinalIgnoreCase);
        return Is(instrument.QuoteSymbol) || Is(instrument.Symbol) || Is(instrument.Isin) || Is(ProviderSymbol(instrument))
               || (!string.IsNullOrWhiteSpace(instrument.Isin) && Is(EulerpoolSymbolPrefix + instrument.Isin));
    }

    /// <summary>Symbol u dostawcy prognoz; null - walor bez darmowego źródła (inne niż akcje, giełdy spoza USA).</summary>
    public string? ProviderSymbol(Instrument instrument) =>
        instrument.Type == InstrumentType.Stock && instrument.QuoteSymbol is { Length: > 0 } quote && Currencies.Normalize(instrument.Currency) == "USD"
            ? provider.MapSymbol(quote)
            : null;

    /// <summary>
    /// Podziały akcji ze źródła danych (notowania, a po ich błędzie źródło zapasowe). Gdy podziały są nieznane, nie zapisuje „bez podziałów”
    /// na miesiąc (historyczne P/E i P/S po splicie byłyby zniekształcone) - zostają ostatnie znane, a karta ponawia pobranie.
    /// </summary>
    private async Task FillSplitsAsync(CompanyFundamentals data, Instrument instrument, List<StockSplit> known, CancellationToken ct)
    {
        if (await source.GetSplitsAsync(instrument, clock.Today.AddYears(-ValuationAnalyzer.DefaultYears - 2), ct) is { } splits)
        {
            data.Splits = splits.Select(s => s.ToDomain()).ToList();
            data.SplitsRetryAfterUtc = null;
            return;
        }

        data.Splits = known;
        data.SplitsRetryAfterUtc = clock.UtcNow.AddHours(SplitsRetryHours);
    }

    /// <summary>
    /// Średnia cena docelowa analityków ze źródła zapasowego (Eulerpool), gdy dostawca prognoz jej nie dał (darmowy klucz Alpha Vantage jej
    /// nie dostaje) - z nazwą źródła i dniem konsensusu. Błąd źródła zapasowego nie przerywa pobrania danych spółki.
    /// </summary>
    private async Task FillAnalystTargetAsync(CompanyFundamentals data, Instrument instrument, CancellationToken ct)
    {
        if (data.AnalystTargetPrice is not null)
        {
            return;
        }

        try
        {
            if (await backup.GetAnalystTargetAsync(instrument, ct) is { } consensus)
            {
                (data.AnalystTargetPrice, data.AnalystTargetLow, data.AnalystTargetHigh, data.AnalystTargetSource, data.AnalystTargetDate, data.AnalystTargetUnavailable) =
                    (consensus.Price, consensus.Low, consensus.High, backup.Name, consensus.AsOf, false);
                data.AnalystTargetHistory = consensus.History?.ToList();
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Nie udało się pobrać ceny docelowej analityków {Symbol} z {Source}", instrument.QuoteSymbol, backup.Name);
        }
    }

    /// <summary>Ponowne pobranie podziałów akcji po błędzie (bez zapytań z limitu dostawcy prognoz) - zapisane w danych spółki.</summary>
    private async Task RetrySplitsAsync(InstrumentFundamentals record, CompanyFundamentals data, Instrument subject, CancellationToken ct)
    {
        if (data.SplitsRetryAfterUtc is not { } after || clock.UtcNow < after || !await FetchLock.WaitAsync(0, ct))
        {
            return;
        }

        try
        {
            // Dane odświeżone w międzyczasie (pełne pobranie) - bez nadpisywania ich starszą wersją.
            if ((await repository.GetFundamentalsAsync(subject.Id, ct))?.FetchedAtUtc == record.FetchedAtUtc)
            {
                await FillSplitsAsync(data, subject, data.Splits, ct);
                record.DataJson = JsonSerializer.Serialize(data);
                await repository.UpsertFundamentalsAsync(record, ct);
            }
        }
        finally
        {
            FetchLock.Release();
        }
    }

    private static List<ValuationInput> BuildInputs(ValuationAnalysis? analysis, TargetPriceAssumption? assumption, MultipleMethod method)
    {
        ValuationInput Input(ValuationInputKind kind, decimal? auto, decimal? manual) => new(kind, manual ?? auto, auto, manual is not null);
        var pe = analysis?.Pe?.Levels(method);
        var ps = analysis?.Ps?.Levels(method);
        return
        [
            Input(ValuationInputKind.Eps, analysis?.Eps, assumption?.Eps),
            Input(ValuationInputKind.RevenuePerShare, analysis?.RevenuePerShare, assumption?.RevenuePerShare),
            Input(ValuationInputKind.PeMedian, pe?.Conservative, assumption?.PeMedian),
            Input(ValuationInputKind.PeHigh, pe?.Optimistic, assumption?.PeHigh),
            Input(ValuationInputKind.PeLow, pe?.Low, assumption?.PeLow),
            Input(ValuationInputKind.PsMedian, ps?.Conservative, assumption?.PsMedian),
            Input(ValuationInputKind.PsHigh, ps?.Optimistic, assumption?.PsHigh),
        ];
    }
}
