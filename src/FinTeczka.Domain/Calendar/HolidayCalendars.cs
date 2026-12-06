namespace FinTeczka.Domain.Calendar;

/// <summary>Kalendarze dni rozrachunkowych / sesyjnych dla obsługiwanych rynków.</summary>
public static class HolidayCalendars
{
    public static bool IsWeekend(DateOnly d) => d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;

    public static DateOnly Easter(int year)
    {
        int a = year % 19, b = year / 100, c = year % 100, d = b / 4, e = b % 4;
        int f = (b + 8) / 25, g = (b - f + 1) / 3, h = (19 * a + b - d - g + 15) % 30;
        int i = c / 4, k = c % 4, l = (32 + 2 * e + 2 * i - h - k) % 7;
        int m = (a + 11 * h + 22 * l) / 451, n = h + l - 7 * m + 114;
        return new DateOnly(year, n / 31, n % 31 + 1);
    }

    /// <summary>Polskie dni ustawowo wolne od pracy (Trzech Króli od 2011 r., Wigilia od 2025 r., jednorazowo 12.11.2018).</summary>
    public static bool IsPolishHoliday(DateOnly d)
    {
        var easter = Easter(d.Year);
        if (d == easter || d == easter.AddDays(1) || d == easter.AddDays(49) || d == easter.AddDays(60))
        {
            return true;
        }

        return (d.Month, d.Day) switch
        {
            (1, 1) or (5, 1) or (5, 3) or (8, 15) or (11, 1) or (11, 11) or (12, 25) or (12, 26) => true,
            (1, 6) => d.Year >= 2011,
            (11, 12) => d.Year == 2018,
            (12, 24) => d.Year >= 2025,
            _ => false,
        };
    }

    /// <summary>
    /// Dzień roboczy w Polsce: KDPW i NBP pracują. Transakcji giełdowych KDPW nie rozlicza jednak w dni bez sesji - do ich terminu
    /// rozrachunku służy <see cref="IsWseSessionDay"/>.
    /// </summary>
    public static bool IsPolishSettlementDay(DateOnly d) => !IsWeekend(d) && !IsPolishHoliday(d);

    /// <summary>
    /// Termin podatkowy przypadający w sobotę albo dzień ustawowo wolny od pracy przechodzi na następny dzień roboczy (art. 12 § 5 Ordynacji
    /// podatkowej) - np. zeznanie za 2027 r. do 2.05.2028, bo 30.04.2028 to niedziela, a 1.05 święto.
    /// </summary>
    public static DateOnly TaxDeadline(DateOnly date)
    {
        while (!IsPolishSettlementDay(date))
        {
            date = date.AddDays(1);
        }

        return date;
    }

    /// <summary>Termin złożenia i zapłaty PIT-38 za rok podatkowy (30 kwietnia kolejnego roku przesunięty z dni wolnych).</summary>
    public static DateOnly Pit38DueDate(int taxYear) => TaxDeadline(new DateOnly(taxYear + 1, 4, 30));

    /// <summary>
    /// Dzień sesyjny GPW: dzień roboczy w Polsce bez Wielkiego Piątku (dzień roboczy, a GPW nie ma sesji) oraz 24 i 31 grudnia. Tylko te dni
    /// liczą się do terminu rozrachunku transakcji giełdowych (uchwały Zarządu KDPW o harmonogramach dnia księgowego na dany rok).
    /// </summary>
    public static bool IsWseSessionDay(DateOnly d) =>
        IsPolishSettlementDay(d) && (d.Month, d.Day) is not ((12, 24) or (12, 31)) && d != Easter(d.Year).AddDays(-2);

    /// <summary>
    /// Dzień publikacji tabeli A NBP: dzień roboczy w Polsce z wyjątkami zgodnymi z archiwum NBP - 8.04.2005 (pogrzeb
    /// Jana Pawła II) tabeli nie było, a 12.11.2018 (jednorazowo wolny) NBP opublikował tabelę 219/A/NBP/2018.
    /// </summary>
    public static bool IsNbpPublicationDay(DateOnly d) =>
        d != new DateOnly(2005, 4, 8) && (IsPolishSettlementDay(d) || d == new DateOnly(2018, 11, 12));

    /// <summary>
    /// Dzień, z którego kurs NBP służy do przeliczeń podatkowych (art. 11a ustawy o PIT - kurs z ostatniego dnia
    /// roboczego): dzień roboczy z tabelą NBP. Tabela z 12.11.2018 nie jest kursem z dnia roboczego (dzień ustawowo
    /// wolny), więc dla 13.11.2018 obowiązuje kurs z 9.11.2018; po dniu roboczym bez tabeli (8.04.2005) obowiązuje
    /// ostatni wcześniejszy kurs (7.04.2005).
    /// </summary>
    public static bool IsNbpTaxRateDay(DateOnly d) => IsPolishSettlementDay(d) && IsNbpPublicationDay(d);

