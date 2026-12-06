namespace FinTeczka.Domain.Valuation;

/// <summary>Okres (początek, koniec] z wartością (zysk na akcję albo przychód) rozłożoną równomiernie w czasie.</summary>
public readonly record struct ValuePeriod(DateOnly Start, DateOnly End, decimal Value, bool Estimated)
{
    public int Days => End.DayNumber - Start.DayNumber;
}

/// <summary>Suma wartości w oknie i odsetek okna pokryty danymi (0-1).</summary>
public readonly record struct WindowValue(decimal Value, double Coverage);

/// <summary>
/// Oś czasu wyników: kwartały raportowane, a po ostatnim z nich - prognozy (najbliższe kwartały z konsensusu kwartalnego,
/// reszta roku obrotowego z konsensusu rocznego pomniejszonego o to, co już znane). Z niej zysk albo przychód
/// w dowolnym 12-miesięcznym oknie - dziś prognoza na kolejne 12 miesięcy, w przeszłości „forward po fakcie”.
/// </summary>
public sealed class ForwardTimeline
{
    /// <summary>Daty końca okresów u dostawców bywają przesunięte o dni (lata 52/53-tygodniowe, koniec miesiąca).</summary>
    private const int Tolerance = 20;

    private ForwardTimeline(IReadOnlyList<ValuePeriod> periods) => Periods = periods;

    public IReadOnlyList<ValuePeriod> Periods { get; }

    public DateOnly? LastReported => Periods.LastOrDefault(p => !p.Estimated) is { Days: > 0 } last ? last.End : null;

    public static ForwardTimeline Build(IEnumerable<(DateOnly FiscalEnd, decimal Value)> reported,
        IEnumerable<(DateOnly FiscalEnd, bool FiscalYear, decimal Value)> estimates)
    {
        var periods = new List<ValuePeriod>();
        var quarters = reported.GroupBy(q => q.FiscalEnd).Select(g => g.Last()).OrderBy(q => q.FiscalEnd).ToList();
        for (var i = 0; i < quarters.Count; i++)
        {
            var end = quarters[i].FiscalEnd;
            var start = i > 0 && end.DayNumber - quarters[i - 1].FiscalEnd.DayNumber <= 92 + Tolerance ? quarters[i - 1].FiscalEnd : end.AddMonths(-3);
            periods.Add(new ValuePeriod(start, end, quarters[i].Value, false));
        }

        DateOnly? cursor = quarters.Count > 0 ? quarters[^1].FiscalEnd : null;
        var all = estimates.ToList();
        var quarterEstimates = all.Where(e => !e.FiscalYear).GroupBy(e => e.FiscalEnd).Select(g => g.Last()).OrderBy(e => e.FiscalEnd).ToList();
        foreach (var year in all.Where(e => e.FiscalYear).GroupBy(e => e.FiscalEnd).Select(g => g.Last()).OrderBy(e => e.FiscalEnd))
        {
            if (cursor is { } c && year.FiscalEnd.DayNumber <= c.DayNumber + Tolerance)
            {
                continue; // rok już raportowany
            }

            var yearStart = year.FiscalEnd.AddYears(-1);
            var from = cursor is { } at && at.DayNumber >= yearStart.DayNumber - Tolerance ? at : yearStart;
            var known = quarters.Where(q => q.FiscalEnd.DayNumber > yearStart.DayNumber + Tolerance && q.FiscalEnd.DayNumber <= year.FiscalEnd.DayNumber + Tolerance)
                .Sum(q => q.Value);
            foreach (var q in quarterEstimates.Where(q => q.FiscalEnd.DayNumber > from.DayNumber + Tolerance && q.FiscalEnd.DayNumber < year.FiscalEnd.DayNumber - Tolerance))
            {
                periods.Add(new ValuePeriod(from, q.FiscalEnd, q.Value, true));
                known += q.Value;
                from = q.FiscalEnd;
            }

            AddSeasonal(periods, from, year.FiscalEnd, year.Value - known);
            cursor = year.FiscalEnd;
        }

        return new ForwardTimeline(periods.Where(p => p.Days > 0).ToList());
    }

    /// <summary>
    /// Reszta roku obrotowego z konsensusu rocznego, podzielona na kwartały w proporcjach tych samych kwartałów rok wcześniej -
    /// spółki z mocnym jednym kwartałem (np. IV) miałyby inaczej zawyżony albo zaniżony zysk w oknie zaczynającym się w trakcie roku.
    /// Bez porównywalnego roku (brak danych, straty) - równomiernie w czasie.
    /// </summary>
    private static void AddSeasonal(List<ValuePeriod> periods, DateOnly from, DateOnly yearEnd, decimal value)
    {
        var ends = Enumerable.Range(0, 4).Select(k => yearEnd.AddMonths(-3 * k)).Where(e => e.DayNumber > from.DayNumber + Tolerance).OrderBy(e => e).ToList();
        if (ends.Count <= 1)
        {
            periods.Add(new ValuePeriod(from, yearEnd, value, true));
            return;
        }

        var weights = ends.Select(e => periods.LastOrDefault(p => Math.Abs(p.End.DayNumber - e.AddYears(-1).DayNumber) <= Tolerance) is { Days: > 0 } prior
            ? prior.Value
            : 0m).ToList();
        var seasonal = weights.All(w => w > 0) && value > 0;
        var totalDays = yearEnd.DayNumber - from.DayNumber;
        var start = from;
        for (var i = 0; i < ends.Count; i++)
        {
            var share = seasonal ? weights[i] / weights.Sum() : (decimal)(ends[i].DayNumber - start.DayNumber) / totalDays;
            periods.Add(new ValuePeriod(start, ends[i], value * share, true));
            start = ends[i];
        }
    }

    /// <summary>Wartość w oknie (od, od + <paramref name="days"/>]; okres częściowo w oknie - proporcjonalnie do liczby dni.</summary>
    public WindowValue Window(DateOnly from, int days = 365)
    {
        var to = from.DayNumber + days;
        var (value, covered) = Sum(from.DayNumber, to);

        // Okno wychodzi za ostatni okres z prognozą (zwykle brak jeszcze konsensusu na rok po następnym): brakujący koniec, najwyżej
        // kwartał, z tych samych dni rok wcześniej. Inaczej liczyłby się jako zero - prognoza od dziś wychodziła niższa od obu konsensusów.
        if (Periods.Count > 0)
        {
            var tailStart = Math.Max(Periods[^1].End.DayNumber, from.DayNumber);
            var tail = to - tailStart;
            if (tail is > 0 and <= 92 && Sum(tailStart - 365, to - 365) is var (prior, priorCovered) && priorCovered == tail)
            {
                value += prior;
                covered += tail;
            }
        }

        return new WindowValue(value, (double)covered / days);
    }

    private (decimal Value, int Covered) Sum(int from, int to)
    {
        decimal value = 0;
        var covered = 0;
        foreach (var p in Periods)
        {
            var overlap = Math.Min(p.End.DayNumber, to) - Math.Max(p.Start.DayNumber, from);
            if (overlap > 0)
            {
                value += p.Value * overlap / p.Days;
                covered += overlap;
            }
        }

        return (value, covered);
    }
}
