namespace FinTeczka.Domain.Portfolio;

public sealed record PerformancePoint(DateOnly Date, decimal Value, decimal Invested, double TwrIndex, double Drawdown);

public sealed record PerformanceMetrics
{
    public DateOnly From { get; init; }
    public DateOnly To { get; init; }
    public int Days { get; init; }
    public decimal StartValue { get; init; }
    public decimal EndValue { get; init; }
    /// <summary>Suma przepływów zewnętrznych w okresie (wpłaty - wypłaty).</summary>
    public decimal NetFlows { get; init; }
    /// <summary>Zysk w okresie: wartość końcowa - początkowa - przepływy.</summary>
    public decimal Gain => EndValue - StartValue - NetFlows;
    /// <summary>Stopa zwrotu ważona czasem (TWR) za cały okres.</summary>
    public double Twr { get; init; }
    public double? TwrAnnualized { get; init; }
    /// <summary>Stopa zwrotu ważona kapitałem (MWR / XIRR), roczna.</summary>
    public double? Mwr { get; init; }
    public double MaxDrawdown { get; init; }
    public DateOnly? MaxDrawdownPeak { get; init; }
    public DateOnly? MaxDrawdownTrough { get; init; }
    public double? VolatilityAnnualized { get; init; }
    public double? Sharpe { get; init; }
    /// <summary>Jak Sharpe, ale ryzyko liczone tylko ze spadków (odchylenie ujemnych stóp dziennych).</summary>
    public double? Sortino { get; init; }
    /// <summary>Roczna stopa (CAGR) / maksymalne obsunięcie - ile zysku na jednostkę najgłębszego spadku.</summary>
    public double? Calmar { get; init; }
    public double? BestDay { get; init; }
    public double? WorstDay { get; init; }
    public DateOnly? BestDayDate { get; init; }
    public DateOnly? WorstDayDate { get; init; }
    public IReadOnlyList<PerformancePoint> Series { get; init; } = [];

    public static PerformanceMetrics Empty(DateOnly date) => new() { From = date, To = date };
}

/// <summary>Popularne wskaźniki efektywności portfela liczone z dziennej historii wartości.</summary>
public static class PerformanceCalculator
{
    private const double TradingDaysPerYear = 252;

    /// <summary>Stopy dni roboczych: stopy z soboty i niedzieli doliczone do poniedziałku, dni bez zmiany pominięte.</summary>
    internal static List<(DateOnly Date, double R)> SessionReturns(IEnumerable<(DateOnly Date, double R)> daily)
    {
        var result = new List<(DateOnly Date, double R)>();
        var weekend = 1.0;
        foreach (var (date, r) in daily.OrderBy(x => x.Date))
        {
            if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            {
                weekend *= 1 + r;
                continue;
            }

            var combined = weekend * (1 + r) - 1;
            weekend = 1.0;
            if (combined != 0 && !double.IsNaN(combined) && !double.IsInfinity(combined))
            {
                result.Add((date, combined));
            }
        }

        return result;
    }

