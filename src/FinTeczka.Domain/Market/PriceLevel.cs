namespace FinTeczka.Domain.Market;

/// <summary>
/// Poziom cen konsumpcyjnych z łańcucha wskaźników GUS „poprzedni miesiąc = 100” - do przeliczania kwot na złote
/// o sile nabywczej z innego dnia (stopy realne). Dzień ma poziom swojego miesiąca; po ostatnim odczycie - ostatni znany.
/// </summary>
public sealed class PriceLevel
{
    private readonly SortedDictionary<int, decimal> _levels = [];

    public PriceLevel(IEnumerable<InflationRate> rates)
    {
        decimal level = 100;
        int? previous = null;
        foreach (var r in rates.Where(r => r.MonthIndex is > 0).OrderBy(r => r.Year).ThenBy(r => r.Month))
        {
            var key = Key(r.Year, r.Month);
            // Przerwa w danych przerywa łańcuch - poziomy sprzed przerwy byłyby nieporównywalne.
            if (previous is { } p && key != Next(p))
            {
                _levels.Clear();
                level = 100;
            }

            level *= r.MonthIndex!.Value / 100m;
            _levels[key] = level;
            previous = key;
        }
    }

    public bool IsEmpty => _levels.Count == 0;

    /// <summary>Ostatni miesiąc z odczytem GUS.</summary>
    public (int Year, int Month)? Latest => _levels.Count == 0 ? null : (_levels.Keys.Last() / 100, _levels.Keys.Last() % 100);

    /// <summary>Poziom cen w miesiącu daty (null przed pierwszym odczytem).</summary>
    public decimal? At(DateOnly date)
    {
        if (_levels.Count == 0)
        {
            return null;
        }

        var key = Key(date.Year, date.Month);
        if (_levels.TryGetValue(key, out var level))
        {
            return level;
        }

        var last = _levels.Keys.Last();
        return key > last ? _levels[last] : null;
    }

    private static int Key(int year, int month) => year * 100 + month;

    private static int Next(int key) => key % 100 == 12 ? (key / 100 + 1) * 100 + 1 : key + 1;
}
