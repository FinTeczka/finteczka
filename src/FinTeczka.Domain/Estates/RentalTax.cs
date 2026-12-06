using System.Globalization;
using FinTeczka.Domain.Calendar;

namespace FinTeczka.Domain.Estates;

/// <summary>Ustawienia ryczałtu od najmu użytkownika (Opis.txt pkt 54) - jedno dla wszystkich jego nieruchomości, bo limit stawki 8,5% jest wspólny.</summary>
public sealed record RentalTaxSettings
{
    /// <summary>Ryczałt wyliczany z przychodów (wpisy „Podatek” są wtedy pomijane); false - podatek z ręcznych wpisów, bez terminów.</summary>
    public bool Automatic { get; init; } = true;
    /// <summary>Małżonkowie ze wspólnością majątkową, którzy oświadczyli, że cały najem rozlicza jedno z nich - limit 200 000 zł (od przychodów 2023 r.).</summary>
    public bool SpousesJointLimit { get; init; }
    /// <summary>Wpłaty co kwartał zamiast co miesiąc.</summary>
    public bool Quarterly { get; init; }
    /// <summary>Przypomnienie o terminie wpłaty wśród terminów nieruchomości.</summary>
    public bool Remind { get; init; } = true;
    /// <summary>Okresy oznaczone jako zapłacone (<see cref="RentalTaxPeriod.Key"/>).</summary>
    public IReadOnlyList<string> Paid { get; init; } = [];
    /// <summary>
    /// Udział użytkownika w przychodzie nieruchomości współwłasnej (%), np. 50 przy małżonkach bez oświadczenia: każdy płaci ryczałt od swojej
    /// części przychodu i ma własny limit 100 000 zł (ustawa o ryczałcie, art. 12 ust. 5-6). Brak wpisu - 100%. Przychody wpisuje się w pełnej kwocie.
    /// </summary>
    public IReadOnlyDictionary<Guid, decimal> IncomeShares { get; init; } = new Dictionary<Guid, decimal>();
    /// <summary>
    /// Łączny udział małżonków w przychodzie nieruchomości (%) przy oświadczeniu <see cref="SpousesJointLimit"/>, np. 50 przy współwłasności
    /// z osobą trzecią: oświadczenie obejmuje tylko część małżonków, współwłaściciel spoza małżeństwa płaci od swojej (art. 12 ust. 5-6).
    /// Osobno od <see cref="IncomeShares"/>, żeby włączenie albo wyłączenie oświadczenia nie zmieniało znaczenia wpisanych udziałów. Brak wpisu - 100%.
    /// </summary>
    public IReadOnlyDictionary<Guid, decimal> SpousesIncomeShares { get; init; } = new Dictionary<Guid, decimal>();

    /// <summary>Część przychodu nieruchomości opodatkowana u użytkownika: przy oświadczeniu małżonków ich łączny udział, inaczej jego udział.</summary>
    public decimal ShareOf(Guid estateId) =>
        (SpousesJointLimit ? SpousesIncomeShares : IncomeShares).TryGetValue(estateId, out var percent) ? Math.Clamp(percent, 0m, 100m) / 100m : 1m;
}

/// <summary>Ryczałt za okres wpłaty: miesiąc albo kwartał.</summary>
/// <param name="Number">Miesiąc (1-12) albo kwartał (1-4).</param>
/// <param name="Income">Przychód z najmu w okresie opodatkowany u użytkownika - ze wszystkich nieruchomości, według jego udziałów.</param>
/// <param name="Tax">Ryczałt w pełnych złotych.</param>
/// <param name="AtHigherRate">Część przychodu okresu ponad limit - opodatkowana stawką 12,5%.</param>
public sealed record RentalTaxPeriod(int Year, int Number, bool Quarterly, decimal Income, decimal Tax, decimal AtHigherRate, DateOnly DueDate)
{
    public string Key => Quarterly ? $"{Year}-Q{Number}" : $"{Year}-{Number:00}";
    public DateOnly Start => new(Year, Quarterly ? Number * 3 - 2 : Number, 1);
    public DateOnly End => Start.AddMonths(Quarterly ? 3 : 1).AddDays(-1);

    /// <summary>Okres słownie: „październik 2026” albo „IV kwartał 2026”.</summary>
    public string Label => Quarterly
        ? $"{Number switch { 1 => "I", 2 => "II", 3 => "III", _ => "IV" }} kwartał {Year}"
        : $"{CultureInfo.GetCultureInfo("pl-PL").DateTimeFormat.MonthNames[Number - 1]} {Year}";
}

