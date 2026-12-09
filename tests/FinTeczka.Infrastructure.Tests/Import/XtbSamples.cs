using FinTeczka.Application.Import;
using FinTeczka.Infrastructure.Tests.TestSupport;

namespace FinTeczka.Infrastructure.Tests.Import;

/// <summary>Raporty XLSX z xStation - dane syntetyczne o układzie zgodnym z eksportem XTB (czasy w UTC).</summary>
public static class XtbSamples
{
    public static readonly string[] CashHeader = ["Type", "Instrument", "Ticker", "Category", "Time", "Amount", "ID", "Comment", "Product", "Position ID"];

    public static readonly string[] ClosedHeader =
    [
        "Instrument", "Ticker", "Category", "Type", "Volume", "Open Price", "Open Time (UTC)", "Close Price", "Close Time (UTC)", "Product", "Profit/Loss",
        "Gross Profit", "Purchase Value", "Sale Value", "Stop Loss", "Take Profit", "Commission", "Margin", "Swap", "Rollover", "Open Conversion Rate",
        "Close Conversion Rate", "Close Origin", "Position ID", "Comment",
    ];

    public static readonly string[] OpenHeader =
    [
        "Product", "Instrument/Position", "Ticker", "Category", "Type", "Volume", "Value", "Current price", "Open price", "Open time (UTC)", "Stop Loss",
        "Take Profit", "Net Profit %", "Net Profit", "Gross Profit", "Margin", "Open Commission", "Swap", "Rollover",
    ];

    public static DateTime U(int y, int m, int d, int h = 12, int min = 0, int s = 0) => new(y, m, d, h, min, s);

    /// <summary>Surowa komórka liczbowa w XML arkusza (bez <c>t="s"</c>), np. zapis wykładniczy „1.800000002E9”.</summary>
    public readonly record struct RawNumber(string Value) : IFormattable
    {
        public string ToString(string? format, IFormatProvider? formatProvider) => Value;
    }

    /// <summary>
    /// Zmyślone konto w USD: dwa zakupy Coca-Coli w 2025 r. (pozycje 1800000001 - 12 szt. po 50 i 1800000002 - 4 szt. po 55), obie otwarte
    /// na koniec raportu 20.10.2026.
    /// </summary>
    public static ImportFile KoOlder() => new("USD_5_2025-01-01_2026-10-20.xlsx", XlsxBuilder.Build(
        ("Cash Operations", [
            .. Period("5", "Cash Operations", U(2025, 1, 1), U(2026, 10, 20, 14)),
            CashHeader,
            ["Stock purchase", "Coca-Cola", "KO.US", "STOCK", U(2025, 2, 11, 15, 30), -600m, "101", "OPEN BUY 12 @ 50.00", "My Trades", "1800000001"],
            ["Stock purchase", "Coca-Cola", "KO.US", "STOCK", U(2025, 5, 20, 14, 45), -220m, "102", "OPEN BUY 4 @ 55.00", "My Trades", "1800000002"],
            ["Total", null, null, null, null, -820m],
        ]),
        ("Open Positions", [
            ["Account number", 5.0m],
            ["Open Positions"],
            ["Data as of report generated", U(2026, 10, 20, 14)],
            OpenHeader,
            ["My Trades", "Coca-Cola", "KO.US", "STOCK", null, 16m, 1120m, null, 51.25m, null, null, null, 0m, 300m, 300m],
            ["My Trades", "1800000001", "KO.US", null, "BUY", 12m, 840m, 70m, 50m, U(2025, 2, 11, 15, 30), null, null, 0m, 240m, 240m],
            ["My Trades", "1800000002", "KO.US", null, "BUY", 4m, 280m, 70m, 55m, U(2025, 5, 20, 14, 45), null, null, 0m, 60m, 60m],
        ])));

