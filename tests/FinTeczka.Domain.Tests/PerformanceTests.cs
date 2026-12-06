using FinTeczka.Domain.Portfolio;

namespace FinTeczka.Domain.Tests;

public class PerformanceTests
{
    [Fact]
    public void Xirr_of_simple_annual_gain_is_ten_percent()
    {
        var r = Xirr.Calculate([(new DateOnly(2024, 1, 1), -1000m), (new DateOnly(2024, 12, 31), 1100m)]);
        Assert.NotNull(r);
        Assert.InRange(r!.Value, 0.0995, 0.1005);
    }

    [Fact]
    public void Xirr_of_a_period_shorter_than_a_year_is_shown_for_the_period_not_extrapolated_to_a_year()
    {
        // 1000 zł → 1050 zł w 61 dni: XIRR „rocznie” to ok. +34%, a w tym okresie zarobiono 5% - i tyle ma zobaczyć użytkownik.
        var from = new DateOnly(2025, 1, 1);
        var annual = Xirr.Calculate([(from, -1000m), (from.AddDays(61), 1050m)]);

        Assert.True(annual > 0.30);
        Assert.True(Xirr.IsShortPeriod(61));
        Assert.Equal(0.05, Xirr.ForPeriod(annual, 61)!.Value, 4);
        // Od roku wzwyż stopa roczna bez zmian; brak stopy zostaje brakiem, a strata całości nie daje liczby nieokreślonej.
        Assert.False(Xirr.IsShortPeriod(365));
        Assert.Equal(0.10, Xirr.ForPeriod(0.10, 365));
        Assert.Equal(0.10, Xirr.ForPeriod(0.10, 900));
        Assert.Null(Xirr.ForPeriod(null, 61));
        Assert.Equal(-1, Xirr.ForPeriod(-1.0, 61));
    }

    [Fact]
    public void Xirr_requires_flows_of_both_signs()
    {
        Assert.Null(Xirr.Calculate([(new DateOnly(2024, 1, 1), -1000m), (new DateOnly(2024, 6, 1), -10m)]));
    }

    [Fact]
    public void Twr_is_not_distorted_by_deposits()
    {
        var d = new DateOnly(2025, 1, 1);
        DailyValue[] history =
        [
            new(d, 1000, 1000, 1000),
            new(d.AddDays(1), 1100, 0, 0),     // +10%
            new(d.AddDays(2), 2200, 1100, 0),  // wpłata, bez zmiany wyceny
            new(d.AddDays(3), 2420, 0, 0),     // +10%
        ];
        var m = PerformanceCalculator.Calculate(history);
        Assert.InRange(m.Twr, 0.2099, 0.2101);
        Assert.Equal(2100m, m.NetFlows);
        Assert.Equal(320m, m.Gain);
        Assert.Equal(0, m.MaxDrawdown);
    }

    [Fact]
    public void Sharpe_and_sortino_are_shown_only_for_periods_of_at_least_a_year_like_cagr()
    {
        // Sesje na przemian +1% i -0,5% - ponad 20 aktywnych dni, ale okres krótszy niż rok.
        static List<DailyValue> History(int days)
        {
            var d = new DateOnly(2024, 1, 1);
            var list = new List<DailyValue> { new(d, 1000, 1000, 0) };
            var value = 1000m;
            for (var i = 1; i <= days; i++)
            {
                value *= i % 2 == 0 ? 1.01m : 0.995m;
                list.Add(new(d.AddDays(i), value, 0, 0));
            }

            return list;
        }

        var month = PerformanceCalculator.Calculate(History(40), 0.05);
        var year = PerformanceCalculator.Calculate(History(400), 0.05);

        Assert.NotNull(month.VolatilityAnnualized);
        Assert.Null(month.TwrAnnualized);
        Assert.Null(month.Sharpe);
        Assert.Null(month.Sortino);
        Assert.NotNull(year.Sharpe);
        Assert.NotNull(year.Sortino);
    }

    [Fact]
    public void Max_drawdown_is_measured_on_twr_index()
    {
        var d = new DateOnly(2025, 1, 1);
        DailyValue[] history =
        [
            new(d, 1000, 1000, 0),
            new(d.AddDays(1), 1200, 0, 0),
            new(d.AddDays(2), 900, 0, 0),
            new(d.AddDays(3), 1300, 0, 0),
        ];
        var m = PerformanceCalculator.Calculate(history);
        Assert.InRange(m.MaxDrawdown, -0.2501, -0.2499);
        Assert.Equal(d.AddDays(1), m.MaxDrawdownPeak);
        Assert.Equal(d.AddDays(2), m.MaxDrawdownTrough);
    }

    [Fact]
    public void Large_deposit_and_purchase_on_an_almost_empty_portfolio_does_not_blow_up_the_daily_return()
    {
        // Na rachunku 0,37 zł; dnia 2 wpłata 10 000 zł i zakup z prowizją 39 zł, na zamknięciu akcje warte 9 931 zł.
        IReadOnlyList<DailyValue> history =
        [
            new(new DateOnly(2025, 3, 3), 0.37m, 0.37m, 0.37m),
            new(new DateOnly(2025, 3, 4), 9_931.37m, 10_000m, 0.37m),
            new(new DateOnly(2025, 3, 5), 10_030.68m, 0, 0.37m),
        ];

        var m = PerformanceCalculator.Calculate(history, 0.05);

        Assert.Equal(9_931.37 / 10_000.37 - 1, m.Series[1].TwrIndex - 1, 9); // -0,69% na kapitale z wpłatą, nie -18 000%
        Assert.True(m.Series.All(p => p.TwrIndex > 0));
        Assert.True(m.MaxDrawdown > -0.01);
    }

}
