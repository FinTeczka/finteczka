using FinTeczka.Domain.Common;

namespace FinTeczka.Domain.Utilities;

/// <summary>System rozliczeń prosumenta - jak rozliczana jest energia oddana do sieci.</summary>
public enum PvSettlement
{
    /// <summary>System opustów (net-metering) - instalacje przyłączone do 31.03.2022 r.</summary>
    NetMetering = 0,
    /// <summary>Net-billing - depozyt prosumencki z wartości energii oddanej, od 1.04.2022 r.</summary>
    NetBilling = 1,
}

/// <summary>Ceny do wyceny okresów: cena prądu w strefach i cena rynkowa 1 kWh oddanej według roku, roczny wzrost po ostatnim znanym roku.</summary>
public sealed record PvPriceTable(IReadOnlyDictionary<int, ElectricityPrice> Prices, IReadOnlyDictionary<int, decimal> ExportValues, decimal Growth)
{
    /// <summary>Cena w roku: z tabeli, przed pierwszym rokiem - pierwsza, po ostatnim - ostatnia powiększona o wzrost cen.</summary>
    public ElectricityPrice Price(int year)
    {
        if (Prices.Count == 0)
        {
            return new ElectricityPrice(0, 0);
        }

        var (known, factor) = Lookup(Prices.Keys, year);
        var basis = Prices[known];
        return factor == 1m ? basis : new ElectricityPrice(Math.Round(basis.Peak * factor, 4), Math.Round(basis.OffPeak * factor, 4));
    }

    /// <summary>Cena rynkowa 1 kWh oddanej w roku (zł, bez mnożnika depozytu): z tabeli, a bez niej - wbudowana (<see cref="ExportPrices.Default"/>).</summary>
    public decimal ExportPrice(int year)
    {
        var values = ExportValues.Count > 0 ? ExportValues : ExportPrices.Default;
        var (known, factor) = Lookup(values.Keys, year);
        return Math.Round(values[known] * factor, 4);
    }

    private (int Year, decimal Factor) Lookup(IEnumerable<int> years, int year)
    {
        var list = years.ToList();
        if (list.Contains(year))
        {
            return (year, 1m);
        }

        var earlier = list.Where(y => y < year).DefaultIfEmpty(int.MinValue).Max();
        return earlier == int.MinValue ? (list.Min(), 1m) : (earlier, (decimal)Math.Pow(1 + (double)Growth, year - earlier));
    }
}

/// <summary>Wycena okresu: strefy (autokonsumpcja i opusty), depozyt z jego zwrotem albo sprzedaż energii oddanej i opis zasady.</summary>
public sealed record PvPeriodValue(IReadOnlyList<PvZoneYear> Zones, decimal DepositPln, string Rule)
{
    public decimal Savings => Zones.Sum(z => z.Savings) + DepositPln;
}