    /// <summary>
    /// Zmyślony raport tego konta za 1.10-30.11.2026: sprzedaż całej pozycji 1800000002 i 7 z 12 akcji pozycji 1800000001. W arkuszu
    /// Closed Positions numery pozycji są komórkami liczbowymi („… .0” i zapis wykładniczy), w pozostałych - tekstem.
    /// </summary>
    public static ImportFile KoNewer() => new("USD_5_2026-10-01_2026-11-30.xlsx", XlsxBuilder.Build(
        ("Cash Operations", [
            .. Period("5", "Cash Operations", U(2026, 10, 1, 22), U(2026, 11, 30, 22)),
            CashHeader,
            ["Stock sell", "Coca-Cola", "KO.US", "STOCK", U(2026, 10, 28, 15), 280m, "201", "CLOSE BUY KO.US 4 @ 70.00", "My Trades", "1800000002"],
            ["Stock sell", "Coca-Cola", "KO.US", "STOCK", U(2026, 11, 5, 16), 504m, "202", "CLOSE BUY KO.US 7 @ 72.00", "My Trades", "1800000001"],
            ["Total", null, null, null, null, 784m],
        ]),
        ("Closed Positions", [
            .. Period("5", "Closed Positions", U(2026, 10, 1, 22), U(2026, 11, 30, 22)),
            ClosedHeader,
            ["Coca-Cola", "KO.US", "STOCK", "BUY", 7m, 50m, U(2025, 2, 11, 15, 30), 72m, U(2026, 11, 5, 16), "My Trades", 154m, 154m, 350m, 504m, null, null, 0m, null, 0m, 0m,
                null, null, "Android", 1800000001.0m, null],
            ["Coca-Cola", "KO.US", "STOCK", "BUY", 4m, 55m, U(2025, 5, 20, 14, 45), 70m, U(2026, 10, 28, 15), "My Trades", 60m, 60m, 220m, 280m, null, null, 0m, null, 0m, 0m,
                null, null, "Android", new RawNumber("1.800000002E9"), null],
        ]),
        ("Open Positions", [
            ["Account number", "5"],
            ["Open Positions"],
            ["Data as of report generated", U(2026, 11, 30, 22)],
            OpenHeader,
            ["My Trades", "Coca-Cola", "KO.US", "STOCK", null, 5m, 365m, null, 50m, null, null, null, 0m, 115m, 115m],
            ["My Trades", "1800000001", "KO.US", null, "BUY", 5m, 365m, 73m, 50m, U(2025, 2, 11, 15, 30), null, null, 0m, 115m, 115m],
        ])));

    /// <summary>
    /// Dwa zmyślone raporty USD o nachodzących okresach (1-20.06.2027 i 10-30.06.2027): zakup 3 akcji Coca-Coli z 15.06 jest w obu,
    /// zakup 2 akcji z 25.06 tylko w nowszym; na koniec 5 akcji w dwóch pozycjach.
    /// </summary>
    public static ImportFile[] KoOverlapping()
    {
        object?[] first = ["Stock purchase", "Coca-Cola", "KO.US", "STOCK", U(2027, 6, 15, 15), -180m, "1101", "OPEN BUY KO.US 3 @ 60.00", "My Trades", "9101"];
        object?[] second = ["Stock purchase", "Coca-Cola", "KO.US", "STOCK", U(2027, 6, 25, 15), -122m, "1102", "OPEN BUY KO.US 2 @ 61.00", "My Trades", "9102"];
        object?[] open1 = ["My Trades", "9101", "KO.US", null, "BUY", 3m, 186m, 62m, 60m, U(2027, 6, 15, 15), null, null, 0m, 6m, 6m];
        object?[] open2 = ["My Trades", "9102", "KO.US", null, "BUY", 2m, 124m, 62m, 61m, U(2027, 6, 25, 15), null, null, 0m, 2m, 2m];
        return
        [
            new("USD_5_2027-06-01_2027-06-20.xlsx", XlsxBuilder.Build(
                ("Cash Operations", [.. Period("5", "Cash Operations", U(2027, 6, 1), U(2027, 6, 20, 20)), CashHeader, first, ["Total", null, null, null, null, -180m]]),
                ("Open Positions", [
                    ["Account number", "5"], ["Open Positions"], ["Data as of report generated", U(2027, 6, 20, 20)], OpenHeader,
                    ["My Trades", "Coca-Cola", "KO.US", "STOCK", null, 3m, 186m, null, 60m, null, null, null, 0m, 6m, 6m], open1,
                ]))),
            new("USD_5_2027-06-10_2027-06-30.xlsx", XlsxBuilder.Build(
                ("Cash Operations", [.. Period("5", "Cash Operations", U(2027, 6, 10), U(2027, 6, 30, 20)), CashHeader, first, second, ["Total", null, null, null, null, -302m]]),
                ("Open Positions", [
                    ["Account number", "5"], ["Open Positions"], ["Data as of report generated", U(2027, 6, 30, 20)], OpenHeader,
                    ["My Trades", "Coca-Cola", "KO.US", "STOCK", null, 5m, 310m, null, 60.4m, null, null, null, 0m, 8m, 8m], open1, open2,
                ]))),
        ];
    }

