namespace FinTeczka.Domain.Market;

/// <summary>Sesja do wskaźników technicznych (w walucie waloru). Bez maksimum i minimum wskaźniki zakresu liczą się z samych zamknięć.</summary>
public readonly record struct IndicatorBar(DateOnly Date, double Close, double? Open = null, double? High = null, double? Low = null, long? Volume = null)
{
    /// <summary>Maksimum sesji - nie niższe niż zamknięcie (dane z różnych źródeł bywają niespójne).</summary>
    public double HighOrClose => Math.Max(High ?? Close, Close);

    public double LowOrClose => Math.Min(Low ?? Close, Close);
}

public sealed record MacdReading(double Macd, double Signal, double Histogram);

public sealed record BollingerReading(double Upper, double Middle, double Lower)
{
    /// <summary>Szerokość wstęgi względem średniej (0,10 = 10%).</summary>
    public double Width => Middle == 0 ? 0 : (Upper - Lower) / Middle;

    /// <summary>Położenie kursu we wstędze: 0 - dolna linia, 1 - górna (poza wstęgą - poniżej 0 albo powyżej 1).</summary>
    public double PercentB(double close) => Upper == Lower ? 0.5 : (close - Lower) / (Upper - Lower);
}

/// <summary>Ostatnie przecięcie średnich: złoty krzyż (krótsza przebija dłuższą od dołu) albo krzyż śmierci.</summary>
public sealed record AverageCross(DateOnly Date, bool Golden);

/// <summary>Wskaźniki na ostatnią sesję - do opisu sytuacji waloru (np. dla analizy przez AI).</summary>
public sealed record TechnicalSnapshot(
    DateOnly Date,
    double Close,
    int Sessions,
    double? Sma20,
    double? Sma50,
    double? Sma200,
    double? Ema12,
    double? Ema26,
    MacdReading? Macd,
    double? Rsi14,
    BollingerReading? Bollinger,
    double? Atr14,
    double High52Weeks,
    double Low52Weeks,
    double? Volatility,
    double? MaxDrawdown1Year,
    double? AverageVolume20,
    long? LastVolume,
    AverageCross? LastCross);

/// <summary>
/// Klasyczne wskaźniki analizy technicznej z dziennych notowań (rosnąco po dacie): średnie kroczące, MACD, RSI i ATR (wygładzanie Wildera),
/// wstęgi Bollingera, zmienność roczna, największe obsunięcie, przecięcia średnich oraz notowania tygodniowe i miesięczne.
/// </summary>
public static class TechnicalIndicators
{
    public const int TradingDaysPerYear = 252;

    /// <summary>Sesje do wskaźników wygładzanych wykładniczo - starsze nie zmieniają już wyniku, a liczenie z całej historii trwałoby dłużej.</summary>
    private const int SmoothingWindow = 400;

    /// <summary>Średnia z ostatnich <paramref name="period"/> wartości; null - za krótka historia.</summary>
    public static double? Sma(IReadOnlyList<double> values, int period)
    {
        if (period <= 0 || values.Count < period)
        {
            return null;
        }

        var sum = 0d;
        for (var i = values.Count - period; i < values.Count; i++)
        {
            sum += values[i];
        }

        return sum / period;
    }

    /// <summary>Średnia krocząca dla każdej sesji (null - za mało wcześniejszych sesji).</summary>
    public static double?[] SmaSeries(IReadOnlyList<double> values, int period)
    {
        var result = new double?[values.Count];
        if (period <= 0)
        {
            return result;
        }

        var sum = 0d;
        for (var i = 0; i < values.Count; i++)
        {
            sum += values[i];
            if (i >= period)
            {
                sum -= values[i - period];
            }

            if (i >= period - 1)
            {
                result[i] = sum / period;
            }
        }

        return result;
    }

    /// <summary>Wykładnicza średnia krocząca (k = 2 / (n + 1)), zaczynana od zwykłej średniej z pierwszych <paramref name="period"/> wartości.</summary>
    public static double?[] EmaSeries(IReadOnlyList<double> values, int period)
    {
        var result = new double?[values.Count];
        if (period <= 0 || values.Count < period)
        {
            return result;
        }

        var k = 2d / (period + 1);
        var ema = 0d;
        for (var i = 0; i < period; i++)
        {
            ema += values[i];
        }

        ema /= period;
        result[period - 1] = ema;
        for (var i = period; i < values.Count; i++)
        {
            ema = values[i] * k + ema * (1 - k);
            result[i] = ema;
        }

        return result;
    }

