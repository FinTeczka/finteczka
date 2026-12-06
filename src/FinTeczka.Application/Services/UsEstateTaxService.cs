using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Tax;

namespace FinTeczka.Application.Services;

/// <summary>
/// Walor w majątku spadkowym USA - wartość ze wszystkich rachunków razem (także IKE i IKZE: podatek USA nie zna polskich opakowań);
/// <paramref name="ValueUsdAtUsBrokers"/> - część na rachunkach u brokerów z USA (<see cref="UsEstateTax.ReleasedAfterIrsCertificate"/>).
/// </summary>
public sealed record UsEstatePosition(Instrument Instrument, decimal ValueUsd, decimal ValuePln, IReadOnlyList<string> Accounts, UsSitus Situs,
    decimal ValueUsdAtUsBrokers = 0m);

/// <summary>
/// Szacunek podatku od spadków USA (<see cref="UsEstateTax"/>): aktywa położone w USA w dolarach i złotych, próg 60 000 USD, szacowany podatek
/// i kwity depozytowe (ADR) o niepewnym statusie - poza sumą.
/// </summary>
public sealed record UsEstateTaxEstimate(IReadOnlyList<UsEstatePosition> Positions, IReadOnlyList<UsEstatePosition> Uncertain, decimal? UsdPln)
{
    public decimal SitusUsd => Positions.Sum(p => p.ValueUsd);
    /// <summary>Część u brokerów z USA - wydają papiery dopiero po zaświadczeniu IRS; z progiem porównywana osobno, podatek liczy się od całości.</summary>
    public decimal AtUsBrokersUsd => Positions.Sum(p => p.ValueUsdAtUsBrokers);
    /// <summary>Część u brokerów spoza USA (konta zbiorcze) - ten sam obowiązek podatkowy, spadek wydawany według polskich dokumentów.</summary>
    public decimal ElsewhereUsd => SitusUsd - AtUsBrokersUsd;
    public decimal SitusPln => Positions.Sum(p => p.ValuePln);
    public bool OverThreshold => SitusUsd > UsEstateTax.ExemptionUsd;
    public decimal ExcessUsd => Math.Max(0m, SitusUsd - UsEstateTax.ExemptionUsd);
    public decimal TaxUsd => UsEstateTax.Tax(SitusUsd);
    public decimal? TaxPln => Pln(TaxUsd);
    /// <summary>Kwota w dolarach w złotych - tym samym kursem co wycena portfela (spójnie z wartościami walorów w złotych).</summary>
    public decimal? Pln(decimal usd) => UsdPln is { } rate ? Math.Round(usd * rate, 2) : null;
    /// <summary>Do progu zostało (ujemne - próg przekroczony).</summary>
    public decimal HeadroomUsd => UsEstateTax.ExemptionUsd - SitusUsd;
}

/// <summary>Podatek od spadków USA dla portfela właściciela - strona Podatki i pierwsze kroki w czerwonej teczce.</summary>
public sealed class UsEstateTaxService(PortfolioService portfolio, FxService fx)
{
    public async Task<UsEstateTaxEstimate> GetAsync(Guid viewerId, Guid ownerId, CancellationToken ct = default)
    {
        var snapshot = await portfolio.GetSnapshotAsync(viewerId, ownerId, ct);
        return Estimate(snapshot.Holdings, await UsdPlnAsync(ct));
    }

    /// <summary>
    /// Kurs USD/PLN wyceny portfela (bieżący: notowanie pary walut albo ostatni NBP) - wartości walorów w złotych, dolarach i podatek w złotych
    /// liczone jednym kursem, bez rozjazdu między kursem rynkowym a kursem NBP.
    /// </summary>
    public async Task<decimal?> UsdPlnAsync(CancellationToken ct = default) => UsdPln(await fx.GetCurrentRatesAsync(ct));

    public static decimal? UsdPln(IReadOnlyDictionary<string, decimal> currentRates) =>
        currentRates.TryGetValue(Currencies.Usd, out var rate) && rate > 0 ? rate : null;

    /// <summary>
    /// Pozycje walorów z USA zsumowane po walorze. Wartość w dolarach: walor notowany w USD - wprost, inny - z wartości w złotych kursem USD/PLN
    /// (bez kursu - pominięty z ostrzeżeniem w opisie strony).
    /// </summary>
    public static UsEstateTaxEstimate Estimate(IEnumerable<HoldingView> holdings, decimal? usdPln)
    {
        var positions = holdings
            .Where(h => h.Quantity > 0)
            .Select(h => (Holding: h, Situs: UsEstateTax.Situs(h.Instrument)))
            .Where(x => x.Situs != UsSitus.No)
            .GroupBy(x => x.Holding.Instrument.Id)
            .Select(g =>
            {
                var first = g.First();
                decimal Usd(HoldingView h) => Currencies.Normalize(h.Instrument.Currency) == Currencies.Usd
                    ? h.ValueInCurrency
                    : usdPln is > 0 and var rate ? h.ValuePln / rate : 0m;
                return new UsEstatePosition(first.Holding.Instrument, Math.Round(g.Sum(x => Usd(x.Holding)), 2), g.Sum(x => x.Holding.ValuePln),
                    g.Select(x => x.Holding.AccountLabel).Distinct().ToList(), first.Situs,
                    Math.Round(g.Where(x => UsEstateTax.ReleasedAfterIrsCertificate(x.Holding.Broker)).Sum(x => Usd(x.Holding)), 2));
            })
            .OrderByDescending(p => p.ValueUsd)
            .ToList();
        return new UsEstateTaxEstimate(positions.Where(p => p.Situs == UsSitus.Yes).ToList(), positions.Where(p => p.Situs == UsSitus.Uncertain).ToList(), usdPln);
    }
}
