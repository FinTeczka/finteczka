using Microsoft.AspNetCore.Components;
using Radzen.Blazor;

namespace FinTeczka.Web.Components.Ui;

/// <summary>Znacznik na wykresie z osią dat: dzień, cena (punkt na serii), litera, kolor i opis w podpowiedzi.</summary>
public sealed record ChartFlag(DateTime Date, double Value, string Text, string Color, string Description);

/// <summary>
/// Chorągiewki operacji na wykresie notowań (zamiennik <c>StockChartStockEvents</c> z SfStockChart, typ Flag): nad punktem serii w dniu operacji
/// kreska i prostokąt z literą (K - kupno, S - sprzedaż, D - dywidenda), opis w podpowiedzi przeglądarki. Wstawia się do serii z osią dat
/// (nakładka serii - <see cref="IChartSeriesOverlay"/>); znaczniki spoza widocznego zakresu są pomijane.
/// </summary>
public sealed class ChartFlags : RadzenChartComponentBase, IChartSeriesOverlay, IDisposable
{
    private IChartSeries? series;

    /// <summary>Seria, do której należą znaczniki (przekazywana przez serię Radzen).</summary>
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

    [Parameter] public IReadOnlyList<ChartFlag> Items { get; set; } = [];
    /// <summary>Kolor litery na chorągiewce.</summary>
    [Parameter] public string TextColor { get; set; } = "#fff";
    [Parameter] public bool Visible { get; set; } = true;

    // Lista znaczników powstaje od nowa przy każdym renderze wykresu (zawartość serii liczy się ponownie) - porównanie treści, nie referencji;
    // odświeżenie wykresu przy każdej nowej liście dawało pętlę renderowania (procesor 190%).
    protected override bool ShouldRefreshChart(ParameterView parameters) =>
        (parameters.TryGetValue<IReadOnlyList<ChartFlag>>(nameof(Items), out var items) && !(items ?? []).SequenceEqual(Items))
        || DidParameterChange(parameters, nameof(TextColor), TextColor) || DidParameterChange(parameters, nameof(Visible), Visible);

    public RenderFragment Render(ScaleBase categoryScale, ScaleBase valueScale) => builder =>
    {
        if (!Visible || Items.Count == 0 || ChartDates.Range(categoryScale) is not var (first, last))
        {
            return;
        }

        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        var (top, _) = ChartDates.Plot(valueScale);
        builder.OpenElement(1, "g");
        builder.AddAttribute(2, "class", "fm-chart-flags");
        foreach (var item in Items.Where(i => i.Date >= first && i.Date <= last))
        {
            var x = ChartDates.X(categoryScale, item.Date);
            var y = valueScale.Scale(item.Value, true);
            // Jak znacznik Flag w SfStockChart: kwadrat 20 px na kresce, górą 29 px nad punktem (niżej, gdy brakuje miejsca nad nim).
            var flagTop = Math.Max(top, y - 29);
            builder.OpenElement(3, "g");
            builder.AddAttribute(4, "class", "fm-chart-flag");
            builder.OpenElement(5, "title");
            builder.AddContent(6, item.Description);
            builder.CloseElement();
            builder.OpenElement(7, "line");
            builder.AddAttribute(8, "x1", x.ToString(invariant));
            builder.AddAttribute(9, "x2", x.ToString(invariant));
            builder.AddAttribute(10, "y1", y.ToString(invariant));
            builder.AddAttribute(11, "y2", (flagTop + 20).ToString(invariant));
            builder.AddAttribute(12, "stroke", item.Color);
            builder.CloseElement();
            builder.OpenElement(13, "rect");
            builder.AddAttribute(14, "x", x.ToString(invariant));
            builder.AddAttribute(15, "y", flagTop.ToString(invariant));
            builder.AddAttribute(16, "width", "20");
            builder.AddAttribute(17, "height", "20");
            builder.AddAttribute(18, "rx", "2");
            builder.AddAttribute(19, "fill", item.Color);
            builder.CloseElement();
            builder.OpenElement(20, "text");
            builder.AddAttribute(21, "x", (x + 10).ToString(invariant));
            builder.AddAttribute(22, "y", (flagTop + 14.5).ToString(invariant));
            builder.AddAttribute(23, "fill", TextColor);
            builder.AddContent(24, item.Text);
            builder.CloseElement();
            builder.CloseElement();
        }

        builder.CloseElement();
    };

    public bool Contains(double mouseX, double mouseY, int tolerance) => false;

    public RenderFragment RenderTooltip(double mouseX, double mouseY) => _ => { };

    public Point GetTooltipPosition(double mouseX, double mouseY) => new() { X = mouseX, Y = mouseY };

    public void Dispose() => series?.Overlays.Remove(this);
}
