using FinTeczka.Domain.Common;

namespace FinTeczka.Domain.Calendar;

public enum MarketGroup
{
    Unknown = 0,
    Warsaw,
    UnitedStates,
    Euro,
    London,
    Switzerland,
    Sweden,
    Denmark,
    Norway,
    Prague,
    Canada,
}

/// <summary>Wyznaczona data rozrachunku (lub data transakcji, gdy rynek nie jest rozpoznany).</summary>
public sealed record SettlementEstimate(DateOnly Date, string Description, bool IsEstimated);

/// <summary>
/// Standardowy cykl rozrachunku transakcji kasowych na akcjach/ETF. Data rozrachunku to dzień przeniesienia własności papierów
/// zdematerializowanych (art. 7 ust. 4 ustawy o obrocie instrumentami finansowymi), a więc dzień powstania przychodu ze zbycia
/// i kosztu nabycia (art. 17 ust. 1ab pkt 1 i art. 11a ust. 1-2 ustawy o PIT - kurs NBP z poprzedniego dnia roboczego).
/// Rynki UE (z GPW), Norwegii, Wielkiej Brytanii i Szwajcarii przechodzą z T+2 na T+1 od 11.10.2027 (zmiana art. 5 ust. 2 rozporządzenia
/// CSDR), Kanada rozlicza T+1 od 27.05.2024. Dni bez rozrachunku rynków poza Polską, strefą euro, Londynem i USA - według kalendarza
/// rozrachunku izby Cboe Clear Europe (<see cref="HolidayCalendars"/>).
/// Data podana przez brokera ma zawsze pierwszeństwo - to tylko odtworzenie standardowego terminu.
/// </summary>
public static class SettlementCalendar
{
    private static readonly HashSet<string> WarsawVenues = new(StringComparer.OrdinalIgnoreCase)
        { "WSE", "GPW", "XWAR", "WAR", "NEWCONNECT", "NC" };

    private static readonly HashSet<string> UsVenues = new(StringComparer.OrdinalIgnoreCase)
    {
        "NYSE", "NASDAQ", "AMEX", "ARCA", "NYSEARCA", "BATS", "ISLAND", "NMS", "NGM", "NCM", "NYQ", "PCX", "ASE", "BTS",
        "NASDAQ.NMS", "NASDAQ.SCM", "NASDAQ.GM", "NAS", "NYS", "XNAS", "XNYS", "ARCX", "US", "USA", "IEX",
    };

    private static readonly HashSet<string> EuroVenues = new(StringComparer.OrdinalIgnoreCase)
    {
        "IBIS", "IBIS2", "XETRA", "XETR", "FWB", "FWB2", "XFRA", "SBF", "XPAR", "AEB", "XAMS", "ENEXT.BE", "XBRU",
        "BVME", "BVME.ETF", "BVME.ETFP", "XMIL", "LISBON", "XLIS", "WBA", "XWBO",
        "GER", "FRA", "PAR", "AMS", "BRU", "MIL", "LIS", "VIE", "ETR", "DE", "STU", "MUN", "HAM", "DUS", "BER",
        // Madryt, Helsinki, Dublin, Wiedeń (kody XTB, Yahoo i IBKR) oraz parkiety brokerów internetowych (Tradegate, gettex, LS Exchange).
        "MCE", "MAD", "XMAD", "BM", "SIBE", "HEL", "XHEL", "ISE", "XDUB", "VSE", "TGATE", "GETTEX", "LSX",
    };

    private static readonly HashSet<string> LondonVenues = new(StringComparer.OrdinalIgnoreCase)
        { "LSE", "LSEETF", "XLON", "LON", "IOB" };

    // Kody giełd z importu XTB (EBS, STO, CPH, OSL, PRA), z Yahoo i z IBKR oraz kody MIC.
    private static readonly HashSet<string> SwissVenues = new(StringComparer.OrdinalIgnoreCase)
        { "EBS", "SWX", "XSWX", "VTX", "XVTX", "SIX", "ZRH" };

