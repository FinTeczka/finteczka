namespace FinTeczka.Web.Services;

/// <summary>
/// Kolory serii na wykresach (standard wizualny „Blueprint Clear”): w motywie jasnym zgaszone barwy z kobaltowym akcentem,
/// w ciemnych - barwy zdesaturowane (z domieszką zieleni i błękitu), które na ciemnym tle nie rozmywają się (aberracja chromatyczna)
/// i mają kontrast ≥ 7:1.
/// </summary>
public sealed record ChartColors(string Pos, string Neg, string Accent, string Muted, string Stripline, IReadOnlyList<string> Series)
{
    /// <summary>
    /// Krycie dużych wypełnień (słupki, obszary, wycinki, paski udziałów). W motywie ciemnym pastele mają być czytelne jako linie i tekst,
    /// ale duże jasne płaszczyzny rażą - wypełnienie przygaszone i wtopione w tło karty (tekst etykiet stoi obok, nie na nim).
    /// </summary>
    public double Fill { get; init; } = 1;

    /// <summary>Kolor etykiet danych na wykresach - stoją nad słupkiem, na tle karty, więc mają kolor tekstu motywu.</summary>
    public string Text { get; init; } = "#1C1E21";

    /// <summary>Tło karty motywu (zmienna --surface w app.css) - do barw wtopionych w tło bez przezroczystości (<see cref="Solid"/>).</summary>
    public string Surface { get; init; } = "#F0EFEA";

    public static ChartColors Standard { get; } = new("#1F7A52", "#B03030", "#2B549A", "#73787E", "#2B549A",
        ["#2B549A", "#1F7A52", "#B4690E", "#B03030", "#6D4FA8", "#0E7490", "#A33F73", "#8A5A0B", "#0F766E", "#5E7FB8", "#4A4F55"])
    {
        Fill = 0.85,
        Text = "#1C1E21",
        Surface = "#F0EFEA",
    };

    public static ChartColors Dark { get; } = new("#6EE7B7", "#FF9E9B", "#93C5FD", "#9A9A9A", "#93C5FD",
        ["#93C5FD", "#6EE7B7", "#FCD34D", "#FF9E9B", "#C4B5FD", "#7DD3FC", "#F0ABFC", "#FDBA74", "#5EEAD4", "#BEF264", "#B0B0B0"])
    {
        Fill = 0.6,
        Text = "#E6E6E6",
        Surface = "#1E1E1E",
    };

    /// <summary>Kolor z przezroczystością (wypełnienia, tła komórek) - „#RRGGBB” na „rgba(r,g,b,a)”.</summary>
    public static string Fade(string hex, double alpha) =>
        $"rgba({Convert.ToInt32(hex[1..3], 16)},{Convert.ToInt32(hex[3..5], 16)},{Convert.ToInt32(hex[5..7], 16)}," +
        $"{alpha.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)})";

    /// <summary>
    /// Kolor wtopiony w tło karty jak <see cref="Fade"/>, ale kryjący („#RRGGBB”) - dla pól rysowanych jedno na drugim, gdzie przezroczyste
    /// wypełnienia mieszałyby się z warstwami pod spodem.
    /// </summary>
    public string Solid(string hex, double alpha)
    {
        static int Mix(string color, string background, int at, double alpha) =>
            (int)Math.Round(Convert.ToInt32(color.Substring(at, 2), 16) * alpha + Convert.ToInt32(background.Substring(at, 2), 16) * (1 - alpha));

        return $"#{Mix(hex, Surface, 1, alpha):X2}{Mix(hex, Surface, 3, alpha):X2}{Mix(hex, Surface, 5, alpha):X2}";
    }

    /// <summary>Kolor serii o danym numerze (paleta zapętla się; sąsiednie barwy różnią się odcieniem, nie tylko jasnością).</summary>
    public string At(int index) => Series[index % Series.Count];

    /// <summary>Kolory serii jako zmienne motywu Radzen (--rz-series-1…24, cyklicznie) - domyślne barwy wykresów kołowych i serii bez koloru.</summary>
    public string CssVariables => string.Concat(Enumerable.Range(0, 24).Select(i => $"--rz-series-{i + 1}:{At(i)};"));
}
