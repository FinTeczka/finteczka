using FinTeczka.Domain.Market;

namespace FinTeczka.Domain.Portfolio;

/// <summary>Stopy zwrotu ważone kapitałem (XIRR) po inflacji i po podatku od zysków kapitałowych.</summary>
public sealed record RealReturnMetrics
{
    /// <summary>XIRR po inflacji (przed podatkiem) - przyrost siły nabywczej rocznie.</summary>
    public double? Real { get; init; }
    /// <summary>XIRR po podatku Belki (nominalnie).</summary>
    public double? AfterTax { get; init; }
    /// <summary>XIRR po inflacji i po podatku Belki.</summary>
    public double? RealAfterTax { get; init; }
    /// <summary>Średnia roczna inflacja w okresie (CPI GUS).</summary>
    public double? InflationAnnualized { get; init; }
    /// <summary>Inflacja w całym okresie.</summary>
    public double? InflationTotal { get; init; }
    /// <summary>Podatek PIT-38 za lata zapłacony w okresie (do 30 kwietnia).</summary>
    public decimal TaxPaidPln { get; init; }
    /// <summary>Zwroty podatku z ulgi IKZE otrzymane w okresie (do 30 kwietnia za rok wpłat).</summary>
    public decimal IkzeReliefPln { get; init; }
    /// <summary>Ulga IKZE należna na koniec okresu - za wpłaty, których rozliczenie roczne jeszcze nie minęło.</summary>
    public decimal IkzeReliefDueEndPln { get; init; }
    /// <summary>Liczona jest ulga IKZE (podano stawkę PIT).</summary>
    public bool HasIkzeRelief { get; init; }
    /// <summary>Lata okresu z „wpłatami” na IKZE ponad roczny limit - ulga tylko od limitu.</summary>
    public IReadOnlyList<int> IkzeYearsOverLimit { get; init; } = [];
    /// <summary>Podatek należny na początek okresu (niezapłacony, od niezrealizowanych zysków i ryczałt od wypłaty z IKZE).</summary>
    public decimal TaxLiabilityStartPln { get; init; }
    /// <summary>Podatek należny na koniec okresu - gdyby wtedy sprzedać wszystko na rachunkach zwykłych i wypłacić wszystko z IKZE.</summary>
    public decimal TaxLiabilityEndPln { get; init; }
    /// <summary>Część <see cref="TaxLiabilityEndPln"/>: ryczałt 10% od wartości IKZE.</summary>
    public decimal IkzeTaxEndPln { get; init; }
    /// <summary>W zakresie jest rachunek zwykły (podatek Belki).</summary>
    public bool HasTaxableAccounts { get; init; }
    /// <summary>W zakresie jest IKZE (ryczałt 10% przy wypłacie).</summary>
    public bool HasIkze { get; init; }
    /// <summary>Stopy po podatku różnią się od stóp przed podatkiem - w zakresie jest rachunek zwykły albo IKZE.</summary>
    public bool HasTax => HasTaxableAccounts || HasIkze;
    /// <summary>Ostatni miesiąc z odczytem CPI (później przyjmowany ostatni znany poziom cen).</summary>
    public (int Year, int Month)? CpiUntil { get; init; }
}

public enum RealReturnView
{
    /// <summary>Stopa w każdym roku kalendarzowym.</summary>
    Years = 0,
    /// <summary>Stopa w każdym miesiącu.</summary>
    Months = 1,
    /// <summary>Średnia roczna od początku okresu na koniec każdego miesiąca (od roku od początku).</summary>
    Cumulative = 2,
}

/// <summary>Inflacja i stopa zwrotu ważona kapitałem (przed i po podatku Belki) w okresie albo narastająco.</summary>
public sealed record RealReturnPoint(string Label, DateOnly From, DateOnly To, double? Inflation, double? Return, double? ReturnAfterTax)
{
    /// <summary>Stopa po podatku i po inflacji.</summary>
    public double? RealAfterTax => ReturnAfterTax is { } r && Inflation is { } i ? (1 + r) / (1 + i) - 1 : null;
}

