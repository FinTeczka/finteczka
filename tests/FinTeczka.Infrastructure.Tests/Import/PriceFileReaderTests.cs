using System.Text;
using FinTeczka.Domain.Common;
using FinTeczka.Infrastructure.Import.Prices;
using FinTeczka.Infrastructure.Tests.TestSupport;

namespace FinTeczka.Infrastructure.Tests.Import;

/// <summary>Plik kursów: CSV albo arkusz, z nagłówkiem albo bez.</summary>
public class PriceFileReaderTests
{
    private readonly PriceFileReader _reader = new();

    [Fact]
    public void Csv_with_a_polish_header_reads_days_symbols_isins_prices_and_currencies()
    {
        var csv = "Data;Symbol;Kurs;Waluta\n16.11.2026;CDR.WA;312,50;pln\n\n2026-11-14;PLPKN0000018;1 131,72;PLN\n";

        var rows = _reader.Read(Encoding.UTF8.GetBytes(csv));

        Assert.Equal([(2, new DateOnly(2026, 11, 16), "CDR.WA", 312.50m, "PLN"), (4, new DateOnly(2026, 11, 14), "PLPKN0000018", 1131.72m, "PLN")],
            rows.Select(r => (r.Line, r.Date!.Value, r.Key, r.Price!.Value, r.Currency!)));
        Assert.All(rows, r => Assert.Null(r.Problem));
    }

    [Fact]
    public void Without_a_header_the_columns_go_in_order_and_unreadable_cells_are_described()
    {
        var csv = "16.11.2026\tAAPL\t231.5\n16/11/2026\tMSFT\tabc\njutro\tVWCE.DE\t100\n";

        var rows = _reader.Read(Encoding.UTF8.GetBytes(csv));

        Assert.Equal((new DateOnly(2026, 11, 16), "AAPL", 231.5m, (string?)null, (string?)null), (rows[0].Date!.Value, rows[0].Key, rows[0].Price!.Value, rows[0].Currency, rows[0].Problem));
        Assert.Equal("Kurs „abc” nie jest liczbą większą od zera.", rows[1].Problem);
        Assert.StartsWith("Nie rozpoznano dnia „jutro”", rows[2].Problem, StringComparison.Ordinal);
    }

    [Fact]
    public void A_spreadsheet_with_excel_dates_and_reordered_columns_is_read_from_its_header()
    {
        var xlsx = XlsxBuilder.Build(("Kursy",
        [
            ["ISIN", "Cena", "Dzień", "Waluta"],
            ["PLOPTTC00011", 312.5, new DateTime(2026, 11, 16), "PLN"],
        ]));

        var row = Assert.Single(_reader.Read(xlsx));

        Assert.Equal((new DateOnly(2026, 11, 16), "PLOPTTC00011", 312.5m, "PLN"), (row.Date!.Value, row.Key, row.Price!.Value, row.Currency!));
    }

    [Fact]
    public void An_empty_file_or_a_header_without_the_symbol_column_is_refused()
    {
        Assert.Throws<DomainException>(() => _reader.Read(Encoding.UTF8.GetBytes("\n\n")));
        Assert.Contains("symbolem", Assert.Throws<DomainException>(() => _reader.Read(Encoding.UTF8.GetBytes("Data;Kurs\n16.11.2026;1\n"))).Message,
            StringComparison.Ordinal);
    }
}
