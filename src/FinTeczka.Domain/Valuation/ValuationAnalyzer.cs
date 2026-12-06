namespace FinTeczka.Domain.Valuation;

/// <summary>Sposób odczytu historycznego mnożnika.</summary>
public enum MultipleMethod
{
    /// <summary>Kanał trendu (regresja liniowa): linia trendu na dziś, w górę i w dół o typowe odchylenia od niej.</summary>
    Trend = 0,
    /// <summary>Mediana oraz 90. i 10. percentyl z całego okresu.</summary>
    Median = 1,
}

/// <summary>
/// Historyczny mnożnik (P/E albo P/S 1-Year Forward) z okresu: mediana, poziom „dobrych czasów” i „złych czasów”, a także kanał trendu -
/// linia regresji na dziś z 90. i 10. percentylem odchyleń od niej (null - trend sprowadza mnożnik do zera lub poniżej).
/// </summary>
public sealed record MultipleStats(
    decimal Median,
    decimal High,
    decimal Low,
    decimal? TrendNow,
    decimal? TrendHigh,
    decimal? TrendLow,
    decimal TrendPerYear,
    int Days,
    int Skipped,
    decimal TypicalPerShare,
    DateOnly From,
    DateOnly To,
    IReadOnlyList<decimal> Sorted)
{
    public bool HasTrend => TrendNow is not null;

    /// <summary>
    /// Prognoza wyraźnie poniżej typowej z okresu (odbudowa zysku po zapaści): mnożnik i jego trend są wtedy zawyżone przez sesje
    /// z obniżonym zyskiem, a cena docelowa z tej metody - mało wiarygodna.
    /// </summary>
    public bool IsBelowTypical(decimal perShare) => perShare < TypicalPerShare * ValuationAnalyzer.BelowTypicalShare;

    /// <summary>Wariant konserwatywny, optymistyczny i niski dla wybranego sposobu (kanał trendu niedostępny - mediana).</summary>
    public (decimal Conservative, decimal Optimistic, decimal? Low) Levels(MultipleMethod method) =>
        method == MultipleMethod.Trend && TrendNow is { } now ? (now, TrendHigh ?? now, TrendLow) : (Median, High, Low);

    /// <summary>Odsetek sesji z mnożnikiem nie wyższym niż podany (0-1).</summary>
    public decimal Rank(decimal value)
    {
        var below = 0;
        while (below < Sorted.Count && Sorted[below] <= value)
        {
            below++;
        }

        return (decimal)below / Sorted.Count;
    }
}

/// <summary>Wartości wyliczone z danych spółki - podstawa ceny docelowej, zanim użytkownik nadpisze je własnymi założeniami.</summary>
public sealed record ValuationAnalysis(
    decimal? Eps,
    decimal? RevenuePerShare,
    MultipleStats? Pe,
    MultipleStats? Ps,
    IReadOnlyList<ConsensusEstimate> YearEstimates,
    DateOnly? LastReported,
    IReadOnlyList<string> PeWarnings,
    IReadOnlyList<string> PsWarnings)
{
    public IEnumerable<string> Warnings => PeWarnings.Concat(PsWarnings);
}

/// <summary>
/// Prognoza na kolejne 12 miesięcy i historyczne mnożniki „forward po fakcie”: dla każdej sesji kurs ÷ zysk (przychód na akcję)
/// z 12 miesięcy po niej - wyniki raportowane, a dla okresów jeszcze nieraportowanych bieżący konsensus. Darmowe źródła nie mają
/// historii dawnych prognoz, więc to przybliżenie mnożnika P/E (P/S) 1-Year Forward ze Scraba.
/// </summary>
public static class ValuationAnalyzer
{
    public const int DefaultYears = 10;
    /// <summary>„Maksimum” to poziom regularnie osiągany w dobrych czasach, nie jednorazowy szczyt - 90. percentyl; „minimum” - 10.</summary>
    public const decimal HighPercentile = 0.9m;
    public const decimal LowPercentile = 0.1m;
    /// <summary>Najmniej sesji z mnożnikiem, żeby mediana coś znaczyła (ok. pół roku).</summary>
    public const int MinDays = 120;
    /// <summary>Prognoza na akcję poniżej tej części mediany z okresu to zapaść (np. zysk bliski zera) - sesja bez mnożnika.</summary>
    public const decimal CollapseShare = 0.25m;
    /// <summary>Prognoza poniżej tej części mediany z okresu - wciąż odbudowa, karta ostrzega przed zawyżonym mnożnikiem.</summary>
    public const decimal BelowTypicalShare = 0.75m;

