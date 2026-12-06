namespace FinTeczka.Domain.Instruments;

/// <summary>Połączenie spółek: akcje spółki przejmowanej zamienione na akcje przejmującej w podanej proporcji.</summary>
/// <summary>
/// Wydzielenie spółki, które broker rozliczył gotówką zamiast wydać akcje nowej spółki (XTB). Koszt uzyskania przychodu wypłaty to część
/// kosztu nabycia akcji spółki macierzystej równa udziałowi wypłaty w jej kursie sprzed wydzielenia, a cena nabycia pozostałych akcji jest
/// korygowana współczynnikiem z dnia wydzielenia - tak, jak wykazuje to PIT-8C brokera.
/// </summary>
/// <param name="BrokerTicker">Ticker spółki macierzystej w raporcie brokera.</param>
/// <param name="PayoutPerShare">Wypłata na akcję spółki macierzystej (w walucie notowania).</param>
/// <param name="PriceBefore">Kurs zamknięcia spółki macierzystej z ostatniej sesji z prawem do akcji nowej spółki.</param>
/// <param name="RemainingCostFactor">Mnożnik ceny nabycia pozostałych akcji spółki macierzystej (korekta kursu po wydzieleniu).</param>
public sealed record KnownCashSpinOff(DateOnly Date, string BrokerTicker, decimal PayoutPerShare, decimal PriceBefore, decimal RemainingCostFactor, string Description)
{
    /// <summary>Część kosztu nabycia akcji spółki macierzystej przypisana wypłacie.</summary>
    public decimal CostShare => Math.Round(PayoutPerShare / PriceBefore, 6);
}

public sealed record KnownConversion(DateOnly Date, string OldIsin, string OldQuoteSymbol, string NewIsin, string NewQuoteSymbol, decimal Ratio, string Description);

/// <summary>
/// Znane operacje korporacyjne, których biura maklerskie nie pokazują w eksportach (np. mBank) - zamiana akcji dodawana
/// automatycznie przy imporcie, gdy w dniu połączenia na rachunku są akcje spółki przejmowanej.
/// </summary>
public static class KnownCorporateActions
{
    /// <summary>Początek identyfikatora zamiany dodanej automatycznie - jej liczba akcji wynika z parytetu, nie z wpisu użytkownika.</summary>
    public const string AutomaticConversionIdPrefix = "corp:";

    public static bool IsAutomaticConversion(string? externalId) => externalId?.StartsWith(AutomaticConversionIdPrefix, StringComparison.Ordinal) == true;

    public static readonly IReadOnlyList<KnownConversion> Conversions =
    [
        new(new DateOnly(2022, 8, 1), "PLLOTOS00025", "LTS.WA", "PLPKN0000018", "PKN.WA", 1.075m, "Połączenie Orlenu z Lotosem (1,075 akcji Orlenu za akcję Lotosu)"),
        new(new DateOnly(2022, 11, 2), "PLPGNIG00014", "PGN.WA", "PLPKN0000018", "PKN.WA", 0.0925m, "Połączenie Orlenu z PGNiG (0,0925 akcji Orlenu za akcję PGNiG)"),
    ];

    /// <summary>
    /// Wydzielenia rozliczone przez XTB gotówką. 3M → Solventum (1 akcja Solventum za 4 akcje 3M od 1.04.2024): XTB wypłaciło 16,78 USD
    /// za akcję 3M; kurs 3M z 28.03.2024 to 106,07 USD, a współczynnik korekty ceny nabycia 0,8366 - z tymi wartościami koszty zgadzają się
    /// z PIT-8C XTB za 2024 i 2025 r.
    /// </summary>
    public static readonly IReadOnlyList<KnownCashSpinOff> CashSpinOffs =
    [
        new(new DateOnly(2024, 4, 3), "MMM.US", 16.78m, 106.07m, 0.8366m, "Wydzielenie Solventum z 3M rozliczone gotówką (16,78 USD za akcję 3M)"),
    ];

    /// <summary>Znane wydzielenie rozliczone gotówką dla tickera z raportu brokera i dnia wypłaty (do 7 dni od daty wydzielenia).</summary>
    public static KnownCashSpinOff? FindCashSpinOff(string brokerTicker, DateOnly paidOn) => CashSpinOffs.FirstOrDefault(s =>
        s.BrokerTicker.Equals(brokerTicker, StringComparison.OrdinalIgnoreCase) && Math.Abs(paidOn.DayNumber - s.Date.DayNumber) <= 7);
}
