using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Services;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;
using FinTeczka.Infrastructure.MarketData.Eulerpool;

namespace FinTeczka.Infrastructure.MarketData.Funds;

/// <summary>Źródło gotowych podziałów funduszu po ISIN (kraje, sektory, największe pozycje) - bez pełnej listy pozycji, jaką dają emitenci.</summary>
public interface IFundBreakdownSource
{
    string Name { get; }

    /// <summary>Podziały funduszu; null - źródło wyłączone (brak klucza) albo nie zna funduszu. Błędy sieci i odmowy idą wyjątkiem.</summary>
    Task<FundProfile?> GetAsync(string isin, CancellationToken ct = default);

    /// <summary>Parametry ETF-u (TER, AUM, emitent, domicyl, indeks) po ISIN; null - brak klucza albo fundusz nieznany.</summary>
    Task<FundProfile?> GetMetadataAsync(string isin, CancellationToken ct = default) => Task.FromResult<FundProfile?>(null);
}

/// <summary>
/// Eulerpool - oficjalne API z darmowym kluczem, który administrator wpisuje w Ustawieniach: kraje, sektory i największe pozycje ETF-u po ISIN
/// (<c>/api/1/etf/countries|sectors|holdings/{ISIN}</c>, udziały w procentach). Pytany o fundusze, których emitent nie jest obsługiwany
/// (np. VanEck, WisdomTree) - przed źródłem notowań, które krajów nie podaje. Zapytania idą przez <see cref="EulerpoolClient"/> (klucz w nagłówku,
/// licznik i zapas limitu). Wynik każdego pobrania zapisuje <see cref="DataSourceMonitor"/> (źródło <see cref="DataSource.FundProfiles"/>):
/// odrzucony klucz albo awaria trafiają do administratorów.
/// </summary>
public sealed partial class EulerpoolFundSource(EulerpoolClient client, DataSourceMonitor monitor, TimeProvider? time = null) : IFundBreakdownSource
{
    public const string Provider = EulerpoolClient.Provider;

    public string Name => Provider;

    public async Task<FundProfile?> GetAsync(string isin, CancellationToken ct = default)
    {
        if (!await client.IsEnabledAsync(ct))
        {
            return null;
        }

        try
        {
            var id = Uri.EscapeDataString(isin.Trim().ToUpperInvariant());
            FundProfile? profile = null;
            // Kraje są tym, czego brakuje w źródle notowań; fundusz, którego Eulerpool nie zna (404), nie jest pytany o resztę.
            if (await client.GetAsync("etf/countries/" + id, ct) is { } countries)
            {
                var sectors = await client.GetAsync("etf/sectors/" + id, ct);
                var holdings = await client.GetAsync("etf/holdings/" + id, ct);
                var now = (time ?? TimeProvider.System).GetUtcNow().UtcDateTime;
                profile = Parse(countries, sectors, holdings, now);
                if (await client.GetAsync("etf/profile/" + id, ct) is { } metaJson
                    && ParseMetadata(metaJson, now) is { } meta)
                {
                    profile = profile is null ? meta : profile.WithMetadata(meta);
                }
            }

            await monitor.RecordSuccessAsync(DataSource.FundProfiles, Provider, ct);
            return profile;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            await monitor.RecordFailureAsync(DataSource.FundProfiles, Provider, DataSourceMonitor.Describe(ex), ct);
            throw;
        }
    }

    public async Task<FundProfile?> GetMetadataAsync(string isin, CancellationToken ct = default)
    {
        if (!await client.IsEnabledAsync(ct))
        {
            return null;
        }

        try
        {
            var id = Uri.EscapeDataString(isin.Trim().ToUpperInvariant());
            return await client.GetAsync("etf/profile/" + id, ct) is { } json
                ? ParseMetadata(json, (time ?? TimeProvider.System).GetUtcNow().UtcDateTime)
                : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or ApiQuotaExhaustedException or ApiKeyRejectedException
                                   || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }
    }

    /// <summary>Parametry ETF-u z <c>etf/profile/{ISIN}</c>: TER (<c>expenseRatio</c>), AUM, emitent, domicyl, indeks, stopa dywidendy.</summary>
    public static FundProfile? ParseMetadata(byte[]? json, DateTime updatedAtUtc)
    {
        if (json is null)
        {
            return null;
        }

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        // TER przychodzi w procentach (0,22 i 0,07 - pomiar skryptem tools/eulerpool-jednostki.sh, 1.12.2026), stopa dywidendy też
        // (jak w przeglądzie spółki; fundusze z pomiaru jej nie miały), aktywa - w pełnych jednostkach waluty funduszu. Bez przeliczania.
        var terRaw = EulerpoolClient.Number(root, "expenseRatio");
        decimal? ter = terRaw is > 0m and < 20m ? Math.Round(terRaw.Value, 3) : null;
        var divRaw = EulerpoolClient.Number(root, "dividendYield");
        decimal? divYield = divRaw is >= 0m and < 50m ? Math.Round(divRaw.Value, 2) : null;
        var aum = EulerpoolClient.Number(root, "aum");
        var isLeveraged = root.TryGetProperty("isLeveraged", out var lev) && lev.ValueKind == JsonValueKind.True;
        var isInverse = root.TryGetProperty("isInverse", out var inv) && inv.ValueKind == JsonValueKind.True;

        var meta = new FundProfile
        {
            Source = Provider,
            UpdatedAtUtc = updatedAtUtc,
            ExpenseRatioPercent = ter,
            Aum = aum is > 0m ? aum : null,
            AumCurrency = EulerpoolClient.Text(root, "currency"),
            Issuer = EulerpoolClient.Text(root, "etfCompany"),
            Domicile = EulerpoolClient.Text(root, "domicile"),
            TrackingIndex = EulerpoolClient.Text(root, "trackingIndex"),
            DividendYieldPercent = divYield,
            InceptionDate = EulerpoolClient.Date(root, "inceptionDate"),
            IsLeveraged = isLeveraged,
            IsInverse = isInverse,
        };
        return meta.HasMetadata ? meta : null;
    }

