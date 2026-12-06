using FinTeczka.Domain.Goals;

namespace FinTeczka.Domain.Tests;

/// <summary>Cele finansowe i projekcja (Opis.txt pkt 58).</summary>
public class GoalProjectorTests
{
    private static readonly DateOnly Today = new(2025, 10, 15);

    [Fact]
    public void Target_follows_the_kind_of_goal()
    {
        // Zasada 3%: roczne wydatki / 3% (ok. 33,3 raza), 4% - 25 razy.
        Assert.Equal(2_400_000m, new FinancialGoal { Kind = GoalKind.FinancialIndependence, MonthlyExpenses = 6_000m, WithdrawalRatePercent = 3m }.Target);
        Assert.Equal(1_800_000m, new FinancialGoal { Kind = GoalKind.FinancialIndependence, MonthlyExpenses = 6_000m, WithdrawalRatePercent = 4m }.Target);
        Assert.Equal(36_000m, new FinancialGoal { Kind = GoalKind.EmergencyFund, MonthlyExpenses = 6_000m, Months = 6 }.Target);
        Assert.Equal(120_000m, new FinancialGoal { Kind = GoalKind.DownPayment, PropertyPrice = 600_000m, DownPaymentPercent = 20m }.Target);
        Assert.Equal(50_000m, new FinancialGoal { Kind = GoalKind.Custom, Amount = 50_000m }.Target);
    }

    [Fact]
    public void Without_return_the_goal_is_reached_when_contributions_cover_the_gap()
    {
        var goal = new FinancialGoal { Kind = GoalKind.Custom, Amount = 36_000m, MonthlyContribution = 1_000m };

        var p = GoalProjector.Project(goal, capital: 12_000m, Today);

        Assert.Equal((24, new DateOnly(2027, 10, 15)), (p.Months, p.ReachedOn)); // brakuje 24 000 zł = 24 wpłaty
        Assert.Equal((24_000m, false), (p.Missing, p.Reached));
        Assert.Equal(1m / 3m, p.Progress, 6);
        var afterYear = p.Years[1];
        Assert.Equal((new DateOnly(2026, 10, 15), 24_000m, 12_000m, 0m), (afterYear.Date, afterYear.Value, afterYear.Contributions, afterYear.Growth));
    }

    [Fact]
    public void Return_compounds_monthly_and_shortens_the_way_to_the_goal()
    {
        var goal = new FinancialGoal { Kind = GoalKind.Custom, Amount = 200_000m, MonthlyContribution = 1_000m, ReturnPercent = 5m };

        var p = GoalProjector.Project(goal, capital: 100_000m, Today);

        // Rok: 5% od kapitału (105 000 zł) i 12 wpłat z odsetkami za średnio niecałe pół roku (ok. 12 273 zł).
        Assert.InRange(p.Years[1].Value, 117_260m, 117_285m);
        Assert.Equal(63, p.Months); // bez zysku byłoby 100 miesięcy
        Assert.True(p.Years[1].Growth > 5_000m);
        // Warianty: ostrożny dłużej, optymistyczny krócej niż zakładany.
        Assert.Equal(["Ostrożny", "Zakładany", "Optymistyczny"], p.Scenarios.Select(s => s.Name));
        Assert.Equal([3m, 5m, 7m], p.Scenarios.Select(s => s.ReturnPercent));
        Assert.True(p.Scenarios[0].Months > p.Scenarios[1].Months && p.Scenarios[1].Months > p.Scenarios[2].Months);
        Assert.Equal(p.Months, p.Scenarios[1].Months);
    }

    [Fact]
    public void Goal_already_met_and_goal_out_of_reach_are_told_apart()
    {
        var met = GoalProjector.Project(new FinancialGoal { Kind = GoalKind.Custom, Amount = 10_000m }, capital: 15_000m, Today);
        Assert.Equal((0, Today, true, 1m), (met.Months, met.ReachedOn, met.Reached, met.Progress));

        // Bez wpłat i bez zysku kapitał nie rośnie; ujemna stopa bez wpłat oddala cel.
        var still = GoalProjector.Project(new FinancialGoal { Kind = GoalKind.Custom, Amount = 10_000m }, capital: 5_000m, Today);
        Assert.Equal((null, null), (still.Months, still.ReachedOn));
        Assert.Null(GoalProjector.MonthsToReach(5_000m, 10_000m, 0m, -2m));
        Assert.Null(GoalProjector.MonthsToReach(0m, 10_000_000m, 100m, 0m)); // ponad 100 lat
    }

    [Fact]
    public void Deadline_gives_the_contribution_needed_to_be_on_time()
    {
        var goal = new FinancialGoal
        {
            Kind = GoalKind.DownPayment, PropertyPrice = 600_000m, DownPaymentPercent = 20m, MonthlyContribution = 1_000m, Deadline = new DateOnly(2028, 10, 15),
        };

        var p = GoalProjector.Project(goal, capital: 48_000m, Today);

        Assert.Equal(72, p.Months); // 72 000 zł po 1 000 zł
        Assert.Equal((false, 84_000m, 2_000m), (p.OnTrack, p.ValueAtDeadline, p.RequiredMonthly)); // 36 miesięcy: 48 000 + 36 000; potrzeba 72 000 / 36
        Assert.True(GoalProjector.Project(goal with { MonthlyContribution = 2_000m }, 48_000m, Today).OnTrack);
        Assert.Null(GoalProjector.Project(goal with { Deadline = null }, 48_000m, Today).OnTrack);

        // Z zyskiem potrzebna wpłata jest niższa, a przy dużym kapitale sam wzrost wystarczy.
        Assert.InRange(GoalProjector.RequiredMonthly(48_000m, 120_000m, 36, 5m), 1_500m, 1_999m);
        Assert.Equal(0m, GoalProjector.RequiredMonthly(119_000m, 120_000m, 36, 5m));
        var needed = GoalProjector.RequiredMonthly(48_000m, 120_000m, 36, 5m);
        Assert.Equal(120_000m, GoalProjector.ValueAfter(48_000m, needed, 36, 5m), 0);
    }

    [Theory]
    [InlineData("2025-10-15", "2026-10-15", 12)]
    [InlineData("2025-10-15", "2026-10-16", 12)] // koniec października 2026 jest już po terminie - bez trzynastej wpłaty
    [InlineData("2025-10-15", "2026-10-31", 13)]
    [InlineData("2025-10-15", "2025-11-01", 1)]
    [InlineData("2025-10-31", "2025-11-30", 2)]
    [InlineData("2025-10-15", "2025-10-15", 0)]
    public void Months_to_the_deadline_count_the_month_end_contributions_before_it(string from, string to, int expected) =>
        Assert.Equal(expected, GoalProjector.MonthsBetween(DateOnly.Parse(from), DateOnly.Parse(to)));
}
