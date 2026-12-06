using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.Settings;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Application.DataService;

/// <summary>
/// Pamięć procesu dla własnych źródeł notowań: ostatni odczytany plik każdego źródła z chwilą pobrania, ostatnie sprawdzenia adresów
/// i sygnał budzenia zadania w tle po zmianie ustawień. Kursy nie trafiają do bazy - po ponownym uruchomieniu walory biorą kursy
/// od dostawcy podstawowego do pierwszego pobrania.
/// </summary>
public sealed class CustomQuoteCache
{
    private readonly ConcurrentDictionary<Guid, (CustomQuoteTable Table, DateTime FetchedUtc, string Url)> _tables = new();
    private readonly ConcurrentDictionary<string, DateTime> _checks = new(StringComparer.OrdinalIgnoreCase);
    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Pobrania i zapis stanu po kolei - zadanie w tle i „Sprawdź” administratora nie pytają źródła dwa razy naraz.</summary>
    internal SemaphoreSlim Gate { get; } = new(1, 1);

    internal bool TryGet(CustomQuoteSource source, out CustomQuoteTable table, out DateTime fetchedUtc)
    {
        if (_tables.TryGetValue(source.Id, out var entry) && entry.Url == source.Url)
        {
            (table, fetchedUtc) = (entry.Table, entry.FetchedUtc);
            return true;
        }

        (table, fetchedUtc) = (null!, default);
        return false;
    }

    internal void Set(CustomQuoteSource source, CustomQuoteTable table, DateTime fetchedUtc) => _tables[source.Id] = (table, fetchedUtc, source.Url);

    /// <summary>Plik bez zmian od poprzedniego pobrania - te same kursy są aktualne na chwilę <paramref name="fetchedUtc"/>.</summary>
    internal void Touch(CustomQuoteSource source, DateTime fetchedUtc)
    {
        if (_tables.TryGetValue(source.Id, out var entry))
        {
            _tables[source.Id] = entry with { FetchedUtc = fetchedUtc };
        }
    }

    internal void Forget(Guid sourceId)
    {
        _tables.TryRemove(sourceId, out _);
        ForgetIntraday(sourceId);
    }

    /// <summary>Najwięcej zapamiętanych wykresów z dnia (walory oglądane w ostatnich godzinach).</summary>
    private const int MaxIntradayEntries = 500;
    private readonly ConcurrentDictionary<(Guid Source, string Symbol, IntradaySpan Span), (IReadOnlyList<CustomCandle> Candles, DateTime FetchedUtc, bool Failed)> _intraday = new();

    /// <param name="failed">Zapamiętany błąd pobrania (pusta lista) - aktualny tylko kilka minut, a nie do następnej sesji jak „brak świec”.</param>
    internal bool TryGetIntraday(Guid sourceId, string symbol, IntradaySpan span, out IReadOnlyList<CustomCandle> candles, out DateTime fetchedUtc, out bool failed)
    {
        var found = _intraday.TryGetValue((sourceId, symbol.ToUpperInvariant(), span), out var entry);
        (candles, fetchedUtc, failed) = found ? (entry.Candles, entry.FetchedUtc, entry.Failed) : ([], default, false);
        return found;
    }

    /// <summary>Wykres z dnia (także pusty - bez ponownego pytania przez czas świeżości); przy przepełnieniu znikają najstarsze.</summary>
    internal void SetIntraday(Guid sourceId, string symbol, IntradaySpan span, IReadOnlyList<CustomCandle> candles, DateTime fetchedUtc, bool failed = false)
    {
        if (_intraday.Count >= MaxIntradayEntries)
        {
            foreach (var old in _intraday.OrderBy(e => e.Value.FetchedUtc).Take(_intraday.Count - MaxIntradayEntries + 1).Select(e => e.Key).ToList())
            {
                _intraday.TryRemove(old, out _);
            }
        }

        _intraday[(sourceId, symbol.ToUpperInvariant(), span)] = (candles, fetchedUtc, failed);
    }

    internal void ForgetIntraday(Guid sourceId)
    {
        foreach (var key in _intraday.Keys.Where(k => k.Source == sourceId).ToList())
        {
            _intraday.TryRemove(key, out _);
        }
    }

    /// <summary>„Sprawdź” jednego adresu najwyżej raz na <paramref name="interval"/> - kilka kliknięć nie obciąża serwera dostawcy.</summary>
    internal bool TryStartCheck(string url, DateTime nowUtc, TimeSpan interval)
    {
        var allowed = true;
        _checks.AddOrUpdate(url, nowUtc, (_, last) =>
        {
            allowed = nowUtc - last >= interval;
            return allowed ? nowUtc : last;
        });
        return allowed;
    }

    /// <summary>Budzi zadanie w tle (nowe albo zmienione źródło - bez czekania na koniec uśpienia).</summary>
    public void Wake() => Interlocked.Exchange(ref _wake, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    public async Task WaitAsync(TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            await _wake.Task.WaitAsync(timeout, ct);
        }
        catch (TimeoutException)
        {
        }
    }
}

/// <summary>Źródło na liście administratora: stan pobierania, czy kursy są w pamięci i aktualne, ilu walorom instalacji daje kurs.</summary>
public sealed record CustomQuoteSourceView(CustomQuoteSource Source, CustomQuoteSourceState State, bool HasData, bool Fresh, int Matched);

/// <summary>Wynik „Sprawdź”: odpowiedź źródła, liczba walorów instalacji z kursem w pliku i kilka przykładów.</summary>
public sealed record CustomQuoteCheck(CustomFeedResponse Response, int Matched, IReadOnlyList<CustomQuoteSample> Samples, CustomQuoteHistoryCheck? History = null)
{
    public CustomQuoteIntradayCheck? Intraday { get; init; }
}

/// <summary>Sprawdzenie adresu z datą na ostatni dzień sesji: odpowiedź, wiersze z czasem z tego dnia i walory programu z kursem z tego dnia.</summary>
public sealed record CustomQuoteHistoryCheck(DateOnly Day, CustomFeedResponse Response, int DayRows, int Matched);

/// <summary>Sprawdzenie adresu wykresu z dnia na przykładowym walorze: symbol, świece ostatniej sesji, jej dzień i błąd.</summary>
public sealed record CustomQuoteIntradayCheck(string Symbol, int Candles, DateOnly? Session, string? Error);

public sealed record CustomQuoteSample(string Symbol, decimal Price, string Currency);

/// <summary>Jedno źródło wykryte automatycznie na podanej stronie WWW (do wyboru przez administratora przed zapisem).</summary>
public sealed record DiscoveredQuoteSource(
    string Name,
    string Url,
    string Format,
    int Rows,
    int Matched,
    string? HistoryUrl,
    string? IntradayUrl,
    string? SampleSymbol,
    bool AlreadySaved);

/// <summary>Wynik jednorazowego wykrywania źródeł ze strony WWW: zweryfikowane źródła, powiązane domeny i liczba sprawdzonych stron.</summary>
public sealed record CustomQuoteDiscoveryResult(
    string SiteUrl,
    IReadOnlyList<DiscoveredQuoteSource> Sources,
    IReadOnlyList<string> RelatedSites,
    int PagesChecked,
    string? Error);

/// <summary>Kurs waloru z własnego źródła - wiersz pliku i nazwa źródła (pochodzenie notowania).</summary>
public sealed record CustomQuoteMatch(CustomQuoteRow Row, string SourceName);

