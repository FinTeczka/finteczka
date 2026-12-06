using FinTeczka.Domain.Calendar;
using FinTeczka.Domain.Market;

namespace FinTeczka.Domain.Tests;

public class CalendarAndFxTests
{
    [Theory]
    [InlineData(2025, 12, 19, "WSE", "PLN", 2025, 12, 23)]
    [InlineData(2025, 12, 22, "WSE", "PLN", 2025, 12, 29)] // Wigilia jest dniem wolnym od 2025 r.
    [InlineData(2025, 12, 23, "WSE", "PLN", 2025, 12, 30)] // ostatnia sesja rozliczana jeszcze w 2025 r.
    [InlineData(2025, 12, 29, "WSE", "PLN", 2026, 1, 2)]   // 31 grudnia nie liczy się do terminu rozrachunku transakcji giełdowych (KDPW)
    [InlineData(2024, 12, 20, "WSE", "PLN", 2024, 12, 27)] // 24 grudnia 2024 r.: dzień roboczy bez sesji - też się nie liczy
    [InlineData(2024, 12, 27, "WSE", "PLN", 2025, 1, 2)]
    [InlineData(2026, 4, 1, "WSE", "PLN", 2026, 4, 7)]     // Wielki Piątek: KDPW pracuje, ale transakcji giełdowych nie rozlicza
    [InlineData(2027, 10, 8, "WSE", "PLN", 2027, 10, 12)]  // ostatnia sesja z T+2
    [InlineData(2027, 10, 11, "WSE", "PLN", 2027, 10, 12)] // od 11.10.2027 GPW (jak cała UE) T+1
    [InlineData(2024, 5, 24, "NYSE", "USD", 2024, 5, 29)]  // T+2, Memorial Day
    [InlineData(2024, 5, 28, "NMS", "USD", 2024, 5, 29)]   // od 28.05.2024 T+1
    [InlineData(2025, 4, 17, "XETRA", "EUR", 2025, 4, 23)] // Wielki Piątek i Poniedziałek Wielkanocny (TARGET)
    [InlineData(2025, 12, 30, "LSEETF", "USD", 2026, 1, 2)] // ETF z LSE w USD (IBKR) - Londyn T+2 bez względu na walutę
    [InlineData(2025, 12, 30, "LSE", "EUR", 2026, 1, 2)]
    [InlineData(2025, 12, 30, "MCE", "EUR", 2026, 1, 2)]    // Madryt (XTB, Yahoo) - sprzedaż rozliczona już w 2026 r.
    [InlineData(2025, 6, 2, "HEL", "EUR", 2025, 6, 4)]      // Helsinki
    [InlineData(2025, 6, 2, "LSX", "EUR", 2025, 6, 4)]      // LS Exchange (Trade Republic)
    [InlineData(2025, 6, 2, "TGATE", "EUR", 2025, 6, 4)]    // Tradegate (IBKR)
    [InlineData(2025, 6, 2, "AMS", "USD", 2025, 6, 4)]      // ETF w USD w Amsterdamie - cykl giełdy, nie waluty
    [InlineData(2026, 12, 29, "EBS", "CHF", 2026, 12, 31)]  // Szwajcaria: 31 grudnia bez sesji, ale z rozrachunkiem
    [InlineData(2026, 5, 13, "SWX", "CHF", 2026, 5, 18)]    // Wniebowstąpienie
    [InlineData(2026, 6, 17, "STO", "SEK", 2026, 6, 22)]    // Szwecja: wigilia Midsommar
    [InlineData(2026, 12, 29, "STO", "SEK", 2027, 1, 4)]    // Sylwester bez rozrachunku - sprzedaż rozliczona już w 2027 r.
    [InlineData(2026, 5, 13, "CPH", "DKK", 2026, 5, 19)]    // Dania: Wniebowstąpienie i piątek po nim
    [InlineData(2026, 6, 4, "CPH", "DKK", 2026, 6, 9)]      // Dzień Konstytucji 5 czerwca
    [InlineData(2023, 5, 3, "CPH", "DKK", 2023, 5, 8)]      // Wielki Dzień Modlitwy - ostatni raz w 2023 r.
    [InlineData(2024, 4, 24, "CPH", "DKK", 2024, 4, 26)]    // od 2024 r. zwykły dzień
    [InlineData(2026, 4, 1, "OSL", "NOK", 2026, 4, 8)]      // Norwegia: Wielki Czwartek, Wielki Piątek, Poniedziałek Wielkanocny
    [InlineData(2026, 12, 29, "PRA", "CZK", 2026, 12, 31)]  // Czechy: 31 grudnia bez sesji, ale z rozrachunkiem
    [InlineData(2026, 7, 2, "PRA", "CZK", 2026, 7, 7)]      // 6 lipca - dzień Jana Husa
    [InlineData(2026, 11, 10, "TOR", "CAD", 2026, 11, 12)]  // Kanada: 11 listopada giełda pracuje, banki nie - bez rozrachunku
    [InlineData(2026, 9, 29, "TSE", "CAD", 2026, 10, 1)]    // 30 września - Dzień Prawdy i Pojednania
    [InlineData(2026, 12, 24, "TOR", "CAD", 2026, 12, 29)]  // 26 grudnia w sobotę - wolny poniedziałek 28 grudnia
    [InlineData(2024, 5, 24, "TOR", "CAD", 2024, 5, 28)]    // ostatnia sesja z T+2
    [InlineData(2024, 5, 27, "TOR", "CAD", 2024, 5, 28)]    // od 27.05.2024 T+1
    public void Settlement_follows_market_cycle(int y, int m, int d, string venue, string currency, int ey, int em, int ed)
    {
        var estimate = SettlementCalendar.Estimate(new DateOnly(y, m, d), venue, currency);
        Assert.True(estimate.IsEstimated);
        Assert.Equal(new DateOnly(ey, em, ed), estimate.Date);
    }

