using FinTeczka.Domain.Utilities;

namespace FinTeczka.Domain.Tests;

public class PvPaybackTests
{
    private static readonly DateOnly Start = new(2018, 1, 1);

    private sealed class Data
    {
        public List<UtilityMeter> Meters { get; } = [];
        public List<UtilityReading> Readings { get; } = [];

        public UtilityMeter Meter(string name, UtilityMeterRole role, UtilityMeter? balance = null)
        {
            var meter = new UtilityMeter { Name = name, Medium = UtilityMedium.Electricity, Unit = "kWh", Role = role, BalanceMeterId = balance?.Id };
            Meters.Add(meter);
            return meter;
        }

        public void Read(UtilityMeter meter, params (int Year, int Month, int Day, decimal Value)[] values) =>
            Readings.AddRange(values.Select(v => new UtilityReading { MeterId = meter.Id, Date = new DateOnly(v.Year, v.Month, v.Day), Value = v.Value }));
    }

    /// <summary>
    /// Przed PV: dzień 4 kWh, noc 2 kWh na dobę (2016-2017). Po uruchomieniu 1.01.2018 co rok: pobór dzień 800, noc 700; oddanie dzień 2000,
    /// noc 500 (opust 0,8 - do odebrania 1600 i 400).
    /// </summary>
    private static Data TwoZones()
    {
        var data = new Data();
        var day = data.Meter("Prąd dzień", UtilityMeterRole.Consumption);
        var night = data.Meter("Prąd noc", UtilityMeterRole.Consumption);
        var dayOut = data.Meter("Prąd oddany dzień", UtilityMeterRole.Export, day);
        var nightOut = data.Meter("Prąd oddany noc", UtilityMeterRole.Export, night);
        data.Read(day, (2015, 12, 31, 0), (2017, 12, 31, 2920), (2018, 12, 31, 3720), (2019, 12, 31, 4520));
        data.Read(night, (2015, 12, 31, 0), (2017, 12, 31, 1460), (2018, 12, 31, 2160), (2019, 12, 31, 2860));
        data.Read(dayOut, (2017, 12, 31, 0), (2018, 12, 31, 2000), (2019, 12, 31, 4000));
        data.Read(nightOut, (2017, 12, 31, 0), (2018, 12, 31, 500), (2019, 12, 31, 1000));
        return data;
    }

    private static readonly Dictionary<int, ElectricityPrice> Prices = new() { [2018] = new ElectricityPrice(0.60m, 0.40m) };

    private static PvPaybackResult Calculate(Data data, Func<DateOnly, decimal?>? bond = null, decimal cost = 5000) =>
        PvPaybackCalculator.Calculate(new PvInstallation { StartDate = Start, CostPln = cost, PaidInCash = bond is not null }, data.Meters, data.Readings, Prices,
            m => TariffZones.Guess(m.Name), bond, 0m);

    [Fact]
    public void Savings_are_net_metering_offset_plus_self_consumption_estimated_from_usage_before_pv()
    {
        var result = Calculate(TwoZones());

        var first = result.Years[0];
        Assert.Equal((2018, false, "szacunek z zużycia sprzed PV"), (first.Year, first.Projected, first.SelfConsumptionSource));
        // Dzień: odebrane 800 (cały pobór), autokonsumpcja 1458 - 800 = 658; noc: odebrane 400 (całe 0,8 × 500), autokonsumpcja 729 - 700 = 29.
        Assert.Equal([(800m, 658.003m, 874.80m), (400m, 29.001m, 171.60m)], first.Zones.Select(z => (z.Offset, z.SelfConsumed, z.Savings)));
        Assert.Equal(2092.80m, result.SavingsToDate);
        Assert.Equal(1046.40m, result.AnnualSavings);
    }

    [Fact]
    public void Payback_is_projected_from_the_average_of_the_last_full_years_until_savings_reach_the_net_cost()
    {
        var result = Calculate(TwoZones());

        Assert.Equal([2018, 2019, 2020, 2021, 2022], result.Years.Select(y => y.Year));
        Assert.Equal([false, false, true, true, true], result.Years.Select(y => y.Projected));
        Assert.Equal(new DateOnly(2022, 10, 12), result.SimplePayback); // 4185,60 zł po 2021 r. + 814,40 zł z 1046,40 zł rocznie
        Assert.Null(result.BondPayback);
        Assert.False(result.HasBondComparison);
    }