/// <summary>
/// Własne źródła notowań (Opis.txt pkt 86): lista adresów administratora (ustawienie globalne <see cref="SettingKeys.CustomQuoteSources"/>), pobieranie
/// według harmonogramu (<see cref="CustomQuoteSchedule"/>; stan w <see cref="SettingKeys.CustomQuoteSourcesState"/>) i kursy dla walorów, które plik
/// zna: po ISIN albo po symbolu z przyrostkiem źródła, zawsze w walucie waloru. Program nie zna adresów żadnego dostawcy - po zmianie adresu
/// u dostawcy administrator poprawia go sam, a kolumny pliku rozpoznaje uniwersalny odczyt (<see cref="ICustomQuoteFeed"/>).
/// </summary>
public sealed class CustomQuoteSourceService(
    ISettingsRepository settings,
    IUserRepository users,
    IInstrumentRepository instruments,
    ITransactionRepository transactions,
    IWatchlistRepository watchlists,
    IPriceHistoryRepository prices,
    ICustomQuoteFeed feed,
    CustomQuoteCache cache,
    DataSourceMonitor monitor,
    AppEvents events,
    IAppClock clock,
    ILogger<CustomQuoteSourceService> logger)
{
    public const int MaxSources = 20;
    public const int MaxNameLength = 60;
    public const int MaxColumnLength = 100;
    /// <summary>„Sprawdź” jednego adresu najwyżej raz na tyle czasu.</summary>
    public static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);
    /// <summary>Najdłuższe uśpienie zadania w tle (zmiana ustawień budzi je od razu).</summary>
    public static readonly TimeSpan MaxSleep = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan MinSleep = TimeSpan.FromSeconds(5);
    /// <summary>Jak długo pamięta się błąd pobrania wykresu z dnia - potem kolejna próba (także po sesji).</summary>
    private static readonly TimeSpan FailedIntradayLifetime = TimeSpan.FromMinutes(5);
    private const int MaxSamples = 8;
    private const int MaxDiscoverySubpages = 16;
    private const int MaxDiscoveryCandidates = 20;
    private const int MaxNumberedVariants = 4;
    private const int MaxRelatedSites = 5;

    /// <summary>
    /// Jednorazowe, ogólne wykrywanie własnych źródeł notowań na podstawie adresu strony WWW podanego przez administratora.
    /// Program nie zna nazw ani adresów żadnego dostawcy: szuka na podanej stronie i jej podstronach notowań (w obrębie tej samej domeny)
    /// końcówek JSON/XLS/CSV/HTML oraz adresów wykresów świecowych, a każdego kandydata sprawdza istniejącym odczytem kursów i świec.
    /// </summary>
    public async Task<CustomQuoteDiscoveryResult> DiscoverAsync(Guid adminId, string siteUrl, string currency = "PLN", string symbolSuffix = ".WA",
        CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, adminId, ct);
        var normalized = CustomQuoteDiscovery.NormalizeSiteUrl(siteUrl);
        var validUrl = ValidateUrl(normalized);
        var normalizedCurrency = Currencies.Normalize(currency);
        if (normalizedCurrency.Length != 3 || !normalizedCurrency.All(char.IsAsciiLetterUpper))
        {
            throw new DomainException("Podaj walutę kursów jako trzyliterowy kod, np. PLN.");
        }

        var suffix = symbolSuffix?.Trim() ?? string.Empty;
        if (suffix.Length > 10 || suffix.Any(char.IsWhiteSpace))
        {
            throw new DomainException("Przyrostek symbolu to najwyżej 10 znaków bez spacji, np. .WA.");
        }

        var startUri = new Uri(validUrl);
        validUrl = startUri.AbsoluteUri;
        var hostKey = $"discover:{CustomQuoteDiscovery.StripWww(startUri.Host)}";
        if (!cache.TryStartCheck(hostKey, clock.UtcNow, CheckInterval))
        {
            throw new DomainException("Tę domenę przeszukiwano przed chwilą - spróbuj za minutę (ochrona serwera dostawcy przed częstymi zapytaniami).");
        }

        var existingUrls = (await GetSourcesAsync(ct)).Select(s => s.Url).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var allInstruments = await instruments.GetAllAsync(ct);

        CustomQuoteSource ProbeSource(string url, string? history = null, string? intraday = null) => new()
        {
            Name = "Wykrywanie",
            Url = url,
            Currency = normalizedCurrency,
            SymbolSuffix = suffix,
            HistoryUrl = history,
            IntradayUrl = intraday,
        };

        var rootPage = await feed.FetchPageAsync(validUrl, ct);
        var pagesChecked = 1;
        if (!rootPage.Ok || string.IsNullOrWhiteSpace(rootPage.Content))
        {
            // Możliwe, że podany adres to bezpośrednio plik binarny (XLS/XLSX) albo nie-HTML - sprawdźmy raz jako źródło kursów.
            var direct = await TryFetchProbeAsync(ProbeSource(validUrl), ct);
            if (direct.Status == CustomFeedStatus.Ok && direct.Table is { Rows.Count: > 0 } directTable)
            {
                var matched = Match(allInstruments, ProbeSource(validUrl), directTable);
                var sample = SampleSymbolOf(matched, directTable);
                return new CustomQuoteDiscoveryResult(validUrl,
                    [new DiscoveredQuoteSource(CustomQuoteDiscovery.SuggestName(validUrl, MaxNameLength), validUrl, directTable.Format, directTable.Rows.Count, matched.Count, null, null, sample, existingUrls.Contains(validUrl))],
                    [], pagesChecked, null);
            }

            return new CustomQuoteDiscoveryResult(validUrl, [], [], pagesChecked, rootPage.Error ?? "Nie udało się otworzyć podanej strony.");
        }

        var baseUri = Uri.TryCreate(rootPage.FinalUrl, UriKind.Absolute, out var finalUri) ? finalUri : startUri;
        if (!TryValidateSafeUrl(baseUri.AbsoluteUri))
        {
            return new CustomQuoteDiscoveryResult(validUrl, [], [], pagesChecked, "Przekierowanie prowadzi na niedozwolony adres.");
        }

        var rootText = rootPage.Content.TrimStart();
        // Jeśli podany adres sam zwrócił JSON albo CSV (nie HTML), sprawdź go od razu jako pojedynczy plik z kursami.
        if (!rootText.StartsWith('<'))
        {
            var direct = await TryFetchProbeAsync(ProbeSource(baseUri.AbsoluteUri), ct);
            if (direct.Status == CustomFeedStatus.Ok && direct.Table is { Rows.Count: > 0 } directTable)
            {
                var matched = Match(allInstruments, ProbeSource(baseUri.AbsoluteUri), directTable);
                var sample = SampleSymbolOf(matched, directTable);
                return new CustomQuoteDiscoveryResult(baseUri.AbsoluteUri,
                    [new DiscoveredQuoteSource(CustomQuoteDiscovery.SuggestName(baseUri.AbsoluteUri, MaxNameLength), baseUri.AbsoluteUri, directTable.Format, directTable.Rows.Count, matched.Count, null, null, sample, existingUrls.Contains(baseUri.AbsoluteUri))],
                    [], pagesChecked, null);
            }
        }

        var rootExtract = CustomQuoteDiscovery.ExtractFromPage(rootPage.Content, baseUri);
        var endpointSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var endpoints = new List<string>();
        var intradaySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var intradayCandidates = new List<string>();
        var symbolPageSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var symbolPageTemplates = new List<string>();
        var relatedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var relatedSites = new List<string>();
        var tablePages = new List<string>();

        void Absorb(PageDiscovery extract, string pageUrl)
        {
            foreach (var e in extract.QuoteEndpoints)
            {
                if (endpointSet.Add(e)) endpoints.Add(e);
            }

            foreach (var i in extract.IntradayTemplates)
            {
                if (intradaySet.Add(i)) intradayCandidates.Add(i);
            }

            foreach (var s in extract.SymbolPageTemplates)
            {
                if (symbolPageSet.Add(s)) symbolPageTemplates.Add(s);
            }

            foreach (var r in extract.RelatedSites)
            {
                if (relatedSites.Count < MaxRelatedSites && relatedSet.Add(r)) relatedSites.Add(r);
            }

            if (extract.HasHtmlTable)
            {
                tablePages.Add(pageUrl);
            }
        }

        Absorb(rootExtract, baseUri.AbsoluteUri);

        // Odwiedź do MaxDiscoverySubpages podstron notowań w obrębie tej samej domeny.
        var subpagesToVisit = rootExtract.Subpages
            .OrderBy(CustomQuoteDiscovery.SubpagePriority)
            .ThenBy(u => u, StringComparer.OrdinalIgnoreCase)
            .Take(MaxDiscoverySubpages)
            .ToList();

        foreach (var subUrl in subpagesToVisit)
        {
            if (ct.IsCancellationRequested) break;
            if (!TryValidateSafeUrl(subUrl)) continue;
            var subPage = await feed.FetchPageAsync(subUrl, ct);
            pagesChecked++;
            if (!subPage.Ok || string.IsNullOrWhiteSpace(subPage.Content)) continue;
            var subUri = Uri.TryCreate(subPage.FinalUrl, UriKind.Absolute, out var fu) ? fu : new Uri(subUrl);
            if (!CustomQuoteDiscovery.IsSameSite(baseUri, subUri)) continue;
            Absorb(CustomQuoteDiscovery.ExtractFromPage(subPage.Content, subUri), subUri.AbsoluteUri);
        }

        // Wybierz najciekawsze końcówki i sprawdź każdą naszym parserem tabel kursów.
        var orderedEndpoints = endpoints
            .OrderBy(CustomQuoteDiscovery.EndpointPriority)
            .ThenBy(u => u, StringComparer.OrdinalIgnoreCase)
            .Take(MaxDiscoveryCandidates)
            .ToList();

        var verified = new List<(DiscoveredQuoteSource Source, CustomQuoteTable Table)>();
        var verifiedUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        async Task<(DiscoveredQuoteSource Source, CustomQuoteTable Table)?> VerifyEndpointAsync(string url)
        {
            if (!verifiedUrls.Add(url) || !TryValidateSafeUrl(url)) return null;
            var probe = ProbeSource(url);
            var response = await TryFetchProbeAsync(probe, ct);
            if (response.Status != CustomFeedStatus.Ok || response.Table is not { Rows.Count: > 0 } table) return null;
            var matched = Match(allInstruments, probe, table);
            var sample = SampleSymbolOf(matched, table);
            var item = new DiscoveredQuoteSource(
                CustomQuoteDiscovery.SuggestName(url, MaxNameLength), url, table.Format, table.Rows.Count, matched.Count,
                null, null, sample, existingUrls.Contains(url));
            return (item, table);
        }

        foreach (var url in orderedEndpoints)
        {
            if (ct.IsCancellationRequested || verified.Count >= MaxDiscoveryCandidates) break;
            var found = await VerifyEndpointAsync(url);
            if (found is null) continue;
            verified.Add(found.Value);

            // Jeśli plik ma numerowany parametr pobierania (=1) i brak na liście wariantu =2, grzecznie sprawdź kolejne zakładki (=2, =3…).
            if (CustomQuoteDiscovery.NumberedVariant(url, 2) is { } secondUrl && !endpointSet.Contains(secondUrl))
            {
                var firstSignature = TableSignature(found.Value.Table);
                var seenSignatures = new HashSet<string>(StringComparer.Ordinal) { firstSignature };
                for (var n = 2; n <= MaxNumberedVariants && verified.Count < MaxDiscoveryCandidates; n++)
                {
                    var variantUrl = CustomQuoteDiscovery.NumberedVariant(url, n);
                    if (variantUrl is null) break;
                    var variant = await VerifyEndpointAsync(variantUrl);
                    if (variant is null || !seenSignatures.Add(TableSignature(variant.Value.Table))) break;
                    verified.Add(variant.Value);
                }
            }
        }

        // Gdy nie znaleziono żadnych bezpośrednich plików danych (JSON/XLS/CSV), sprawdź podstrony z tabelami HTML.
        if (!verified.Any(v => !string.Equals(v.Source.Format, "HTML", StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var pageUrl in tablePages.Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(CustomQuoteDiscovery.SubpagePriority)
                .Take(12))
            {
                if (ct.IsCancellationRequested || verified.Count >= MaxDiscoveryCandidates) break;
                var found = await VerifyEndpointAsync(pageUrl);
                if (found is not null) verified.Add(found.Value);
            }
        }

        // Wykrywanie i weryfikacja adresu świec (wykres z dnia): TradingView UDF ma pierwszeństwo (obsługuje 1D i 1T).
        var firstSampleSymbol = verified.Select(v => v.Source.SampleSymbol).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
        if (firstSampleSymbol is not null && symbolPageTemplates.Count > 0 && intradayCandidates.Count == 0)
        {
            var symPageUrl = symbolPageTemplates[0].Replace("--symbol--", Uri.EscapeDataString(firstSampleSymbol), StringComparison.OrdinalIgnoreCase);
            if (TryValidateSafeUrl(symPageUrl))
            {
                var symPage = await feed.FetchPageAsync(symPageUrl, ct);
                pagesChecked++;
                if (symPage.Ok && !string.IsNullOrWhiteSpace(symPage.Content))
                {
                    var symUri = Uri.TryCreate(symPage.FinalUrl, UriKind.Absolute, out var su) ? su : new Uri(symPageUrl);
                    if (CustomQuoteDiscovery.IsSameSite(baseUri, symUri))
                    {
                        foreach (var i in CustomQuoteDiscovery.ExtractFromPage(symPage.Content, symUri).IntradayTemplates)
                        {
                            if (intradaySet.Add(i)) intradayCandidates.Add(i);
                        }
                    }
                }
            }
        }

        string? verifiedIntradayUrl = null;
        if (firstSampleSymbol is not null && intradayCandidates.Count > 0)
        {
            var orderedIntraday = intradayCandidates
                .OrderByDescending(u => u.Contains("{interwal}", StringComparison.OrdinalIgnoreCase))
                .ThenBy(u => u.Length)
                .ToList();
            foreach (var candidate in orderedIntraday)
            {
                if (ct.IsCancellationRequested) break;
                if (!CustomQuoteSchedule.HasSymbolPlaceholder(candidate)) continue;
                try
                {
                    ValidateUrl(CustomQuoteSchedule.IntradayUrlFor(candidate, firstSampleSymbol, CustomQuoteSchedule.DayCandleMinutes,
                        clock.UtcNow.AddDays(-6), clock.UtcNow));
                }
                catch (DomainException)
                {
                    continue;
                }

                try
                {
                    var intradayResp = await feed.FetchIntradayAsync(ProbeSource(verified[0].Source.Url, intraday: candidate), firstSampleSymbol, IntradaySpan.Day, ct);
                    if (intradayResp.Candles.Count > 0)
                    {
                        verifiedIntradayUrl = candidate;
                        break;
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogDebug(ex, "Wykrywanie świec nie powiodło się dla {Url}", candidate);
                }
            }
        }

        // Wykrywanie obsługi daty (?date={data}) - raz na wspólną grupę ścieżek API, tylko gdy plik ma kolumnę czasu.
        var lastSessionDay = CustomQuoteSchedule.SessionDaysBackwards(clock.Today.AddDays(-14), clock.Today.AddDays(-1)).First();
        var historyGroupSupported = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < verified.Count; i++)
        {
            var (src, table) = verified[i];
            string? historyUrl = null;
            if (table.Columns.ContainsKey(CustomQuoteField.Time) && CustomQuoteDiscovery.HistoryGroupKey(src.Url) is { } groupKey)
            {
                if (!historyGroupSupported.TryGetValue(groupKey, out var supported))
                {
                    var candidateHistory = src.Url + "?date={data}";
                    try
                    {
                        var dayResp = await feed.FetchDayAsync(ProbeSource(src.Url, history: candidateHistory), lastSessionDay, ct);
                        supported = dayResp.Status == CustomFeedStatus.Ok
                                    && dayResp.Table is { } dayTable
                                    && dayTable.Columns.ContainsKey(CustomQuoteField.Time)
                                    && dayTable.Rows.Any(r => r.TimeUtc is { } t && DateOnly.FromDateTime(clock.ToLocal(t)) == lastSessionDay);
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        logger.LogDebug(ex, "Sprawdzenie daty nie powiodło się dla {Url}", candidateHistory);
                        supported = false;
                    }

                    historyGroupSupported[groupKey] = supported;
                }

                if (supported)
                {
                    historyUrl = src.Url + "?date={data}";
                }
            }

            if (historyUrl is not null || verifiedIntradayUrl is not null)
            {
                verified[i] = (src with { HistoryUrl = historyUrl, IntradayUrl = verifiedIntradayUrl }, table);
            }
        }

        var finalList = verified.Select(v => v.Source)
            .OrderBy(s => s.AlreadySaved)
            .ThenByDescending(s => s.Matched)
            .ThenByDescending(s => s.Rows)
            .ToList();
        var error = finalList.Count == 0 ? "Nie znaleziono na tej stronie gotowych plików ani tabel z kursami." : null;
        return new CustomQuoteDiscoveryResult(baseUri.AbsoluteUri, finalList, relatedSites, pagesChecked, error);
    }

    private async Task<CustomFeedResponse> TryFetchProbeAsync(CustomQuoteSource probe, CancellationToken ct)
    {
        try
        {
            return await feed.FetchAsync(probe, null, null, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return new CustomFeedResponse(CustomFeedStatus.Failed, null, null, null, null, DataSourceMonitor.Describe(ex));
        }
    }

    private static string? SampleSymbolOf(Dictionary<Guid, CustomQuoteRow> matched, CustomQuoteTable table) =>
        matched.Values.Select(r => r.Ticker).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t))
        ?? table.Rows.Select(r => r.Ticker).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));

    /// <summary>Sygnatura składu tabeli (liczba wierszy + początkowe symbole/ISIN, bez zmiennego kursu) - wykrywa identyczne zakładki także w trakcie sesji.</summary>
    private static string TableSignature(CustomQuoteTable table) =>
        $"{table.Rows.Count}:{string.Join("|", table.Rows.Take(5).Select(r => $"{r.Ticker}:{r.Isin}"))}";

    private static bool TryValidateSafeUrl(string url)
    {
        try
        {
            ValidateUrl(url);
            return true;
        }
        catch (DomainException)
        {
            return false;
        }
    }

    public async Task<IReadOnlyList<CustomQuoteSource>> GetSourcesAsync(CancellationToken ct = default) =>
        await settings.GetAsync(SettingKeys.CustomQuoteSources, ct) is { Length: > 0 } json
            ? Read<List<CustomQuoteSource>>(json) ?? []
            : [];

    public async Task<IReadOnlyList<CustomQuoteSourceView>> GetViewsAsync(Guid adminId, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, adminId, ct);
        var sources = await GetSourcesAsync(ct);
        var states = await GetStatesAsync(ct);
        var all = sources.Count == 0 ? [] : await instruments.GetAllAsync(ct);
        var nowLocal = clock.LocalNow;
        return sources.Select(s =>
        {
            var hasData = cache.TryGet(s, out var table, out var fetchedUtc);
            return new CustomQuoteSourceView(s, states.GetValueOrDefault(s.Id) ?? new CustomQuoteSourceState(), hasData,
                hasData && CustomQuoteSchedule.IsFresh(s, clock.ToLocal(fetchedUtc), nowLocal), hasData ? Match(all, s, table).Count : 0);
        }).ToList();
    }

    /// <summary>
    /// Dodaje albo zmienia źródło; zmiana adresu zaczyna harmonogram i pamięć kursów od nowa, zmiana odczytu pliku (kolumny, waluta) - pamięć
    /// kursów i zapytanie bez warunku, a zmiana harmonogramu - termin najbliższego pobrania i przerwę po błędach.
    /// </summary>
    public async Task<CustomQuoteSource> SaveAsync(Guid adminId, CustomQuoteSource source, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, adminId, ct);
        source = Validate(source);
        await cache.Gate.WaitAsync(ct);
        try
        {
            var list = (await GetSourcesAsync(ct)).ToList();
            var index = list.FindIndex(s => s.Id == source.Id);
            if (index < 0 && list.Count >= MaxSources)
            {
                throw new DomainException($"Najwyżej {MaxSources} własnych źródeł notowań.");
            }

            if (index < 0 || list[index].Url != source.Url)
            {
                cache.Forget(source.Id);
                var states = await GetStatesAsync(ct);
                states.Remove(source.Id);
                await SaveStatesAsync(states, ct);
            }
            else
            {
                if (list[index].IntradayUrl != source.IntradayUrl)
                {
                    cache.ForgetIntraday(source.Id);
                }

                var (old, readingChanged) = (list[index], list[index].Columns != source.Columns || list[index].Currency != source.Currency);
                var scheduleChanged = old.IntervalMinutes != source.IntervalMinutes || old.SessionOnly != source.SessionOnly || old.SessionStart != source.SessionStart
                                      || old.SessionEnd != source.SessionEnd || old.Enabled != source.Enabled;
                if (readingChanged || scheduleChanged)
                {
                    if (readingChanged)
                    {
                        cache.Forget(source.Id); // kursy odczytane poprzednimi kolumnami; bez nich zapytanie bez warunku (304 oddałby stary odczyt)
                    }

                    var states = await GetStatesAsync(ct);
                    if (states.TryGetValue(source.Id, out var state))
                    {
                        states[source.Id] = state with
                        {
                            NextAttemptUtc = null, Failures = 0, ETag = readingChanged ? null : state.ETag, LastModified = readingChanged ? null : state.LastModified,
                        };
                        await SaveStatesAsync(states, ct);
                    }
                }
            }

            if (index >= 0 && list[index].Url == source.Url && list[index].HistoryUrl != source.HistoryUrl)
            {
                // Inny adres z datą - pobrane dni i błędy dotyczyły poprzedniego.
                var states = await GetStatesAsync(ct);
                if (states.TryGetValue(source.Id, out var state))
                {
                    states[source.Id] = state with
                    {
                        HistoryDone = [], HistoryFailures = 0, HistoryLastError = null, HistoryNextAttemptUtc = null, HistoryLastSuccessUtc = null, HistoryPoints = 0,
                    };
                    await SaveStatesAsync(states, ct);
                }
            }

            if (index < 0)
            {
                list.Add(source);
            }
            else
            {
                list[index] = source;
            }

            await settings.SetAsync(SettingKeys.CustomQuoteSources, JsonSerializer.Serialize(list), ct);
        }
        finally
        {
            cache.Gate.Release();
        }

        cache.Wake();
        return source;
    }

    public async Task DeleteAsync(Guid adminId, Guid sourceId, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, adminId, ct);
        await cache.Gate.WaitAsync(ct);
        try
        {
            var list = (await GetSourcesAsync(ct)).Where(s => s.Id != sourceId).ToList();
            await settings.SetAsync(SettingKeys.CustomQuoteSources, JsonSerializer.Serialize(list), ct);
            var states = await GetStatesAsync(ct);
            states.Remove(sourceId);
            await SaveStatesAsync(states, ct);
            cache.Forget(sourceId);
        }
        finally
        {
            cache.Gate.Release();
        }

        cache.Wake(); // dziennik źródeł: awaria usuniętego źródła gaśnie przy najbliższym przebiegu zadania
    }

    /// <summary>
    /// Próbne pobranie przed zapisem albo po nim: rozpoznany format i kolumny, liczba walorów instalacji z kursem w pliku i przykłady. Jeden adres
    /// najwyżej raz na <see cref="CheckInterval"/>; pobranie zapisanego źródła (ten sam adres) liczy się jak zwykłe - kursy trafiają do pamięci.
    /// </summary>
    public async Task<CustomQuoteCheck> CheckAsync(Guid adminId, CustomQuoteSource source, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, adminId, ct);
        source = Validate(source with { Name = string.IsNullOrWhiteSpace(source.Name) ? "Źródło" : source.Name });
        if (!cache.TryStartCheck(source.Url, clock.UtcNow, CheckInterval))
        {
            throw new DomainException("Ten adres sprawdzano przed chwilą - spróbuj za minutę (ochrona serwera dostawcy przed częstymi zapytaniami).");
        }

        CustomFeedResponse response;
        await cache.Gate.WaitAsync(ct);
        try
        {
            // Źródło zapisane bez zmian w oknie - pobranie liczy się do jego stanu; ze zmianami (np. poprawione kolumny) - plik czytany ustawieniami z okna,
            // bez zapisu stanu i pamięci (zmiany jeszcze nie są zapisane).
            var saved = (await GetSourcesAsync(ct)).FirstOrDefault(s => s == source);
            if (saved is null)
            {
                response = await feed.FetchAsync(source, null, null, ct);
            }
            else
            {
                var states = await GetStatesAsync(ct);
                (response, states[saved.Id]) = await FetchAsync(saved, states.GetValueOrDefault(saved.Id) ?? new CustomQuoteSourceState(), conditional: false, ct);
                await SaveStatesAsync(states, ct);
            }
        }
        finally
        {
            cache.Gate.Release();
        }

        var all = await instruments.GetAllAsync(ct);
        var history = source.HistoryUrl is { Length: > 0 } ? await CheckHistoryAsync(source, all, ct) : null;
        if (response.Table is not { Rows.Count: > 0 } table)
        {
            return new CustomQuoteCheck(response, 0, [], history);
        }

        var matched = Match(all, source, table);
        var byId = all.ToDictionary(i => i.Id);
        var samples = matched.Select(m => new CustomQuoteSample(byId[m.Key].QuoteSymbol ?? byId[m.Key].Symbol, m.Value.Price, m.Value.Currency))
            .OrderBy(s => s.Symbol, StringComparer.OrdinalIgnoreCase).Take(MaxSamples).ToList();
        // Wykres z dnia na przykładzie: walor programu z pliku, a bez niego - pierwszy symbol z pliku.
        var sample = matched.Values.Select(r => r.Ticker).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t))
                     ?? table.Rows.Select(r => r.Ticker).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
        var intraday = source.IntradayUrl is { Length: > 0 } && sample is not null ? await CheckIntradayAsync(source, sample, ct) : null;
        return new CustomQuoteCheck(response, matched.Count, samples, history) { Intraday = intraday };
    }

    /// <summary>Adres wykresu z dnia na przykładowym symbolu - świece ostatniej sesji (jedno zapytanie, raz na minutę na adres).</summary>
    private async Task<CustomQuoteIntradayCheck> CheckIntradayAsync(CustomQuoteSource source, string symbol, CancellationToken ct)
    {
        if (!cache.TryStartCheck($"wykres:{source.IntradayUrl}:{symbol}", clock.UtcNow, CheckInterval))
        {
            return new CustomQuoteIntradayCheck(symbol, 0, null, "adres wykresu sprawdzano przed chwilą - spróbuj za minutę");
        }

        CustomIntradayResponse response;
        try
        {
            response = await feed.FetchIntradayAsync(source, symbol, IntradaySpan.Day, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            response = new CustomIntradayResponse([], DataSourceMonitor.Describe(ex));
        }

        var session = response.Candles.Select(c => DateOnly.FromDateTime(clock.ToLocal(c.TimeUtc))).DefaultIfEmpty().Max();
        return new CustomQuoteIntradayCheck(symbol, response.Candles.Count(c => DateOnly.FromDateTime(clock.ToLocal(c.TimeUtc)) == session),
            response.Candles.Count > 0 ? session : null, response.Error ?? (response.Candles.Count == 0 ? "brak świec w odpowiedzi" : null));
    }

    /// <summary>
    /// Wykres z ciągu dnia waloru („1D” - ostatnia sesja co 5 minut, „1T” - 5 sesji co 30 minut) ze źródeł w danym miejscu kolejności, które mają
    /// adres wykresu i znają walor. Pobierany dopiero przy oglądaniu waloru i pamiętany (<see cref="CustomQuoteSchedule.IsIntradayFresh"/>) - także
    /// pusty, żeby serwer nie dostawał zapytań przy każdym odświeżeniu strony. Null - żadne źródło nie dało świec.
    /// </summary>
    public async Task<SourcedIntraday?> GetIntradayAsync(Instrument instrument, IntradaySpan span, CustomQuotePlacement placement, CancellationToken ct = default)
    {
        var week = span == IntradaySpan.Week;
        var nowLocal = clock.LocalNow;
        foreach (var source in (await GetSourcesAsync(ct)).Where(s => s.Enabled && s.Placement == placement && s.IntradayUrl is { Length: > 0 }))
        {
            if (SymbolIn(source, instrument) is not var (symbol, reference))
            {
                continue;
            }

            IReadOnlyList<CustomCandle> candles;
            if (cache.TryGetIntraday(source.Id, symbol, span, out var cached, out var fetchedUtc, out var failed)
                && (failed ? clock.UtcNow - fetchedUtc < FailedIntradayLifetime : CustomQuoteSchedule.IsIntradayFresh(source, week, clock.ToLocal(fetchedUtc), nowLocal)))
            {
                candles = cached;
            }
            else
            {
                CustomIntradayResponse response;
                try
                {
                    response = await feed.FetchIntradayAsync(source, symbol, span, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    response = new CustomIntradayResponse([], DataSourceMonitor.Describe(ex));
                }

                if (response.Error is not null)
                {
                    logger.LogWarning("Własne źródło notowań {Source}, wykres z dnia {Symbol}: {Error}", source.Name, symbol, response.Error);
                }

                candles = response.Candles;
                cache.SetIntraday(source.Id, symbol, span, candles, clock.UtcNow, failed: response.Error is not null);
            }

            if (ToIntraday(candles, week, instrument, reference) is { } result)
            {
                return new SourcedIntraday(result, source.Name, week ? 15 : 5);
            }
        }

        return null;
    }

    /// <summary>
    /// Symbol waloru w źródle: z ostatniego pliku (dopasowanie po ISIN albo symbolu - także kurs odniesienia), a bez pliku w pamięci - symbol notowań
    /// bez przyrostka źródła, gdy waluta waloru to waluta źródła; null - źródło waloru nie zna.
    /// </summary>
    private (string Symbol, decimal? Reference)? SymbolIn(CustomQuoteSource source, Instrument instrument)
    {
        if (cache.TryGet(source, out var table, out _))
        {
            return Match([instrument], source, table).TryGetValue(instrument.Id, out var row) && row.Ticker is { Length: > 0 } ticker
                ? (ticker, row.PreviousClose)
                : null;
        }

        var suffix = source.SymbolSuffix.Trim();
        if (!IsQuotedBySources(instrument) || instrument.QuoteSymbol is not { Length: > 0 } quoteSymbol
            || Currencies.Normalize(instrument.Currency) != Currencies.Normalize(source.Currency))
        {
            return null;
        }

        return suffix.Length == 0 ? (quoteSymbol, null)
            : quoteSymbol.Length > suffix.Length && quoteSymbol.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? (quoteSymbol[..^suffix.Length], null)
            : null;
    }

    /// <summary>
    /// Świece → wykres: ostatnia sesja („1D”) albo 5 ostatnich („1T”) według dni w czasie polskim; poprzednie zamknięcie - ostatnia świeca przed nimi,
    /// a bez niej (tylko „1D”) kurs odniesienia z pliku albo poprzednie zamknięcie waloru.
    /// </summary>
    private IntradayResponse? ToIntraday(IReadOnlyList<CustomCandle> candles, bool week, Instrument instrument, decimal? reference)
    {
        if (candles.Count == 0)
        {
            return null;
        }

        DateOnly Day(CustomCandle candle) => DateOnly.FromDateTime(clock.ToLocal(candle.TimeUtc));
        var days = candles.Select(Day).Distinct().OrderDescending().Take(week ? 5 : 1).ToHashSet();
        var first = days.Min();
        // Obligacja z Catalyst: świece w procentach nominału - jak kursy z pliku, w cenie jednej sztuki.
        var k = instrument.PercentOfNominalFactor ?? 1m;
        var points = candles.Where(c => days.Contains(Day(c)))
            .Select(c => new IntradayPointDto(new DateTimeOffset(DateTime.SpecifyKind(c.TimeUtc, DateTimeKind.Utc)), c.Close * k, null, c.Open * k, c.High * k,
                c.Low * k))
            .ToList();
        // Wykres w innej jednostce niż kurs waloru (pensy zamiast funtów, inny papier pod tym symbolem) - bez wykresu z tego źródła.
        if (!LocalMarketDataSource.IsSameUnit(points[^1].Price, instrument.LastPrice))
        {
            logger.LogWarning("Wykres z dnia {Symbol} odrzucony - kurs {Price} w innej jednostce niż kurs waloru {Last}", instrument.QuoteSymbol,
                points[^1].Price, instrument.LastPrice);
            return null;
        }

        var before = candles.LastOrDefault(c => Day(c) < first)?.Close * k;
        return new IntradayResponse(points, before ?? (week ? null : reference ?? instrument.PreviousClose), Currencies.Normalize(instrument.Currency), first);
    }

    /// <summary>Adres z datą na ostatni dzień sesji przed dziś - czy plik ma kursy z tego dnia (jedno zapytanie, raz na minutę na adres).</summary>
    private async Task<CustomQuoteHistoryCheck> CheckHistoryAsync(CustomQuoteSource source, IReadOnlyList<Instrument> all, CancellationToken ct)
    {
        var day = CustomQuoteSchedule.SessionDaysBackwards(clock.Today.AddDays(-14), clock.Today.AddDays(-1)).First();
        if (!cache.TryStartCheck(CustomQuoteSchedule.HistoryUrlFor(source.HistoryUrl!, day), clock.UtcNow, CheckInterval))
        {
            return new CustomQuoteHistoryCheck(day, new CustomFeedResponse(CustomFeedStatus.Failed, null, null, null, null,
                "adres z datą sprawdzano przed chwilą - spróbuj za minutę"), 0, 0);
        }

        CustomFeedResponse response;
        try
        {
            response = await feed.FetchDayAsync(source, day, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            response = new CustomFeedResponse(CustomFeedStatus.Failed, null, null, null, null, DataSourceMonitor.Describe(ex));
        }

        if (response.Table is not { } table || !table.Columns.ContainsKey(CustomQuoteField.Time))
        {
            return new CustomQuoteHistoryCheck(day, response, 0, 0);
        }

        var rows = table.Rows.Where(r => r.TimeUtc is { } t && DateOnly.FromDateTime(clock.ToLocal(t)) == day).ToList();
        return new CustomQuoteHistoryCheck(day, response, rows.Count, Match(all, source, table with { Rows = rows }).Count);
    }

    /// <summary>
    /// Zadanie w tle: pobiera źródła, którym minął termin (w oknie sesji), zapisuje stan i dziennik źródeł. Wynik: czy przyszły nowe kursy
    /// (wtedy warto odświeżyć notowania) i jak długo spać do najbliższego terminu.
    /// </summary>
    public async Task<(bool Updated, TimeSpan Sleep)> RunDueAsync(CancellationToken ct = default)
    {
        var (updated, historyWritten) = (false, 0);
        var nowLocal = clock.LocalNow;
        var wake = nowLocal + MaxSleep;
        await cache.Gate.WaitAsync(ct);
        try
        {
            var sources = (await GetSourcesAsync(ct)).Where(s => s.Enabled).ToList();
            var states = await GetStatesAsync(ct);
            var asked = false;
            var changed = false;
            foreach (var source in sources)
            {
                var state = states.GetValueOrDefault(source.Id) ?? new CustomQuoteSourceState();
                var due = Due(source, state.NextAttemptUtc, nowLocal, out var moved);
                if (moved)
                {
                    (state, changed) = (state with { NextAttemptUtc = clock.ToUtc(due) }, true);
                }

                if (due <= nowLocal)
                {
                    CustomFeedResponse response;
                    (response, state) = await FetchAsync(source, state, conditional: true, ct);
                    (changed, asked, updated) = (true, true, updated || response.Status == CustomFeedStatus.Ok);
                    due = clock.ToLocal(state.NextAttemptUtc!.Value);
                }

                wake = due < wake ? due : wake;
                if (source.HistoryUrl is { Length: > 0 })
                {
                    // Dni z przeszłości - osobny harmonogram (ten sam odstęp, okno i losowe opóźnienie): najwyżej jedno zapytanie o dzień na odstęp.
                    var historyDue = Due(source, state.HistoryNextAttemptUtc, nowLocal, out var historyMoved);
                    if (historyDue <= nowLocal)
                    {
                        if (cache.TryGet(source, out var table, out _))
                        {
                            (state, var written) = await FillHistoryAsync(source, state, table, ct);
                            (historyWritten, asked) = (historyWritten + written, true);
                        }
                        else
                        {
                            // Bez bieżącego pliku nie wiadomo, które walory źródło zna - po najbliższym pobraniu kursów.
                            state = state with { HistoryNextAttemptUtc = state.NextAttemptUtc!.Value.AddMinutes(1) };
                        }

                        (historyDue, changed) = (clock.ToLocal(state.HistoryNextAttemptUtc!.Value), true);
                    }
                    else if (historyMoved)
                    {
                        (state, changed) = (state with { HistoryNextAttemptUtc = clock.ToUtc(historyDue) }, true);
                    }

                    wake = historyDue < wake ? historyDue : wake;
                }

                states[source.Id] = state;
            }

            if (changed)
            {
                foreach (var stale in states.Keys.Where(id => sources.All(s => s.Id != id)).ToList())
                {
                    states.Remove(stale);
                }

                await SaveStatesAsync(states, ct);
            }

            if (asked)
            {
                await RecordHealthAsync(sources, states, ct);
            }
            else if (!sources.Any(s => states.GetValueOrDefault(s.Id) is { } st && (st.Failures > 0 || st.HistoryFailures > 0))
                     && (await monitor.GetAsync(ct)).Sources.Any(s => s.Source == DataSource.CustomQuotes && s.State.IsFailing))
            {
                // Źródło z błędem usunięte albo wyłączone - awaria w dzienniku nie trwa bez końca (i nie budzi powiadomień).
                await monitor.RecordSuccessAsync(DataSource.CustomQuotes, "brak źródeł z błędem", ct);
            }
        }
        finally
        {
            cache.Gate.Release();
        }

        if (historyWritten > 0)
        {
            events.RaiseMarketDataUpdated(quotesOnly: true); // wykresy i wyceny z przeszłości z nowymi dniami
        }

        var sleep = wake - nowLocal;
        return (updated, sleep < MinSleep ? MinSleep : sleep > MaxSleep ? MaxSleep : sleep);
    }

    /// <summary>
    /// Termin zapytania: zapisany - bez zmian; brak (nowe źródło), miniony poza oknem albo dawno miniony (start programu po przerwie - wiele instalacji
    /// naraz po awarii zasilania) - początek najbliższego okna z losowym opóźnieniem (<paramref name="moved"/>).
    /// </summary>
    private DateTime Due(CustomQuoteSource source, DateTime? nextUtc, DateTime nowLocal, out bool moved)
    {
        if (nextUtc is { } utc && clock.ToLocal(utc) is var next
            && !(next <= nowLocal && (!CustomQuoteSchedule.InWindow(source, nowLocal) || nowLocal - next > TimeSpan.FromMinutes(CustomQuoteSchedule.Interval(source)))))
        {
            moved = false;
            return next;
        }

        moved = true;
        return CustomQuoteSchedule.NextWindowStart(source, nowLocal) + TimeSpan.FromSeconds(Random.Shared.Next(0, CustomQuoteSchedule.MaxJitterSeconds + 1));
    }

    /// <summary>
    /// Jeden dzień z przeszłości: najnowszy dzień sesji z okresu źródła, którego brakuje w historii któregoś używanego albo obserwowanego waloru znanego
    /// źródłu i o który jeszcze nie pytano. Do historii trafiają tylko wiersze z czasem z tego dnia (serwer, który pominie datę, nie wpisze dzisiejszych
    /// kursów pod datą z przeszłości) i tylko walorom bez notowania z tego dnia, a kurs w innej jednostce niż historia waloru jest pomijany.
    /// </summary>
    private async Task<(CustomQuoteSourceState State, int Written)> FillHistoryAsync(CustomQuoteSource source, CustomQuoteSourceState state,
        CustomQuoteTable current, CancellationToken ct)
    {
        var attemptUtc = clock.UtcNow;
        var today = clock.Today;
        var from = today.AddDays(-Math.Clamp(source.HistoryDays, 1, CustomQuoteSchedule.MaxHistoryDays));
        DateTime Next(int failures, TimeSpan? retryAfter) => clock.ToUtc(CustomQuoteSchedule.NextAttempt(source, clock.ToLocal(attemptUtc), failures, retryAfter,
            Random.Shared.Next(0, CustomQuoteSchedule.MaxJitterSeconds + 1)));

        var used = (await transactions.GetInstrumentIdsInUseAsync(ct)).Concat(await watchlists.GetWatchedInstrumentIdsAsync(ct)).ToHashSet();
        var known = Match(await instruments.GetByIdsAsync(used.ToList(), ct), source, current).Keys.ToList();
        var history = known.Count == 0 ? new Dictionary<Guid, IReadOnlyList<PricePoint>>() : await prices.GetForInstrumentsAsync(known, from, ct);
        var days = history.ToDictionary(h => h.Key, h => h.Value.Select(p => p.Date).ToHashSet());
        bool Lacks(Guid id, DateOnly day) => !days.TryGetValue(id, out var have) || !have.Contains(day);
        var sessionDays = CustomQuoteSchedule.SessionDaysBackwards(from, today.AddDays(-1)).ToList();
        // Nowy walor z luką: dni z listy pobranych pobierano bez niego - przegląd od nowa (dni bez luk żadnego waloru i tak nie kosztują zapytania).
        var newcomers = known.Except(state.HistoryKnown).ToList();
        if (newcomers.Any(id => sessionDays.Any(d => Lacks(id, d))))
        {
            state = state with { HistoryDone = [], HistoryKnown = known };
        }

        var done = state.HistoryDone.ToHashSet();
        var missing = sessionDays.FirstOrDefault(d => !done.Contains(d) && known.Any(id => Lacks(id, d)));
        if (missing == default)
        {
            return (state with { HistoryNextAttemptUtc = Next(0, null), HistoryKnown = known }, 0); // bez luk - bez zapytania
        }

        CustomFeedResponse response;
        try
        {
            response = await feed.FetchDayAsync(source, missing, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            response = new CustomFeedResponse(CustomFeedStatus.Failed, null, null, null, null, DataSourceMonitor.Describe(ex));
        }

        var error = response.Status != CustomFeedStatus.Ok ? response.Error
            : !response.Table!.Columns.ContainsKey(CustomQuoteField.Time) ? "plik z datą nie ma kolumny czasu - nie da się sprawdzić, że kursy są z prośnego dnia"
            : null;
        var dayRows = error is null ? response.Table!.Rows.Where(r => r.TimeUtc is { } t && DateOnly.FromDateTime(clock.ToLocal(t)) == missing).ToList() : [];
        if (error is null && dayRows.Count == 0)
        {
            error = $"plik na {missing:dd.MM.yyyy} nie ma kursów z tego dnia (adres z datą pomija datę?)";
        }

        if (error is not null)
        {
            logger.LogWarning("Własne źródło notowań {Source}, historia {Day}: {Error}", source.Name, missing, error);
            var failures = state.HistoryFailures + 1;
            // Plik bez kursów z tego dnia drugi raz z rzędu (np. dzień bez sesji, którego nie zna kalendarz) - dzień odkładamy jako pobrany, żeby
            // nie blokował starszych luk; błąd zostaje widoczny przy źródle.
            var skipped = response.Status == CustomFeedStatus.Ok && dayRows.Count == 0 && state.HistoryLastError == error
                ? state.HistoryDone.Append(missing).Distinct().OrderDescending().Take(CustomQuoteSchedule.MaxHistoryDone).ToList()
                : state.HistoryDone;
            return (state with
            {
                HistoryFailures = failures, HistoryLastError = error, HistoryNextAttemptUtc = Next(failures, response.RetryAfter), HistoryDone = skipped,
            }, 0);
        }

        var lacking = (await instruments.GetByIdsAsync(known.Where(id => Lacks(id, missing)).ToList(), ct));
        var points = new List<PricePoint>();
        var byId = lacking.ToDictionary(i => i.Id);
        foreach (var (id, row) in Match(lacking, source, response.Table! with { Rows = dayRows }))
        {
            // Odniesienie: ostatni kurs waloru (po podziale akcji historia sprzed niego jest w innej skali), mediana historii - przy błędzie jednostek.
            var instrument = byId[id];
            var reference = LocalMarketDataSource.ReferencePrice(instrument.LastPrice, history.TryGetValue(id, out var bars) ? bars.Select(b => b.Close).ToList() : [],
                instrument.Currency);
            if (LocalMarketDataSource.IsSameUnit(row.Price, reference))
            {
                points.Add(new PricePoint
                {
                    InstrumentId = id, Date = missing, Close = row.Price, Open = row.Open, High = row.High, Low = row.Low, Volume = row.Volume,
                });
            }
        }

        if (points.Count > 0)
        {
            await prices.UpsertAsync(points, ct);
        }

        var doneDays = state.HistoryDone.Append(missing).Distinct().OrderDescending().Take(CustomQuoteSchedule.MaxHistoryDone).ToList();
        return (state with
        {
            HistoryDone = doneDays, HistoryFailures = 0, HistoryLastError = null, HistoryLastSuccessUtc = attemptUtc,
            HistoryPoints = state.HistoryPoints + points.Count, HistoryNextAttemptUtc = Next(0, null),
        }, points.Count);
    }

    /// <summary>
    /// Kursy z aktualnych plików źródeł w danym miejscu kolejności dla podanych walorów; źródło wyżej na liście ma pierwszeństwo.
    /// Bez sieci - tylko pamięć (pobiera zadanie w tle).
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, CustomQuoteMatch>> MatchAsync(IReadOnlyList<Instrument> wanted, CustomQuotePlacement placement,
        CancellationToken ct = default)
    {
        var result = new Dictionary<Guid, CustomQuoteMatch>();
        if (wanted.Count == 0)
        {
            return result;
        }

        var nowLocal = clock.LocalNow;
        foreach (var source in (await GetSourcesAsync(ct)).Where(s => s.Enabled && s.Placement == placement))
        {
            if (cache.TryGet(source, out var table, out var fetchedUtc) && CustomQuoteSchedule.IsFresh(source, clock.ToLocal(fetchedUtc), nowLocal))
            {
                foreach (var (id, row) in Match(wanted.Where(i => !result.ContainsKey(i.Id)), source, table))
                {
                    result[id] = new CustomQuoteMatch(row, source.Name);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Czy walor może dostać kurs z pliku: obligacje skarbowe (detaliczne) wycenia kalkulator, a inne obligacje - tylko z wartością nominalną,
    /// bo pliki (Catalyst) podają kurs w procentach nominału, a walor ma cenę jednej sztuki.
    /// </summary>
    public static bool IsQuotedBySources(Instrument instrument) => instrument.Type switch
    {
        InstrumentType.TreasuryBond => false,
        InstrumentType.Bond => instrument.PercentOfNominalFactor is not null,
        _ => true,
    };

    /// <summary>
    /// Wiersze pliku dla walorów: po ISIN, a bez niego po symbolu - symbol z pliku z przyrostkiem źródła (np. „PKN” + „.WA”) równy symbolowi notowań
    /// waloru (bez przyrostka - sam symbol). Zawsze w walucie waloru: ten sam ISIN bywa notowany na kilku rynkach (np. spółka z Niemiec na GPW
    /// w złotych i na Xetrze w euro). Obligacje (<see cref="IsQuotedBySources"/>) - kursy z procentów nominału przeliczone na cenę jednej sztuki.
    /// </summary>
    public static Dictionary<Guid, CustomQuoteRow> Match(IEnumerable<Instrument> candidates, CustomQuoteSource source, CustomQuoteTable table)
    {
        var byIsin = table.Rows.Where(r => !string.IsNullOrWhiteSpace(r.Isin)).ToLookup(r => r.Isin!.Trim(), StringComparer.OrdinalIgnoreCase);
        var byTicker = table.Rows.Where(r => !string.IsNullOrWhiteSpace(r.Ticker)).ToLookup(r => r.Ticker!.Trim(), StringComparer.OrdinalIgnoreCase);
        var suffix = source.SymbolSuffix.Trim();
        var result = new Dictionary<Guid, CustomQuoteRow>();
        foreach (var instrument in candidates)
        {
            if (!IsQuotedBySources(instrument))
            {
                continue;
            }

            var currency = Currencies.Normalize(instrument.Currency);
            bool SameCurrency(CustomQuoteRow r) => Currencies.Normalize(r.Currency) == currency;
            var row = string.IsNullOrWhiteSpace(instrument.Isin) ? null : byIsin[instrument.Isin.Trim()].FirstOrDefault(SameCurrency);
            if (row is null && instrument.QuoteSymbol is { Length: > 0 } quoteSymbol)
            {
                var ticker = suffix.Length == 0 ? quoteSymbol
                    : quoteSymbol.Length > suffix.Length && quoteSymbol.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? quoteSymbol[..^suffix.Length] : null;
                row = ticker is null ? null : byTicker[ticker].FirstOrDefault(SameCurrency);
            }

            if (row is not null)
            {
                result[instrument.Id] = instrument.PercentOfNominalFactor is { } k
                    ? row with { Price = row.Price * k, PreviousClose = row.PreviousClose * k, Open = row.Open * k, High = row.High * k, Low = row.Low * k }
                    : row;
            }
        }

        return result;
    }

    /// <summary>Ustawienia źródła po sprawdzeniu: nazwa, adres http(s) bez danych logowania i spoza łącza lokalnego, odstęp co najmniej 15 minut.</summary>
    public static CustomQuoteSource Validate(CustomQuoteSource source)
    {
        var name = source.Name?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            throw new DomainException("Podaj nazwę źródła, np. nazwę domu maklerskiego i rynku.");
        }

        if (name.Length > MaxNameLength)
        {
            throw new DomainException($"Nazwa źródła może mieć najwyżej {MaxNameLength} znaków.");
        }

        var url = ValidateUrl(source.Url);
        var historyUrl = string.IsNullOrWhiteSpace(source.HistoryUrl) ? null : source.HistoryUrl.Trim();
        if (historyUrl is not null)
        {
            if (!CustomQuoteSchedule.HasDatePlaceholder(historyUrl))
            {
                throw new DomainException("W adresie z datą wpisz {data} w miejscu daty, np. …?date={data} (inny zapis daty: {data:dd.MM.yyyy}).");
            }

            try
            {
                ValidateUrl(CustomQuoteSchedule.HistoryUrlFor(historyUrl, new DateOnly(2026, 1, 2)));
            }
            catch (FormatException)
            {
                throw new DomainException("Niepoprawny zapis daty w {data:…} - np. {data:yyyy-MM-dd} albo {data:dd.MM.yyyy}.");
            }
        }

        var intradayUrl = string.IsNullOrWhiteSpace(source.IntradayUrl) ? null : source.IntradayUrl.Trim();
        if (intradayUrl is not null)
        {
            if (!CustomQuoteSchedule.HasSymbolPlaceholder(intradayUrl))
            {
                throw new DomainException("W adresie wykresu z dnia wpisz {symbol} w miejscu symbolu waloru (oraz {interwal}, {od}, {do}, jeśli adres je przyjmuje).");
            }

            ValidateUrl(CustomQuoteSchedule.IntradayUrlFor(intradayUrl, "ABC", CustomQuoteSchedule.DayCandleMinutes, new DateTime(2026, 1, 2), new DateTime(2026, 1, 3)));
        }

        if (source.HistoryDays is < 1 or > CustomQuoteSchedule.MaxHistoryDays)
        {
            throw new DomainException($"Historię można uzupełniać od 1 do {CustomQuoteSchedule.MaxHistoryDays} dni wstecz.");
        }

        if (source.IntervalMinutes < CustomQuoteSchedule.MinIntervalMinutes)
        {
            throw new DomainException($"Najkrótszy odstęp między pobraniami to {CustomQuoteSchedule.MinIntervalMinutes} minut - częstsze zapytania obciążałyby serwer dostawcy.");
        }

        if (source.IntervalMinutes > CustomQuoteSchedule.MaxIntervalMinutes)
        {
            throw new DomainException($"Najdłuższy odstęp między pobraniami to doba ({CustomQuoteSchedule.MaxIntervalMinutes} minut).");
        }

        if (source.SessionOnly && source.SessionStart >= source.SessionEnd)
        {
            throw new DomainException("Początek godzin pobierania musi być przed ich końcem.");
        }

        var currency = Currencies.Normalize(source.Currency);
        if (currency.Length != 3 || !currency.All(char.IsAsciiLetterUpper))
        {
            throw new DomainException("Podaj walutę kursów jako trzyliterowy kod, np. PLN.");
        }

        var suffix = source.SymbolSuffix?.Trim() ?? string.Empty;
        if (suffix.Length > 10 || suffix.Any(char.IsWhiteSpace))
        {
            throw new DomainException("Przyrostek symbolu to najwyżej 10 znaków bez spacji, np. .WA.");
        }

        static string? Column(string? value) => string.IsNullOrWhiteSpace(value) ? null
            : value.Trim().Length > MaxColumnLength ? throw new DomainException($"Nazwa kolumny może mieć najwyżej {MaxColumnLength} znaków.") : value.Trim();
        var columns = source.Columns ?? new CustomQuoteColumns();
        return source with
        {
            Id = source.Id == Guid.Empty ? Guid.NewGuid() : source.Id,
            Name = name,
            Url = url,
            HistoryUrl = historyUrl,
            IntradayUrl = intradayUrl,
            Currency = currency,
            SymbolSuffix = suffix,
            Columns = new CustomQuoteColumns
            {
                Ticker = Column(columns.Ticker), Isin = Column(columns.Isin), Price = Column(columns.Price),
                PreviousClose = Column(columns.PreviousClose), Currency = Column(columns.Currency), Time = Column(columns.Time),
            },
        };
    }

    /// <summary>Adres http(s) bez danych logowania, spoza łącza lokalnego (usługi metadanych chmury).</summary>
    private static string ValidateUrl(string? value)
    {
        var url = value?.Trim() ?? string.Empty;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp
            || !string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new DomainException("Podaj pełny adres pliku z kursami (https://…), bez loginu i hasła w adresie.");
        }

        if (uri.Host.Equals("metadata.google.internal", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip) && AiAnalysisService.IsLinkLocal(ip))
        {
            throw new DomainException("Ten adres nie może być źródłem notowań.");
        }

        return url;
    }

    /// <summary>Jedno pobranie źródła: kursy do pamięci, stan z kolejnym terminem (odstęp, losowe opóźnienie, przerwa po błędzie, Retry-After).</summary>
    private async Task<(CustomFeedResponse Response, CustomQuoteSourceState State)> FetchAsync(CustomQuoteSource source, CustomQuoteSourceState state,
        bool conditional, CancellationToken ct)
    {
        var attemptUtc = clock.UtcNow;
        // Zapytanie warunkowe tylko przy kursach w pamięci - po ponownym uruchomieniu „bez zmian” nie dałoby żadnych kursów.
        var cached = conditional && cache.TryGet(source, out _, out _);
        CustomFeedResponse response;
        try
        {
            response = await feed.FetchAsync(source, cached ? state.ETag : null, cached ? state.LastModified : null, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            response = new CustomFeedResponse(CustomFeedStatus.Failed, null, null, null, null, DataSourceMonitor.Describe(ex));
        }

        switch (response.Status)
        {
            case CustomFeedStatus.Ok:
                cache.Set(source, response.Table!, attemptUtc);
                state = state with
                {
                    LastSuccessUtc = attemptUtc, Failures = 0, LastError = null, ETag = response.ETag, LastModified = response.LastModified,
                    Format = response.Table!.Format, Rows = response.Table.Rows.Count,
                };
                break;
            case CustomFeedStatus.NotModified:
                cache.Touch(source, attemptUtc);
                state = state with { LastSuccessUtc = attemptUtc, Failures = 0, LastError = null };
                break;
            default:
                logger.LogWarning("Własne źródło notowań {Source}: {Error}", source.Name, response.Error);
                state = state with { Failures = state.Failures + 1, LastError = response.Error };
                break;
        }

        var next = CustomQuoteSchedule.NextAttempt(source, clock.ToLocal(attemptUtc), state.Failures, response.RetryAfter,
            Random.Shared.Next(0, CustomQuoteSchedule.MaxJitterSeconds + 1));
        return (response, state with { LastAttemptUtc = attemptUtc, NextAttemptUtc = clock.ToUtc(next) });
    }

    /// <summary>Dziennik źródeł: awaria, dopóki któreś włączone źródło ma błąd przy ostatnim pobraniu (powiadomienie po progu administratora).</summary>
    private Task RecordHealthAsync(IReadOnlyList<CustomQuoteSource> sources, Dictionary<Guid, CustomQuoteSourceState> states, CancellationToken ct)
    {
        var failing = sources.Where(s => states.GetValueOrDefault(s.Id) is { } st && (st.Failures > 0 || st.HistoryFailures > 0)).ToList();
        static string Errors(CustomQuoteSourceState st) => string.Join(", ", new[]
        {
            st.Failures > 0 ? st.LastError : null,
            st.HistoryFailures > 0 ? $"historia: {st.HistoryLastError}" : null,
        }.OfType<string>());
        return failing.Count == 0
            ? monitor.RecordSuccessAsync(DataSource.CustomQuotes, string.Join(", ", sources.Select(s => s.Name)), ct)
            : monitor.RecordFailureAsync(DataSource.CustomQuotes, string.Join(", ", failing.Select(s => s.Name)),
                string.Join("; ", failing.Select(s => Errors(states[s.Id]))), ct);
    }

    private async Task<Dictionary<Guid, CustomQuoteSourceState>> GetStatesAsync(CancellationToken ct) =>
        await settings.GetAsync(SettingKeys.CustomQuoteSourcesState, ct) is { Length: > 0 } json
            ? Read<Dictionary<Guid, CustomQuoteSourceState>>(json) ?? []
            : [];

    private Task SaveStatesAsync(Dictionary<Guid, CustomQuoteSourceState> states, CancellationToken ct) =>
        settings.SetAsync(SettingKeys.CustomQuoteSourcesState, JsonSerializer.Serialize(states), ct);

    private T? Read<T>(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json);
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Nieczytelne ustawienie własnych źródeł notowań");
            return default;
        }
    }
}
