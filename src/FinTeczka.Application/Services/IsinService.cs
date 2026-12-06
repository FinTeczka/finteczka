using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Settings;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Application.Services;

/// <summary>Wynik uzupełniania: walory z nowym ISIN-em i z poprawionym krajem emitenta.</summary>
public sealed record IsinFillResult(int Isins, int Countries);

/// <summary>
/// Uzupełnia ISIN i kraj emitenta walorów z rejestru spółek (Wikidata): spółka notowana pod symbolem waloru na jego giełdzie, a gdy jej tam
/// nie ma - spółka o podobnej nazwie. ISIN zapisujemy dopiero wtedy, gdy wyszukiwarka notowań prowadzi z niego do symbolu waloru - inne
/// notowanie tego samego funduszu albo akcje zwykłe zamiast kwitu mają inny symbol. Kraj emitenta to kraj spółki potwierdzony jej własnym
/// ISIN-em, także dla kwitów depozytowych (SMSN w Londynie → Korea Płd., TSM w Nowym Jorku → Tajwan). Zastępuje tylko kraj wzięty z giełdy
/// albo z prefiksu ISIN - kraju wpisanego ręcznie nie zmienia.
/// </summary>
public sealed class IsinService(
    IInstrumentRepository instruments,
    IMarketDataSource source,
    ISettingsRepository settings,
    MarketDataService marketData,
    AppEvents events,
    IAppClock clock,
    ILogger<IsinService> logger)
{
    /// <summary>Walor bez ISIN-u sprawdzany ponownie po tylu dniach (rejestr się uzupełnia).</summary>
    private const int RetryDays = 30;

    /// <summary>Walorów na jedno uruchomienie - zapytania idą po kolei, z przerwami.</summary>
    private const int MaxPerRun = 60;

    /// <summary>Przerwa między zapytaniami do usług zewnętrznych.</summary>
    internal static TimeSpan RequestPause { get; set; } = TimeSpan.FromMilliseconds(400);

    public async Task<IsinFillResult> FillMissingAsync(CancellationToken ct = default)
    {
        var today = clock.Today;
        var checks = await ReadChecksAsync(ct);
        var due = (await marketData.GetRefreshSetAsync(ct))
            .Where(i => i.Type is InstrumentType.Stock or InstrumentType.Etf or InstrumentType.Fund && !string.IsNullOrWhiteSpace(i.QuoteSymbol))
            // Każdy walor raz (kraj kwitu depozytowego z ISIN-em od brokera też trzeba sprawdzić), walor bez ISIN-u - ponownie po 30 dniach.
            .Where(i => !checks.TryGetValue(i.Id, out var at) || i.Isin is null && today.DayNumber - at.DayNumber >= RetryDays)
            .Take(MaxPerRun)
            .ToList();
        var patches = new Dictionary<Guid, Action<Instrument>>();
        int isins = 0, countries = 0;
        try
        {
            foreach (var group in due.GroupBy(i => (i.Exchange ?? string.Empty).ToUpperInvariant()))
            {
                var byTicker = await source.FindIssuersByTickersAsync(group.Key, group.Select(Ticker).Distinct().ToList(), ct);
                foreach (var instrument in group)
                {
                    var (isin, country) = await ResolveAsync(instrument, byTicker.GetValueOrDefault(Ticker(instrument)) ?? [], ct);
                    checks[instrument.Id] = today;
                    var oldCountry = instrument.Country;
                    var newCountry = country is not null && country != oldCountry && IsDerivedCountry(instrument) ? country : null;
                    if (isin is null && newCountry is null)
                    {
                        continue;
                    }

                    // Tylko pola wciąż takie, jak przy odczycie - ręczna zmiana w trakcie sprawdzania wygrywa.
                    patches[instrument.Id] = i =>
                    {
                        if (isin is not null && i.Isin is null)
                        {
                            i.Isin = isin;
                        }

                        if (newCountry is not null && i.Country == oldCountry)
                        {
                            i.Country = newCountry;
                        }
                    };
                    isins += isin is null ? 0 : 1;
                    countries += newCountry is null ? 0 : 1;
                }
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Limit zapytań albo niedostępna usługa - zapisujemy to, co już ustalone; reszta przy kolejnym uruchomieniu.
            logger.LogWarning(ex, "Uzupełnianie ISIN przerwane");
        }

        await settings.SetAsync(SettingKeys.IsinChecks, JsonSerializer.Serialize(checks.ToDictionary(c => c.Key.ToString(), c => c.Value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture))), ct);
        if (patches.Count > 0)
        {
            await instruments.PatchAsync(patches, ct);
            events.RaiseMarketDataUpdated();
        }

        return new IsinFillResult(isins, countries);
    }

    /// <summary>Nowy ISIN waloru (null - bez zmian) i kraj spółki, gdy jej tożsamość jest pewna.</summary>
    private async Task<(string? Isin, string? Country)> ResolveAsync(Instrument instrument, IReadOnlyList<IssuerInfo> byTicker, CancellationToken ct)
    {
        var issuers = byTicker;
        if (issuers.Count == 0 && instrument.Isin is null)
        {
            await Task.Delay(RequestPause, ct);
            issuers = await source.FindIssuersByNameAsync(SearchName(instrument.Name), ct);
        }

        var isin = instrument.Isin;
        IssuerInfo? confirmedBy = null;
        if (isin is null)
        {
            foreach (var (issuer, candidate) in issuers.SelectMany(x => x.Isins.Where(Isin.IsValid).Distinct().Select(c => (x, c))))
            {
                await Task.Delay(RequestPause, ct);
                if ((await source.SearchAsync(candidate, ct)).Any(r => r.Symbol.Equals(instrument.QuoteSymbol, StringComparison.OrdinalIgnoreCase)))
                {
                    (isin, confirmedBy) = (candidate, issuer);
                    break;
                }
            }
        }

        // Tożsamość spółki pewna przy symbolu na giełdzie waloru albo przy ISIN-ie potwierdzonym w wyszukiwarce; sama podobna nazwa - nie.
        IReadOnlyList<IssuerInfo> trusted = byTicker.Count > 0 ? byTicker : confirmedBy is not null ? [confirmedBy] : [];
        var country = HomeCountry(trusted)
                      ?? (isin is not null && !DepositaryReceipts.IsLikelyLondonReceipt(instrument) ? Countries.Normalize(isin[..2]) : null);
        return (instrument.Isin is null ? isin : null, country);
    }

    /// <summary>
    /// Kraj spółki potwierdzony jej własnym ISIN-em: kraj z rejestru, z którego prefiksem spółka ma ISIN (TSMC: Tajwan i ISIN TW…, obok ISIN-u
    /// kwitu US…). Kilka różnych albo żaden - nie zgadujemy (kraj w rejestrze bywa siedzibą zarządu, a nie kraj, który pobiera podatek).
    /// </summary>
    internal static string? HomeCountry(IReadOnlyList<IssuerInfo> issuers)
    {
        var homes = issuers.SelectMany(x => x.Countries.Intersect(x.Isins.Where(Isin.IsValid).Select(i => i[..2]))).Distinct().ToList();
        return homes.Count == 1 ? homes[0] : null;
    }

    /// <summary>Kraj wzięty z giełdy albo z prefiksu ISIN (do poprawy), a nie wpisany ręcznie.</summary>
    internal static bool IsDerivedCountry(Instrument i) =>
        i.Country is null
        || i.Country == InstrumentService.GuessCountry(i.Exchange, i.Type)
        || string.Equals(i.Exchange, "IOB", StringComparison.OrdinalIgnoreCase) && i.Country == "GB" // dawne zgadywanie z giełdy
        || i.Isin is { Length: >= 2 } isin && i.Country == Countries.Normalize(isin[..2]);

    private static string Ticker(Instrument i) => i.Symbol.Trim().ToUpperInvariant();

    /// <summary>Nazwa do wyszukiwania bez formy prawnej („Alior Bank S.A.” → „Alior Bank”).</summary>
    internal static string SearchName(string name)
    {
        string[] legal = ["spółka akcyjna", "spolka akcyjna", "s.a.", "sa", "inc.", "inc", "corp.", "corp", "corporation", "co.,", "co.", "ltd.", "ltd", "plc",
            "n.v.", "nv", "ag", "se", "s.p.a.", "spa", "asa", "a/s", "ab", "oyj", "llc", "l.p."];
        var words = name.Replace(",", " ").Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        while (words.Count > 1 && legal.Contains(words[^1].ToLowerInvariant()))
        {
            words.RemoveAt(words.Count - 1);
        }

        if (words.Count > 2 && legal.Contains($"{words[^2]} {words[^1]}".ToLowerInvariant()))
        {
            words.RemoveRange(words.Count - 2, 2);
        }

        return string.Join(' ', words);
    }

    private async Task<Dictionary<Guid, DateOnly>> ReadChecksAsync(CancellationToken ct)
    {
        var raw = await settings.GetAsync(SettingKeys.IsinChecks, ct);
        var result = new Dictionary<Guid, DateOnly>();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return result;
        }

        try
        {
            foreach (var (id, date) in JsonSerializer.Deserialize<Dictionary<string, string>>(raw) ?? [])
            {
                if (Guid.TryParse(id, out var guid) && DateOnly.TryParse(date, System.Globalization.CultureInfo.InvariantCulture, out var day))
                {
                    result[guid] = day;
                }
            }
        }
        catch (JsonException)
        {
            // Uszkodzony zapis - sprawdzamy od nowa.
        }

        return result;
    }
}