/// <summary>
/// Ryczałt od przychodów z najmu prywatnego (ustawa o zryczałtowanym podatku dochodowym, art. 12 ust. 1 pkt 4 lit. a i ust. 13, art. 21 ust. 1-1a):
/// 8,5% do 100 000 zł przychodu w roku i 12,5% od nadwyżki (od 2018 r.; małżonkowie rozliczający całość przez jedno z nich - 200 000 zł od 2023 r.;
/// współwłaściciel bez takiego oświadczenia - od swojego udziału w przychodzie, z własnym limitem: art. 12 ust. 5-6),
/// wpłata do 20. dnia po miesiącu albo kwartale, za grudzień i IV kwartał do 20 stycznia (za 2022 r. i wcześniej - do końca lutego).
/// Podstawa i podatek w pełnych złotych (Ordynacja podatkowa, art. 63).
/// </summary>
public static class RentalTax
{
    public const decimal LowerRate = 0.085m;
    public const decimal HigherRate = 0.125m;
    public const decimal Limit = 100_000m;
    public const decimal SpousesLimit = 200_000m;

    /// <summary>Przypomnienie o wpłacie obejmuje okresy z terminem najwyżej tyle dni temu - starszych niezaznaczonych nie wypomina się bez końca.</summary>
    public const int ReminderPastDays = 31;

    /// <summary>Przychód w roku, do którego obowiązuje stawka 8,5% (przed 2018 r. jedna stawka - bez limitu).</summary>
    public static decimal LimitFor(int year, bool spousesJointLimit) =>
        year < 2018 ? decimal.MaxValue : spousesJointLimit && year >= 2023 ? SpousesLimit : Limit;

    /// <summary>Termin wpłaty za okres - przesunięty na najbliższy dzień roboczy, gdy wypada w dzień wolny.</summary>
    public static DateOnly DueDate(int year, int number, bool quarterly)
    {
        var lastMonth = quarterly ? number * 3 : number;
        var due = lastMonth < 12 ? new DateOnly(year, lastMonth + 1, 20)
            : year <= 2022 ? new DateOnly(year + 1, 3, 1).AddDays(-1)
            : new DateOnly(year + 1, 1, 20);
        return HolidayCalendars.TaxDeadline(due);
    }

    /// <summary>Okresy roku z przychodem (kolejno), z ryczałtem liczonym narastająco względem limitu stawki 8,5%.</summary>
    public static IReadOnlyList<RentalTaxPeriod> Periods(IEnumerable<EstateEntry> entries, int year, RentalTaxSettings settings)
    {
        var limit = LimitFor(year, settings.SpousesJointLimit);
        var periods = new List<RentalTaxPeriod>();
        var before = 0m;
        foreach (var group in entries.Where(e => e.Kind == EstateEntryKind.Income && e.Date.Year == year)
                     .GroupBy(e => PeriodNumber(e.Date, settings.Quarterly)).OrderBy(g => g.Key))
        {
            var income = group.Sum(e => e.Amount * settings.ShareOf(e.EstateId));
            var taxable = Math.Round(income, 0, MidpointRounding.AwayFromZero);
            var lower = Math.Clamp(limit - before, 0m, taxable);
            var tax = Math.Round(lower * LowerRate + (taxable - lower) * HigherRate, 0, MidpointRounding.AwayFromZero);
            periods.Add(new RentalTaxPeriod(year, group.Key, settings.Quarterly, income, tax, taxable - lower, DueDate(year, group.Key, settings.Quarterly)));
            // Do limitu liczą się przychody (art. 12 ust. 1 pkt 4 lit. a ustawy o zryczałtowanym podatku dochodowym), a nie podstawy
            // okresów zaokrąglone do złotych - inaczej próg przesuwałby się o grosze z każdego okresu.
            before += income;
        }

        return periods;
    }

