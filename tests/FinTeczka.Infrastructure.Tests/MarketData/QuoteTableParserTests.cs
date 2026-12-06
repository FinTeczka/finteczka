using System.Text;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Market;
using FinTeczka.Infrastructure.MarketData.Custom;
using FinTeczka.Infrastructure.Reports;

namespace FinTeczka.Infrastructure.Tests.MarketData;

/// <summary>
/// Uniwersalny odczyt plików z kursami (Opis.txt pkt 86) - próbki zmyślone, w układzie plików domów maklerskich i giełdy: JSON z listą walorów,
/// tabela HTML z dwoma wierszami nagłówka (komórki scalone), arkusz z pustym wierszem nad nagłówkiem, CSV z kolumnami wskazanymi ręcznie.
/// </summary>
public class QuoteTableParserTests
{
    private static readonly CustomQuoteSource Source = new() { Name = "Rynek", Url = "https://kursy.example/plik" };
    /// <summary>Czwartek 16.10.2025 14:00 czasu polskiego (UTC+2).</summary>
    private static readonly DateTime LocalNow = new(2025, 10, 16, 14, 0, 0);

    private static DateTime ToUtc(DateTime local) => local.AddHours(-2);

    private static CustomQuoteTable Parse(string text, CustomQuoteSource? source = null) =>
        QuoteTableParser.Parse(Encoding.UTF8.GetBytes(text), source ?? Source, LocalNow, ToUtc);

    [Fact]
    public void Json_takes_the_largest_list_of_objects_and_the_reference_price_when_there_was_no_trade()
    {
        var table = Parse("""
            {
              "index_ticker": "RYNEK", "description": "Akcje", "timestamp": "2025-10-16T12:00:00Z",
              "groups": [ { "name": "główny", "count": 3 } ],
              "components": [
                { "ticker": "ALFA", "name": "ALFASA", "isin": "PLALFA000011", "last_price": 12.34, "reference_price": 12.0, "high_price": 12.5,
                  "low_price": 11.9, "volume": 1500, "last_update_time": "2025-10-16T11:50:00Z", "nested": { "x": 1 } },
                { "ticker": "BETA", "name": "BETASA", "isin": "plbeta000012", "last_price": null, "reference_price": 5.5, "last_update_time": "2025-10-15T15:00:00Z" },
                { "ticker": "GAMMA", "name": "BEZ KURSU", "isin": "PLGAMA000013", "last_price": null, "reference_price": null }
              ]
            }
            """);

        Assert.Equal("JSON", table.Format);
        Assert.Empty(table.Problems);
        Assert.Equal(("ticker", "isin", "last_price", "reference_price"), (table.Columns[CustomQuoteField.Ticker], table.Columns[CustomQuoteField.Isin],
            table.Columns[CustomQuoteField.Price], table.Columns[CustomQuoteField.PreviousClose]));
        Assert.Equal(2, table.Rows.Count); // wiersz bez kursu pominięty
        var alfa = table.Rows[0];
        Assert.Equal(("ALFA", "PLALFA000011", "PLN", 12.34m, 12.0m, 12.5m, 11.9m, 1500L), (alfa.Ticker, alfa.Isin, alfa.Currency, alfa.Price, alfa.PreviousClose,
            alfa.High, alfa.Low, alfa.Volume));
        Assert.Equal(new DateTime(2025, 10, 16, 11, 50, 0, DateTimeKind.Utc), alfa.TimeUtc);
        Assert.Equal(("PLBETA000012", 5.5m, 5.5m), (table.Rows[1].Isin, table.Rows[1].Price, table.Rows[1].PreviousClose)); // bez transakcji - kurs odniesienia
    }

