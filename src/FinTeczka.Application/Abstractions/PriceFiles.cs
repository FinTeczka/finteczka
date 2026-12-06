namespace FinTeczka.Application.Abstractions;

/// <summary>
/// Wiersz pliku kursów: numer wiersza w pliku, dzień, symbol albo ISIN, kurs i waluta - tak, jak odczytano (null - pusta komórka
/// albo wartość nieczytelna, <see cref="Problem"/> mówi, co jest nie tak).
/// </summary>
public sealed record PriceFileRow(int Line, DateOnly? Date, string Key, decimal? Price, string? Currency, string? Problem);

/// <summary>
/// Plik kursów (CSV albo arkusz XLSX): kolumny dzień; symbol albo ISIN; kurs; waluta (opcjonalnie) - rozpoznawane po nagłówku (np. „Data”,
/// „Symbol”/„ISIN”, „Kurs”/„Cena”, „Waluta”), bez nagłówka - w tej kolejności. Implementacja: <c>Infrastructure/Import/Prices/PriceFileReader</c>.
/// </summary>
public interface IPriceFileReader
{
    /// <summary>Wiersze danych pliku (bez nagłówka i pustych wierszy). Plik nieczytelny - <c>DomainException</c>.</summary>
    IReadOnlyList<PriceFileRow> Read(byte[] content);
}