    /// <summary>Rozrachunek gotówki EUR (TARGET), nie każdy lokalny dzień wolny giełdy.</summary>
    public static bool IsEuroSettlementDay(DateOnly d)
    {
        var easter = Easter(d.Year);
        return !IsWeekend(d) && (d.Month, d.Day) is not ((1, 1) or (5, 1) or (12, 25) or (12, 26))
            && d != easter.AddDays(-2) && d != easter.AddDays(1);
    }

    public static bool IsSterlingSettlementDay(DateOnly d)
    {
        if (IsWeekend(d))
        {
            return false;
        }

        var year = d.Year;
        var easter = Easter(year);
        var holidays = new HashSet<DateOnly>
        {
            NextWeekday(new DateOnly(year, 1, 1)), easter.AddDays(-2), easter.AddDays(1),
            year == 2020 ? new DateOnly(year, 5, 8) : Monday(year, 5, last: false),
            year == 2022 ? new DateOnly(year, 6, 2) : Monday(year, 5, last: true),
            Monday(year, 8, last: true),
            new DateOnly(year, 12, 25), new DateOnly(year, 12, 26),
        };
        foreach (var day in new[] { 25, 26 })
        {
            var holiday = new DateOnly(year, 12, day);
            if (!IsWeekend(holiday))
            {
                continue;
            }

            var substitute = NextWeekday(holiday);
            while (holidays.Contains(substitute))
            {
                substitute = NextWeekday(substitute.AddDays(1));
            }

            holidays.Add(substitute);
        }

        if (year == 2022)
        {
            holidays.Add(new DateOnly(2022, 6, 3));
            holidays.Add(new DateOnly(2022, 9, 19));
        }

        if (year == 2023)
        {
            holidays.Add(new DateOnly(2023, 5, 8));
        }

        return !holidays.Contains(d);
    }

    public static bool IsUsSettlementDay(DateOnly d)
    {
        if (IsWeekend(d))
        {
            return false;
        }

        var y = d.Year;
        var thanksgivingBase = new DateOnly(y, 11, 1);
        var holidays = new HashSet<DateOnly>
        {
            SundayObserved(new DateOnly(y, 1, 1)), NthMonday(y, 1, 3), NthMonday(y, 2, 3),
            Easter(y).AddDays(-2), LastMonday(y, 5), Observed(new DateOnly(y, 7, 4)),
            NthMonday(y, 9, 1), NthMonday(y, 10, 2), SundayObserved(new DateOnly(y, 11, 11)),
            thanksgivingBase.AddDays(((int)DayOfWeek.Thursday - (int)thanksgivingBase.DayOfWeek + 7) % 7 + 21),
            Observed(new DateOnly(y, 12, 25)),
            new DateOnly(2018, 12, 5),
            new DateOnly(2025, 1, 9),
        };
        if (y >= 2022)
        {
            holidays.Add(Observed(new DateOnly(y, 6, 19)));
        }

        return !holidays.Contains(d);
    }

    // Rynki poza Polską, strefą euro, Londynem i USA: dni bez rozrachunku według kalendarza rozrachunku izby Cboe Clear Europe (2026)
    // i stałych świąt bankowych kraju. Giełda bywa zamknięta także w dniu rozrachunku (Szwajcaria i Czechy: 31 grudnia).

    /// <summary>Szwajcaria (SIX SIS, frank): 24 i 31 grudnia giełda nie ma sesji, ale rozrachunek działa.</summary>
    public static bool IsSwissSettlementDay(DateOnly d) =>
        IsEasterWeekday(d, ascension: true, whitMonday: true) && (d.Month, d.Day) is not ((1, 1) or (1, 2) or (5, 1) or (8, 1) or (12, 25) or (12, 26));

    /// <summary>Szwecja (Euroclear Sweden, korona): bez Wigilii, Sylwestra i wigilii Midsommar (piątek 19-25 czerwca).</summary>
    public static bool IsSwedishSettlementDay(DateOnly d) =>
        IsEasterWeekday(d, ascension: true)
        && (d.Month, d.Day) is not ((1, 1) or (1, 6) or (5, 1) or (6, 6) or (12, 24) or (12, 25) or (12, 26) or (12, 31))
        && !(d is { Month: 6, Day: >= 19 and <= 25, DayOfWeek: DayOfWeek.Friday });

    /// <summary>
    /// Dania (Euronext Securities Copenhagen, korona): Wielki Czwartek, piątek po Wniebowstąpieniu, Dzień Konstytucji 5 czerwca, Wigilia
    /// i Sylwester; Wielki Dzień Modlitwy (czwarty piątek po Wielkanocy) - do 2023 r., potem zniesiony.
    /// </summary>
    public static bool IsDanishSettlementDay(DateOnly d)
    {
        var easter = Easter(d.Year);
        return IsEasterWeekday(d, maundyThursday: true, ascension: true, whitMonday: true)
            && d != easter.AddDays(40) && (d.Year > 2023 || d != easter.AddDays(26))
            && (d.Month, d.Day) is not ((1, 1) or (6, 5) or (12, 24) or (12, 25) or (12, 26) or (12, 31));
    }

