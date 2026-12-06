using FinTeczka.Domain.Market;

namespace FinTeczka.Domain.Bonds;

/// <summary>Tablica wskaźników CPI r/r (analogiczny miesiąc poprzedniego roku = 100).</summary>
public sealed class CpiTable
{
    private readonly Dictionary<int, decimal> _values = [];

    public CpiTable(IEnumerable<InflationRate> rates)
    {
        foreach (var r in rates)
        {
            _values[Key(r.Year, r.Month)] = r.CpiIndex;
        }
    }

    public CpiTable(IEnumerable<(int Year, int Month, decimal Index)> rates)
        : this(rates.Select(r => new InflationRate { Year = r.Year, Month = r.Month, CpiIndex = r.Index }))
    {
    }

    public static CpiTable Empty { get; } = new(Array.Empty<InflationRate>());

    public int Count => _values.Count;

    public decimal? Get(int year, int month) => _values.TryGetValue(Key(year, month), out var v) ? v : null;

    public (int Year, int Month)? Latest
    {
        get
        {
            if (_values.Count == 0)
            {
                return null;
            }

            var max = _values.Keys.Max();
            return (max / 100, max % 100);
        }
    }

    /// <summary>Inflacja r/r z ostatniego odczytu w procentach (deflacja - 0, jak w oprocentowaniu obligacji); null - brak odczytów.</summary>
    public decimal? LatestInflationPercent => Latest is { } l && Get(l.Year, l.Month) is { } index ? Math.Max(0m, index - 100m) : null;

    /// <summary>
    /// Tablica uzupełniona o prognozę: miesiące po ostatnim odczycie (do <paramref name="until"/>) dostają
    /// stały wskaźnik <paramref name="assumedIndex"/> (np. 103,0 = inflacja 3%). Służy do symulacji wartości obligacji w przyszłości.
    /// </summary>
    public CpiTable WithProjection(decimal assumedIndex, DateOnly until)
    {
        var rates = _values.Select(kv => (kv.Key / 100, kv.Key % 100, kv.Value)).ToList();
        var start = Latest is { } l ? new DateOnly(l.Year, l.Month, 1).AddMonths(1) : new DateOnly(until.Year, 1, 1);
        for (var m = start; m <= until; m = m.AddMonths(1))
        {
            rates.Add((m.Year, m.Month, assumedIndex));
        }

        return new CpiTable(rates);
    }

    private static int Key(int year, int month) => year * 100 + month;
}
