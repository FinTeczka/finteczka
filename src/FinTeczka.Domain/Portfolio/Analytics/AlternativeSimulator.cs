namespace FinTeczka.Domain.Portfolio;

/// <summary>Wynik inwestowania tych samych wpłat i wypłat w inny instrument (np. ETF na S&amp;P 500, obligacje indeksowane inflacją).</summary>
public sealed record AlternativeResult
{
    public required string Name { get; init; }
    public bool Available { get; init; }
    /// <summary>Od kiedy alternatywa ma dane (gdy nie obejmuje całego okresu - powód braku wyniku).</summary>
    public DateOnly? DataFrom { get; init; }
    public decimal EndValue { get; init; }
    public double? Xirr { get; init; }
    /// <summary>Wartość alternatywy na koniec każdego miesiąca (i ostatni dzień).</summary>
    public IReadOnlyList<(DateOnly Date, decimal Value)> Series { get; init; } = [];
    /// <summary>Wypłaty większe od wartości alternatywy - nadwyżka pominięta (porównanie przybliżone).</summary>
    public bool WithdrawalsExceeded { get; init; }
    /// <summary>Notowania zaczynają się nieco po początku okresu - wcześniejsze wpłaty kupiły jednostki po pierwszej dostępnej cenie.</summary>
    public bool LateStart { get; init; }
}

/// <summary>
/// „Gdybym te same kwoty w tych samych dniach wkładał w X”: stan początkowy i każda wpłata kupują jednostki po cenie z dnia
/// (w PLN), wypłaty je sprzedają. Wynik: wartość na koniec i XIRR z tych samych przepływów.
/// </summary>
public static class AlternativeSimulator
{
    /// <summary>Największe opóźnienie początku notowań, przy którym wcześniejsze wpłaty wycenia się pierwszą dostępną ceną.</summary>
    public const int MaxLateStartDays = 120;

    /// <param name="unitPricePln">Cena jednostki alternatywy w PLN na dzień (null - brak danych).</param>
    public static AlternativeResult Simulate(string name, IReadOnlyList<DailyValue> history, Func<DateOnly, decimal?> unitPricePln, DateOnly? dataFrom = null)
    {
        if (history.Count < 2)
        {
            return new AlternativeResult { Name = name };
        }

        var first = history[0];
        var startValue = first.Value - first.NetFlow;
        var late = dataFrom is { } from && from > first.Date.AddDays(7);
        if (late && dataFrom!.Value.DayNumber - first.Date.DayNumber > MaxLateStartDays)
        {
            return new AlternativeResult { Name = name, DataFrom = dataFrom };
        }

        if (late)
        {
            var dataStart = dataFrom!.Value;
            var firstPrice = unitPricePln(dataStart);
            var quoted = unitPricePln;
            unitPricePln = d => d < dataStart ? firstPrice : quoted(d);
        }

        if (unitPricePln(first.Date) is not > 0)
        {
            return new AlternativeResult { Name = name, DataFrom = dataFrom };
        }

        decimal units = 0;
        var exceeded = false;
        var series = new List<(DateOnly, decimal)>();
        var flows = new List<(DateOnly Date, decimal Amount)>();
        decimal lastPrice = 0;
        for (var i = 0; i < history.Count; i++)
        {
            var day = history[i];
            var price = unitPricePln(day.Date) is { } p && p > 0 ? p : lastPrice;
            lastPrice = price;
            var flow = i == 0 ? startValue + day.NetFlow : day.NetFlow;
            if (flow != 0 && price > 0)
            {
                units += flow / price;
                if (units < 0)
                {
                    exceeded = true;
                    units = 0;
                }
            }

            if (i == 0 && startValue > 0)
            {
                flows.Add((day.Date, -startValue));
            }

            if (day.NetFlow != 0)
            {
                flows.Add((day.Date, -day.NetFlow));
            }

            if (i == history.Count - 1 || history[i + 1].Date.Month != day.Date.Month || history[i + 1].Date.Year != day.Date.Year)
            {
                series.Add((day.Date, units * price));
            }
        }

        var endValue = units * lastPrice;
        flows.Add((history[^1].Date, endValue));
        return new AlternativeResult
        {
            Name = name,
            Available = true,
            DataFrom = dataFrom,
            EndValue = endValue,
            Xirr = Portfolio.Xirr.Calculate(flows),
            Series = series,
            WithdrawalsExceeded = exceeded,
            LateStart = late,
        };
    }
}