    /// <summary>Zmyślony raport PLN, w którym wpłata i wypłata mają ten sam identyfikator operacji (1601).</summary>
    public static ImportFile PlnSharedIdentifier() => new("PLN_5_2027-04-01_2027-04-30.xlsx", XlsxBuilder.Build(
        ("Cash Operations", [
            .. Period("5", "Cash Operations", U(2027, 4, 1), U(2027, 4, 30, 20)),
            CashHeader,
            ["Deposit", null, null, null, U(2027, 4, 12, 10), 100m, "1601", "Deposit via blik", "My Trades", null],
            ["Withdrawal", null, null, null, U(2027, 4, 20, 10), -5m, "1601", "Withdrawal", "My Trades", null],
            ["Total", null, null, null, null, 95m],
        ])));

    /// <summary>Zmyślony raport USD: swap i wynik zamknięcia jednej pozycji CFD z tym samym identyfikatorem operacji (1802).</summary>
    public static ImportFile CfdSharedIdentifier() => new("USD_5_2027-06-01_2027-06-30.xlsx", XlsxBuilder.Build(
        ("Cash Operations", [
            .. Period("5", "Cash Operations", U(2027, 6, 1), U(2027, 6, 30, 20)),
            CashHeader,
            ["Swap", "OIL", "OIL", "CFD", U(2027, 6, 24, 22), -0.40m, "1802", "Swap of position #9401", "My Trades", "9401"],
            ["Close trade", "OIL", "OIL", "CFD", U(2027, 6, 25, 13), 3.50m, "1802", "Profit of position #9401", "My Trades", "9401"],
            ["Total", null, null, null, null, 3.10m],
        ])));

    /// <summary>Operacja gotówkowa opcji na akcje Intela (zmyślona): opis kontraktu jest tylko w komentarzu, numer pozycji zwykle pusty.</summary>
    public static object?[] Option(string type, DateTime time, decimal amount, string id, string contract, string position = "") =>
        [type, "Intel", "INTC.US", "OPTION", time, amount, id, $"option_instrument: {contract}", "My Trades", position];

    /// <summary>Wiersz Closed Positions opcji: wolumen w kontraktach, wynik po kosztach i przed nimi, prowizja, numer pozycji (tekst albo liczba).</summary>
    public static object?[] OptionClosed(string type, decimal volume, decimal open, DateTime openTime, decimal close, DateTime closeTime, decimal profit, decimal gross,
        decimal commission, string origin, object position, string comment) =>
        ["Intel", "INTC.US", "OPTION", type, volume, open, openTime, close, closeTime, "My Trades", profit, gross, null, null, null, null, commission, null, null, null,
            0m, 0m, origin, position, comment];

    /// <summary>Wiersz podsumowania opcji w Open Positions - ten sam ticker co akcje waloru bazowego, kategoria OPTION.</summary>
    public static object?[] OptionSummary(decimal volume, decimal value, decimal open) =>
        ["My Trades", "Intel", "INTC.US", "OPTION", null, volume, value, null, open, null, null, null, 0m, 0m, 0m];

    /// <summary>Wiersz pozycji opcyjnej w Open Positions (bez kategorii - niesie ją podsumowanie).</summary>
    public static object?[] OptionOpen(string position, string type, decimal volume, decimal value, decimal current, decimal open, DateTime openTime, decimal gross) =>
        ["My Trades", position, "INTC.US", null, type, volume, value, current, open, openTime, null, null, 0m, gross, gross];

    private const string IntcCall = "INTC.US_270115_C_42.5";

    /// <summary>Akcje Intela w Open Positions: 6 szt. z pozycji 900100200300403 kupionej przed okresem raportów.</summary>
    private static object?[][] IntcShares =>
    [
        ["My Trades", "Intel", "INTC.US", "STOCK", null, 6m, 252m, null, 40m, null, null, null, 5m, 12m, 12m],
        ["My Trades", "900100200300403", "INTC.US", null, "BUY", 6m, 252m, 42m, 40m, U(2026, 12, 1, 14), null, null, 5m, 12m, 12m],
    ];

