using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Utilities;

namespace FinTeczka.Infrastructure.Reports;

/// <summary>
/// Eksport zużycia mediów: odczyty (kolumna na licznik), zużycie roczne i miesięczne w seriach jak w aplikacji (części, razem, energia oddana;
/// przy podlicznikach - licznik główny bez podliczników), średnie dzienne między odczytami, bilans fotowoltaiki i liczniki - z wykresami
/// liniowymi dla każdego medium.
/// </summary>
public sealed class UtilityExporter : IUtilityExporter
{
    public byte[] RenderXlsx(UtilityExportData data)
    {
        static XlsxHeader H(string text) => new(text);
        var meters = data.Meters;
        var byMeter = data.Readings.ToLookup(r => r.MeterId);
        var media = meters.Select(m => m.Medium).Distinct().Order().ToList();
        string Unit(UtilityMedium medium) => meters.FirstOrDefault(m => m.Medium == medium)?.Unit ?? medium.DefaultUnit();
        string Title(UtilityMeter m) => m.Unit.Length > 0 ? $"{m.Name} [{m.Unit}]" : m.Name;

        var readings = new List<object?[]> { new object?[] { H("Data") }.Concat(meters.Select(m => (object?)H(Title(m)))).Append(H("Uwagi")).ToArray() };
        foreach (var date in data.Readings.Select(r => r.Date).Distinct().Order())
        {
            var row = new List<object?> { date };
            var notes = new List<string>();
            foreach (var meter in meters)
            {
                var reading = byMeter[meter.Id].FirstOrDefault(r => r.Date == date);
                row.Add(reading is null ? null : new XlsxQuantity(reading.Value));
                if (reading?.NewMeterValue is { } start)
                {
                    notes.Add($"{meter.Name}: wymiana licznika, nowy od {start:0.###}");
                }

                if (reading?.Note is { } note)
                {
                    notes.Add($"{meter.Name}: {note}");
                }
            }

            row.Add(notes.Count > 0 ? string.Join("; ", notes) : null);
            readings.Add(row.ToArray());
        }

        // Zużycie w okresach: serie każdego medium obok siebie i wykres liniowy na medium.
        (List<object?[]> Rows, XlsxLineChart[] Charts) Consumption(BudgetPeriod period, string firstColumn, string titleSuffix)
        {
            var columns = media.SelectMany(medium => UtilityConsumption.MediumSeries(meters, data.Readings, medium, period).Select(s => (Medium: medium, Series: s))).ToList();
            var rows = new List<object?[]>
            {
                new object?[] { H(firstColumn) }.Concat(columns.Select(c => (object?)H($"{c.Series.Name} [{Unit(c.Medium)}]"))).Append(H("Szacunek")).ToArray(),
            };
            foreach (var key in columns.SelectMany(c => c.Series.Values.Keys).Distinct().Order())
            {
                var estimated = columns.Any(c => c.Series.Values.TryGetValue(key, out var v) && v.Estimated);
                rows.Add(new object?[] { key.Label }
                    .Concat(columns.Select(c => c.Series.Values.TryGetValue(key, out var v) ? (object?)new XlsxQuantity(Math.Round(v.Amount, 2)) : null))
                    .Append(estimated ? "tak - rozłożone proporcjonalnie do dni" : null).ToArray());
            }

            var indexed = columns.Select((c, i) => (c.Medium, c.Series, Column: i + 1)).ToList();
            var totals = indexed.Where(x => x.Series.Kind == UtilitySeriesKind.Total).Select(x => x.Column).ToList();
            var charts = media.Select(medium => new XlsxLineChart($"{medium.DisplayName()} - zużycie {titleSuffix}", 0,
                    indexed.Where(x => x.Medium == medium).Select(x => x.Column).ToList(), Unit(medium), totals))
                .ToArray();
            return (rows, charts);
        }

        // Średnie dzienne między kolejnymi odczytami (jak wykres w arkuszu „Media”): wartość w dniu odczytu kończącego przedział,
        // przy podlicznikach w tym samym układzie co zużycie (bez podliczników, podliczniki, razem).
        var dailyColumns = media.SelectMany(medium => UtilityConsumption.DailyAverages(meters, data.Readings, medium).Select(s => (Medium: medium, Series: s)))
            .Select((c, i) => (c.Medium, c.Series, Column: i + 1)).ToList();
        var daily = new List<object?[]> { new object?[] { H("Data") }.Concat(dailyColumns.Select(c => (object?)H($"{c.Series.Name} [{Unit(c.Medium)}/dzień]"))).ToArray() };
        foreach (var date in dailyColumns.SelectMany(c => c.Series.Values.Keys).Distinct().Order())
        {
            daily.Add(new object?[] { date }.Concat(dailyColumns.Select(c => c.Series.Values.TryGetValue(date, out var v) ? (object?)new XlsxQuantity(v) : null)).ToArray());
        }

        var dailyTotals = dailyColumns.Where(c => c.Series.Kind == UtilitySeriesKind.Total).Select(c => c.Column).ToList();
        var dailyCharts = media.Select(medium => new XlsxLineChart($"{medium.DisplayName()} - średnie dzienne między odczytami", 0,
            dailyColumns.Where(c => c.Medium == medium).Select(c => c.Column).ToList(), $"{Unit(medium)}/dzień", dailyTotals)).ToArray();

        var meterSheet = new List<object?[]> { new object?[] { H("Licznik"), H("Medium"), H("Jednostka"), H("Rola"), H("Rozliczana z"), H("Współczynnik opustu"), H("Odczytów") } };
        meterSheet.AddRange(meters.Select(m => new object?[]
        {
            m.Name, m.Medium.DisplayName(), m.Unit, m.Role.DisplayName(), meters.FirstOrDefault(c => c.Id == m.BalanceMeterId)?.Name,
            m.Role == UtilityMeterRole.Export ? new XlsxQuantity(m.NetMeteringRatio ?? UtilityConsumption.DefaultNetMeteringRatio) : null, byMeter[m.Id].Count(),
        }));

        var (yearly, yearlyCharts) = Consumption(BudgetPeriod.Year, "Rok", "roczne");
        var (monthly, monthlyCharts) = Consumption(BudgetPeriod.Month, "Miesiąc", "miesięczne");
        var writer = new XlsxWriter(fitColumns: true)
            .AddSheet("Odczyty", readings)
            .AddSheet("Zużycie roczne", yearly, yearlyCharts)
            .AddSheet("Zużycie miesięczne", monthly, monthlyCharts)
            .AddSheet("Średnie dzienne", daily, dailyCharts);
        var pv = UtilityConsumption.PvBalance(meters, data.Readings, BudgetPeriod.Year);
        if (pv.Count > 0)
        {
            var zones = pv.SelectMany(r => r.Zones.Select(z => (z.Zone, z.Ratio))).Distinct().ToList();
            var balance = new List<object?[]>
            {
                new object?[] { H("Rok") }
                    .Concat(zones.SelectMany(z => new object?[] { H($"{z.Zone} - pobrana"), H($"{z.Zone} - oddana"), H($"{z.Zone} - bilans (opust {z.Ratio:0.##})") }))
                    .Concat([H("Pobrana razem"), H("Oddana razem"), H("Do odebrania"), H("Bilans razem"), H("Uwagi")]).ToArray(),
            };
            foreach (var row in pv)
            {
                balance.Add(new object?[] { row.Period.Label }
                    .Concat(zones.SelectMany(z => row.Zones.FirstOrDefault(x => x.Zone == z.Zone) is { } zone
                        ? new object?[] { new XlsxQuantity(Math.Round(zone.Consumed, 1)), new XlsxQuantity(Math.Round(zone.Exported, 1)), new XlsxQuantity(Math.Round(zone.Balance, 1)) }
                        : new object?[] { null, null, null }))
                    .Concat([new XlsxQuantity(Math.Round(row.Consumed, 1)), new XlsxQuantity(Math.Round(row.Exported, 1)), new XlsxQuantity(Math.Round(row.Credit, 1)),
                        new XlsxQuantity(Math.Round(row.Balance, 1)), row.Balance < 0 ? "nadwyżka do odebrania później" : row.Estimated ? "szacunek" : null])
                    .ToArray());
            }

            var totalColumn = 1 + zones.Count * 3 + 3;
            var balanceColumns = zones.Select((_, i) => 1 + i * 3 + 2).Append(totalColumn).ToList();
            writer.AddSheet("Bilans fotowoltaiki", balance, new XlsxLineChart("Bilans fotowoltaiki (ujemny - nadwyżka)", 0, balanceColumns, "kWh", [totalColumn]));
        }

        return writer.AddSheet("Liczniki", meterSheet).Save();
    }
}