    [Fact]
    public void Toronto_code_without_canadian_dollar_is_not_guessed()
    {
        // „TSE” bywa też kodem giełdy w Tokio - bez dolara kanadyjskiego rynek zostaje nierozpoznany.
        Assert.False(SettlementCalendar.Estimate(new DateOnly(2026, 3, 3), "TSE", "JPY").IsEstimated);
    }

    [Fact]
    public void Unknown_market_uses_trade_date()
    {
        var estimate = SettlementCalendar.Estimate(new DateOnly(2025, 3, 3), "OTC", "USD");
        Assert.False(estimate.IsEstimated);
        Assert.Equal(new DateOnly(2025, 3, 3), estimate.Date);
    }

    [Fact]
    public void Last_wse_session_settling_in_the_year_skips_days_without_a_session()
    {
        // 31 grudnia nie liczy się do terminu rozrachunku: w 2025 r. ostatnią sesją „na ten rok” był 23 grudnia (rozrachunek 30 grudnia),
        // a w 2026 r. będzie nią 28 grudnia.
        Assert.Equal(new DateOnly(2025, 12, 23), SettlementCalendar.LastTradeDateSettlingInYear(2025, "WSE", "PLN"));
        Assert.Equal(new DateOnly(2026, 12, 28), SettlementCalendar.LastTradeDateSettlingInYear(2026, "WSE", "PLN"));
    }

    [Fact]
    public void Polish_holidays_are_recognised()
    {
        Assert.Equal(new DateOnly(2025, 4, 20), HolidayCalendars.Easter(2025));
        Assert.True(HolidayCalendars.IsPolishHoliday(new DateOnly(2025, 6, 19))); // Boże Ciało
        Assert.False(HolidayCalendars.IsPolishHoliday(new DateOnly(2024, 12, 24)));
        Assert.True(HolidayCalendars.IsPolishHoliday(new DateOnly(2025, 12, 24)));
        Assert.True(HolidayCalendars.IsPolishHoliday(new DateOnly(2018, 11, 12))); // 100-lecie niepodległości
        Assert.False(HolidayCalendars.IsPolishHoliday(new DateOnly(2010, 1, 6))); // Trzech Króli wolne od 2011 r.
        Assert.True(HolidayCalendars.IsPolishHoliday(new DateOnly(2011, 1, 6)));
    }

    [Fact]
    public void Wse_has_no_session_on_good_friday_although_it_is_a_working_day()
    {
        Assert.True(HolidayCalendars.IsPolishSettlementDay(new DateOnly(2026, 4, 3)));   // Wielki Piątek - dzień roboczy
        Assert.False(HolidayCalendars.IsWseSessionDay(new DateOnly(2026, 4, 3)));        // ale bez sesji GPW
        Assert.True(HolidayCalendars.IsWseSessionDay(new DateOnly(2026, 4, 2)));
        Assert.False(HolidayCalendars.IsWseSessionDay(new DateOnly(2026, 12, 31)));
    }

    [Fact]
    public void Nbp_publication_calendar_follows_nbp_archive()
    {
        Assert.True(HolidayCalendars.IsNbpPublicationDay(new DateOnly(2018, 11, 12))); // dzień wolny, a tabela 219/A/NBP/2018 jest
        Assert.False(HolidayCalendars.IsNbpTaxRateDay(new DateOnly(2018, 11, 12))); // ale to nie kurs z dnia roboczego
        Assert.True(HolidayCalendars.IsPolishSettlementDay(new DateOnly(2005, 4, 8)));
        Assert.False(HolidayCalendars.IsNbpPublicationDay(new DateOnly(2005, 4, 8))); // pogrzeb Jana Pawła II - bez tabeli
        Assert.False(HolidayCalendars.IsNbpTaxRateDay(new DateOnly(2005, 4, 8)));
        Assert.True(HolidayCalendars.IsNbpPublicationDay(new DateOnly(2010, 1, 6))); // tabela 3/A/NBP/2010
        Assert.True(HolidayCalendars.IsNbpPublicationDay(new DateOnly(2019, 12, 24))); // tabela 248/A/NBP/2019
        Assert.False(HolidayCalendars.IsNbpPublicationDay(new DateOnly(2025, 12, 24)));
    }

