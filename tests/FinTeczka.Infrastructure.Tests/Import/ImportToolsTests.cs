using System.Text;
using FinTeczka.Infrastructure.Import.Common;
using FinTeczka.Infrastructure.Tests.TestSupport;

namespace FinTeczka.Infrastructure.Tests.Import;

public class XlsxReaderTests
{
    [Fact]
    public void Sheets_are_read_as_text_rows_with_shared_strings_numbers_and_gaps()
    {
        var opened = new DateTime(2025, 3, 4, 14, 30, 0);
        var bytes = XlsxBuilder.Build(
            ("Cash Operations", [
                ["Account number", "123"],
                [],
                ["Type", null, "Amount", "Time"],
                ["Deposit", null, 1000.5m, opened],
                ["Zażółć & <gęślą>", "x", -0.69m, null],
            ]),
            ("Open Positions", [["Ticker", "Volume"], ["PKN.PL", 10]]));

        var reader = new XlsxReader(bytes);

        Assert.Equal(["Cash Operations", "Open Positions"], reader.SheetNames);
        var rows = reader.Sheet("cash operations"); // nazwa bez rozróżniania wielkości liter
        Assert.Equal(4, rows.Count); // pusty wiersz pominięty
        Assert.Equal(["Account number", "123"], rows[0]);
        Assert.Equal(["Type", "", "Amount", "Time"], rows[1]); // brakująca komórka B → pusty tekst
        Assert.Equal("1000.5", rows[2][2]);
        Assert.Equal(opened, XlsxReader.FromSerial(rows[2][3]));
        Assert.Equal(DateTimeKind.Utc, XlsxReader.FromSerial(rows[2][3])!.Value.Kind);
        Assert.Equal(["Zażółć & <gęślą>", "x", "-0.69"], rows[3]);
        Assert.Equal(["PKN.PL", "10"], reader.Sheet("Open Positions")[1]);
        Assert.Empty(reader.Sheet("Brak"));
    }

    [Fact]
    public void Non_xlsx_content_is_rejected()
    {
        Assert.ThrowsAny<InvalidDataException>(() => new XlsxReader(Encoding.UTF8.GetBytes("to nie jest zip")));
        Assert.Null(XlsxReader.FromSerial("abc"));
        Assert.Null(XlsxReader.FromSerial(""));
    }
}

public class CsvToolsTests
{
    [Theory]
    [InlineData("12 345,67", 12345.67)]
    [InlineData("-0,69", -0.69)]
    [InlineData("1,234.56", 1234.56)]
    [InlineData("1.234,56", 1234.56)]
    [InlineData("1234.5", 1234.5)]
    [InlineData("10 500,25", 10500.25)]
    [InlineData("1E-3", 0.001)]
    public void Numbers_in_polish_and_english_notation_are_parsed(string text, double expected) =>
        Assert.Equal((decimal)expected, CsvTools.Number(text));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("--")]
    [InlineData("abc")]
    public void Missing_or_invalid_numbers_are_null(string? text) => Assert.Null(CsvTools.Number(text));

    [Fact]
    public void Quoted_fields_may_contain_separators_and_quotes()
    {
        Assert.Equal(["Trades", "2025-01-02, 10:00:00", "a \"b\"", ""], CsvTools.Split("Trades,\"2025-01-02, 10:00:00\",\"a \"\"b\"\"\","));
        Assert.Equal(["Data", "Opis", "1 000,00"], CsvTools.Split("Data;Opis;1 000,00", ';'));
    }

    [Fact]
    public void Text_is_decoded_as_utf8_or_windows_1250()
    {
        var cp1250 = new byte[] { 0xA3, 0xF3, (byte)'d', 0x9F, (byte)' ', 0x8C, 0xB9, 0xEA };
        Assert.Equal("Łódź Śąę", CsvTools.Decode(cp1250));
        Assert.Equal("Łódź", CsvTools.Decode(Encoding.UTF8.GetBytes("Łódź")));
        Assert.Equal("Łódź", CsvTools.Decode([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("Łódź")]));
    }

    [Fact]
    public void Hash_is_stable_and_culture_independent()
    {
        var a = CsvTools.Hash("PKN", new DateTime(2025, 1, 2), 1.5m);
        Assert.Equal(16, a.Length);
        Assert.Equal(a, CsvTools.Hash("PKN", new DateTime(2025, 1, 2), 1.5m));
        Assert.NotEqual(a, CsvTools.Hash("PKN", new DateTime(2025, 1, 2), 1.6m));
    }
}

public class RowIdsAndGpwNamesTests
{
    [Fact]
    public void Identical_rows_get_sequential_suffixes_starting_from_the_second()
    {
        var ids = new RowIds();
        Assert.Equal(["a", "b", "a#2", "a#3"], new[] { "a", "b", "a", "a" }.Select(ids.Next));
    }

    [Theory]
    [InlineData("PKNORLEN", "PKN")]
    [InlineData("kety", "KTY")]
    [InlineData("CD PROJEKT", "CDR")]
    [InlineData("NIEZNANA", null)]
    [InlineData(null, null)]
    public void Gpw_short_names_map_to_tickers(string? name, string? ticker) => Assert.Equal(ticker, GpwShortNames.Ticker(name));
}