/// <summary>
/// Wycena energii w systemach rozliczeń prosumenta (ustawa z 20.02.2015 r. o odnawialnych źródłach energii, t.j. Dz.U. 2026 poz. 68) - oszczędność
/// to rachunek bez fotowoltaiki (zużycie stref po cenie) minus rachunek z nią; pobór przesunięty magazynem między strefami
/// (<see cref="PvZoneFlow.GridShift"/>) kosztuje cenę swojej strefy:
/// <list type="bullet">
/// <item>system opustów (art. 4 ust. 1, ust. 4 pkt 2, ust. 5) - z energii oddanej odbiera się 0,8 kWh (instalacje powyżej 10 kW - 0,7; współczynnik
/// przy liczniku oddania) przez 12 miesięcy od końca miesiąca oddania, bez opłat za energię i dystrybucję zależnych od ilości; oszczędność strefy =
/// cena × (autokonsumpcja + odebrana, najwyżej pobór strefy);</item>
/// <item>net-billing (art. 4 ust. 1a-1b, art. 4b-4c) - wartość energii oddanej (cena rynkowa RCEm albo RCE, ujemna liczona jako 0 - art. 4b ust. 2
/// pkt 2 i ust. 7; od 1.02.2025 × <see cref="DepositFactor"/> - art. 4c ust. 4, art. 31 ustawy z Dz.U. 2024 poz. 1847) trafia do depozytu
/// prosumenckiego na 12 miesięcy (art. 4c ust. 5-6); depozyt pokrywa tylko należność za energię czynną z podatkami (art. 4c ust. 2-3 -
/// <see cref="EnergyShare"/> ceny brutto), dystrybucję zmienną płaci się od całego poboru (art. 4 ust. 4a-4c); niewykorzystany wraca najwyżej
/// do 20% wartości energii oddanej (RCEm), a przy cenie godzinowej RCE od 1.02.2025 - 30% (art. 4 ust. 11a); oszczędność = cena × autokonsumpcja
/// + wykorzystany depozyt i zwrot. Cenę RCE mają prosumenci od 1.07.2024 (art. 4b ust. 2), wcześniejsi - RCEm (art. 4b ust. 1);</item>
/// <item>oba systemy trwają <see cref="SupportYears"/> lat od pierwszego wprowadzenia energii (art. 40 ust. 1b-1c, art. 4b ust. 3; przejście
/// z opustów na net-billing nie wydłuża okresu - art. 4 ust. 1b). Co potem - przepisy nie mówią (stan na 21.11.2026); założenie: sprzedaż energii
/// oddanej po cenie rynkowej, autokonsumpcja dalej oszczędza pełną cenę.</item>
/// </list>
/// Okres na granicy dat (koniec wsparcia, mnożnik depozytu) - części według udziału produkcji PV.
/// </summary>
public static class PvSettlements
{
    /// <summary>Pierwszy dzień net-billingu dla nowych prosumentów.</summary>
    public static readonly DateOnly NetBillingFrom = new(2022, 4, 1);
    public const int SupportYears = 15;
    /// <summary>Zwrot niewykorzystanego depozytu - najwyżej taka część wartości energii oddanej (RCEm; art. 4 ust. 11a pkt 1).</summary>
    public const decimal RefundShare = 0.20m;
    /// <summary>Zwrot przy cenie godzinowej RCE od <see cref="DepositFactorFrom"/> (art. 4 ust. 11a pkt 2).</summary>
    public const decimal RceRefundShare = 0.30m;
    /// <summary>Pierwszy dzień ceny godzinowej RCE - prosumenci uruchomieni od tego dnia (art. 4b ust. 2).</summary>
    public static readonly DateOnly RceFrom = new(2024, 7, 1);
    /// <summary>Mnożnik wartości energii oddanej w depozycie (art. 4c ust. 4) - dla energii oddanej od <see cref="DepositFactorFrom"/>.</summary>
    public const decimal DepositFactor = 1.23m;
    public static readonly DateOnly DepositFactorFrom = new(2025, 2, 1);

    /// <summary>
    /// Udział energii czynnej (sprzedaż z akcyzą i VAT) w cenie brutto 1 kWh taryfy dwustrefowej - tę część rachunku może pokryć depozyt.
    /// TAURON G12w: szczyt 58-69% (2026: 62,7%), pozaszczyt 82-89% (2026: 81,5%) - taryfy TAURON Sprzedaż i TAURON Dystrybucja 2022-2026.
    /// </summary>
    public static decimal EnergyShare(TariffZone zone) => zone == TariffZone.OffPeak ? 0.82m : 0.63m;

    /// <summary>System według dnia uruchomienia: przed 1.04.2022 - opusty, później - net-billing.</summary>
    public static PvSettlement Default(DateOnly start) => start < NetBillingFrom ? PvSettlement.NetMetering : PvSettlement.NetBilling;

    public static string DisplayName(this PvSettlement settlement) => settlement == PvSettlement.NetMetering ? "system opustów" : "net-billing";

    /// <summary>Dzień, od którego energia oddana nie jest już rozliczana w systemie wsparcia.</summary>
    public static DateOnly SupportEnds(DateOnly pvStart) => pvStart.AddYears(SupportYears);

    /// <summary>Wycena okresu w systemie <paramref name="settlement"/>; po <see cref="SupportYears"/> latach od <paramref name="pvStart"/> - sprzedaż po cenie rynkowej.</summary>
    public static PvPeriodValue Value(PvFlowPeriod period, PvSettlement settlement, DateOnly pvStart, PvPriceTable prices)
    {
        var price = prices.Price(period.Year);
        var exportPrice = prices.ExportPrice(period.Year);
        var end = SupportEnds(pvStart);
        if (period.To < end)
        {
            return Within(period, settlement, pvStart, price, exportPrice);
        }

        var after = AfterSupport(period, price, exportPrice);
        if (period.From >= end)
        {
            return after;
        }

        var before = PvStorageModel.PvFraction(period.From, period.To, period.From, end.AddDays(-1));
        var within = Within(period, settlement, pvStart, price, exportPrice);
        return new PvPeriodValue(
            within.Zones.Zip(after.Zones, (w, a) => w with
            {
                Credit = Math.Round(w.Credit * before, 3), Offset = Math.Round(w.Offset * before, 3),
                Savings = MoneyMath.Round2(w.Savings * before + a.Savings * (1 - before)),
            }).ToList(),
            MoneyMath.Round2(within.DepositPln * before + after.DepositPln * (1 - before)), $"{within.Rule}, potem bez wsparcia");
    }

