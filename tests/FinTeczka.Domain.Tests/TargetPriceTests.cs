using FinTeczka.Domain.Valuation;

namespace FinTeczka.Domain.Tests;

public class TargetPriceTests
{
    private static readonly DateOnly Today = new(2025, 10, 15);

    private static DateOnly QuarterEnd(int year, int quarter) => new(year, quarter * 3, DateTime.DaysInMonth(year, quarter * 3));

    [Fact]
    public void Target_price_is_the_average_of_the_pe_and_ps_methods_with_sensitivity_grids()
    {
        var result = TargetPriceCalculator.Calculate(new TargetPriceInputs(Eps: 10m, RevenuePerShare: 50m, PeMedian: 15m, PeHigh: 20m, PeLow: 8m, PsMedian: 3.2m, PsHigh: 4m));

        Assert.Equal((150m, 200m), (result.PeConservative, result.PeOptimistic));
        Assert.Equal((160m, 200m), (result.PsConservative, result.PsOptimistic));
        Assert.Equal((155m, 200m), (result.Conservative, result.Optimistic));
        Assert.Equal(80m, result.WarningPrice); // najniższy typowy P/E × prognoza EPS
        Assert.Equal(-0.03125m, TargetPriceResult.Potential(result.Conservative, 160m));
        Assert.Null(TargetPriceResult.Potential(result.Conservative, 0m));

        // Mnożnik ±1 i ±2 pkt (P/E), ±0,25 i ±0,5 (P/S) × prognoza ±5% i ±10%; środek siatki = wariant konserwatywny.
        var pe = result.PeGrid!;
        Assert.Equal((13m * 10m * 0.9m, 150m, 17m * 10m * 1.1m), (pe.Values[0][0], pe.Values[2][2], pe.Values[4][4]));
        var ps = result.PsGrid!;
        Assert.Equal((2.7m * 50m * 0.9m, 160m, 3.7m * 50m * 1.1m), (ps.Values[0][0], ps.Values[2][2], ps.Values[4][4]));
    }

    [Fact]
    public void Company_without_profit_is_valued_only_by_sales()
    {
        var result = TargetPriceCalculator.Calculate(new TargetPriceInputs(Eps: -1.5m, RevenuePerShare: 20m, PeMedian: 15m, PeHigh: 20m, PeLow: 8m, PsMedian: 2m, PsHigh: 3m));

        Assert.Equal((40m, 60m), (result.Conservative, result.Optimistic));
        Assert.Null(result.PeConservative);
        Assert.Null(result.WarningPrice);
        Assert.Null(result.PeGrid);
        Assert.NotNull(result.PsGrid);
        Assert.Null(TargetPriceCalculator.Calculate(new TargetPriceInputs(null, null, null, null, null, null, null)).Conservative);
    }

    [Fact]
    public void Timeline_continues_reported_quarters_with_quarterly_and_yearly_consensus()
    {
        var line = ForwardTimeline.Build(
            [(QuarterEnd(2025, 1), 1.0m), (QuarterEnd(2025, 2), 1.1m), (QuarterEnd(2025, 3), 1.2m)],
            [
                (QuarterEnd(2025, 3), false, 9m), // przeszły kwartał - już raportowany
                (QuarterEnd(2025, 4), true, 4.8m),
                (QuarterEnd(2026, 1), false, 1.5m),
                (QuarterEnd(2026, 4), true, 6.0m),
            ]);

        Assert.Equal(QuarterEnd(2025, 3), line.LastReported);
        var future = line.Periods.Where(p => p.Estimated).ToList();
        Assert.Equal([(QuarterEnd(2025, 3), QuarterEnd(2025, 4), 1.5m), (QuarterEnd(2025, 4), QuarterEnd(2026, 1), 1.5m)], future.Take(2).Select(p => (p.Start, p.End, p.Value)));
        // Reszta 2026 (6,0 - 1,5) w proporcjach II-IV kwartału 2025: 1,1 : 1,2 : 1,5.
        Assert.Equal([QuarterEnd(2026, 2), QuarterEnd(2026, 3), QuarterEnd(2026, 4)], future.Skip(2).Select(p => p.End));
        Assert.Equal([1.3026m, 1.4211m, 1.7763m], future.Skip(2).Select(p => Math.Round(p.Value, 4)));

        // Okno pokrywające się z czterema kwartałami - dokładnie ich suma; dalej niż prognozy - niepełne pokrycie.
        var year = line.Window(QuarterEnd(2025, 1), QuarterEnd(2026, 1).DayNumber - QuarterEnd(2025, 1).DayNumber);
        Assert.Equal((1.1m + 1.2m + 1.5m + 1.5m, 1.0), (year.Value, year.Coverage));
        Assert.True(line.Window(new DateOnly(2026, 6, 30)).Coverage < 0.6);
    }

