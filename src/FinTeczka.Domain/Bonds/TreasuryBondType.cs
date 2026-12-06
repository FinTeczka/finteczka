namespace FinTeczka.Domain.Bonds;

/// <summary>Detaliczne obligacje skarbowe obsługiwane przez kalkulator.</summary>
public enum TreasuryBondType
{
    /// <summary>10-letnie, indeksowane inflacją, kapitalizacja roczna.</summary>
    Edo = 0,
    /// <summary>4-letnie, indeksowane inflacją, odsetki wypłacane co roku.</summary>
    Coi = 1,
    /// <summary>6-letnie rodzinne, indeksowane inflacją, kapitalizacja roczna.</summary>
    Ros = 2,
    /// <summary>12-letnie rodzinne, indeksowane inflacją, kapitalizacja roczna.</summary>
    Rod = 3,
    /// <summary>3-letnie stałoprocentowe, kapitalizacja roczna.</summary>
    Tos = 4,
    /// <summary>3-miesięczne stałoprocentowe, odsetki przy wykupie.</summary>
    Ots = 5,
    /// <summary>Roczne, oprocentowanie zmienne (stopa referencyjna NBP + marża), odsetki wypłacane co miesiąc.</summary>
    Ror = 6,
    /// <summary>2-letnie, oprocentowanie zmienne (stopa referencyjna NBP + marża), odsetki wypłacane co miesiąc.</summary>
    Dor = 7,
}

/// <summary>Parametry konstrukcyjne danego typu obligacji (z listów emisyjnych MF).</summary>
public sealed record TreasuryBondDefinition(
    TreasuryBondType Type,
    string Code,
    string Name,
    int PeriodCount,
    int PeriodMonths,
    bool Capitalized,
    bool InflationIndexed,
    decimal DefaultEarlyRedemptionFee)
{
    public int TotalMonths => PeriodCount * PeriodMonths;

    /// <summary>Część roku przypadająca na okres odsetkowy - oprocentowanie podaje się w skali roku (OTS: 3/12).</summary>
    public decimal PeriodYearFraction => PeriodMonths / 12m;

    public static readonly IReadOnlyDictionary<TreasuryBondType, TreasuryBondDefinition> All =
        new Dictionary<TreasuryBondType, TreasuryBondDefinition>
        {
            [TreasuryBondType.Edo] = new(TreasuryBondType.Edo, "EDO", "10-letnie emerytalne EDO", 10, 12, true, true, 3.00m),
            [TreasuryBondType.Coi] = new(TreasuryBondType.Coi, "COI", "4-letnie COI", 4, 12, false, true, 2.00m),
            [TreasuryBondType.Ros] = new(TreasuryBondType.Ros, "ROS", "6-letnie rodzinne ROS", 6, 12, true, true, 2.00m),
            [TreasuryBondType.Rod] = new(TreasuryBondType.Rod, "ROD", "12-letnie rodzinne ROD", 12, 12, true, true, 3.00m),
            [TreasuryBondType.Tos] = new(TreasuryBondType.Tos, "TOS", "3-letnie TOS", 3, 12, true, false, 1.00m),
            [TreasuryBondType.Ots] = new(TreasuryBondType.Ots, "OTS", "3-miesięczne OTS", 1, 3, true, false, 0m),
            // Po pierwszym miesiącu stopa referencyjna NBP + marża - historii stóp NBP brak, więc kolejne okresy liczone stopą pierwszego;
            // odsetki są wypłacane co miesiąc (import zapisuje je jako operacje), więc wycena to nominał i odsetki bieżącego miesiąca.
            [TreasuryBondType.Ror] = new(TreasuryBondType.Ror, "ROR", "roczne ROR", 12, 1, false, false, 0.50m),
            [TreasuryBondType.Dor] = new(TreasuryBondType.Dor, "DOR", "2-letnie DOR", 24, 1, false, false, 0.70m),
        };

    public static TreasuryBondDefinition For(TreasuryBondType type) => All[type];

    /// <summary>
    /// Opłata za przedterminowy wykup wg daty sprzedaży serii: dla emisji kupionych do 31.08.2024
    /// obowiązywały niższe stawki (EDO 2,00; COI/ROS/TOS 0,70; ROD 2,00 zł).
    /// </summary>
    public decimal EarlyRedemptionFeeFor(DateOnly saleMonth) =>
        saleMonth >= new DateOnly(2024, 9, 1)
            ? DefaultEarlyRedemptionFee
            : Type switch
            {
                TreasuryBondType.Edo or TreasuryBondType.Rod => 2.00m,
                TreasuryBondType.Coi or TreasuryBondType.Ros or TreasuryBondType.Tos => 0.70m,
                _ => DefaultEarlyRedemptionFee,
            };

    /// <summary>
    /// Opłata za przedterminowy wykup jednej obligacji pobierana z należności (listy emisyjne, karty serii na obligacjeskarbowe.pl): przy obligacjach
    /// kapitalizujących odsetki (EDO, ROS, ROD, TOS) nie więcej niż narosłe odsetki; przy obligacjach z kuponem (COI, ROR, DOR) tak tylko w pierwszym
    /// okresie odsetkowym - w kolejnych w pełnej wysokości, także gdy narosłe odsetki są niższe (wypłata poniżej nominału).
    /// </summary>
    /// <param name="feePerBond">Opłata z listu emisyjnego serii.</param>
    /// <param name="accruedPerBond">Odsetki narosłe od zakupu (z kuponem - od ostatniego kuponu).</param>
    /// <param name="period">Bieżący okres odsetkowy, od 1.</param>
    public decimal EarlyRedemptionFeeCharged(decimal feePerBond, decimal accruedPerBond, int period) =>
        Capitalized || period <= 1 ? Math.Min(feePerBond, Math.Max(0m, accruedPerBond)) : feePerBond;

    /// <summary>Rozpoznaje typ z kodu (obsługuje też aliasy z kalkulatora PHP: EDO10, ROS6, ROS12, COI4).</summary>
    public static bool TryParseCode(string? code, out TreasuryBondType type)
    {
        var c = (code ?? string.Empty).Trim().ToUpperInvariant();
        switch (c)
        {
            case "EDO" or "EDO10": type = TreasuryBondType.Edo; return true;
            case "COI" or "COI4": type = TreasuryBondType.Coi; return true;
            case "ROS" or "ROS6": type = TreasuryBondType.Ros; return true;
            case "ROD" or "ROS12": type = TreasuryBondType.Rod; return true;
            case "TOS": type = TreasuryBondType.Tos; return true;
            case "OTS": type = TreasuryBondType.Ots; return true;
            case "ROR": type = TreasuryBondType.Ror; return true;
            case "DOR": type = TreasuryBondType.Dor; return true;
            default: type = default; return false;
        }
    }
}
