using System.Globalization;
using FinTeczka.Web.Services;

namespace FinTeczka.Web.Tests;

/// <summary>Grupowanie świec notowań według widocznego okresu: dobór okresu świecy i składanie świec dziennych.</summary>
public class PriceCandlesTests
{
    private static readonly CultureInfo Pl = CultureInfo.GetCultureInfo("pl-PL");

    private static PriceCandle Day(int year, int month, int day, double open, double high, double low, double close, double volume = 10) =>
        new() { Date = new DateTime(year, month, day), Open = open, High = high, Low = low, Close = close, Volume = volume };

    [Fact]
    public void Unit_grows_with_the_number_of_visible_sessions()
    {
        Assert.Equal(CandleUnit.Day, PriceCandles.UnitFor(252));          // rok sesji - świece dzienne
        Assert.Equal(CandleUnit.Day, PriceCandles.UnitFor(280));
        Assert.Equal(CandleUnit.Week, PriceCandles.UnitFor(281));
        Assert.Equal(CandleUnit.Week, PriceCandles.UnitFor(5 * 252));     // pięć lat - tygodniowe
        Assert.Equal(CandleUnit.Month, PriceCandles.UnitFor(10 * 252));   // dziesięć lat - miesięczne
        Assert.Equal(CandleUnit.Quarter, PriceCandles.UnitFor(40 * 252));
        Assert.Equal(CandleUnit.Year, PriceCandles.UnitFor(80 * 252));
    }

    [Fact]
    public void Daily_unit_returns_the_same_list()
    {
        IReadOnlyList<PriceCandle> days = [Day(2026, 11, 16, 10, 12, 9, 11)];

        Assert.Same(days, PriceCandles.Group(days, CandleUnit.Day));
    }

    [Fact]
    public void Week_candle_takes_first_open_last_close_and_the_extremes()
    {
        IReadOnlyList<PriceCandle> days =
        [
            Day(2026, 11, 16, 100, 104, 99, 103),      // poniedziałek
            Day(2026, 11, 17, 103, 110, 102, 108),
            Day(2026, 11, 20, 108, 109, 95, 97),       // piątek
            Day(2026, 11, 23, 97, 99, 96, 98),         // następny tydzień
        ];

        var weeks = PriceCandles.Group(days, CandleUnit.Week);

        Assert.Equal(2, weeks.Count);
        var first = weeks[0];
        Assert.Equal((100d, 110d, 95d, 97d, 30d), (first.Open, first.High, first.Low, first.Close, first.Volume));
        Assert.Equal((new DateTime(2026, 11, 16), new DateTime(2026, 11, 20)), (first.From, first.Date));     // świeca stoi na ostatnim dniu notowań okresu
        Assert.Equal(new DateTime(2026, 11, 23), weeks[1].Date);
        Assert.Equal("tydzień 16.11 - 20.11.2026", PriceCandles.PeriodLabel(first, CandleUnit.Week, Pl));
    }

    [Fact]
    public void Week_at_the_turn_of_the_year_stays_one_candle()
    {
        IReadOnlyList<PriceCandle> days = [Day(2025, 12, 30, 10, 11, 9, 10), Day(2026, 1, 2, 10, 12, 10, 12)];   // wtorek i piątek tego samego tygodnia

        Assert.Single(PriceCandles.Group(days, CandleUnit.Week));
        Assert.Equal(2, PriceCandles.Group(days, CandleUnit.Month).Count);
    }

    [Fact]
    public void Day_without_open_high_low_counts_by_its_close()
    {
        IReadOnlyList<PriceCandle> days = [Day(2026, 3, 2, 0, 0, 0, 50), Day(2026, 3, 3, 52, 55, 51, 54)];

        var month = PriceCandles.Group(days, CandleUnit.Month)[0];

        Assert.Equal((50d, 55d, 50d, 54d), (month.Open, month.High, month.Low, month.Close));
    }

    [Fact]
    public void Period_labels_name_the_month_quarter_and_year()
    {
        IReadOnlyList<PriceCandle> days = [Day(2026, 11, 2, 1, 2, 1, 2), Day(2026, 11, 30, 2, 3, 2, 3)];

        Assert.Equal("listopad 2026", PriceCandles.PeriodLabel(PriceCandles.Group(days, CandleUnit.Month)[0], CandleUnit.Month, Pl));
        Assert.Equal("IV kwartał 2026", PriceCandles.PeriodLabel(PriceCandles.Group(days, CandleUnit.Quarter)[0], CandleUnit.Quarter, Pl));
        Assert.Equal("2026", PriceCandles.PeriodLabel(PriceCandles.Group(days, CandleUnit.Year)[0], CandleUnit.Year, Pl));
        Assert.Equal("02.11.2026", PriceCandles.PeriodLabel(days[0], CandleUnit.Day, Pl));
        Assert.Equal("miesięczne", PriceCandles.UnitName(CandleUnit.Month));
    }
}
