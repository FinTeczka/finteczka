using FinTeczka.Domain.Market;

namespace FinTeczka.Domain.Tests;

/// <summary>Wskaźniki analizy technicznej do danych dla AI (Opis.txt pkt 36) - wartości policzone ręcznie.</summary>
public class TechnicalIndicatorsTests
{
    private static readonly DateOnly Start = new(2026, 1, 5); // poniedziałek

    private static List<IndicatorBar> Bars(params double[] closes) =>
        closes.Select((c, i) => new IndicatorBar(Start.AddDays(i), c)).ToList();

    [Fact]
    public void Moving_averages_follow_the_textbook_definitions()
    {
        double[] values = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10];
        Assert.Equal(8, TechnicalIndicators.Sma(values, 5));
        Assert.Null(TechnicalIndicators.Sma(values, 11));
        Assert.Equal(new double?[] { null, null, 2, 3 }, TechnicalIndicators.SmaSeries([1, 2, 3, 4], 3));

        // EMA zaczynana od średniej: przy równym wzroście opóźnia się stale o (n - 1) / 2.
        var ema = TechnicalIndicators.EmaSeries(values, 3);
        Assert.Equal(new double?[] { null, null, 2, 3, 4 }, ema.Take(5));
        Assert.Equal(9, ema[^1]);
    }

    [Fact]
    public void Rsi_uses_wilder_smoothing()
    {
        Assert.Equal(50, TechnicalIndicators.Rsi([1, 2, 3, 2], 2)); // średnie 1 i 0, potem spadek: 0,5 i 0,5
        Assert.Equal(100 - 100 / 3d, TechnicalIndicators.Rsi([1, 2, 3, 4, 3], 3)!.Value, 9); // 2/3 i 1/3 → RS = 2
        Assert.Equal(100, TechnicalIndicators.Rsi([1, 2, 3, 4, 5], 3));
        Assert.Equal(50, TechnicalIndicators.Rsi([5, 5, 5, 5, 5], 3));
        Assert.Null(TechnicalIndicators.Rsi([1, 2, 3], 3));
    }

    [Fact]
    public void Macd_of_a_steady_trend_is_the_difference_of_the_lags_and_bollinger_bands_use_population_deviation()
    {
        var linear = Enumerable.Range(0, 80).Select(i => (double)i).ToList();
        var macd = TechnicalIndicators.Macd(linear)!;
        Assert.Equal(7, macd.Macd, 9); // opóźnienia EMA 26 i EMA 12: 12,5 - 5,5
        Assert.Equal(7, macd.Signal, 9);
        Assert.Equal(0, macd.Histogram, 9);
        Assert.Null(TechnicalIndicators.Macd(linear.Take(30).ToList()));

        var closes = Enumerable.Repeat(9d, 10).Concat(Enumerable.Repeat(11d, 10)).ToList();
        var bands = TechnicalIndicators.Bollinger(closes)!;
        Assert.Equal((12, 10, 8), (bands.Upper, bands.Middle, bands.Lower));
        Assert.Equal(0.4, bands.Width, 9);
        Assert.Equal(0.75, bands.PercentB(11), 9);
    }

    [Fact]
    public void Atr_volatility_and_drawdown()
    {
        var bars = Enumerable.Range(0, 30).Select(i => new IndicatorBar(Start.AddDays(i), 100, 100, 101, 99)).ToList();
        Assert.Equal(2, TechnicalIndicators.Atr(bars)!.Value, 9);
        // Bez maksimum i minimum - zakres z samych zamknięć (luka między sesjami).
        Assert.Equal(1, TechnicalIndicators.Atr(Bars(10, 11, 10, 11, 10, 11, 10, 11, 10, 11, 10, 11, 10, 11, 10, 11))!.Value, 9);

        var swing = Enumerable.Range(0, 253).Select(i => i % 2 == 0 ? 100d : 102d).ToList();
        Assert.InRange(TechnicalIndicators.Volatility(swing)!.Value, 0.31, 0.32); // ±1,98% dziennie × √252
        Assert.Equal(0, TechnicalIndicators.Volatility(Enumerable.Repeat(50d, 60).ToList()));
        Assert.Null(TechnicalIndicators.Volatility([1, 2, 3]));

        Assert.Equal(0.25, TechnicalIndicators.MaxDrawdown([100, 120, 90, 130, 117])!.Value, 9);
    }

    [Fact]
    public void Last_cross_returns_and_resampling()
    {
        var bars = Bars(5, 4, 3, 2, 1, 2, 3, 4, 5);
        Assert.Equal(new AverageCross(Start.AddDays(6), Golden: true), TechnicalIndicators.LastCross(bars, 2, 3));
        Assert.Equal(new AverageCross(Start.AddDays(4), Golden: false), TechnicalIndicators.LastCross(Bars(1, 2, 3, 2, 1, 0.5), 2, 3));

        Assert.Equal(0.25, TechnicalIndicators.ChangeSince(Bars(4, 5, 6, 5), Start)!.Value, 9);
        Assert.Equal(5 / 6d - 1, TechnicalIndicators.ChangeSince(Bars(4, 5, 6, 5), Start.AddDays(2))!.Value, 9);
        Assert.Null(TechnicalIndicators.ChangeSince(bars, Start.AddDays(-1)));

        // Tydzień od poniedziałku: zamknięcie z piątku, skrajne ceny i suma wolumenu; miesiąc - ostatnia sesja miesiąca.
        List<IndicatorBar> days =
        [
            new(new DateOnly(2026, 11, 2), 10, 9, 11, 8, 100), new(new DateOnly(2026, 11, 6), 12, 10, 13, 9.5, 50),
            new(new DateOnly(2026, 11, 9), 11, 12, 12, 10, 70), new(new DateOnly(2026, 12, 1), 15),
        ];
        var weeks = TechnicalIndicators.Weekly(days);
        Assert.Equal(3, weeks.Count);
        Assert.Equal(new IndicatorBar(new DateOnly(2026, 11, 6), 12, 9, 13, 8, 150), weeks[0]);
        var months = TechnicalIndicators.Monthly(days);
        Assert.Equal([(new DateOnly(2026, 11, 9), 11d), (new DateOnly(2026, 12, 1), 15d)], months.Select(m => (m.Date, m.Close)));
    }

    [Fact]
    public void Snapshot_gathers_all_indicators_for_the_last_session()
    {
        var bars = Enumerable.Range(0, 300).Select(i => new IndicatorBar(Start.AddDays(i), 100 + i, Volume: 1000 + i)).ToList();
        var s = TechnicalIndicators.Snapshot(bars)!;
        Assert.Equal((bars[^1].Date, 399d, 300), (s.Date, s.Close, s.Sessions));
        Assert.Equal(389.5, s.Sma20!.Value, 9);
        Assert.Equal(299.5, s.Sma200!.Value, 9);
        Assert.Equal(100, s.Rsi14);
        Assert.Equal(399, s.High52Weeks);
        Assert.Equal(100, s.Low52Weeks); // cała historia mieści się w ostatnim roku
        Assert.Equal(0, s.MaxDrawdown1Year);
        Assert.Equal(1289.5, s.AverageVolume20!.Value, 9);
        Assert.Null(s.LastCross); // SMA 50 cały czas nad SMA 200
        Assert.Null(TechnicalIndicators.Snapshot([]));
    }
}
