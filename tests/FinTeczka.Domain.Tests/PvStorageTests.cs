using FinTeczka.Domain.Utilities;

namespace FinTeczka.Domain.Tests;

public class PvStorageTests
{
    private static readonly Guid Day = Guid.NewGuid();
    private static readonly Guid Night = Guid.NewGuid();

    /// <summary>Rok 2025 w jednej strefie: pobór, oddanie (opust 0,8) i autokonsumpcja.</summary>
    private static PvFlowPeriod OneZone(decimal imported, decimal exported, decimal self, int year = 2025) =>
        new(year, new DateOnly(year, 1, 1), new DateOnly(year, 12, 31), false,
            [new PvZoneFlow(Day, "Prąd", TariffZone.Peak, imported, exported, 0.8m, self)], PvSelfSource.Production);

    private static PvFlowPeriod TwoZones(int year = 2025) =>
        new(year, new DateOnly(year, 1, 1), new DateOnly(year, 12, 31), false,
        [
            new PvZoneFlow(Day, "Prąd dzień", TariffZone.Peak, 1800, 3000, 0.8m, 1200),
            new PvZoneFlow(Night, "Prąd noc", TariffZone.OffPeak, 1200, 1000, 0.8m, 300),
        ], PvSelfSource.Production);

    private static PvStorage Storage(decimal capacity = 10, bool grid = false) =>
        new() { CapacityKwh = capacity, EfficiencyPercent = 90, CostPln = 20000, GridCharging = grid };

    private static readonly PvPriceTable Prices = new(new Dictionary<int, ElectricityPrice> { [2025] = new(1.00m, 0.50m) },
        new Dictionary<int, decimal> { [2025] = 0.30m }, 0m);

    private static readonly DateOnly YearStart = new(2025, 1, 1);
    private static readonly DateOnly YearEnd = new(2025, 12, 31);

    [Fact]
    public void Storage_moves_surplus_to_the_evening_within_capacity_and_import_and_keeps_consumption()
    {
        var period = OneZone(imported: 3000, exported: 4000, self: 1500);

        var small = PvStorageModel.Shift(period, Storage(5), YearStart, YearEnd, YearStart, Prices.Price(2025));
        var large = PvStorageModel.Shift(period, Storage(20), YearStart, YearEnd, YearStart, Prices.Price(2025));
        var with = PvStorageModel.With(period, large);

        Assert.True(small.DeliveredFromPv > 300 && small.DeliveredFromPv < large.DeliveredFromPv);
        Assert.True(large.DeliveredFromPv < 3000); // zimą brak nadwyżki, w nocy nie więcej niż pobór
        Assert.Equal(Math.Round(large.DeliveredFromPv / 0.9m, 0), Math.Round(large.ChargedFromPv, 0));
        Assert.Equal(0m, large.DeliveredFromGrid);
        Assert.Equal(period.Imported + period.SelfConsumed, with.Imported + with.SelfConsumed, 2); // zużycie bez zmian
        Assert.Equal(period.Exported - large.ChargedFromPv, with.Exported, 2);
        var back = PvStorageModel.Without(with, large);
        Assert.Equal((period.Imported, period.Exported, period.SelfConsumed), (Math.Round(back.Imported, 2), Math.Round(back.Exported, 2), Math.Round(back.SelfConsumed, 2)));
    }

    [Fact]
    public void Storage_works_only_from_its_start_and_loses_capacity_with_age()
    {
        var period = OneZone(imported: 3000, exported: 4000, self: 1500);

        var fromJuly = PvStorageModel.Shift(period, Storage(), new DateOnly(2025, 7, 1), YearEnd, new DateOnly(2025, 7, 1), Prices.Price(2025));
        var whole = PvStorageModel.Shift(period, Storage(), YearStart, YearEnd, YearStart, Prices.Price(2025));
        var tenYearsOld = PvStorageModel.Shift(period, Storage(), YearStart, YearEnd, new DateOnly(2015, 1, 1), Prices.Price(2025));

        Assert.InRange(fromJuly.DeliveredFromPv, whole.DeliveredFromPv * 0.3m, whole.DeliveredFromPv * 0.7m);
        Assert.True(tenYearsOld.DeliveredFromPv < whole.DeliveredFromPv);
    }

