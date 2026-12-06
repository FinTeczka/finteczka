using FinTeczka.Domain.Common;

namespace FinTeczka.Domain.Utilities;

/// <summary>Strefa taryfy dwustrefowej (G12W): szczyt - dzień w dni robocze, pozaszczyt - noc, część dnia i weekendy.</summary>
public enum TariffZone
{
    Peak = 0,
    OffPeak = 1,
}

/// <summary>Cena brutto 1 kWh w strefach (energia i opłaty zmienne - tyle kosztuje prąd, którego nie trzeba kupić dzięki fotowoltaice).</summary>
public sealed record ElectricityPrice(decimal Peak, decimal OffPeak)
{
    public decimal For(TariffZone zone) => zone == TariffZone.OffPeak ? OffPeak : Peak;
}

public static class TariffZones
{
    /// <summary>Strefa licznika z nazwy: „noc”, „pozaszczyt”, „weekend” albo „T2” - pozaszczyt, pozostałe - szczyt.</summary>
    public static TariffZone Guess(string meterName)
    {
        var name = meterName.ToLowerInvariant();
        return name.Contains("noc", StringComparison.Ordinal) || name.Contains("pozaszczyt", StringComparison.Ordinal)
               || name.Contains("weekend", StringComparison.Ordinal) || name.Contains("t2", StringComparison.Ordinal)
            ? TariffZone.OffPeak
            : TariffZone.Peak;
    }

    public static string DisplayName(this TariffZone zone) => zone == TariffZone.OffPeak ? "pozaszczyt" : "szczyt";
}

/// <summary>Instalacja fotowoltaiczna do rachunku zwrotu: dzień uruchomienia, koszt, to, co go obniżyło, i system rozliczeń.</summary>
public sealed record PvInstallation
{
    public DateOnly StartDate { get; init; }
    /// <summary>Koszt instalacji brutto.</summary>
    public decimal CostPln { get; init; }
    /// <summary>Dotacja (np. Mój Prąd).</summary>
    public decimal SubsidyPln { get; init; }
    /// <summary>Zwrot podatku z ulgi termomodernizacyjnej.</summary>
    public decimal TaxReliefPln { get; init; }
    /// <summary>Zapłacona gotówką - porównanie z tym, ile dałyby te pieniądze w obligacjach skarbowych EDO.</summary>
    public bool PaidInCash { get; init; } = true;
    /// <summary>System rozliczeń prosumenta; null - według dnia uruchomienia (<see cref="PvSettlements.Default"/>).</summary>
    public PvSettlement? Settlement { get; init; }

    public decimal NetCostPln => Math.Max(0, CostPln - SubsidyPln - TaxReliefPln);
    public PvSettlement EffectiveSettlement => Settlement ?? PvSettlements.Default(StartDate);
}

/// <summary>Skąd autokonsumpcja w okresie.</summary>
public enum PvSelfSource
{
    None = 0,
    /// <summary>Z licznika produkcji (falownik): produkcja minus oddanie.</summary>
    Production = 1,
    /// <summary>Szacunek ze średniego zużycia z dwóch lat przed uruchomieniem.</summary>
    Baseline = 2,
}

public static class PvSelfSources
{
    public static string DisplayName(this PvSelfSource source) => source switch
    {
        PvSelfSource.Production => "produkcja z falownika",
        PvSelfSource.Baseline => "szacunek z zużycia sprzed PV",
        _ => "pominięta",
    };
}

/// <summary>
/// Przepływy energii w strefie licznika zużycia w okresie (kWh): pobór z sieci, oddanie do sieci (liczniki oddania rozliczane z tym licznikiem),
/// współczynnik opustu oddania (system opustów) i autokonsumpcja. <paramref name="GridShift"/> - część poboru, która nie jest zużyciem strefy:
/// ładowanie magazynu z sieci (dodatnie) albo pobór zastąpiony energią z sieci zmagazynowaną w innej strefie (ujemne); zużycie strefy to
/// pobór + autokonsumpcja - <paramref name="GridShift"/>.
/// </summary>
public sealed record PvZoneFlow(Guid MeterId, string Zone, TariffZone TariffZone, decimal Imported, decimal Exported, decimal Ratio, decimal SelfConsumed,
    decimal GridShift = 0m)
{
    /// <summary>Energia do odebrania w opustach.</summary>
    public decimal Credit => Exported * Ratio;

    public PvZoneFlow Scaled(decimal factor) => this with
    {
        Imported = Imported * factor, Exported = Exported * factor, SelfConsumed = SelfConsumed * factor, GridShift = GridShift * factor,
    };
}

