using FinTeczka.Domain.Common;

namespace FinTeczka.Domain.Bonds;

/// <summary>
/// Wycena detalicznych obligacji skarbowych - port kalkulatora calculate-polish-bond-interest.php.
/// </summary>
/// <remarks>
/// Podstawa: listy emisyjne MF (zał. 1 - stopa r = i + m; zał. 3 - wartość w dniu "d":
/// WPk = N * Π(1+ri) * (1 + rk*ak/ACT)).
/// <list type="bullet">
/// <item>odsetki naliczane od DNIA ZAKUPU (nie od 1. dnia miesiąca emisji),</item>
/// <item>"i" to CPI r/r ogłaszany przez GUS w miesiącu poprzedzającym pierwszy miesiąc okresu
/// odsetkowego, czyli CPI za miesiąc (start okresu - 2 miesiące),</item>
/// <item>i &lt; 0 =&gt; i = 0 (deflacja),</item>
/// <item>ak = liczba dni od początku okresu (włącznie) do dnia d (wyłącznie),</item>
/// <item>ACT = rzeczywista liczba dni w okresie odsetkowym,</item>
/// <item>stopy są roczne - za okres krótszy niż rok (OTS, 3 miesiące) odsetki wynoszą r * 3/12,</item>
/// <item>rocznica 29 lutego przypada na ostatni dzień lutego.</item>
/// </list>
/// Wzór odtwarza co do grosza oficjalne tabele odsetkowe MF.
/// </remarks>
public static class TreasuryBondCalculator
{
    public const decimal BelkaTaxRate = 0.19m;

    public static DateOnly MaturityDate(TreasuryBondType type, DateOnly purchaseDate)
    {
        var def = TreasuryBondDefinition.For(type);
        return Anniversary(purchaseDate, def.PeriodCount, def.PeriodMonths);
    }

    /// <summary>Okresy odsetkowe, które rozpoczęły się najpóźniej w dniu <paramref name="asOf"/>.</summary>
    public static IReadOnlyList<BondInterestPeriod> GetPeriods(TreasuryBondParameters p, DateOnly purchaseDate,
        DateOnly asOf, CpiTable cpi, ICollection<string>? warnings = null)
    {
        var def = TreasuryBondDefinition.For(p.Type);
        var periods = new List<BondInterestPeriod>(def.PeriodCount);
        for (var k = 1; k <= def.PeriodCount; k++)
        {
            var start = Anniversary(purchaseDate, k - 1, def.PeriodMonths);
            if (start > asOf)
            {
                break;
            }

            periods.Add(BuildPeriod(p, def, purchaseDate, k, cpi, warnings, allowEstimate: true)!);
        }

        return periods;
    }

    /// <summary>Wycena jednej obligacji na dzień <paramref name="asOf"/>.</summary>
    public static BondValuation Value(TreasuryBondParameters p, DateOnly purchaseDate, DateOnly asOf, CpiTable cpi)
    {
        ArgumentNullException.ThrowIfNull(p);
        ArgumentNullException.ThrowIfNull(cpi);
        if (p.Nominal <= 0)
        {
            throw new DomainException("Wartość nominalna obligacji musi być dodatnia.");
        }

        if (p.FirstPeriodRate <= 0)
        {
            throw new DomainException("Brak lub nieprawidłowe oprocentowanie pierwszego okresu odsetkowego.");
        }

        var def = TreasuryBondDefinition.For(p.Type);
        var maturity = MaturityDate(p.Type, purchaseDate);
        var warnings = new List<string>();

        if (asOf < purchaseDate)
        {
            return new BondValuation(p.Type, asOf, purchaseDate, maturity, p.Nominal, p.Nominal, 0m, 0, 0m, false, [], [], warnings);
        }

        var periods = GetPeriods(p, purchaseDate, asOf, cpi, warnings);
        var coupons = new List<BondCoupon>();
        var factor = 1m;

        foreach (var period in periods)
        {
            var periodBase = def.Capitalized ? p.Nominal * factor : p.Nominal;
            if (asOf < period.End)
            {
                var value = ValueInPeriod(periodBase, period, def, asOf.DayNumber - period.Start.DayNumber);
                var (nextStart, nextRate) = NextPeriodInfo(p, def, purchaseDate, period.Number, cpi);
                return new BondValuation(p.Type, asOf, purchaseDate, maturity, p.Nominal, value, value - p.Nominal,
                    period.Number, period.RatePercent, false, periods, coupons, warnings, nextStart, nextRate);
            }

            factor *= 1m + PeriodRate(period, def);
            if (!def.Capitalized)
            {
                coupons.Add(new BondCoupon(period.Number, period.End, MoneyMath.Round2(p.Nominal * PeriodRate(period, def))));
            }
        }

        // Dzień wykupu lub później: pełna wartość wierzytelności (zał. 2 listu emisyjnego).
        var final = def.Capitalized ? MoneyMath.Round2(p.Nominal * factor) : p.Nominal;
        var last = periods.Count > 0 ? periods[^1] : null;
        return new BondValuation(p.Type, asOf, purchaseDate, maturity, p.Nominal, final, final - p.Nominal,
            last?.Number ?? 0, last?.RatePercent ?? 0m, true, periods, coupons, warnings);
    }

