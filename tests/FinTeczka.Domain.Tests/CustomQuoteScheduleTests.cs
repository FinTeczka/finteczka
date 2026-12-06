using FinTeczka.Domain.Market;

namespace FinTeczka.Domain.Tests;

/// <summary>Harmonogram własnych źródeł notowań (Opis.txt pkt 86) - ochrona serwera dostawcy.</summary>
public class CustomQuoteScheduleTests
{
    private static readonly CustomQuoteSource Source = new() { Name = "Rynek", Url = "https://kursy.example/akcje.json" };

    [Fact]
    public void Source_is_asked_only_on_wse_session_days_within_the_window_unless_set_otherwise()
    {
        Assert.True(CustomQuoteSchedule.InWindow(Source, new DateTime(2025, 10, 15, 9, 0, 0)));   // środa, początek okna
        Assert.True(CustomQuoteSchedule.InWindow(Source, new DateTime(2025, 10, 15, 17, 30, 0)));
        Assert.False(CustomQuoteSchedule.InWindow(Source, new DateTime(2025, 10, 15, 17, 31, 0)));
        Assert.False(CustomQuoteSchedule.InWindow(Source, new DateTime(2025, 10, 15, 8, 59, 0)));
        Assert.False(CustomQuoteSchedule.InWindow(Source, new DateTime(2025, 10, 18, 12, 0, 0))); // sobota
        Assert.False(CustomQuoteSchedule.InWindow(Source, new DateTime(2025, 11, 11, 12, 0, 0))); // Święto Niepodległości
        Assert.True(CustomQuoteSchedule.InWindow(Source with { SessionOnly = false }, new DateTime(2025, 10, 18, 3, 0, 0)));
    }

    [Fact]
    public void Next_attempt_adds_the_interval_and_jitter_doubles_after_failures_respects_retry_after_and_waits_for_the_next_session()
    {
        var at = new DateTime(2025, 10, 15, 12, 0, 0);
        Assert.Equal(at.AddMinutes(15).AddSeconds(90), CustomQuoteSchedule.NextAttempt(Source, at, 0, null, 90));
        Assert.Equal(at.AddMinutes(15).AddSeconds(180), CustomQuoteSchedule.NextAttempt(Source, at, 0, null, 999)); // opóźnienie najwyżej 3 minuty
        Assert.Equal(at.AddMinutes(60), CustomQuoteSchedule.NextAttempt(Source, at, 3, null, 0));                    // 15 × 2²
        Assert.Equal(at.AddMinutes(40), CustomQuoteSchedule.NextAttempt(Source, at, 0, TimeSpan.FromMinutes(40), 0));
        // Po wielu błędach najwyżej 6 godzin - poza oknem (18:00): początek najbliższej sesji, czwartek 9:00.
        Assert.Equal(new DateTime(2025, 10, 16, 9, 0, 30), CustomQuoteSchedule.NextAttempt(Source, at, 20, null, 30));
        Assert.Equal(new DateTime(2025, 10, 15, 18, 0, 0), CustomQuoteSchedule.NextAttempt(Source with { SessionOnly = false }, at, 20, null, 0));
        // Ostatnie pobranie piątkowej sesji - następne w poniedziałek o 9:00 z opóźnieniem.
        Assert.Equal(new DateTime(2025, 10, 20, 9, 2, 0), CustomQuoteSchedule.NextAttempt(Source, new DateTime(2025, 10, 17, 17, 20, 0), 0, null, 120));
        // Odstęp krótszy niż minimum (ręcznie zmieniona baza) - i tak 15 minut.
        Assert.Equal(at.AddMinutes(15), CustomQuoteSchedule.NextAttempt(Source with { IntervalMinutes = 1 }, at, 0, null, 0));
        // Retry-After dłuższy niż przerwa po błędach (6 h) - bez skracania, najwyżej doba.
        var always = Source with { SessionOnly = false, IntervalMinutes = 720 };
        Assert.Equal(at.AddHours(13), CustomQuoteSchedule.NextAttempt(always, at, 1, TimeSpan.FromHours(13), 0));
        Assert.Equal(at.AddDays(1), CustomQuoteSchedule.NextAttempt(always, at, 1, TimeSpan.FromDays(5), 0));
    }