    public static ValuationAnalysis Analyze(CompanyFundamentals data, IEnumerable<(DateOnly Date, decimal Close)> prices, string priceCurrency,
        DateOnly today, int years = DefaultYears)
    {
        var peWarnings = new List<string>();
        var psWarnings = new List<string>();
        var splits = data.Splits.Where(s => s.Ratio > 0 && s.Ratio != 1).OrderBy(s => s.Date).ToList();
        var quarters = data.Quarters.OrderBy(q => q.FiscalEnd).ToList();

        var eps = AlignToSplits(quarters.Where(q => q.Eps is not null).Select(q => (q.FiscalEnd, q.ReportedDate ?? q.FiscalEnd, q.Eps!.Value)).ToList(), splits, perShare: true);
        var epsLine = ForwardTimeline.Build(eps, data.Estimates.Where(e => e.Eps is not null).Select(e => (e.FiscalEnd, e.FiscalYear, e.Eps!.Value)));
        var revenueLine = ForwardTimeline.Build(
            quarters.Where(q => q.Revenue is not null).Select(q => (q.FiscalEnd, q.Revenue!.Value)),
            data.Estimates.Where(e => e.Revenue is not null).Select(e => (e.FiscalEnd, e.FiscalYear, e.Revenue!.Value)));
        var shares = AlignToSplits(data.Shares.Where(s => s.Diluted > 0).Select(s => (s.Date, s.Date, s.Diluted)).ToList(), splits, perShare: false);

        decimal? Forward(ForwardTimeline line, DateOnly from, double minCoverage) =>
            line.Window(from) is { } w && w.Coverage >= minCoverage ? w.Value : null;
        decimal? SharesAt(DateOnly date)
        {
            var known = shares.LastOrDefault(s => s.Key <= date);
            if (known != default)
            {
                return known.Value;
            }

            var earliest = shares.FirstOrDefault();
            return earliest != default && earliest.Key.DayNumber - date.DayNumber <= 400 ? earliest.Value : null;
        }

        var forwardEps = Forward(epsLine, today, 0.9);
        if (forwardEps is null)
        {
            peWarnings.Add("Brak prognozy zysku na akcję na kolejne 12 miesięcy.");
        }

        var revenueComparable = data.Currency is null || string.Equals(data.Currency, priceCurrency, StringComparison.OrdinalIgnoreCase);
        if (!revenueComparable)
        {
            psWarnings.Add($"Przychody są raportowane w {data.Currency}, a kurs w {priceCurrency} - metoda P/S pominięta.");
        }

        var sharesNow = SharesAt(today);
        decimal? forwardRps = revenueComparable && Forward(revenueLine, today, 0.9) is { } revenue && sharesNow is > 0 ? revenue / sharesNow : null;
        if (revenueComparable && forwardRps is null)
        {
            psWarnings.Add("Brak prognozy przychodów lub liczby akcji - metoda P/S niedostępna.");
        }

        // Kurs na dzisiejszą liczbę akcji (notowania w bazie są faktyczne - sprzed splitu wyższe) i prognozy na 12 miesięcy po każdej sesji.
        var from = today.AddYears(-years);
        var sessions = new List<(DateOnly Date, decimal Price, decimal? Eps, decimal? Rps)>();
        foreach (var (date, close) in prices.Where(p => p.Date >= from && p.Date <= today && p.Close > 0).OrderBy(p => p.Date))
        {
            var rps = revenueComparable && Forward(revenueLine, date, 0.95) is { } r && SharesAt(date) is > 0 and var count ? r / count : (decimal?)null;
            sessions.Add((date, splits.Where(s => s.Date > date).Aggregate(close, (c, s) => c / s.Ratio), Forward(epsLine, date, 0.95), rps));
        }

        var (pe, peSkipped, typicalEps) = Multiples(sessions, s => s.Eps);
        var (ps, psSkipped, typicalRps) = Multiples(sessions, s => s.Rps);
        var used = pe.Concat(ps).Select(v => v.Date).ToList();
        DateOnly? first = used.Count > 0 ? used.Min() : null, last = used.Count > 0 ? used.Max() : null;
        var peStats = Stats(pe, first, last, peSkipped, typicalEps);
        var psStats = revenueComparable ? Stats(ps, first, last, psSkipped, typicalRps) : null;
        if (peStats is null && forwardEps is > 0)
        {
            peWarnings.Add("Za krótka historia zysków i notowań, żeby wyznaczyć historyczne P/E.");
        }

        if (forwardEps is <= 0)
        {
            peWarnings.Add("Prognoza zysku nie jest dodatnia - cena docelowa tylko z metody P/S.");
        }

        // Lata obrotowe, które wchodzą w okno 12 miesięcy od dziś (rok już zakończony, choć jeszcze nieraportowany - nie).
        var yearEstimates = data.Estimates.Where(e => e.FiscalYear && e.Eps is not null && e.FiscalEnd > today && e.FiscalEnd.AddYears(-1) < today.AddYears(1))
            .OrderBy(e => e.FiscalEnd).ToList();
        return new ValuationAnalysis(forwardEps, forwardRps, peStats, psStats, yearEstimates, epsLine.LastReported, peWarnings, psWarnings);
    }