    /// <summary>
    /// Dzienny szereg wartości jednej obligacji (jak w feedzie PHP dla Portfolio Performance).
    /// </summary>
    public static IReadOnlyList<(DateOnly Date, decimal Value)> DailySeries(TreasuryBondParameters p, DateOnly purchaseDate,
        DateOnly to, CpiTable cpi, DateOnly? from = null)
    {
        var def = TreasuryBondDefinition.For(p.Type);
        var periods = GetPeriods(p, purchaseDate, to, cpi);
        var result = new List<(DateOnly, decimal)>();
        var factor = 1m;
        foreach (var period in periods)
        {
            var periodBase = def.Capitalized ? p.Nominal * factor : p.Nominal;
            for (var a = 0; a < period.Days; a++)
            {
                var d = period.Start.AddDays(a);
                if (d > to)
                {
                    break;
                }

                if (from is null || d >= from)
                {
                    result.Add((d, ValueInPeriod(periodBase, period, def, a)));
                }
            }

            factor *= 1m + PeriodRate(period, def);
        }

        var maturity = MaturityDate(p.Type, purchaseDate);
        if (maturity <= to && periods.Count == def.PeriodCount && (from is null || maturity >= from))
        {
            result.Add((maturity, def.Capitalized ? MoneyMath.Round2(p.Nominal * factor) : p.Nominal));
        }

        return result;
    }

    /// <summary>
    /// Wartości jednej obligacji w wybranych dniach - te same co w <see cref="DailySeries"/>, ale bez liczenia każdego dnia po drodze
    /// (wykres wielu partii przez wiele lat to kilkaset dni z kilku tysięcy). Dzień sprzed zakupu albo po wykupie - null.
    /// </summary>
    /// <param name="dates">Dni w kolejności rosnącej.</param>
    public static IReadOnlyList<decimal?> ValuesAt(TreasuryBondParameters p, DateOnly purchaseDate, IReadOnlyList<DateOnly> dates, CpiTable cpi)
    {
        ArgumentNullException.ThrowIfNull(dates);
        var def = TreasuryBondDefinition.For(p.Type);
        var maturity = MaturityDate(p.Type, purchaseDate);
        var periods = GetPeriods(p, purchaseDate, maturity, cpi);
        var result = new decimal?[dates.Count];
        var (index, factor) = (0, 1m);
        for (var i = 0; i < dates.Count; i++)
        {
            var d = dates[i];
            if (i > 0 && d < dates[i - 1])
            {
                throw new ArgumentException("Dni muszą być podane w kolejności rosnącej.", nameof(dates));
            }

            if (d < purchaseDate || d > maturity)
            {
                continue;
            }

            // Okres, w którym leży dzień: kolejne daty tylko rosną, więc okresy przechodzi się raz.
            while (index < periods.Count && d >= periods[index].End)
            {
                factor *= 1m + PeriodRate(periods[index], def);
                index++;
            }

            result[i] = index < periods.Count
                ? ValueInPeriod(def.Capitalized ? p.Nominal * factor : p.Nominal, periods[index], def, d.DayNumber - periods[index].Start.DayNumber)
                : def.Capitalized ? MoneyMath.Round2(p.Nominal * factor) : p.Nominal; // dzień wykupu - pełna wartość wierzytelności
        }

        return result;
    }

    /// <summary>Wartość obligacji w dniu okresu odsetkowego: WPk = podstawa * (1 + rk * ak / ACT), do grosza (zał. 3 listu emisyjnego).</summary>
    private static decimal ValueInPeriod(decimal periodBase, BondInterestPeriod period, TreasuryBondDefinition def, int elapsedDays) =>
        MoneyMath.Round2(periodBase * (1m + PeriodRate(period, def) * elapsedDays / period.Days));