    /// <summary>Wygaśnięcie zmyślonej opcji kupna Intela bez wartości: cena 0, zamknięcie przez brokera, numer pozycji jako liczba.</summary>
    private static object?[] IntcExpiry =>
        OptionClosed("BUY", 0.03m, 0.70m, U(2027, 1, 12, 15, 30, 11), 0m, U(2027, 1, 15, 21, 10, 3), -2.10m, -2.10m, 0m, "Manager", 900100200300402.0m, "Exercise");

    /// <summary>Zmyślony raport 10-16.01.2027: zakup 0,03 kontraktu opcji kupna Intela (premia 2,10 USD) i jej wygaśnięcie bez wartości.</summary>
    public static ImportFile IntcOptionWholeLife() => new("USD_5_2027-01-10_2027-01-16.xlsx", XlsxBuilder.Build(
        ("Cash Operations", [
            .. Period("5", "Cash Operations", U(2027, 1, 10, 23), U(2027, 1, 16, 9)),
            CashHeader,
            Option("Option BTO raw premium", U(2027, 1, 12, 15, 30, 12), -2.10m, "900100200300401", IntcCall),
            ["Total", null, null, null, null, -2.10m],
        ]),
        ("Closed Positions", [
            .. Period("5", "Closed Positions", U(2027, 1, 10, 23), U(2027, 1, 16, 9)),
            ClosedHeader,
            IntcExpiry,
            ["Profit/loss", null, null, null, null, null, null, null, null, null, -2.10m, -2.10m],
        ]),
        ("Open Positions", [["Account number", "5"], ["Open Positions"], ["Data as of report generated", U(2027, 1, 16, 9)], OpenHeader, .. IntcShares])));

    /// <summary>Ten sam zakup opcji w raporcie 10-13.01.2027: pozycja jest jeszcze otwarta (w Open Positions pod tickerem akcji).</summary>
    public static ImportFile IntcOptionOpened() => new("USD_5_2027-01-10_2027-01-13.xlsx", XlsxBuilder.Build(
        ("Cash Operations", [
            .. Period("5", "Cash Operations", U(2027, 1, 10, 23), U(2027, 1, 13, 9)),
            CashHeader,
            Option("Option BTO raw premium", U(2027, 1, 12, 15, 30, 12), -2.10m, "900100200300401", IntcCall),
            ["Total", null, null, null, null, -2.10m],
        ]),
        ("Open Positions", [
            ["Account number", "5"], ["Open Positions"], ["Data as of report generated", U(2027, 1, 13, 9)], OpenHeader, .. IntcShares,
            OptionSummary(0.03m, 2.40m, 0.70m),
            OptionOpen("900100200300402", "BUY", 0.03m, 2.40m, 0.80m, 0.70m, U(2027, 1, 12, 15, 30, 11), 0.30m),
        ])));

    /// <summary>
    /// Następny raport (13-16.01.2027): opcja wygasła bez wartości. Nie ma operacji gotówkowej ani opisu kontraktu - tylko wiersz
    /// Closed Positions z tickerem akcji i numerem pozycji.
    /// </summary>
    public static ImportFile IntcOptionExpired() => new("USD_5_2027-01-13_2027-01-16.xlsx", XlsxBuilder.Build(
        ("Cash Operations", [.. Period("5", "Cash Operations", U(2027, 1, 13, 9), U(2027, 1, 16, 9)), CashHeader, ["Total", null, null, null, null, 0m]]),
        ("Closed Positions", [.. Period("5", "Closed Positions", U(2027, 1, 13, 9), U(2027, 1, 16, 9)), ClosedHeader, IntcExpiry]),
        ("Open Positions", [["Account number", "5"], ["Open Positions"], ["Data as of report generated", U(2027, 1, 16, 9)], OpenHeader, .. IntcShares])));

    public static object?[][] Period(string account, string title, DateTime from, DateTime to) =>
        [["Account number", account], [title], ["Date from (UTC)", from], ["Date to (UTC)", to]];

    public static object?[] Pkn(string type, DateTime time, decimal amount, string id, string comment, string? position) =>
        [type, "Orlen", "PKN.PL", "STOCK", time, amount, id, comment, "My Trades", position];