    /// <summary>
    /// Profil z odpowiedzi Eulerpool: kraje (<c>country</c> - nazwy angielskie, także urzędowe, np. „Korea”, „Czechia”), sektory części akcyjnej
    /// (<c>industry</c> - nazwy Morningstar/Yahoo albo GICS) i pełna lista pozycji (<c>name</c>, <c>isin</c>, <c>percent</c>, <c>assetType</c>,
    /// <c>updated_at</c>), z której są klasy aktywów, liczba i największe pozycje. Udziały w procentach zamienia na ułamki; sektory rozkłada na udział
    /// akcji z listy pozycji, obok obligacji i gotówki (bez listy - jak podane). Kraje, których nie rozpoznano, zostają poza podziałem
    /// (w Strukturze jako „Nieustalony”). Null - żadnych danych.
    /// </summary>
    public static FundProfile? Parse(byte[] countries, byte[]? sectors, byte[]? holdings, DateTime updatedAtUtc)
    {
        var countryShares = Sum(Shares(countries, "country").Select(c => (Countries.ToIso(c.Name), c.Share)));
        var equitySectors = Sum(Shares(sectors, "industry").Select(c => ((string?)InstrumentSectors.ToPolish(c.Name), c.Share)));
        var (positions, asOf) = Positions(holdings);
        var listed = FundProfile.FromHoldings(Provider, asOf, positions, updatedAtUtc);
        var profile = (listed.Classes.Count > 0 ? listed.WithEquitySectors(equitySectors) : listed with { Sectors = equitySectors })
            with { Countries = countryShares };
        return profile.IsEmpty ? null : profile;

        static Dictionary<string, decimal> Sum(IEnumerable<(string? Key, decimal Share)> shares) => shares
            .Where(s => s.Key is not null)
            .GroupBy(s => s.Key!, StringComparer.Ordinal)
            .Select(g => (g.Key, Share: g.Sum(s => s.Share)))
            .Where(s => s.Share >= 0.00005m)
            .OrderByDescending(s => s.Share)
            .ToDictionary(s => s.Key, s => Math.Round(s.Share, 4), StringComparer.Ordinal);
    }

    /// <summary>Pary „nazwa - udział (ułamek)” z tablicy obiektów z polem <paramref name="nameField"/> i udziałem <c>exposure</c> w procentach.</summary>
    private static IEnumerable<(string Name, decimal Share)> Shares(byte[]? json, string nameField)
    {
        foreach (var row in EulerpoolClient.Rows(json))
        {
            if (EulerpoolClient.Text(row, nameField) is { } name && EulerpoolClient.Number(row, "exposure") is > 0 and var percent)
            {
                yield return (name, FundHttp.FromPercent(percent));
            }
        }
    }

    /// <summary>Pozycje funduszu (bez kontraktów terminowych i nóg ujemnych) i dzień, na który je podano.</summary>
    private static (List<FundPosition> Positions, DateOnly? AsOf) Positions(byte[]? json)
    {
        var positions = new List<FundPosition>();
        DateOnly? asOf = null;
        foreach (var row in EulerpoolClient.Rows(json))
        {
            var name = EulerpoolClient.Text(row, "name") ?? EulerpoolClient.Text(row, "symbol");
            var type = EulerpoolClient.Text(row, "assetType");
            var isin = EulerpoolClient.Text(row, "isin") is { Length: 12 } code ? code.ToUpperInvariant() : null;
            // Kontrakty terminowe nie mają ISIN, a w nazwie skrót „Fut” (np. „US 10yr Ultra Fut Dec26”); spółki z „Option” w nazwie zostają.
            if (name is null || FundProfile.IsDerivative(type) || isin is null && (FundProfile.IsDerivative(name) || FuturesRegex().IsMatch(name))
                || EulerpoolClient.Number(row, "percent") is not { } percent || percent <= 0)
            {
                continue;
            }

            positions.Add(new FundPosition(name, FundHttp.FromPercent(percent)) { Isin = isin, Ticker = EulerpoolClient.Text(row, "symbol"), Class = ClassOf(type, name, isin) });
            if (EulerpoolClient.Text(row, "updated_at") is { } updated && DateTime.TryParse(updated, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var at)
                && (asOf is null || DateOnly.FromDateTime(at) > asOf))
            {
                asOf = DateOnly.FromDateTime(at);
            }
        }

        return (positions, asOf);
    }

    /// <summary>
    /// Rodzaj pozycji: z <c>assetType</c>, a gdy go brak (zwykle) - obligacja po kuponie w nazwie, papier z ISIN to akcja, a bez ISIN rozpoznaje się
    /// po nazwie (np. „US Treasury Bill” - obligacja, gotówka), inaczej - pozostałe.
    /// </summary>
    private static FundAssetClass ClassOf(string? type, string name, string? isin) =>
        type is not null ? FundProfile.ParseClass(type, FundAssetClass.Stock)
        : CouponRegex().IsMatch(name) ? FundAssetClass.Bond
        : isin is not null ? FundAssetClass.Stock
        : FundProfile.ParseClass(name);

    [GeneratedRegex(@"\bFUT\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FuturesRegex();

    [GeneratedRegex(@"\d+(?:[.,]\d+)?\s?%", RegexOptions.CultureInvariant)]
    private static partial Regex CouponRegex();
}