    [Fact]
    public void Tax_rate_lookup_takes_last_publication_strictly_before_date()
    {
        var table = new FxRateTable([
            new FxRate { Currency = "USD", Date = new DateOnly(2025, 3, 6), Rate = 3.90m }, // czwartek
            new FxRate { Currency = "USD", Date = new DateOnly(2025, 3, 7), Rate = 3.95m }, // piątek
            new FxRate { Currency = "USD", Date = new DateOnly(2025, 3, 10), Rate = 4.00m }, // poniedziałek
        ]);
        Assert.Equal(3.95m, table.GetRateBefore("USD", new DateOnly(2025, 3, 10))!.Value.Rate);
        Assert.Equal(4.00m, table.GetRateOnOrBefore("USD", new DateOnly(2025, 3, 10))!.Value.Rate);
        Assert.Equal(3.95m, table.GetRateOnOrBefore("USD", new DateOnly(2025, 3, 9))!.Value.Rate);
        Assert.Null(table.GetRateBefore("USD", new DateOnly(2025, 3, 6)));
        Assert.Null(table.GetRateOnOrBefore("USD", new DateOnly(2025, 5, 1))); // ponad 14 dni bez publikacji
        Assert.Equal(1m, table.GetRateBefore("PLN", new DateOnly(2025, 3, 6))!.Value.Rate);
    }

    [Fact]
    public void Tax_rate_lookup_does_not_skip_missing_nbp_publication_day()
    {
        var table = new FxRateTable([
            new FxRate { Currency = "USD", Date = new DateOnly(2025, 10, 9), Rate = 3.65m }, // czwartek
            new FxRate { Currency = "USD", Date = new DateOnly(2025, 10, 14), Rate = 3.70m }, // wtorek - brak piątku i poniedziałku
            new FxRate { Currency = "USD", Date = new DateOnly(2025, 4, 18), Rate = 3.80m }, // Wielki Piątek jest dniem roboczym
        ]);
        Assert.Null(table.GetRateBefore("USD", new DateOnly(2025, 10, 14))); // kurs z 13.10 nieznany - nie z czwartku
        Assert.Equal(3.65m, table.GetRateOnOrBefore("USD", new DateOnly(2025, 10, 13))!.Value.Rate); // wycena: ostatni znany kurs
        Assert.Equal(3.80m, table.GetRateBefore("USD", new DateOnly(2025, 4, 22))!.Value.Rate); // weekend i Poniedziałek Wielkanocny
    }

    [Fact]
    public void Tax_rate_after_nbp_calendar_exceptions_does_not_depend_on_stored_days()
    {
        var withHolidayTable = new FxRateTable([
            new FxRate { Currency = "USD", Date = new DateOnly(2018, 11, 9), Rate = 3.75m },
            new FxRate { Currency = "USD", Date = new DateOnly(2018, 11, 12), Rate = 3.78m }, // tabela z dnia ustawowo wolnego
            new FxRate { Currency = "USD", Date = new DateOnly(2018, 11, 13), Rate = 3.80m },
        ]);
        var withoutHolidayTable = new FxRateTable([
            new FxRate { Currency = "USD", Date = new DateOnly(2018, 11, 9), Rate = 3.75m },
            new FxRate { Currency = "USD", Date = new DateOnly(2018, 11, 13), Rate = 3.80m },
        ]);
        foreach (var table in new[] { withHolidayTable, withoutHolidayTable })
        {
            // 13.11.2018: ostatnim dniem roboczym był piątek 9.11 - niezależnie od tego, czy tabela z 12.11 jest zapisana.
            var quote = table.GetRateBefore("USD", new DateOnly(2018, 11, 13))!.Value;
            Assert.Equal((new DateOnly(2018, 11, 9), 3.75m), (quote.Date, quote.Rate));
            Assert.Equal(3.80m, table.GetRateBefore("USD", new DateOnly(2018, 11, 14))!.Value.Rate);
        }

        Assert.Equal(3.78m, withHolidayTable.GetRateOnOrBefore("USD", new DateOnly(2018, 11, 12))!.Value.Rate); // wycena: ostatnia tabela

        // 8.04.2005 NBP nie opublikował tabeli (po 68/A/NBP/2005 z 7.04 od razu 69/A/NBP/2005 z 11.04).
        var april2005 = new FxRateTable([
            new FxRate { Currency = "USD", Date = new DateOnly(2005, 4, 7), Rate = 3.20m },
            new FxRate { Currency = "USD", Date = new DateOnly(2005, 4, 11), Rate = 3.18m },
        ]);
        foreach (var day in new[] { 9, 10, 11 })
        {
            var quote = april2005.GetRateBefore("USD", new DateOnly(2005, 4, day))!.Value;
            Assert.Equal((new DateOnly(2005, 4, 7), 3.20m), (quote.Date, quote.Rate));
        }

        Assert.Equal(3.18m, april2005.GetRateBefore("USD", new DateOnly(2005, 4, 12))!.Value.Rate);
    }
}
