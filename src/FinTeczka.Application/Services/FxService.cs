using System.Collections.Concurrent;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Calendar;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Application.Services;

/// <summary>Kursy walut: historyczne NBP (podatki, wycena historyczna) i bieżące (wycena portfela).</summary>
public sealed class FxService(
    IFxRateRepository repository,
    IExchangeRateProvider nbp,
    IInstrumentRepository instruments,
    FxDownloadState state,
    AppEvents events,
    IAppClock clock,
    ILogger<FxService> logger)
{
    /// <summary>NBP pozwala pobrać maksymalnie 367 dni w jednym zapytaniu.</summary>
    private const int ChunkDays = 360;
    /// <summary>Braki odległe najwyżej o tyle dni pobierane są jednym zapytaniem (zamiast osobnego dla każdej luki).</summary>
    private const int MergeGapDays = 31;
    private static readonly DateOnly NbpHistoryStart = new(2002, 1, 2);
    private static readonly DateOnly MaxRateDate = new(9999, 12, 31);

    /// <summary>
    /// Uzupełnia brakujące kursy NBP w repozytorium dla walut i zakresu dat. Braki wyznacza kalendarz dni publikacji NBP,
    /// więc pobierane są też luki wewnątrz zapisanego zakresu (np. dni, w których aplikacja nie działała, a zadanie
    /// dzienne zapisało już bieżącą tabelę), a weekendy i święta nie wywołują zapytań.
    /// </summary>
    public async Task EnsureRatesAsync(IEnumerable<string> currencies, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        var today = clock.Today;
        if (to > today)
        {
            to = today;
        }

        // Bufor wstecz: kurs z dnia roboczego poprzedzającego (długie weekendy, święta).
        from = from.AddDays(-15);
        if (from < NbpHistoryStart)
        {
            from = NbpHistoryStart;
        }

        var now = clock.UtcNow;
        var version = CurrentRatesVersion();
        foreach (var currency in currencies.Select(Currencies.Normalize).Where(c => c != Currencies.Pln).Distinct())
        {
            // Po błędzie (brak sieci, awaria NBP) każde wyliczenie czekałoby na ponawiane zapytania - kolejna próba za kilka minut.
            if (state.RecentlyFailed(currency, now))
            {
                continue;
            }

            if (IsRangeAlreadyEnsured(currency, version, from, to, today, now))
            {
                continue;
            }

            var gate = state.Gate(currency);
            await gate.WaitAsync(ct);
            try
            {
                version = CurrentRatesVersion();
                if (IsRangeAlreadyEnsured(currency, version, from, to, today, now))
                {
                    continue;
                }

                var allRates = await GetCurrencyRatesAsync(currency, ct);
                var stored = allRates.Where(r => r.Date >= from && r.Date <= to).Select(r => r.Date).ToHashSet();
                var unpublished = state.Unpublished(currency);
                var failed = false;
                foreach (var (start, end) in MissingRanges(from, to, d => stored.Contains(d) || unpublished.Contains(d)))
                {
                    // Dzisiejsza tabela przed publikacją (ok. 12:15) - nie przy każdym wyliczeniu, najwyżej co pół godziny.
                    if (start == today && state.TodayCheckedRecently(currency, now))
                    {
                        continue;
                    }

                    if (!await DownloadAsync(currency, start, end, unpublished, today, ct))
                    {
                        state.MarkFailed(currency, now);
                        failed = true;
                        break; // pozostałe braki przy następnym wywołaniu
                    }

                    if (end >= today)
                    {
                        state.MarkTodayChecked(currency, now);
                    }
                }

                if (!failed)
                {
                    state.MarkRangeEnsured(currency, CurrentRatesVersion(), from, to, today);
                }
            }
            finally
            {
                gate.Release();
            }
        }
    }

    private string CurrentRatesVersion() => $"{state.RatesVersion}:{events.CatalogVersion}";

    private bool IsRangeAlreadyEnsured(string currency, string version, DateOnly from, DateOnly to, DateOnly today, DateTime nowUtc)
    {
        if (!state.IsRangeEnsured(currency, version, from, to, today))
        {
            return false;
        }

        if (to < today || !HolidayCalendars.IsNbpPublicationDay(today) || state.TodayCheckedRecently(currency, nowUtc))
        {
            return true;
        }

        return state.TryGetCachedRates(currency, version, out var cached) && cached.Any(r => r.Date == today);
    }

    private async Task<IReadOnlyList<FxRate>> GetCurrencyRatesAsync(string currency, CancellationToken ct)
    {
        var version = CurrentRatesVersion();
        if (state.TryGetCachedRates(currency, version, out var hit))
        {
            return hit;
        }

        var flightKey = $"{currency}#{version}";
        var lazy = state.InFlightRates.GetOrAdd(flightKey, _ =>
        {
            Lazy<Task<IReadOnlyList<FxRate>>> entry = null!;
            entry = new Lazy<Task<IReadOnlyList<FxRate>>>(() => LoadCurrencyRatesAsync(flightKey, currency, version, entry));
            return entry;
        });
        return await lazy.Value.WaitAsync(ct);
    }

    private async Task<IReadOnlyList<FxRate>> LoadCurrencyRatesAsync(string flightKey, string currency, string version, Lazy<Task<IReadOnlyList<FxRate>>> self)
    {
        try
        {
            var loaded = await repository.GetAsync([currency], NbpHistoryStart, MaxRateDate, CancellationToken.None);
            if (CurrentRatesVersion() == version)
            {
                state.SetCachedRates(currency, version, loaded);
            }

            return loaded;
        }
        finally
        {
            state.InFlightRates.TryRemove(new KeyValuePair<string, Lazy<Task<IReadOnlyList<FxRate>>>>(flightKey, self));
        }
    }

    /// <summary>Przedziały zawierające dni publikacji NBP bez znanego kursu; bliskie braki łączone w jeden przedział.</summary>
    private static List<(DateOnly From, DateOnly To)> MissingRanges(DateOnly from, DateOnly to, Func<DateOnly, bool> known)
    {
        var ranges = new List<(DateOnly From, DateOnly To)>();
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            if (!HolidayCalendars.IsNbpPublicationDay(d) || known(d))
            {
                continue;
            }

            if (ranges.Count > 0 && d.DayNumber - ranges[^1].To.DayNumber <= MergeGapDays)
            {
                ranges[^1] = (ranges[^1].From, d);
            }
            else
            {
                ranges.Add((d, d));
            }
        }

        return ranges;
    }

    /// <summary>
    /// Pobiera kursy porcjami. Dni publikacji, dla których NBP nie zwrócił kursu (waluta spoza tabeli A, dzień wolny
    /// spoza kalendarza), zapamiętuje, żeby nie pytać o nie przy każdym wyliczeniu - poza dzisiejszym, którego tabela
    /// może jeszcze zostać opublikowana. Po błędzie przerywa: luka zostanie wykryta i pobrana przy następnym wywołaniu.
    /// </summary>
    private async Task<bool> DownloadAsync(string currency, DateOnly from, DateOnly to, HashSet<DateOnly> unpublished, DateOnly today,
        CancellationToken ct)
    {
        for (var start = from; start <= to; start = start.AddDays(ChunkDays))
        {
            var end = start.AddDays(ChunkDays - 1);
            if (end > to)
            {
                end = to;
            }

            try
            {
                var rates = await nbp.GetRatesAsync(currency, start, end, ct);
                if (rates.Count > 0)
                {
                    await repository.UpsertAsync(rates, ct);
                    state.MarkRatesChanged();
                }

                var published = rates.Select(r => r.Date).ToHashSet();
                for (var d = start; d <= end && d < today; d = d.AddDays(1))
                {
                    if (HolidayCalendars.IsNbpPublicationDay(d) && !published.Contains(d))
                    {
                        unpublished.Add(d);
                    }
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Także przekroczony czas HttpClienta (TaskCanceledException) - brakujące kursy dobierze kolejna próba.
                logger.LogWarning(ex, "Nie udało się pobrać kursów NBP {Currency} {From}-{To}", currency, start, end);
                return false;
            }
        }

        return true;
    }

    /// <summary>Kurs krzyżowy NBP (ile jednostek <paramref name="to"/> za 1 <paramref name="from"/>) z dnia lub ostatniego wcześniejszego; null, gdy brak.</summary>
    public async Task<decimal?> GetCrossRateAsync(string from, string to, DateOnly date, CancellationToken ct = default)
    {
        if (Currencies.Normalize(from) == Currencies.Normalize(to))
        {
            return 1m;
        }

        var table = await GetTableAsync([from, to], date.AddDays(-10), date, ensure: true, ct);
        var rateFrom = Currencies.IsPln(from) ? 1m : table.GetRateOnOrBefore(from, date)?.Rate;
        var rateTo = Currencies.IsPln(to) ? 1m : table.GetRateOnOrBefore(to, date)?.Rate;
        return rateFrom is null || rateTo is null || rateTo == 0 ? null : Math.Round(rateFrom.Value / rateTo.Value, 6);
    }

    /// <summary>Tablica kursów w pamięci (po uzupełnieniu braków, jeśli <paramref name="ensure"/>).</summary>
    public async Task<FxRateTable> GetTableAsync(IReadOnlyCollection<string> currencies, DateOnly from, DateOnly to, bool ensure = true,
        CancellationToken ct = default)
    {
        var list = currencies.Select(Currencies.Normalize).Where(c => c != Currencies.Pln).Distinct().ToList();
        if (list.Count == 0)
        {
            return FxRateTable.Empty;
        }

        if (ensure)
        {
            await EnsureRatesAsync(list, from, to, ct);
        }

        var effectiveFrom = from.AddDays(-30);
        var selected = new List<FxRate>();
        foreach (var currency in list)
        {
            var all = await GetCurrencyRatesAsync(currency, ct);
            foreach (var rate in all)
            {
                if (rate.Date >= effectiveFrom && rate.Date <= to)
                {
                    selected.Add(rate);
                }
            }
        }

        return new FxRateTable(selected);
    }

    /// <summary>
    /// Bieżące kursy do wyceny: notowanie par walutowych (np. USDPLN=X) z ostatniego odświeżenia,
    /// a gdy brak - ostatni kurs średni NBP.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, decimal>> GetCurrentRatesAsync(CancellationToken ct = default)
    {
        var result = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase) { [Currencies.Pln] = 1m };
        foreach (var rate in await repository.GetLatestAsync(ct))
        {
            result[rate.Currency] = rate.Rate;
        }

        foreach (var pair in (await instruments.GetAllAsync(ct)).Where(i => i.Type == InstrumentType.Currency && i.LastPrice is > 0))
        {
            var symbol = (pair.QuoteSymbol ?? pair.Symbol).ToUpperInvariant();
            if (symbol.Length >= 6 && symbol[3..6] == Currencies.Pln && pair.QuoteUpdatedAtUtc is { } updated
                && clock.UtcNow - updated < TimeSpan.FromDays(3))
            {
                result[symbol[..3]] = pair.LastPrice!.Value;
            }
        }

        return result;
    }

    public async Task RefreshCurrentTableAsync(CancellationToken ct = default)
    {
        try
        {
            var table = await nbp.GetCurrentTableAsync(ct);
            if (table.Count > 0)
            {
                await repository.UpsertAsync(table, ct);
                state.MarkRatesChanged();
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Nie udało się pobrać bieżącej tabeli NBP");
        }
    }
}

