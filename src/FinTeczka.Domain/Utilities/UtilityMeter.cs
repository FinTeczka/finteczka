using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Users;

namespace FinTeczka.Domain.Utilities;

/// <summary>Medium mierzone licznikiem.</summary>
public enum UtilityMedium
{
    Electricity = 0,
    Gas = 1,
    Water = 2,
    Heat = 3,
    Other = 4,
}

/// <summary>Rola licznika w sumach medium.</summary>
public enum UtilityMeterRole
{
    /// <summary>Zużycie - liczy się do zużycia medium (np. prąd w taryfie dziennej i nocnej osobno).</summary>
    Consumption = 0,
    /// <summary>Energia oddana do sieci (np. z fotowoltaiki) - pokazywana osobno, nie zmniejsza zużycia.</summary>
    Export = 1,
    /// <summary>Podlicznik za licznikiem głównym (np. woda do ogrodu) - część zużycia, nie dodaje się do sumy.</summary>
    SubMeter = 2,
    /// <summary>Produkcja z fotowoltaiki (odczyt z falownika) - poza sumą; produkcja minus energia oddana to autokonsumpcja.</summary>
    Production = 3,
    /// <summary>Rozładowanie magazynu energii (odczyt z falownika, stan narastająco) - poza sumą; energia oddana z magazynu do rachunku jego zwrotu.</summary>
    StorageDischarge = 4,
}

public static class UtilityMediumExtensions
{
    public static string DisplayName(this UtilityMedium medium) => medium switch
    {
        UtilityMedium.Electricity => "Prąd",
        UtilityMedium.Gas => "Gaz",
        UtilityMedium.Water => "Woda",
        UtilityMedium.Heat => "Ciepło",
        _ => "Inne",
    };

    public static string DefaultUnit(this UtilityMedium medium) => medium switch
    {
        UtilityMedium.Electricity => "kWh",
        UtilityMedium.Gas or UtilityMedium.Water => "m³",
        UtilityMedium.Heat => "GJ",
        _ => "",
    };

    /// <summary>Kategoria wydatków z rachunkami za medium - do nałożenia zużycia na wydatki.</summary>
    public static string? CategoryKey(this UtilityMedium medium) => medium switch
    {
        UtilityMedium.Electricity => "housing.electricity",
        UtilityMedium.Gas => "housing.gas",
        UtilityMedium.Water => "housing.water",
        UtilityMedium.Heat => "housing.heating",
        _ => null,
    };

    public static string DisplayName(this UtilityMeterRole role) => role switch
    {
        UtilityMeterRole.Export => "oddana do sieci",
        UtilityMeterRole.SubMeter => "podlicznik",
        UtilityMeterRole.Production => "produkcja PV",
        UtilityMeterRole.StorageDischarge => "rozładowanie magazynu",
        _ => "zużycie",
    };
}

/// <summary>Licznik mediów (np. „Prąd dzień”, „Gaz”, „Woda ogród”) - prywatny, tylko dla właściciela.</summary>
public class UtilityMeter : Entity, ISealedEntity
{
    public Guid OwnerUserId { get; set; }
    /// <summary>Nieruchomość licznika (null - licznik sprzed nieruchomości; przypisuje go pierwsze wejście w Nieruchomości).</summary>
    public Guid? EstateId { get; set; }
    public string Name { get; set; } = string.Empty;
    public UtilityMedium Medium { get; set; }
    public string Unit { get; set; } = string.Empty;
    public UtilityMeterRole Role { get; set; }
    /// <summary>Energia oddana: licznik zużycia, z którym się rozlicza (np. „Prąd oddany dzień” z „Prąd dzień”) - do bilansu fotowoltaiki.</summary>
    public Guid? BalanceMeterId { get; set; }
    /// <summary>Energia oddana: współczynnik opustu (ile energii można odebrać za 1 kWh oddaną; null - 0,8 jak dla instalacji do 10 kW).</summary>
    public decimal? NetMeteringRatio { get; set; }
    public int SortOrder { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>Zaszyfrowana kluczem mediów właściciela nazwa licznika (<see cref="ISealedEntity"/>).</summary>
    public string? Sealed { get; set; }
}

/// <summary>
/// Odczyt licznika (stan narastający). Przy wymianie licznika <see cref="Value"/> to ostatni stan starego licznika, a
/// <see cref="NewMeterValue"/> - stan nowego licznika w tym dniu; zużycie dalej liczy się od stanu nowego.
/// </summary>
public class UtilityReading : Entity, ISealedEntity
{
    public Guid OwnerUserId { get; set; }
    public Guid MeterId { get; set; }
    public DateOnly Date { get; set; }
    public decimal Value { get; set; }
    public decimal? NewMeterValue { get; set; }
    public string? Note { get; set; }