/// <summary>Okres rachunku (rok albo jego część) - z odczytów albo prognoza - i przepływy energii w strefach.</summary>
public sealed record PvFlowPeriod(int Year, DateOnly From, DateOnly To, bool Projected, IReadOnlyList<PvZoneFlow> Zones, PvSelfSource Source)
{
    public int Days => To.DayNumber - From.DayNumber + 1;
    public decimal Imported => Zones.Sum(z => z.Imported);
    public decimal Exported => Zones.Sum(z => z.Exported);
    public decimal SelfConsumed => Zones.Sum(z => z.SelfConsumed);
}

/// <summary>
/// Strefa w roku: pobór z sieci, oddanie, energia do odebrania w opustach (oddanie × współczynnik), odebrana (najwyżej pobór),
/// autokonsumpcja, cena i oszczędność (w systemie opustów cena × (autokonsumpcja + odebrana), w net-billingu cena × autokonsumpcja -
/// depozyt liczony dla całego okresu).
/// </summary>
public sealed record PvZoneYear(string Zone, TariffZone TariffZone, decimal Imported, decimal Exported, decimal Credit, decimal Offset, decimal SelfConsumed,
    decimal Price, decimal Savings);

/// <summary>
/// Rok rachunku zwrotu - z odczytów albo prognoza; <paramref name="DepositPln"/> - wykorzystany depozyt prosumencki i zwrot nadpłaty (net-billing),
/// <paramref name="Settlement"/> - jak rozliczona energia oddana; wartość obligacji to wartość kosztu netto w EDO na koniec okresu (po podatku).
/// </summary>
public sealed record PvPaybackYear(int Year, DateOnly From, DateOnly To, bool Projected, IReadOnlyList<PvZoneYear> Zones, string SelfConsumptionSource,
    decimal CumulativeSavings, decimal? BondValue, decimal DepositPln = 0m, string? Settlement = null)
{
    public decimal Savings => Zones.Sum(z => z.Savings) + DepositPln;
    public decimal Imported => Zones.Sum(z => z.Imported);
    public decimal Exported => Zones.Sum(z => z.Exported);
    public decimal Offset => Zones.Sum(z => z.Offset);
    public decimal SelfConsumed => Zones.Sum(z => z.SelfConsumed);
}

