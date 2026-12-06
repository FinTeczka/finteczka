using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Valuation;

namespace FinTeczka.Application.DataService;

/// <summary>Zamiana typów domeny na struktury wyników źródła danych rynkowych (<see cref="IMarketDataSource"/>) i z powrotem.</summary>
public static class MarketDataMapping
{
    public static MarketSession ToDto(this ExtendedSession session) =>
        session == ExtendedSession.PreMarket ? MarketSession.PreMarket : MarketSession.AfterHours;

    public static ExtendedSession ToDomain(this MarketSession session) =>
        session == MarketSession.PreMarket ? ExtendedSession.PreMarket : ExtendedSession.AfterHours;

    public static IntradaySpan ToSpan(this IntradayRange range) => range == IntradayRange.Week ? IntradaySpan.Week : IntradaySpan.Day;

    public static IntradayRange ToRange(this IntradaySpan span) => span == IntradaySpan.Week ? IntradayRange.Week : IntradayRange.Day;

    public static DateTimeOffset AsUtc(DateTime time) => new(DateTime.SpecifyKind(time, DateTimeKind.Utc));

    public static IntradayResponse ToDto(this IntradaySeries series) => new(
        series.Points.Select(p => new IntradayPointDto(AsUtc(p.TimeUtc), p.Price, p.Session?.ToDto(), p.Open, p.High, p.Low)).ToList(),
        series.PreviousClose, series.Currency, series.FirstSessionDate);

    public static IntradaySeries ToSeries(this IntradayResponse response) => new(
        response.Points.Select(p => new IntradayPoint(p.Time.UtcDateTime, p.Price, p.Session?.ToDomain(), p.Open, p.High, p.Low)).ToList(),
        response.PreviousClose, response.Currency, response.FirstSessionDate);

    public static SplitDto ToDto(this StockSplit split) => new(split.Date, split.Ratio);

    public static StockSplit ToDomain(this SplitDto split) => new() { Date = split.Date, Ratio = split.Ratio };
}
