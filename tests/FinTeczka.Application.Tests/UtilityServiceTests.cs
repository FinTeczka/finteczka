using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Utilities;
using FinTeczka.Infrastructure.Reports;

namespace FinTeczka.Application.Tests;

/// <summary>Zmyślone liczniki i odczyty - nie dane użytkownika.</summary>
public class UtilityServiceTests
{
    private static DateOnly D(string date) => DateOnly.Parse(date);
    private static readonly PeriodKey Y2024 = new(BudgetPeriod.Year, 2024, 0);
    private static readonly PeriodKey Y2025 = new(BudgetPeriod.Year, 2025, 0);

    [Fact]
    public async Task Moving_a_day_of_readings_to_another_date_keeps_them_when_the_new_readings_are_rejected()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var gas = await host.Media.SaveMeterAsync(jan.Id, null, new UtilityMeterInput("Gaz", UtilityMedium.Gas, null, UtilityMeterRole.Consumption));
        var water = await host.Media.SaveMeterAsync(jan.Id, null, new UtilityMeterInput("Woda", UtilityMedium.Water, null, UtilityMeterRole.Consumption));
        await host.Media.SaveReadingsAsync(jan.Id, [new(gas.Id, D("2023-12-31"), 800m), new(water.Id, D("2023-12-31"), 50m, Note: "główny")]);
        await host.Media.SaveReadingsAsync(jan.Id, [new(gas.Id, D("2024-12-31"), 1300m), new(water.Id, D("2024-12-31"), 90m, Note: "po sezonie")]);

        // Licznik innej nieruchomości odczytany tego samego dnia - poza oknem poprawy.
        var other = await host.Media.SaveMeterAsync(jan.Id, null, new UtilityMeterInput("Prąd (działka)", UtilityMedium.Electricity, null, UtilityMeterRole.Consumption));
        await host.Media.SaveReadingsAsync(jan.Id, [new(other.Id, D("2024-12-31"), 4000m)]);
        var window = new ReplacedReadingsDay(D("2024-12-31"), [gas.Id, water.Id]);

        // Literówka w dacie poprawianego dnia (31.12.2024 → 30.12.2023): stan niższy niż następny - błąd, a dzień zostaje nietknięty.
        await Assert.ThrowsAsync<DomainException>(() => host.Media.SaveReadingsAsync(jan.Id,
            [new(gas.Id, D("2023-12-30"), 1300m), new(water.Id, D("2023-12-30"), 90m, Note: "po sezonie")], window));
        Assert.Equal(3, (await host.Media.GetReadingsAsync(jan.Id)).Count(r => r.Date == D("2024-12-31")));