    [Fact]
    public void Yearly_consensus_is_split_into_quarters_like_the_previous_year()
    {
        // Mocny IV kwartał (2, pozostałe po 1), konsensus 5 na każdy rok: okno od połowy listopada to też ok. 5, a nie 5,4.
        var reported = new List<(DateOnly, decimal)>();
        for (var year = 2023; year <= 2025; year++)
        {
            for (var quarter = 1; quarter <= (year == 2025 ? 3 : 4); quarter++)
            {
                reported.Add((QuarterEnd(year, quarter), quarter == 4 ? 2m : 1m));
            }
        }

        var line = ForwardTimeline.Build(reported, [(QuarterEnd(2025, 4), true, 5m), (QuarterEnd(2026, 4), true, 5m)]);

        Assert.Equal([2m, 1m, 1m, 1m, 2m], line.Periods.Where(p => p.Estimated).Select(p => Math.Round(p.Value, 6)));
        Assert.InRange(line.Window(new DateOnly(2025, 11, 15)).Value, 4.95m, 5.05m);
    }

    [Fact]
    public void Window_reaching_past_the_last_consensus_year_takes_the_missing_days_from_a_year_earlier()
    {
        // Rok obrotowy do września (jak Apple), raport do czerwca 2026, konsensus tylko na lata do 09.2026 i 09.2027.
        // Okno od 29.10.2026 sięga października 2027 - bez konsensusu na kolejny rok; mocny I kwartał (paź-gru).
        static DateOnly End(int year, int month) => new(year, month, DateTime.DaysInMonth(year, month));
        var line = ForwardTimeline.Build(
            [(End(2024, 12), 2.4m), (End(2025, 3), 1.6m), (End(2025, 6), 1.4m), (End(2025, 9), 1.6m), (End(2025, 12), 2.7m), (End(2026, 3), 1.8m), (End(2026, 6), 1.6m)],
            [(End(2026, 9), true, 8.0m), (End(2026, 12), false, 3.0m), (End(2027, 9), true, 8.8m)]);

        var forward = line.Window(new DateOnly(2026, 10, 29));

        // Brakujący październik 2027 = październik 2026 (ten sam kwartał) - całe 12 miesięcy to konsensus 8,8, nie 7,85.
        Assert.InRange(forward.Value, 8.79m, 8.81m);
        Assert.Equal(1.0, forward.Coverage);
        Assert.True(line.Window(new DateOnly(2027, 3, 1)).Coverage < 0.9); // dalej niż kwartał za prognozami - bez dopełniania
    }

