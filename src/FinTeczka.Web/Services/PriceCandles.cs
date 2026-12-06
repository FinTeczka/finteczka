using System.Globalization;

namespace FinTeczka.Web.Services;

/// <summary>
/// Świeca notowań na wykresie waloru: jeden dzień albo - po zgrupowaniu (<see cref="PriceCandles.Group"/>) - tydzień, miesiąc, kwartał, rok.
/// </summary>
public sealed class PriceCandle
{
    /// <summary>Dzień notowania; dla grupy - ostatni dzień notowań grupy (ostatnia świeca stoi zawsze na ostatnim notowaniu).</summary>
    public DateTime Date { get; set; }
    /// <summary>Pierwszy dzień notowań grupy; null - świeca dzienna.</summary>
    public DateTime? From { get; set; }
    public double Close { get; set; }
    public double Open { get; set; }
    public double High { get; set; }
    public double Low { get; set; }
    public double Volume { get; set; }
}

/// <summary>Okres jednej świecy.</summary>
public enum CandleUnit
{
    Day = 0,
    Week = 1,
    Month = 2,
    Quarter = 3,
    Year = 4,
}

/// <summary>
/// Grupowanie świec według widocznego okresu: rok notowań to świece dzienne, kilka lat - tygodniowe, kilkanaście - miesięczne. Kilka tysięcy
/// świec dziennych na wykresie szerokim na tysiąc pikseli zlewa się w pasek (świeca ma ułamek piksela), a każda jest osobnym elementem strony.
/// Po przybliżeniu do krótszego okresu wracają świece dzienne.
/// </summary>
public static class PriceCandles
{
    /// <summary>Najwięcej świec na wykresie - nieco ponad rok sesji, więc okres „1R” zostaje dzienny.</summary>
    public const int Max = 280;

    /// <summary>Najkrótszy okres świecy, przy którym tyle dni notowań daje najwyżej <see cref="Max"/> świec (tydzień to 5 sesji, miesiąc około 21).</summary>
    public static CandleUnit UnitFor(int tradingDays) => tradingDays switch
    {
        <= Max => CandleUnit.Day,
        <= Max * 5 => CandleUnit.Week,
        <= Max * 21 => CandleUnit.Month,
        <= Max * 63 => CandleUnit.Quarter,
        _ => CandleUnit.Year,
    };

    /// <summary>
    /// Świece okresów z dziennych (w kolejności dat): otwarcie pierwszego dnia, zamknięcie ostatniego, największe maksimum, najmniejsze
    /// minimum, suma obrotu. Dzień bez otwarcia, maksimum albo minimum liczy się ceną zamknięcia. Okres dzienny zwraca tę samą listę.
    /// </summary>
    public static IReadOnlyList<PriceCandle> Group(IReadOnlyList<PriceCandle> days, CandleUnit unit)
    {
        if (unit == CandleUnit.Day || days.Count == 0)
        {
            return days;
        }

        var result = new List<PriceCandle>();
        PriceCandle? current = null;
        var key = int.MinValue;
        foreach (var day in days)
        {
            var dayKey = Key(day.Date, unit);
            if (current is null || dayKey != key)
            {
                key = dayKey;
                current = new PriceCandle
                {
                    From = day.Date, Date = day.Date, Open = day.Open > 0 ? day.Open : day.Close, Close = day.Close,
                    High = day.High > 0 ? day.High : day.Close, Low = day.Low > 0 ? day.Low : day.Close, Volume = day.Volume,
                };
                result.Add(current);
                continue;
            }

            current.Date = day.Date;
            current.Close = day.Close;
            current.High = Math.Max(current.High, day.High > 0 ? day.High : day.Close);
            current.Low = Math.Min(current.Low, day.Low > 0 ? day.Low : day.Close);
            current.Volume += day.Volume;
        }

        return result;
    }

    /// <summary>Nazwa okresu świec w dopisku przy przełączniku wykresu („świece tygodniowe”).</summary>
    public static string UnitName(CandleUnit unit) => unit switch
    {
        CandleUnit.Week => "tygodniowe",
        CandleUnit.Month => "miesięczne",
        CandleUnit.Quarter => "kwartalne",
        CandleUnit.Year => "roczne",
        _ => "dzienne",
    };

    /// <summary>Okres świecy w dymku: dzień, „tydzień 16.11 - 20.11.2026”, „listopad 2026”, „IV kwartał 2026”, „2026”.</summary>
    public static string PeriodLabel(PriceCandle candle, CandleUnit unit, CultureInfo culture) => candle.From is not { } from ? candle.Date.ToString("dd.MM.yyyy", culture) : unit switch
    {
        CandleUnit.Week => $"tydzień {from.ToString("dd.MM", culture)} - {candle.Date.ToString("dd.MM.yyyy", culture)}",
        CandleUnit.Month => candle.Date.ToString("MMMM yyyy", culture),
        CandleUnit.Quarter => $"{Quarters[(candle.Date.Month - 1) / 3]} kwartał {candle.Date.Year}",
        CandleUnit.Year => candle.Date.Year.ToString(CultureInfo.InvariantCulture),
        _ => candle.Date.ToString("dd.MM.yyyy", culture),
    };

    private static readonly string[] Quarters = ["I", "II", "III", "IV"];

    private static int Key(DateTime date, CandleUnit unit) => unit switch
    {
        CandleUnit.Week => ISOWeek.GetYear(date) * 100 + ISOWeek.GetWeekOfYear(date),
        CandleUnit.Month => date.Year * 12 + date.Month - 1,
        CandleUnit.Quarter => date.Year * 4 + (date.Month - 1) / 3,
        _ => date.Year,
    };
}
