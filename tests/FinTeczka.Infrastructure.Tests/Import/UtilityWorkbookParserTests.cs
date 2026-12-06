using System.IO.Compression;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Utilities;
using FinTeczka.Infrastructure.Import.Common;
using FinTeczka.Infrastructure.Import.Utilities;
using FinTeczka.Infrastructure.Reports;

namespace FinTeczka.Infrastructure.Tests.Import;

/// <summary>Zmyślony arkusz w układzie „odczyty + zestawienie roczne” - nie dane użytkownika.</summary>
public class UtilityWorkbookParserTests
{
    private static readonly UtilityWorkbookParser Parser = new();

    private static DateOnly D(string date) => DateOnly.Parse(date);

    /// <summary>Arkusz odczytów (częste odczyty i powtórzone kolumny ze średnimi) i zestawienie: stany na koniec roku i „Razem”.</summary>
    private static byte[] Workbook()
    {
        var detail = new List<object?[]>
        {
            new object?[] { "Rok", "Data", "Gaz", "Prąd dzien", "Gaz", "% Prąd" },
            new object?[] { 2022, D("2022-03-01"), 100m, 1000m, 1.5m, 0.4m },
            new object?[] { 2022, D("2022-06-01"), 250m, 1200m, 1.6m, 0.4m },
            new object?[] { 2023, D("2023-06-01"), 700m, 1700m, 1.4m, 0.4m },
            new object?[] { 2024, D("2024-05-01"), 900m, 30m, 1.2m, 0.4m }, // rok wymiany prądu - pominięty
            new object?[] { 2025, D("2025-01-01"), 1300m, 600m, 1.1m, 0.4m }, // ten sam stan co 31.12 - duplikat
        };
        var summary = new List<object?[]>
        {
            new object?[] { "Rok", "Data", "Gaz", "Prąd dzień", "Prąd razem", "Prąd oddany dzień", "Woda ogród" },
            new object?[] { 2022, D("2022-12-31"), 400m, 1400m, null, null, null },
            new object?[] { 2023, D("2023-12-31"), 800m, 2000m, null, 300m, 20m },
            new object?[] { 2023, "Razem", 400m, 600m, 600m, 300m, 20m },
            new object?[] { 2024, D("2024-12-31"), 1300m, 600m, null, 900m, 50m },
            new object?[] { 2024, "Razem", 500m, 650m, 650m, 700m, 30m }, // prąd: wymiana, zużycie większe niż stan nowego licznika; oddany: literówka w Razem
            new object?[] { "Rok", "Data", "Gaz" }, // drugie zestawienie w arkuszu - koniec tabeli
            new object?[] { 2024, "Razem", 999m },
        };
        return new XlsxWriter().AddSheet("Media", detail).AddSheet("Zestawienie latami", summary).Save();
    }

    [Fact]
    public void Year_end_summary_resolves_meter_replacements_and_detail_fills_years_without_them()
    {
        var data = Parser.Parse(Workbook(), "media.xlsx");

        Assert.Equal(["Gaz", "Prąd dzień", "Prąd oddany dzień", "Woda ogród"], data.Meters.Select(m => m.Name));
        var gas = data.Meters[0];
        Assert.Equal((UtilityMedium.Gas, "m³", UtilityMeterRole.Consumption), (gas.Medium, gas.Unit, gas.Role));
        Assert.Equal([(D("2022-03-01"), 100m), (D("2022-06-01"), 250m), (D("2022-12-31"), 400m), (D("2023-06-01"), 700m), (D("2023-12-31"), 800m),
            (D("2024-05-01"), 900m), (D("2024-12-31"), 1300m)], gas.Readings.Select(r => (r.Date, r.Value)));

        var power = data.Meters[1];
        Assert.Equal(UtilityMedium.Electricity, power.Medium);
        // Nowy licznik od 600 - 650 byłby ujemny: wymiana w dniu stanu rocznego - stary licznik 2000 + 650, nowy od 600; zużycie 2024 r. = 650.
        var swap = Assert.Single(power.Readings, r => r.NewMeterValue is not null);
        Assert.Equal((D("2024-12-31"), 2650m, 600m), (swap.Date, swap.Value, swap.NewMeterValue!.Value));
        Assert.Equal(2000m, power.Readings.Single(r => r.Date == D("2023-12-31")).StartValue());
        Assert.Contains(data.Warnings, w => w.Contains("Prąd dzień", StringComparison.Ordinal) && w.Contains("wymianę licznika w dniu 31.12.2024", StringComparison.Ordinal));
        Assert.DoesNotContain(power.Readings, r => r.Date == D("2024-05-01"));
        Assert.DoesNotContain(data.Meters.SelectMany(m => m.Readings), r => r.Value < 0 || r.NewMeterValue < 0);

        var export = data.Meters[2];
        Assert.Equal((UtilityMeterRole.Export, D("2022-12-31"), 0m), (export.Role, export.Readings[0].Date, export.Readings[0].Value)); // start z „Razem” pierwszego roku
        Assert.Contains(data.Warnings, w => w.Contains("Prąd oddany dzień", StringComparison.Ordinal) && w.Contains("2024", StringComparison.Ordinal));
        Assert.Equal(UtilityMeterRole.SubMeter, data.Meters[3].Role);
    }

