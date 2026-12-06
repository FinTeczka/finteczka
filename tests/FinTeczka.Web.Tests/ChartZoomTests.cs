using FinTeczka.Web.Components.Ui;

namespace FinTeczka.Web.Tests;

/// <summary>Okno wykresu czasowego przy kółku i przeciąganiu (ChartZoomArea): punkt pod kursorem stoi w miejscu, okno nie wychodzi poza dane.</summary>
public sealed class ChartZoomTests
{
    [Fact]
    public void Zooming_keeps_the_point_under_the_cursor_and_stops_at_the_limits()
    {
        var zoomed = ChartZoom.Full.ZoomAt(0.75, 2, minSpan: 0.01);
        Assert.Equal(new ChartZoom(0.375, 0.875), zoomed); // dzień pod kursorem (0,75 całości) zostaje na 0,75 szerokości wykresu
        Assert.True(zoomed.IsZoomed);

        // Oddalenie przy krawędzi - okno dosuwa się do danych, a nie wychodzi poza nie; dalej niż cały zakres się nie da.
        Assert.Equal(new ChartZoom(0.6, 1), Round(new ChartZoom(0.8, 1).ZoomAt(0, 0.5, 0.01)));
        Assert.Equal(ChartZoom.Full, zoomed.ZoomAt(0.5, 0.1, 0.01));
        Assert.False(ChartZoom.Full.ZoomAt(0.5, 0.5, 0.01).IsZoomed);

        // Najwęższe okno (np. 10 dni notowań).
        Assert.Equal(0.05, ChartZoom.Full.ZoomAt(0.5, 1000, minSpan: 0.05).Span, 9);
        Assert.Equal(zoomed, zoomed.ZoomAt(0.5, double.NaN, 0.01));
    }

    [Fact]
    public void Panning_moves_the_window_by_its_width_within_the_data()
    {
        var window = new ChartZoom(0.4, 0.6);

        Assert.Equal(new ChartZoom(0.5, 0.7), Round(window.Pan(0.5)));
        Assert.Equal(new ChartZoom(0.8, 1), Round(window.Pan(5)));
        Assert.Equal(new ChartZoom(0, 0.2), Round(window.Pan(-5)));
        Assert.Equal(ChartZoom.Full, ChartZoom.Full.Pan(0.3));
    }

    private static ChartZoom Round(ChartZoom z) => new(Math.Round(z.Start, 9), Math.Round(z.End, 9));

    [Fact]
    public void Index_window_covers_whole_candles_and_never_fewer_than_two()
    {
        Assert.Equal((0, 77), ChartZoom.Full.IndexWindow(78));                      // cały dzień: 78 świec co 5 minut
        Assert.Equal((0, 1), ChartZoom.Full.IndexWindow(2));
        Assert.Equal((0, 0), ChartZoom.Full.IndexWindow(1));

        // środek dnia: okno 25%-50% z 78 świec obejmuje świece, na które zachodzi (zaokrąglenie na zewnątrz)
        Assert.Equal((19, 39), new ChartZoom(0.25, 0.5).IndexWindow(78));
        Assert.Equal((65, 77), new ChartZoom(0.85, 1).IndexWindow(78));             // koniec sesji zostaje przy ostatniej świecy
        Assert.Equal((0, 12), new ChartZoom(0, 12.0 / 77).IndexWindow(78));         // najwęższe przybliżenie: godzina (12 odstępów)

        // okno węższe niż odstęp świec nadal daje dwa punkty
        Assert.Equal((38, 39), new ChartZoom(0.5, 0.5001).IndexWindow(78));
        Assert.Equal((76, 77), new ChartZoom(0.9999, 1).IndexWindow(78));
    }
}