    /// <summary>
    /// Wpisy do podsumowań najmu: w trybie automatycznym ręczne wpisy podatku zastępuje wyliczony ryczałt - podatek okresu podzielony między
    /// nieruchomości według ich przychodu, z datą ostatniego przychodu nieruchomości w okresie (ten sam rok i te same 12 miesięcy co przychód).
    /// </summary>
    public static IReadOnlyList<EstateEntry> EffectiveEntries(IReadOnlyCollection<EstateEntry> entries, RentalTaxSettings settings)
    {
        if (!settings.Automatic)
        {
            return [.. entries];
        }

        var result = entries.Where(e => e.Kind != EstateEntryKind.Tax).ToList();
        var incomes = entries.Where(e => e.Kind == EstateEntryKind.Income).ToList();
        foreach (var year in incomes.Select(e => e.Date.Year).Distinct())
        {
            foreach (var period in Periods(incomes, year, settings).Where(p => p.Tax > 0 && p.Income > 0))
            {
                var inPeriod = incomes.Where(e => e.Date >= period.Start && e.Date <= period.End).GroupBy(e => e.EstateId).ToList();
                var left = period.Tax;
                foreach (var (estate, index) in inPeriod.Select((g, i) => (g, i)))
                {
                    // Ostatnia nieruchomość dostaje resztę - części sumują się do podatku okresu co do grosza.
                    var share = index == inPeriod.Count - 1 ? left
                        : Math.Round(period.Tax * estate.Sum(e => e.Amount * settings.ShareOf(e.EstateId)) / period.Income, 2);
                    left -= share;
                    result.Add(new EstateEntry
                    {
                        OwnerUserId = estate.First().OwnerUserId, EstateId = estate.Key, Date = estate.Max(e => e.Date), Kind = EstateEntryKind.Tax, Amount = share,
                    });
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Okresy z wpłatą wymagającą uwagi: zakończone, z podatkiem, nieoznaczone jako zapłacone, z terminem w ciągu <see cref="EstateCalculator.SoonDays"/>
    /// dni albo najwyżej <see cref="ReminderPastDays"/> dni temu.
    /// </summary>
    public static IReadOnlyList<RentalTaxPeriod> Unpaid(IReadOnlyCollection<EstateEntry> entries, RentalTaxSettings settings, DateOnly today) =>
        Upcoming(entries, settings, today).Where(p => p.End < today && p.DueDate.DayNumber - today.DayNumber <= EstateCalculator.SoonDays).ToList();

    /// <summary>
    /// Niezapłacone okresy z podatkiem i terminem najwyżej <see cref="ReminderPastDays"/> dni temu albo w przyszłości - także trwające i przyszłe
    /// (czynsze wpisane naprzód), do powiadomień wysyłanych z wyprzedzeniem.
    /// </summary>
    public static IReadOnlyList<RentalTaxPeriod> Upcoming(IReadOnlyCollection<EstateEntry> entries, RentalTaxSettings settings, DateOnly today)
    {
        if (!settings.Automatic || !settings.Remind)
        {
            return [];
        }

        // Termin za grudzień (IV kwartał) wypada w kolejnym roku - stąd także poprzedni rok; wpisy naprzód sięgają najwyżej roku.
        return new[] { today.Year - 1, today.Year, today.Year + 1 }
            .SelectMany(year => Periods(entries, year, settings))
            .Where(p => p.Tax > 0 && !settings.Paid.Contains(p.Key) && p.DueDate >= today.AddDays(-ReminderPastDays))
            .ToList();
    }

    /// <summary>
    /// Wpłaty wymagające uwagi jako terminy nieruchomości - przy tej, która w okresie miała największy przychód (ryczałt jest wspólny
    /// dla wszystkich nieruchomości właściciela).
    /// </summary>
    public static IReadOnlyList<EstateDeadline> Deadlines(IEnumerable<Estate> estates, IReadOnlyCollection<EstateEntry> entries, RentalTaxSettings settings,
        DateOnly today) => Deadlines(estates, entries, Unpaid(entries, settings, today), today);

    /// <summary>Jak <see cref="Deadlines(IEnumerable{Estate}, IReadOnlyCollection{EstateEntry}, RentalTaxSettings, DateOnly)"/> - także trwające i przyszłe okresy.</summary>
    public static IReadOnlyList<EstateDeadline> Schedule(IEnumerable<Estate> estates, IReadOnlyCollection<EstateEntry> entries, RentalTaxSettings settings,
        DateOnly today) => Deadlines(estates, entries, Upcoming(entries, settings, today), today);

    private static List<EstateDeadline> Deadlines(IEnumerable<Estate> estates, IReadOnlyCollection<EstateEntry> entries, IReadOnlyList<RentalTaxPeriod> periods,
        DateOnly today)
    {
        var names = estates.ToDictionary(e => e.Id, e => e.Name);
        var pl = CultureInfo.GetCultureInfo("pl-PL");
        return periods
            .Select(period => (Period: period, Estate: entries
                .Where(e => e.Kind == EstateEntryKind.Income && e.Date >= period.Start && e.Date <= period.End && names.ContainsKey(e.EstateId))
                .GroupBy(e => e.EstateId).OrderByDescending(g => g.Sum(e => e.Amount)).Select(g => (Guid?)g.Key).FirstOrDefault()))
            .Where(x => x.Estate is not null)
            .Select(x => new EstateDeadline(x.Estate!.Value, names[x.Estate.Value], $"Ryczałt od najmu za {x.Period.Label}: {x.Period.Tax.ToString("N0", pl)} zł",
                x.Period.DueDate, EstateCalculator.StateOf(x.Period.DueDate, today), EstateDeadlineKind.RentalTax))
            .ToList();
    }

    private static int PeriodNumber(DateOnly date, bool quarterly) => quarterly ? (date.Month + 2) / 3 : date.Month;
}
