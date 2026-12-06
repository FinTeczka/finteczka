namespace FinTeczka.Domain.Portfolio;

/// <summary>Stopa i zmienność w ruchomym oknie 12 miesięcy na dzień (z dziennego indeksu TWR).</summary>
public sealed record RollingPoint(DateOnly Date, double Return, double? Volatility);

/// <summary>Ryzyko w czasie: ruchome okno 12 miesięcy - kiedy portfel zarabiał, a kiedy był ryzykowny.</summary>
public static class RiskCalculator
{
    private const int Window = 365;
    private const double TradingDaysPerYear = 252;

    /// <summary>Punkt co tydzień (i ostatni dzień): stopa TWR za ostatnie 365 dni i roczna zmienność dziennych stóp z tego okna.</summary>
    public static IReadOnlyList<RollingPoint> Rolling(IReadOnlyList<PerformancePoint> series)
    {
        var result = new List<RollingPoint>();
        if (series.Count < 2 || series[^1].Date.DayNumber - series[0].Date.DayNumber < Window)
        {
            return result;
        }

        // Dzienne stopy z indeksu - jak w zmienności całego okresu: weekend doliczony do poniedziałku, dni bez zmiany (święta) pomijane.
        var daily = new List<(DateOnly Date, double R)>();
        for (var i = 1; i < series.Count; i++)
        {
            if (series[i - 1].TwrIndex > 0)
            {
                daily.Add((series[i].Date, series[i].TwrIndex / series[i - 1].TwrIndex - 1));
            }
        }

        var returns = PerformanceCalculator.SessionReturns(daily).Select(x => (Day: x.Date.DayNumber, x.R)).ToList();

        var startIndex = 0;
        var returnsFrom = 0;
        for (var i = 0; i < series.Count; i++)
        {
            var point = series[i];
            var day = point.Date.DayNumber;
            if (day - series[0].Date.DayNumber < Window || (i != series.Count - 1 && point.Date.DayOfWeek != DayOfWeek.Friday))
            {
                continue;
            }

            while (startIndex + 1 < series.Count && series[startIndex + 1].Date.DayNumber <= day - Window)
            {
                startIndex++;
            }

            while (returnsFrom < returns.Count && returns[returnsFrom].Day <= day - Window)
            {
                returnsFrom++;
            }

            var window = returns.Skip(returnsFrom).TakeWhile(r => r.Day <= day).Select(r => r.R).ToList();
            double? volatility = null;
            if (window.Count > 20)
            {
                var mean = window.Average();
                volatility = Math.Sqrt(window.Sum(x => (x - mean) * (x - mean)) / (window.Count - 1)) * Math.Sqrt(TradingDaysPerYear);
            }

            var startValue = series[startIndex].TwrIndex;
            if (startValue > 0)
            {
                result.Add(new RollingPoint(point.Date, point.TwrIndex / startValue - 1, volatility));
            }
        }

        return result;
    }
}