    /// <summary>Zaszyfrowane kluczem mediów właściciela stany licznika i notatka (<see cref="ISealedEntity"/>).</summary>
    public string? Sealed { get; set; }

    /// <summary>Stan, od którego liczy się zużycie do następnego odczytu.</summary>
    public decimal StartValue => NewMeterValue ?? Value;
}

/// <summary>Bilans strefy w okresie: energia pobrana, oddana, do odebrania (oddana × współczynnik opustu) i bilans (ujemny - nadwyżka).</summary>
public sealed record PvZoneBalance(string Zone, decimal Consumed, decimal Exported, decimal Ratio, bool Estimated)
{
    public decimal Credit => Math.Round(Exported * Ratio, 3);
    public decimal Balance => Consumed - Credit;
}

/// <summary>Bilans fotowoltaiki w okresie - strefy (np. dzień i noc) i razem.</summary>
public sealed record PvBalanceRow(PeriodKey Period, IReadOnlyList<PvZoneBalance> Zones)
{
    public decimal Consumed => Zones.Sum(z => z.Consumed);
    public decimal Exported => Zones.Sum(z => z.Exported);
    public decimal Credit => Zones.Sum(z => z.Credit);
    public decimal Balance => Zones.Sum(z => z.Balance);
    public bool Estimated => Zones.Any(z => z.Estimated);
}

/// <summary>Rodzaj serii zużycia medium do wykresów i tabel.</summary>
public enum UtilitySeriesKind
{
    /// <summary>Licznik zużycia - część sumy (np. prąd dzień).</summary>
    Meter = 0,
    /// <summary>Licznik główny bez podliczników (np. woda bez ogrodu) - część sumy.</summary>
    Remainder = 1,
    /// <summary>Podlicznik - część sumy (np. woda do ogrodu).</summary>
    SubMeter = 2,
    /// <summary>Zużycie medium razem.</summary>
    Total = 3,
    /// <summary>Energia oddana do sieci - poza sumą.</summary>
    Export = 4,
    /// <summary>Produkcja z fotowoltaiki (falownik) - poza sumą.</summary>
    Production = 5,
    /// <summary>Rozładowanie magazynu energii (falownik) - poza sumą.</summary>
    Storage = 6,
}

/// <summary>Seria zużycia medium: nazwa, opis wyliczenia (np. „Woda − Woda ogród”) i zużycie w okresach.</summary>
public sealed record UtilitySeries(string Name, string? Formula, UtilitySeriesKind Kind, IReadOnlyDictionary<PeriodKey, PeriodConsumption> Values)
{
    /// <summary>Część sumy medium (słupki skumulowane do wartości razem).</summary>
    public bool IsPart => Kind is UtilitySeriesKind.Meter or UtilitySeriesKind.Remainder or UtilitySeriesKind.SubMeter;
}

/// <summary>Średnie dzienne zużycie w przedziałach między odczytami - wartość w dniu odczytu kończącego przedział.</summary>
public sealed record UtilityDailySeries(string Name, UtilitySeriesKind Kind, IReadOnlyDictionary<DateOnly, decimal> Values);

/// <summary>Zużycie między dwoma odczytami (od dnia po pierwszym do dnia drugiego włącznie).</summary>
public readonly record struct ConsumptionInterval(DateOnly From, DateOnly To, decimal Amount);

/// <summary>Zużycie w okresie; <see cref="Estimated"/> - część pochodzi z odczytów obejmujących dłuższy okres (rozłożona proporcjonalnie do dni).</summary>
public readonly record struct PeriodConsumption(decimal Amount, bool Estimated);

public static class UtilityConsumption
{
    /// <summary>Zużycie między kolejnymi odczytami licznika (z uwzględnieniem wymiany licznika).</summary>
    public static IReadOnlyList<ConsumptionInterval> Intervals(IEnumerable<UtilityReading> readings)
    {
        var ordered = readings.OrderBy(r => r.Date).ToList();
        var result = new List<ConsumptionInterval>();
        for (var i = 1; i < ordered.Count; i++)
        {
            var (previous, current) = (ordered[i - 1], ordered[i]);
            if (current.Date > previous.Date)
            {
                result.Add(new ConsumptionInterval(previous.Date, current.Date, current.Value - previous.StartValue));
            }
        }

        return result;
    }

