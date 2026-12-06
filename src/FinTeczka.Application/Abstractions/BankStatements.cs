using FinTeczka.Domain.Budget;

namespace FinTeczka.Application.Abstractions;

/// <summary>
/// Przypisanie kolumn pliku CSV z banku (indeksy kolumn od zera). Rozpoznawane po nagłówkach albo ustawione ręcznie, gdy format jest
/// nieznany - zapisane przy koncie bankowym i użyte przy kolejnych importach.
/// </summary>
public sealed class BankCsvLayout
{
    /// <summary>Numer wiersza z nagłówkami (od zera, wśród niepustych wierszy pliku).</summary>
    public int HeaderRow { get; set; }
    public char Separator { get; set; } = ';';
    public int? Date { get; set; }
    /// <summary>Kwota ze znakiem; zamiast niej - osobne kolumny obciążeń i uznań.</summary>
    public int? Amount { get; set; }
    public int? Debit { get; set; }
    public int? Credit { get; set; }
    public int? Currency { get; set; }
    public List<int> Description { get; set; } = [];
    public List<int> Counterparty { get; set; } = [];
    public List<int> CounterpartyAccount { get; set; } = [];
    public int? Category { get; set; }
    /// <summary>Własny rachunek (plik z kilku kont naraz, np. „Lista operacji” mBanku).</summary>
    public int? Account { get; set; }

    public bool IsUsable => Date is not null && (Amount is not null || Debit is not null || Credit is not null);
}

/// <summary>Operacja odczytana z wyciągu.</summary>
public sealed record ParsedBankRow(
    int Line,
    DateOnly Date,
    decimal Amount,
    string Currency,
    string Description,
    string? Counterparty,
    string? CounterpartyAccount,
    string? Category,
    string? AccountKey);

/// <summary>
/// Wynik odczytu pliku: rozpoznany bank i format, kolumny (do ręcznego przypisania), operacje i uwagi. Przy nierozpoznanych kolumnach
/// <see cref="Layout"/> to szkielet (wiersz nagłówków i separator) - <see cref="BankCsvLayout.IsUsable"/> = false.
/// </summary>
public sealed record BankStatementParseResult(
    BankKind DetectedBank,
    string Format,
    IReadOnlyList<string> Headers,
    BankCsvLayout? Layout,
    IReadOnlyList<ParsedBankRow> Rows,
    IReadOnlyList<IReadOnlyList<string>> SampleRows,
    IReadOnlyList<string> Warnings)
{
    /// <summary>Własne rachunki wymienione w pliku (puste - plik jednego konta).</summary>
    public IReadOnlyList<string> SourceAccounts => Rows.Select(r => r.AccountKey).OfType<string>().Distinct().ToList();

    /// <summary>Układ banku z publicznych źródeł, niesprawdzony na prawdziwym pliku - podgląd importu oznacza go jako „w próbach”.</summary>
    public bool Unverified { get; init; }
}

/// <summary>Odczyt wyciągów bankowych CSV i XLSX (mBank, PKO BP, ING, Pekao, Millennium, Erste, Revolut, Wise i inne z nagłówkami kolumn) i MT940.</summary>
public interface IBankStatementParser
{
    /// <param name="layout">Ręczne przypisanie kolumn - gdy podane, plik jest czytany według niego bez rozpoznawania.</param>
    BankStatementParseResult Parse(byte[] content, string fileName, BankCsvLayout? layout = null);
}
