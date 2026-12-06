namespace FinTeczka.Domain.Instruments;

/// <summary>Dzienne notowanie zamknięcia instrumentu (w walucie instrumentu).</summary>
public class PricePoint
{
    public Guid InstrumentId { get; set; }
    public DateOnly Date { get; set; }
    public decimal Close { get; set; }
    public decimal? Open { get; set; }
    public decimal? High { get; set; }
    public decimal? Low { get; set; }
    public long? Volume { get; set; }
    /// <summary>Pochodzenie świecy.</summary>
    public DataOrigin Origin { get; set; }
}