    public static object?[] PknClosed(decimal volume, decimal open, DateTime openTime, decimal close, DateTime closeTime, string position) =>
        ["Orlen", "PKN.PL", "STOCK", "BUY", volume, open, openTime, close, closeTime, "My Trades", null, null, volume * open, volume * close, null, null, 0, null, 0, 0,
            null, null, "Web", position, null];

    public static object?[] PknOpen(string position, decimal volume, decimal open, DateTime openTime) =>
        ["My Trades", position, "PKN.PL", null, "BUY", volume, volume * 60, 60, open, openTime, null, null, 0, volume * (60 - open), volume * (60 - open)];

    /// <summary>Otwarte pozycje PKN (90 szt.) - raporty wygenerowane tego samego dnia mają ten sam arkusz.</summary>
    public static (string, object?[][]) PknOpenPositions(DateTime generated) => ("Open Positions", [
        ["Account number", "7"], ["Open Positions"], ["Data as of report generated", generated],
        OpenHeader,
        ["My Trades", "Orlen", "PKN.PL", "STOCK", null, 90, 5400, null, 50, null, null, null, 0, 0, 0],
        PknOpen("235", 10, 45.15m, U(2023, 1, 10)), PknOpen("236", 10, 45.87m, U(2023, 1, 11)), PknOpen("237", 10, 47.04m, U(2023, 1, 12)),
        PknOpen("238", 10, 52.34m, U(2024, 2, 1)), PknOpen("339", 25, 49.60m, U(2024, 2, 2)), PknOpen("340", 25, 50.20m, U(2024, 2, 3)),
    ]);

    /// <summary>
    /// Czerwiec 2026: dwie pozycje PKN (701 po 100 zł, 702 po 120 zł) i sprzedaż młodszej 702 - od 29.05.2026 XTB pozwala wybrać pozycję
    /// do sprzedaży zamiast najstarszej.
    /// </summary>
    /// <summary>
    /// Zmyślone konto w USD: 4 akcje 3M kupione w 2023 r. (pozycja 80), wydzielenie Solventum rozliczone gotówką 3.04.2024
    /// (16,78 USD za akcję) i sprzedaż wszystkich akcji w 2025 r.
    /// </summary>
    public static ImportFile MmmCashSpinOff() => new("USD_7_2023-05-01_2025-01-31.xlsx", XlsxBuilder.Build(
        ("Cash Operations", [
            .. Period("7", "Cash Operations", U(2023, 4, 30, 22), U(2025, 1, 31, 21)),
            CashHeader,
            ["Deposit", null, null, null, U(2023, 5, 8, 8), 2000, "901", "Deposit via blik", "My Trades", null],
            ["Stock purchase", "3M", "MMM.US", "STOCK", U(2023, 5, 10, 15), -400, "902", "OPEN BUY 4 @ 100.00", "My Trades", "80"],
            ["Spinoff", "3M", "MMM.US", "STOCK", U(2024, 4, 3, 14, 0, 4), 67.12m, "903", "MMM.US USD 16.7800/ SHR", "My Trades", "80"],
            ["Stock sell", "3M", "MMM.US", "STOCK", U(2025, 1, 22, 15), 600, "904", "CLOSE BUY 4 @ 150.00", "My Trades", "80"],
            ["Total", null, null, null, null, 2267.12m],
        ])));

    public static ImportFile PknChosenPosition() => new("PLN_5_2026-06-01_2026-06-30.xlsx", XlsxBuilder.Build(
        ("Cash Operations", [
            .. Period("5", "Cash Operations", U(2026, 5, 31, 22), U(2026, 6, 30, 21)),
            CashHeader,
            ["Deposit", null, null, null, U(2026, 6, 1, 8), 5000, "801", "Deposit via blik", "My Trades", null],
            Pkn("Stock purchase", U(2026, 6, 2, 9), -1000, "802", "OPEN BUY 10 @ 100.00", "701"),
            Pkn("Stock purchase", U(2026, 6, 9, 9), -1200, "803", "OPEN BUY 10 @ 120.00", "702"),
            Pkn("Stock sell", U(2026, 6, 16, 9), 1300, "804", "CLOSE BUY 10 @ 130.00", "702"),
            ["Total", null, null, null, null, 4100],
        ]),
        ("Closed Positions", [
            .. Period("5", "Closed Positions", U(2026, 5, 31, 22), U(2026, 6, 30, 21)),
            ClosedHeader,
            PknClosed(10, 120, U(2026, 6, 9, 9), 130, U(2026, 6, 16, 9), "702"),
        ]),
        ("Open Positions", [
            ["Account number", "5"], ["Open Positions"], ["Data as of report generated", U(2026, 6, 30, 21)],
            OpenHeader,
            ["My Trades", "Orlen", "PKN.PL", "STOCK", null, 10, 600, null, 100, null, null, null, 0, 0, 0],
            PknOpen("701", 10, 100, U(2026, 6, 2, 9)),
        ])));

