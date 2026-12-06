namespace FinTeczka.Domain.Utilities;

/// <summary>Zwrot samej fotowoltaiki w jednym systemie rozliczeń: oszczędność roczna (rok przeciętny), oszczędności do dziś i dzień zwrotu kosztu netto.</summary>
public sealed record PvSystemPayback(PvSettlement Settlement, decimal AnnualSavings, decimal SavingsToDate, DateOnly? Payback);

/// <summary>Scenariusz magazynu: działający (od dnia uruchomienia), dodany dziś albo „gdyby był od uruchomienia fotowoltaiki”.</summary>
public enum PvStorageScenarioKind
{
    Owned = 0,
    AddedToday = 1,
    FromPvStart = 2,
}

/// <summary>
/// Magazyn w jednym systemie rozliczeń: średnia oszczędność roczna i suma w okresie rachunku, dzień zwrotu kosztu netto magazynu
/// oraz średnio rocznie energia z paneli oddana z magazynu i przesunięta z sieci (pozaszczyt → szczyt).
/// </summary>
public sealed record PvStorageOutcome(PvSettlement Settlement, decimal AnnualSavings, decimal TotalSavings, DateOnly? Payback, decimal ShiftedPerYear,
    decimal GridShiftedPerYear);

public sealed record PvStorageScenario(PvStorageScenarioKind Kind, DateOnly From, DateOnly To, IReadOnlyList<PvStorageOutcome> Outcomes)
{
    public string Title => Kind switch
    {
        PvStorageScenarioKind.Owned => "Twój magazyn",
        PvStorageScenarioKind.AddedToday => "Magazyn dodany dziś",
        _ => "Gdyby magazyn był od uruchomienia PV",
    };
}

/// <summary>Porównanie systemów rozliczeń: sama fotowoltaika i scenariusze magazynu.</summary>
public sealed record PvComparison(IReadOnlyList<PvSystemPayback> Pv, IReadOnlyList<PvStorageScenario> Storage);

/// <summary>
/// Fotowoltaika i magazyn w obu systemach rozliczeń (<see cref="PvSettlements"/>) na tych samych przepływach energii - bez magazynu
/// (odczyty po uruchomieniu działającego magazynu cofnięte o jego przesunięcie). Oszczędność magazynu w okresie to różnica wyceny
/// przepływów z magazynem (<see cref="PvStorageModel.With"/>) i bez niego - te same ceny, ten sam system. Okres rachunku magazynu:
/// <see cref="PvStorageModel.HorizonYears"/> lat od uruchomienia.
/// </summary>
public static class PvStorageCalculator
{
    private static readonly PvSettlement[] Systems = [PvSettlement.NetMetering, PvSettlement.NetBilling];

    /// <param name="flows">Przepływy bez magazynu - lata z odczytów i prognoza co najmniej do końca okresów rachunku magazynu.</param>
    /// <param name="ownedShifts">Przesunięcie działającego magazynu w latach z odczytów (z licznika rozładowania albo szacunek) - według początku okresu.</param>
    public static PvComparison Compare(PvInstallation installation, PvFlows flows, PvStorage? storage, IReadOnlyDictionary<DateOnly, StorageShift>? ownedShifts,
        PvPriceTable prices, DateOnly today)
    {
        if (flows.Actual.Count == 0)
        {
            return new PvComparison([], []);
        }

        var pv = Systems.Select(system =>
        {
            var cost = installation.NetCostPln;
            decimal cumulative = 0, toDate = 0;
            var gaps = new List<(DateOnly, decimal?)>();
            foreach (var period in flows.All.Where(p => p.Year <= installation.StartDate.Year + PvPaybackCalculator.HorizonYears))
            {
                var savings = PvSettlements.Value(period, system, installation.StartDate, prices).Savings;
                cumulative += savings;
                toDate += period.Projected ? 0 : savings;
                gaps.Add((period.To, cumulative - cost));
            }

            var annual = flows.Basis is { } basis ? PvSettlements.Value(basis, system, installation.StartDate, prices).Savings : 0m;
            return new PvSystemPayback(system, Math.Round(annual, 2), Math.Round(toDate, 2), Payback.Crossing(gaps, installation.StartDate, cost));
        }).ToList();

        var scenarios = new List<PvStorageScenario>();
        if (storage is { CapacityKwh: > 0 })
        {
            if (storage.StartDate is { } owned)
            {
                scenarios.Add(Scenario(PvStorageScenarioKind.Owned, owned, installation, flows, storage, ownedShifts, prices));
            }
            else
            {
                scenarios.Add(Scenario(PvStorageScenarioKind.AddedToday, today, installation, flows, storage, null, prices));
            }

            if (storage.StartDate != installation.StartDate)
            {
                scenarios.Add(Scenario(PvStorageScenarioKind.FromPvStart, installation.StartDate, installation, flows, storage, null, prices));
            }
        }

        return new PvComparison(pv, scenarios);
    }

    private static PvStorageScenario Scenario(PvStorageScenarioKind kind, DateOnly from, PvInstallation installation, PvFlows flows, PvStorage storage,
        IReadOnlyDictionary<DateOnly, StorageShift>? ownedShifts, PvPriceTable prices)
    {
        var to = from.AddYears(PvStorageModel.HorizonYears).AddDays(-1);
        var periods = flows.All.Where(p => p.To >= from && p.From <= to)
            .Select(p => (Period: p, Shift: !p.Projected && ownedShifts is not null && ownedShifts.TryGetValue(p.From, out var known)
                ? known
                : PvStorageModel.Shift(p, storage, from, to, from, prices.Price(p.Year))))
            .ToList();
        var years = (decimal)(Math.Min(to.DayNumber, flows.Horizon.DayNumber) - from.DayNumber + 1) / 365.25m;
        var outcomes = Systems.Select(system =>
        {
            decimal cumulative = 0, pv = 0, grid = 0;
            var gaps = new List<(DateOnly, decimal?)>();
            foreach (var (period, shift) in periods)
            {
                var without = PvSettlements.Value(period, system, installation.StartDate, prices).Savings;
                decimal Gain(StorageShift s) => PvSettlements.Value(PvStorageModel.With(period, s), system, installation.StartDate, prices).Savings - without;

                // Ładowanie z sieci tylko wtedy, gdy w tym systemie coś daje (w opustach z nadwyżką w szczycie - nie).
                var used = shift.DeliveredFromGrid > 0 && Gain(shift.PvOnly()) >= Gain(shift) ? shift.PvOnly() : shift;
                cumulative += Gain(used);
                pv += used.DeliveredFromPv;
                grid += used.DeliveredFromGrid;
                gaps.Add((period.To, cumulative - storage.NetCostPln));
            }

            return new PvStorageOutcome(system, years > 0 ? Math.Round(cumulative / years, 2) : 0m, Math.Round(cumulative, 2),
                Payback.Crossing(gaps, from, storage.NetCostPln),
                years > 0 ? Math.Round(pv / years, 0) : 0m,
                years > 0 ? Math.Round(grid / years, 0) : 0m);
        }).ToList();
        return new PvStorageScenario(kind, from, to, outcomes);
    }
}