    private static readonly HashSet<string> SwedishVenues = new(StringComparer.OrdinalIgnoreCase) { "STO", "SFB", "XSTO", "OMXS" };

    private static readonly HashSet<string> DanishVenues = new(StringComparer.OrdinalIgnoreCase) { "CPH", "XCSE", "OMXC" };

    private static readonly HashSet<string> NorwegianVenues = new(StringComparer.OrdinalIgnoreCase) { "OSL", "OSE", "XOSL" };

    private static readonly HashSet<string> PragueVenues = new(StringComparer.OrdinalIgnoreCase) { "PRA", "PSE", "XPRA" };

    // „TSE” to u IBKR Toronto, gdzie indziej bywa Tokio - dlatego rynek kanadyjski tylko z walutą CAD.
    private static readonly HashSet<string> CanadianVenues = new(StringComparer.OrdinalIgnoreCase)
        { "TOR", "TSE", "TSX", "XTSE", "VAN", "TSXV", "VENTURE", "XTSX", "NEO", "CNQ" };

    /// <summary>Pierwszy dzień obrotu z rozrachunkiem T+1 w UE (także GPW), Wielkiej Brytanii i Szwajcarii.</summary>
    public static readonly DateOnly EuropeanT1Start = new(2027, 10, 11);

    /// <summary>Opis daty podatkowej, gdy rynku nie rozpoznano - PIT-38 ostrzega wtedy o możliwym złym kursie i roku.</summary>
    public const string UnknownMarketDescription = "Rynek nierozpoznany - przyjęto datę transakcji";

    public static MarketGroup Classify(string? exchange, string? currency)
    {
        var venue = (exchange ?? string.Empty).Trim();
        var cur = Currencies.Normalize(currency);
        if (WarsawVenues.Contains(venue) && cur == Currencies.Pln)
        {
            return MarketGroup.Warsaw;
        }

        if (UsVenues.Contains(venue) && cur == Currencies.Usd)
        {
            return MarketGroup.UnitedStates;
        }

        // Papier notowany na giełdzie strefy euro w innej walucie (np. ETF w USD w Amsterdamie) rozlicza ten sam depozyt w tym samym cyklu.
        if (EuroVenues.Contains(venue))
        {
            return MarketGroup.Euro;
        }

        // ETF-y z LSE notowane w USD/EUR rozliczają się w CREST tak samo jak papiery w GBP.
        if (LondonVenues.Contains(venue))
        {
            return MarketGroup.London;
        }

        if (CanadianVenues.Contains(venue))
        {
            return cur == "CAD" ? MarketGroup.Canada : MarketGroup.Unknown;
        }

        return SwissVenues.Contains(venue) ? MarketGroup.Switzerland
            : SwedishVenues.Contains(venue) ? MarketGroup.Sweden
            : DanishVenues.Contains(venue) ? MarketGroup.Denmark
            : NorwegianVenues.Contains(venue) ? MarketGroup.Norway
            : PragueVenues.Contains(venue) ? MarketGroup.Prague
            : MarketGroup.Unknown;
    }

