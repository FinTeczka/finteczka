namespace FinTeczka.Domain.Estates;

/// <summary>Termin przeglądu albo końca ubezpieczenia: w porządku, wkrótce (do <see cref="EstateCalculator.SoonDays"/> dni) albo po terminie.</summary>
public enum DeadlineState
{
    Ok = 0,
    DueSoon = 1,
    Overdue = 2,
}

/// <summary>Ostatni przegląd danego rodzaju i termin następnego (null - przegląd bez następnego).</summary>
public sealed record InspectionStatus(EstateInspection Last, DateOnly? NextDate, DeadlineState State);

/// <summary>Ochrona ubezpieczeniowa dziś: do kiedy trwa (polisy następujące po sobie bez przerwy) albo od kiedy jej nie ma.</summary>
public sealed record InsuranceCoverage(DateOnly? CoveredUntil, DateOnly? LapsedOn, DeadlineState State);

/// <summary>Czego dotyczy termin nieruchomości - do wyboru rodzajów powiadomień.</summary>
public enum EstateDeadlineKind
{
    Inspection = 0,
    Insurance = 1,
    RentalTax = 2,
}

/// <summary>Termin nieruchomości: przegląd, koniec ubezpieczenia albo wpłata ryczałtu od najmu - ze stanem (w porządku, wkrótce, po terminie).</summary>
public sealed record EstateDeadline(Guid EstateId, string EstateName, string What, DateOnly Date, DeadlineState State,
    EstateDeadlineKind Kind = EstateDeadlineKind.Inspection);

/// <summary>Najem w roku: przychody, koszty i podatek; netto i stopa zwrotu netto wobec wartości nieruchomości.</summary>
public sealed record RentalYear(int Year, decimal Income, decimal Costs, decimal Tax)
{
    public decimal Net => Income - Costs - Tax;
}

/// <summary>Wpis najmu nieruchomości do analizy dochodu pasywnego (Wskaźniki).</summary>
public sealed record RentalFlow(Guid EstateId, string EstateName, DateOnly Date, EstateEntryKind Kind, decimal AmountPln);

/// <summary>Terminy przeglądów i ubezpieczeń oraz podsumowanie najmu nieruchomości.</summary>
public static class EstateCalculator
{
    /// <summary>Termin bliższy niż tyle dni jest „wkrótce”.</summary>
    public const int SoonDays = 30;

    public static DeadlineState StateOf(DateOnly date, DateOnly today) =>
        date < today ? DeadlineState.Overdue : date.DayNumber - today.DayNumber <= SoonDays ? DeadlineState.DueSoon : DeadlineState.Ok;

    /// <summary>Ostatni przegląd każdego rodzaju (rodzaj „Inny” - osobno dla każdej nazwy) z terminem następnego; najbliższe terminy pierwsze.</summary>
    public static IReadOnlyList<InspectionStatus> Inspections(IEnumerable<EstateInspection> inspections, DateOnly today) =>
        inspections
            .GroupBy(i => (i.Kind, Title: i.Kind == InspectionKind.Other ? (i.Title ?? string.Empty).Trim().ToUpperInvariant() : string.Empty))
            .Select(g => g.MaxBy(i => i.Date)!)
            .Select(i => new InspectionStatus(i, i.NextDate, i.NextDate is { } next ? StateOf(next, today) : DeadlineState.Ok))
            .OrderBy(s => s.NextDate ?? DateOnly.MaxValue)
            .ThenBy(s => s.Last.DisplayName, StringComparer.CurrentCulture)
            .ToList();

    /// <summary>
    /// Ochrona dziś: od polisy obejmującej dzisiejszy dzień przez kolejne, które zaczynają się najpóźniej dzień po końcu poprzedniej
    /// (wznowienie bez przerwy). Bez polisy na dziś - data końca ostatniej (po terminie); bez żadnej polisy - null.
    /// </summary>
    public static InsuranceCoverage? Coverage(IEnumerable<EstateInsurance> policies, DateOnly today)
    {
        var list = policies.ToList();
        if (list.Count == 0)
        {
            return null;
        }

        var current = list.Where(p => p.StartDate <= today && p.EndDate >= today).Select(p => (DateOnly?)p.EndDate).Max();
        if (current is not { } until)
        {
            var lapsed = list.Where(p => p.EndDate < today).Select(p => (DateOnly?)p.EndDate).Max();
            // Tylko polisy przyszłe (np. nowa wykupiona z wyprzedzeniem) - ochrona zacznie się później, termin to jej początek.
            return lapsed is { } end
                ? new InsuranceCoverage(null, end.AddDays(1), DeadlineState.Overdue)
                : new InsuranceCoverage(null, null, StateOf(list.Min(p => p.StartDate), today));
        }

        for (var extended = true; extended;)
        {
            var next = list.Where(p => p.StartDate <= until.AddDays(1) && p.EndDate > until).Select(p => (DateOnly?)p.EndDate).Max();
            extended = next is not null;
            until = next ?? until;
        }

        return new InsuranceCoverage(until, null, StateOf(until, today));
    }