    /// <summary>Rok 2023: trzy zakupy po 10 szt., pozycja 20 szt. kupiona i zamknięta w dwóch częściach (16/20 + 4/20), pozycja 15 szt.</summary>
    public static ImportFile Pkn2023() => new("PLN_7_2023-01-01_2023-12-31.xlsx", XlsxBuilder.Build(
        ("Cash Operations", [
            .. Period("7", "Cash Operations", U(2022, 12, 31, 23), U(2023, 12, 31, 23)),
            CashHeader,
            ["Deposit", null, null, null, U(2023, 1, 2), 20000, "1", "Deposit", "My Trades", null],
            Pkn("Stock purchase", U(2023, 1, 10), -451.5m, "2", "OPEN BUY 10 @ 45.150", "235"),
            Pkn("Stock purchase", U(2023, 1, 11), -458.7m, "3", "OPEN BUY 10 @ 45.870", "236"),
            Pkn("Stock purchase", U(2023, 1, 12), -470.4m, "4", "OPEN BUY 10 @ 47.040", "237"),
            Pkn("Stock purchase", U(2023, 3, 1), -918.4m, "5", "OPEN BUY 16/20 @ 57.40", "240"),
            Pkn("Stock purchase", U(2023, 3, 1), -229.6m, "6", "OPEN BUY 4/20 @ 57.40", "240"),
            Pkn("Stock sell", U(2023, 4, 3), 952m, "7", "CLOSE BUY 16/20 @ 59.50", "240"),
            Pkn("Stock sell", U(2023, 4, 3), 238m, "8", "CLOSE BUY 4/20 @ 59.50", "240"),
            Pkn("Stock purchase", U(2023, 5, 2), -921m, "9", "OPEN BUY 15 @ 61.40", "241"),
            Pkn("Stock sell", U(2023, 6, 1), 946.5m, "10", "CLOSE BUY 15 @ 63.10", "241"),
            ["Total", null, null, null, null, 18686.9m],
        ]),
        ("Closed Positions", [
            .. Period("7", "Closed Positions", U(2022, 12, 31, 23), U(2023, 12, 31, 23)),
            ClosedHeader,
            PknClosed(16, 57.40m, U(2023, 3, 1), 59.50m, U(2023, 4, 3), "240"),
            PknClosed(4, 57.40m, U(2023, 3, 1), 59.50m, U(2023, 4, 3), "240"),
            PknClosed(15, 61.40m, U(2023, 5, 2), 63.10m, U(2023, 6, 1), "241"),
        ]),
        PknOpenPositions(U(2024, 12, 31, 23))));