/// <summary>
/// Realna stopa zwrotu: przepływy (stan początkowy, wpłaty, wypłaty, wartość końcowa) przeliczone na złote o sile nabywczej
/// z końca okresu (CPI GUS) i XIRR z nich. Po podatku: wartość początkowa i końcowa pomniejszone o podatek należny
/// (gdyby wtedy sprzedać wszystko, a z IKZE wypłacić z ryczałtem 10%) i powiększone o niezwróconą jeszcze ulgę IKZE, a podatek za lata
/// zapłacony w okresie - jako dodatkowa wpłata z kieszeni inwestora (zwrot z ulgi IKZE - jak wypłata).
/// </summary>
public static class RealReturnCalculator
{
    public static RealReturnMetrics Calculate(IReadOnlyList<DailyValue> history, PriceLevel prices, ITaxSchedule? tax)
    {
        if (history.Count < 2)
        {
            return new RealReturnMetrics();
        }

        var first = history[0];
        var last = history[^1];
        var startValue = first.Value - first.NetFlow;
        var flows = history.Where(h => h.NetFlow != 0).Select(h => (h.Date, Amount: -h.NetFlow)).ToList();

        var taxable = tax?.HasTax == true;
        var liabilityStart = taxable ? NetLiability(tax!, first.Date) : 0;
        var liabilityEnd = taxable ? NetLiability(tax!, last.Date) : 0;
        var payments = taxable ? tax!.Payments(first.Date, last.Date) : [];

        List<(DateOnly Date, decimal Amount)> Flows(bool afterTax)
        {
            var list = new List<(DateOnly, decimal)>();
            if (startValue > 0)
            {
                list.Add((first.Date, -(afterTax ? Math.Max(0, startValue - liabilityStart) : startValue)));
            }

            list.AddRange(flows);
            if (afterTax)
            {
                list.AddRange(payments.Select(p => (p.Date, -p.Amount)));
            }

            list.Add((last.Date, afterTax ? last.Value - liabilityEnd : last.Value));
            return list;
        }

        var endLevel = prices.At(last.Date);
        var startLevel = prices.At(first.Date);
        List<(DateOnly Date, decimal Amount)>? Real(List<(DateOnly Date, decimal Amount)> nominal)
        {
            if (endLevel is null)
            {
                return null;
            }

            var real = new List<(DateOnly, decimal)>(nominal.Count);
            foreach (var (date, amount) in nominal)
            {
                if (prices.At(date) is not { } level || level == 0)
                {
                    return null; // przepływ sprzed pierwszego odczytu CPI
                }

                real.Add((date, amount * endLevel.Value / level));
            }

            return real;
        }

        var days = last.Date.DayNumber - first.Date.DayNumber;
        double? inflationTotal = startLevel is { } s && s > 0 && endLevel is { } e ? (double)(e / s) - 1 : null;
        var nominalFlows = Flows(afterTax: false);
        var taxFlows = Flows(afterTax: true);
        return new RealReturnMetrics
        {
            Real = Real(nominalFlows) is { } realFlows ? Xirr.Calculate(realFlows) : null,
            AfterTax = Xirr.Calculate(taxFlows),
            RealAfterTax = Real(taxFlows) is { } realTaxFlows ? Xirr.Calculate(realTaxFlows) : null,
            InflationTotal = inflationTotal,
            InflationAnnualized = inflationTotal is { } it && days >= 28 ? Math.Pow(1 + it, 365.0 / days) - 1 : null,
            TaxPaidPln = payments.Where(p => p.Amount > 0).Sum(p => p.Amount),
            IkzeReliefPln = -payments.Where(p => p.Amount < 0).Sum(p => p.Amount),
            IkzeReliefDueEndPln = taxable ? tax!.IkzeReliefDue(last.Date) : 0,
            HasIkzeRelief = tax?.HasIkzeRelief == true,
            IkzeYearsOverLimit = taxable ? tax!.IkzeYearsOverLimit.Where(y => y >= first.Date.Year && y <= last.Date.Year).Order().ToList() : [],
            TaxLiabilityStartPln = taxable ? tax!.Liability(first.Date) : 0,
            TaxLiabilityEndPln = taxable ? tax!.Liability(last.Date) : 0,
            IkzeTaxEndPln = taxable ? tax!.IkzeTax(last.Date) : 0,
            HasTaxableAccounts = tax?.HasTaxableAccounts == true,
            HasIkze = tax?.HasIkze == true,
            CpiUntil = prices.Latest,
        };
    }

    /// <summary>Podatek należny na dzień pomniejszony o niezwróconą jeszcze ulgę IKZE - wartość po podatku to wartość minus ta kwota.</summary>
    private static decimal NetLiability(ITaxSchedule tax, DateOnly date) => tax.Liability(date) - tax.IkzeReliefDue(date);

    /// <summary>
    /// Szereg do wykresu: w latach i miesiącach - stopa w okresie ważona kapitałem (metoda Dietza: jak XIRR bez przeliczania
    /// na rok, odporna na krótkie okresy) i inflacja w okresie; narastająco - XIRR i średnia inflacja roczna od początku.
    /// Po podatku: wartości pomniejszone o podatek należny (gdyby sprzedać wszystko), zapłacony podatek jak dopłata.
    /// </summary>
    public static IReadOnlyList<RealReturnPoint> Series(IReadOnlyList<DailyValue> history, PriceLevel prices, ITaxSchedule? tax,
        RealReturnView view)
    {
        if (history.Count < 2)
        {
            return [];
        }

        var taxable = tax?.HasTax == true;
        decimal Liability(DateOnly date) => taxable ? NetLiability(tax!, date) : 0;
        var payments = taxable ? tax!.Payments(history[0].Date, history[^1].Date) : [];
        double? Inflation(DateOnly from, DateOnly to) => prices.At(from) is { } a && a > 0 && prices.At(to) is { } b ? (double)(b / a) - 1 : null;

        return view == RealReturnView.Cumulative
            ? Cumulative(history, Liability, payments, Inflation)
            : Periods(history, Liability, payments, Inflation, view == RealReturnView.Months);
    }

