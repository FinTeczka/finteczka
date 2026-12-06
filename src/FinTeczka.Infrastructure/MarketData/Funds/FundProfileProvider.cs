using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Market;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Infrastructure.MarketData.Funds;

/// <summary>
/// Skład funduszu „na wskroś”: pełna lista pozycji od emitenta (po ISIN albo po nazwie funduszu); gdy emitent nie jest obsługiwany - gotowe podziały
/// krajów i sektorów po ISIN (Eulerpool, o ile administrator podał klucz); a gdy i tego brak albo fundusz jest syntetyczny - sektory, klasy
/// i największe pozycje ze źródła notowań (bez krajów). Fundusz w składzie innego funduszu jest rozwijany na własne pozycje.
/// </summary>
public sealed class FundProfileProvider(
    IEnumerable<IFundIssuerSource> issuers,
    ICorporateCalendarProvider quotes,
    ILogger<FundProfileProvider> logger,
    IFundBreakdownSource? breakdowns = null,
    TimeProvider? time = null) : IFundProfileProvider
{
    /// <summary>Tyle poziomów funduszy w funduszach jest rozwijanych.</summary>
    private const int MaxDepth = 2;

    public async Task<FundProfile?> GetAsync(FundQuery fund, CancellationToken ct = default)
    {
        FundProfile? profile = null;
        var synthetic = IsSynthetic(fund.Name);
        if (!synthetic && await HoldingsAsync(fund.Isin, fund.Name, 0, ct) is { Items.Count: > 0 } holdings)
        {
            profile = FundProfile.FromHoldings(holdings.Source, holdings.AsOf, holdings.Items, (time ?? TimeProvider.System).GetUtcNow().UtcDateTime);
        }

        // Emitent nieobsługiwany - kraje i sektory z gotowych podziałów po ISIN (fundusz syntetyczny pomijany jak u emitentów).
        if (profile is null && !synthetic && breakdowns is not null && fund.Isin is { Length: 12 } isin)
        {
            profile = await breakdowns.GetAsync(isin, ct);
        }
        else if (profile is { HasMetadata: false } && breakdowns is not null && fund.Isin is { Length: 12 } metaIsin)
        {
            // Fundusze ze składem od emitenta (Vanguard, iShares…) uzupełniamy o parametry ETF-u (TER, AUM, indeks) z Eulerpool.
            if (await breakdowns.GetMetadataAsync(metaIsin, ct) is { } meta)
            {
                profile = profile.WithMetadata(meta);
            }
        }

        // Źródło podało sektory akcji (albo fundusz ich nie ma) - źródło notowań niepotrzebne.
        if (profile is { HasSectors: true, UnassignedSectorShare: < 0.01m } || string.IsNullOrWhiteSpace(fund.QuoteSymbol))
        {
            return profile;
        }

        var fallback = await quotes.GetFundBreakdownAsync(fund.QuoteSymbol, ct);
        var result = profile is null || fallback is null ? profile ?? fallback : WithEquitySectors(profile, fallback);
        if (result is { HasMetadata: false } && breakdowns is not null && fund.Isin is { Length: 12 } fallbackIsin
            && await breakdowns.GetMetadataAsync(fallbackIsin, ct) is { } fallbackMeta)
        {
            result = result.WithMetadata(fallbackMeta);
        }

        return result;
    }

    /// <summary>
    /// Akcje bez sektora u emitenta dostają podział sektorów ze źródła notowań (w proporcjach jego części akcyjnej); źródło bez sektorów
    /// (same kraje) - sektory, klasy i, gdy ich nie podało, największe pozycje ze źródła notowań.
    /// </summary>
    private static FundProfile WithEquitySectors(FundProfile profile, FundProfile fallback)
    {
        if (!profile.HasSectors)
        {
            return fallback.HasSectors || profile.Top.Count == 0
                ? profile with
                {
                    Sectors = fallback.Sectors,
                    Classes = profile.Classes.Count > 0 ? profile.Classes : fallback.Classes,
                    Top = profile.Top.Count > 0 ? profile.Top : fallback.Top,
                    Source = $"{profile.Source} + {fallback.Source}",
                }
                : profile;
        }

        var merged = profile.WithEquitySectors(fallback.Sectors);
        return ReferenceEquals(merged, profile) ? profile : merged with { Source = $"{profile.Source} + {fallback.Source}" };
    }

    /// <summary>
    /// Fundusz syntetyczny (z nazwy) trzyma koszyk zastępczy, a ekspozycję daje kontrakt swap - lista pozycji emitenta nie mówi wtedy,
    /// w co fundusz naprawdę inwestuje.
    /// </summary>
    public static bool IsSynthetic(string fundName) =>
        fundName.Contains("Swap", StringComparison.OrdinalIgnoreCase) || fundName.Contains("Synthetic", StringComparison.OrdinalIgnoreCase);

    private async Task<IssuerHoldings?> HoldingsAsync(string? isin, string fundName, int depth, CancellationToken ct)
    {
        var named = issuers.Where(i => i.Matches(fundName)).ToList();
        foreach (var issuer in named.Count > 0 ? named : issuers)
        {
            // Po ISIN; walor bez ISIN (dodany z wyszukiwarki notowań) albo z ISIN-em klasy spoza spisu - po nazwie, u emitenta z nazwy funduszu.
            IssuerHoldings? holdings;
            try
            {
                holdings = isin is { Length: 12 } ? await issuer.GetAsync(isin, ct) : null;
                holdings ??= named.Count > 0 ? await issuer.GetByNameAsync(fundName, ct) : null;
            }
            catch (Exception ex) when (named.Count == 0 && (ex is not OperationCanceledException || !ct.IsCancellationRequested))
            {
                // Fundusz bez emitenta w nazwie jest szukany po ISIN u wszystkich emitentów - błąd jednego z nich (Xtrackers odpowiada 500 na ISIN
                // spoza swojej oferty) to „nie wiem”, a nie powód, by przerwać szukanie u pozostałych, w Eulerpool i w źródle notowań. Błąd
                // emitenta z nazwy funduszu dalej przerywa pobranie - zostaje jego ostatni skład.
                logger.LogDebug(ex, "Emitent {Issuer} nie odpowiedział dla {Isin}", issuer.Name, isin);
                continue;
            }

            if (holdings is null)
            {
                continue;
            }

            var items = new List<FundPosition>(holdings.Items.Count);
            foreach (var item in holdings.Items)
            {
                // Fundusz w funduszu (z ISIN): jego pozycje z wagą funduszu nadrzędnego; nieznany albo zbyt głęboko - zostaje jedną pozycją.
                if (item is { Class: FundAssetClass.Fund, Isin.Length: 12 } && depth + 1 < MaxDepth && !IsSynthetic(item.Name)
                    && await HoldingsAsync(item.Isin, item.Name, depth + 1, ct) is { Items.Count: > 0 } inner)
                {
                    items.AddRange(inner.Items.Select(x => x with { Weight = x.Weight * item.Weight }));
                }
                else
                {
                    items.Add(item);
                }
            }

            logger.LogDebug("Skład funduszu {Isin} od {Issuer}: {Count} pozycji", isin, holdings.Source, items.Count);
            return holdings with { Items = items };
        }

        return null;
    }
}

/// <summary>Składy funduszy bez dostępu do sieci (notowania syntetyczne) - niczego nie zwraca.</summary>
public sealed class NoFundProfileProvider : IFundProfileProvider
{
    public Task<FundProfile?> GetAsync(FundQuery fund, CancellationToken ct = default) => Task.FromResult<FundProfile?>(null);
}
