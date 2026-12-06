using FinTeczka.Web.Components.Ui;

namespace FinTeczka.Web.Tests;

/// <summary>Ograniczanie liczby punktów serii wykresu: szczyty i dołki zostają, krótka seria wraca bez zmian.</summary>
public class ChartPointsTests
{
    private sealed record P(int Day, double Value);

    [Fact]
    public void Short_series_is_returned_unchanged()
    {
        var rows = Enumerable.Range(0, 300).Select(i => new P(i, i)).ToList();

        Assert.Same(rows, ChartPoints.Reduce(rows, p => p.Value));
    }

    [Fact]
    public void Long_series_keeps_ends_order_and_extremes()
    {
        var rows = Enumerable.Range(0, 4000).Select(i => new P(i, Math.Sin(i / 90.0) * 100 + i * .01)).ToList();
        rows[1234] = new P(1234, 9_999);                           // pojedynczy szczyt
        rows[2777] = new P(2777, -9_999);                          // pojedynczy dołek

        var reduced = ChartPoints.Reduce(rows, p => p.Value);

        Assert.True(reduced.Count <= ChartPoints.Max);
        Assert.True(reduced.Count > ChartPoints.Max / 2);
        Assert.Equal(rows[0], reduced[0]);
        Assert.Equal(rows[^1], reduced[^1]);
        Assert.Contains(rows[1234], reduced);
        Assert.Contains(rows[2777], reduced);
        Assert.Equal(reduced.Select(p => p.Day).OrderBy(d => d), reduced.Select(p => p.Day));   // kolejność dat bez zmian
        Assert.Equal(reduced.Count, reduced.Select(p => p.Day).Distinct().Count());
    }

    [Fact]
    public void Step_series_reduced_by_its_own_value_keeps_the_day_of_each_step()
    {
        // Wpłaty netto (schodki) przy długiej historii: przerzedzone według wpłat zachowują pierwszy dzień po każdej zmianie, więc schodek
        // rysuje się w dniu wpłaty, a nie w dniu najbliższego szczytu wartości portfela.
        var steps = new[] { 700, 1500, 2600, 3333 };
        var rows = Enumerable.Range(0, 4000).Select(i => new P(i, 1000 * steps.Count(s => i >= s))).ToList();

        var reduced = ChartPoints.Reduce(rows, p => p.Value);

        Assert.All(steps, s => Assert.Contains(rows[s], reduced));
    }

    [Fact]
    public void Flat_series_takes_one_point_per_bucket()
    {
        var rows = Enumerable.Range(0, 1000).Select(i => new P(i, 5)).ToList();

        var reduced = ChartPoints.Reduce(rows, p => p.Value, max: 42);

        Assert.Equal(22, reduced.Count);                           // pierwszy, ostatni i po jednym z 20 odcinków
    }
}