    /// <summary>Terminy nieruchomości wymagające uwagi (po terminie albo wkrótce): przeglądy i koniec ochrony ubezpieczeniowej.</summary>
    public static IReadOnlyList<EstateDeadline> Deadlines(Estate estate, IReadOnlyCollection<EstateInspection> inspections,
        IReadOnlyCollection<EstateInsurance> policies, DateOnly today) =>
        Schedule(estate, inspections, policies, today).Where(d => d.State != DeadlineState.Ok).ToList();

    /// <summary>
    /// Wszystkie terminy nieruchomości z datą - także odległe (do powiadomień wysyłanych z wyprzedzeniem): następne przeglądy i koniec ochrony
    /// ubezpieczeniowej (albo jej brak / początek).
    /// </summary>
    public static IReadOnlyList<EstateDeadline> Schedule(Estate estate, IReadOnlyCollection<EstateInspection> inspections,
        IReadOnlyCollection<EstateInsurance> policies, DateOnly today)
    {
        var result = Inspections(inspections, today)
            .Where(s => s.NextDate is not null)
            .Select(s => new EstateDeadline(estate.Id, estate.Name, $"Przegląd: {s.Last.DisplayName}", s.NextDate!.Value, s.State))
            .ToList();
        if (Coverage(policies, today) is { } coverage)
        {
            result.Add(coverage.CoveredUntil is { } until
                ? new EstateDeadline(estate.Id, estate.Name, "Koniec ubezpieczenia", until, coverage.State, EstateDeadlineKind.Insurance)
                : new EstateDeadline(estate.Id, estate.Name, coverage.LapsedOn is null ? "Początek ubezpieczenia" : "Brak ważnego ubezpieczenia",
                    coverage.LapsedOn ?? policies.Min(p => p.StartDate), coverage.State, EstateDeadlineKind.Insurance));
        }

        return result.OrderBy(d => d.Date).ToList();
    }

    /// <summary>Terminy od najpilniejszych: najpierw po terminie, potem wkrótce - każde grupy od najbliższej daty.</summary>
    public static IReadOnlyList<EstateDeadline> ByUrgency(IEnumerable<EstateDeadline> deadlines) =>
        deadlines.OrderBy(d => d.State == DeadlineState.Overdue ? 0 : 1).ThenBy(d => d.Date).ToList();

    /// <summary>Najem w kolejnych latach (od najnowszego) - tylko lata z wpisami.</summary>
    public static IReadOnlyList<RentalYear> RentalYears(IEnumerable<EstateEntry> entries) =>
        entries.GroupBy(e => e.Date.Year)
            .Select(g => new RentalYear(g.Key, Sum(g, EstateEntryKind.Income), Sum(g, EstateEntryKind.Cost), Sum(g, EstateEntryKind.Tax)))
            .OrderByDescending(y => y.Year)
            .ToList();

    /// <summary>Najem z ostatnich 12 miesięcy (do <paramref name="today"/> włącznie).</summary>
    public static RentalYear TrailingYear(IEnumerable<EstateEntry> entries, DateOnly today)
    {
        var last = entries.Where(e => e.Date <= today && e.Date > today.AddYears(-1)).ToList();
        return new RentalYear(today.Year, Sum(last, EstateEntryKind.Income), Sum(last, EstateEntryKind.Cost), Sum(last, EstateEntryKind.Tax));
    }

    /// <summary>Stopa zwrotu netto z najmu: netto z 12 miesięcy wobec wartości nieruchomości (null - bez wartości).</summary>
    public static decimal? Yield(RentalYear year, Estate estate) => estate.ValueForYield is > 0 and var value ? year.Net / value : null;

    /// <summary>Wpisy najmu nieruchomości do analizy dochodu pasywnego - z nazwą nieruchomości do źródła dochodu.</summary>
    public static IReadOnlyList<RentalFlow> RentalFlows(IEnumerable<Estate> estates, IEnumerable<EstateEntry> entries)
    {
        var names = estates.ToDictionary(e => e.Id, e => e.Name);
        return entries.Where(e => names.ContainsKey(e.EstateId)).Select(e => new RentalFlow(e.EstateId, names[e.EstateId], e.Date, e.Kind, e.Amount)).ToList();
    }

    private static decimal Sum(IEnumerable<EstateEntry> entries, EstateEntryKind kind) => entries.Where(e => e.Kind == kind).Sum(e => e.Amount);
}