    [Fact]
    public void In_net_metering_with_a_surplus_storage_saves_nothing_and_in_net_billing_it_saves_the_price_minus_the_deposit_value()
    {
        var period = OneZone(imported: 3000, exported: 4000, self: 1500, year: 2026); // cały rok z mnożnikiem depozytu (od 1.02.2025)
        var shift = new StorageShift(ChargedFromPv: 1000m / 0.9m, DeliveredFromPv: 1000m, 0, 0);
        var with = PvStorageModel.With(period, shift);
        var start = new DateOnly(2020, 1, 1);

        decimal Gain(PvSettlement system) =>
            PvSettlements.Value(with, system, start, Prices).Savings - PvSettlements.Value(period, system, start, Prices).Savings;

        // Opusty: 0,8 × 4000 = 3200 ≥ pobór 3000 - prąd już „za darmo”, magazyn nic nie daje.
        Assert.Equal(0m, Gain(PvSettlement.NetMetering));
        // Net-billing: 1000 kWh po 1 zł zamiast 1111 kWh w depozycie po 0,30 zł × 1,23 (depozyt w całości wykorzystany na energię czynną).
        Assert.Equal(Math.Round(1000m - 1000m / 0.9m * 0.30m * PvSettlements.DepositFactor, 2), Gain(PvSettlement.NetBilling), 1);
    }

    [Fact]
    public void In_net_metering_without_a_surplus_storage_recovers_the_missing_fifth_minus_losses()
    {
        var period = OneZone(imported: 5000, exported: 4000, self: 1500);
        var shift = new StorageShift(1000m / 0.9m, 1000m, 0, 0);
        var start = new DateOnly(2020, 1, 1);

        var gain = PvSettlements.Value(PvStorageModel.With(period, shift), PvSettlement.NetMetering, start, Prices).Savings
                   - PvSettlements.Value(period, PvSettlement.NetMetering, start, Prices).Savings;

        Assert.Equal(111.11m, gain, 1); // 1000 × (1 - 0,8 / 0,9) × 1 zł
    }

    [Fact]
    public void Grid_charging_moves_cheap_off_peak_energy_to_the_peak_only_when_it_pays_after_losses()
    {
        var period = TwoZones();

        var cheapNight = PvStorageModel.Shift(period, Storage(grid: true), YearStart, YearEnd, YearStart, new ElectricityPrice(1.00m, 0.50m));
        var dearNight = PvStorageModel.Shift(period, Storage(grid: true), YearStart, YearEnd, YearStart, new ElectricityPrice(1.00m, 0.95m));
        var with = PvStorageModel.With(period, cheapNight);

        Assert.True(cheapNight.DeliveredFromGrid > 0);
        Assert.Equal(Math.Round(cheapNight.DeliveredFromGrid / 0.9m, 1), Math.Round(cheapNight.ChargedFromGrid, 1));
        Assert.Equal(0m, dearNight.DeliveredFromGrid);
        var peak = with.Zones.Single(z => z.TariffZone == TariffZone.Peak);
        var offPeak = with.Zones.Single(z => z.TariffZone == TariffZone.OffPeak);
        Assert.True(peak.Imported < 1800 && offPeak.Imported > 1200 - cheapNight.DeliveredFromPv);
    }

    [Fact]
    public void Net_billing_deposit_gets_the_1_23_factor_from_february_2025_and_hourly_price_prosumers_get_back_up_to_30_percent()
    {
        // Pobór 1000 kWh po 1 zł (energia czynna 63%), oddanie 5000 kWh po 0,30 zł - depozyt dużo większy niż energia do pokrycia.
        decimal Deposit(int year, DateOnly start) => PvSettlements.Value(OneZone(1000, 5000, 0, year), PvSettlement.NetBilling, start,
            Prices with { Prices = new Dictionary<int, ElectricityPrice> { [year] = new(1.00m, 0.50m) } }).DepositPln;

        Assert.Equal(630m + 300m, Deposit(2026, new DateOnly(2023, 5, 1))); // RCEm: zwrot do 20% z 1500 zł
        Assert.Equal(630m + 450m, Deposit(2026, new DateOnly(2024, 8, 1))); // RCE: zwrot do 30% od 1.02.2025
        Assert.Equal(630m + 300m, Deposit(2024, new DateOnly(2024, 8, 1))); // przed lutym 2025 - 20%
        var withFactor = PvSettlements.Value(OneZone(5000, 5000, 0, 2026), PvSettlement.NetBilling, new DateOnly(2023, 5, 1),
            Prices with { Prices = new Dictionary<int, ElectricityPrice> { [2026] = new(1.00m, 0.50m) } }).DepositPln;
        Assert.Equal(1845m, withFactor); // 1500 zł × 1,23 w całości na energię czynną (5000 × 0,63)
    }

    [Fact]
    public void Grid_charging_costs_the_off_peak_price_and_pays_only_where_the_peak_is_not_already_covered_by_net_metering()
    {
        // Dzień: oddanie z opustem 2400 ≥ pobór 1800 - szczyt już „za darmo”; noc: opust 800 < pobór 1200.
        var period = TwoZones(2026);
        var shift = PvStorageModel.Shift(period, Storage(grid: true), new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31), new DateOnly(2026, 1, 1),
            new ElectricityPrice(1.00m, 0.50m));
        var start = new DateOnly(2020, 1, 1);
        var prices = Prices with { Prices = new Dictionary<int, ElectricityPrice> { [2026] = new(1.00m, 0.50m) } };
        decimal Gain(PvSettlement system, StorageShift s) =>
            PvSettlements.Value(PvStorageModel.With(period, s), system, start, prices).Savings - PvSettlements.Value(period, system, start, prices).Savings;