    [Fact]
    public void First_year_with_consumption_above_the_year_end_reading_is_a_replacement_without_negative_readings()
    {
        var summary = new List<object?[]>
        {
            new object?[] { "Rok", "Data", "Gaz" },
            new object?[] { 2023, D("2023-12-31"), 100m },
            new object?[] { 2023, "Razem", 300m },
            new object?[] { 2024, D("2024-12-31"), 450m },
            new object?[] { 2024, "Razem", 350m },
        };

        var gas = Assert.Single(Parser.Parse(new XlsxWriter().AddSheet("Zestawienie latami", summary).Save(), "media.xlsx").Meters);

        // Stan na początku 2023 r. wyszedłby ujemny (100 - 300): od zera, wymiana w dniu stanu rocznego - zużycie 2023 r. zostaje 300.
        Assert.Equal([(D("2022-12-31"), 0m, (decimal?)null), (D("2023-12-31"), 300m, 100m), (D("2024-12-31"), 450m, null)],
            gas.Readings.Select(r => (r.Date, r.Value, r.NewMeterValue)));
    }

    [Fact]
    public void Export_reads_back_with_meter_replacements()
    {
        var gas = new UtilityMeter { Name = "Gaz", Medium = UtilityMedium.Gas, Unit = "m³" };
        var water = new UtilityMeter { Name = "Woda", Medium = UtilityMedium.Water, Unit = "m³" };
        var readings = new List<UtilityReading>
        {
            new() { MeterId = gas.Id, Date = D("2023-12-31"), Value = 1000m },
            new() { MeterId = gas.Id, Date = D("2024-12-31"), Value = 1600m, NewMeterValue = 20m },
            new() { MeterId = gas.Id, Date = D("2025-12-31"), Value = 650m },
            new() { MeterId = water.Id, Date = D("2024-12-31"), Value = 100m },
            new() { MeterId = water.Id, Date = D("2025-12-31"), Value = 160m },
        };

        var xlsx = new UtilityExporter().RenderXlsx(new UtilityExportData([gas, water], readings));

        Assert.Equal(["Odczyty", "Zużycie roczne", "Zużycie miesięczne", "Średnie dzienne", "Liczniki"], SpreadsheetReader.AllSheets(xlsx).Select(s => s.Name));
        var yearly = SpreadsheetReader.AllSheets(xlsx)[1].Rows;
        Assert.Equal(["2025", "630", "60"], yearly.Single(r => r[0] == "2025").Take(3));
        var back = Parser.Parse(xlsx, "media.xlsx");
        Assert.Equal(["Gaz", "Woda"], back.Meters.Select(m => m.Name));
        Assert.Equal([(D("2023-12-31"), 1000m, (decimal?)null), (D("2024-12-31"), 1600m, 20m), (D("2025-12-31"), 650m, null)],
            back.Meters[0].Readings.Select(r => (r.Date, r.Value, r.NewMeterValue)));
        Assert.Empty(back.Warnings);

        // Ujemny stan nowego licznika ze starszej wersji importu - kopia wczytuje się z tą samą wymianą (bez zgadywania nowej).
        readings[1].NewMeterValue = -50m;
        var legacy = Parser.Parse(new UtilityExporter().RenderXlsx(new UtilityExportData([gas, water], readings)), "media.xlsx");
        Assert.Equal(-50m, legacy.Meters[0].Readings.Single(r => r.Date == D("2024-12-31")).NewMeterValue);
        Assert.Empty(legacy.Warnings);
    }

