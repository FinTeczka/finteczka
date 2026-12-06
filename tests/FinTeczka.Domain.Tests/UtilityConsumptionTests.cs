using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Utilities;

namespace FinTeczka.Domain.Tests;

public class UtilityConsumptionTests
{
    private static UtilityReading R(Guid meter, string date, decimal value, decimal? newMeter = null) =>
        new() { MeterId = meter, Date = DateOnly.Parse(date), Value = value, NewMeterValue = newMeter };

    [Fact]
    public void Meter_replacement_continues_from_the_new_meter_and_yearly_readings_give_exact_years()
    {
        var gas = Guid.NewGuid();
        var readings = new[]
        {
            R(gas, "2023-12-31", 1000m),
            R(gas, "2024-12-31", 1600m, newMeter: 20m), // wymiana: stary licznik 1600, nowy od 20
            R(gas, "2025-12-31", 650m),
        };

        var intervals = UtilityConsumption.Intervals(readings);
        Assert.Equal([600m, 630m], intervals.Select(i => i.Amount));

        var years = UtilityConsumption.ByPeriod(intervals, BudgetPeriod.Year);
        Assert.Equal((600m, false), (years[new PeriodKey(BudgetPeriod.Year, 2024, 0)].Amount, years[new PeriodKey(BudgetPeriod.Year, 2024, 0)].Estimated));
        Assert.Equal(630m, years[new PeriodKey(BudgetPeriod.Year, 2025, 0)].Amount);

        // Miesiące z odczytu rocznego - szacunek proporcjonalny do dni (styczeń 31 z 366 dni roku 2024).
        var months = UtilityConsumption.ByPeriod(intervals, BudgetPeriod.Month);
        var january = months[new PeriodKey(BudgetPeriod.Month, 2024, 1)];
        Assert.Equal((Math.Round(600m * 31 / 366, 3), true), (january.Amount, january.Estimated));
        Assert.Equal(600m, Math.Round(months.Where(m => m.Key.Year == 2024).Sum(m => m.Value.Amount), 1));
    }

    [Fact]
    public void Pv_balance_subtracts_exported_energy_times_the_ratio_per_zone()
    {
        var (day, night, dayOut, nightOut) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var meters = new[]
        {
            new UtilityMeter { Id = day, Name = "Prąd dzień", Medium = UtilityMedium.Electricity, Role = UtilityMeterRole.Consumption },
            new UtilityMeter { Id = night, Name = "Prąd noc", Medium = UtilityMedium.Electricity, Role = UtilityMeterRole.Consumption },
            new UtilityMeter { Id = dayOut, Name = "Prąd oddany dzień", Medium = UtilityMedium.Electricity, Role = UtilityMeterRole.Export, BalanceMeterId = day },
            new UtilityMeter { Id = nightOut, Name = "Prąd oddany noc", Medium = UtilityMedium.Electricity, Role = UtilityMeterRole.Export, BalanceMeterId = night,
                NetMeteringRatio = 0.7m },
        };
        var readings = new[]
        {
            R(day, "2022-12-31", 10000m), R(day, "2023-12-31", 11500m), R(day, "2024-12-31", 12700m),
            R(night, "2022-12-31", 20000m), R(night, "2023-12-31", 22400m), R(night, "2024-12-31", 24300m),
            R(dayOut, "2023-06-30", 0m), R(dayOut, "2023-12-31", 200m), R(dayOut, "2024-12-31", 2200m), // instalacja od połowy 2023
            R(nightOut, "2023-06-30", 0m), R(nightOut, "2023-12-31", 100m), R(nightOut, "2024-12-31", 1600m),
        };

        var years = UtilityConsumption.PvBalance(meters, readings, BudgetPeriod.Year);

        Assert.Equal([2023, 2024], years.Select(y => y.Period.Year)); // tylko lata z odczytem energii oddanej
        var y2023 = years[0];
        Assert.Equal([("Prąd dzień", 1500m, 200m, 1340m), ("Prąd noc", 2400m, 100m, 2330m)], y2023.Zones.Select(z => (z.Zone, z.Consumed, z.Exported, z.Balance)));
        Assert.Equal((3900m, 230m, 3670m), (y2023.Consumed, y2023.Credit, y2023.Balance));
        var y2024 = years[1];
        Assert.Equal((-400m, 850m, 450m), (y2024.Zones[0].Balance, y2024.Zones[1].Balance, y2024.Balance)); // dzień: 1200 - 0,8×2000 - nadwyżka
    }

