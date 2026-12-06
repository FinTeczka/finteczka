using FinTeczka.Domain.Estates;

namespace FinTeczka.Domain.Tests;

/// <summary>Ryczałt od przychodów z najmu prywatnego (Opis.txt pkt 54).</summary>
public class RentalTaxTests
{
    private static readonly Guid Flat = Guid.NewGuid();
    private static readonly Guid House = Guid.NewGuid();
    private static readonly RentalTaxSettings Monthly = new();

    private static EstateEntry Income(int year, int month, decimal amount, Guid? estate = null, int day = 10) =>
        new() { EstateId = estate ?? Flat, Date = new DateOnly(year, month, day), Kind = EstateEntryKind.Income, Amount = amount };

    [Fact]
    public void Monthly_tax_is_eight_and_a_half_percent_in_full_zlotys_due_on_the_20th_or_the_next_working_day()
    {
        var periods = RentalTax.Periods(
            [Income(2026, 1, 3_000m), Income(2026, 8, 1_234.49m), Income(2026, 8, 0.01m, day: 20), Income(2026, 12, 3_000m), Income(2025, 11, 3_000m)], 2026, Monthly);

        // Sierpień: 1 234,50 zł → podstawa 1 235 zł → 104,975 → 105 zł; wpisy z innego roku się nie liczą.
        Assert.Equal([("2026-01", 3_000m, 255m), ("2026-08", 1_234.50m, 105m), ("2026-12", 3_000m, 255m)], periods.Select(p => (p.Key, p.Income, p.Tax)));
        Assert.Equal(["styczeń 2026", "sierpień 2026", "grudzień 2026"], periods.Select(p => p.Label));
        // 20.02.2026 to piątek; 20.09.2026 - niedziela, więc poniedziałek 21.09; za grudzień - do 20 stycznia.
        Assert.Equal([new DateOnly(2026, 2, 20), new DateOnly(2026, 9, 21), new DateOnly(2027, 1, 20)], periods.Select(p => p.DueDate));
        Assert.Equal((new DateOnly(2026, 8, 1), new DateOnly(2026, 8, 31)), (periods[1].Start, periods[1].End));
        // Za grudzień 2022 i wcześniejsze obowiązywał jeszcze koniec lutego.
        Assert.Equal(new DateOnly(2023, 2, 28), RentalTax.DueDate(2022, 12, quarterly: false));
        Assert.Equal(new DateOnly(2024, 1, 22), RentalTax.DueDate(2023, 12, quarterly: false)); // 20.01.2024 to sobota
    }

    [Fact]
    public void Yearly_limit_counts_the_income_itself_and_not_the_rounded_bases_of_earlier_periods()
    {
        // Do marca 99 996,98 zł przychodu: z limitu zostaje 3,02 zł, a nie 4 zł jak z podstaw zaokrąglonych do złotych (60 000 + 39 996).
        var periods = RentalTax.Periods([Income(2026, 1, 60_000.49m), Income(2026, 2, 39_996.49m), Income(2026, 3, 1_005m)], 2026, Monthly);

        // Marzec: 3,02 zł × 8,5% + 1 001,98 zł × 12,5% = 125,50 zł → 126 zł (przy 4 zł w limicie wyszłoby 125,47 → 125 zł).
        Assert.Equal((126m, 1_001.98m), (periods[2].Tax, periods[2].AtHigherRate));
    }