    [Fact]
    public void Html_table_with_merged_two_row_header_uses_polish_numbers_and_a_time_of_day()
    {
        var table = Parse("""
            <html><head><meta charset="utf-8" /></head><body>
            <table class="tabela"><thead>
              <tr><th rowspan="2"></th><th rowspan="2">Nazwa</th><th rowspan="2">ISIN</th><th rowspan="2">Skrót</th><th rowspan="2">Waluta</th>
                  <th rowspan="2">Czas ost. trans.</th><th rowspan="2">Kurs odn.</th><th colspan="3">Najlepsza oferta kupna</th>
                  <th rowspan="2">Kurs ost. trans. / zamk.</th><th rowspan="2">Wol. obr. - skumul.</th></tr>
              <tr><th>Liczba zleceń</th><th>Wolumen</th><th>Limit</th></tr>
            </thead><tbody>
              <tr><td></td><td>ALFASA</td><td>PLALFA000011</td><td>ALF</td><td>PLN</td><td>16:49:06</td><td>2,1600</td><td>1</td><td>54</td><td>2,1000</td><td>2,1500</td><td>64 335</td></tr>
              <tr><td></td><td>BETASA</td><td>PLBETA000012</td><td>BET</td><td></td><td>11:02:15</td><td>108,0000</td><td>-</td><td>-</td><td>-</td><td>106,6000</td><td>1 204</td></tr>
              <tr><td></td><td>GAMMASA</td><td>PLGAMA000013</td><td>GAM</td><td>PLN</td><td>-</td><td>3,5000</td><td>-</td><td>-</td><td>-</td><td>-</td><td>-</td></tr>
            </tbody></table></body></html>
            """);

        Assert.Equal("HTML", table.Format);
        Assert.Empty(table.Problems);
        Assert.Contains("Najlepsza oferta kupna Limit", table.Headers);
        Assert.Equal(("Skrót", "Kurs ost. trans. / zamk.", "Kurs odn.", "Wol. obr. - skumul."), (table.Columns[CustomQuoteField.Ticker],
            table.Columns[CustomQuoteField.Price], table.Columns[CustomQuoteField.PreviousClose], table.Columns[CustomQuoteField.Volume]));
        Assert.Equal([("ALF", 2.15m, 2.16m, 64_335L), ("BET", 106.6m, 108m, 1_204L), ("GAM", 3.5m, 3.5m, (long?)null)],
            table.Rows.Select(r => (r.Ticker!, r.Price, r.PreviousClose!.Value, r.Volume)));
        // Godzina z pliku: późniejsza niż teraz (14:00) - z poprzedniej sesji (środa); wcześniejsza - z dzisiejszej.
        Assert.Equal(new DateTime(2025, 10, 15, 14, 49, 6), table.Rows[0].TimeUtc);
        Assert.Equal(new DateTime(2025, 10, 16, 9, 2, 15), table.Rows[1].TimeUtc);
        Assert.Equal("PLN", table.Rows[1].Currency); // pusta waluta - waluta źródła
    }

    [Fact]
    public void Spreadsheet_finds_the_header_below_empty_rows_and_trims_tickers()
    {
        var bytes = new XlsxWriter().AddSheet("Wyniki", new object?[][]
        {
            ["Wyniki funduszy - 16.10.2025"],
            [null, "Instrument", "ISIN", "Waluta", "Czas\nost.\ntrans.", "Kurs odn.", "Kurs ost. trans./\nzamk.", "MIC"],
            ["--", "FUNDALFA ", "PLFUND000011", "PLN", "13:58:18", 40.57m, 41.15m, "WETP"],
            ["--", "FUNDBETA ", "PLFUND000012", "EUR", "--", 161.4m, "--", "WETP"],
        }).Save();

        var table = QuoteTableParser.Parse(bytes, Source, LocalNow, ToUtc);

        Assert.Equal("XLSX", table.Format);
        Assert.Empty(table.Problems);
        Assert.Equal([("FUNDALFA", "PLN", 41.15m, 40.57m), ("FUNDBETA", "EUR", 161.4m, 161.4m)],
            table.Rows.Select(r => (r.Ticker!, r.Currency, r.Price, r.PreviousClose!.Value)));
    }

