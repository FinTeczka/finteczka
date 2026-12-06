namespace FinTeczka.Domain.Market;

/// <summary>
/// Wskaźnik cen towarów i usług konsumpcyjnych GUS, "analogiczny miesiąc poprzedniego roku = 100".
/// Np. 104.9 oznacza inflację r/r 4,9%.
/// </summary>
public class InflationRate
{
    public int Year { get; set; }
    public int Month { get; set; }
    public decimal CpiIndex { get; set; }

    /// <summary>Wskaźnik „poprzedni miesiąc = 100” (np. 100,3) - z niego poziom cen do stóp realnych.</summary>
    public decimal? MonthIndex { get; set; }

    public decimal InflationPercent => CpiIndex - 100m;
}
