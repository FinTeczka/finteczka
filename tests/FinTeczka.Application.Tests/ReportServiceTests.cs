using System.Text;
using ExcelDataReader;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Tests;

/// <summary>Eksport i raporty (Opis.txt pkt 62).</summary>
public class ReportServiceTests
{
    /// <summary>Konto IBKR (dziś 15.10.2025): wpłata w 2024 r., zakup AAPL w 2024 r., dywidenda i częściowa sprzedaż w 2025 r.</summary>
    private static async Task<(TestHost Host, Guid UserId)> PortfolioAsync()
    {
        var host = new TestHost();
        var user = await host.RegisterAsync("jan", "Jan Kowalski");
        var account = await host.CreateAccountAsync(user.Id, "IBKR", BrokerKind.InteractiveBrokers, additionalCurrencies: "USD");
        await host.DepositAsync(user.Id, account, 2000m, new DateTime(2024, 11, 4), "USD");
        var aapl = await host.AddInstrumentAsync("AAPL", 230m, "USD", exchange: "NMS", name: "Apple Inc.");
        await host.TradeAsync(user.Id, account, aapl, TransactionType.Buy, 5, 100m, new DateTime(2024, 11, 5, 16, 0, 0), fee: 1m, cashCurrency: "USD");
        await host.CashAsync(user.Id, account, TransactionType.Dividend, 10m, new DateTime(2025, 5, 15), "USD", tax: 1.50m, instrumentId: aapl.Id);
        await host.TradeAsync(user.Id, account, aapl, TransactionType.Sell, 2, 120m, new DateTime(2025, 6, 2, 16, 0, 0), fee: 1m, cashCurrency: "USD");
        return (host, user.Id);
    }

    [Fact]
    public async Task Transactions_export_to_csv_and_excel_for_one_year_or_the_whole_history()
    {
        var (host, userId) = await PortfolioAsync();
        using var disposeHost = host;
        var reports = host.Get<ReportService>();

        var csv = await reports.ExportTransactionsAsync(userId, userId, 2025, TableFormat.Csv);
        var all = await reports.ExportTransactionsAsync(userId, userId, null, TableFormat.Xlsx);

        Assert.Equal(("text/csv", "transakcje-2025.csv"), (csv.ContentType, csv.FileName));
        var lines = Encoding.UTF8.GetString(csv.Content).TrimStart('﻿').Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.StartsWith("Data;Rodzaj;Konto;Symbol;Nazwa;Ilość;Cena;Waluta;Kwota;Prowizja;Podatek;Wpływ na gotówkę;Kurs waluty;Wpływ na gotówkę (PLN);Opis;Id", lines[0], StringComparison.Ordinal);
        Assert.Equal(3, lines.Length); // nagłówek, dywidenda i sprzedaż z 2025 r.
        Assert.Contains("\"Dywidenda\";\"IBKR\";\"AAPL\";\"Apple Inc.\"", lines[1], StringComparison.Ordinal);
        Assert.Equal(["\"USD\"", "10", "0", "1,5", "8,5", "4", "34"], lines[1].Split(';')[7..14]); // waluta, kwota, prowizja, podatek, wpływ, kurs NBP, wpływ PLN

        Assert.Equal("transakcje-2025-10-15.xlsx", all.FileName);
        var rows = ReadWorkbook(all.Content)["Operacje"];
        Assert.Equal(5, rows.Count); // nagłówek i 4 operacje z całej historii
        Assert.Equal(("Kupno", "AAPL", 5d, 100d, "USD", 500d, 4d, -2004d), (rows[2][1], rows[2][3], rows[2][5], rows[2][6], rows[2][7], rows[2][8], rows[2][12], rows[2][13]));
        Assert.IsType<DateTime>(rows[1][0]);
    }

    [Fact]
    public async Task Holdings_export_lists_positions_and_cash_with_value_cost_and_result()
    {
        var (host, userId) = await PortfolioAsync();
        using var disposeHost = host;
        var reports = host.Get<ReportService>();
        var snapshot = await host.Portfolio.GetSnapshotAsync(userId, userId);

        var xlsx = await reports.ExportHoldingsAsync(userId, userId, TableFormat.Xlsx);
        var csv = await reports.ExportHoldingsAsync(userId, userId, TableFormat.Csv);

        Assert.Equal("pozycje-2025-10-15.xlsx", xlsx.FileName);
        var rows = ReadWorkbook(xlsx.Content)["Pozycje"];
        var position = rows[1];
        Assert.Equal(("AAPL", "Apple Inc.", "USD", 3d, 230d), (position[1], position[2], position[4], position[5], position[7])); // zostały 3 akcje po 230 USD
        Assert.Equal((double)snapshot.Holdings.Single().ValuePln, position[9]);
        Assert.Contains(rows, r => Equals(r[2], "Gotówka") && Equals(r[4], "USD"));
        Assert.Equal((double)snapshot.TotalPln, rows[^1][9]);

        var text = Encoding.UTF8.GetString(csv.Content);
        Assert.Contains("\"AAPL\";\"Apple Inc.\"", text, StringComparison.Ordinal);
        Assert.Contains("\"Gotówka\"", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Exports_of_a_portfolio_that_was_not_shared_are_refused()
    {
        var (host, userId) = await PortfolioAsync();
        using var disposeHost = host;
        var stranger = await host.RegisterAsync("obcy");
        var reports = host.Get<ReportService>();

        await Assert.ThrowsAsync<AccessDeniedException>(() => reports.ExportTransactionsAsync(stranger.Id, userId, null, TableFormat.Csv));
        await Assert.ThrowsAsync<AccessDeniedException>(() => reports.ExportHoldingsAsync(stranger.Id, userId, TableFormat.Xlsx));
    }

    private static Dictionary<string, List<object?[]>> ReadWorkbook(byte[] content)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); // ExcelDataReader wymaga stron kodowych także dla .xlsx
        using var stream = new MemoryStream(content);
        using var reader = ExcelReaderFactory.CreateOpenXmlReader(stream);
        var sheets = new Dictionary<string, List<object?[]>>();
        do
        {
            var rows = new List<object?[]>();
            while (reader.Read())
            {
                var row = new object?[reader.FieldCount];
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    row[i] = reader.GetValue(i);
                }

                rows.Add(row);
            }

            sheets[reader.Name] = rows;
        }
        while (reader.NextResult());

        return sheets;
    }
}