    /// <summary>
    /// Wykup pakietu obligacji na dzień wyceny: przedterminowy (z opłatą wg <see cref="TreasuryBondDefinition.EarlyRedemptionFeeCharged"/>)
    /// albo w terminie. Podatek Belki 19% od odsetek pomniejszonych o opłatę, liczony do grosza.
    /// </summary>
    /// <param name="purchasePrice">Cena zakupu jednej obligacji (100 zł lub np. 99,90 zł przy zamianie).</param>
    /// <param name="taxed">
    /// Fałsz dla obligacji na rachunku zwolnionym z podatku od zysków (IKE-Obligacje i inne rachunki poza PIT-38 -
    /// <see cref="Accounts.BrokerKindExtensions.IsTaxable(Accounts.AccountWrapper)"/>): odsetek nie pomniejsza podatek, bo dochody z oszczędzania
    /// na takim rachunku są zwolnione (IKE: art. 21 ust. 1 pkt 58a ustawy o PIT) - wykup trafia na rachunek w całości.
    /// </param>
    public static BondRedemptionQuote QuoteRedemption(BondValuation valuation, decimal quantity, decimal purchasePrice,
        decimal earlyRedemptionFeePerBond, bool taxed = true)
    {
        ArgumentNullException.ThrowIfNull(valuation);
        var isEarly = !valuation.IsMatured;
        var accrued = Math.Max(0m, valuation.Value - valuation.Nominal);
        var feePerBond = isEarly ? TreasuryBondDefinition.For(valuation.Type).EarlyRedemptionFeeCharged(earlyRedemptionFeePerBond, accrued, valuation.CurrentPeriod) : 0m;
        var interestPerBond = valuation.Value - purchasePrice;
        var gross = MoneyMath.Round2(valuation.Value * quantity);
        var fee = MoneyMath.Round2(feePerBond * quantity);
        var interest = MoneyMath.Round2(interestPerBond * quantity);
        var taxable = taxed ? Math.Max(0m, interest - fee) : 0m;
        var tax = MoneyMath.Round2(taxable * BelkaTaxRate);
        return new BondRedemptionQuote(quantity, gross, interest, fee, taxable, tax, gross - fee - tax, isEarly);
    }

    /// <summary>Rocznica zakupu - dzień przycinany do ostatniego dnia miesiąca (29.02 => 28.02).</summary>
    public static DateOnly Anniversary(DateOnly baseDate, int periods, int periodMonths = 12) =>
        baseDate.AddMonths(periods * periodMonths);

    /// <summary>Odsetki za cały okres jako ułamek: stopa roczna razy część roku (dla okresów rocznych bez zmian, OTS: r * 3/12).</summary>
    private static decimal PeriodRate(BondInterestPeriod period, TreasuryBondDefinition def) =>
        period.RatePercent / 100m * def.PeriodYearFraction;

    private static BondInterestPeriod? BuildPeriod(TreasuryBondParameters p, TreasuryBondDefinition def, DateOnly purchaseDate,
        int k, CpiTable cpi, ICollection<string>? warnings, bool allowEstimate)
    {
        var start = Anniversary(purchaseDate, k - 1, def.PeriodMonths);
        var end = Anniversary(purchaseDate, k, def.PeriodMonths);
        var days = end.DayNumber - start.DayNumber;

        if (k == 1 || !def.InflationIndexed)
        {
            return new BondInterestPeriod(k, start, end, days, p.FirstPeriodRate, null, null, null, false);
        }

        var reference = start.AddMonths(-2);
        var index = cpi.Get(reference.Year, reference.Month);
        var estimated = false;
        if (index is null)
        {
            if (!allowEstimate)
            {
                return null;
            }

            estimated = true;
            var latest = cpi.Latest;
            index = latest is { } l ? cpi.Get(l.Year, l.Month) : null;
            warnings?.Add(latest is { } ll
                ? $"Brak wskaźnika CPI GUS za {reference:yyyy-MM} (okres {k} od {start:yyyy-MM-dd}). Przyjęto ostatni dostępny ({ll.Year}-{ll.Month:00}) - wartość szacunkowa."
                : $"Brak danych CPI GUS - okres {k} od {start:yyyy-MM-dd} wyceniono przy inflacji 0% (wartość szacunkowa).");
            index ??= 100m;
        }

        var rate = Math.Max(0m, index.Value - 100m) + p.Margin;
        return new BondInterestPeriod(k, start, end, days, rate, reference.Year, reference.Month, index, estimated);
    }

    private static (DateOnly?, decimal?) NextPeriodInfo(TreasuryBondParameters p, TreasuryBondDefinition def, DateOnly purchaseDate,
        int currentPeriod, CpiTable cpi)
    {
        if (currentPeriod >= def.PeriodCount)
        {
            return (null, null);
        }

        var next = BuildPeriod(p, def, purchaseDate, currentPeriod + 1, cpi, null, allowEstimate: false);
        return next is null ? (null, null) : (next.Start, next.RatePercent);
    }
}