    /// <summary>
    /// Zużycie w okresach: zużycie z każdego przedziału rozkłada się po równo na jego dni. Okres jest szacunkiem, gdy wpada do niego
    /// przedział wychodzący poza okres (np. miesiąc przy odczytach raz w roku).
    /// </summary>
    public static IReadOnlyDictionary<PeriodKey, PeriodConsumption> ByPeriod(IEnumerable<ConsumptionInterval> intervals, BudgetPeriod period)
    {
        var amounts = new Dictionary<PeriodKey, decimal>();
        var estimated = new HashSet<PeriodKey>();
        foreach (var interval in intervals)
        {
            var days = interval.To.DayNumber - interval.From.DayNumber;
            if (days <= 0)
            {
                continue;
            }

            var first = interval.From.AddDays(1);
            for (var key = PeriodKey.Of(period, first); key.Start <= interval.To; key = key.Next)
            {
                var start = key.Start > first ? key.Start : first;
                var end = key.End < interval.To ? key.End : interval.To;
                var share = end.DayNumber - start.DayNumber + 1;
                amounts[key] = amounts.GetValueOrDefault(key) + interval.Amount * share / days;
                if (first < key.Start || interval.To > key.End)
                {
                    estimated.Add(key);
                }
            }
        }

        return amounts.ToDictionary(a => a.Key, a => new PeriodConsumption(Math.Round(a.Value, 3), estimated.Contains(a.Key)));
    }

    /// <summary>
    /// Zużycie w dniach od <paramref name="from"/> do <paramref name="to"/> włącznie - przedziały między odczytami rozłożone po równo na dni,
    /// jak w <see cref="ByPeriod"/> - i liczba dni objętych odczytami.
    /// </summary>
    public static (decimal Amount, int CoveredDays) Between(IEnumerable<ConsumptionInterval> intervals, DateOnly from, DateOnly to)
    {
        decimal amount = 0;
        var covered = 0;
        foreach (var interval in intervals)
        {
            var days = interval.To.DayNumber - interval.From.DayNumber;
            var start = interval.From.AddDays(1) > from ? interval.From.AddDays(1) : from;
            var end = interval.To < to ? interval.To : to;
            if (days <= 0 || end < start)
            {
                continue;
            }

            var share = end.DayNumber - start.DayNumber + 1;
            amount += interval.Amount * share / days;
            covered += share;
        }

        return (amount, covered);
    }

    /// <summary>Współczynnik opustu, gdy nie podano: 0,8 - mikroinstalacje do 10 kW w systemie opustów.</summary>
    public const decimal DefaultNetMeteringRatio = 0.8m;

    /// <summary>
    /// Bilans fotowoltaiki w systemie opustów: dla każdego licznika energii oddanej powiązanego z licznikiem zużycia - pobrana minus oddana
    /// razy współczynnik opustu (strefy osobno, np. dzień i noc). Tylko okresy, w których jest odczyt energii oddanej (od uruchomienia
    /// instalacji). W okresach krótszych niż rok to orientacyjnie - rozliczenie z dostawcą obejmuje rok z przenoszeniem nadwyżek.
    /// </summary>
    public static IReadOnlyList<PvBalanceRow> PvBalance(IEnumerable<UtilityMeter> meters, IEnumerable<UtilityReading> readings, BudgetPeriod period)
    {
        var all = meters.ToList();
        var byMeter = readings.ToLookup(r => r.MeterId);
        var pairs = all.Where(m => m.Role == UtilityMeterRole.Export && m.BalanceMeterId is not null)
            .Select(e => (Export: e, Consumption: all.FirstOrDefault(c => c.Id == e.BalanceMeterId && c.Role == UtilityMeterRole.Consumption)))
            .Where(p => p.Consumption is not null)
            .Select(p => (p.Export, Consumption: p.Consumption!, Exported: ByPeriod(Intervals(byMeter[p.Export.Id]), period),
                Consumed: ByPeriod(Intervals(byMeter[p.Consumption!.Id]), period)))
            .ToList();
        return pairs.SelectMany(p => p.Exported.Keys).Distinct().Order()
            .Select(key => new PvBalanceRow(key, pairs.Where(p => p.Exported.ContainsKey(key)).Select(p =>
            {
                var exported = p.Exported[key];
                var consumed = p.Consumed.GetValueOrDefault(key);
                return new PvZoneBalance(p.Consumption.Name, consumed.Amount, exported.Amount, p.Export.NetMeteringRatio ?? DefaultNetMeteringRatio,
                    exported.Estimated || consumed.Estimated);
            }).ToList()))
            .ToList();
    }