    [Fact]
    public void Spreadsheet_cell_formatted_as_time_is_a_time_of_the_session_day_and_not_a_date_from_1899()
    {
        // Komórka „czas” arkusza to ułamek doby od daty zerowej (30.12.1899) - odczyt daje datę z 1899 r. z godziną.
        var bytes = new XlsxWriter().AddSheet("Kursy", new object?[][]
        {
            ["Instrument", "Czas", "Kurs"],
            ["ALFA", new DateTime(1899, 12, 30, 13, 58, 18), 41.15m],
        }).Save();

        var row = Assert.Single(QuoteTableParser.Parse(bytes, Source, LocalNow, ToUtc).Rows);

        Assert.Equal(new DateTime(2025, 10, 16, 11, 58, 18), row.TimeUtc); // dziś 13:58:18 czasu polskiego
    }

    [Fact]
    public void Csv_with_columns_named_by_the_administrator_and_a_readable_problem_when_nothing_is_recognized()
    {
        var source = Source with { Columns = new CustomQuoteColumns { Ticker = "Papier", Price = "Wartość teraz" }, Currency = "EUR", SymbolSuffix = "" };
        var table = Parse("Papier;Wartość teraz;Uwagi\nALFA;1,25;x\nBETA;2.5;y\n", source);

        Assert.Equal("CSV", table.Format);
        Assert.Equal([("ALFA", 1.25m, "EUR"), ("BETA", 2.5m, "EUR")], table.Rows.Select(r => (r.Ticker!, r.Price, r.Currency)));

        // Kurs w pensach (GBX) - w funtach, jak walory z Londynu w programie.
        var pence = Assert.Single(Parse("Symbol;Kurs;Waluta\nIMB;2865;GBX\n").Rows);
        Assert.Equal(("IMB", 28.65m, "GBP"), (pence.Ticker, pence.Price, pence.Currency));

        var unknown = Parse("a;b;c\n1;2;3\n");
        Assert.Empty(unknown.Rows);
        Assert.Contains(unknown.Problems, p => p.Contains("wierszem nagłówka", StringComparison.Ordinal));
        var missing = Parse("Papier;Kurs;ISIN\nALFA;1;PLALFA000011\n", Source with { Columns = new CustomQuoteColumns { Ticker = "Symbol waloru" } });
        Assert.Contains(missing.Problems, p => p.Contains("„Symbol waloru”", StringComparison.Ordinal));
    }

    [Fact]
    public void Html_reader_expands_rowspan_and_colspan_into_a_grid()
    {
        var tables = HtmlTableReader.Tables("""
            <table><tr><th rowspan="2">A</th><th colspan="2">B</th></tr><tr><th>B1</th><th>B2</th></tr>
            <tr><td rowspan="2">x</td><td>1</td><td>2</td></tr><tr><td>3</td><td>4 &amp; 5</td></tr></table>
            """);

        var table = Assert.Single(tables);
        Assert.Equal(["A", "B B1", "B B2"], table.Headers);
        Assert.Equal([["x", "1", "2"], ["x", "3", "4 & 5"]], table.Rows);
    }

    [Fact]
    public void Html_table_splits_code_and_name_in_parentheses_recognizes_short_polish_headers_and_strips_svg_tooltips()
    {
        var table = Parse("""
            <table>
              <tr><th>Profil</th><th>Czas</th><th>Kurs</th><th>Odn.</th><th>Otw.</th></tr>
              <tr><td><a href="/n">11B (11BIT)</a><svg><title>Ukryty opis ikony</title></svg></td><td>13:55</td><td>101,10</td><td>101,80</td><td>102,10</td></tr>
            </table>
            """);

        Assert.Empty(table.Problems);
        var row = Assert.Single(table.Rows);
        Assert.Equal("11B", row.Ticker);
        Assert.Equal("11BIT", row.Name);
        Assert.Equal(101.10m, row.Price);
        Assert.Equal(101.80m, row.PreviousClose);
        Assert.Equal(102.10m, row.Open);
    }
}
