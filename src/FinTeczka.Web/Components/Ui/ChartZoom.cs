namespace FinTeczka.Web.Components.Ui;

/// <summary>
/// Widoczny wycinek osi czasu wykresu jako ułamki całego zakresu danych (0 - początek, 1 - koniec), jak okno nawigatora pod wykresem waloru.
/// Przybliżanie kółkiem i dwoma palcami, przesuwanie przeciągnięciem (<see cref="ChartZoomArea"/>).
/// </summary>
public readonly record struct ChartZoom(double Start, double End)
{
    public static ChartZoom Full => new(0, 1);

    public double Span => End - Start;

    /// <summary>Okno węższe niż cały zakres.</summary>
    public bool IsZoomed => Span < 1 - 1e-9;

    /// <summary>
    /// Przybliżenie (<paramref name="factor"/> &gt; 1) albo oddalenie wokół punktu <paramref name="at"/> (ułamek szerokości widocznego okna, np. pod
    /// kursorem) - ten punkt zostaje w tym samym miejscu ekranu; okno nie węższe niż <paramref name="minSpan"/> i nie wychodzi poza dane.
    /// </summary>
    public ChartZoom ZoomAt(double at, double factor, double minSpan)
    {
        if (factor <= 0 || double.IsNaN(factor) || double.IsNaN(at))
        {
            return this;
        }

        at = Math.Clamp(at, 0, 1);
        var anchor = Start + at * Span;
        var span = Math.Clamp(Span / factor, Math.Min(Math.Max(minSpan, 1e-6), 1), 1);
        return Fit(anchor - at * span, span);
    }

    /// <summary>Przesunięcie okna o <paramref name="delta"/> jego szerokości (dodatnie - w stronę późniejszych dat), bez wychodzenia poza dane.</summary>
    public ChartZoom Pan(double delta) => double.IsNaN(delta) ? this : Fit(Start + delta * Span, Span);

    /// <summary>
    /// Okno jako pozycje na liście <paramref name="count"/> kolejnych punktów - dla wykresów z osią kategorii, gdzie punkty stoją obok siebie
    /// niezależnie od czasu (tydzień notowań bez nocy i weekendów). Pierwsza i ostatnia widoczna pozycja; zawsze co najmniej dwa punkty.
    /// </summary>
    public (int From, int To) IndexWindow(int count)
    {
        var last = Math.Max(0, count - 1);
        if (count < 3 || !IsZoomed)
        {
            return (0, last);
        }

        var from = Math.Clamp((int)Math.Floor(Start * last + 1e-9), 0, last - 1);
        var to = Math.Clamp((int)Math.Ceiling(End * last - 1e-9), from + 1, last);
        return (from, to);
    }

    private static ChartZoom Fit(double start, double span)
    {
        start = Math.Clamp(start, 0, 1 - span);
        return new ChartZoom(start, start + span);
    }
}