    /// <summary>
    /// Serie medium do wykresów i tabel: części sumy (liczniki zużycia, a przy podlicznikach - licznik główny bez podliczników i każdy
    /// podlicznik osobno, np. woda bez ogrodu i woda do ogrodu), zużycie razem (gdy składa się z kilku części) i energia oddana.
    /// </summary>
    public static IReadOnlyList<UtilitySeries> MediumSeries(IEnumerable<UtilityMeter> meters, IEnumerable<UtilityReading> readings, UtilityMedium medium,
        BudgetPeriod period)
    {
        var ofMedium = meters.Where(m => m.Medium == medium).OrderBy(m => m.SortOrder).ThenBy(m => m.Name).ToList();
        var byMeter = readings.ToLookup(r => r.MeterId);
        IReadOnlyDictionary<PeriodKey, PeriodConsumption> Of(UtilityMeter m) => ByPeriod(Intervals(byMeter[m.Id]), period);
        var main = ofMedium.Where(m => m.Role == UtilityMeterRole.Consumption).ToList();
        var subs = ofMedium.Where(m => m.Role == UtilityMeterRole.SubMeter).ToList();
        var total = Sum(main.Select(Of), 1m);
        var result = new List<UtilitySeries>();
        if (subs.Count > 0 && main.Count > 0)
        {
            var mainName = main.Count == 1 ? main[0].Name : medium.DisplayName();
            var remainder = Sum(main.Select(Of).Concat(subs.Select(Of)), 1m, subtractFrom: main.Count);
            result.Add(new UtilitySeries($"{mainName} bez podliczników", $"{string.Join(" + ", main.Select(m => m.Name))} − {string.Join(" − ", subs.Select(m => m.Name))}",
                UtilitySeriesKind.Remainder, remainder));
            result.AddRange(subs.Select(m => new UtilitySeries(m.Name, null, UtilitySeriesKind.SubMeter, Of(m))));
        }
        else
        {
            result.AddRange((main.Count > 0 ? main : subs).Select(m => new UtilitySeries(m.Name, null, m.Role == UtilityMeterRole.SubMeter ? UtilitySeriesKind.SubMeter : UtilitySeriesKind.Meter, Of(m))));
        }

        if (main.Count > 1 || main.Count == 1 && subs.Count > 0)
        {
            result.Add(new UtilitySeries($"{medium.DisplayName()} razem", main.Count > 1 ? string.Join(" + ", main.Select(m => m.Name)) : null, UtilitySeriesKind.Total, total));
        }

        result.AddRange(ofMedium.Where(m => m.Role == UtilityMeterRole.Export).Select(m => new UtilitySeries(m.Name, null, UtilitySeriesKind.Export, Of(m))));
        result.AddRange(ofMedium.Where(m => m.Role == UtilityMeterRole.Production).Select(m => new UtilitySeries(m.Name, null, UtilitySeriesKind.Production, Of(m))));
        result.AddRange(ofMedium.Where(m => m.Role == UtilityMeterRole.StorageDischarge).Select(m => new UtilitySeries(m.Name, null, UtilitySeriesKind.Storage, Of(m))));
        return result;
    }