    /// <summary>
    /// Mnożnik z każdej sesji (kurs ÷ prognoza na akcję). Sesje z prognozą ujemną albo w zapaści - poniżej <see cref="CollapseShare"/>
    /// mediany z okresu - są pomijane: kurs podzielony przez zysk bliski zera daje P/E rzędu setek, które nic nie mówią o typowej wycenie
    /// i przestawiałyby medianę oraz trend (np. Intel 2024-2025).
    /// </summary>
    private static (List<(DateOnly Date, decimal Value)> Series, int Skipped, decimal Typical) Multiples(
        List<(DateOnly Date, decimal Price, decimal? Eps, decimal? Rps)> sessions, Func<(DateOnly Date, decimal Price, decimal? Eps, decimal? Rps), decimal?> perShare)
    {
        var known = sessions.Where(s => perShare(s) is not null).ToList();
        if (known.Count == 0)
        {
            return ([], 0, 0);
        }

        var values = known.Select(s => perShare(s)!.Value).Order().ToList();
        var typical = Percentile(values, 0.5m);
        var floor = Math.Max(0m, typical * CollapseShare);
        var series = known.Where(s => perShare(s) > floor).Select(s => (s.Date, s.Price / perShare(s)!.Value)).ToList();
        return (series, known.Count - series.Count, typical);
    }

    private static MultipleStats? Stats(List<(DateOnly Date, decimal Value)> series, DateOnly? from, DateOnly? to, int skipped, decimal typical)
    {
        if (series.Count < MinDays || from is null || to is null)
        {
            return null;
        }

        var sorted = series.Select(s => s.Value).Order().ToList();
        var (now, perYear, residuals) = Trend(series, to.Value);
        var trendNow = now > 0 ? now : (decimal?)null;
        var trendLow = trendNow is { } t && t + Percentile(residuals, LowPercentile) is > 0 and var low ? low : (decimal?)null;
        return new MultipleStats(Percentile(sorted, 0.5m), Percentile(sorted, HighPercentile), Percentile(sorted, LowPercentile),
            trendNow, trendNow + Percentile(residuals, HighPercentile), trendLow, perYear, sorted.Count, skipped, typical, from.Value, to.Value, sorted);
    }

