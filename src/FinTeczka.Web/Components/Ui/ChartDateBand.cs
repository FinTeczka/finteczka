using Microsoft.AspNetCore.Components;
using Radzen.Blazor;

namespace FinTeczka.Web.Components.Ui;

/// <summary>
/// Pionowe pasmo na osi dat wykresu Radzen (zamiennik <c>ChartStripline</c> z SfChart), np. okres prognozy: tło na całą wysokość obszaru
/// wykresu i opis przy dolnej krawędzi. Wstawia się do dowolnej serii z osią dat (nakładka serii - <see cref="IChartSeriesOverlay"/>);
/// Radzen ma tylko pasma na osi wartości (<c>RadzenSeriesReferenceBand</c>).
/// </summary>
public sealed class ChartDateBand : RadzenChartComponentBase, IChartSeriesOverlay, IDisposable
{
    private IChartSeries? series;

    /// <summary>Seria, do której należy pasmo (przekazywana przez serię Radzen).</summary>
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

    [Parameter] public DateTime From { get; set; }
    [Parameter] public DateTime To { get; set; }
    /// <summary>Kolor tła pasma (zwykle półprzezroczysty, <c>ChartColors.Fade</c>).</summary>
    [Parameter] public string Fill { get; set; } = "transparent";
    /// <summary>Opis przy dolnej krawędzi pasma, od lewej (jak tekst stripline w SfChart).</summary>
    [Parameter] public string? Text { get; set; }
    [Parameter] public string? TextColor { get; set; }
    [Parameter] public bool Visible { get; set; } = true;

    protected override bool ShouldRefreshChart(ParameterView parameters) =>
        DidParameterChange(parameters, nameof(From), From) || DidParameterChange(parameters, nameof(To), To)
        || DidParameterChange(parameters, nameof(Fill), Fill) || DidParameterChange(parameters, nameof(Text), Text)
        || DidParameterChange(parameters, nameof(TextColor), TextColor) || DidParameterChange(parameters, nameof(Visible), Visible);

    public RenderFragment Render(ScaleBase categoryScale, ScaleBase valueScale) => builder =>
    {
        if (!Visible || ChartDates.Range(categoryScale) is not var (first, last))
        {
            return;
        }

        var left = ChartDates.X(categoryScale, From < first ? first : From);
        var right = ChartDates.X(categoryScale, To > last ? last : To);
        var (top, bottom) = ChartDates.Plot(valueScale);
        if (right <= left)
        {
            return;
        }

        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        builder.OpenElement(0, "g");
        builder.AddAttribute(1, "class", "fm-date-band");
        builder.OpenElement(2, "rect");
        builder.AddAttribute(3, "x", left.ToString(invariant));
        builder.AddAttribute(4, "y", top.ToString(invariant));
        builder.AddAttribute(5, "width", (right - left).ToString(invariant));
        builder.AddAttribute(6, "height", (bottom - top).ToString(invariant));
        builder.AddAttribute(7, "fill", Fill);
        builder.CloseElement();
        if (!string.IsNullOrEmpty(Text))
        {
            builder.OpenElement(8, "text");
            builder.AddAttribute(9, "x", (left + 11.5).ToString(invariant));
            builder.AddAttribute(10, "y", (bottom - 5).ToString(invariant));
            builder.AddAttribute(11, "fill", TextColor ?? "currentColor");
            builder.AddAttribute(12, "class", "fm-date-band-text");
            builder.AddContent(13, Text);
            builder.CloseElement();
        }

        builder.CloseElement();
    };

    public bool Contains(double mouseX, double mouseY, int tolerance) => false;

    public RenderFragment RenderTooltip(double mouseX, double mouseY) => _ => { };

    public Point GetTooltipPosition(double mouseX, double mouseY) => new() { X = mouseX, Y = mouseY };

    public void Dispose() => series?.Overlays.Remove(this);
}

/// <summary>Przeliczanie dat na położenie w skali dat wykresu Radzen - wspólne dla nakładek osi dat (<see cref="ChartDateBand"/>, <see cref="ChartFlags"/>).</summary>
internal static class ChartDates
{
    /// <summary>Pierwsza i ostatnia data osi (null - oś nie jest osią dat).</summary>
    public static (DateTime First, DateTime Last)? Range(ScaleBase scale) =>
        scale.Value(scale.Input.Start) is DateTime first && scale.Value(scale.Input.End) is DateTime last && last > first ? (first, last) : null;

    /// <summary>Położenie daty na osi X w pikselach - skala dat Radzen trzyma daty jako liczby, przeliczenie przez krańce zakresu,
    /// bez zależności od jej wewnętrznej jednostki.</summary>
    public static double X(ScaleBase scale, DateTime date)
    {
        var (first, last) = Range(scale)!.Value;
        var input = scale.Input;
        return scale.Scale(input.Start + (date - first).Ticks / (double)(last - first).Ticks * (input.End - input.Start), true);
    }

    /// <summary>Góra i dół obszaru wykresu z krańców dziedziny przeliczonych tak jak punkty serii (zakres Output skali wartości bywa
    /// przesunięty o margines legendy).</summary>
    public static (double Top, double Bottom) Plot(ScaleBase valueScale)
    {
        var low = valueScale.Scale(valueScale.Input.Start, true);
        var high = valueScale.Scale(valueScale.Input.End, true);
        return (Math.Min(low, high), Math.Max(low, high));
    }
}