    public static SettlementEstimate Estimate(DateOnly tradeDate, string? exchange, string? currency)
    {
        var group = Classify(exchange, currency);
        Func<DateOnly, bool>? isDay;
        int cycle;
        string name;
        switch (group)
        {
            case MarketGroup.Warsaw when tradeDate >= new DateOnly(2014, 10, 6):
                // Do terminu rozrachunku transakcji giełdowych KDPW nie wlicza dni roboczych bez sesji - Wielkiego Piątku, 31 grudnia
                // i (do 2024 r.) 24 grudnia - choć sam w te dni pracuje (coroczne uchwały Zarządu KDPW o harmonogramach dnia księgowego,
                // np. nr 1000/2025 § 1 ust. 3). Sprzedaż z przedostatniej sesji roku rozlicza się więc już w styczniu.
                isDay = HolidayCalendars.IsWseSessionDay;
                cycle = tradeDate >= EuropeanT1Start ? 1 : 2;
                name = $"GPW / KDPW T+{cycle}";
                break;
            case MarketGroup.UnitedStates when tradeDate >= new DateOnly(2017, 9, 5):
                isDay = HolidayCalendars.IsUsSettlementDay;
                cycle = tradeDate >= new DateOnly(2024, 5, 28) ? 1 : 2;
                name = $"USA T+{cycle}";
                break;
            case MarketGroup.Euro when tradeDate >= new DateOnly(2014, 10, 6):
                isDay = HolidayCalendars.IsEuroSettlementDay;
                cycle = tradeDate >= EuropeanT1Start ? 1 : 2;
                name = $"rynek EUR / TARGET T+{cycle}";
                break;
            case MarketGroup.London when tradeDate >= new DateOnly(2014, 10, 6):
                isDay = HolidayCalendars.IsSterlingSettlementDay;
                cycle = tradeDate >= EuropeanT1Start ? 1 : 2;
                name = $"Londyn T+{cycle}";
                break;
            case MarketGroup.Switzerland or MarketGroup.Sweden or MarketGroup.Denmark or MarketGroup.Norway or MarketGroup.Prague
                when tradeDate >= new DateOnly(2014, 10, 6):
                (isDay, var market) = group switch
                {
                    MarketGroup.Switzerland => ((Func<DateOnly, bool>)HolidayCalendars.IsSwissSettlementDay, "Szwajcaria"),
                    MarketGroup.Sweden => (HolidayCalendars.IsSwedishSettlementDay, "Sztokholm"),
                    MarketGroup.Denmark => (HolidayCalendars.IsDanishSettlementDay, "Kopenhaga"),
                    MarketGroup.Norway => (HolidayCalendars.IsNorwegianSettlementDay, "Oslo"),
                    _ => (HolidayCalendars.IsCzechSettlementDay, "Praga"),
                };
                cycle = tradeDate >= EuropeanT1Start ? 1 : 2;
                name = $"{market} T+{cycle}";
                break;
            case MarketGroup.Canada when tradeDate >= new DateOnly(2017, 9, 5):
                isDay = HolidayCalendars.IsCanadianSettlementDay;
                cycle = tradeDate >= new DateOnly(2024, 5, 27) ? 1 : 2;
                name = $"Kanada T+{cycle}";
                break;
            default:
                return new SettlementEstimate(tradeDate, UnknownMarketDescription, false);
        }

        if (HolidayCalendars.IsWeekend(tradeDate))
        {
            return new SettlementEstimate(tradeDate, "Transakcja w dzień wolny - przyjęto datę transakcji", false);
        }

        var date = tradeDate;
        var left = cycle;
        while (left > 0)
        {
            date = date.AddDays(1);
            if (isDay(date))
            {
                left--;
            }
        }

        return new SettlementEstimate(date, $"Wyznaczono: {name}", true);
    }

    /// <summary>
    /// Ostatnia sesja w roku, której transakcje rozliczą się jeszcze w tym roku (ważne dla PIT).
    /// </summary>
    public static DateOnly LastTradeDateSettlingInYear(int year, string? exchange, string? currency)
    {
        var yearEnd = new DateOnly(year, 12, 31);
        var group = Classify(exchange, currency);
        for (var d = yearEnd; d > yearEnd.AddDays(-20); d = d.AddDays(-1))
        {
            var isSession = group == MarketGroup.Warsaw ? HolidayCalendars.IsWseSessionDay(d) : !HolidayCalendars.IsWeekend(d);
            if (!isSession)
            {
                continue;
            }

            if (Estimate(d, exchange, currency).Date <= yearEnd)
            {
                return d;
            }
        }

        return yearEnd;
    }
}