public sealed record PvPaybackResult
{
    public required PvInstallation Installation { get; init; }
    public IReadOnlyList<PvPaybackYear> Years { get; init; } = [];
    /// <summary>Dzień, w którym oszczędności zrównały się z kosztem netto (null - nie w horyzoncie).</summary>
    public DateOnly? SimplePayback { get; init; }
    /// <summary>Dzień, w którym oszczędności dogoniły wartość kosztu netto w obligacjach EDO (tylko zakup za gotówkę).</summary>
    public DateOnly? BondPayback { get; init; }
    public bool HasBondComparison { get; init; }
    public decimal SavingsToDate { get; init; }
    /// <summary>Oszczędność roczna, od której liczona jest prognoza (średnia z ostatnich pełnych lat, po cenach z ostatniego roku z odczytów).</summary>
    public decimal AnnualSavings { get; init; }
    /// <summary>System rozliczeń, w którym policzono zwrot.</summary>
    public PvSettlement Settlement { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>
/// Przepływy energii instalacji: okresy z odczytów (lata od uruchomienia do ostatniego odczytu), prognoza do <see cref="Horizon"/>
/// i podstawa prognozy - rok przeciętny (średnia z ostatnich pełnych lat) w roku ostatniego odczytu.
/// </summary>
public sealed record PvFlows(IReadOnlyList<PvFlowPeriod> Actual, IReadOnlyList<PvFlowPeriod> Forecast, PvFlowPeriod? Basis, DateOnly? LastReading,
    IReadOnlyList<string> Warnings)
{
    public IEnumerable<PvFlowPeriod> All => Actual.Concat(Forecast);
    public DateOnly Horizon => Forecast.Count > 0 ? Forecast[^1].To : Actual.Count > 0 ? Actual[^1].To : DateOnly.MinValue;
}

/// <summary>
/// Zwrot z fotowoltaiki: w każdej strefie autokonsumpcja z licznika produkcji (produkcja - oddanie, w strefach jak oddanie), a bez jego odczytów -
/// szacunek: średnie dzienne zużycie strefy z dwóch lat przed uruchomieniem minus pobór. Po ostatnim odczycie - prognoza ze średniej
/// z ostatnich pełnych lat, ceny lat bez danych z ostatniej znanej i założonego wzrostu cen. Energię oddaną wycenia system rozliczeń
/// (<see cref="PvSettlements"/>: opusty albo net-billing). Zwrot prosty: oszczędności = koszt netto; przy zakupie za gotówkę także zwrot
/// wobec obligacji: oszczędności = wartość, jaką miałby koszt netto w obligacjach EDO.
/// </summary>
public static class PvPaybackCalculator
{
    public const int HorizonYears = 25;
    private const int BaselineDays = 730;
    private const decimal ProductionCoverage = 0.9m;

    /// <summary>Zgodność z wcześniejszym wywołaniem: ceny bez tabeli wartości energii oddanej, prognoza do <see cref="HorizonYears"/> lat od uruchomienia.</summary>
    public static PvPaybackResult Calculate(PvInstallation installation, IReadOnlyList<UtilityMeter> meters, IReadOnlyList<UtilityReading> readings,
        IReadOnlyDictionary<int, ElectricityPrice> prices, Func<UtilityMeter, TariffZone> zoneOf, Func<DateOnly, decimal?>? bondValue, decimal priceGrowth)
    {
        var table = new PvPriceTable(prices, new Dictionary<int, decimal>(), priceGrowth);
        var flows = Flows(installation, meters, readings, zoneOf, installation.StartDate.Year + HorizonYears);
        return Calculate(installation, flows, table, bondValue, prices.Count == 0);
    }

    /// <summary>
    /// Przepływy energii w okresach: lata z odczytów (<paramref name="adjustActual"/> - np. przepływy bez działającego magazynu) i prognoza
    /// do końca roku <paramref name="lastYear"/>.
    /// </summary>
    /// <param name="zoneOf">Strefa taryfy licznika zużycia.</param>
    public static PvFlows Flows(PvInstallation installation, IReadOnlyList<UtilityMeter> meters, IReadOnlyList<UtilityReading> readings,
        Func<UtilityMeter, TariffZone> zoneOf, int lastYear, Func<PvFlowPeriod, PvFlowPeriod>? adjustActual = null)
    {
        var warnings = new List<string>();
        var electricity = meters.Where(m => m.Medium == UtilityMedium.Electricity).ToList();
        var intervals = electricity.ToDictionary(m => m.Id, m => UtilityConsumption.Intervals(readings.Where(r => r.MeterId == m.Id)));
        var consumption = electricity.Where(m => m.Role == UtilityMeterRole.Consumption).OrderBy(m => m.SortOrder).ThenBy(m => m.Name).ToList();
        var exports = electricity.Where(m => m.Role == UtilityMeterRole.Export && consumption.Any(c => c.Id == m.BalanceMeterId)).ToList();
        var production = electricity.Where(m => m.Role == UtilityMeterRole.Production).ToList();
        var start = installation.StartDate;
        PvFlows Empty() => new([], [], null, null, warnings);
        if (consumption.Count == 0)
        {
            warnings.Add("Brak liczników zużycia prądu - dodaj je w zakładce Liczniki.");
            return Empty();
        }

        if (exports.Count == 0)
        {
            warnings.Add("Brak liczników energii oddanej powiązanych z licznikami zużycia - bez oddania oszczędność to tylko autokonsumpcja.");
        }

        var lastDate = consumption.SelectMany(c => readings.Where(r => r.MeterId == c.Id)).Select(r => (DateOnly?)r.Date).Max();
        if (lastDate is not { } last || last <= start)
        {
            warnings.Add($"Brak odczytów prądu po uruchomieniu instalacji ({start:dd.MM.yyyy}).");
            return Empty();
        }

        // Szacunek autokonsumpcji: średnie dzienne zużycie strefy z dwóch lat przed uruchomieniem (gdy odczyty obejmują co najmniej 90 dni).
        var baseline = consumption.ToDictionary(c => c.Id, c =>
        {
            var (amount, days) = UtilityConsumption.Between(intervals[c.Id], start.AddDays(-BaselineDays), start.AddDays(-1));
            return days >= 90 ? amount / days : (decimal?)null;
        });
        if (production.Count == 0 && baseline.Values.All(b => b is null))
        {
            warnings.Add("Brak odczytów produkcji i zużycia sprzed uruchomienia - autokonsumpcja pominięta (zwrot zaniżony).");
        }

        var actual = new List<PvFlowPeriod>();
        for (var year = start.Year; year <= last.Year; year++)
        {
            var from = Max(start, new DateOnly(year, 1, 1));
            var to = Min(new DateOnly(year, 12, 31), last);
            if (to < from)
            {
                continue;
            }

            var flows = consumption.Select(c =>
            {
                var own = exports.Where(e => e.BalanceMeterId == c.Id)
                    .Select(e => (Amount: UtilityConsumption.Between(intervals[e.Id], from, to).Amount, Ratio: e.NetMeteringRatio ?? UtilityConsumption.DefaultNetMeteringRatio))
                    .ToList();
                var exported = own.Sum(e => e.Amount);
                var ratio = exported > 0 ? own.Sum(e => e.Amount * e.Ratio) / exported
                    : own.Count > 0 ? own.Average(e => e.Ratio) : UtilityConsumption.DefaultNetMeteringRatio;
                return new PvZoneFlow(c.Id, c.Name, zoneOf(c), UtilityConsumption.Between(intervals[c.Id], from, to).Amount, exported, ratio, 0);
            }).ToList();
            var days = to.DayNumber - from.DayNumber + 1;
            var (withSelf, selfSource) = SelfConsumption(flows, production, intervals, baseline, from, to, days);
            var period = new PvFlowPeriod(year, from, to, false, withSelf, selfSource);
            actual.Add(adjustActual?.Invoke(period) ?? period);
        }

        // Prognoza: średnia z ostatnich (najwyżej dwóch) pełnych lat kalendarzowych, a bez nich - ostatni okres przeliczony na rok.
        var full = actual.Where(a => a.Days >= 365).TakeLast(2).ToList();
        var periods = full.Count > 0 ? full : actual.TakeLast(1).ToList();
        var zones = periods
            .SelectMany(a => a.Zones.Select(f => (f, Scale: (a.Days >= 365 ? 1m : 365m / a.Days) / periods.Count)))
            .GroupBy(x => x.f.MeterId)
            .Select(g => g.First().f with
            {
                Imported = g.Sum(x => x.f.Imported * x.Scale), Exported = g.Sum(x => x.f.Exported * x.Scale),
                SelfConsumed = g.Sum(x => x.f.SelfConsumed * x.Scale), GridShift = g.Sum(x => x.f.GridShift * x.Scale),
            })
            .ToList();
        var source = actual[^1].Source;
        var basis = new PvFlowPeriod(last.Year, new DateOnly(last.Year, 1, 1), new DateOnly(last.Year, 12, 31), true, zones, source);

        // Reszta roku ostatniego odczytu (np. II półrocze po odczycie z 30.06) - część rocznej prognozy proporcjonalnie do dni;
        // bez niej ten okres nie trafiał nigdzie, a dzień zwrotu wychodził później.
        var forecast = new List<PvFlowPeriod>();
        var lastYearEnd = new DateOnly(last.Year, 12, 31);
        if (last < lastYearEnd)
        {
            var share = (decimal)(lastYearEnd.DayNumber - last.DayNumber) / 365m;
            forecast.Add(new PvFlowPeriod(last.Year, last.AddDays(1), lastYearEnd, true, zones.Select(z => z.Scaled(share)).ToList(), source));
        }

        for (var year = last.Year + 1; year <= lastYear; year++)
        {
            forecast.Add(new PvFlowPeriod(year, new DateOnly(year, 1, 1), new DateOnly(year, 12, 31), true, zones, source));
        }

        return new PvFlows(actual, forecast, basis, last, warnings);
    }

    /// <summary>Zwrot instalacji w jej systemie rozliczeń: lata z odczytów i prognoza, aż oszczędności dogonią koszt netto (i jego wartość w obligacjach).</summary>
    public static PvPaybackResult Calculate(PvInstallation installation, PvFlows flows, PvPriceTable prices, Func<DateOnly, decimal?>? bondValue,
        bool noPrices = false)
    {
        var warnings = flows.Warnings.ToList();
        var settlement = installation.EffectiveSettlement;
        var empty = new PvPaybackResult { Installation = installation, Warnings = warnings, Settlement = settlement };
        if (noPrices)
        {
            warnings.Add("Brak cen prądu - wpisz je w tabeli cen.");
            return empty;
        }

        if (flows.Actual.Count == 0)
        {
            return empty;
        }

        var cost = installation.NetCostPln;
        var rows = new List<PvPaybackYear>();
        decimal cumulative = 0;
        foreach (var period in flows.All)
        {
            var reached = cumulative >= cost && (bondValue is null || rows.Count == 0 || rows[^1].BondValue is not { } reachedBond || cumulative >= reachedBond);
            if (period.Projected && (reached || flows.Basis is null || period.Year > installation.StartDate.Year + HorizonYears))
            {
                break; // oba zwroty już nastąpiły albo koniec horyzontu - dalsza prognoza niepotrzebna
            }

            var value = PvSettlements.Value(period, settlement, installation.StartDate, prices);
            if (period.Projected && value.Savings <= 0)
            {
                break;
            }

            cumulative += value.Savings;
            rows.Add(new PvPaybackYear(period.Year, period.From, period.To, period.Projected, value.Zones, period.Source.DisplayName(), cumulative,
                bondValue?.Invoke(period.To), value.DepositPln, value.Rule));
        }

        var annual = flows.Basis is { } basis ? PvSettlements.Value(basis, settlement, installation.StartDate, prices).Savings : 0m;
        return new PvPaybackResult
        {
            Installation = installation,
            Years = rows,
            SimplePayback = Payback.Crossing(rows.Select(r => (r.To, (decimal?)(r.CumulativeSavings - cost))), installation.StartDate, cost),
            BondPayback = bondValue is null ? null
                : Payback.Crossing(rows.Select(r => (r.To, r.CumulativeSavings - r.BondValue)), installation.StartDate, cost),
            HasBondComparison = bondValue is not null,
            SavingsToDate = rows.Where(r => !r.Projected).Sum(r => r.Savings),
            AnnualSavings = MoneyMath.Round2(annual),
            Settlement = settlement,
            Warnings = warnings,
        };
    }

    /// <summary>
    /// Autokonsumpcja w strefach: z produkcji (gdy odczyty falownika obejmują okres) - produkcja minus oddanie, podzielona jak oddanie
    /// (bez oddania - na strefy szczytu); inaczej szacunek z zużycia sprzed uruchomienia.
    /// </summary>
    private static (IReadOnlyList<PvZoneFlow> Flows, PvSelfSource Source) SelfConsumption(List<PvZoneFlow> flows, List<UtilityMeter> production,
        Dictionary<Guid, IReadOnlyList<ConsumptionInterval>> intervals, Dictionary<Guid, decimal?> baseline, DateOnly from, DateOnly to, int days)
    {
        var produced = production.Select(p => UtilityConsumption.Between(intervals[p.Id], from, to)).ToList();
        if (produced.Count > 0 && produced.All(p => p.CoveredDays >= days * ProductionCoverage))
        {
            var exported = flows.Sum(f => f.Exported);
            var self = Math.Max(0, produced.Sum(p => p.Amount) - exported);
            var peaks = flows.Count(f => f.TariffZone == TariffZone.Peak);
            return (flows.Select(f => f with
            {
                SelfConsumed = exported > 0 ? self * f.Exported / exported : f.TariffZone == TariffZone.Peak && peaks > 0 ? self / peaks : 0,
            }).ToList(), PvSelfSource.Production);
        }

        if (baseline.Values.Any(b => b is not null))
        {
            return (flows.Select(f => f with { SelfConsumed = baseline[f.MeterId] is { } daily ? Math.Max(0, daily * days - f.Imported) : 0 }).ToList(),
                PvSelfSource.Baseline);
        }

        return (flows, PvSelfSource.None);
    }

    private static DateOnly Max(DateOnly a, DateOnly b) => a > b ? a : b;

    private static DateOnly Min(DateOnly a, DateOnly b) => a < b ? a : b;
}

/// <summary>Dzień zwrotu z oszczędności narastająco.</summary>
public static class Payback
{
    /// <summary>
    /// Dzień, w którym różnica (oszczędności narastająco minus próg - koszt albo jego wartość w obligacjach) staje się nieujemna - liniowo
    /// w obrębie okresu; przed pierwszym okresem różnica to minus koszt. Okres bez różnicy (np. bez wyceny obligacji) jest pomijany.
    /// </summary>
    public static DateOnly? Crossing(IEnumerable<(DateOnly To, decimal? Gap)> periods, DateOnly start, decimal cost)
    {
        if (cost <= 0)
        {
            return start;
        }

        var (previousDate, previousGap) = (start.AddDays(-1), -cost);
        foreach (var (to, value) in periods)
        {
            if (value is not { } gap)
            {
                continue;
            }

            if (gap >= 0)
            {
                var span = to.DayNumber - previousDate.DayNumber;
                var share = gap - previousGap == 0 ? 1 : (double)(-previousGap / (gap - previousGap));
                return previousDate.AddDays((int)Math.Ceiling(span * share));
            }

            (previousDate, previousGap) = (to, gap);
        }

        return null;
    }
}
