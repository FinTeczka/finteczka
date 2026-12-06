using System.Globalization;
using Microsoft.AspNetCore.Components;
using Radzen.Blazor;

namespace FinTeczka.Web.Components.Ui;

/// <summary>Punkt wyróżniony na wykresie z osią dat: kropka na serii z podpisem (ostatnia wartość, szczyt, koniec linii z nazwą serii).</summary>
/// <param name="Pulse">Kropka z rozchodzącą się poświatą - dla punktu „teraz”.</param>
/// <param name="Guide">Pozioma przerywana linia na wysokości punktu przez cały wykres - poziom ostatniego kursu.</param>
public sealed record ChartMark(DateTime Date, double Value, string Text, string Color, bool Pulse = false, bool Guide = false);

/// <summary>
/// Wyróżnione punkty serii z osią dat: kropka w kolorze serii z jasną obwódką i podpis w ramce obok - po tej stronie, po której jest miejsce
/// (przy prawym brzegu po lewej, przy górnym pod punktem). Punkty mogą należeć do różnych serii tego samego wykresu (końce kilku linii
/// z nazwami zamiast legendy): podpisy, które by na siebie zachodziły, rozsuwają się w pionie. Wstawia się do serii jak
/// <see cref="ChartFlags"/>; punkty spoza widocznego zakresu są pomijane. Podpis krojem liczb o stałej szerokości znaku - szerokość ramki
/// liczy się z długości tekstu, bez pomiaru w przeglądarce.
/// </summary>
public sealed class ChartMarks : RadzenChartComponentBase, IChartSeriesOverlay, IDisposable
{
    private const double CharWidth = 6.65, LabelHeight = 20, Gap = 11, Spacing = 3;
    private IChartSeries? series;

    /// <summary>Seria, do której należą punkty (przekazywana przez serię Radzen).</summary>
    [CascadingParameter]
    public IChartSeries? Series
    {
        get => series;
        set
        {
            if (ReferenceEquals(series, value))
            {
                return;
            }

            series?.Overlays.Remove(this);
            series = value;
            series?.Overlays.Add(this);
        }
    }

    [Parameter] public IReadOnlyList<ChartMark> Items { get; set; } = [];
    [Parameter] public bool Visible { get; set; } = true;

    // Porównanie treści, nie referencji - lista bywa budowana przy każdym renderze wykresu (jak w ChartFlags).
    protected override bool ShouldRefreshChart(ParameterView parameters) =>
        (parameters.TryGetValue<IReadOnlyList<ChartMark>>(nameof(Items), out var items) && !(items ?? []).SequenceEqual(Items))
        || DidParameterChange(parameters, nameof(Visible), Visible);

