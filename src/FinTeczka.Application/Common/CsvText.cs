namespace FinTeczka.Application.Common;

/// <summary>Pola tekstowe eksportu CSV, który użytkownik otwiera w arkuszu kalkulacyjnym (Excel pl-PL, separator „;”).</summary>
public static class CsvText
{
    /// <summary>
    /// Pole w cudzysłowach z podwojonymi „"” i końcami wierszy zamienionymi na spacje. Wartość zaczynającą się od =, +, -, @,
    /// tabulatora lub CR arkusz potraktowałby jak formułę (np. =HYPERLINK z notatki importu) - poprzedzamy ją apostrofem.
    /// </summary>
    public static string Field(string? value)
    {
        var text = value ?? string.Empty;
        if (text.Length > 0 && text[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            text = "'" + text;
        }

        text = text.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\r', ' ').Replace('\n', ' ');
        return "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }
}
