using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.Settings;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Application.Services;

/// <summary>Kraje funduszu odczytane z wklejonej tabeli: kod kraju → ułamek aktywów oraz wiersze, których nie udało się rozpoznać.</summary>
public sealed record PastedCountries(IReadOnlyDictionary<string, decimal> Shares, IReadOnlyList<string> Unrecognized)
{
    public decimal TotalPercent => Shares.Values.Sum() * 100m;
}

/// <summary>
/// Składy funduszy i ETF-ów „na wskroś” (rozwinięcie Opis.txt pkt 66): kraje, sektory i największe pozycje funduszu z publicznych danych
/// emitenta albo - gdy emitent nie jest obsługiwany - sektory i pozycje ze źródła notowań. Dane są publiczne i wspólne: zapisane
/// w ustawieniu globalnym, odświeżane w zadaniach dziennych (fundusze w czyichś operacjach) i na żądanie w zakładce Struktura.
/// Kraje funduszu, którego źródła nie podają, właściciel portfela może wkleić sam (ustawienie użytkownika, klucz portfela).
/// </summary>
public sealed partial class FundProfileService(
    ISettingsRepository settings,
    SettingsService userSettings,
    IMarketDataSource source,
    IInstrumentRepository instruments,
    ITransactionRepository transactions,
    IUserRepository users,
    AppEvents events,
    IAppClock clock,
    ILogger<FundProfileService> logger)
{
    /// <summary>Skład świeższy niż tyle nie jest pobierany ponownie (emitenci aktualizują go codziennie albo co miesiąc).</summary>
    public static readonly TimeSpan Freshness = TimeSpan.FromDays(7);
    /// <summary>Odświeżenie na żądanie pomija skład pobrany w ostatniej godzinie.</summary>
    public static readonly TimeSpan ManualRefreshGap = TimeSpan.FromHours(1);
    /// <summary>Tyle funduszy najwyżej odświeża jeden przebieg zadania dziennego - reszta w kolejnych.</summary>
    public const int MaxPerRun = 12;
    private static readonly SemaphoreSlim WriteGate = new(1, 1);

    public static bool Supports(Instrument instrument) => instrument.IsActive && instrument.Type is InstrumentType.Etf or InstrumentType.Fund;

    public async Task<IReadOnlyDictionary<Guid, FundProfile>> GetAllAsync(CancellationToken ct = default)
    {
        if (await settings.GetAsync(SettingKeys.FundProfiles, ct) is not { Length: > 0 } json)
        {
            return new Dictionary<Guid, FundProfile>();
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<Guid, FundProfile>>(json) ?? [];
        }
        catch (JsonException)
        {
            return new Dictionary<Guid, FundProfile>();
        }
    }

    /// <summary>Składy widziane w portfelu właściciela: wspólne dane ze źródeł, z krajami wpisanymi przez niego ręcznie w miejscu krajów ze źródła.</summary>
    public async Task<IReadOnlyDictionary<Guid, FundProfile>> GetForOwnerAsync(Guid ownerId, CancellationToken ct = default)
    {
        var all = await GetAllAsync(ct);
        var manual = await GetManualCountriesAsync(ownerId, ct);
        if (manual.Count == 0)
        {
            return all;
        }

        var merged = all.ToDictionary(p => p.Key, p => p.Value);
        foreach (var (id, countries) in manual)
        {
            merged[id] = (merged.GetValueOrDefault(id) ?? new FundProfile()) with { Countries = countries, ManualCountries = true };
        }

        return merged;
    }

    /// <summary>
    /// Zadanie dzienne: składy funduszy i ETF-ów, które są w czyichś operacjach - brakujące i starsze niż <see cref="Freshness"/>, najwyżej
    /// <see cref="MaxPerRun"/> na przebieg. Fundusz nieznany żadnemu źródłu dostaje pusty wpis, żeby nie pytać o niego codziennie.
    /// Zwraca liczbę pobranych składów.
    /// </summary>
    public async Task<int> RefreshAsync(CancellationToken ct = default)
    {
        var used = (await transactions.GetInstrumentIdsInUseAsync(ct)).ToHashSet();
        var targets = (await instruments.GetAllAsync(ct)).Where(i => used.Contains(i.Id) && Supports(i)).ToList();
        var known = await GetAllAsync(ct);
        var fetched = await FetchAsync(targets.Where(i => IsStale(known.GetValueOrDefault(i.Id), i, Freshness))
            .OrderBy(i => known.GetValueOrDefault(i.Id)?.UpdatedAtUtc ?? DateTime.MinValue).Take(MaxPerRun).ToList(), ct);

        // Wpisy funduszy, których nikt już nie ma, wypadają - zbiór nie rośnie bez końca.
        await SaveAsync(all => fetched.Count == 0 && all.Keys.All(used.Contains) ? null
            : Merged(all.Where(e => used.Contains(e.Key)), fetched), ct);
        return fetched.Count(f => !f.Value.IsEmpty);
    }

    /// <summary>
    /// Składy wskazanych funduszy na żądanie (zakładka Struktura): pobierane, gdy ich nie ma albo są nieświeże, a z <paramref name="force"/> -
    /// także świeże, o ile nie z ostatniej godziny. Skład waloru, któremu od pobrania dopisano albo zmieniono ISIN, pobiera się zawsze.
    /// Błędy źródeł nie przerywają strony. Zwraca liczbę pobranych składów.
    /// </summary>
    public async Task<int> EnsureAsync(IReadOnlyCollection<Guid> instrumentIds, bool force = false, CancellationToken ct = default)
    {
        var known = await GetAllAsync(ct);
        var targets = (await instruments.GetAllAsync(ct))
            .Where(i => instrumentIds.Contains(i.Id) && Supports(i) && IsStale(known.GetValueOrDefault(i.Id), i, force ? ManualRefreshGap : Freshness))
            .ToList();
        var fetched = await FetchAsync(targets, ct);
        if (fetched.Count > 0)
        {
            await SaveAsync(all => Merged(all, fetched), ct);
        }

        return fetched.Count(f => !f.Value.IsEmpty);
    }

    /// <summary>
    /// Pobiera skład jednego funduszu od nowa, bez względu na to, kiedy był pobrany (przycisk przy funduszu - np. po poprawieniu nazwy
    /// albo danych waloru). Dotychczasowy skład zostaje, jeśli źródła nie odpowiedzą. Zwraca, czy źródła znają fundusz.
    /// </summary>
    public async Task<bool> RefetchAsync(Guid userId, Guid instrumentId, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        var targets = (await instruments.GetAllAsync(ct)).Where(i => i.Id == instrumentId && Supports(i)).ToList();
        var fetched = await FetchAsync(targets, ct, includeMetadata: true);
        if (fetched.Count > 0)
        {
            await SaveAsync(all => Merged(all, fetched), ct);
        }

        return fetched.Values.Any(p => !p.IsEmpty);
    }

    /// <summary>
    /// Pobiera od nowa składy funduszy w użyciu, które nie mają krajów (np. dotąd tylko sektory ze źródła notowań) - po zapisaniu klucza
    /// Eulerpool, żeby kraje pojawiły się od razu, a nie po tygodniu. Najwyżej <see cref="MaxPerRun"/> funduszy; dotychczasowy skład zostaje,
    /// jeśli źródła nie odpowiedzą. Zwraca, ile funduszy ma teraz kraje.
    /// </summary>
    public async Task<int> RefetchWithoutCountriesAsync(Guid userId, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        var used = (await transactions.GetInstrumentIdsInUseAsync(ct)).ToHashSet();
        var known = await GetAllAsync(ct);
        var targets = (await instruments.GetAllAsync(ct))
            .Where(i => used.Contains(i.Id) && Supports(i) && known.GetValueOrDefault(i.Id) is not { HasCountries: true })
            .Take(MaxPerRun)
            .ToList();
        var fetched = await FetchAsync(targets, ct);
        if (fetched.Count > 0)
        {
            await SaveAsync(all => Merged(all, fetched), ct);
        }

        return fetched.Values.Count(p => p.HasCountries);
    }

    /// <summary>Skład do pobrania: nie ma go, jest starszy niż <paramref name="age"/> albo walor dostał od tamtej pory inny ISIN.</summary>
    private bool IsStale(FundProfile? profile, Instrument fund, TimeSpan age) =>
        profile is null || clock.UtcNow - profile.UpdatedAtUtc > age || !string.Equals(profile.QueriedIsin, fund.Isin, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Zapisane składy z nowo pobranymi; pusty wynik (źródła nie znalazły funduszu - np. chwilowo) nie zastępuje dobrego składu dla tego samego
    /// ISIN-u - zostaje on z dawną datą, więc kolejny przebieg spróbuje znowu. Wcześniej pobrane metadane ETF (TER, AUM…) zostają zachowane,
    /// gdy odświeżenie automatyczne pobrało sam skład od emitenta albo z Yahoo (bez zużywania limitu Eulerpool).
    /// </summary>
    private static Dictionary<Guid, FundProfile> Merged(IEnumerable<KeyValuePair<Guid, FundProfile>> stored, IReadOnlyDictionary<Guid, FundProfile> fetched)
    {
        var result = stored.ToDictionary(e => e.Key, e => e.Value);
        foreach (var (id, profile) in fetched)
        {
            var known = result.GetValueOrDefault(id);
            var sameIsin = known is not null && string.Equals(known.QueriedIsin, profile.QueriedIsin, StringComparison.OrdinalIgnoreCase);
            if (profile.IsEmpty && sameIsin && !known!.IsEmpty)
            {
                continue;
            }

            result[id] = sameIsin && known!.HasMetadata && !profile.HasMetadata ? profile.WithMetadata(known) : profile;
        }

        return result;
    }

    private async Task<Dictionary<Guid, FundProfile>> FetchAsync(IReadOnlyList<Instrument> funds, CancellationToken ct, bool includeMetadata = false)
    {
        var fetched = new Dictionary<Guid, FundProfile>();
        foreach (var fund in funds)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var profile = await source.GetFundProfileAsync(new FundQuery(fund.Isin, fund.QuoteSymbol, fund.Name, includeMetadata), ct);
                fetched[fund.Id] = (profile ?? new FundProfile()) with { UpdatedAtUtc = clock.UtcNow, QueriedIsin = fund.Isin };
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
            {
                logger.LogInformation("Składy funduszy: limit zapytań u źródła - pozostałe fundusze w kolejnym przebiegu");
                break;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Źródło chwilowo nie odpowiada albo zmieniło format (także błąd parsera) - zostaje dotychczasowy skład, kolejna próba
                // w następnym przebiegu; pozostałe fundusze idą dalej.
                logger.LogInformation(ex, "Składy funduszy: brak danych dla {Symbol}", fund.Symbol);
            }
        }

        return fetched;
    }

    // --- Kraje wpisane ręcznie ---

    /// <summary>Kraje funduszy wklejone przez właściciela (walor → kraj → udział); kraje scalonego duplikatu przechodzą na walor docelowy bez własnych.</summary>
    public async Task<IReadOnlyDictionary<Guid, Dictionary<string, decimal>>> GetManualCountriesAsync(Guid ownerId, CancellationToken ct = default)
    {
        if (await userSettings.GetUserSettingAsync(ownerId, SettingKeys.FundCountries, ct) is { Length: > 0 } json)
        {
            try
            {
                var saved = JsonSerializer.Deserialize<Dictionary<Guid, Dictionary<string, decimal>>>(json) ?? [];
                return saved.Count == 0 ? saved
                    : InstrumentKeyedData.Remap(saved, await transactions.GetInstrumentAliasesAsync(ct), (target, _) => target);
            }
            catch (JsonException)
            {
                // Uszkodzony zapis - jak brak.
            }
        }

        return new Dictionary<Guid, Dictionary<string, decimal>>();
    }

    /// <summary>
    /// Zapisuje kraje funduszu z wklejonej tabeli „kraj – procent” (pusty tekst usuwa je - wracają kraje ze źródła). Zwraca odczytane kraje
    /// z wierszami, których nie rozpoznano.
    /// </summary>
    public async Task<PastedCountries> SaveManualCountriesAsync(Guid userId, Guid instrumentId, string? text, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        var pasted = ParseCountries(text);
        if (!string.IsNullOrWhiteSpace(text) && pasted.Shares.Count == 0)
        {
            throw new DomainException("Nie rozpoznano żadnego kraju. Wklej wiersze w postaci „kraj procent”, np. „Stany Zjednoczone 62,5%”.");
        }

        if (pasted.TotalPercent > 100.5m)
        {
            throw new DomainException($"Udziały krajów dają razem {pasted.TotalPercent:0.##}% - więcej niż 100%.");
        }

        var all = (await GetManualCountriesAsync(userId, ct)).ToDictionary(c => c.Key, c => c.Value);
        if (pasted.Shares.Count == 0)
        {
            all.Remove(instrumentId);
        }
        else
        {
            all[instrumentId] = pasted.Shares.ToDictionary(p => p.Key, p => p.Value);
        }

        await userSettings.SetUserSettingAsync(userId, SettingKeys.FundCountries, JsonSerializer.Serialize(all), ct);
        events.RaisePortfolioChanged(userId);
        return pasted;
    }

    /// <summary>
    /// Czyta tabelę skopiowaną ze strony emitenta albo porównywarki: w każdym wierszu nazwa kraju (po polsku, po angielsku albo kod ISO)
    /// i liczba w procentach, w dowolnej kolejności. Wiersze „Inne”, „Other”, „Pozostałe”, „Gotówka” są pomijane - to reszta bez kraju.
    /// </summary>
    public static PastedCountries ParseCountries(string? text)
    {
        var shares = new Dictionary<string, decimal>(StringComparer.Ordinal);
        var unrecognized = new List<string>();
        foreach (var raw in (text ?? string.Empty).Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || NumberRegex().Match(line) is not { Success: true } number)
            {
                continue;
            }

            var name = (line[..number.Index] + " " + line[(number.Index + number.Length)..]).Trim(' ', '\t', ';', ':', '|', '-', '–', '%', ',', '.');
            if (!decimal.TryParse(number.Groups["value"].Value.Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var percent) || percent <= 0)
            {
                continue;
            }

            if (Countries.ToIso(name) is { } code)
            {
                shares[code] = shares.GetValueOrDefault(code) + percent / 100m;
            }
            else if (!RestRegex().IsMatch(name))
            {
                unrecognized.Add(line);
            }
        }

        return new PastedCountries(shares.ToDictionary(p => p.Key, p => Math.Round(p.Value, 4)), unrecognized);
    }

    [GeneratedRegex(@"(?<value>\d+(?:[.,]\d+)?)\s*%?(?=\s*$)|(?<=^\s*)(?<value>\d+(?:[.,]\d+)?)\s*%?", RegexOptions.CultureInvariant)]
    private static partial Regex NumberRegex();

    [GeneratedRegex(@"^(inne|inny|pozosta\w*|other\w*|rest|cash\w*|got[oó]wka\w*|sonstige\w*|razem|suma|total)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RestRegex();

    /// <summary>Usuwa składy funduszy pobrane z usługi danych (ręcznie przez administratora - <see cref="HubDataMaintenance"/>); wynik - liczba walorów.</summary>
    public async Task<int> RemoveHubDataAsync(CancellationToken ct = default)
    {
        var removed = 0;
        await SaveAsync(all =>
        {
            var kept = all.Where(p => p.Value.Origin != DataOrigin.Hub).ToDictionary(p => p.Key, p => p.Value);
            removed = all.Count - kept.Count;
            return removed == 0 ? null : kept;
        }, ct);
        return removed;
    }

    /// <summary>Odczyt, zmiana i zapis całego zbioru pod blokadą - zadanie dzienne i odświeżanie na żądanie nie nadpisują sobie wpisów. Null - bez zmian.</summary>
    private async Task SaveAsync(Func<IReadOnlyDictionary<Guid, FundProfile>, Dictionary<Guid, FundProfile>?> change, CancellationToken ct)
    {
        await WriteGate.WaitAsync(ct);
        try
        {
            if (change(await GetAllAsync(ct)) is { } updated)
            {
                await settings.SetAsync(SettingKeys.FundProfiles, JsonSerializer.Serialize(updated), ct);
            }
        }
        finally
        {
            WriteGate.Release();
        }
    }
}
