using FinTeczka.Domain.Portfolio;
using FinTeczka.Web.Components.Shared;

namespace FinTeczka.Web.Tests;

/// <summary>Liczby wykresu wartości portfela na Pulpicie: punkty okresu, rozbicie zmiany na wpłaty i wynik, zakres osi, linia trendu.</summary>
public class PortfolioValueChartTests
{
    private static readonly DateOnly Today = new(2026, 6, 30);

    private static List<DailyValue> History() =>
    [
        new(new DateOnly(2025, 1, 2), 10_000m, 10_000m, 0m),        // wpłata sprzed okresu
        new(new DateOnly(2026, 6, 1), 12_000m, 0m, 0m),
        new(new DateOnly(2026, 6, 10), 19_500m, 5_000m, 0m),        // dopłata w okresie i szczyt
        new(new DateOnly(2026, 6, 30), 18_000m, 0m, 0m),
    ];

    [Fact]
    public void Period_points_carry_net_deposits_from_the_whole_history()
    {
        var points = PortfolioValueChart.BuildPoints(History(), "1M", Today);

        Assert.Equal(3, points.Count);
        Assert.Equal(10_000m, points[0].Invested);                  // wpłata sprzed okresu liczy się do wpłat netto
        Assert.Equal(15_000m, points[^1].Invested);
        Assert.Equal(3_000m, points[^1].Profit);
        Assert.Equal(4, PortfolioValueChart.BuildPoints(History(), "MAX", Today).Count);
        Assert.Empty(PortfolioValueChart.BuildPoints(null, "1R", Today));
    }

    [Fact]
    public void Change_of_value_splits_into_net_deposits_and_result()
    {
        var points = PortfolioValueChart.BuildPoints(History(), "1M", Today);

        var value = PortfolioValueChart.Summarize(points, profit: false);
        Assert.Equal(6_000m, value.Change);
        Assert.Equal(5_000m, value.Flows);
        Assert.Equal(1_000m, value.Gain);
        Assert.Equal(value.Change, value.Flows + value.Gain);
        Assert.Equal((19_500m, new DateOnly(2026, 6, 10)), (value.PeakValue, value.PeakDate));

        var result = PortfolioValueChart.Summarize(points, profit: true);
        Assert.Equal(3_000m, result.EndProfit);
        Assert.Equal(4_500m, result.PeakValue);                     // największy wynik: 19 500 - 15 000
    }

    [Fact]
    public void Value_axis_covers_the_data_instead_of_starting_at_zero()
    {
        var points = PortfolioValueChart.BuildPoints(History(), "1M", Today);

        var value = PortfolioValueChart.BuildRange(points, profit: false);
        Assert.True(value.Min > 0 && value.Min <= 10_000);          // wpłaty netto (10 000) mieszczą się na wykresie
        Assert.True(value.Max >= 19_500);
        Assert.True(value.Step > 0);

        var result = PortfolioValueChart.BuildRange(points, profit: true);
        Assert.True(result.Min <= 0 && result.Max >= 4_500);        // wynik zawsze z zerem
    }

    [Fact]
    public void Sparkline_spans_the_box_and_a_flat_series_runs_through_the_middle()
    {
        Assert.Null(Sparkline.Build([5m]));
        Assert.Equal("M0 29 L50 3 L100 16", Sparkline.Build([1m, 3m, 2m]));
        Assert.Equal("M0 16 L100 16", Sparkline.Build([7m, 7m]));
    }
}