    /// <param name="riskFreeRate">Roczna stopa wolna od ryzyka (np. 0.05) do wskaźnika Sharpe'a.</param>
    public static PerformanceMetrics Calculate(IReadOnlyList<DailyValue> history, double riskFreeRate = 0)
    {
        if (history.Count == 0)
        {
            return PerformanceMetrics.Empty(DateOnly.FromDateTime(DateTime.Today));
        }

        var series = new List<PerformancePoint>(history.Count);
        var returns = new List<(DateOnly Date, double R)>();
        double index = 1, peakIndex = 1, maxDd = 0;
        DateOnly? peakDate = history[0].Date, ddPeak = null, ddTrough = null;
        decimal invested = 0;
        decimal? prev = null;

        foreach (var d in history)
        {
            invested += d.NetFlow;
            // Wpłata pracuje od początku dnia (importy zapisują wpłatę i zakup z tą samą datą), wypłata - do jego końca:
            // r = (V_t - min(F_t, 0)) / (V_{t-1} + max(F_t, 0)) - 1. Inaczej wynik dnia na nowym kapitale dzieliłby się przez resztkę gotówki.
            var inflow = Math.Max(d.NetFlow, 0);
            if (prev is { } pv && pv + inflow > 0)
            {
                var r = (double)((d.Value - Math.Min(d.NetFlow, 0)) / (pv + inflow)) - 1;
                if (!double.IsNaN(r) && !double.IsInfinity(r) && r > -1)
                {
                    index *= 1 + r;
                    returns.Add((d.Date, r));
                }
            }

            if (index > peakIndex)
            {
                peakIndex = index;
                peakDate = d.Date;
            }

            var dd = peakIndex > 0 ? index / peakIndex - 1 : 0;
            if (dd < maxDd)
            {
                maxDd = dd;
                ddPeak = peakDate;
                ddTrough = d.Date;
            }

            series.Add(new PerformancePoint(d.Date, d.Value, invested, index, dd));
            prev = d.Value;
        }

        var first = history[0];
        var last = history[^1];
        var days = last.Date.DayNumber - first.Date.DayNumber;
        var twr = index - 1;
        double? annualized = days >= Xirr.YearDays && index > 0 ? Math.Pow(index, 365.0 / days) - 1 : null; // indeks ≤ 0 dałby NaN

        double? vol = null, sharpe = null, sortino = null;
        // Zmienność z dni sesyjnych: weekend łączony z poniedziałkiem (obligacje skarbowe zyskują codziennie, więc filtr „zmiana wartości”
        // wpuszczał weekendy), dni robocze bez zmiany (święta) pomijane.
        var active = SessionReturns(returns).Select(x => x.R).ToList();
        if (active.Count > 20)
        {
            var mean = active.Average();
            var variance = active.Sum(x => (x - mean) * (x - mean)) / (active.Count - 1);
            vol = Math.Sqrt(variance) * Math.Sqrt(TradingDaysPerYear);
            // Sharpe i Sortino tylko z rocznej stopy okresu ≥ 1 roku (jak CAGR i Calmar) - wykładnicze uracznianie miesiąca
            // daje skrajne wartości (+5% w styczniu => 81% rocznie, Sharpe ≈ 5).
            if (annualized is { } annualReturn)
            {
                sharpe = vol > 0 ? (annualReturn - riskFreeRate) / vol : null;
                var downside = Math.Sqrt(active.Sum(x => Math.Min(x, 0) * Math.Min(x, 0)) / active.Count) * Math.Sqrt(TradingDaysPerYear);
                sortino = downside > 0 ? (annualReturn - riskFreeRate) / downside : null;
            }
        }

        // XIRR: stan początkowy jako wpłata, przepływy, stan końcowy jako wypłata.
        var flows = new List<(DateOnly, decimal)>();
        var firstFlowIncluded = first.Value - first.NetFlow;
        if (firstFlowIncluded > 0)
        {
            flows.Add((first.Date, -firstFlowIncluded));
        }

        flows.AddRange(history.Where(h => h.NetFlow != 0).Select(h => (h.Date, -h.NetFlow)));
        flows.Add((last.Date, last.Value));

        var best = returns.Count > 0 ? returns.MaxBy(x => x.R) : default;
        var worst = returns.Count > 0 ? returns.MinBy(x => x.R) : default;

        return new PerformanceMetrics
        {
            From = first.Date,
            To = last.Date,
            Days = days,
            StartValue = first.Value - first.NetFlow,
            EndValue = last.Value,
            NetFlows = history.Sum(h => h.NetFlow),
            Twr = twr,
            TwrAnnualized = annualized,
            Mwr = Xirr.Calculate(flows),
            MaxDrawdown = maxDd,
            MaxDrawdownPeak = ddPeak,
            MaxDrawdownTrough = ddTrough,
            VolatilityAnnualized = vol,
            Sharpe = sharpe,
            Sortino = sortino,
            Calmar = annualized is { } cagr && maxDd < 0 ? cagr / -maxDd : null,
            BestDay = returns.Count > 0 ? best.R : null,
            WorstDay = returns.Count > 0 ? worst.R : null,
            BestDayDate = returns.Count > 0 ? best.Date : null,
            WorstDayDate = returns.Count > 0 ? worst.Date : null,
            Series = series,
        };
    }
}