    private static PvPeriodValue Within(PvFlowPeriod period, PvSettlement settlement, DateOnly pvStart, ElectricityPrice price, decimal exportPrice)
    {
        if (settlement == PvSettlement.NetMetering)
        {
            return new PvPeriodValue(period.Zones.Select(f =>
            {
                var offset = Math.Min(f.Imported, f.Credit);
                var unit = price.For(f.TariffZone);
                return Zone(f, unit, offset, MoneyMath.Round2(unit * (f.SelfConsumed + offset - f.GridShift)));
            }).ToList(), 0m, PvSettlement.NetMetering.DisplayName());
        }

        // Mnożnik depozytu i wyższy zwrot (RCE) tylko dla energii oddanej od 1.02.2025 - w roku zmiany według udziału produkcji PV.
        var fromFeb2025 = period.To < DepositFactorFrom ? 0m
            : period.From >= DepositFactorFrom ? 1m
            : PvStorageModel.PvFraction(period.From, period.To, DepositFactorFrom, period.To);
        var market = period.Exported * exportPrice;
        var deposit = market * (1 + (DepositFactor - 1) * fromFeb2025);
        var energyBill = period.Zones.Sum(f => f.Imported * price.For(f.TariffZone) * EnergyShare(f.TariffZone));
        var used = Math.Min(deposit, energyBill);
        // Limit zwrotu od wartości energii oddanej - bez mnożnika (przepis nie wymienia go; ostrożnie).
        var refundShare = RefundShare + (pvStart >= RceFrom ? (RceRefundShare - RefundShare) * fromFeb2025 : 0m);
        var refund = Math.Min(deposit - used, market * refundShare);
        return new PvPeriodValue(period.Zones.Select(f => Zone(f, price.For(f.TariffZone), 0m, MoneyMath.Round2(price.For(f.TariffZone) * (f.SelfConsumed - f.GridShift))))
            .ToList(), MoneyMath.Round2(used + refund), PvSettlement.NetBilling.DisplayName());
    }

    /// <summary>Po okresie wsparcia: autokonsumpcja oszczędza pełną cenę, energia oddana - sprzedaż po cenie rynkowej (bez mnożnika depozytu).</summary>
    private static PvPeriodValue AfterSupport(PvFlowPeriod period, ElectricityPrice price, decimal exportPrice) =>
        new(period.Zones.Select(f => Zone(f, price.For(f.TariffZone), 0m, MoneyMath.Round2(price.For(f.TariffZone) * (f.SelfConsumed - f.GridShift)))).ToList(),
            MoneyMath.Round2(period.Exported * exportPrice), "bez wsparcia");

    private static PvZoneYear Zone(PvZoneFlow f, decimal unit, decimal offset, decimal savings) =>
        new(f.Zone, f.TariffZone, Math.Round(f.Imported, 3), Math.Round(f.Exported, 3), Math.Round(f.Credit, 3), Math.Round(offset, 3), Math.Round(f.SelfConsumed, 3),
            unit, savings);
}

/// <summary>
/// Wbudowana cena rynkowa 1 kWh oddanej (zł netto, bez mnożnika depozytu) według roku - średnia roczna ważona produkcją PV (profil PVGIS 5.3
/// dla środka Polski, panele na południe 35°) - do net-billingu, porównania systemów i sprzedaży po końcu wsparcia; użytkownik może ją zmienić
/// w tabeli cen:
/// <list type="bullet">
/// <item>2017-2023 - ceny godzinowe TGE RDN (przeliczone kursem NBP) ważone profilem PV - do symulacji lat sprzed net-billingu i jego początku;</item>
/// <item>2024-2026 - RCEm (PSE, po korektach) ważona miesięczną produkcją PV; 2026 - styczeń-październik. RCE godzinowa ważona produkcją była wyższa
/// (2024: 0,318, 2025: 0,290, 2026: 0,322 zł), ale nadwyżka oddawana do sieci skupia się w południe - jej wartość jest bliżej RCEm.</item>
/// </list>
/// Źródła: PSE (rynkowa miesięczna cena energii, ceny RCE), TGE RDN, PVGIS (JRC) - stan na 21.11.2026.
/// </summary>
public static class ExportPrices
{
    public static readonly IReadOnlyDictionary<int, decimal> Default = new Dictionary<int, decimal>
    {
        [2017] = 0.1781m,
        [2018] = 0.2623m,
        [2019] = 0.2577m,
        [2020] = 0.2148m,
        [2021] = 0.3658m,
        [2022] = 0.6737m,
        [2023] = 0.4498m,
        [2024] = 0.2824m,
        [2025] = 0.2496m,
        [2026] = 0.2707m,
    };
}
