namespace FinTeczka.Domain.Market;

/// <summary>Średni kurs NBP (tabela A): ile PLN za 1 jednostkę waluty, z dnia publikacji.</summary>
public class FxRate
{
    public string Currency { get; set; } = string.Empty;
    public DateOnly Date { get; set; }
    public decimal Rate { get; set; }
    public string? TableNumber { get; set; }
}