    /// <summary>
    /// Regresja liniowa mnożnika względem czasu (jak kanał regresji na wykresie): wartość linii w dniu <paramref name="at"/>, zmiana
    /// na rok i posortowane odchylenia sesji od linii - z nich górna i dolna granica kanału (90. i 10. percentyl).
    /// </summary>
    internal static (decimal Now, decimal PerYear, List<decimal> Residuals) Trend(IReadOnlyList<(DateOnly Date, decimal Value)> series, DateOnly at)
    {
        var origin = series[0].Date.DayNumber;
        var x = series.Select(s => (s.Date.DayNumber - origin) / 365.25).ToList();
        var y = series.Select(s => (double)s.Value).ToList();
        var (meanX, meanY) = (x.Average(), y.Average());
        var sxx = x.Sum(v => (v - meanX) * (v - meanX));
        var slope = sxx > 0 ? x.Zip(y).Sum(p => (p.First - meanX) * (p.Second - meanY)) / sxx : 0;
        var intercept = meanY - slope * meanX;
        var residuals = x.Zip(y).Select(p => (decimal)(p.Second - (intercept + slope * p.First))).Order().ToList();
        return ((decimal)(intercept + slope * ((at.DayNumber - origin) / 365.25)), (decimal)slope, residuals);
    }

    /// <summary>Percentyl z interpolacją liniową (jak PERCENTILE.INC w Excelu); lista posortowana.</summary>
    internal static decimal Percentile(IReadOnlyList<decimal> sorted, decimal p)
    {
        var position = (sorted.Count - 1) * p;
        var lower = (int)Math.Floor(position);
        var upper = (int)Math.Ceiling(position);
        return sorted[lower] + (sorted[upper] - sorted[lower]) * (position - lower);
    }

    /// <summary>
    /// Dostawcy różnie podają dane sprzed splitu: przeliczone na dzisiejszą liczbę akcji albo w pierwotnej postaci. Przy splicie
    /// przeliczony zysk na akcję idzie dalej płynnie, a nieprzeliczony spada mniej więcej tyle razy, ile wynosi split (liczba akcji
    /// - rośnie). Dla każdego splitu: bliżej któremu skokowi odpowiada zmiana między dwoma okresami przed a dwoma po - jeśli
    /// „nieprzeliczonemu”, wartości sprzed splitu są przeliczane. Zwraca (klucz, wartość) w kolejności kluczy.
    /// </summary>
    internal static List<(DateOnly Key, decimal Value)> AlignToSplits(List<(DateOnly Key, DateOnly Basis, decimal Value)> items, IReadOnlyList<StockSplit> splits,
        bool perShare)
    {
        var values = items.OrderBy(i => i.Key).ToList();
        foreach (var split in splits.OrderByDescending(s => s.Date).Where(s => Math.Abs(Math.Log((double)s.Ratio)) >= Math.Log(1.5)))
        {
            var before = values.Where(v => v.Basis < split.Date && v.Value > 0 && split.Date.DayNumber - v.Basis.DayNumber <= 200).TakeLast(2).Select(v => v.Value).ToList();
            var after = values.Where(v => v.Basis >= split.Date && v.Value > 0 && v.Basis.DayNumber - split.Date.DayNumber <= 200).Take(2).Select(v => v.Value).ToList();
            if (before.Count == 0 || after.Count == 0)
            {
                continue;
            }

            var change = Math.Log((double)(after.Average() / before.Average()));
            var jump = Math.Log((double)split.Ratio) * (perShare ? -1 : 1);
            if (Math.Abs(change - jump) < Math.Abs(change))
            {
                values = values.Select(v => v.Basis < split.Date ? v with { Value = perShare ? v.Value / split.Ratio : v.Value * split.Ratio } : v).ToList();
            }
        }

        return values.Select(v => (v.Key, v.Value)).ToList();
    }
}
