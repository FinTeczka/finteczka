using FinTeczka.Web.Components.Ui;

namespace FinTeczka.Web.Tests;

/// <summary>Miejsca podpisów wyróżnionych punktów wykresu: strona, po której jest miejsce, i rozsuwanie podpisów końców kilku linii.</summary>
public class ChartMarksTests
{
    private static readonly DateTime Day = new(2026, 6, 30);

    private static ChartMark Mark(string text) => new(Day, 0, text, "#000");

    [Fact]
    public void Label_goes_to_the_left_at_the_right_edge_and_below_at_the_top()
    {
        var middle = ChartMarks.Place([(Mark("100 zł"), 200, 150)], right: 600, top: 10, bottom: 300)[0];
        Assert.True(middle.LabelX > 200);                              // jest miejsce po prawej
        Assert.True(middle.LabelY + 20 <= 150);                        // podpis nad punktem

        var edge = ChartMarks.Place([(Mark("100 zł"), 598, 14)], right: 600, top: 10, bottom: 300)[0];
        Assert.True(edge.LabelX + edge.Width < 598);                   // przy prawym brzegu - po lewej
        Assert.True(edge.LabelY >= 14);                                // przy górnej krawędzi - pod punktem
    }

    [Fact]
    public void Labels_of_lines_ending_close_together_do_not_overlap()
    {
        var placed = ChartMarks.Place(
            [(Mark("Portfel +115,4%"), 598, 100), (Mark("WIG20 +112,0%"), 598, 104), (Mark("S&P 500 +109,9%"), 598, 109)], right: 600, top: 10, bottom: 300);

        var ordered = placed.OrderBy(p => p.LabelY).ToList();
        Assert.Equal(["Portfel +115,4%", "WIG20 +112,0%", "S&P 500 +109,9%"], ordered.Select(p => p.Item.Text));   // kolejność jak punktów, od góry
        Assert.All(ordered.Zip(ordered.Skip(1)), pair => Assert.True(pair.Second.LabelY >= pair.First.LabelY + 20));
    }

    [Fact]
    public void Stack_that_would_leave_the_plot_moves_up()
    {
        var placed = ChartMarks.Place([(Mark("A +1,0%"), 598, 292), (Mark("B +0,9%"), 598, 295), (Mark("C +0,8%"), 598, 298)], right: 600, top: 10, bottom: 300);

        Assert.True(placed.Max(p => p.LabelY + 20) <= 300.0001);
        Assert.True(placed.Min(p => p.LabelY) >= 10);
    }
}