    private static List<RealReturnPoint> Periods(IReadOnlyList<DailyValue> history, Func<DateOnly, decimal> liability,
        IReadOnlyList<(DateOnly Date, decimal Amount)> payments, Func<DateOnly, DateOnly, double?> inflation, bool monthly)
    {
        var result = new List<RealReturnPoint>();
        var first = history[0];
        // Otwarcie okresu: wartość na koniec poprzedniego (pierwszy okres - stan przed przepływem pierwszego dnia).
        var (openDate, openValue) = (first.Date, first.Value - first.NetFlow);
        foreach (var group in history.GroupBy(h => monthly ? h.Date.Year * 100 + h.Date.Month : h.Date.Year))
        {
            var days = group.ToList();
            var end = days[^1];
            if (end.Date == openDate)
            {
                // Sam stan otwarcia (dzień przed wybranym okresem) - okres bez upływu czasu, nie osobny punkt wykresu.
                (openDate, openValue) = (end.Date, end.Value);
                continue;
            }

            var flows = days.Where(d => d.NetFlow != 0).Select(d => (d.Date, d.NetFlow)).ToList();
            var taxFlows = flows.Concat(payments.Where(p => p.Date > openDate && p.Date <= end.Date)).ToList();
            var label = monthly ? $"{end.Date.Year}-{end.Date.Month:00}" : end.Date.Year.ToString(System.Globalization.CultureInfo.InvariantCulture);
            result.Add(new RealReturnPoint(label, openDate, end.Date, inflation(openDate, end.Date),
                Dietz(openDate, openValue, flows, end.Date, end.Value),
                Dietz(openDate, openValue - liability(openDate), taxFlows, end.Date, end.Value - liability(end.Date))));
            (openDate, openValue) = (end.Date, end.Value);
        }

        return result;
    }

    private static List<RealReturnPoint> Cumulative(IReadOnlyList<DailyValue> history, Func<DateOnly, decimal> liability,
        IReadOnlyList<(DateOnly Date, decimal Amount)> payments, Func<DateOnly, DateOnly, double?> inflation)
    {
        var result = new List<RealReturnPoint>();
        var first = history[0];
        var startValue = first.Value - first.NetFlow;
        var liabilityStart = liability(first.Date);
        var monthEnds = history.Where((h, i) => i == history.Count - 1 || history[i + 1].Date.Month != h.Date.Month || history[i + 1].Date.Year != h.Date.Year)
            .Where(h => h.Date.DayNumber - first.Date.DayNumber >= 365);
        foreach (var point in monthEnds)
        {
            var flows = history.Where(h => h.NetFlow != 0 && h.Date <= point.Date).Select(h => (h.Date, Amount: -h.NetFlow)).ToList();
            var nominal = new List<(DateOnly, decimal)>(flows) { (point.Date, point.Value) };
            var afterTax = new List<(DateOnly, decimal)>(flows) { (point.Date, point.Value - liability(point.Date)) };
            afterTax.AddRange(payments.Where(p => p.Date <= point.Date).Select(p => (p.Date, -p.Amount)));
            if (startValue > 0)
            {
                nominal.Add((first.Date, -startValue));
                afterTax.Add((first.Date, -Math.Max(0, startValue - liabilityStart)));
            }

            var days = point.Date.DayNumber - first.Date.DayNumber;
            var inflationAnnual = inflation(first.Date, point.Date) is { } total ? Math.Pow(1 + total, 365.0 / days) - 1 : (double?)null;
            result.Add(new RealReturnPoint($"{point.Date.Year}-{point.Date.Month:00}", first.Date, point.Date, inflationAnnual,
                Xirr.Calculate(nominal), Xirr.Calculate(afterTax)));
        }

        return result;
    }

    /// <summary>
    /// Stopa ważona kapitałem w okresie (zmodyfikowana metoda Dietza): zysk / (kapitał początkowy + przepływy ważone czasem
    /// pozostania w okresie). Przepływ na koniec dnia; podatek zapłacony z kieszeni inwestora to dopłata.
    /// </summary>
    private static double? Dietz(DateOnly start, decimal startValue, IReadOnlyList<(DateOnly Date, decimal Amount)> flows, DateOnly end, decimal endValue)
    {
        var length = end.DayNumber - start.DayNumber;
        if (length <= 0)
        {
            return null;
        }

        var weighted = startValue + flows.Sum(f => f.Amount * (end.DayNumber - f.Date.DayNumber) / length);
        if (weighted <= 0)
        {
            return null;
        }

        return (double)((endValue - startValue - flows.Sum(f => f.Amount)) / weighted);
    }
}
