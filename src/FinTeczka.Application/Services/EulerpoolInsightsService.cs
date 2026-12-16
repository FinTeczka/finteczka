using System.Collections.Concurrent;
using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Settings;

namespace FinTeczka.Application.Services;

/// <summary>
/// Pamięć danych analitycznych wspólna dla całego procesu (jedna na instalację): pakiety spółek, puls rynku i chwila, po której wolno
/// ponowić nieudane pobranie pulsu. Zapis trwały jest w ustawieniach globalnych - pamięć oszczędza ich czytania przy każdej karcie.
/// </summary>
public sealed class EulerpoolInsightsCache
{
    public ConcurrentDictionary<string, CompanyInsights> Companies { get; } = new(StringComparer.OrdinalIgnoreCase);

    public MarketPulse? Pulse { get; set; }

    public DateTime? PulseRetryAfterUtc { get; set; }

    /// <summary>Jeden zapis ustawień naraz (odczyt - zmiana - zapis całej mapy spółek).</summary>
    public SemaphoreSlim StoreGate { get; } = new(1, 1);

    /// <summary>Po odtworzeniu kopii albo wyczyszczeniu danych instalacji pamięć nie może podawać poprzedniego stanu.</summary>
    public void Clear()
    {
        Companies.Clear();
        (Pulse, PulseRetryAfterUtc) = (null, null);
    }
}