    [Fact]
    public void Income_above_the_yearly_limit_is_taxed_at_twelve_and_a_half_percent()
    {
        var entries = Enumerable.Range(1, 5).Select(m => Income(2026, m, 30_000m)).ToList();

        var periods = RentalTax.Periods(entries, 2026, Monthly);

        // Do kwietnia 90 000 zł; w kwietniu 10 000 zł po 8,5% i 20 000 zł po 12,5%; maj w całości 12,5%.
        Assert.Equal([2_550m, 2_550m, 2_550m, 850m + 2_500m, 3_750m], periods.Select(p => p.Tax));
        Assert.Equal([0m, 0m, 0m, 20_000m, 30_000m], periods.Select(p => p.AtHigherRate));

        // Małżonkowie rozliczający całość przez jedno z nich: 200 000 zł - ale dopiero od przychodów 2023 r.
        var spouses = Monthly with { SpousesJointLimit = true };
        Assert.All(RentalTax.Periods(entries, 2026, spouses), p => Assert.Equal(2_550m, p.Tax));
        Assert.Equal((200_000m, 100_000m, 100_000m), (RentalTax.LimitFor(2023, true), RentalTax.LimitFor(2022, true), RentalTax.LimitFor(2026, false)));
        // Przed 2018 r. jedna stawka 8,5% bez limitu.
        Assert.All(RentalTax.Periods(Enumerable.Range(1, 5).Select(m => Income(2017, m, 30_000m)), 2017, Monthly), p => Assert.Equal(2_550m, p.Tax));
    }

    [Fact]
    public void Co_owner_without_spouses_declaration_pays_on_own_share_with_own_limit()
    {
        // Art. 12 ust. 5-6 ustawy o ryczałcie: każdy współwłaściciel od swojej części przychodu, z własnym limitem 100 000 zł.
        var entries = new List<EstateEntry> { Income(2026, 3, 120_000m), Income(2026, 3, 10_000m, House) };
        var halfOfFlat = Monthly with { IncomeShares = new Dictionary<Guid, decimal> { [Flat] = 50m } };

        var period = Assert.Single(RentalTax.Periods(entries, 2026, halfOfFlat));
        Assert.Equal(70_000m, period.Income);  // 60 000 (połowa mieszkania) + 10 000 (dom w całości)
        Assert.Equal(5_950m, period.Tax);      // w całości 8,5% - zamiast 8 500 + 3 750 od 130 000 zł
        Assert.Equal(0.5m, halfOfFlat.ShareOf(Flat));
        Assert.Equal(1m, (halfOfFlat with { SpousesJointLimit = true }).ShareOf(Flat)); // oświadczenie małżonków - udział jednego z nich nie gra roli

        var tax = RentalTax.EffectiveEntries(entries, halfOfFlat).Where(e => e.Kind == EstateEntryKind.Tax).ToList();
        Assert.Equal((5_100m, 850m), (tax.Single(e => e.EstateId == Flat).Amount, tax.Single(e => e.EstateId == House).Amount)); // podatek według udziałów
    }

    [Fact]
    public void Spouses_declaration_covers_only_the_spouses_share_of_a_flat_co_owned_with_someone_else()
    {
        // Mieszkanie po połowie z bratem: oświadczenie małżonków obejmuje ich połowę, brat płaci od swojej (art. 12 ust. 5-6).
        var entries = new List<EstateEntry> { Income(2026, 3, 120_000m), Income(2026, 3, 10_000m, House) };
        var spouses = Monthly with
        {
            SpousesJointLimit = true,
            SpousesIncomeShares = new Dictionary<Guid, decimal> { [Flat] = 50m },
            IncomeShares = new Dictionary<Guid, decimal> { [Flat] = 25m, [House] = 50m }, // udziały bez oświadczenia - nie w tym trybie
        };

        var period = Assert.Single(RentalTax.Periods(entries, 2026, spouses));
        Assert.Equal(70_000m, period.Income); // 60 000 (część małżonków) + 10 000 (dom w całości)
        Assert.Equal((0.5m, 1m), (spouses.ShareOf(Flat), spouses.ShareOf(House)));
        // Bez oświadczenia liczą się udziały użytkownika - łączny udział małżonków nie zmienia ich znaczenia.
        Assert.Equal((0.25m, 0.5m), ((spouses with { SpousesJointLimit = false }).ShareOf(Flat), (spouses with { SpousesJointLimit = false }).ShareOf(House)));
    }

