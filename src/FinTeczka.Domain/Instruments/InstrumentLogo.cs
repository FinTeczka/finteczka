namespace FinTeczka.Domain.Instruments;

/// <summary>Ikona tickera pobrana automatycznie (lub wygenerowana) i przechowywana w magazynie danych.</summary>
public class InstrumentLogo
{
    public Guid InstrumentId { get; set; }
    public string ContentType { get; set; } = "image/png";
    public byte[] Data { get; set; } = [];
    public string Source { get; set; } = string.Empty;
    public DateTime FetchedAtUtc { get; set; } = DateTime.UtcNow;
    /// <summary>Pochodzenie logotypu.</summary>
    public DataOrigin Origin { get; set; }
}