    /// <summary>Rok 2024: trzy zakupy, pozycja 28 szt. zamknięta w dwóch częściach, zakup anulowany korektą, korekta dywidendy i zwrot podatku.</summary>
    public static ImportFile Pkn2024() => new("PLN_7_2024-01-01_2024-12-31.xlsx", XlsxBuilder.Build(
        ("Cash Operations", [
            .. Period("7", "Cash Operations", U(2023, 12, 31, 23), U(2024, 12, 31, 23)),
            CashHeader,
            Pkn("Stock purchase", U(2024, 2, 1), -523.4m, "20", "OPEN BUY 10 @ 52.340", "238"),
            Pkn("Stock purchase", U(2024, 2, 2), -1240m, "21", "OPEN BUY 25 @ 49.60", "339"),
            Pkn("Stock purchase", U(2024, 2, 3), -1255m, "22", "OPEN BUY 25 @ 50.20", "340"),
            Pkn("Stock purchase", U(2024, 3, 1), -1862m, "23", "OPEN BUY 28 @ 66.50", "250"),
            Pkn("Stock sell", U(2024, 4, 2), 1260m, "24", "CLOSE BUY 18/28 @ 70.00", "250"),
            Pkn("Stock sell", U(2024, 4, 2), 700m, "25", "CLOSE BUY 10/28 @ 70.00", "250"),
            Pkn("Stock purchase", U(2024, 5, 6), -480m, "26", "OPEN BUY 8 @ 60.00", "260"),
            Pkn("Stock purchase", U(2024, 5, 6, 12, 5), 480m, "27", "OPEN BUY 8 @ 60.00", "260"), // korekta - anulowanie zakupu
            Pkn("Dividend", U(2024, 7, 1), 100m, "28", "PKN.PL PLN 1.0/ SHR", null),
            Pkn("Dividend", U(2024, 7, 2), -100m, "29", "PKN.PL PLN 1.0/ SHR", null),
            Pkn("Dividend", U(2024, 7, 3), 95m, "30", "PKN.PL PLN 0.95/ SHR", null),
            Pkn("Withholding tax", U(2024, 7, 3, 12, 0, 5), -18.05m, "31", "PKN.PL PLN WHT 19%", null),
            Pkn("Withholding tax", U(2024, 8, 1), 5m, "32", "PKN.PL PLN WHT refund", null),
            ["Total", null, null, null, null, -2838.45m],
        ]),
        ("Closed Positions", [
            .. Period("7", "Closed Positions", U(2023, 12, 31, 23), U(2024, 12, 31, 23)),
            ClosedHeader,
            PknClosed(18, 66.50m, U(2024, 3, 1), 70.00m, U(2024, 4, 2), "250"),
            PknClosed(10, 66.50m, U(2024, 3, 1), 70.00m, U(2024, 4, 2), "250"),
        ]),
        PknOpenPositions(U(2024, 12, 31, 23))));

    /// <summary>Trzy raporty jednego konta XTB (PLN, EUR z Planem Inwestycyjnym, USD) - do testu mapowania subkont i paczki ZIP.</summary>
    public static (ImportFile Pln, ImportFile Eur, ImportFile Usd) MultiCurrencyWithPlan()
    {
        var d1 = U(2025, 5, 15, 9, 0, 0);
        var d2 = U(2025, 5, 15, 10, 0, 0);
        var pln = new ImportFile("100001/PLN_100001_2025-05-01_2025-05-15.xlsx", XlsxBuilder.Build(("Cash Operations", [
            .. Period("100001", "Cash Operations", d1, d2),
            CashHeader,
            ["Deposit", null, null, null, d1, 1000m, "101", "Wpłata", "My Trades", null],
            ["Stock purchase", "PKN Orlen", "PKN.PL", "STOCK", d2, -500m, "102", "OPEN BUY PKN.PL 10 @ 50", "My Trades", "1001"],
            ["Total", null, null, null, null, 500m],
        ])));
        var eur = new ImportFile("100002/EUR_100002_2025-05-01_2025-05-15.xlsx", XlsxBuilder.Build(("Cash Operations", [
            .. Period("100002", "Cash Operations", d1, d2),
            CashHeader,
            ["Deposit", null, null, null, d1, 200m, "201", "Wpłata", "My Trades", null],
            ["Subaccount transfer", null, null, null, d2, -100m, "202", "Transfer from 100002 to 900001", "My Trades", null],
            ["Subaccount transfer", null, null, null, d2, 100m, "203", "Transfer from 100002 to 900001", "Investment Plans", null],
            ["Stock purchase", "Demo Global ETF", "DEMO.DE", "ETF", d2, -60m, "204", "OPEN BUY DEMO.DE 4 @ 15", "Investment Plans", "2001"],
            ["Total", null, null, null, null, 140m],
        ])));
        var usd = new ImportFile("100003/USD_100003_2025-05-01_2025-05-15.xlsx", XlsxBuilder.Build(("Cash Operations", [
            .. Period("100003", "Cash Operations", d1, d2),
            CashHeader,
            ["Deposit", null, null, null, d1, 300m, "301", "Wpłata", "My Trades", null],
            ["Stock purchase", "Apple", "AAPL.US", "STOCK", d2, -200m, "302", "OPEN BUY AAPL.US 1 @ 200", "My Trades", "3001"],
            ["Total", null, null, null, null, 100m],
        ])));
        return (pln, eur, usd);
    }
}
