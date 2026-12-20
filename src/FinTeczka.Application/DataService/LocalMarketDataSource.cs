using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Application.DataService;

/// <summary>
/// Źródło danych rynkowych w procesie (<see cref="IMarketDataSource"/>): obecni dostawcy i ich kolejność - dostawca podstawowy (Yahoo), drugie
/// źródło (Eulerpool, kluczem administratora) z odrzuceniem nieprawdopodobnych cen i arkusz zapasowy, a do tego własne źródła administratora
/// (<see cref="CustomQuoteSourceService"/>, Opis.txt pkt 86) przed dostawcą podstawowym albo jako zapas - z wpisami w dzienniku źródeł; historia
/// z ponownymi próbami po awarii, naprawą zapychaczy Yahoo i zamknięciami z zapasu. Zapisaną historię czyta tylko po to, żeby rozpoznać
/// zapychacze - zapisuje serwis.
/// </summary>
public sealed class LocalMarketDataSource(
    IQuoteProvider quotes,
    IBackupMarketData backupData,
    IBackupQuoteSource backup,
    IPriceHistoryRepository prices,
    ICorporateCalendarProvider calendar,
    IFundProfileProvider fundProfiles,
    IEnumerable<ILogoSource> logoSources,
    IIssuerRegistry registry,
    IEulerpoolInsightsProvider insights,
    SettingsService settings,
    CustomQuoteSourceService customQuotes,
    DataSourceMonitor monitor,
    IAppClock clock,
    ILogger<LocalMarketDataSource> logger) : IMarketDataSource
{
    private const int BatchSize = 20;

    /// <summary>Po pustej odpowiedzi (indeksy GPW, spółki wycofane, błędny symbol) kolejne pobranie historii najwcześniej po tym czasie.</summary>
    public static readonly TimeSpan EmptyHistoryRetry = TimeSpan.FromHours(12);

    /// <summary>Najwyżej raz na tyle czasu pytanie zapasowego źródła (Eulerpool) o historię albo sektor waloru (oszczędzanie limitu miesięcznego).</summary>
    public static readonly TimeSpan BackupHistoryRetry = TimeSpan.FromDays(7);

    /// <summary>Po chwilowej niedostępności dostawcy (ograniczenie ruchu, błąd serwera, sieć) - kolejna próba historii waloru po tym czasie.</summary>
    public static readonly TimeSpan FailedHistoryRetry = TimeSpan.FromMinutes(30);

    /// <summary>Najwyżej raz na tyle czasu przegląd historii waloru pod kątem zapychaczy.</summary>
    public static readonly TimeSpan FillerRepairInterval = TimeSpan.FromDays(7);

    /// <summary>Tyle lat wstecz przegląd historii szuka zapychaczy.</summary>
    public const int FillerRepairYears = 2;

    /// <summary>Odstęp między kolejnymi zapytaniami o historię - publiczne API Yahoo nie lubi serii zapytań bez przerwy.</summary>
    private static readonly TimeSpan HistoryRequestPause = TimeSpan.FromMilliseconds(300);

    /// <summary>Walor i symbol notowań → najwcześniejsza kolejna próba pobrania historii; zmiana symbolu oznacza nową próbę.</summary>
    private static readonly ConcurrentDictionary<(Guid, string), DateTime> HistoryRetryAt = new();

    /// <summary>Walor → chwila ostatniego pytania zapasowego źródła o historię (najwyżej raz na <see cref="EmptyHistoryRetry"/> - limit klucza).</summary>
    private static readonly ConcurrentDictionary<Guid, DateTime> BackupHistoryAt = new();

    /// <summary>Walor → chwila ostatniego przeglądu historii pod kątem zapychaczy (najwyżej raz na <see cref="FillerRepairInterval"/>).</summary>
    private static readonly ConcurrentDictionary<Guid, DateTime> FillerCheckedAt = new();

    /// <summary>Od tylu walorów bez wydarzeń w jednym przebiegu źródło wydarzeń uznaje się za niedziałające.</summary>
    private const int MinEventAttemptsForFailure = 3;

    /// <summary>Po braku profilu u dostawcy (spółka bez sektora, błąd) kolejne pytanie o ten walor najwcześniej po tym czasie.</summary>
    public static readonly TimeSpan SectorRetry = TimeSpan.FromDays(1);

    /// <summary>Walor → chwila ostatniego pytania o sektor (najwyżej raz na <see cref="SectorRetry"/>).</summary>
    private static readonly ConcurrentDictionary<Guid, DateTime> SectorCheckedAt = new();

    /// <summary>Walor → chwila ostatniego pytania źródła zapasowego o sektor (najwyżej raz na <see cref="BackupHistoryRetry"/>).</summary>
    private static readonly ConcurrentDictionary<Guid, DateTime> BackupSectorCheckedAt = new();

    public async Task<QuoteBatch> GetQuotesAsync(IReadOnlyList<Instrument> instruments, CancellationToken ct = default)
    {
        var found = new Dictionary<Guid, SourcedQuote>();
        var errors = new List<string>();
        Exception? firstError = null;
        var set = instruments.Where(i => !string.IsNullOrWhiteSpace(i.QuoteSymbol)).ToList();
        // Własne źródła przed dostawcą podstawowym - walory, które znają, nie trafiają do dostawcy podstawowego.
        await AddCustomQuotesAsync(set, CustomQuotePlacement.BeforePrimary, found, ct);
        var primarySet = set.Where(i => !found.ContainsKey(i.Id)).ToList();
        var fromPrimary = 0;

        foreach (var batch in primarySet.Chunk(BatchSize))
        {
            IReadOnlyList<QuoteResult> results;
            try
            {
                // Ten sam symbol bywa u kilku walorów (np. kopia użytkownika z samą formułą zapasową) - pytamy o niego raz.
                results = await quotes.GetQuotesAsync(batch.Select(i => i.QuoteSymbol!).Distinct(StringComparer.OrdinalIgnoreCase).ToList(), ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Także TaskCanceledException z przekroczenia czasu HttpClienta (token nieanulowany) - to błąd sieci, nie anulowanie.
                logger.LogWarning(ex, "Błąd pobierania notowań");
                errors.Add(ex.Message);
                firstError ??= ex;
                if (SourceErrors.ProviderUnavailable(ex))
                {
                    break; // dostawca chwilowo niedostępny - kolejne paczki też by nie przeszły, od razu źródło zapasowe
                }

                continue;
            }

            var bySymbol = results.DistinctBy(r => r.Symbol, StringComparer.OrdinalIgnoreCase).ToDictionary(r => r.Symbol, StringComparer.OrdinalIgnoreCase);
            foreach (var instrument in batch)
            {
                if (bySymbol.TryGetValue(instrument.QuoteSymbol!, out var q))
                {
                    found[instrument.Id] = new SourcedQuote(ToDto(q), null);
                    fromPrimary++;
                }
            }
        }

        // Stan dostawcy podstawowego do dziennika źródeł: choć jedno notowanie - działa; żadnego przy niepustej liście - awaria
        // (pojedyncze brakujące walory to zwykle błędny albo wycofany symbol, nie awaria źródła).
        if (primarySet.Count > 0)
        {
            await (fromPrimary > 0
                ? monitor.RecordSuccessAsync(DataSource.Quotes, quotes.Name, ct)
                : monitor.RecordFailureAsync(DataSource.Quotes, quotes.Name,
                    firstError is null ? $"nie zwrócił żadnego notowania ({primarySet.Count} walorów)" : DataSourceMonitor.Describe(firstError), ct));
        }

        // Drugie źródło (Eulerpool, kluczem administratora) dla walorów, których dostawca podstawowy nie zwrócił - akcje po ISIN, ETF-y
        // z głównego notowania; cena niewiarygodnie daleka od ostatniej (inna giełda, pensy zamiast funtów) jest odrzucana.
        var missing = set.Where(i => !found.ContainsKey(i.Id)).ToList();
        if (missing.Count > 0 && await backupData.IsEnabledAsync(ct))
        {
            try
            {
                var callsBefore = backupData.NetworkCalls;
                var references = await ReferencePricesAsync(missing, ct);
                var secondary = await backupData.GetQuotesAsync(missing, references, ct);
                var fromSecondary = 0;
                foreach (var instrument in missing)
                {
                    // Notowanie zapasu starsze niż zapisane (np. zamknięcie z wczoraj przy dzisiejszym kursie z innego źródła) nie zastępuje nowszego.
                    if (secondary.TryGetValue(instrument.Id, out var quote) && quote.MarketTimeUtc is { } quoteTime
                        && instrument.LastPriceTimeUtc is { } lastTime && quoteTime < lastTime)
                    {
                        continue;
                    }

                    decimal? reference = references.TryGetValue(instrument.Id, out var r) ? r : null;
                    // Opcja: kontrakt dopasowany po warunkach w łańcuchu (bez pomyłki giełdy czy jednostek), a jej kurs bywa w dzień wielokrotnością wczorajszego.
                    if (quote is not null && (instrument.Type == InstrumentType.Option ? quote.Price > 0 : IsPlausibleBackupPrice(reference, quote.Price)))
                    {
                        found[instrument.Id] = new SourcedQuote(ToDto(quote), backupData.Name);
                        fromSecondary++;
                    }
                    else if (quote is not null)
                    {
                        logger.LogWarning("{Source}: kurs {Price} dla {Symbol} odrzucony - za daleko od kursu odniesienia {Reference}", backupData.Name, quote.Price,
                            instrument.QuoteSymbol, reference);
                    }
                }

                // Sukces zapisujemy wyłącznie po faktycznej odpowiedzi sieciowej (nie wtedy, gdy wszystkie walory były w cache albo wycofane).
                if (backupData.NetworkCalls > callsBefore)
                {
                    await monitor.RecordSuccessAsync(DataSource.BackupQuotes, backupData.Name, ct);
                }

                if (fromSecondary > 0)
                {
                    logger.LogWarning("Notowania z {Source}: {Count} z {Missing} brakujących", backupData.Name, fromSecondary, missing.Count);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Błąd zapasowego źródła notowań {Source}", backupData.Name);
                errors.Add($"{backupData.Name}: {ex.Message}");
                await monitor.RecordFailureAsync(DataSource.BackupQuotes, backupData.Name, DataSourceMonitor.Describe(ex), ct);
            }

            missing = set.Where(i => !found.ContainsKey(i.Id)).ToList();
        }

        // Własne źródła jako zapas - przed arkuszem Google.
        if (missing.Count > 0)
        {
            await AddCustomQuotesAsync(missing, CustomQuotePlacement.Backup, found, ct);
            missing = missing.Where(i => !found.ContainsKey(i.Id)).ToList();
        }

        // Źródło zapasowe (arkusz Google) dla instrumentów, których nie dał ani dostawca podstawowy, ani drugie źródło.
        var fromSheet = 0;
        if (missing.Count > 0 && await settings.GetBackupQuoteSheetUrlAsync(ct) is { } sheetUrl)
        {
            try
            {
                var readout = await backup.ReadAsync(sheetUrl, missing, ct);
                // Cena dla waloru w jego walucie - walory z tym samym symbolem dostają po swojej cenie, bez wyjątku na powtórzeniu symbolu.
                var bySymbol = readout.Quotes.GroupBy(r => (Symbol: r.Symbol.ToUpperInvariant(), Currency: Currencies.Normalize(r.Currency)))
                    .ToDictionary(g => g.Key, g => g.First());
                foreach (var instrument in missing)
                {
                    if (bySymbol.TryGetValue((instrument.QuoteSymbol!.ToUpperInvariant(), Currencies.Normalize(instrument.Currency)), out var quote))
                    {
                        found[instrument.Id] = new SourcedQuote(ToDto(quote), backup.Name);
                        fromSheet++;
                    }
                }

                logger.LogWarning("Notowania z {Source}: {Count} z {Missing} brakujących", backup.Name, fromSheet, missing.Count);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Błąd źródła zapasowego {Source}", backup.Name);
                errors.Add($"{backup.Name}: {ex.Message}");
            }
        }

        return new QuoteBatch(found, errors, fromSheet);
    }

    /// <summary>
    /// Kursy z własnych źródeł (z pamięci - pobiera zadanie w tle) dla walorów, które plik zna; kurs odrzucony, gdy ani on, ani poprzednie zamknięcie
    /// z pliku nie są blisko kursu odniesienia waloru (inny rynek albo jednostka) - duży ruch ceny w ciągu dnia przechodzi dzięki poprzedniemu zamknięciu.
    /// Notowanie starsze niż zapisane przy walorze (np. od dostawcy podstawowego po awarii źródła) jest pomijane - walor bierze kurs dalej.
    /// </summary>
    private async Task AddCustomQuotesAsync(IReadOnlyList<Instrument> wanted, CustomQuotePlacement placement, Dictionary<Guid, SourcedQuote> found,
        CancellationToken ct)
    {
        var matches = await customQuotes.MatchAsync(wanted, placement, ct);
        if (matches.Count == 0)
        {
            return;
        }

        var lastTimes = wanted.DistinctBy(i => i.Id).ToDictionary(i => i.Id, i => i.LastPriceTimeUtc);
        var references = await ReferencePricesAsync(wanted.Where(i => matches.ContainsKey(i.Id)).ToList(), ct);
        foreach (var (id, match) in matches)
        {
            var row = match.Row;
            if (row.TimeUtc is { } quoted && lastTimes.GetValueOrDefault(id) is { } last && quoted < last)
            {
                continue;
            }

            decimal? reference = references.TryGetValue(id, out var r) ? r : null;
            if (IsPlausibleBackupPrice(reference, row.Price) || row.PreviousClose is { } previous && IsPlausibleBackupPrice(reference, previous))
            {
                found[id] = new SourcedQuote(new QuoteDto(row.Price, row.PreviousClose, row.High, row.Low, row.Volume,
                    row.TimeUtc is { } time ? new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Utc)) : null), match.SourceName);
            }
            else
            {
                logger.LogWarning("{Source}: kurs {Price} odrzucony - za daleko od kursu odniesienia {Reference}", match.SourceName, row.Price, reference);
            }
        }
    }

    public async Task<HistoryFetchResult> GetHistoryAsync(Instrument instrument, DateOnly from, CancellationToken ct = default) =>
        (await FetchHistoryAsync(instrument, from, skipPrimary: false, allowBackup: true, ct)).Result;

    public async IAsyncEnumerable<HistoryFetchResult> GetHistoriesAsync(IReadOnlyList<HistoryRequest> requests, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var (total, backupAsked, skipPrimary) = (0, false, false);
        Exception? firstError = null;
        Exception? backupError = null;
        foreach (var request in requests)
        {
            var fetch = await FetchHistoryAsync(request.Instrument, request.From, skipPrimary, allowBackup: backupError is null, ct); // po błędzie zapasu - bez niego
            total += fetch.Result.PrimaryCount;
            backupAsked |= fetch.BackupAsked;
            firstError ??= fetch.Error;
            backupError ??= fetch.BackupError;
            yield return fetch.Result;
            if (backupError is not null && (skipPrimary || fetch.ProviderDown))
            {
                break; // żadne źródło nie odpowiada - pozostałe walory w kolejnym przebiegu
            }

            if (fetch.ProviderDown)
            {
                // Ograniczenie ruchu albo awaria dostawcy - pozostałe walory w kolejnym przebiegu albo, z kluczem Eulerpool, od razu z zapasu.
                if (!await backupData.IsEnabledAsync(ct))
                {
                    break;
                }

                skipPrimary = true;
            }

            if (!skipPrimary)
            {
                await Task.Delay(HistoryRequestPause, ct);
            }
        }

        // Stan źródła: pobrana historia - działa; same błędy - awaria. Puste odpowiedzi bez błędu (indeksy GPW, wycofane walory) niczego nie mówią.
        if (total > 0)
        {
            await monitor.RecordSuccessAsync(DataSource.History, quotes.Name, ct);
        }
        else if (firstError is not null)
        {
            await monitor.RecordFailureAsync(DataSource.History, quotes.Name, DataSourceMonitor.Describe(firstError), ct);
        }

        await RecordBackupHistoryAsync(backupAsked, backupError, ct);
    }

    public async IAsyncEnumerable<HistoryFetchResult> RepairFillersAsync(IReadOnlyList<Instrument> instruments, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var backupAsked = false;
        Exception? backupError = null;
        foreach (var instrument in instruments.Where(i => CanHaveFillers(i) && !string.IsNullOrWhiteSpace(i.QuoteSymbol)))
        {
            if (FillerCheckedAt.TryGetValue(instrument.Id, out var checkedAt) && clock.UtcNow - checkedAt < FillerRepairInterval)
            {
                continue;
            }

            FillerCheckedAt[instrument.Id] = clock.UtcNow;
            var from = clock.Today.AddYears(-FillerRepairYears);
            var stored = (await prices.GetAsync(instrument.Id, from, null, ct)).OrderBy(p => p.Date).ToList();
            var fillers = Fillers(stored);
            if (fillers.Count == 0)
            {
                continue;
            }

            var dates = fillers.Select(f => f.Date).ToHashSet();
            var fixedPoints = new List<PricePoint>();
            try
            {
                var fresh = (await quotes.GetHistoryAsync(instrument.QuoteSymbol!, fillers[0].Date.AddDays(-7), fillers[^1].Date, ct))
                    .OrderBy(b => b.Date).Select(b => new PricePoint
                    {
                        InstrumentId = instrument.Id, Date = b.Date, Close = b.Close, Open = b.Open, High = b.High, Low = b.Low, Volume = b.Volume,
                    }).ToList();
                // Dzień naprawiony, gdy dostawca ma już dla niego notowanie z obrotem (nie płaskie z zerowym wolumenem).
                fixedPoints.AddRange(fresh.Where(p => dates.Contains(p.Date) && !IsFiller(p, p.Close)));
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogInformation(ex, "Przegląd historii: dostawca nie odpowiedział dla {Symbol}", instrument.QuoteSymbol);
            }

            var stillMissing = fillers.Where(f => fixedPoints.All(p => p.Date != f.Date)).ToList();
            if (backupError is null)
            {
                var (asked, error) = await FillFromBackupAsync(instrument, stillMissing, ct);
                backupAsked |= asked;
                backupError ??= error;
                fixedPoints.AddRange(stillMissing.Where(f => f.Volume is null)); // uzupełnione - bez wolumenu
            }

            if (fixedPoints.Count > 0)
            {
                logger.LogInformation("Przegląd historii {Symbol}: uzupełniono {Count} dni bez notowań", instrument.QuoteSymbol, fixedPoints.Count);
                yield return new HistoryFetchResult(instrument, from, fixedPoints.Select(ToBar).ToList(), 0, []);
            }

            await Task.Delay(HistoryRequestPause, ct);
        }

        await RecordBackupHistoryAsync(backupAsked, backupError, ct);
    }

    /// <summary>
    /// Zapychacz Yahoo: dzień bez transakcji (wolumen 0) z otwarciem, maksimum i minimum równymi zamknięciu - tak Yahoo wypełnia dni, z których
    /// nie ma danych (cena z poprzedniej sesji; np. PZU w październiku 2026). Zapychaczem jest tylko wtedy, gdy zamknięcie powtarza poprzednie.
    /// </summary>
    public static bool IsFiller(PricePoint point, decimal? previousClose) =>
        point.Volume == 0 && previousClose == point.Close
        && (point.Open ?? point.Close) == point.Close && (point.High ?? point.Close) == point.Close && (point.Low ?? point.Close) == point.Close;

    private static bool CanHaveFillers(Instrument instrument) => instrument.Type is InstrumentType.Stock or InstrumentType.Etf;

    private static bool CanUseBackupHistory(Instrument instrument) =>
        instrument.Type == InstrumentType.Crypto || instrument.Isin is { Length: 12 } && instrument.Type is InstrumentType.Stock or InstrumentType.Etf;

    /// <summary>Zapychacze w notowaniach (od najstarszego) - dni, które trzeba uzupełnić.</summary>
    private static List<PricePoint> Fillers(IReadOnlyList<PricePoint> ordered)
    {
        var fillers = new List<PricePoint>();
        for (var i = 1; i < ordered.Count; i++)
        {
            if (IsFiller(ordered[i], ordered[i - 1].Close))
            {
                fillers.Add(ordered[i]);
            }
        }

        return fillers;
    }

    /// <summary>Wynik pobrania historii waloru i stan źródeł do przebiegu: dostawca chwilowo niedostępny, jego błąd, czy pytano zapas i jego błąd.</summary>
    private sealed record HistoryFetch(HistoryFetchResult Result, bool ProviderDown = false, Exception? Error = null, bool BackupAsked = false,
        Exception? BackupError = null);

    /// <summary>
    /// Historia waloru od dostawcy podstawowego, a po jego błędzie, pustej odpowiedzi albo przy niedziałającym dostawcy (<paramref name="skipPrimary"/>)
    /// - dzienne zamknięcia ze źródła zapasowego (Eulerpool) za dni po pobranej historii. <paramref name="allowBackup"/> false - zapas w tym
    /// przebiegu już zawiódł.
    /// </summary>
    private async Task<HistoryFetch> FetchHistoryAsync(Instrument instrument, DateOnly start, bool skipPrimary, bool allowBackup, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(instrument.QuoteSymbol))
        {
            return new HistoryFetch(HistoryFetchResult.Empty(instrument, start));
        }

        var today = clock.Today;
        // Bez tego walor bez historii w źródle byłby odpytywany o 10 lat notowań w każdym cyklu odświeżania i przy każdym wykresie.
        var key = (instrument.Id, instrument.QuoteSymbol!);
        var primaryWaits = HistoryRetryAt.TryGetValue(key, out var retryAt) && clock.UtcNow < retryAt;
        if (primaryWaits && !skipPrimary)
        {
            return new HistoryFetch(HistoryFetchResult.Empty(instrument, start));
        }

        IReadOnlyList<PriceBar>? bars = null;
        Exception? error = null;
        var providerDown = false;
        if (!skipPrimary)
        {
            try
            {
                bars = await quotes.GetHistoryAsync(instrument.QuoteSymbol!, start, today, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Chwilowa awaria dostawcy nie blokuje wykresu waloru na pół dnia - tylko błąd dotyczący samego waloru.
                logger.LogWarning(ex, "Nie udało się pobrać historii {Symbol}", instrument.QuoteSymbol);
                providerDown = SourceErrors.ProviderUnavailable(ex);
                HistoryRetryAt[key] = clock.UtcNow + (providerDown ? FailedHistoryRetry : EmptyHistoryRetry);
                error = ex;
            }
        }

        if (bars is { Count: > 0 })
        {
            HistoryRetryAt.TryRemove(key, out _);
            var (points, fillerBackupAsked, fillerBackupError) = await WithoutFillersAsync(instrument, bars, allowBackup, ct);
            return new HistoryFetch(new HistoryFetchResult(instrument, start, points.Select(ToBar).ToList(), bars.Count, []),
                BackupAsked: fillerBackupAsked, BackupError: fillerBackupError);
        }

        if (bars is not null)
        {
            HistoryRetryAt[key] = clock.UtcNow + EmptyHistoryRetry;
        }

        // Zapas: zamknięcia dni po pobranej historii (wcześniejsze dni mają już pełne świece od dostawcy podstawowego).
        IReadOnlyList<BarDto> gap = [];
        var backupAsked = false;
        Exception? backupError = null;
        if (allowBackup && CanUseBackupHistory(instrument) && !instrument.IsLikelyDelisted(clock.UtcNow)
            && !(BackupHistoryAt.TryGetValue(instrument.Id, out var askedAt) && clock.UtcNow - askedAt < BackupHistoryRetry)
            && await backupData.IsEnabledAsync(ct))
        {
            BackupHistoryAt[instrument.Id] = clock.UtcNow;
            var callsBefore = backupData.NetworkCalls;
            try
            {
                var backupBars = await backupData.GetHistoryAsync(instrument, start, today, ct);
                // Jednostka jak w walorze: ostatnie zamknięcie blisko kursu odniesienia - inaczej cała historia odrzucona (Eulerpool podaje
                // bywa notowania z Londynu w pensach jako funty, Opis.txt pkt 84; zły dzień zostałby w historii na stałe).
                decimal? reference = backupBars.Count > 0 && (await ReferencePricesAsync([instrument], ct)).TryGetValue(instrument.Id, out var r) ? r : null;
                if (backupBars.Count > 0 && !IsPlausibleBackupPrice(reference, backupBars.MaxBy(b => b.Date)!.Close))
                {
                    logger.LogWarning("{Source}: historia {Symbol} odrzucona - ostatnie zamknięcie {Close} za daleko od kursu odniesienia {Reference}",
                        backupData.Name, instrument.QuoteSymbol, backupBars.MaxBy(b => b.Date)!.Close, reference);
                    backupBars = [];
                }

                gap = backupBars.Where(b => instrument.HistoryLoadedUntil is not { } until || b.Date > until)
                    .Select(b => new BarDto(b.Date, b.Close)).ToList();
                backupAsked = backupData.NetworkCalls > callsBefore;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Nie udało się pobrać historii {Symbol} z {Source}", instrument.QuoteSymbol, backupData.Name);
                BackupHistoryAt.TryRemove(instrument.Id, out _); // walor nie jest winny - kolejna próba w następnym przebiegu
                backupError = ex;
            }
        }

        return new HistoryFetch(new HistoryFetchResult(instrument, start, [], 0, gap), providerDown, error, backupAsked, backupError);
    }

    /// <summary>
    /// Notowania z dostawcy do zapisu bez zapychaczy: dzień już zapisany z prawdziwym notowaniem (np. uzupełniony wcześniej) nie jest nadpisywany
    /// zapychaczem, a pozostałe zapychacze dostają zamknięcie ze źródła zapasowego (Eulerpool) - jako płaską świecę, bo źródło nie podaje
    /// otwarcia, maksimum i minimum. Bez źródła zapasowego zapychacz zostaje (jak dotąd) - naprawi go przegląd historii w zadaniu dziennym.
    /// </summary>
    private async Task<(List<PricePoint> Points, bool BackupAsked, Exception? BackupError)> WithoutFillersAsync(Instrument instrument,
        IReadOnlyList<PriceBar> bars, bool allowBackup, CancellationToken ct)
    {
        var points = bars.OrderBy(b => b.Date).Select(b => new PricePoint
        {
            InstrumentId = instrument.Id, Date = b.Date, Close = b.Close, Open = b.Open, High = b.High, Low = b.Low, Volume = b.Volume,
        }).ToList();
        // Bez płaskiej sesji bez obrotu w paczce nie ma czego sprawdzać (zwykły przypadek - bez odczytu bazy).
        if (!CanHaveFillers(instrument) || !points.Any(p => IsFiller(p, p.Close)))
        {
            return (points, false, null);
        }

        // Poprzednie zamknięcie pierwszego notowania paczki - z zapisanej historii (pobranie zaczyna się kilka dni przed końcem historii).
        var stored = (await prices.GetAsync(instrument.Id, points[0].Date.AddDays(-10), points[^1].Date, ct)).OrderBy(p => p.Date).ToList();
        var fillers = new List<PricePoint>();
        var previous = stored.LastOrDefault(p => p.Date < points[0].Date)?.Close;
        foreach (var point in points)
        {
            if (IsFiller(point, previous))
            {
                fillers.Add(point);
            }

            previous = point.Close;
        }

        if (fillers.Count == 0)
        {
            return (points, false, null);
        }

        var good = stored.Where(p => p.Date >= fillers[0].Date && !IsFiller(p, p.Close)).Select(p => p.Date).ToHashSet();
        points.RemoveAll(p => fillers.Contains(p) && good.Contains(p.Date));
        var (asked, error) = allowBackup ? await FillFromBackupAsync(instrument, fillers.Where(f => !good.Contains(f.Date)).ToList(), ct) : (false, null);
        return (points, asked, error);
    }

    /// <summary>Zamknięcia ze źródła zapasowego w miejsce zapychaczy (zmienia przekazane punkty); zwraca, czy pytano źródło i jego błąd.</summary>
    private async Task<(bool Asked, Exception? Error)> FillFromBackupAsync(Instrument instrument, IReadOnlyList<PricePoint> fillers, CancellationToken ct)
    {
        if (fillers.Count == 0 || !CanUseBackupHistory(instrument) || !await backupData.IsEnabledAsync(ct))
        {
            return (false, null);
        }

        var callsBefore = backupData.NetworkCalls;
        try
        {
            var closes = (await backupData.GetHistoryAsync(instrument, fillers.Min(f => f.Date), fillers.Max(f => f.Date), ct))
                .GroupBy(b => b.Date).ToDictionary(g => g.Key, g => g.Last().Close);
            foreach (var filler in fillers)
            {
                // Źródło zapasowe podaje samo zamknięcie: płaska świeca na tym poziomie (zapis łączy pola, więc puste zostawiłyby otwarcie
                // zapychacza), wolumen nieznany. Zamknięcie w innej jednostce (pensy jako funty) - zapychacz zostaje do kolejnej próby.
                if (closes.TryGetValue(filler.Date, out var close) && (filler.Close <= 0 || close / filler.Close is >= 0.5m and <= 2m))
                {
                    (filler.Close, filler.Open, filler.High, filler.Low, filler.Volume) = (close, close, close, close, null);
                }
            }

            return (backupData.NetworkCalls > callsBefore, null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Nie udało się uzupełnić dni bez notowań {Symbol} z {Source}", instrument.QuoteSymbol, backupData.Name);
            return (true, ex);
        }
    }

    /// <summary>Stan zapasowej historii w dzienniku źródeł: błąd - awaria, udane zapytanie - działa, bez zapytań - bez wpisu.</summary>
    private Task RecordBackupHistoryAsync(bool asked, Exception? error, CancellationToken ct) =>
        error is not null ? monitor.RecordFailureAsync(DataSource.BackupHistory, backupData.Name, DataSourceMonitor.Describe(error), ct)
        : asked ? monitor.RecordSuccessAsync(DataSource.BackupHistory, backupData.Name, ct)
        : Task.CompletedTask;

    private static BarDto ToBar(PricePoint p) => new(p.Date, p.Close, p.Open, p.High, p.Low, p.Volume);

    public async Task<IReadOnlyDictionary<Guid, ExtendedQuoteDto>> GetExtendedQuotesAsync(IReadOnlyList<Instrument> instruments, CancellationToken ct = default)
    {
        // Jedno zapytanie na walor - z przerwami, a po ograniczeniu ruchu albo awarii dostawcy koniec przebiegu.
        var found = new Dictionary<Guid, ExtendedQuoteDto>();
        foreach (var instrument in instruments)
        {
            try
            {
                if (await quotes.GetExtendedHoursQuoteAsync(instrument.QuoteSymbol!, ct) is { Price: > 0 } q)
                {
                    found[instrument.Id] = new ExtendedQuoteDto(q.Session.ToDto(), q.Price, MarketDataMapping.AsUtc(q.TimeUtc));
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Błąd pobierania notowań pozasesyjnych {Symbol}", instrument.QuoteSymbol);
                if (SourceErrors.ProviderUnavailable(ex))
                {
                    break; // ograniczenie ruchu albo awaria dostawcy - kolejne zapytania też by nie przeszły
                }
            }

            if (instrument != instruments[^1])
            {
                await Task.Delay(HistoryRequestPause, ct);
            }
        }

        return found;
    }

    public async Task<IReadOnlyDictionary<Guid, string>> GetSectorsAsync(IReadOnlyList<Instrument> instruments, CancellationToken ct = default)
    {
        var now = clock.UtcNow;
        var missing = instruments.Where(i => !string.IsNullOrWhiteSpace(i.QuoteSymbol) && !(SectorCheckedAt.TryGetValue(i.Id, out var at) && now - at < SectorRetry))
            .ToList();
        var found = new Dictionary<Guid, string>();
        var backupEnabled = missing.Count > 0 && await backupData.IsEnabledAsync(ct);
        var (primaryDown, backupAsked) = (false, false);
        Exception? backupError = null;
        foreach (var instrument in missing)
        {
            SectorCheckedAt[instrument.Id] = now;
            string? sector = null;
            if (!primaryDown)
            {
                try
                {
                    sector = (await quotes.GetProfileAsync(instrument.QuoteSymbol!, ct))?.Sector;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Błąd pobierania sektora {Symbol}", instrument.QuoteSymbol);
                    primaryDown = SourceErrors.ProviderUnavailable(ex);
                }
            }

            // Dostawca podstawowy nie zna sektora albo nie odpowiada - drugie źródło (Eulerpool, po ISIN), najwyżej raz na tydzień (pomija wycofane).
            if (string.IsNullOrWhiteSpace(sector) && backupEnabled && backupError is null && !instrument.IsLikelyDelisted(now)
                && !(BackupSectorCheckedAt.TryGetValue(instrument.Id, out var backupSectorAt) && now - backupSectorAt < BackupHistoryRetry))
            {
                BackupSectorCheckedAt[instrument.Id] = now;
                var callsBefore = backupData.NetworkCalls;
                try
                {
                    sector = (await backupData.GetProfileAsync(instrument, ct))?.Sector;
                    if (backupData.NetworkCalls > callsBefore)
                    {
                        backupAsked = true;
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Błąd pobierania sektora {Symbol} z {Source}", instrument.QuoteSymbol, backupData.Name);
                    BackupSectorCheckedAt.TryRemove(instrument.Id, out _);
                    backupError = ex;
                }
            }

            if (sector is { Length: > 0 })
            {
                found[instrument.Id] = sector;
            }
            else if (primaryDown && (!backupEnabled || backupError is not null))
            {
                SectorCheckedAt.TryRemove(instrument.Id, out _); // walor nie jest winny - pytanie w kolejnym przebiegu, nie za dobę
                break;
            }

            if (instrument != missing[^1] && !primaryDown)
            {
                await Task.Delay(HistoryRequestPause, ct);
            }
        }

        // Stan zapasowego źródła danych spółek: błąd - awaria, udane zapytanie - działa, bez zapytań - bez wpisu.
        if (backupError is not null)
        {
            await monitor.RecordFailureAsync(DataSource.BackupCompanyData, backupData.Name, DataSourceMonitor.Describe(backupError), ct);
        }
        else if (backupAsked)
        {
            await monitor.RecordSuccessAsync(DataSource.BackupCompanyData, backupData.Name, ct);
        }

        return found;
    }

    /// <summary>Wykres z ciągu dnia: własne źródło „przed Yahoo” z adresem wykresu, potem dostawca podstawowy, na końcu własne źródło jako zapas.</summary>
    public async Task<SourcedIntraday?> GetIntradayAsync(Instrument instrument, IntradaySpan span, CancellationToken ct = default)
    {
        if (await customQuotes.GetIntradayAsync(instrument, span, CustomQuotePlacement.BeforePrimary, ct) is { } own)
        {
            return own;
        }

        SourcedIntraday? primary = null;
        try
        {
            primary = (await quotes.GetIntradayAsync(instrument.QuoteSymbol!, span.ToRange(), ct))?.ToDto() is { } response ? new SourcedIntraday(response) : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Nie udało się pobrać notowań z dnia {Symbol}", instrument.QuoteSymbol);
        }

        return primary ?? await customQuotes.GetIntradayAsync(instrument, span, CustomQuotePlacement.Backup, ct);
    }

    public async Task<IReadOnlyList<SplitDto>?> GetSplitsAsync(Instrument instrument, DateOnly from, CancellationToken ct = default)
    {
        try
        {
            return (await quotes.GetSplitsAsync(instrument.QuoteSymbol!, from, ct)).Select(s => s.ToDto()).ToList();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Nie udało się pobrać splitów {Symbol}", instrument.QuoteSymbol);
        }

        // Źródło notowań nie odpowiada - podziały ze źródła zapasowego (Eulerpool, po ISIN).
        try
        {
            if (await backupData.GetSplitsAsync(instrument, from, ct) is { } splits)
            {
                return splits.Select(s => s.ToDto()).ToList();
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Nie udało się pobrać splitów {Symbol} z {Source}", instrument.QuoteSymbol, backupData.Name);
        }

        return null;
    }

    public Task<IReadOnlyList<SymbolSearchResult>> SearchAsync(string query, CancellationToken ct = default) => quotes.SearchAsync(query, ct);

    public async Task<QuoteResult?> LookupAsync(string quoteSymbol, CancellationToken ct = default) =>
        (await quotes.GetQuotesAsync([quoteSymbol], ct)) is { Count: > 0 } found ? found[0] : null;

    public async Task<IReadOnlyDictionary<Guid, CorporateEvents>> GetCorporateEventsAsync(IReadOnlyList<Instrument> instruments, CancellationToken ct = default)
    {
        var fetched = new Dictionary<Guid, CorporateEvents>();
        var (attempted, fromPrimary) = (0, 0);
        Exception? primaryError = null;
        var primaryLimited = false;
        var backupEnabled = await backupData.IsEnabledAsync(ct);
        var (backupAsked, backupLimited) = (false, false);
        Exception? backupError = null;
        foreach (var instrument in instruments)
        {
            ct.ThrowIfCancellationRequested();
            attempted++;
            CorporateEvents? events = null;
            if (primaryError is null && !primaryLimited)
            {
                try
                {
                    events = InInstrumentCurrency(await calendar.GetAsync(instrument.QuoteSymbol!, ct), instrument);
                    fromPrimary += events is null ? 0 : 1;
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    logger.LogInformation("Kalendarz spółek: limit zapytań u źródła - pozostałe walory w kolejnym przebiegu");
                    primaryLimited = true;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Kalendarz spółek: błąd źródła dla {Symbol}", instrument.QuoteSymbol);
                    primaryError = ex;
                }
            }

            // Źródło zapasowe (tylko akcje): czysto zapasowo po Yahoo - pytane tylko wtedy, gdy źródło podstawowe nie podało najbliższych
            // wyników albo ceny docelowej analityków (oszczędzanie miesięcznego limitu darmowego klucza Eulerpool).
            if (backupEnabled && backupError is null && !backupLimited && instrument.Type == InstrumentType.Stock && !instrument.IsLikelyDelisted(clock.UtcNow))
            {
                var callsBefore = backupData.NetworkCalls;
                try
                {
                    if (events?.HasEarnings(clock.Today) != true)
                    {
                        var extra = await backupData.GetEventsAsync(instrument, needDividends: events is not { Dividends.Count: > 0 }, ct);
                        if (extra is not null)
                        {
                            events = events?.Supplement(extra, clock.Today) ?? extra;
                        }
                    }

                    if (events?.HasAnalystTarget != true)
                    {
                        var consensus = await backupData.GetAnalystTargetAsync(instrument, ct);
                        if (consensus is not null)
                        {
                            events = WithBackupTargets(events, consensus, instrument);
                        }
                    }

                    // Sukces tylko po faktycznej odpowiedzi sieciowej (odczyt z cache albo brak ISIN nie może wysyłać „działa ponownie”).
                    if (backupData.NetworkCalls > callsBefore)
                    {
                        backupAsked = true;
                    }
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    backupLimited = true;
                    backupError = ex is ApiQuotaExhaustedException ? ex : null; // wyczerpany zapas klucza to awaria do zgłoszenia, chwilowy limit - nie
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Kalendarz spółek: błąd źródła zapasowego dla {Symbol}", instrument.QuoteSymbol);
                    backupError = ex;
                }
            }

            if (events is not null)
            {
                fetched[instrument.Id] = events;
            }

            // Żadne źródło już nie odpowiada - pozostałe walory w kolejnym przebiegu.
            if ((primaryError is not null || primaryLimited) && (!backupEnabled || backupError is not null || backupLimited))
            {
                break;
            }
        }

        // Stan źródła: choć jeden walor z danymi - działa. Kilka walorów pod rząd bez danych to awaria (źródło zwraca pusto, gdy przestało
        // odpowiadać po staremu); pojedynczy walor bez danych to zwykle papier, którego źródło nie zna.
        if (calendar.Name is { } name && attempted > 0)
        {
            if (primaryError is not null)
            {
                await monitor.RecordFailureAsync(DataSource.CompanyData, name, DataSourceMonitor.Describe(primaryError), ct);
            }
            else if (fromPrimary > 0)
            {
                await monitor.RecordSuccessAsync(DataSource.CompanyData, name, ct);
            }
            else if (attempted >= MinEventAttemptsForFailure && !primaryLimited)
            {
                await monitor.RecordFailureAsync(DataSource.CompanyData, name, $"brak danych dla żadnego z {attempted} walorów", ct);
            }
        }

        if (backupError is not null)
        {
            await monitor.RecordFailureAsync(DataSource.BackupCompanyData, backupData.Name, DataSourceMonitor.Describe(backupError), ct);
        }
        else if (backupAsked)
        {
            await monitor.RecordSuccessAsync(DataSource.BackupCompanyData, backupData.Name, ct);
        }

        return fetched;
    }

    public async Task<CorporateEvents?> GetCorporateEventsAsync(Instrument instrument, CancellationToken ct = default)
    {
        CorporateEvents? events = null;
        try
        {
            events = InInstrumentCurrency(await calendar.GetAsync(instrument.QuoteSymbol!, ct), instrument);
        }
        catch (HttpRequestException ex)
        {
            logger.LogInformation(ex, "Kalendarz spółek: brak danych dla {Symbol}", instrument.QuoteSymbol);
        }

        var backupEnabled = instrument.Type == InstrumentType.Stock && !instrument.IsLikelyDelisted(clock.UtcNow) && await backupData.IsEnabledAsync(ct);
        var backupBlocked = false;
        if (backupEnabled && events?.HasEarnings(clock.Today) != true)
        {
            try
            {
                if (await backupData.GetEventsAsync(instrument, needDividends: events is not { Dividends.Count: > 0 }, ct) is { } extra)
                {
                    events = events?.Supplement(extra, clock.Today) ?? extra;
                }
            }
            catch (Exception ex) when (ex is ApiKeyRejectedException or ApiQuotaExhaustedException)
            {
                backupBlocked = true;
                logger.LogInformation(ex, "Kalendarz spółek: klucz/limit {Source} niedostępny dla {Symbol}", backupData.Name, instrument.QuoteSymbol);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                logger.LogInformation(ex, "Kalendarz spółek: brak danych zapasowych dla {Symbol}", instrument.QuoteSymbol);
            }
        }

        if (backupEnabled && !backupBlocked && events?.HasAnalystTarget != true)
        {
            try
            {
                if (await backupData.GetAnalystTargetAsync(instrument, ct) is { } consensus)
                {
                    events = WithBackupTargets(events, consensus, instrument);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                logger.LogInformation(ex, "Kalendarz spółek: brak konsensusu analityków w {Source} dla {Symbol}", backupData.Name, instrument.QuoteSymbol);
            }
        }

        return events;
    }

    /// <summary>
    /// Cele analityków w obcej walucie (np. przekierowany symbol w USD dla waloru w PLN/EUR) są odrzucane - nie mieszamy walut na wykresie.
    /// </summary>
    private static CorporateEvents? InInstrumentCurrency(CorporateEvents? events, Instrument instrument) =>
        events is { AnalystTargetCurrency.Length: > 0 } && !events.AnalystTargetsIn(instrument.Currency) ? events.WithoutAnalystTargets() : events;

    /// <summary>
    /// Ceny docelowe analityków ze źródła zapasowego (Eulerpool) - używane wyłącznie wtedy, gdy źródło podstawowe (Yahoo) nie podało
    /// żadnego celu analityków (np. spółki z GPW albo awaria Yahoo).
    /// </summary>
    private CorporateEvents WithBackupTargets(CorporateEvents? events, AnalystTargetConsensus consensus, Instrument instrument)
    {
        var fromBackup = new CorporateEvents
        {
            AnalystTargetLow = consensus.Low,
            AnalystTargetMean = consensus.Price,
            AnalystTargetHigh = consensus.High,
            AnalystTargetSource = backupData.Name,
            AnalystTargetCurrency = instrument.Currency,
            AnalystTargetHistory = consensus.History ?? [],
            UpdatedAtUtc = clock.UtcNow,
        };
        return events?.WithoutAnalystTargets().Supplement(fromBackup, clock.Today) ?? fromBackup;
    }

    public Task<FundProfile?> GetFundProfileAsync(FundQuery fund, CancellationToken ct = default) => fundProfiles.GetAsync(fund, ct);

    public Task<IReadOnlyDictionary<string, decimal>?> GetFundCompositionAsync(Instrument instrument, CancellationToken ct = default) =>
        calendar.GetFundCompositionAsync(instrument.QuoteSymbol!, ct);

    public async Task<LogoResult?> FindLogoAsync(Instrument instrument, CancellationToken ct = default)
    {
        foreach (var logoSource in logoSources.OrderBy(s => s.Order))
        {
            try
            {
                if (await logoSource.TryFetchAsync(instrument, ct) is { Data.Length: > 0 } result)
                {
                    return result;
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Także przekroczony czas HttpClienta (TaskCanceledException) - próba kolejnego źródła, a w ostateczności awatar.
                logger.LogDebug(ex, "Źródło logo {Source} nie zwróciło ikony dla {Symbol}", logoSource.Name, instrument.Symbol);
            }
        }

        return null;
    }

    public Task<IReadOnlyDictionary<string, IReadOnlyList<IssuerInfo>>> FindIssuersByTickersAsync(string exchange, IReadOnlyCollection<string> tickers,
        CancellationToken ct = default) => registry.FindByTickersAsync(exchange, tickers, ct);

    public Task<IReadOnlyList<IssuerInfo>> FindIssuersByNameAsync(string name, CancellationToken ct = default) => registry.FindByNameAsync(name, ct);

    public Task<bool> HasInsightsAsync(CancellationToken ct = default) => insights.IsEnabledAsync(ct);

    public Task<SourceFetch<CompanyInsights>> GetCompanyInsightsAsync(string isin, string? quoteSymbol, CancellationToken ct = default) =>
        InsightsAsync(() => insights.GetCompanyInsightsAsync(isin, quoteSymbol, ct), ct);

    public Task<SourceFetch<MarketPulse>> GetMarketPulseAsync(DateOnly today, CancellationToken ct = default) =>
        InsightsAsync(() => insights.GetMarketPulseAsync(today, ct), ct);

    /// <summary>
    /// Pobranie analiz ze stanem w dzienniku źródeł: błąd któregokolwiek zapytania, odrzucony klucz albo wyczerpany limit - awaria,
    /// komplet odpowiedzi - źródło działa; bez klucza - bez zapytań i bez wpisu.
    /// </summary>
    private async Task<SourceFetch<T>> InsightsAsync<T>(Func<Task<SourceFetch<T>>> fetch, CancellationToken ct) where T : class
    {
        if (!await insights.IsEnabledAsync(ct))
        {
            return new SourceFetch<T>(null);
        }

        try
        {
            var result = await fetch();
            if (result.Error is { } error)
            {
                await monitor.RecordFailureAsync(DataSource.CompanyInsights, insights.Name, DataSourceMonitor.Describe(error), ct);
            }
            else
            {
                await monitor.RecordSuccessAsync(DataSource.CompanyInsights, insights.Name, ct);
            }

            return result;
        }
        catch (Exception ex) when (ex is ApiKeyRejectedException or ApiQuotaExhaustedException)
        {
            await monitor.RecordFailureAsync(DataSource.CompanyInsights, insights.Name, DataSourceMonitor.Describe(ex), ct);
            throw;
        }
    }

    /// <summary>
    /// Kurs z zapasowego źródła odbiegający od kursu odniesienia (<see cref="ReferencePrice"/>) o więcej niż ćwierć jest odrzucany - to zwykle
    /// inna giełda albo błąd jednostek u źródła (pensy zamiast funtów), a nie ruch ceny między dwoma odświeżeniami. Bez odniesienia - przyjęty.
    /// </summary>
    public static bool IsPlausibleBackupPrice(decimal? reference, decimal price) =>
        price > 0 && (reference is not > 0 || price / reference.Value is >= 0.75m and <= 1.33m);

    /// <summary>Dni zamknięć z historii do kursu odniesienia.</summary>
    private const int ReferenceDays = 30;

    /// <summary>Ostatni kurs odbiegający od mediany zamknięć więcej niż tyle razy to błąd jednostek, nie ruch ceny.</summary>
    private const decimal UnitErrorFactor = 5m;

    /// <summary>
    /// Kurs odniesienia do sprawdzania kursów z zapasu: ostatni kurs waloru, chyba że w walucie z jednostką podrzędną (funt, rand, szekel) odbiega
    /// od mediany zamknięć z historii mniej więcej o jej dzielnik (od połowy do dwukrotności) - to błąd jednostek przyjęty kiedyś jako kurs (pensy
    /// jako funty, Opis.txt pkt 84), a nie ruch ceny, i porównywanie z nim odrzucałoby każdy poprawny kurs; wtedy mediana. Duża zmiana w innej
    /// walucie (podział akcji 10:1, krach) to ruch ceny - zostaje ostatni kurs. Bez ostatniego kursu - mediana, bez obu - null.
    /// </summary>
    public static decimal? ReferencePrice(decimal? lastPrice, IReadOnlyCollection<decimal> recentCloses, string? currency)
    {
        var closes = recentCloses.Where(c => c > 0).Order().ToList();
        decimal? median = closes.Count == 0 ? null
            : closes.Count % 2 == 1 ? closes[closes.Count / 2] : (closes[closes.Count / 2 - 1] + closes[closes.Count / 2]) / 2;
        if (lastPrice is not > 0)
        {
            return median;
        }

        if (median is { } m && Currencies.MinorUnitDivisor(currency) is { } divisor)
        {
            var ratio = Math.Max(lastPrice.Value / m, m / lastPrice.Value);
            return ratio >= divisor / 2 && ratio <= divisor * 2 ? m : lastPrice;
        }

        return lastPrice;
    }

    /// <summary>Kurs w tej samej jednostce co odniesienie (najwyżej pięciokrotna różnica - nie pensy zamiast funtów); bez odniesienia - tak.</summary>
    public static bool IsSameUnit(decimal price, decimal? reference) =>
        price > 0 && (reference is not > 0 || price / reference.Value <= UnitErrorFactor && reference.Value / price <= UnitErrorFactor);

    /// <summary>Kursy odniesienia walorów (<see cref="ReferencePrice"/>) z zamknięć ostatnich <see cref="ReferenceDays"/> dni.</summary>
    private async Task<Dictionary<Guid, decimal>> ReferencePricesAsync(IReadOnlyList<Instrument> instruments, CancellationToken ct)
    {
        var recent = await prices.GetForInstrumentsAsync(instruments.Select(i => i.Id).ToList(), clock.Today.AddDays(-ReferenceDays), ct);
        var result = new Dictionary<Guid, decimal>();
        foreach (var instrument in instruments)
        {
            if (ReferencePrice(instrument.LastPrice, recent.TryGetValue(instrument.Id, out var points) ? points.Select(p => p.Close).ToList() : [], instrument.Currency)
                is { } reference)
            {
                result[instrument.Id] = reference;
            }
        }

        return result;
    }

    private static QuoteDto ToDto(QuoteResult q) => new(q.Price, q.PreviousClose, q.DayHigh, q.DayLow, q.Volume,
        q.MarketTimeUtc is { } time ? new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Utc)) : null);
}