    /// <summary>
    /// Co kwartał zysk 1 i przychód 1000 przy 1000 akcji, kurs 100 - po splicie 2:1 w czerwcu 2020 (wcześniej notowany 200).
    /// Dane sprzed splitu przeliczone albo w pierwotnej postaci (zysk 2, akcji 500).
    /// </summary>
    private static (CompanyFundamentals Data, List<(DateOnly Date, decimal Close)> Prices) Company(bool adjusted)
    {
        var split = new DateOnly(2020, 6, 1);
        var data = new CompanyFundamentals { Currency = "USD", Splits = [new StockSplit { Date = split, Ratio = 2m }] };
        for (var year = 2013; year <= 2025; year++)
        {
            for (var quarter = 1; quarter <= 4 && QuarterEnd(year, quarter) < Today; quarter++)
            {
                var end = QuarterEnd(year, quarter);
                var old = end < split && !adjusted;
                data.Quarters.Add(new QuarterlyFigure { FiscalEnd = end, Eps = old ? 2m : 1m, Revenue = 1000m });
                data.Shares.Add(new SharesFigure { Date = end, Diluted = old ? 500m : 1000m });
            }
        }

        data.Estimates.Add(new ConsensusEstimate { FiscalEnd = QuarterEnd(2025, 4), FiscalYear = true, Eps = 4m, Revenue = 4000m });
        data.Estimates.Add(new ConsensusEstimate { FiscalEnd = QuarterEnd(2026, 4), FiscalYear = true, Eps = 4m, Revenue = 4000m });
        var prices = new List<(DateOnly, decimal)>();
        for (var d = Today.AddYears(-11); d <= Today; d = d.AddDays(1))
        {
            if (d.DayOfWeek is not DayOfWeek.Saturday and not DayOfWeek.Sunday)
            {
                prices.Add((d, d < split ? 200m : 100m));
            }
        }

        return (data, prices);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Historical_forward_multiples_are_consistent_across_a_split(bool adjusted)
    {
        var (data, prices) = Company(adjusted);

        var analysis = ValuationAnalyzer.Analyze(data, prices, "USD", Today);

        Assert.InRange(analysis.Eps!.Value, 3.97m, 4.03m);
        Assert.InRange(analysis.RevenuePerShare!.Value, 3.97m, 4.03m);
        // P/E = 100 / 4 i P/S = 100 / (4000 / 1000) przez całe 10 lat - przed splitem także (kurs 200 to 100 na dzisiejszą akcję).
        foreach (var stats in new[] { analysis.Pe!, analysis.Ps! })
        {
            Assert.InRange(stats.Median, 24.7m, 25.3m);
            Assert.InRange(stats.Low, 24.5m, 25.5m);
            Assert.InRange(stats.High, 24.5m, 25.5m);
            Assert.InRange(stats.Days, 2500, 2700);
            Assert.Equal(Today, stats.To);
        }

        Assert.Empty(analysis.Warnings);
        Assert.Equal(QuarterEnd(2025, 3), analysis.LastReported);
        Assert.Equal([QuarterEnd(2025, 4), QuarterEnd(2026, 4)], analysis.YearEstimates.Select(e => e.FiscalEnd));

        // Miesiąc po końcu roku obrotowego (jeszcze bez raportu) - w opisie prognozy tylko lata z okna 12 miesięcy.
        var afterYearEnd = ValuationAnalyzer.Analyze(data, prices, "USD", new DateOnly(2026, 1, 20));
        Assert.Equal([QuarterEnd(2026, 4)], afterYearEnd.YearEstimates.Select(e => e.FiscalEnd));
    }

    [Fact]
    public void Multiples_use_percentiles_and_revenue_in_another_currency_disables_ps()
    {
        var (data, prices) = Company(adjusted: true);
        // Kurs rośnie liniowo 50 → 150 w ostatnich 10 latach: P/E od 12,5 do 37,5.
        var from = Today.AddYears(-10);
        var rising = prices.Where(p => p.Date >= from)
            .Select(p => (p.Date, 50m + 100m * (p.Date.DayNumber - from.DayNumber) / (Today.DayNumber - from.DayNumber)))
            .Select(p => (p.Date, p.Item2 * (p.Date < new DateOnly(2020, 6, 1) ? 2 : 1)))
            .ToList();
        data.Currency = "TWD";

        var analysis = ValuationAnalyzer.Analyze(data, rising, "USD", Today);

        Assert.InRange(analysis.Pe!.Median, 24.5m, 25.5m);
        Assert.InRange(analysis.Pe.High, 34.5m, 35.5m); // 90. percentyl, nie szczyt 37,5
        Assert.InRange(analysis.Pe.Low, 14.5m, 15.5m);

        // Kanał trendu: mnożnik rośnie o 2,5 rocznie - linia trendu na dziś to 37,5, a nie mediana 25 z całego okresu.
        Assert.InRange(analysis.Pe.TrendNow!.Value, 37m, 38m);
        Assert.InRange(analysis.Pe.TrendPerYear, 2.4m, 2.6m);
        Assert.Equal(analysis.Pe.TrendNow, analysis.Pe.Levels(MultipleMethod.Trend).Conservative);
        Assert.Equal((analysis.Pe.Median, analysis.Pe.High), (analysis.Pe.Levels(MultipleMethod.Median).Conservative, analysis.Pe.Levels(MultipleMethod.Median).Optimistic));
        Assert.InRange(analysis.Pe.Rank(30m), 0.68m, 0.72m); // P/E 30 - wyżej niż w ok. 70% sesji
        Assert.Null(analysis.Ps);
        Assert.Null(analysis.RevenuePerShare);
        Assert.Contains(analysis.PsWarnings, w => w.Contains("TWD", StringComparison.Ordinal));
    }

    [Fact]
    public void Trend_channel_follows_the_line_and_falls_back_to_the_median_when_the_trend_reaches_zero()
    {
        // Mnożnik 20 ± 2 wokół rosnącej linii 10 → 30: górna granica kanału to linia + typowe odchylenie w górę.
        var start = new DateOnly(2016, 1, 1);
        var series = Enumerable.Range(0, 3653).Select(i => (start.AddDays(i), 10m + 20m * i / 3652 + (i % 2 == 0 ? 2m : -2m))).ToList();
        var (now, perYear, residuals) = ValuationAnalyzer.Trend(series, start.AddDays(3652));
        Assert.InRange(now, 29.9m, 30.1m);
        Assert.InRange(perYear, 1.99m, 2.01m);
        Assert.InRange(ValuationAnalyzer.Percentile(residuals, 0.9m), 1.99m, 2.01m);

        var flat = new MultipleStats(25m, 35m, 15m, null, null, null, -5m, 500, 0, 4m, start, start.AddYears(2), [15m, 25m, 35m]);
        Assert.Equal((25m, 35m, (decimal?)15m), flat.Levels(MultipleMethod.Trend));
    }

    [Fact]
    public void Sessions_with_collapsed_earnings_do_not_blow_up_the_multiples()
    {
        // Jak Intel: przez lata zysk 3 na rok przy kursie 45 (P/E 15), w latach 2023-2024 zapaść prawie do zera, potem odbicie.
        var data = new CompanyFundamentals { Currency = "USD" };
        for (var year = 2013; year <= 2025; year++)
        {
            for (var quarter = 1; quarter <= 4 && QuarterEnd(year, quarter) < Today; quarter++)
            {
                var eps = year switch { <= 2022 => 0.75m, 2023 => 0.25m, 2024 => 0.02m, _ => 0.15m };
                data.Quarters.Add(new QuarterlyFigure { FiscalEnd = QuarterEnd(year, quarter), Eps = eps });
            }
        }

        data.Estimates.Add(new ConsensusEstimate { FiscalEnd = QuarterEnd(2025, 4), FiscalYear = true, Eps = 0.6m });
        data.Estimates.Add(new ConsensusEstimate { FiscalEnd = QuarterEnd(2026, 4), FiscalYear = true, Eps = 2.0m });
        var prices = new List<(DateOnly, decimal)>();
        for (var d = Today.AddYears(-10); d <= Today; d = d.AddDays(1))
        {
            prices.Add((d, d.Year switch { <= 2021 => 45m, <= 2023 => 30m, 2024 => 20m, _ => 25m }));
        }

        var analysis = ValuationAnalyzer.Analyze(data, prices, "USD", Today);
        var pe = analysis.Pe!;

        // Bez pominięcia sesje z P/E rzędu setek ciągnęłyby trend i górną granicę w kosmos.
        Assert.True(pe.Skipped > 300, $"pominięto {pe.Skipped}");
        // Prognoza (ok. 1,7 wobec typowych 3) wciąż w odbudowie - karta ostrzega; przy stabilnym zysku nie.
        Assert.InRange(pe.TypicalPerShare, 2.9m, 3.1m);
        Assert.True(pe.IsBelowTypical(analysis.Eps!.Value));
        Assert.False(pe.IsBelowTypical(2.5m));
        Assert.InRange(pe.Median, 14m, 17m);
        Assert.InRange(pe.TrendNow!.Value, 10m, 30m);
        Assert.True(pe.High < 45m && pe.TrendHigh < 50m, $"{pe.High} / {pe.TrendHigh}");
    }

    [Fact]
    public void Percentile_interpolates_like_excel()
    {
        Assert.Equal(4.6m, ValuationAnalyzer.Percentile([1m, 2m, 3m, 4m, 5m], 0.9m));
        Assert.Equal(3m, ValuationAnalyzer.Percentile([1m, 2m, 3m, 4m, 5m], 0.5m));
    }
}
