using FinTeczka.Domain.Market;
using FinTeczka.Domain.Portfolio;

namespace FinTeczka.Domain.Tests;

public class WithdrawalRuleTests
{
    /// <summary>Inflacja: 2023 - 2% (maj), 2024 - 4% (marzec), 2025 - 5% (czerwiec), 2026 - 0; odczyty GUS do <paramref name="until"/>.</summary>
    private static PriceLevel Levels((int Year, int Month) until)
    {
        var rates = new List<InflationRate>();
        for (var m = new DateOnly(2022, 1, 1); (m.Year, m.Month).CompareTo(until) <= 0; m = m.AddMonths(1))
        {
            var index = (m.Year, m.Month) switch { (2023, 5) => 102m, (2024, 3) => 104m, (2025, 6) => 105m, _ => 100m };
            rates.Add(new InflationRate { Year = m.Year, Month = m.Month, CpiIndex = 100, MonthIndex = index });
        }

        return new PriceLevel(rates);
    }

    private static readonly IReadOnlyList<DailyValue> History =
    [
        new(new DateOnly(2023, 6, 30), 800_000, 800_000, 0),
        new(new DateOnly(2024, 12, 31), 1_000_000, 0, 0),
        new(new DateOnly(2025, 12, 31), 1_500_000, 0, 0),
        new(new DateOnly(2026, 10, 15), 1_700_000, 0, 0),
    ];

    [Fact]
    public void Expenses_grow_each_year_by_last_years_inflation_and_set_the_capital_for_the_3_and_4_percent_rules()
    {
        var plan = new ExpensePlan(2024, 5000);

        var report = WithdrawalRuleCalculator.Calculate(plan, Levels((2026, 9)), History, History, new DateOnly(2026, 10, 15));

        Assert.Equal(5460m, report.MonthlyExpenses); // 5000 × 1,04 (2024) × 1,05 (2025)
        Assert.Equal(0.092, report.InflationSinceBase!.Value, 9);
        Assert.False(report.Preliminary);
        Assert.Equal(2_184_000m, report.Rule3.RequiredCapital); // 5460 × 12 / 3%
        Assert.Equal(484_000m, report.Rule3.Missing);
        Assert.False(report.Rule3.Met);
        Assert.Equal(1_638_000m, report.Rule4.RequiredCapital); // 5460 × 12 / 4%
        Assert.True(report.Rule4.Met);
        Assert.Equal(62_000m, report.Rule4.Surplus);
        Assert.Equal(4250m, report.Rule3.SafeMonthlyWithdrawal); // 1,7 mln × 3% / 12

        Assert.Equal([2024, 2025, 2026], report.Years.Select(y => y.Year));
        Assert.Equal([5000m, 5200m, 5460m], report.Years.Select(y => y.MonthlyExpenses));
        Assert.Equal([null, 0.04, 0.05], report.Years.Select(y => y.Inflation is { } i ? Math.Round(i, 9) : (double?)null));
        Assert.Equal([1_000_000m, 1_500_000m, 1_700_000m], report.Years.Select(y => y.PortfolioValue));
        Assert.Equal(1_500_000 / 2_080_000.0, report.Years[1].Coverage3!.Value, 9);
    }

    [Fact]
    public void Chart_deflates_expenses_before_the_base_year_and_steps_the_capital_yearly()
    {
        var report = WithdrawalRuleCalculator.Calculate(new ExpensePlan(2024, 5000), Levels((2026, 9)), History, History, new DateOnly(2026, 10, 15));

        Assert.Equal([new DateOnly(2023, 6, 30), new DateOnly(2024, 12, 31), new DateOnly(2025, 12, 31), new DateOnly(2026, 10, 15)],
            report.Series.Select(p => p.Date));
        Assert.Equal(Math.Round(5000m / 1.02m, 2) * 400, report.Series[0].Capital3); // 2023: wydatki bez inflacji 2023
        Assert.Equal(2_000_000m, report.Series[1].Capital3);
        Assert.Equal(1_560_000m, report.Series[2].Capital4); // 5200 × 300
    }

    [Fact]
    public void Missing_december_reading_marks_this_years_expenses_as_preliminary()
    {
        var report = WithdrawalRuleCalculator.Calculate(new ExpensePlan(2024, 5000), Levels((2025, 10)), History, History, new DateOnly(2026, 1, 10));

        Assert.True(report.Preliminary);
        Assert.Equal(5460m, report.MonthlyExpenses); // inflacja 2025 do października (ostatni odczyt)
        Assert.True(report.Years[^1].Preliminary);
        Assert.Equal((2025, 10), report.CpiUntil);
    }
}