    [Fact]
    public void Rest_of_the_year_after_the_last_reading_is_projected_before_the_following_years()
    {
        // Jak TwoZones, ale ostatnie odczyty z 30.06.2019 (połowa rocznych przyrostów).
        var data = new Data();
        var day = data.Meter("Prąd dzień", UtilityMeterRole.Consumption);
        var night = data.Meter("Prąd noc", UtilityMeterRole.Consumption);
        var dayOut = data.Meter("Prąd oddany dzień", UtilityMeterRole.Export, day);
        var nightOut = data.Meter("Prąd oddany noc", UtilityMeterRole.Export, night);
        data.Read(day, (2015, 12, 31, 0), (2017, 12, 31, 2920), (2018, 12, 31, 3720), (2019, 6, 30, 4120));
        data.Read(night, (2015, 12, 31, 0), (2017, 12, 31, 1460), (2018, 12, 31, 2160), (2019, 6, 30, 2510));
        data.Read(dayOut, (2017, 12, 31, 0), (2018, 12, 31, 2000), (2019, 6, 30, 3000));
        data.Read(nightOut, (2017, 12, 31, 0), (2018, 12, 31, 500), (2019, 6, 30, 750));

        var result = Calculate(data);

        // Część rzeczywista do 30.06 i prognoza reszty 2019 r. - wcześniej II półrocze nie trafiało nigdzie i zwrot wypadał pół roku później.
        Assert.Contains(result.Years, y => (y.Year, y.Projected, y.To) == (2019, false, new DateOnly(2019, 6, 30)));
        Assert.Contains(result.Years, y => (y.Year, y.Projected, y.From, y.To) == (2019, true, new DateOnly(2019, 7, 1), new DateOnly(2019, 12, 31)));
        Assert.InRange(result.SimplePayback!.Value, new DateOnly(2022, 9, 1), new DateOnly(2022, 11, 30)); // jak przy pełnym 2019 r. (12.10.2022)
    }

    [Fact]
    public void Inverter_production_gives_self_consumption_split_between_zones_like_the_export()
    {
        var data = TwoZones();
        var production = data.Meter("Produkcja PV", UtilityMeterRole.Production);
        data.Read(production, (2017, 12, 31, 0), (2018, 12, 31, 3000), (2019, 12, 31, 6000));

        var first = Calculate(data).Years[0];

        // Produkcja 3000 - oddane 2500 = 500 kWh autokonsumpcji: 400 w dzień, 100 w nocy (jak oddanie 2000 : 500).
        Assert.Equal("produkcja z falownika", first.SelfConsumptionSource);
        Assert.Equal([(400m, 720m), (100m, 200m)], first.Zones.Select(z => (z.SelfConsumed, z.Savings)));
    }

    [Fact]
    public void Paying_in_cash_compares_savings_with_the_value_the_cost_would_have_in_bonds()
    {
        // Koszt w obligacjach rośnie o 6% rocznie (prosto) - oszczędności dogonią go później niż sam koszt.
        decimal? Bond(DateOnly date) => 5000m * (1 + 0.06m * (date.DayNumber - Start.DayNumber) / 365m);

        var result = Calculate(TwoZones(), Bond);

        Assert.True(result.HasBondComparison);
        Assert.Equal(new DateOnly(2022, 10, 12), result.SimplePayback);
        Assert.True(result.BondPayback > result.SimplePayback);
        var crossing = result.Years.First(y => y.CumulativeSavings >= y.BondValue);
        Assert.Equal(crossing.Year, result.BondPayback!.Value.Year);
    }

    [Fact]
    public void Meter_zone_comes_from_its_name()
    {
        Assert.Equal(TariffZone.OffPeak, TariffZones.Guess("Prąd noc"));
        Assert.Equal(TariffZone.OffPeak, TariffZones.Guess("Energia pozaszczyt"));
        Assert.Equal(TariffZone.Peak, TariffZones.Guess("Prąd dzień"));
    }
}