    [Fact]
    public void Quarterly_payments_group_months_and_are_due_after_the_quarter()
    {
        var quarterly = Monthly with { Quarterly = true };
        var periods = RentalTax.Periods([Income(2026, 1, 3_000m), Income(2026, 2, 3_000m), Income(2026, 3, 3_000m), Income(2026, 11, 2_000m)], 2026, quarterly);

        Assert.Equal([("2026-Q1", "I kwartał 2026", 9_000m, 765m, new DateOnly(2026, 4, 20)), ("2026-Q4", "IV kwartał 2026", 2_000m, 170m, new DateOnly(2027, 1, 20))],
            periods.Select(p => (p.Key, p.Label, p.Income, p.Tax, p.DueDate)));
        Assert.Equal((new DateOnly(2026, 10, 1), new DateOnly(2026, 12, 31)), (periods[1].Start, periods[1].End));
    }

    [Fact]
    public void Calculated_tax_replaces_manual_tax_entries_and_is_shared_between_estates_by_their_income()
    {
        var manualTax = new EstateEntry { EstateId = Flat, Date = new DateOnly(2026, 3, 20), Kind = EstateEntryKind.Tax, Amount = 999m };
        var cost = new EstateEntry { EstateId = Flat, Date = new DateOnly(2026, 3, 5), Kind = EstateEntryKind.Cost, Amount = 400m };
        EstateEntry[] entries = [Income(2026, 3, 3_000m), Income(2026, 3, 1_000m, House, day: 25), Income(2026, 4, 3_000m), manualTax, cost];

        var effective = RentalTax.EffectiveEntries(entries, Monthly);

        // Marzec: 4 000 zł → 340 zł, z tego 255 zł mieszkania i 85 zł domu - z datą ostatniego przychodu nieruchomości w okresie.
        Assert.Equal(
            [(Flat, new DateOnly(2026, 3, 10), 255m), (House, new DateOnly(2026, 3, 25), 85m), (Flat, new DateOnly(2026, 4, 10), 255m)],
            effective.Where(e => e.Kind == EstateEntryKind.Tax).OrderBy(e => e.Date).Select(e => (e.EstateId, e.Date, e.Amount)));
        Assert.Contains(cost, effective);
        Assert.DoesNotContain(manualTax, effective);
        Assert.Equal(3, effective.Count(e => e.Kind == EstateEntryKind.Income));

        // Podatek z wpisów ręcznych - bez zmian.
        Assert.Equal(entries, RentalTax.EffectiveEntries(entries, Monthly with { Automatic = false }));
    }

    [Fact]
    public void Reminders_cover_finished_unpaid_periods_due_soon_or_recently_overdue()
    {
        var today = new DateOnly(2026, 11, 10);
        var estates = new[] { new Estate { Id = Flat, Name = "Mieszkanie" }, new Estate { Id = House, Name = "Dom" } };
        EstateEntry[] entries =
        [
            Income(2026, 8, 3_000m), Income(2026, 9, 3_000m), Income(2026, 10, 1_000m), Income(2026, 10, 3_000m, House), Income(2026, 11, 3_000m),
        ];

        var deadlines = RentalTax.Deadlines(estates, entries, Monthly, today);

        // Sierpień (termin 21.09) - dawniej niż 31 dni temu, bez wypominania; listopad jeszcze trwa. Październik - przy domu (większy przychód).
        Assert.Equal(
            [
                ("Mieszkanie", "Ryczałt od najmu za wrzesień 2026: 255 zł", new DateOnly(2026, 10, 20), DeadlineState.Overdue),
                ("Dom", "Ryczałt od najmu za październik 2026: 340 zł", new DateOnly(2026, 11, 20), DeadlineState.DueSoon),
            ], deadlines.Select(d => (d.EstateName, d.What, d.Date, d.State)));

        Assert.Equal(["2026-10"], RentalTax.Unpaid(entries, Monthly with { Paid = ["2026-09"] }, today).Select(p => p.Key));
        Assert.Empty(RentalTax.Unpaid(entries, Monthly with { Remind = false }, today));
        Assert.Empty(RentalTax.Unpaid(entries, Monthly with { Automatic = false }, today));
        // Grudzień poprzedniego roku: termin 20 stycznia - przypomnienie w styczniu.
        Assert.Equal(["2026-12"], RentalTax.Unpaid([Income(2026, 12, 3_000m)], Monthly, new DateOnly(2027, 1, 5)).Select(p => p.Key));
    }
}