    /// <summary>RSI Wildera (0-100): średnie wzrostów i spadków wygładzane (n - 1) / n; same wzrosty - 100, brak zmian - 50.</summary>
    public static double? Rsi(IReadOnlyList<double> closes, int period = 14)
    {
        if (period <= 0 || closes.Count <= period)
        {
            return null;
        }

        double gain = 0, loss = 0;
        for (var i = 1; i <= period; i++)
        {
            var change = closes[i] - closes[i - 1];
            gain += Math.Max(change, 0);
            loss += Math.Max(-change, 0);
        }

        gain /= period;
        loss /= period;
        for (var i = period + 1; i < closes.Count; i++)
        {
            var change = closes[i] - closes[i - 1];
            gain = (gain * (period - 1) + Math.Max(change, 0)) / period;
            loss = (loss * (period - 1) + Math.Max(-change, 0)) / period;
        }

        if (loss == 0)
        {
            return gain == 0 ? 50 : 100;
        }

        return 100 - 100 / (1 + gain / loss);
    }

    /// <summary>MACD (EMA 12 - EMA 26), linia sygnału (EMA 9 z MACD) i histogram (MACD - sygnał).</summary>
    public static MacdReading? Macd(IReadOnlyList<double> closes, int fast = 12, int slow = 26, int signal = 9)
    {
        var fastEma = EmaSeries(closes, fast);
        var slowEma = EmaSeries(closes, slow);
        var macd = new List<double>();
        for (var i = 0; i < closes.Count; i++)
        {
            if (fastEma[i] is { } f && slowEma[i] is { } s)
            {
                macd.Add(f - s);
            }
        }

        if (macd.Count < signal)
        {
            return null;
        }

        var line = macd[^1];
        var signalLine = EmaSeries(macd, signal)[^1]!.Value;
        return new MacdReading(line, signalLine, line - signalLine);
    }

    /// <summary>Wstęgi Bollingera: średnia z <paramref name="period"/> sesji ± <paramref name="width"/> odchylenia standardowe (populacji).</summary>
    public static BollingerReading? Bollinger(IReadOnlyList<double> closes, int period = 20, double width = 2)
    {
        if (Sma(closes, period) is not { } middle)
        {
            return null;
        }

        var variance = 0d;
        for (var i = closes.Count - period; i < closes.Count; i++)
        {
            variance += (closes[i] - middle) * (closes[i] - middle);
        }

        var deviation = Math.Sqrt(variance / period);
        return new BollingerReading(middle + width * deviation, middle, middle - width * deviation);
    }

    /// <summary>Średni prawdziwy zakres (ATR) Wildera: max(maksimum - minimum, |maksimum - poprzednie zamknięcie|, |minimum - poprzednie zamknięcie|).</summary>
    public static double? Atr(IReadOnlyList<IndicatorBar> bars, int period = 14)
    {
        if (period <= 0 || bars.Count <= period)
        {
            return null;
        }

        double TrueRange(int i)
        {
            var high = bars[i].HighOrClose;
            var low = bars[i].LowOrClose;
            var previous = bars[i - 1].Close;
            return Math.Max(high - low, Math.Max(Math.Abs(high - previous), Math.Abs(low - previous)));
        }

        var atr = 0d;
        for (var i = 1; i <= period; i++)
        {
            atr += TrueRange(i);
        }

        atr /= period;
        for (var i = period + 1; i < bars.Count; i++)
        {
            atr = (atr * (period - 1) + TrueRange(i)) / period;
        }

        return atr;
    }

    /// <summary>Zmienność roczna (0,25 = 25%): odchylenie standardowe dziennych logarytmicznych stóp zwrotu z ostatnich sesji × √252.</summary>
    public static double? Volatility(IReadOnlyList<double> closes, int sessions = TradingDaysPerYear)
    {
        var returns = new List<double>();
        for (var i = Math.Max(1, closes.Count - sessions); i < closes.Count; i++)
        {
            if (closes[i - 1] > 0 && closes[i] > 0)
            {
                returns.Add(Math.Log(closes[i] / closes[i - 1]));
            }
        }

        if (returns.Count < 20)
        {
            return null;
        }

        var mean = returns.Average();
        var variance = returns.Sum(r => (r - mean) * (r - mean)) / (returns.Count - 1);
        return Math.Sqrt(variance * TradingDaysPerYear);
    }

    /// <summary>Największy spadek od szczytu do dołka (0,30 = 30%).</summary>
    public static double? MaxDrawdown(IReadOnlyList<double> closes)
    {
        if (closes.Count < 2)
        {
            return null;
        }

        var peak = closes[0];
        var worst = 0d;
        foreach (var close in closes)
        {
            peak = Math.Max(peak, close);
            if (peak > 0)
            {
                worst = Math.Max(worst, 1 - close / peak);
            }
        }

        return worst;
    }

