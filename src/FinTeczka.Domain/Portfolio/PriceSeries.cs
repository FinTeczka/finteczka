using FinTeczka.Domain.Instruments;

namespace FinTeczka.Domain.Portfolio;

/// <summary>Posortowane notowania jednego instrumentu - szybkie "cena na dzień lub ostatnia wcześniejsza".</summary>
public sealed class PriceSeries
{
    private readonly DateOnly[] _dates;
    private readonly decimal[] _closes;

    public PriceSeries(IEnumerable<PricePoint> points)
    {
        var ordered = points.GroupBy(p => p.Date).Select(g => g.Last()).OrderBy(p => p.Date).ToArray();
        _dates = ordered.Select(p => p.Date).ToArray();
        _closes = ordered.Select(p => p.Close).ToArray();
    }

    public int Count => _dates.Length;
    public DateOnly? FirstDate => _dates.Length > 0 ? _dates[0] : null;
    public DateOnly? LastDate => _dates.Length > 0 ? _dates[^1] : null;

    public decimal? OnOrBefore(DateOnly date)
    {
        var idx = Array.BinarySearch(_dates, date);
        if (idx < 0)
        {
            idx = ~idx - 1;
        }

        return idx >= 0 ? _closes[idx] : null;
    }

    public IEnumerable<(DateOnly Date, decimal Close)> Points => _dates.Zip(_closes);
}
