using FinTeczka.Domain.Estates;

namespace FinTeczka.Domain.Tests;

/// <summary>Terminy przeglądów i ubezpieczeń oraz najem nieruchomości - zmyślone dane.</summary>
public class EstateCalculatorTests
{
    private static readonly DateOnly Today = new(2026, 11, 9);
    private static readonly Estate House = new() { Name = "Dom", EstimatedValue = 1_000_000m, PurchasePrice = 500_000m };

    private static EstateInspection Inspection(InspectionKind kind, string date, int? months = null, string? title = null) =>
        new() { EstateId = House.Id, Kind = kind, Date = DateOnly.Parse(date), IntervalMonths = months ?? kind.DefaultIntervalMonths(), Title = title };

    private static EstateInsurance Policy(string start, string end) => new() { EstateId = House.Id, Insurer = "TU", StartDate = DateOnly.Parse(start), EndDate = DateOnly.Parse(end) };

    [Fact]
    public void Next_inspection_follows_the_latest_one_of_each_kind()
    {
        var statuses = EstateCalculator.Inspections(
        [
            Inspection(InspectionKind.Gas, "2024-10-01"),
            Inspection(InspectionKind.Gas, "2025-10-20"), // najnowszy gazowy - następny 20.10.2026, po terminie
            Inspection(InspectionKind.Chimney, "2025-11-30"), // następny 30.11.2026 - za 21 dni
            Inspection(InspectionKind.Electrical, "2023-05-10"), // co 5 lat - 10.05.2028
            Inspection(InspectionKind.Other, "2026-01-15", 12, "Szambo"),
            Inspection(InspectionKind.Other, "2026-03-01", 6, "Brama garażowa"), // inny przegląd „Inny” - osobno
            Inspection(InspectionKind.Heating, "2026-02-01", 0), // bez następnego
        ], Today);

        // Najbliższe terminy pierwsze (po terminie też), przegląd bez następnego na końcu; z dwóch gazowych liczy się najnowszy.
        Assert.Equal(
        [
            ("Brama garażowa", (DateOnly?)new DateOnly(2026, 9, 1), DeadlineState.Overdue),
            ("Instalacja gazowa", new DateOnly(2026, 10, 20), DeadlineState.Overdue),
            ("Kominiarski", new DateOnly(2026, 11, 30), DeadlineState.DueSoon),
            ("Szambo", new DateOnly(2027, 1, 15), DeadlineState.Ok),
            ("Instalacja elektryczna i odgromowa", new DateOnly(2028, 5, 10), DeadlineState.Ok),
            ("Kocioł / pompa ciepła", null, DeadlineState.Ok),
        ], statuses.Select(s => (s.Last.DisplayName, s.NextDate, s.State)));
    }

    [Fact]
    public void Coverage_runs_through_renewals_without_a_gap_and_reports_a_lapse()
    {
        // Polisa do końca listopada i wznowienie od 1 grudnia - ochrona trwa do końca wznowienia.
        var renewed = EstateCalculator.Coverage([Policy("2025-12-01", "2026-11-30"), Policy("2026-12-01", "2027-11-30")], Today)!;
        Assert.Equal((new DateOnly(2027, 11, 30), (DateOnly?)null, DeadlineState.Ok), (renewed.CoveredUntil!.Value, renewed.LapsedOn, renewed.State));

        // Bez wznowienia - kończy się za 21 dni.
        var expiring = EstateCalculator.Coverage([Policy("2025-12-01", "2026-11-30")], Today)!;
        Assert.Equal((new DateOnly(2026, 11, 30), DeadlineState.DueSoon), (expiring.CoveredUntil!.Value, expiring.State));

        // Przerwa między polisami: ochrona kończy się z pierwszą.
        var gap = EstateCalculator.Coverage([Policy("2025-12-01", "2026-11-30"), Policy("2026-12-05", "2027-12-04")], Today)!;
        Assert.Equal(new DateOnly(2026, 11, 30), gap.CoveredUntil);

        var lapsed = EstateCalculator.Coverage([Policy("2024-10-01", "2025-09-30"), Policy("2025-10-01", "2026-09-30")], Today)!;
        Assert.Equal((null, new DateOnly(2026, 10, 1), DeadlineState.Overdue), (lapsed.CoveredUntil, lapsed.LapsedOn, lapsed.State));

        var future = EstateCalculator.Coverage([Policy("2026-11-20", "2027-11-19")], Today)!;
        Assert.Equal((null, (DateOnly?)null, DeadlineState.DueSoon), (future.CoveredUntil, future.LapsedOn, future.State));
        Assert.Null(EstateCalculator.Coverage([], Today));
    }

    [Fact]
    public void Deadlines_list_overdue_and_soon_items_by_date()
    {
        var deadlines = EstateCalculator.Deadlines(House,
            [Inspection(InspectionKind.Gas, "2025-10-20"), Inspection(InspectionKind.Chimney, "2026-06-01")], [Policy("2025-12-01", "2026-11-30")], Today);

        Assert.Equal(
        [
            ("Przegląd: Instalacja gazowa", new DateOnly(2026, 10, 20), DeadlineState.Overdue),
            ("Koniec ubezpieczenia", new DateOnly(2026, 11, 30), DeadlineState.DueSoon),
        ], deadlines.Select(d => (d.What, d.Date, d.State)));
        Assert.All(deadlines, d => Assert.Equal(("Dom", House.Id), (d.EstateName, d.EstateId)));
    }

    [Fact]
    public void Rental_is_summed_per_year_and_over_the_last_twelve_months_with_a_net_yield()
    {
        EstateEntry Entry(string date, EstateEntryKind kind, decimal amount) => new() { EstateId = House.Id, Date = DateOnly.Parse(date), Kind = kind, Amount = amount };
        List<EstateEntry> entries =
        [
            Entry("2025-10-10", EstateEntryKind.Income, 3_000m), // poza ostatnimi 12 miesiącami
            Entry("2025-11-10", EstateEntryKind.Income, 3_000m),
            Entry("2026-03-10", EstateEntryKind.Income, 3_000m),
            Entry("2026-03-20", EstateEntryKind.Tax, 255m),
            Entry("2026-05-02", EstateEntryKind.Cost, 1_000m),
        ];

        Assert.Equal([(2026, 3_000m, 1_000m, 255m, 1_745m), (2025, 6_000m, 0m, 0m, 6_000m)],
            EstateCalculator.RentalYears(entries).Select(y => (y.Year, y.Income, y.Costs, y.Tax, y.Net)));
        var trailing = EstateCalculator.TrailingYear(entries, Today);
        Assert.Equal(4_745m, trailing.Net);
        Assert.Equal(0.004745m, EstateCalculator.Yield(trailing, House)); // wobec szacowanej wartości, nie ceny zakupu
        Assert.Null(EstateCalculator.Yield(trailing, new Estate()));
        Assert.Equal([("Dom", 5)], EstateCalculator.RentalFlows([House], entries).GroupBy(f => f.EstateName).Select(g => (g.Key, g.Count())));
    }
}