    public RenderFragment Render(ScaleBase categoryScale, ScaleBase valueScale) => builder =>
    {
        if (!Visible || Items.Count == 0 || ChartDates.Range(categoryScale) is not var (first, last))
        {
            return;
        }

        var (top, bottom) = ChartDates.Plot(valueScale);
        var placed = Place(Items.Where(i => i.Date >= first && i.Date <= last)
            .Select(i => (i, ChartDates.X(categoryScale, i.Date), valueScale.Scale(i.Value, true))).ToList(), ChartDates.X(categoryScale, last), top, bottom);

        var c = CultureInfo.InvariantCulture;
        var left = ChartDates.X(categoryScale, first);
        var right = ChartDates.X(categoryScale, last);
        builder.OpenElement(1, "g");
        builder.AddAttribute(2, "class", "fm-chart-marks");
        foreach (var mark in placed.Where(m => m.Item.Guide))
        {
            builder.OpenElement(3, "line");
            builder.AddAttribute(4, "class", "guide");
            builder.AddAttribute(5, "x1", left.ToString(c));
            builder.AddAttribute(6, "x2", right.ToString(c));
            builder.AddAttribute(7, "y1", mark.Y.ToString(c));
            builder.AddAttribute(8, "y2", mark.Y.ToString(c));
            builder.AddAttribute(9, "stroke", mark.Item.Color);
            builder.CloseElement();
        }

        foreach (var mark in placed)
        {
            builder.OpenElement(10, "g");
            builder.AddAttribute(11, "class", mark.Item.Pulse ? "fm-chart-mark pulse" : "fm-chart-mark");
            builder.OpenElement(12, "circle");
            builder.AddAttribute(13, "class", "halo");
            builder.AddAttribute(14, "cx", mark.X.ToString(c));
            builder.AddAttribute(15, "cy", mark.Y.ToString(c));
            builder.AddAttribute(16, "r", "9");
            builder.AddAttribute(17, "fill", mark.Item.Color);
            builder.CloseElement();
            builder.OpenElement(18, "circle");
            builder.AddAttribute(19, "class", "dot");
            builder.AddAttribute(20, "cx", mark.X.ToString(c));
            builder.AddAttribute(21, "cy", mark.Y.ToString(c));
            builder.AddAttribute(22, "r", "4.5");
            builder.AddAttribute(23, "fill", mark.Item.Color);
            builder.CloseElement();
            builder.OpenElement(24, "rect");
            builder.AddAttribute(25, "class", "label");
            builder.AddAttribute(26, "x", mark.LabelX.ToString(c));
            builder.AddAttribute(27, "y", mark.LabelY.ToString(c));
            builder.AddAttribute(28, "width", mark.Width.ToString(c));
            builder.AddAttribute(29, "height", LabelHeight.ToString(c));
            builder.AddAttribute(30, "rx", "2");
            builder.AddAttribute(31, "stroke", mark.Item.Color);
            builder.CloseElement();
            builder.OpenElement(32, "text");
            builder.AddAttribute(33, "x", (mark.LabelX + 7).ToString(c));
            builder.AddAttribute(34, "y", (mark.LabelY + 14).ToString(c));
            builder.AddContent(35, mark.Item.Text);
            builder.CloseElement();
            builder.CloseElement();
        }

        builder.CloseElement();
    };

    /// <summary>Punkt z położeniem na wykresie i miejscem podpisu.</summary>
    public sealed record Placed(ChartMark Item, double X, double Y, double LabelX, double LabelY, double Width);

    /// <summary>
    /// Miejsca podpisów: obok punktu (po lewej, gdy po prawej brakuje miejsca), nad nim (pod nim przy górnej krawędzi). Podpisy zachodzące
    /// na siebie rozsuwają się w dół w kolejności punktów od góry; gdy stos wychodzi poza dół wykresu, cały przesuwa się w górę.
    /// </summary>
    /// <param name="points">Punkty z położeniem w pikselach (X, Y).</param>
    /// <param name="right">Prawa krawędź obszaru wykresu.</param>
    public static List<Placed> Place(IReadOnlyList<(ChartMark Item, double X, double Y)> points, double right, double top, double bottom)
    {
        var placed = new List<Placed>();
        foreach (var (item, x, y) in points.OrderBy(p => p.Y))
        {
            var width = item.Text.Length * CharWidth + 14;
            var labelX = x + Gap + width > right ? x - Gap - width : x + Gap;
            var labelY = Math.Clamp(y - LabelHeight - 6 < top ? y + 8 : y - LabelHeight - 6, top, Math.Max(top, bottom - LabelHeight));
            foreach (var other in placed)
            {
                var overlapsX = labelX < other.LabelX + other.Width && other.LabelX < labelX + width;
                if (overlapsX && labelY < other.LabelY + LabelHeight + Spacing)
                {
                    labelY = Math.Max(labelY, other.LabelY + LabelHeight + Spacing);
                }
            }

            placed.Add(new Placed(item, x, y, labelX, labelY, width));
        }

        var overflow = placed.Count == 0 ? 0 : placed.Max(p => p.LabelY + LabelHeight) - bottom;
        return overflow > 0 ? placed.Select(p => p with { LabelY = Math.Max(top, p.LabelY - overflow) }).ToList() : placed;
    }

    public bool Contains(double mouseX, double mouseY, int tolerance) => false;

    public RenderFragment RenderTooltip(double mouseX, double mouseY) => _ => { };

    public Point GetTooltipPosition(double mouseX, double mouseY) => new() { X = mouseX, Y = mouseY };

    public void Dispose() => series?.Overlays.Remove(this);
}