/// <summary>
/// Stan pobierania kursów NBP wspólny dla wszystkich obwodów (singleton): blokada per waluta i dni publikacji,
/// dla których NBP nie ma kursu danej waluty (dostęp do zbioru tylko pod blokadą waluty).
/// </summary>
public sealed class FxDownloadState
{
    public static readonly TimeSpan FailureBackoff = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan TodayRecheck = TimeSpan.FromMinutes(30);

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();
    private readonly ConcurrentDictionary<string, HashSet<DateOnly>> _unpublished = new();
    private readonly ConcurrentDictionary<string, DateTime> _failedAtUtc = new();
    private readonly ConcurrentDictionary<string, DateTime> _todayCheckedAtUtc = new();
    private readonly ConcurrentDictionary<string, (string Version, IReadOnlyList<FxRate> Rates)> _cachedRates = new();
    private readonly ConcurrentDictionary<string, (string Version, DateOnly From, DateOnly To, DateOnly Today)> _ensuredRanges = new();
    private long _ratesVersion;

    internal ConcurrentDictionary<string, Lazy<Task<IReadOnlyList<FxRate>>>> InFlightRates { get; } = new();

    public long RatesVersion => Interlocked.Read(ref _ratesVersion);

    /// <summary>Wywoływane po zapisie nowych kursów (NBP lub bezpośredni zapis do repozytorium) - unieważnia pamięć podręczną kursów.</summary>
    public void MarkRatesChanged() => Interlocked.Increment(ref _ratesVersion);

