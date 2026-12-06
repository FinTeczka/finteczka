using FinTeczka.Application.Abstractions;
using FinTeczka.Web.Services;

namespace FinTeczka.Web.Tests;

/// <summary>
/// Opis nad wykresem „1D” i „1T”: dzień sesji w strefie giełdy, a nie polska data ostatniego notowania - po sesji w USA (do 20:00 ET, czyli
/// 2:00 w Polsce) świece po 18:00 ET mają już następną polską datę, więc w nocy, rano i w weekend opis pokazywał dzień po sesji.
/// </summary>
public sealed class IntradaySummaryTests
{
    [Fact]
    public void Us_session_ending_after_midnight_in_poland_keeps_its_day_and_shows_the_last_quote_with_its_full_date()
    {
        // Piątek 6.11.2026 (czas zimowy: ET = UTC-5, Polska = UTC+1): przed sesją od 4:00 ET, czyli 10:00 w Polsce, ostatnia świeca po sesji
        // 19:55 ET - w Polsce już sobota 7.11, 1:55. Wcześniej: „Sesja 7 listopada, 01:55”.
        var first = new DateTime(2026, 11, 6, 10, 0, 0);
        var last = new DateTime(2026, 11, 7, 1, 55, 0);

        Assert.Equal("Sesja 6 listopada · ostatnie notowanie 7 listopada, 01:55",
            IntradaySummary.Text(IntradayRange.Day, new DateOnly(2026, 11, 6), first, last));
        // Bez dnia giełdy od dostawcy - polski dzień pierwszego notowania (przed sesją), nie ostatniego.
        Assert.Equal("Sesja 6 listopada · ostatnie notowanie 7 listopada, 01:55", IntradaySummary.Text(IntradayRange.Day, null, first, last));
    }

    [Fact]
    public void Last_quote_on_the_day_of_the_session_shows_only_its_time()
    {
        Assert.Equal("Sesja 6 listopada, 21:55",
            IntradaySummary.Text(IntradayRange.Day, new DateOnly(2026, 11, 6), new DateTime(2026, 11, 6, 10, 0, 0), new DateTime(2026, 11, 6, 21, 55, 0)));
    }

    [Fact]
    public void Week_starts_on_the_day_of_its_first_session_at_the_exchange()
    {
        // Nowa Zelandia: sesja od 10:00 NZDT (UTC+13), czyli 22:00 w Polsce dnia poprzedniego - pierwsza sesja to poniedziałek 2.11, nie niedziela.
        Assert.Equal("2 listopada – 6 listopada, 04:30",
            IntradaySummary.Text(IntradayRange.Week, new DateOnly(2026, 11, 2), new DateTime(2026, 11, 1, 22, 0, 0), new DateTime(2026, 11, 6, 4, 30, 0)));
        // Giełda w USA (sesja regularna 9:30-16:00 ET, czyli 15:30-22:00 w Polsce) - bez zmian.
        Assert.Equal("2 listopada – 6 listopada, 21:30",
            IntradaySummary.Text(IntradayRange.Week, new DateOnly(2026, 11, 2), new DateTime(2026, 11, 2, 15, 30, 0), new DateTime(2026, 11, 6, 21, 30, 0)));
    }
}