    [Fact]
    public void Medium_sums_consumption_meters_without_export_and_sub_meters()
    {
        var (day, night, export, garden, water) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var meters = new[]
        {
            new UtilityMeter { Id = day, Medium = UtilityMedium.Electricity, Role = UtilityMeterRole.Consumption },
            new UtilityMeter { Id = night, Medium = UtilityMedium.Electricity, Role = UtilityMeterRole.Consumption },
            new UtilityMeter { Id = export, Medium = UtilityMedium.Electricity, Role = UtilityMeterRole.Export },
            new UtilityMeter { Id = water, Medium = UtilityMedium.Water, Role = UtilityMeterRole.Consumption },
            new UtilityMeter { Id = garden, Medium = UtilityMedium.Water, Role = UtilityMeterRole.SubMeter },
        };
        var readings = new[]
        {
            R(day, "2025-01-31", 100m), R(day, "2025-02-28", 400m),
            R(night, "2025-01-31", 50m), R(night, "2025-02-28", 250m),
            R(export, "2025-01-31", 0m), R(export, "2025-02-28", 900m),
            R(water, "2025-01-31", 10m), R(water, "2025-02-28", 22m),
            R(garden, "2025-01-31", 1m), R(garden, "2025-02-28", 5m),
        };

        var power = UtilityConsumption.MediumByPeriod(meters, readings, UtilityMedium.Electricity, BudgetPeriod.Month);
        var water2 = UtilityConsumption.MediumByPeriod(meters, readings, UtilityMedium.Water, BudgetPeriod.Month);

        var february = new PeriodKey(BudgetPeriod.Month, 2025, 2);
        Assert.Equal((500m, false), (power[february].Amount, power[february].Estimated));
        Assert.Equal(12m, water2[february].Amount);
        Assert.Equal((new PeriodKey(BudgetPeriod.Month, 2025, 3), new PeriodKey(BudgetPeriod.Year, 2026, 0)),
            (february.Next, new PeriodKey(BudgetPeriod.Year, 2025, 0).Next));
    }

    [Fact]
    public void Water_with_a_garden_sub_meter_splits_into_main_without_sub_meters_garden_and_total()
    {
        var (water, garden, gas) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var meters = new[]
        {
            new UtilityMeter { Id = water, Name = "Woda", Medium = UtilityMedium.Water, Role = UtilityMeterRole.Consumption },
            new UtilityMeter { Id = garden, Name = "Woda ogród", Medium = UtilityMedium.Water, Role = UtilityMeterRole.SubMeter, SortOrder = 1 },
            new UtilityMeter { Id = gas, Name = "Gaz", Medium = UtilityMedium.Gas, Role = UtilityMeterRole.Consumption },
        };
        var readings = new[]
        {
            R(water, "2023-12-31", 100m), R(water, "2024-12-31", 250m), R(water, "2025-12-31", 420m), R(water, "2026-03-31", 450m),
            R(garden, "2024-06-30", 0m), R(garden, "2024-12-31", 30m), R(garden, "2025-12-31", 50m), // podlicznik od połowy 2024
            R(gas, "2024-12-31", 0m), R(gas, "2025-12-31", 900m),
        };
        var (y2024, y2025) = (new PeriodKey(BudgetPeriod.Year, 2024, 0), new PeriodKey(BudgetPeriod.Year, 2025, 0));

        var series = UtilityConsumption.MediumSeries(meters, readings, UtilityMedium.Water, BudgetPeriod.Year);

        Assert.Equal([("Woda bez podliczników", UtilitySeriesKind.Remainder), ("Woda ogród", UtilitySeriesKind.SubMeter), ("Woda razem", UtilitySeriesKind.Total)],
            series.Select(s => (s.Name, s.Kind)));
        Assert.Equal("Woda − Woda ogród", series[0].Formula);
        Assert.Equal([(120m, 150m), (30m, 20m), (150m, 170m)], series.Select(s => (s.Values[y2024].Amount, s.Values[y2025].Amount)));
        Assert.Equal([true, true, false], series.Select(s => s.IsPart));
        // Jeden licznik bez podliczników - bez osobnej kolumny „razem”.
        Assert.Equal([("Gaz", UtilitySeriesKind.Meter)], UtilityConsumption.MediumSeries(meters, readings, UtilityMedium.Gas, BudgetPeriod.Year).Select(s => (s.Name, s.Kind)));

        // Średnie dzienne między odczytami: zużycie ogrodu w przedziale licznika głównego proporcjonalnie do dni (przed montażem 0),
        // bez odczytu podlicznika na koniec przedziału - brak wartości bez podliczników, razem nadal z licznika głównego.
        var daily = UtilityConsumption.DailyAverages(meters, readings, UtilityMedium.Water);
        var (d2024, d2025, d2026) = (DateOnly.Parse("2024-12-31"), DateOnly.Parse("2025-12-31"), DateOnly.Parse("2026-03-31"));
        Assert.Equal(["Woda bez podliczników", "Woda ogród", "Woda razem"], daily.Select(s => s.Name));
        Assert.Equal([(d2024, 0.328m), (d2025, 0.411m)], daily[0].Values.OrderBy(v => v.Key).Select(v => (v.Key, v.Value))); // (150 − 30) / 366, (170 − 20) / 365
        Assert.Equal([(d2024, 0.163m), (d2025, 0.055m)], daily[1].Values.OrderBy(v => v.Key).Select(v => (v.Key, v.Value))); // 30 / 184, 20 / 365
        Assert.Equal([(d2024, 0.410m), (d2025, 0.466m), (d2026, 0.333m)], daily[2].Values.OrderBy(v => v.Key).Select(v => (v.Key, v.Value)));
    }
}