    internal bool TryGetCachedRates(string currency, string version, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IReadOnlyList<FxRate>? rates)
    {
        if (_cachedRates.TryGetValue(currency, out var hit) && hit.Version == version)
        {
            rates = hit.Rates;
            return true;
        }

        rates = null;
        return false;
    }

    internal void SetCachedRates(string currency, string version, IReadOnlyList<FxRate> rates) =>
        _cachedRates[currency] = (version, rates);

    internal bool IsRangeEnsured(string currency, string version, DateOnly from, DateOnly to, DateOnly today) =>
        _ensuredRanges.TryGetValue(currency, out var hit) && hit.Version == version && hit.Today == today && hit.From <= from && hit.To >= to;

    internal void MarkRangeEnsured(string currency, string version, DateOnly from, DateOnly to, DateOnly today)
    {
        _ensuredRanges.AddOrUpdate(currency,
            _ => (version, from, to, today),
            (_, existing) =>
            {
                if (existing.Version != version || existing.Today != today)
                {
                    return (version, from, to, today);
                }

                // Łączymy wyłącznie zakresy stykające się lub nachodzące na siebie - rozłącznych nie sklejamy, żeby nie pominąć luki między nimi.
                if (from <= existing.To.AddDays(1) && to >= existing.From.AddDays(-1))
                {
                    return (version, from < existing.From ? from : existing.From, to > existing.To ? to : existing.To, today);
                }

                return to.DayNumber - from.DayNumber >= existing.To.DayNumber - existing.From.DayNumber
                    ? (version, from, to, today)
                    : existing;
            });
    }

    public SemaphoreSlim Gate(string currency) => _locks.GetOrAdd(currency, _ => new SemaphoreSlim(1, 1));

    public HashSet<DateOnly> Unpublished(string currency) => _unpublished.GetOrAdd(currency, _ => []);

    public bool RecentlyFailed(string currency, DateTime nowUtc) => _failedAtUtc.TryGetValue(currency, out var at) && nowUtc - at < FailureBackoff;

    public void MarkFailed(string currency, DateTime nowUtc) => _failedAtUtc[currency] = nowUtc;

    public bool TodayCheckedRecently(string currency, DateTime nowUtc) =>
        _todayCheckedAtUtc.TryGetValue(currency, out var at) && at.Date == nowUtc.Date && nowUtc - at < TodayRecheck;

    public void MarkTodayChecked(string currency, DateTime nowUtc) => _todayCheckedAtUtc[currency] = nowUtc;
}