    /// <summary>Norwegia (Euronext Securities Oslo, korona): Wielki Czwartek, 1 i 17 maja, Wigilia i Sylwester.</summary>
    public static bool IsNorwegianSettlementDay(DateOnly d) =>
        IsEasterWeekday(d, maundyThursday: true, ascension: true, whitMonday: true)
        && (d.Month, d.Day) is not ((1, 1) or (5, 1) or (5, 17) or (12, 24) or (12, 25) or (12, 26) or (12, 31));

    /// <summary>Czechy (depozyt CDCP, korona): święta państwowe z Wielkim Piątkiem od 2016 r.; 31 grudnia giełda nie ma sesji, ale rozrachunek działa.</summary>
    public static bool IsCzechSettlementDay(DateOnly d) =>
        !IsWeekend(d) && d != Easter(d.Year).AddDays(1) && (d.Year < 2016 || d != Easter(d.Year).AddDays(-2))
        && (d.Month, d.Day) is not ((1, 1) or (5, 1) or (5, 8) or (7, 5) or (7, 6) or (9, 28) or (10, 28) or (11, 17) or (12, 24) or (12, 25) or (12, 26));

    /// <summary>
    /// Kanada (CDS, dolar kanadyjski): dni bez sesji w Toronto oraz dni wolne banków, w które giełda pracuje, a rozrachunku nie ma -
    /// Dzień Pamięci 11 listopada i (od 2021 r.) Dzień Prawdy i Pojednania 30 września (komunikaty TMX o dniach bez rozrachunku).
    /// Święto ze stałą datą wypadające w weekend przechodzi na poniedziałek, a drugi dzień świąt wtedy na wtorek.
    /// </summary>
    public static bool IsCanadianSettlementDay(DateOnly d)
    {
        if (IsWeekend(d))
        {
            return false;
        }

        var y = d.Year;
        var victoria = new DateOnly(y, 5, 24);
        var christmas = NextWeekday(new DateOnly(y, 12, 25));
        var holidays = new HashSet<DateOnly>
        {
            NextWeekday(new DateOnly(y, 1, 1)), NthMonday(y, 2, 3), Easter(y).AddDays(-2),
            victoria.AddDays(-(((int)victoria.DayOfWeek - (int)DayOfWeek.Monday + 7) % 7)),
            NextWeekday(new DateOnly(y, 7, 1)), NthMonday(y, 8, 1), NthMonday(y, 9, 1), NthMonday(y, 10, 2),
            NextWeekday(new DateOnly(y, 11, 11)), christmas,
        };
        // Drugi dzień świąt: następny dzień roboczy po dniu Bożego Narodzenia, nie wcześniej niż 26 grudnia.
        var boxing = NextWeekday(new DateOnly(y, 12, 26));
        holidays.Add(boxing == christmas ? NextWeekday(christmas.AddDays(1)) : boxing);
        if (y >= 2021)
        {
            holidays.Add(NextWeekday(new DateOnly(y, 9, 30)));
        }

        return !holidays.Contains(d);
    }

    /// <summary>Dzień powszedni poza Wielkim Piątkiem i Poniedziałkiem Wielkanocnym oraz wskazanymi świętami ruchomymi.</summary>
    private static bool IsEasterWeekday(DateOnly d, bool maundyThursday = false, bool ascension = false, bool whitMonday = false)
    {
        var easter = Easter(d.Year);
        return !IsWeekend(d) && d != easter.AddDays(-2) && d != easter.AddDays(1)
            && !(maundyThursday && d == easter.AddDays(-3)) && !(ascension && d == easter.AddDays(39)) && !(whitMonday && d == easter.AddDays(50));
    }

    private static DateOnly NextWeekday(DateOnly d)
    {
        while (IsWeekend(d))
        {
            d = d.AddDays(1);
        }

        return d;
    }

    private static DateOnly Monday(int year, int month, bool last)
    {
        var d = new DateOnly(year, month, last ? DateTime.DaysInMonth(year, month) : 1);
        while (d.DayOfWeek != DayOfWeek.Monday)
        {
            d = d.AddDays(last ? -1 : 1);
        }

        return d;
    }

    private static DateOnly Observed(DateOnly d) => d.DayOfWeek == DayOfWeek.Saturday ? d.AddDays(-1) : SundayObserved(d);

    private static DateOnly SundayObserved(DateOnly d) => d.DayOfWeek == DayOfWeek.Sunday ? d.AddDays(1) : d;

    private static DateOnly NthMonday(int year, int month, int n)
    {
        var first = new DateOnly(year, month, 1);
        return first.AddDays(((int)DayOfWeek.Monday - (int)first.DayOfWeek + 7) % 7 + 7 * (n - 1));
    }

    private static DateOnly LastMonday(int year, int month)
    {
        var last = new DateOnly(year, month, DateTime.DaysInMonth(year, month));
        return last.AddDays(-(((int)last.DayOfWeek - (int)DayOfWeek.Monday + 7) % 7));
    }
}