    /// <summary>
    /// Średnie dzienne między odczytami w seriach jak <see cref="MediumSeries"/>: przy jednym liczniku głównym z podlicznikami - licznik główny
    /// bez podliczników (zużycie podlicznika w przedziale licznika głównego rozłożone proporcjonalnie do dni; przed pierwszym odczytem
    /// podlicznika przyjęte 0, bez odczytu podlicznika na koniec przedziału - brak wartości), podliczniki i razem (licznik główny);
    /// w pozostałych przypadkach każdy licznik osobno. Na końcu energia oddana.
    /// </summary>
    public static IReadOnlyList<UtilityDailySeries> DailyAverages(IEnumerable<UtilityMeter> meters, IEnumerable<UtilityReading> readings, UtilityMedium medium)
    {
        var ofMedium = meters.Where(m => m.Medium == medium).OrderBy(m => m.SortOrder).ThenBy(m => m.Name).ToList();
        var intervals = ofMedium.ToDictionary(m => m.Id, m => Intervals(readings.Where(r => r.MeterId == m.Id)));
        static int Days(DateOnly from, DateOnly to) => to.DayNumber - from.DayNumber;
        IReadOnlyDictionary<DateOnly, decimal> PerDay(UtilityMeter m) => intervals[m.Id].ToDictionary(i => i.To, i => Math.Round(i.Amount / Days(i.From, i.To), 3));
        var main = ofMedium.Where(m => m.Role == UtilityMeterRole.Consumption).ToList();
        var subs = ofMedium.Where(m => m.Role == UtilityMeterRole.SubMeter).ToList();
        var result = new List<UtilityDailySeries>();
        if (main.Count == 1 && subs.Count > 0)
        {
            decimal? SubAmount(UtilityMeter sub, DateOnly from, DateOnly to)
            {
                var first = readings.Where(r => r.MeterId == sub.Id).Select(r => (DateOnly?)r.Date).Min();
                var own = intervals[sub.Id];
                if (first is null || first >= to)
                {
                    return 0m; // podlicznika jeszcze nie było
                }

                if (own.Count == 0 || own[^1].To < to)
                {
                    return null;
                }

                return own.Sum(i => i.Amount * Math.Max(0, Days(i.From > from ? i.From : from, i.To < to ? i.To : to)) / Days(i.From, i.To));
            }

            var remainder = new Dictionary<DateOnly, decimal>();
            foreach (var interval in intervals[main[0].Id])
            {
                var shares = subs.Select(sub => SubAmount(sub, interval.From, interval.To)).ToList();
                if (shares.All(v => v is not null))
                {
                    remainder[interval.To] = Math.Round((interval.Amount - shares.Sum(v => v!.Value)) / Days(interval.From, interval.To), 3);
                }
            }

            result.Add(new UtilityDailySeries($"{main[0].Name} bez podliczników", UtilitySeriesKind.Remainder, remainder));
            result.AddRange(subs.Select(m => new UtilityDailySeries(m.Name, UtilitySeriesKind.SubMeter, PerDay(m))));
            result.Add(new UtilityDailySeries($"{medium.DisplayName()} razem", UtilitySeriesKind.Total, PerDay(main[0])));
        }
        else
        {
            result.AddRange(main.Concat(subs).Select(m => new UtilityDailySeries(m.Name, m.Role == UtilityMeterRole.SubMeter ? UtilitySeriesKind.SubMeter : UtilitySeriesKind.Meter, PerDay(m))));
        }

        result.AddRange(ofMedium.Where(m => m.Role == UtilityMeterRole.Export).Select(m => new UtilityDailySeries(m.Name, UtilitySeriesKind.Export, PerDay(m))));
        result.AddRange(ofMedium.Where(m => m.Role == UtilityMeterRole.Production).Select(m => new UtilityDailySeries(m.Name, UtilitySeriesKind.Production, PerDay(m))));
        result.AddRange(ofMedium.Where(m => m.Role == UtilityMeterRole.StorageDischarge).Select(m => new UtilityDailySeries(m.Name, UtilitySeriesKind.Storage, PerDay(m))));
        return result;
    }

    /// <summary>Suma serii (pierwsze <paramref name="subtractFrom"/> dodawane, pozostałe odejmowane) z oznaczeniem szacunku.</summary>
    private static IReadOnlyDictionary<PeriodKey, PeriodConsumption> Sum(IEnumerable<IReadOnlyDictionary<PeriodKey, PeriodConsumption>> series, decimal sign,
        int? subtractFrom = null)
    {
        var result = new Dictionary<PeriodKey, PeriodConsumption>();
        var index = 0;
        foreach (var values in series)
        {
            var factor = subtractFrom is { } count && index >= count ? -sign : sign;
            foreach (var (key, value) in values)
            {
                var current = result.GetValueOrDefault(key);
                result[key] = new PeriodConsumption(current.Amount + factor * value.Amount, current.Estimated || value.Estimated);
            }

            index++;
        }

        return result;
    }

    /// <summary>Zużycie medium: suma liczników zużycia (bez energii oddanej i podliczników).</summary>
    public static IReadOnlyDictionary<PeriodKey, PeriodConsumption> MediumByPeriod(IEnumerable<UtilityMeter> meters, IEnumerable<UtilityReading> readings,
        UtilityMedium medium, BudgetPeriod period)
    {
        var byMeter = readings.ToLookup(r => r.MeterId);
        var result = new Dictionary<PeriodKey, PeriodConsumption>();
        foreach (var meter in meters.Where(m => m.Medium == medium && m.Role == UtilityMeterRole.Consumption))
        {
            foreach (var (key, value) in ByPeriod(Intervals(byMeter[meter.Id]), period))
            {
                var current = result.GetValueOrDefault(key);
                result[key] = new PeriodConsumption(current.Amount + value.Amount, current.Estimated || value.Estimated);
            }
        }

        return result;
    }
}
