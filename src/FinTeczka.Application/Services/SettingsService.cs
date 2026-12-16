using System.Globalization;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Estates;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.Portfolio;
using FinTeczka.Domain.Settings;
using FinTeczka.Domain.Tax;

namespace FinTeczka.Application.Services;

/// <summary>
/// Typowany dostęp do ustawień z wartościami domyślnymi. Ustawienia globalne (działające u wszystkich) zmienia tylko
/// administrator - sprawdzane w bazie przy każdej zmianie, bo uprawnienia w otwartym obwodzie Blazor mogą być nieaktualne.
/// </summary>
/// <summary>Typ wykresu notowań waloru.</summary>
public enum PriceChartStyle
{
    /// <summary>Świece: otwarcie, zamknięcie, maksimum i minimum w okresie świecy.</summary>
    Candles = 0,
    /// <summary>Linia z cen zamknięcia.</summary>
    Line = 1,
}

public sealed class SettingsService(ISettingsRepository repository, IUserRepository users, AppEvents events, ISecretProtector protector,
    ITransactionRepository transactions)
{
    /// <summary>Cel ochrony klucza Alpha Vantage - klucze Data Protection, jak hasło SMTP.</summary>
    internal const string AlphaVantagePurpose = "FinTeczka.AlphaVantage.ApiKey";

    /// <summary>Cel ochrony klucza Eulerpool (składy funduszy).</summary>
    internal const string EulerpoolPurpose = "FinTeczka.Eulerpool.ApiKey";

    public const int DefaultQuoteRefreshMinutes = 15;

    public async Task<int> GetQuoteRefreshMinutesAsync(CancellationToken ct = default)
    {
        var raw = await repository.GetAsync(SettingKeys.QuoteRefreshMinutes, ct);
        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : DefaultQuoteRefreshMinutes;
    }

    public async Task SetQuoteRefreshMinutesAsync(Guid adminId, int minutes, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, adminId, ct);
        if (minutes is < 1 or > 1440)
        {
            throw new Domain.Common.DomainException("Interwał odświeżania musi mieścić się w zakresie 1-1440 minut.");
        }

        await repository.SetAsync(SettingKeys.QuoteRefreshMinutes, minutes.ToString(CultureInfo.InvariantCulture), ct);
        events.RaiseSettingsChanged();
    }

    public async Task<bool> IsQuoteRefreshEnabledAsync(CancellationToken ct = default) =>
        await repository.GetAsync(SettingKeys.QuoteRefreshEnabled, ct) is not "false";

    public async Task SetQuoteRefreshEnabledAsync(Guid adminId, bool enabled, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, adminId, ct);
        await repository.SetAsync(SettingKeys.QuoteRefreshEnabled, enabled ? "true" : "false", ct);
        events.RaiseSettingsChanged();
    }

    public async Task<bool> IsRegistrationEnabledAsync(CancellationToken ct = default) =>
        await repository.GetAsync(SettingKeys.RegistrationEnabled, ct) is not "false";

    public async Task SetRegistrationEnabledAsync(Guid adminId, bool enabled, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, adminId, ct);
        await repository.SetAsync(SettingKeys.RegistrationEnabled, enabled ? "true" : "false", ct);
    }

    public async Task<bool> IsDemoEnabledAsync(CancellationToken ct = default) =>
        await repository.GetAsync(SettingKeys.DemoEnabled, ct) is "true";

    /// <summary>Tylko przez <see cref="DemoAccountService"/> (tworzy konto i dane przy włączeniu).</summary>
    internal Task SetDemoEnabledAsync(bool enabled, CancellationToken ct = default) =>
        repository.SetAsync(SettingKeys.DemoEnabled, enabled ? "true" : "false", ct);

    internal Task<string?> GetDemoUsageJsonAsync(CancellationToken ct = default) =>
        repository.GetAsync(SettingKeys.DemoUsageStats, ct);

    internal Task SetDemoUsageJsonAsync(string json, CancellationToken ct = default) =>
        repository.SetAsync(SettingKeys.DemoUsageStats, json, ct);

    /// <summary>Wersja zestawu danych obecnego konta demonstracyjnego; null - konto sprzed zapisywania wersji.</summary>
    internal async Task<int?> GetDemoDataVersionAsync(CancellationToken ct = default) =>
        int.TryParse(await repository.GetAsync(SettingKeys.DemoDataVersion, ct), NumberStyles.Integer, CultureInfo.InvariantCulture, out var version) ? version : null;

    internal Task SetDemoDataVersionAsync(int version, CancellationToken ct = default) =>
        repository.SetAsync(SettingKeys.DemoDataVersion, version.ToString(CultureInfo.InvariantCulture), ct);

    public async Task<double> GetRiskFreeRateAsync(CancellationToken ct = default)
    {
        var raw = await repository.GetAsync(SettingKeys.RiskFreeRate, ct);
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0.05;
    }

    public async Task SetRiskFreeRateAsync(Guid adminId, double rate, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, adminId, ct);
        await repository.SetAsync(SettingKeys.RiskFreeRate, rate.ToString(CultureInfo.InvariantCulture), ct);
    }

    public async Task<string?> GetBackupQuoteSheetUrlAsync(CancellationToken ct = default) =>
        await repository.GetAsync(SettingKeys.BackupQuoteSheetUrl, ct) is { Length: > 0 } url ? url : null;

    /// <summary>Link do arkusza opublikowanego jako CSV (puste = źródło zapasowe wyłączone).</summary>
    public async Task SetBackupQuoteSheetUrlAsync(Guid adminId, string? url, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, adminId, ct);
        url = url?.Trim();
        if (!string.IsNullOrEmpty(url))
        {
            url = ValidateBackupQuoteSheetUrl(url);
        }

        await repository.SetAsync(SettingKeys.BackupQuoteSheetUrl, url ?? string.Empty, ct);
    }

    /// <summary>Tylko link https - adres trafia wprost do klienta HTTP serwera (także przy sprawdzaniu przed zapisem).</summary>
    public static string ValidateBackupQuoteSheetUrl(string url)
    {
        url = url.Trim();
        if (!(Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps))
        {
            throw new DomainException("Podaj link https do arkusza opublikowanego jako CSV (Plik → Udostępnij → Opublikuj w internecie → CSV).");
        }

        return url;
    }

    public async Task<string?> GetAlphaVantageKeyAsync(CancellationToken ct = default) =>
        await repository.GetAsync(SettingKeys.AlphaVantageApiKey, ct) is { Length: > 0 } stored ? ReadAlphaVantageKey(protector, stored) : null;

    /// <summary>
    /// Klucz Alpha Vantage z bazy: zaszyfrowany albo - zapisany przed wprowadzeniem szyfrowania - jawny (same litery i cyfry);
    /// nieczytelny (np. utracone klucze Data Protection) - null.
    /// </summary>
    internal static string? ReadAlphaVantageKey(ISecretProtector protector, string stored) =>
        protector.Unprotect(AlphaVantagePurpose, stored) ?? (IsAlphaVantageKey(stored) ? stored : null);

    private static bool IsAlphaVantageKey(string key) => key.Length is >= 8 and <= 64 && key.All(char.IsAsciiLetterOrDigit);

    /// <summary>Klucz API Alpha Vantage (pusty - prognozy do ceny docelowej nie są pobierane). Trafia tylko do zapytań do Alpha Vantage.</summary>
    public async Task SetAlphaVantageKeyAsync(Guid adminId, string? key, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, adminId, ct);
        key = key?.Trim();
        if (!string.IsNullOrEmpty(key) && !IsAlphaVantageKey(key))
        {
            throw new DomainException("Klucz Alpha Vantage to same litery i cyfry (zwykle 16 znaków) - sprawdź, czy wklejony jest cały.");
        }

        await repository.SetAsync(SettingKeys.AlphaVantageApiKey, string.IsNullOrEmpty(key) ? string.Empty : protector.Protect(AlphaVantagePurpose, key), ct);
    }

    /// <summary>Klucz API Eulerpool; null - brak albo nieczytelny (np. utracone klucze Data Protection).</summary>
    public async Task<string?> GetEulerpoolKeyAsync(CancellationToken ct = default) =>
        await repository.GetAsync(SettingKeys.EulerpoolApiKey, ct) is { Length: > 0 } stored ? protector.Unprotect(EulerpoolPurpose, stored) : null;

    /// <summary>
    /// Klucz API Eulerpool (pusty - źródło wyłączone): kraje, sektory i największe pozycje funduszy, których emitent nie jest obsługiwany.
    /// Trafia tylko do zapytań do Eulerpool (w nagłówku, nie w adresie).
    /// </summary>
    public async Task SetEulerpoolKeyAsync(Guid adminId, string? key, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, adminId, ct);
        key = key?.Trim();
        if (!string.IsNullOrEmpty(key) && !(key.Length is >= 16 and <= 128 && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
        {
            throw new DomainException("Klucz Eulerpool to ciąg liter i cyfr bez spacji - sprawdź, czy wklejony jest cały.");
        }

        await repository.SetAsync(SettingKeys.EulerpoolApiKey, string.IsNullOrEmpty(key) ? string.Empty : protector.Protect(EulerpoolPurpose, key), ct);
    }

    /// <summary>Domyślny miesięczny limit zapytań darmowego klucza Eulerpool (można zmienić w Ustawieniach przy innym planie).</summary>
    public const int DefaultEulerpoolMonthlyLimit = 1_000;
    public const int MinEulerpoolMonthlyLimit = 10;
    public const int MaxEulerpoolMonthlyLimit = 1_000_000;

    /// <summary>Miesięczny limit zapytań do Eulerpool (domyślnie <see cref="DefaultEulerpoolMonthlyLimit"/> dla darmowego klucza).</summary>
    public async Task<int> GetEulerpoolMonthlyLimitAsync(CancellationToken ct = default) =>
        int.TryParse(await repository.GetAsync(SettingKeys.EulerpoolMonthlyLimit, ct), NumberStyles.Integer, CultureInfo.InvariantCulture, out var limit)
        && limit is >= MinEulerpoolMonthlyLimit and <= MaxEulerpoolMonthlyLimit
            ? limit
            : DefaultEulerpoolMonthlyLimit;

    /// <summary>Ustawia miesięczny limit zapytań do Eulerpool (null - przywraca domyślne 1 000); tylko administrator.</summary>
    public async Task SetEulerpoolMonthlyLimitAsync(Guid adminId, int? limit, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, adminId, ct);
        if (limit is { } value && value is < MinEulerpoolMonthlyLimit or > MaxEulerpoolMonthlyLimit)
        {
            throw new DomainException($"Miesięczny limit Eulerpool musi mieścić się między {MinEulerpoolMonthlyLimit:N0} a {MaxEulerpoolMonthlyLimit:N0}.");
        }

        await repository.SetAsync(SettingKeys.EulerpoolMonthlyLimit,
            limit is { } v ? v.ToString(CultureInfo.InvariantCulture) : string.Empty, ct);
    }

    /// <summary>Zapytania do Eulerpool wykonane w miesiącu dnia <paramref name="day"/> (miesiąc kalendarzowy UTC - wtedy odnawia się limit).</summary>
    public async Task<int> GetEulerpoolUsageAsync(DateOnly day, CancellationToken ct = default) =>
        (await repository.GetAsync(SettingKeys.EulerpoolUsage, ct))?.Split(';') is [var month, var count]
        && month == day.ToString("yyyy-MM", CultureInfo.InvariantCulture)
        && int.TryParse(count, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
            ? n
            : 0;

    private static readonly SemaphoreSlim EulerpoolUsageGate = new(1, 1);

    /// <summary>Dolicza zapytania do Eulerpool w miesiącu dnia <paramref name="day"/>; zwraca liczbę po doliczeniu.</summary>
    public async Task<int> AddEulerpoolUsageAsync(DateOnly day, int requests, CancellationToken ct = default)
    {
        await EulerpoolUsageGate.WaitAsync(ct);
        try
        {
            var total = await GetEulerpoolUsageAsync(day, ct) + requests;
            await repository.SetAsync(SettingKeys.EulerpoolUsage,
                $"{day.ToString("yyyy-MM", CultureInfo.InvariantCulture)};{total.ToString(CultureInfo.InvariantCulture)}", ct);
            return total;
        }
        finally
        {
            EulerpoolUsageGate.Release();
        }
    }

    /// <summary>
    /// Atomowo sprawdza, czy licznik miesiąca dnia <paramref name="day"/> jest poniżej <paramref name="budget"/>, i od razu rezerwuje jedno
    /// zapytanie. Zapobiega przekroczeniu progu przy równoległych żądaniach (zwłaszcza przy niskich limitach bez bufora).
    /// </summary>
    public async Task<bool> TryReserveEulerpoolUsageAsync(DateOnly day, int budget, CancellationToken ct = default)
    {
        await EulerpoolUsageGate.WaitAsync(ct);
        try
        {
            var current = await GetEulerpoolUsageAsync(day, ct);
            if (current >= budget)
            {
                return false;
            }

            await repository.SetAsync(SettingKeys.EulerpoolUsage,
                $"{day.ToString("yyyy-MM", CultureInfo.InvariantCulture)};{(current + 1).ToString(CultureInfo.InvariantCulture)}", ct);
            return true;
        }
        finally
        {
            EulerpoolUsageGate.Release();
        }
    }

    /// <summary>
    /// Cofa rezerwację jednego zapytania w miesiącu dnia <paramref name="day"/> (np. odpowiedź 404, 429 albo błąd połączenia - nie zeszły z limitu).
    /// </summary>
    public async Task ReleaseEulerpoolUsageAsync(DateOnly day, CancellationToken ct = default)
    {
        await EulerpoolUsageGate.WaitAsync(ct);
        try
        {
            var current = await GetEulerpoolUsageAsync(day, ct);
            if (current > 0)
            {
                await repository.SetAsync(SettingKeys.EulerpoolUsage,
                    $"{day.ToString("yyyy-MM", CultureInfo.InvariantCulture)};{(current - 1).ToString(CultureInfo.InvariantCulture)}", ct);
            }
        }
        finally
        {
            EulerpoolUsageGate.Release();
        }
    }

    /// <summary>
    /// Synchronizuje licznik miesiąca dnia <paramref name="day"/> z dokładną liczbą podaną przez serwer (np. w komunikacie
    /// <c>monthly_quota_exceeded</c>) - koryguje ewentualny rozjazd licznika lokalnego.
    /// </summary>
    public async Task SyncEulerpoolUsageAsync(DateOnly day, int count, CancellationToken ct = default)
    {
        await EulerpoolUsageGate.WaitAsync(ct);
        try
        {
            var normalized = Math.Max(0, count);
            await repository.SetAsync(SettingKeys.EulerpoolUsage,
                $"{day.ToString("yyyy-MM", CultureInfo.InvariantCulture)};{normalized.ToString(CultureInfo.InvariantCulture)}", ct);
        }
        finally
        {
            EulerpoolUsageGate.Release();
        }
    }

    /// <summary>
    /// Podnosi licznik miesiąca co najmniej do <paramref name="minimumCount"/> (np. gdy API Eulerpool zgłosiło wyczerpany limit
    /// <c>monthly_quota_exceeded</c>) - wstrzymuje dalsze zapytania do 1. dnia kolejnego miesiąca.
    /// </summary>
    public async Task MarkEulerpoolQuotaExhaustedAsync(DateOnly day, int minimumCount, CancellationToken ct = default)
    {
        await EulerpoolUsageGate.WaitAsync(ct);
        try
        {
            var current = await GetEulerpoolUsageAsync(day, ct);
            if (current < minimumCount)
            {
                await repository.SetAsync(SettingKeys.EulerpoolUsage,
                    $"{day.ToString("yyyy-MM", CultureInfo.InvariantCulture)};{minimumCount.ToString(CultureInfo.InvariantCulture)}", ct);
            }
        }
        finally
        {
            EulerpoolUsageGate.Release();
        }
    }

    /// <summary>Zapytania do Alpha Vantage wykonane danego dnia (UTC - wtedy dostawca odnawia limit).</summary>
    public async Task<int> GetAlphaVantageUsageAsync(DateOnly day, CancellationToken ct = default) =>
        (await repository.GetAsync(SettingKeys.AlphaVantageUsage, ct))?.Split(';') is [var date, var count]
        && date == day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        && int.TryParse(count, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
            ? n
            : 0;

    public Task SetAlphaVantageUsageAsync(DateOnly day, int count, CancellationToken ct = default) =>
        repository.SetAsync(SettingKeys.AlphaVantageUsage, $"{day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)};{count.ToString(CultureInfo.InvariantCulture)}", ct);

    public Task SetLastBackupQuoteCountAsync(int count, CancellationToken ct = default) =>
        repository.SetAsync(SettingKeys.LastBackupQuoteCount, count.ToString(CultureInfo.InvariantCulture), ct);

    public async Task<int> GetLastBackupQuoteCountAsync(CancellationToken ct = default) =>
        int.TryParse(await repository.GetAsync(SettingKeys.LastBackupQuoteCount, ct), out var n) ? n : 0;

    public async Task<DateTime?> GetTimestampAsync(string key, CancellationToken ct = default)
    {
        var raw = await repository.GetAsync(key, ct);
        return DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var v)
            ? v
            : null;
    }

    public Task SetTimestampAsync(string key, DateTime utc, CancellationToken ct = default) =>
        repository.SetAsync(key, utc.ToString("O", CultureInfo.InvariantCulture), ct);

    /// <summary>Typ wykresu notowań wybrany przez użytkownika; domyślnie świece (gdy walor ich nie ma, wykres i tak jest liniowy).</summary>
    public async Task<PriceChartStyle> GetPriceChartStyleAsync(Guid userId, CancellationToken ct = default) =>
        Enum.TryParse<PriceChartStyle>(await GetUserSettingAsync(userId, SettingKeys.PriceChartStyle, ct), out var style) && Enum.IsDefined(style)
            ? style
            : PriceChartStyle.Candles;

    /// <summary>Konto demonstracyjne jest wspólne - wybór gościa nie zmienia wykresu innym (strona pamięta go tylko do końca wizyty).</summary>
    public async Task SetPriceChartStyleAsync(Guid userId, PriceChartStyle style, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        await SetUserSettingAsync(userId, SettingKeys.PriceChartStyle, style.ToString(), ct);
    }

    /// <summary>Ostatnio wybrany okres na stronie Wskaźników (null - nie wybrano, domyślny).</summary>
    public Task<string?> GetPerformancePeriodAsync(Guid userId, CancellationToken ct = default) =>
        GetUserSettingAsync(userId, SettingKeys.PerformancePeriod, ct);

    /// <summary>Konto demonstracyjne jest wspólne - wybór gościa nie zmienia okresu innym (strona pamięta go tylko do końca wizyty).</summary>
    public async Task SetPerformancePeriodAsync(Guid userId, string period, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        await SetUserSettingAsync(userId, SettingKeys.PerformancePeriod, period, ct);
    }

    /// <summary>Katalog instrumentów z obligacjami skarbowymi spoza portfela (Opis.txt pkt 50); domyślnie ukryte - katalog serii rośnie co miesiąc.</summary>
    public async Task<bool> GetShowUnheldBondsAsync(Guid userId, CancellationToken ct = default) =>
        await GetUserSettingAsync(userId, SettingKeys.CatalogUnheldBonds, ct) is "true";

    /// <summary>Konto demonstracyjne jest wspólne - wybór gościa nie zmienia katalogu innym (strona pamięta go tylko do końca wizyty).</summary>
    public async Task SetShowUnheldBondsAsync(Guid userId, bool show, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        await SetUserSettingAsync(userId, SettingKeys.CatalogUnheldBonds, show ? "true" : "false", ct);
    }

    /// <summary>Rodzaje instrumentów wybrane w filtrze katalogu (Opis.txt pkt 69) - katalog otwiera się z ostatnim wyborem; pusty - wszystkie.</summary>
    public async Task<IReadOnlyList<Domain.Instruments.InstrumentType>> GetCatalogTypesAsync(Guid userId, CancellationToken ct = default) =>
        (await GetUserSettingAsync(userId, SettingKeys.CatalogTypeFilter, ct) ?? string.Empty)
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(name => Enum.TryParse<Domain.Instruments.InstrumentType>(name, out var type) && Enum.IsDefined(type) ? type : (Domain.Instruments.InstrumentType?)null)
        .OfType<Domain.Instruments.InstrumentType>().Distinct().ToList();

    /// <summary>Konto demonstracyjne jest wspólne - wybór gościa nie zmienia katalogu innym (strona pamięta go tylko do końca wizyty).</summary>
    public async Task SetCatalogTypesAsync(Guid userId, IEnumerable<Domain.Instruments.InstrumentType> types, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        await SetUserSettingAsync(userId, SettingKeys.CatalogTypeFilter, string.Join(',', types.Distinct().Order().Select(t => t.ToString())), ct);
    }

    /// <summary>Katalog instrumentów zawężony wyłącznie do pozycji aktualnie posiadanych w portfelu; domyślnie cały katalog.</summary>
    public async Task<bool> GetCatalogHeldOnlyAsync(Guid userId, CancellationToken ct = default) =>
        await GetUserSettingAsync(userId, SettingKeys.CatalogHeldOnly, ct) is "true";

    /// <summary>Konto demonstracyjne jest wspólne - wybór gościa nie zmienia katalogu innym (strona pamięta go tylko do końca wizyty).</summary>
    public async Task SetCatalogHeldOnlyAsync(Guid userId, bool heldOnly, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        await SetUserSettingAsync(userId, SettingKeys.CatalogHeldOnly, heldOnly ? "true" : "false", ct);
    }

    /// <summary>Ostatnie wydanie z rozdziału „Co nowego”, które użytkownik widział albo zamknął (null - jeszcze nie zapisano).</summary>
    public Task<string?> GetLastSeenReleaseAsync(Guid userId, CancellationToken ct = default) =>
        GetUserSettingAsync(userId, SettingKeys.LastSeenRelease, ct);

    /// <summary>Zapisuje ostatnio widziane wydanie użytkownika (na wspólnym koncie demonstracyjnym pomijane).</summary>
    public async Task SetLastSeenReleaseAsync(Guid userId, string releaseId, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        await SetUserSettingAsync(userId, SettingKeys.LastSeenRelease, releaseId.Trim(), ct);
    }

    /// <summary>Docelowe udziały klas aktywów właściciela portfela (klasa → procent); bez planu - puste.</summary>
    public async Task<IReadOnlyDictionary<string, decimal>> GetTargetAllocationAsync(Guid userId, CancellationToken ct = default)
    {
        if (await GetUserSettingAsync(userId, SettingKeys.TargetAllocation, ct) is { Length: > 0 } json)
        {
            try
            {
                return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, decimal>>(json) ?? [];
            }
            catch (System.Text.Json.JsonException)
            {
                // Uszkodzony zapis - jak brak planu.
            }
        }

        return new Dictionary<string, decimal>();
    }

    /// <summary>
    /// Skład funduszy i ETF-ów właściciela portfela (walor → klasa składnika → procent); bez wpisów - puste. Skład scalonego duplikatu
    /// przechodzi na walor docelowy, o ile ten nie ma własnego (<see cref="InstrumentKeyedData"/>).
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, Dictionary<string, decimal>>> GetFundCompositionsAsync(Guid userId, CancellationToken ct = default)
    {
        if (await GetUserSettingAsync(userId, SettingKeys.FundCompositions, ct) is { Length: > 0 } json)
        {
            try
            {
                var saved = System.Text.Json.JsonSerializer.Deserialize<Dictionary<Guid, Dictionary<string, decimal>>>(json) ?? [];
                return saved.Count == 0 ? saved
                    : InstrumentKeyedData.Remap(saved, await transactions.GetInstrumentAliasesAsync(ct), (target, _) => target);
            }
            catch (System.Text.Json.JsonException)
            {
                // Uszkodzony zapis - jak brak składów.
            }
        }

        return new Dictionary<Guid, Dictionary<string, decimal>>();
    }

    /// <summary>Zapisuje skład jednego waloru; null albo pusty - usuwa (walor wraca do klasy swojego rodzaju).</summary>
    public async Task SetFundCompositionAsync(Guid userId, Guid instrumentId, IReadOnlyDictionary<string, decimal>? composition, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        var all = (await GetFundCompositionsAsync(userId, ct)).ToDictionary(c => c.Key, c => c.Value);
        if (composition is { Count: > 0 })
        {
            all[instrumentId] = composition.ToDictionary(c => c.Key, c => c.Value);
        }
        else
        {
            all.Remove(instrumentId);
        }

        await SetUserSettingAsync(userId, SettingKeys.FundCompositions, System.Text.Json.JsonSerializer.Serialize(all), ct);
    }

    public async Task SetTargetAllocationAsync(Guid userId, IReadOnlyDictionary<string, decimal> targets, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        await SetUserSettingAsync(userId, SettingKeys.TargetAllocation, System.Text.Json.JsonSerializer.Serialize(targets), ct);
    }

    /// <summary>Ryczałt od najmu użytkownika (Opis.txt pkt 54); bez zapisu albo z uszkodzonym - domyślne: wyliczany automatycznie, limit 100 000 zł, co miesiąc.</summary>
    public async Task<RentalTaxSettings> GetRentalTaxSettingsAsync(Guid userId, CancellationToken ct = default)
    {
        if (await GetUserSettingAsync(userId, SettingKeys.RentalTax, ct) is { Length: > 0 } json)
        {
            try
            {
                if (System.Text.Json.JsonSerializer.Deserialize<RentalTaxSettings>(json) is { } saved)
                {
                    return saved with { Paid = saved.Paid ?? [] };
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // Uszkodzony zapis - ustawienia domyślne.
            }
        }

        return new RentalTaxSettings();
    }

    public async Task SetRentalTaxSettingsAsync(Guid userId, RentalTaxSettings value, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        // Najwyżej 20 lat okresów miesięcznych - lista nie rośnie bez końca.
        var paid = value.Paid.Where(k => k.Length is >= 6 and <= 8).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).TakeLast(240).ToList();
        await SetUserSettingAsync(userId, SettingKeys.RentalTax, System.Text.Json.JsonSerializer.Serialize(value with { Paid = paid }), ct);
    }

    /// <summary>
    /// Lista instytucji zapisana przez starsze wersje w ustawieniu użytkownika (przed tabelą <c>Institutions</c>) - przenosi ją
    /// <see cref="InstitutionService"/>; bez zapisu, bez klucza albo uszkodzona - pusta.
    /// </summary>
    public async Task<IReadOnlyList<Institution>> GetLegacyInstitutionsAsync(Guid userId, CancellationToken ct = default)
    {
        if (await GetUserSettingAsync(userId, SettingKeys.Institutions, ct) is { Length: > 0 } json)
        {
            try
            {
                return System.Text.Json.JsonSerializer.Deserialize<List<Institution>>(json) ?? [];
            }
            catch (System.Text.Json.JsonException)
            {
                // Uszkodzony zapis - jak brak.
            }
        }

        return [];
    }

    /// <summary>Usuwa starszą listę instytucji z ustawień - po przeniesieniu do tabeli.</summary>
    public Task ClearLegacyInstitutionsAsync(Guid userId, CancellationToken ct = default) =>
        SetUserSettingAsync(userId, SettingKeys.Institutions, string.Empty, ct);

    /// <summary>
    /// Własne kursy użytkownika (Opis.txt pkt 83): walor → kursy od najstarszego; bez zapisu, bez klucza albo uszkodzone - pusto. Kursy
    /// scalonego duplikatu przechodzą na walor docelowy - w dniach, w których walor docelowy ma własny kurs, zostaje jego kurs.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<OwnPrice>>> GetOwnPricesAsync(Guid userId, CancellationToken ct = default)
    {
        if (await GetUserSettingAsync(userId, SettingKeys.OwnPrices, ct) is { Length: > 0 } json)
        {
            try
            {
                if (System.Text.Json.JsonSerializer.Deserialize<Dictionary<Guid, List<OwnPrice>>>(json) is { } saved)
                {
                    var own = saved.Where(p => p.Value is { Count: > 0 })
                        .ToDictionary(p => p.Key, p => (IReadOnlyList<OwnPrice>)p.Value.OrderBy(x => x.Date).ToList());
                    return own.Count == 0 ? own
                        : InstrumentKeyedData.Remap(own, await transactions.GetInstrumentAliasesAsync(ct), (target, duplicate) =>
                            target.Concat(duplicate.Where(d => target.All(t => t.Date != d.Date))).OrderBy(x => x.Date).ToList());
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // Uszkodzony zapis - bez własnych kursów.
            }
        }

        return new Dictionary<Guid, IReadOnlyList<OwnPrice>>();
    }

    public async Task SetOwnPricesAsync(Guid userId, IReadOnlyDictionary<Guid, IReadOnlyList<OwnPrice>> prices, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        var cleaned = prices.Where(p => p.Value.Count > 0).ToDictionary(p => p.Key, p => p.Value.OrderBy(x => x.Date).ToList());
        await SetUserSettingAsync(userId, SettingKeys.OwnPrices, System.Text.Json.JsonSerializer.Serialize(cleaned), ct);
    }

    /// <summary>Ustawienie użytkownika - odszyfrowane kluczem obszaru (<see cref="SettingKeys.AreaOf"/>); bez klucza null (wartość domyślna).</summary>
    public Task<string?> GetUserSettingAsync(Guid userId, string key, CancellationToken ct = default) =>
        repository.GetForUserAsync(userId, key, ct);

    public Task SetUserSettingAsync(Guid userId, string key, string value, CancellationToken ct = default) =>
        repository.SetForUserAsync(userId, key, value, ct);

    /// <summary>
    /// Stawki PIT, po których wpłaty na IKZE obniżają podatek - do ulgi w stopach po podatku: domyślna (bez ustawienia - ulga nieuwzględniana)
    /// i wyjątki dla wybranych lat.
    /// </summary>
    public async Task<IkzeReliefPlan> GetIkzeReliefAsync(Guid userId, CancellationToken ct = default)
    {
        var fallback = ParseBracket(await GetUserSettingAsync(userId, SettingKeys.IkzeReliefBracket, ct)) ?? IkzeReliefBracket.None;
        var years = new Dictionary<int, IkzeReliefBracket>();
        if (await GetUserSettingAsync(userId, SettingKeys.IkzeReliefBracketsByYear, ct) is { Length: > 0 } json)
        {
            try
            {
                foreach (var (year, value) in System.Text.Json.JsonSerializer.Deserialize<Dictionary<int, string>>(json) ?? [])
                {
                    if (ParseBracket(value) is { } bracket)
                    {
                        years[year] = bracket;
                    }
                }
            }
            catch (System.Text.Json.JsonException)
            {
                // Uszkodzony zapis - same stawki domyślne.
            }
        }

        return new IkzeReliefPlan(fallback, years);
    }

    public async Task SetIkzeReliefAsync(Guid userId, IkzeReliefPlan plan, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        if (plan.Years.Keys.Any(y => y is < 2012 or > 2100))
        {
            throw new DomainException("IKZE istnieje od 2012 r. - podaj rok od 2012.");
        }

        await SetUserSettingAsync(userId, SettingKeys.IkzeReliefBracket, plan.Default.ToString(), ct);
        await SetUserSettingAsync(userId, SettingKeys.IkzeReliefBracketsByYear,
            System.Text.Json.JsonSerializer.Serialize(plan.Years.OrderBy(y => y.Key).ToDictionary(y => y.Key, y => y.Value.ToString())), ct);
        events.RaisePortfolioChanged(userId); // stopy po podatku we Wskaźnikach liczą się od nowa
    }

    /// <summary>
    /// Limit odliczenia podatku zapłaconego za granicą od dywidend w PIT-38 właściciela portfela; bez ustawienia - stawka z umowy
    /// (ostrożniejszy wariant, zgodny ze stanowiskiem organów podatkowych).
    /// </summary>
    public async Task<ForeignTaxCreditLimit> GetForeignTaxCreditLimitAsync(Guid ownerId, CancellationToken ct = default) =>
        Enum.TryParse<ForeignTaxCreditLimit>(await GetUserSettingAsync(ownerId, SettingKeys.ForeignTaxCreditLimit, ct), out var limit) && Enum.IsDefined(limit)
            ? limit
            : ForeignTaxCreditLimit.TreatyRate;

    public async Task SetForeignTaxCreditLimitAsync(Guid userId, ForeignTaxCreditLimit limit, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        if (!Enum.IsDefined(limit))
        {
            throw new DomainException("Nieznany limit odliczenia podatku zagranicznego.");
        }

        await SetUserSettingAsync(userId, SettingKeys.ForeignTaxCreditLimit, limit.ToString(), ct);
        events.RaisePortfolioChanged(userId); // PIT-38 i stopy po podatku liczą się od nowa
    }

    private static IkzeReliefBracket? ParseBracket(string? value) =>
        Enum.TryParse<IkzeReliefBracket>(value, out var bracket) && Enum.IsDefined(bracket) ? bracket : null;

    /// <summary>Wydatki do zasady 3% / 4% (null - nie podano).</summary>
    public async Task<ExpensePlan?> GetExpensePlanAsync(Guid userId, CancellationToken ct = default)
    {
        var year = await GetUserSettingAsync(userId, SettingKeys.ExpensesBaseYear, ct);
        var amount = await GetUserSettingAsync(userId, SettingKeys.MonthlyExpenses, ct);
        return int.TryParse(year, NumberStyles.Integer, CultureInfo.InvariantCulture, out var y)
               && decimal.TryParse(amount, NumberStyles.Number, CultureInfo.InvariantCulture, out var a) && a > 0
            ? new ExpensePlan(y, a)
            : null;
    }

    public async Task SetExpensePlanAsync(Guid userId, ExpensePlan plan, int currentYear, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        if (plan.BaseYear < 2000 || plan.BaseYear > currentYear)
        {
            throw new DomainException($"Rok wydatków musi mieścić się w zakresie 2000-{currentYear}.");
        }

        if (plan.MonthlyExpenses is <= 0 or > 10_000_000)
        {
            throw new DomainException("Podaj średnie miesięczne wydatki większe od zera.");
        }

        await SetUserSettingAsync(userId, SettingKeys.ExpensesBaseYear, plan.BaseYear.ToString(CultureInfo.InvariantCulture), ct);
        await SetUserSettingAsync(userId, SettingKeys.MonthlyExpenses, MoneyMath.Round2(plan.MonthlyExpenses).ToString(CultureInfo.InvariantCulture), ct);
    }
}