    /// <summary>Ostatnie przecięcie średnich (domyślnie SMA 50 i SMA 200); null - brak przecięcia w historii, w której obie istnieją.</summary>
    public static AverageCross? LastCross(IReadOnlyList<IndicatorBar> bars, int fast = 50, int slow = 200)
    {
        var closes = bars.Select(b => b.Close).ToList();
        var fastLine = SmaSeries(closes, fast);
        var slowLine = SmaSeries(closes, slow);
        for (var i = closes.Count - 1; i > 0; i--)
        {
            if (fastLine[i] is not { } f || slowLine[i] is not { } s || fastLine[i - 1] is not { } fp || slowLine[i - 1] is not { } sp)
            {
                break;
            }

            if (fp <= sp && f > s)
            {
                return new AverageCross(bars[i].Date, Golden: true);
            }

            if (fp >= sp && f < s)
            {
                return new AverageCross(bars[i].Date, Golden: false);
            }
        }

        return null;
    }

    /// <summary>Zmiana kursu ostatniej sesji względem ostatniej sesji nie późniejszej niż <paramref name="day"/> (0,12 = +12%); null - historia zaczyna się później.</summary>
    public static double? ChangeSince(IReadOnlyList<IndicatorBar> bars, DateOnly day)
    {
        if (bars.Count == 0 || bars[0].Date > day)
        {
            return null;
        }

        int lo = 0, hi = bars.Count - 1;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (bars[mid].Date <= day)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return bars[lo].Close > 0 ? bars[^1].Close / bars[lo].Close - 1 : null;
    }

    /// <summary>Notowania tygodniowe (tydzień od poniedziałku): data i zamknięcie ostatniej sesji, otwarcie pierwszej, skrajne ceny i suma wolumenu.</summary>
    public static IReadOnlyList<IndicatorBar> Weekly(IReadOnlyList<IndicatorBar> bars) =>
        Resample(bars, d => d.AddDays(-(((int)d.DayOfWeek + 6) % 7)));

    /// <summary>Notowania miesięczne - jak <see cref="Weekly"/>, w miesiącach kalendarzowych.</summary>
    public static IReadOnlyList<IndicatorBar> Monthly(IReadOnlyList<IndicatorBar> bars) => Resample(bars, d => new DateOnly(d.Year, d.Month, 1));

    private static List<IndicatorBar> Resample(IReadOnlyList<IndicatorBar> bars, Func<DateOnly, DateOnly> periodOf)
    {
        var result = new List<IndicatorBar>();
        var i = 0;
        while (i < bars.Count)
        {
            var period = periodOf(bars[i].Date);
            var j = i;
            while (j + 1 < bars.Count && periodOf(bars[j + 1].Date) == period)
            {
                j++;
            }

            var high = double.MinValue;
            var low = double.MaxValue;
            long? volume = null;
            for (var k = i; k <= j; k++)
            {
                high = Math.Max(high, bars[k].HighOrClose);
                low = Math.Min(low, bars[k].LowOrClose);
                if (bars[k].Volume is { } v)
                {
                    volume = (volume ?? 0) + v;
                }
            }

            result.Add(new IndicatorBar(bars[j].Date, bars[j].Close, bars[i].Open ?? bars[i].Close, high, low, volume));
            i = j + 1;
        }

        return result;
    }

    /// <summary>Wszystkie wskaźniki na ostatnią sesję; null - brak notowań.</summary>
    public static TechnicalSnapshot? Snapshot(IReadOnlyList<IndicatorBar> bars)
    {
        if (bars.Count == 0)
        {
            return null;
        }

        var last = bars[^1];
        var closes = bars.Select(b => b.Close).ToList();
        var recent = bars.Count > SmoothingWindow ? bars.Skip(bars.Count - SmoothingWindow).ToList() : bars;
        var recentCloses = recent.Select(b => b.Close).ToList();
        var year = bars.Where(b => b.Date > last.Date.AddYears(-1)).ToList();
        var volumes = bars.Skip(Math.Max(0, bars.Count - 20)).Where(b => b.Volume is > 0).Select(b => (double)b.Volume!.Value).ToList();

        return new TechnicalSnapshot(
            last.Date, last.Close, bars.Count,
            Sma(closes, 20), Sma(closes, 50), Sma(closes, 200),
            EmaSeries(recentCloses, 12)[^1], EmaSeries(recentCloses, 26)[^1],
            Macd(recentCloses), Rsi(recentCloses), Bollinger(closes), Atr(recent),
            year.Max(b => b.HighOrClose), year.Min(b => b.LowOrClose),
            Volatility(closes), MaxDrawdown(year.Select(b => b.Close).ToList()),
            volumes.Count >= 5 ? volumes.Average() : null,
            last.Volume,
            LastCross(bars));
    }
}