    [Fact]
    public void Export_splits_water_with_a_sub_meter_and_adds_a_line_chart_per_medium()
    {
        var water = new UtilityMeter { Name = "Woda", Medium = UtilityMedium.Water, Unit = "m³" };
        var garden = new UtilityMeter { Name = "Woda ogród", Medium = UtilityMedium.Water, Unit = "m³", Role = UtilityMeterRole.SubMeter, SortOrder = 1 };
        var gas = new UtilityMeter { Name = "Gaz", Medium = UtilityMedium.Gas, Unit = "m³" };
        var readings = new List<UtilityReading>
        {
            new() { MeterId = water.Id, Date = D("2024-12-31"), Value = 100m },
            new() { MeterId = water.Id, Date = D("2025-12-31"), Value = 173m },
            new() { MeterId = garden.Id, Date = D("2024-12-31"), Value = 10m },
            new() { MeterId = garden.Id, Date = D("2025-12-31"), Value = 46.5m },
            new() { MeterId = gas.Id, Date = D("2024-12-31"), Value = 0m },
            new() { MeterId = gas.Id, Date = D("2025-12-31"), Value = 730m },
        };

        var xlsx = new UtilityExporter().RenderXlsx(new UtilityExportData([water, garden, gas], readings));

        var sheets = SpreadsheetReader.AllSheets(xlsx);
        var yearly = sheets.Single(s => s.Name == "Zużycie roczne").Rows;
        Assert.Equal(["Rok", "Gaz [m³]", "Woda bez podliczników [m³]", "Woda ogród [m³]", "Woda razem [m³]", "Szacunek"], yearly[0]);
        Assert.Equal(["2025", "730", "36.5", "36.5", "73"], yearly[1].Take(5));
        var daily = sheets.Single(s => s.Name == "Średnie dzienne").Rows;
        Assert.Equal(["Data", "Gaz [m³/dzień]", "Woda bez podliczników [m³/dzień]", "Woda ogród [m³/dzień]", "Woda razem [m³/dzień]"], daily[0]);
        Assert.Equal(["2", "0.1", "0.1", "0.2"], daily[1].Skip(1).Take(4));

        // Wykres liniowy na medium w arkuszach zużycia i średnich dziennych, z kopią wartości i jawnymi kolorami serii.
        using var zip = new ZipArchive(new MemoryStream(xlsx));
        var charts = zip.Entries.Where(e => e.FullName.StartsWith("xl/charts/", StringComparison.Ordinal)).Select(e => new StreamReader(e.Open()).ReadToEnd()).ToList();
        Assert.Equal(6, charts.Count);
        var waterYearly = Assert.Single(charts, c => c.Contains("Woda - zużycie roczne", StringComparison.Ordinal));
        Assert.Equal(3, waterYearly.Split("<c:ser>").Length - 1);
        Assert.Contains("<c:v>Woda razem [m³]</c:v>", waterYearly, StringComparison.Ordinal);
        Assert.Contains("<a:srgbClr val=", waterYearly, StringComparison.Ordinal);
        Assert.Equal(3, zip.Entries.Count(e => e.FullName.StartsWith("xl/drawings/drawing", StringComparison.Ordinal)));

        // Kolumny wyliczone (bez podliczników, średnie dzienne) nie wracają importem jako liczniki.
        var back = Parser.Parse(xlsx, "media.xlsx");
        Assert.Equal([("Woda", UtilityMeterRole.Consumption, 2), ("Woda ogród", UtilityMeterRole.SubMeter, 2), ("Gaz", UtilityMeterRole.Consumption, 2)],
            back.Meters.Select(m => (m.Name, m.Role, m.Readings.Count)));
        Assert.Empty(back.Warnings);
    }

    [Fact]
    public void Inverter_production_and_storage_discharge_are_electricity_even_without_the_word_in_the_name()
    {
        var sheet = new List<object?[]>
        {
            new object?[] { "Data", "Prąd dzień", "Produkcja PV", "Magazyn rozładowanie" },
            new object?[] { D("2024-12-31"), 1000m, 0m, 0m },
            new object?[] { D("2025-12-31"), 2500m, 5200m, 1400m },
        };

        var meters = Parser.Parse(new XlsxWriter().AddSheet("Odczyty", sheet).Save(), "media.xlsx").Meters;

        Assert.Equal(
            [("Prąd dzień", UtilityMedium.Electricity, UtilityMeterRole.Consumption), ("Produkcja PV", UtilityMedium.Electricity, UtilityMeterRole.Production),
                ("Magazyn rozładowanie", UtilityMedium.Electricity, UtilityMeterRole.StorageDischarge)],
            meters.Select(m => (m.Name, m.Medium, m.Role)));
    }

    [Fact]
    public void Sheets_too_wide_or_too_big_are_rejected_before_they_fill_the_memory()
    {
        // Jedna komórka daleko w prawo (jak r="XFD1") - wcześniej każdy wiersz dostawał tablicę 16 384 kolumn.
        var wide = new object?[SpreadsheetReader.MaxColumns + 1];
        wide[^1] = "x";
        var tooWide = new XlsxWriter().AddSheet("Media", [new object?[] { "Data", "Gaz" }, wide]).Save();
        var columns = Assert.Throws<FinTeczka.Domain.Common.DomainException>(() => SpreadsheetReader.AllSheets(tooWide));
        Assert.Contains("kolumn", columns.Message, StringComparison.Ordinal);

        // Archiwum, które po rozpakowaniu przekracza limit (deflate kompresuje nawet 1000:1).
        using var bomb = new MemoryStream();
        using (var zip = new ZipArchive(bomb, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = zip.CreateEntry("xl/worksheets/sheet1.xml", CompressionLevel.SmallestSize).Open();
            var zeros = new byte[1024 * 1024];
            for (var i = 0; i <= SpreadsheetReader.MaxUncompressedBytes / zeros.Length; i++)
            {
                entry.Write(zeros);
            }
        }

        Assert.True(bomb.Length < 1024 * 1024);
        var size = Assert.Throws<FinTeczka.Domain.Common.DomainException>(() => SpreadsheetReader.AllSheets(bomb.ToArray()));
        Assert.Contains("rozpakowane", size.Message, StringComparison.Ordinal);
    }
}