        Assert.True(shift.DeliveredFromGrid > 0);
        // Opusty: z sieci w nocy (płatne 0,50 zł) zamiast szczytu, który i tak pokrywa opust - strata.
        Assert.True(Gain(PvSettlement.NetMetering, shift) < Gain(PvSettlement.NetMetering, shift.PvOnly()));
        // Net-billing: szczyt po 1 zł zastąpiony nocą po 0,50 / 0,9 - zysk, najwyżej różnica cen (mniejszy rachunek za energię czynną zostawia
        // część depozytu, a z niego wraca najwyżej 20%).
        var gridGain = Gain(PvSettlement.NetBilling, shift) - Gain(PvSettlement.NetBilling, shift.PvOnly());
        Assert.InRange(gridGain, 0.5m * (shift.DeliveredFromGrid * 1.00m - shift.ChargedFromGrid * 0.50m), shift.DeliveredFromGrid * 1.00m - shift.ChargedFromGrid * 0.50m);
        var with = PvStorageModel.With(period, shift);
        Assert.Equal(period.Imported + period.SelfConsumed + shift.ChargedFromGrid - shift.DeliveredFromGrid, with.Imported + with.SelfConsumed, 2);
        Assert.Equal(with.Zones.Sum(z => z.GridShift), shift.ChargedFromGrid - shift.DeliveredFromGrid, 2);
    }

    [Fact]
    public void After_fifteen_years_exported_energy_is_sold_at_the_market_price_without_the_deposit()
    {
        var period = OneZone(imported: 3000, exported: 4000, self: 1500);

        var value = PvSettlements.Value(period, PvSettlement.NetMetering, new DateOnly(2010, 1, 1), Prices);

        Assert.Equal(0m, value.Zones.Sum(z => z.Offset));
        Assert.Equal(4000 * 0.30m, value.DepositPln);
        Assert.Equal(1500m + value.DepositPln, value.Savings);
    }

    [Fact]
    public void Comparison_gives_pv_in_both_systems_and_storage_added_today_and_from_the_pv_start()
    {
        var installation = new PvInstallation { StartDate = new DateOnly(2023, 1, 1), CostPln = 20000, Settlement = PvSettlement.NetMetering };
        var actual = new[] { OneZone(3000, 4000, 1500, 2023), OneZone(3000, 4000, 1500, 2024), OneZone(3000, 4000, 1500) };
        var forecast = Enumerable.Range(2026, 20).Select(y => OneZone(3000, 4000, 1500, y) with { Projected = true }).ToList();
        var flows = new PvFlows(actual, forecast, OneZone(3000, 4000, 1500) with { Projected = true }, YearEnd, []);
        var prices = Prices with { Prices = Enumerable.Range(2023, 30).ToDictionary(y => y, _ => new ElectricityPrice(1.00m, 0.50m)) };

        var comparison = PvStorageCalculator.Compare(installation, flows, Storage() with { CostPln = 8000 }, null, prices, new DateOnly(2026, 6, 1));

        Assert.Equal([PvSettlement.NetMetering, PvSettlement.NetBilling], comparison.Pv.Select(p => p.Settlement));
        Assert.Equal(4500m, comparison.Pv[0].AnnualSavings); // opusty: autokonsumpcja 1500 + cały pobór 3000
        Assert.True(comparison.Pv[1].AnnualSavings < comparison.Pv[0].AnnualSavings);
        Assert.Equal([PvStorageScenarioKind.AddedToday, PvStorageScenarioKind.FromPvStart], comparison.Storage.Select(s => s.Kind));
        var today = comparison.Storage[0];
        Assert.Equal((new DateOnly(2026, 6, 1), new DateOnly(2041, 5, 31)), (today.From, today.To));
        // Opusty: do końca wsparcia (2038) magazyn nic nie daje, potem energia oddana tylko po cenie rynkowej - oszczędza jak w net-billingu.
        var netMetering = today.Outcomes.Single(o => o.Settlement == PvSettlement.NetMetering);
        var netBilling = today.Outcomes.Single(o => o.Settlement == PvSettlement.NetBilling);
        Assert.True(netBilling.AnnualSavings > 0 && netBilling.ShiftedPerYear > 0 && netBilling.Payback is not null, $"{netBilling}");
        Assert.InRange(netMetering.TotalSavings, 0.1m, netBilling.TotalSavings / 3);
        Assert.Null(netMetering.Payback);
    }
}
