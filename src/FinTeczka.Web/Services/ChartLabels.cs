using System.Globalization;

namespace FinTeczka.Web.Services;

/// <summary>
/// Etykiety osi wykresów Radzen (<c>Formatter</c> osi i etykiet danych) w polskim formacie. Skala dat Radzen formatuje bez kultury aplikacji
/// („Dec 25” zamiast „gru 25”), a kwoty i procenty mają mieć format jak w tabelach (spacja tysięcy, przecinek).
/// </summary>
public static class ChartLabels
{
    /// <summary>Odległość podziałek osi wartości - gęstość jak w SfChart (Radzen domyślnie 100 px, czyli 3 linie siatki zamiast 6).</summary>
    public const int ValueTickDistance = 80;

    /// <summary>Odległość etykiet osi dat - gęstość jak w SfChart (Radzen domyślnie 100 px: przy kilkunastu latach etykieta co 5 lat zamiast co 2).</summary>
    public const int DateTickDistance = 70;

    /// <summary>Data według wzorca (np. „MMM yy” → „lis 26”).</summary>
    public static Func<object, string> Date(string format) => value => value switch
    {
        DateTime date => date.ToString(format, Fmt.Pl),
        DateOnly date => date.ToString(format, Fmt.Pl),
        _ => Convert.ToString(value, Fmt.Pl) ?? string.Empty,
    };

    /// <summary>Kwota bez miejsc po przecinku („1 000 000”).</summary>
    public static string Amount(object value) => Fmt.Num(ToDecimal(value), 0);

    /// <summary>Kwota z dwoma miejscami („102,00”).</summary>
    public static string Amount2(object value) => Fmt.Num(ToDecimal(value), 2);

    /// <summary>Procent bez zbędnych zer („2,5%”, „20%”).</summary>
    public static string Percent(object value) => $"{ToDecimal(value).ToString("0.##", Fmt.Pl)}%";

    /// <summary>Procent z dwoma miejscami („78,26%”) - etykiety danych.</summary>
    public static string Percent2(object value) => $"{Fmt.Num(ToDecimal(value), 2)}%";

    /// <summary>Kwota w dymku („694 515 zł”).</summary>
    public static string Money(double value) => $"{value.ToString("N0", Fmt.Pl)} zł";

    /// <summary>Kwota w dymku („694 515 zł”).</summary>
    public static string Money(decimal value) => $"{value.ToString("N0", Fmt.Pl)} zł";

    /// <summary>Procent w dymku z dwoma miejscami („12,34%”, brak - „—”).</summary>
    public static string PercentText(double? value) => value is { } v ? $"{v.ToString("N2", Fmt.Pl)}%" : "—";

    /// <summary>
    /// Zakres i krok osi wartości dopasowane do danych jak w SfChart (np. kurs 73-126 zł na 280 px → 70-130 co 10): około 3 etykiety na 100 px
    /// osi, krok 1, 2, 5 albo 10 × 10ⁿ - najmniejszy, przy którym odstępów nie jest więcej, a granice zaokrąglone na zewnątrz do kroku.
    /// Radzen wypełnia wykres powierzchniowy od zera, więc bez dolnej granicy oś zaczynałaby się od 0, a wykres byłby spłaszczony. Krok podaje się
    /// osi razem z granicami: Radzen przy obu granicach bez kroku liczy go z rozmiaru osi, którego przy pierwszym pomiarze osi nazwanej jeszcze
    /// nie ma („Step must be non-zero”).
    /// </summary>
    /// <param name="axisPixels">Długość osi w pikselach (wysokość obszaru wykresu).</param>
    public static (double Min, double Max, double Step) NiceRange(double min, double max, double axisPixels)
    {
        var range = max - min;
        if (range <= 0)
        {
            var pad = Math.Max(Math.Abs(max) * 0.01, 0.01);
            return (min - pad, max + pad, pad);
        }

        var intervals = Math.Max(1, axisPixels / 100 * 3);
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(range / intervals)));
        var step = 10 * magnitude;
        foreach (var factor in (double[])[5, 2, 1])
        {
            if (range / (factor * magnitude) > intervals)
            {
                break;
            }

            step = factor * magnitude;
        }

        return (Math.Floor(min / step) * step, Math.Ceiling(max / step) * step, step);
    }

    private static decimal ToDecimal(object value) => Convert.ToDecimal(value, CultureInfo.InvariantCulture);
}