        // Poprawna data: odczyt przechodzi na nowy dzień, a wyczyszczony licznik znika z dnia pierwotnego - odczyt licznika spoza okna zostaje.
        await host.Media.SaveReadingsAsync(jan.Id, [new(gas.Id, D("2025-01-02"), 1300m)], window);
        var readings = await host.Media.GetReadingsAsync(jan.Id);
        Assert.Equal([other.Id], readings.Where(r => r.Date == D("2024-12-31")).Select(r => r.MeterId));
        Assert.Single(readings, r => r.MeterId == gas.Id && r.Date == D("2025-01-02") && r.Value == 1300m);
    }

    [Fact]
    public async Task Readings_give_yearly_consumption_and_a_lower_reading_needs_a_meter_replacement()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var day = await host.Media.SaveMeterAsync(jan.Id, null, new UtilityMeterInput("Prąd dzień", UtilityMedium.Electricity, null, UtilityMeterRole.Consumption));
        var night = await host.Media.SaveMeterAsync(jan.Id, null, new UtilityMeterInput("Prąd noc", UtilityMedium.Electricity, null, UtilityMeterRole.Consumption));
        var pv = await host.Media.SaveMeterAsync(jan.Id, null, new UtilityMeterInput("Prąd oddany", UtilityMedium.Electricity, "kWh", UtilityMeterRole.Export));
        Assert.Equal("kWh", day.Unit);

        await host.Media.SaveReadingsAsync(jan.Id, [new(day.Id, D("2023-12-31"), 5000m), new(night.Id, D("2023-12-31"), 7000m), new(pv.Id, D("2023-12-31"), 0m)]);
        await host.Media.SaveReadingsAsync(jan.Id, [new(day.Id, D("2024-12-31"), 6400m), new(night.Id, D("2024-12-31"), 8800m), new(pv.Id, D("2024-12-31"), 1700m)]);

        // Niższy stan bez wymiany - błąd z podpowiedzią; z wymianą - zużycie od stanu nowego licznika.
        var error = await Assert.ThrowsAsync<DomainException>(() => host.Media.SaveReadingsAsync(jan.Id, [new(day.Id, D("2025-12-31"), 1500m)]));
        Assert.Contains("wymian", error.Message, StringComparison.Ordinal);
        await host.Media.SaveReadingsAsync(jan.Id, [new(day.Id, D("2025-06-30"), 7000m, NewMeterValue: 0m), new(day.Id, D("2025-12-31"), 900m)]);
        await host.Media.SaveReadingsAsync(jan.Id, [new(night.Id, D("2025-12-31"), 10600m)]);

        var power = await host.Media.GetMediumConsumptionAsync(jan.Id, UtilityMedium.Electricity, BudgetPeriod.Year);
        Assert.Equal((3200m, 3300m), (power[Y2024].Amount, power[Y2025].Amount)); // dzień 1400 + noc 1800; dzień 600 + 900, noc 1800
        Assert.Equal(1700m, (await host.Media.GetConsumptionAsync(jan.Id, BudgetPeriod.Year))[pv.Id][Y2024].Amount); // oddana osobno

        // Poprawa odczytu z tego samego dnia zastępuje go; następny odczyt nie może być niższy.
        await host.Media.SaveReadingsAsync(jan.Id, [new(night.Id, D("2025-12-31"), 10700m)]);
        Assert.Single(await host.Media.GetReadingsAsync(jan.Id), r => r.MeterId == night.Id && r.Date == D("2025-12-31") && r.Value == 10700m);
        await Assert.ThrowsAsync<DomainException>(() => host.Media.SaveReadingsAsync(jan.Id, [new(night.Id, D("2024-12-31"), 11000m)]));

        var ola = await host.RegisterAsync("ola");
        await Assert.ThrowsAsync<DomainException>(() => host.Media.SaveReadingsAsync(ola.Id, [new(day.Id, D("2026-01-31"), 1000m)])); // cudzy licznik
        Assert.Empty(await host.Media.GetMetersAsync(ola.Id));
        await Assert.ThrowsAsync<DomainException>(() => host.Media.SaveMeterAsync(jan.Id, null, new UtilityMeterInput("prąd dzień", UtilityMedium.Electricity, null, UtilityMeterRole.Consumption)));
    }

    [Fact]
    public async Task Imported_export_meters_pair_with_consumption_meters_for_the_pv_balance()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var day = new UtilityMeter { Name = "Prąd dzień", Medium = UtilityMedium.Electricity, Unit = "kWh" };
        var night = new UtilityMeter { Name = "Prąd noc", Medium = UtilityMedium.Electricity, Unit = "kWh" };
        var dayOut = new UtilityMeter { Name = "Prąd oddany dzień", Medium = UtilityMedium.Electricity, Unit = "kWh", Role = UtilityMeterRole.Export };
        var nightOut = new UtilityMeter { Name = "Prąd oddany noc", Medium = UtilityMedium.Electricity, Unit = "kWh", Role = UtilityMeterRole.Export };
        var file = new UtilityExporter().RenderXlsx(new UtilityExportData([day, night, dayOut, nightOut],
        [
            new() { MeterId = day.Id, Date = D("2023-12-31"), Value = 1000m }, new() { MeterId = day.Id, Date = D("2024-12-31"), Value = 2500m },
            new() { MeterId = night.Id, Date = D("2023-12-31"), Value = 3000m }, new() { MeterId = night.Id, Date = D("2024-12-31"), Value = 5000m },
            new() { MeterId = dayOut.Id, Date = D("2023-12-31"), Value = 0m }, new() { MeterId = dayOut.Id, Date = D("2024-12-31"), Value = 1000m },
            new() { MeterId = nightOut.Id, Date = D("2023-12-31"), Value = 0m }, new() { MeterId = nightOut.Id, Date = D("2024-12-31"), Value = 500m },
        ]));

        await host.Media.ImportAsync(jan.Id, file, "media.xlsx");

        var meters = await host.Media.GetMetersAsync(jan.Id);
        Guid Id(string name) => meters.Single(m => m.Name == name).Id;
        Assert.Equal((Id("Prąd dzień"), Id("Prąd noc")), (meters.Single(m => m.Name == "Prąd oddany dzień").BalanceMeterId, meters.Single(m => m.Name == "Prąd oddany noc").BalanceMeterId));
        var year = Assert.Single(await host.Media.GetPvBalanceAsync(jan.Id, BudgetPeriod.Year));
        Assert.Equal((700m, 1600m, 2300m), (year.Zones[0].Balance, year.Zones[1].Balance, year.Balance)); // 1500 - 800; 2000 - 400

        // Instalacja powyżej 10 kW - współczynnik 0,7; współczynnik spoza 0-1 i para z licznikiem oddanej - błąd.
        await host.Media.SaveMeterAsync(jan.Id, Id("Prąd oddany dzień"), new UtilityMeterInput("Prąd oddany dzień", UtilityMedium.Electricity, "kWh", UtilityMeterRole.Export, Id("Prąd dzień"), 0.7m));
        Assert.Equal(800m, (await host.Media.GetPvBalanceAsync(jan.Id, BudgetPeriod.Year))[0].Zones[0].Balance);
        await Assert.ThrowsAsync<DomainException>(() => host.Media.SaveMeterAsync(jan.Id, Id("Prąd oddany noc"),
            new UtilityMeterInput("Prąd oddany noc", UtilityMedium.Electricity, "kWh", UtilityMeterRole.Export, Id("Prąd noc"), 1.2m)));
        await Assert.ThrowsAsync<DomainException>(() => host.Media.SaveMeterAsync(jan.Id, Id("Prąd oddany noc"),
            new UtilityMeterInput("Prąd oddany noc", UtilityMedium.Electricity, "kWh", UtilityMeterRole.Export, Id("Prąd oddany dzień"), null)));

        // Usunięcie licznika zużycia zrywa parę; eksport ma arkusz bilansu.
        Assert.Contains("Bilans fotowoltaiki", Infrastructure.Import.Common.SpreadsheetReader.AllSheets(await host.Media.ExportXlsxAsync(jan.Id)).Select(s => s.Name));
        await host.Media.DeleteMeterAsync(jan.Id, Id("Prąd noc"));
        Assert.Null((await host.Media.GetMetersAsync(jan.Id)).Single(m => m.Name == "Prąd oddany noc").BalanceMeterId);
    }

    [Fact]
    public async Task Workbook_import_creates_meters_once_and_export_round_trips()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var gas = new UtilityMeter { Name = "Gaz", Medium = UtilityMedium.Gas, Unit = "m³" };
        var garden = new UtilityMeter { Name = "Woda ogród", Medium = UtilityMedium.Water, Unit = "m³", Role = UtilityMeterRole.SubMeter };
        var file = new UtilityExporter().RenderXlsx(new UtilityExportData([gas, garden],
        [
            new() { MeterId = gas.Id, Date = D("2023-12-31"), Value = 1000m },
            new() { MeterId = gas.Id, Date = D("2024-12-31"), Value = 1600m, NewMeterValue = 20m },
            new() { MeterId = gas.Id, Date = D("2025-12-31"), Value = 650m },
            new() { MeterId = garden.Id, Date = D("2024-12-31"), Value = 10m },
            new() { MeterId = garden.Id, Date = D("2025-12-31"), Value = 40m },
        ]));

        var preview = await host.Media.PreviewImportAsync(jan.Id, file, "media.xlsx");
        Assert.Equal([("Gaz", 3, 1, (Guid?)null), ("Woda ogród", 2, 0, null)], preview.Meters.Select(m => (m.Meter.Name, m.NewReadings, m.Replacements, m.ExistingMeterId)));
        var result = await host.Media.ImportAsync(jan.Id, file, "media.xlsx");
        Assert.Equal((2, 5, 0), (result.MetersCreated, result.ReadingsAdded, result.ReadingsSkipped));

        var meters = await host.Media.GetMetersAsync(jan.Id);
        Assert.Equal(UtilityMeterRole.SubMeter, meters.Single(m => m.Name == "Woda ogród").Role);
        var consumption = await host.Media.GetConsumptionAsync(jan.Id, BudgetPeriod.Year);
        Assert.Equal((600m, 630m), (consumption[meters.Single(m => m.Name == "Gaz").Id][Y2024].Amount, consumption[meters.Single(m => m.Name == "Gaz").Id][Y2025].Amount));

        var again = await host.Media.ImportAsync(jan.Id, await host.Media.ExportXlsxAsync(jan.Id), "media-eksport.xlsx");
        Assert.Equal((0, 0, 5), (again.MetersCreated, again.ReadingsAdded, again.ReadingsSkipped));

        await host.Media.DeleteMeterAsync(jan.Id, meters.Single(m => m.Name == "Gaz").Id);
        Assert.Equal(2, (await host.Media.GetReadingsAsync(jan.Id)).Count);
        await Assert.ThrowsAsync<DomainException>(() => host.Media.PreviewImportAsync(jan.Id, "Kol;Kol2\n1;2"u8.ToArray(), "x.csv"));

        await host.Get<DemoAccountService>().SetEnabledAsync(jan.Id, true); // pierwszy użytkownik jest administratorem
        var demo = (await host.Users.GetAllAsync()).Single(u => u.IsDemo);
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Media.ImportAsync(demo.Id, file, "media.xlsx"));
    }
}