    [Fact]
    public void Quotes_stay_fresh_for_four_intervals_during_the_session_and_until_the_next_session_after_it()
    {
        var during = new DateTime(2025, 10, 15, 12, 0, 0);
        Assert.True(CustomQuoteSchedule.IsFresh(Source, during.AddMinutes(-60), during));
        Assert.False(CustomQuoteSchedule.IsFresh(Source, during.AddMinutes(-61), during)); // awaria źródła - kursy od dostawcy podstawowego
        // Po sesji i w weekend - kurs zamknięcia z ostatniego okna.
        Assert.True(CustomQuoteSchedule.IsFresh(Source, new DateTime(2025, 10, 17, 17, 25, 0), new DateTime(2025, 10, 18, 11, 0, 0)));
        Assert.True(CustomQuoteSchedule.IsFresh(Source, new DateTime(2025, 10, 17, 17, 25, 0), new DateTime(2025, 10, 20, 8, 30, 0)));
        Assert.False(CustomQuoteSchedule.IsFresh(Source, new DateTime(2025, 10, 16, 17, 25, 0), new DateTime(2025, 10, 18, 11, 0, 0))); // sprzed ostatniej sesji
        // Pobranie z rana, potem awaria źródła do końca sesji: po sesji kurs z 9:05 nie wraca jako zamknięcie (ostatnie cztery odstępy przed 17:30).
        Assert.False(CustomQuoteSchedule.IsFresh(Source, new DateTime(2025, 10, 17, 9, 5, 0), new DateTime(2025, 10, 17, 18, 0, 0)));
        Assert.True(CustomQuoteSchedule.IsFresh(Source, new DateTime(2025, 10, 17, 16, 30, 0), new DateTime(2025, 10, 17, 18, 0, 0)));
    }

    [Fact]
    public void History_address_gets_the_date_in_the_default_or_given_format_and_only_session_days_are_asked_newest_first()
    {
        var day = new DateOnly(2025, 10, 13);
        Assert.Equal("https://kursy.example/akcje?date=2025-10-13", CustomQuoteSchedule.HistoryUrlFor("https://kursy.example/akcje?date={data}", day));
        Assert.Equal("https://kursy.example/13.10.2025/akcje", CustomQuoteSchedule.HistoryUrlFor("https://kursy.example/{data:dd.MM.yyyy}/akcje", day));
        Assert.True(CustomQuoteSchedule.HasDatePlaceholder("https://kursy.example/?d={DATA}"));
        Assert.False(CustomQuoteSchedule.HasDatePlaceholder("https://kursy.example/akcje?date=2025-10-13"));
        // 10.11 (poniedziałek) - 14.11.2025: bez Święta Niepodległości (wtorek 11.11).
        Assert.Equal([new DateOnly(2025, 11, 14), new DateOnly(2025, 11, 13), new DateOnly(2025, 11, 12), new DateOnly(2025, 11, 10)],
            CustomQuoteSchedule.SessionDaysBackwards(new DateOnly(2025, 11, 10), new DateOnly(2025, 11, 16)));
    }

    [Fact]
    public void Intraday_address_gets_symbol_interval_and_range_and_a_chart_is_kept_for_minutes_in_the_session_and_until_the_next_one_after_it()
    {
        Assert.Equal("https://kursy.example/h?symbol=CDR&resolution=5&from=1760004000&to=1760090400",
            CustomQuoteSchedule.IntradayUrlFor("https://kursy.example/h?symbol={symbol}&resolution={interwal}&from={od}&to={DO}", "CDR", 5,
                new DateTime(2025, 10, 9, 10, 0, 0, DateTimeKind.Utc), new DateTime(2025, 10, 10, 10, 0, 0, DateTimeKind.Utc)));
        Assert.True(CustomQuoteSchedule.HasSymbolPlaceholder("https://kursy.example/{Symbol}/15T"));
        Assert.False(CustomQuoteSchedule.HasSymbolPlaceholder("https://kursy.example/CDR/15T"));

        var during = new DateTime(2025, 10, 15, 12, 0, 0);
        Assert.True(CustomQuoteSchedule.IsIntradayFresh(Source, week: false, during.AddMinutes(-4), during));
        Assert.False(CustomQuoteSchedule.IsIntradayFresh(Source, week: false, during.AddMinutes(-5), during));
        Assert.True(CustomQuoteSchedule.IsIntradayFresh(Source, week: true, during.AddMinutes(-14), during));
        // Po sesji: pobrany po jej końcu - do następnej sesji; pobrany w trakcie - nie (brakowałoby końca sesji).
        var evening = new DateTime(2025, 10, 15, 19, 0, 0);
        Assert.True(CustomQuoteSchedule.IsIntradayFresh(Source, week: false, new DateTime(2025, 10, 15, 17, 40, 0), evening));
        Assert.False(CustomQuoteSchedule.IsIntradayFresh(Source, week: false, new DateTime(2025, 10, 15, 17, 0, 0), evening));
        Assert.True(CustomQuoteSchedule.IsIntradayFresh(Source, week: false, new DateTime(2025, 10, 17, 18, 0, 0), new DateTime(2025, 10, 20, 8, 0, 0)));
    }
}