/// <summary>
/// Dane analityczne spółek (AAQS, Rating, Fair Value, fundamenty 10 lat, zaskoczenia EPS, rekomendacje, insiderzy, akcjonariat)
/// oraz puls rynku (Fear &amp; Greed, kalendarz makro) z Eulerpool - ze wspólną pamięcią podręczną (7 dni dla spółki, 12 h dla rynku),
/// żeby nie zużywać niepotrzebnie limitu zapytań darmowego klucza. Pobiera przez źródło danych (<see cref="IMarketDataSource"/>), które
/// zapisuje stan w dzienniku źródeł. Nieudane albo niepełne pobranie nie kasuje tego, co było: braki uzupełnia poprzedni pakiet, a kolejna
/// próba wypada po <see cref="FailedRetry"/> zamiast po pełnym terminie.
/// </summary>
public sealed class EulerpoolInsightsService(
    IMarketDataSource source,
    EulerpoolInsightsCache cache,
    ISettingsRepository settings,
    IInstrumentRepository instruments,
    ITransactionRepository transactions,
    IAppClock clock)
{
    public static readonly TimeSpan CompanyCacheTtl = TimeSpan.FromDays(7);
    public static readonly TimeSpan MarketPulseTtl = TimeSpan.FromHours(12);
    /// <summary>Po nieudanym albo niepełnym pobraniu danych spółki kolejna próba najwcześniej po tym czasie.</summary>
    public static readonly TimeSpan FailedRetry = TimeSpan.FromHours(6);
    /// <summary>Po nieudanym pobraniu pulsu rynku kolejna próba najwcześniej po tym czasie (strona Notowań nie pyta przy każdym wejściu).</summary>
    public static readonly TimeSpan FailedPulseRetry = TimeSpan.FromMinutes(15);
    /// <summary>Najwyżej tyle spółek odświeża jeden przebieg zadania dziennego (reszta w kolejnych dniach).</summary>
    public const int MaxCompaniesPerRun = 15;
    private const int MaxStoredCompanies = 120;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public Task<bool> IsEnabledAsync(CancellationToken ct = default) => source.HasInsightsAsync(ct);

    /// <summary>
    /// Wpis do odświeżenia: brak, minął termin ważności albo czas ponowienia po nieudanym pobraniu, albo powstał starszą wersją odczytu
    /// (wtedy od razu - ale po nieudanej próbie też dopiero po czasie ponowienia).
    /// </summary>
    public bool IsStale(CompanyInsights? cached) =>
        cached is null || clock.UtcNow >= (cached.RetryAfterUtc
            ?? (cached.Version < CompanyInsights.CurrentVersion ? DateTime.MinValue : cached.FetchedAtUtc + CompanyCacheTtl));

    /// <summary>Zwraca zapisane w pamięci podręcznej dane spółki bez wykonywania zapytań sieciowych (np. dla Asystenta AI).</summary>
    public async Task<CompanyInsights?> GetCachedCompanyAsync(Instrument instrument, CancellationToken ct = default) =>
        IsinOf(instrument) is { } isin && await GetRawCachedCompanyAsync(isin, ct) is { HasAnyData: true } cached ? cached : null;

    /// <summary>Pobiera dane spółki z pamięci podręcznej (do 7 dni) albo z Eulerpool (przy <paramref name="force"/> zawsze świeże).</summary>
    public async Task<CompanyInsights?> GetCompanyAsync(Instrument instrument, bool force = false, CancellationToken ct = default)
    {
        if (IsinOf(instrument) is not { } isin)
        {
            return null;
        }

        var previous = await GetRawCachedCompanyAsync(isin, ct);
        if ((!force && !IsStale(previous)) || !await source.HasInsightsAsync(ct))
        {
            return previous is { HasAnyData: true } ? previous : null;
        }

        var now = clock.UtcNow;
        var fetch = await source.GetCompanyInsightsAsync(isin, instrument.QuoteSymbol, ct);
        var failed = fetch.Error is not null;
        // Komplet odpowiedzi zastępuje wpis (także pustym - źródło nie zna spółki). Po błędzie braki uzupełnia poprzedni pakiet, a gdy nic
        // nie przyszło, zostaje on cały ze swoją datą - z wcześniejszym terminem kolejnej próby.
        var data = failed ? fetch.Value?.WithMissingFrom(previous) ?? previous : fetch.Value;
        var stored = (data ?? new CompanyInsights { Isin = isin, Symbol = instrument.QuoteSymbol, FetchedAtUtc = now, Version = CompanyInsights.CurrentVersion })
            with { RetryAfterUtc = failed ? now + FailedRetry : null };
        cache.Companies[isin] = stored;
        await SaveCompanyAsync(isin, stored, ct);
        return stored.HasAnyData ? stored : null;
    }

    /// <summary>
    /// Zadanie dzienne w tle: odświeża puls rynku (Fear &amp; Greed + kalendarz makro, jeśli starszy niż 4 h) oraz dane analityczne
    /// spółek z portfela, których wpisu brakuje albo ma ponad 7 dni (do <see cref="MaxCompaniesPerRun"/> spółek na przebieg).
    /// </summary>
    public async Task<(int Companies, bool PulseRefreshed)> RefreshDueAsync(CancellationToken ct = default)
    {
        if (!await source.HasInsightsAsync(ct))
        {
            return (0, false);
        }

        var pulseRefreshed = false;
        try
        {
            var before = (cache.Pulse ?? await LoadPulseAsync(ct))?.FetchedAtUtc;
            var pulse = await GetMarketPulseAsync(force: false, ct);
            pulseRefreshed = pulse is not null && pulse.FetchedAtUtc != before;
        }
        catch (Exception ex) when (ex is ApiQuotaExhaustedException or ApiKeyRejectedException)
        {
            return (0, false);
        }

        var used = (await transactions.GetInstrumentIdsInUseAsync(ct)).ToHashSet();
        var stocks = (await instruments.GetAllAsync(ct))
            .Where(i => used.Contains(i.Id) && IsinOf(i) is not null)
            .GroupBy(i => IsinOf(i)!, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
        if (stocks.Count == 0)
        {
            return (0, pulseRefreshed);
        }

        var known = await LoadCompanyMapAsync(ct);
        var due = stocks
            .Where(i => IsStale(known.GetValueOrDefault(IsinOf(i)!)))
            .OrderBy(i => known.GetValueOrDefault(IsinOf(i)!)?.FetchedAtUtc ?? DateTime.MinValue)
            .Take(MaxCompaniesPerRun)
            .ToList();

        var refreshed = 0;
        foreach (var stock in due)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // Liczy się świeże pobranie - wpis podtrzymany po błędzie (ze starą datą) to nie odświeżenie.
                if (await GetCompanyAsync(stock, force: true, ct) is { RetryAfterUtc: null })
                {
                    refreshed++;
                }
            }
            catch (Exception ex) when (ex is ApiQuotaExhaustedException or ApiKeyRejectedException)
            {
                break;
            }
        }

        return (refreshed, pulseRefreshed);
    }

    /// <summary>ISIN spółki, dla której pyta się o analizy; inne rodzaje walorów i walory bez ISIN - null.</summary>
    private static string? IsinOf(Instrument instrument) =>
        instrument is { Type: InstrumentType.Stock, Isin: { Length: 12 } isin } ? isin.Trim().ToUpperInvariant() : null;

    private async Task<CompanyInsights?> GetRawCachedCompanyAsync(string isin, CancellationToken ct)
    {
        if (cache.Companies.TryGetValue(isin, out var cached))
        {
            return cached;
        }

        var stored = await LoadCompanyMapAsync(ct);
        if (stored.TryGetValue(isin, out var fromDb))
        {
            cache.Companies[isin] = fromDb;
            return fromDb;
        }

        return null;
    }

    /// <summary>Zwraca zapisany w pamięci podręcznej puls rynku bez wykonywania zapytań sieciowych.</summary>
    public async Task<MarketPulse?> GetCachedMarketPulseAsync(CancellationToken ct = default) =>
        cache.Pulse ??= await LoadPulseAsync(ct);

    /// <summary>Pobiera puls rynku (Fear &amp; Greed + kalendarz makro) z pamięci podręcznej (12 h) albo świeży z Eulerpool.</summary>
    public async Task<MarketPulse?> GetMarketPulseAsync(bool force = false, CancellationToken ct = default)
    {
        var now = clock.UtcNow;
        var previous = cache.Pulse ??= await LoadPulseAsync(ct);
        var fresh = previous is not null && now - previous.FetchedAtUtc < MarketPulseTtl;
        var waiting = cache.PulseRetryAfterUtc is { } retry && now < retry;
        if ((!force && (fresh || waiting)) || !await source.HasInsightsAsync(ct))
        {
            return previous;
        }

        var fetch = await source.GetMarketPulseAsync(clock.Today, ct);
        cache.PulseRetryAfterUtc = fetch.Error is null ? null : now + FailedPulseRetry;
        // Po błędzie braki uzupełnia poprzedni puls; bez nowych danych zostaje on cały.
        var pulse = fetch.Error is null ? fetch.Value : fetch.Value?.WithMissingFrom(previous);
        if (pulse is null)
        {
            return previous;
        }

        cache.Pulse = pulse;
        await SavePulseAsync(pulse, ct);
        return pulse;
    }

    /// <summary>Polski opis oceny sentymentu Fear &amp; Greed.</summary>
    public static string FearGreedLabel(string? rating, decimal value)
    {
        var r = rating?.Trim().ToLowerInvariant();
        return r switch
        {
            "extreme fear" => "Skrajny strach",
            "fear" => "Strach",
            "neutral" => "Neutralny",
            "greed" => "Chciwość",
            "extreme greed" => "Skrajna chciwość",
            _ => value switch
            {
                < 25m => "Skrajny strach",
                < 45m => "Strach",
                <= 55m => "Neutralny",
                <= 75m => "Chciwość",
                _ => "Skrajna chciwość",
            },
        };
    }

    private async Task<Dictionary<string, CompanyInsights>> LoadCompanyMapAsync(CancellationToken ct)
    {
        var json = await settings.GetAsync(SettingKeys.EulerpoolInsights, ct);
        if (string.IsNullOrWhiteSpace(json))
        {
            return new Dictionary<string, CompanyInsights>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, CompanyInsights>>(json, JsonOptions)
                is { } dict
                ? new Dictionary<string, CompanyInsights>(dict, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, CompanyInsights>(StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return new Dictionary<string, CompanyInsights>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private async Task SaveCompanyAsync(string isin, CompanyInsights item, CancellationToken ct)
    {
        await cache.StoreGate.WaitAsync(ct);
        try
        {
            var map = await LoadCompanyMapAsync(ct);
            map[isin] = item;
            if (map.Count > MaxStoredCompanies)
            {
                foreach (var oldest in map.OrderBy(kv => kv.Value.FetchedAtUtc).Take(map.Count - MaxStoredCompanies).Select(kv => kv.Key).ToList())
                {
                    map.Remove(oldest);
                }
            }

            await settings.SetAsync(SettingKeys.EulerpoolInsights, JsonSerializer.Serialize(map, JsonOptions), ct);
        }
        finally
        {
            cache.StoreGate.Release();
        }
    }

    private async Task<MarketPulse?> LoadPulseAsync(CancellationToken ct)
    {
        var json = await settings.GetAsync(SettingKeys.EulerpoolMarketPulse, ct);
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<MarketPulse>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task SavePulseAsync(MarketPulse pulse, CancellationToken ct)
    {
        await cache.StoreGate.WaitAsync(ct);
        try
        {
            await settings.SetAsync(SettingKeys.EulerpoolMarketPulse, JsonSerializer.Serialize(pulse, JsonOptions), ct);
        }
        finally
        {
            cache.StoreGate.Release();
        }
    }
}
