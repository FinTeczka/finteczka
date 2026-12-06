using FinTeczka.Application.Abstractions;

namespace FinTeczka.Web.Services;

/// <summary>Opis nad wykresem „1D” albo „1T” na stronie waloru.</summary>
public static class IntradaySummary
{
    /// <summary>
    /// „Sesja 6 listopada, 21:55” albo „2 listopada – 6 listopada, 21:30”: dzień sesji (w „1T” - pierwszej sesji) w strefie giełdy
    /// (<paramref name="firstSessionDate"/>; null - polski dzień pierwszego notowania) i polski czas ostatniego notowania. Po sesji w USA
    /// (do 20:00 ET, czyli ok. 2:00 w Polsce) ostatnie świece mają już następną polską datę - wtedy czas ostatniego notowania z pełną datą
    /// osobno, a dzień sesji zostaje dniem sesji. <paramref name="first"/> i <paramref name="last"/> - pierwsze i ostatnie notowanie w czasie polskim.
    /// </summary>
    public static string Text(IntradayRange range, DateOnly? firstSessionDate, DateTime first, DateTime last)
    {
        var session = firstSessionDate ?? DateOnly.FromDateTime(first);
        var day = session.ToString("d MMMM", Fmt.Pl);
        var lastQuote = last.ToString("d MMMM, HH:mm", Fmt.Pl);
        return range == IntradayRange.Week ? $"{day} – {lastQuote}"
            : DateOnly.FromDateTime(last) == session ? $"Sesja {day}, {last.ToString("HH:mm", Fmt.Pl)}"
            : $"Sesja {day} · ostatnie notowanie {lastQuote}";
    }
}
