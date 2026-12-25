using System.Globalization;
using System.Text;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Domain.Portfolio;
using FinTeczka.Infrastructure.Reports.Pdf;

namespace FinTeczka.Infrastructure.Reports;

/// <summary>
/// Eksport portfela (Opis.txt pkt 62): operacje i pozycje do CSV / XLSX, roczny raport PDF i zestawienie dla księgowego (arkusze rozliczenia
/// PIT-38 z operacjami roku). CSV ze średnikiem i liczbami w zapisie polskim - otwiera się wprost w Excelu.
/// </summary>
public sealed class PortfolioExporter : IPortfolioExporter
{
    private static readonly CultureInfo Pl = new("pl-PL");

    private static XlsxHeader H(string text) => new(text);

    public static readonly string[] TransactionHeader =
    [
        "Data", "Rodzaj", "Konto", "Symbol", "Nazwa", "Ilość", "Cena", "Waluta", "Kwota", "Prowizja", "Podatek",
        "Wpływ na gotówkę", "Kurs waluty", "Wpływ na gotówkę (PLN)", "Opis", "Id",
    ];

    public byte[] Transactions(IReadOnlyList<TransactionView> transactions, TableFormat format)
    {
        if (format == TableFormat.Csv)
        {
            return Csv(TransactionHeader, transactions.Select(t => new[]
            {
                t.Date.ToString("yyyy-MM-dd HH:mm", Pl), CsvText.Field(t.TypeName), CsvText.Field(t.BrokerAccountName),
                CsvText.Field(t.Instrument?.QuoteSymbol ?? t.Symbol), CsvText.Field(t.Instrument?.Name), Num(t.Quantity), Num(t.Price),
                CsvText.Field(t.CashCurrency), Num(t.GrossAmount), Num(t.Fee), Num(t.Tax), Num(t.CashEffect),
                t.ExchangeRate is { } fx ? Num(fx) : "", t.CashEffectPln is { } pln ? Num(pln) : "", CsvText.Field(t.Note),
                t.Transaction.Id.ToString(),
            }));
        }

        return new XlsxWriter().AddSheet("Operacje", TransactionRows(TransactionHeader, transactions)).Save();
    }

    public byte[] Holdings(PortfolioSnapshot snapshot, TableFormat format)
    {
        string[] header =
        [
            "Konto", "Symbol", "Nazwa", "Rodzaj", "Waluta", "Ilość", "Średnia cena zakupu", "Kurs", "Wartość w walucie", "Wartość PLN", "Koszt PLN", "Wynik PLN",
            "Wynik %", "Udział %", "Pierwszy zakup",
        ];
        var holdings = snapshot.Holdings.OrderBy(h => h.AccountLabel, StringComparer.CurrentCulture).ThenByDescending(h => h.ValuePln).ToList();
        if (format == TableFormat.Csv)
        {
            return Csv(header, holdings.Select(h => new[]
            {
                CsvText.Field(h.AccountLabel), CsvText.Field(h.Instrument.QuoteSymbol ?? h.Symbol), CsvText.Field(h.Name), CsvText.Field(h.TypeName),
                CsvText.Field(h.Currency), Num(h.Quantity), Num(h.AveragePrice), h.Price is { } price ? Num(price) : "", Num(h.ValueInCurrency),
                Num(h.ValuePln), Num(h.CostPln), Num(h.UnrealizedPln), h.UnrealizedPercent?.ToString("0.##", Pl) ?? "",
                h.WeightPercent.ToString("0.##", Pl), h.FirstPurchase.ToString("yyyy-MM-dd", Pl),
            }).Concat(snapshot.Cash.Where(c => c.Balance != 0).Select(c => new[]
            {
                CsvText.Field(c.Name), "", CsvText.Field("Gotówka"), CsvText.Field("Gotówka"), CsvText.Field(c.Currency), "", "", "", Num(c.Balance), Num(c.BalancePln), "", "", "", "", "",
            })));
        }

        var rows = new List<object?[]> { header.Select(h => (object?)H(h)).ToArray() };
        rows.AddRange(holdings.Select(h => new object?[]
        {
            h.AccountLabel, h.Instrument.QuoteSymbol ?? h.Symbol, h.Name, h.TypeName, h.Currency, new XlsxQuantity(h.Quantity), new XlsxRate(h.AveragePrice),
            h.Price is { } price ? new XlsxRate(price) : null, h.ValueInCurrency, h.ValuePln, h.CostPln, h.UnrealizedPln, h.UnrealizedPercent, h.WeightPercent,
            DateOnly.FromDateTime(h.FirstPurchase),
        }));
        rows.AddRange(snapshot.Cash.Where(c => c.Balance != 0).Select(c => new object?[]
        {
            c.Name, null, "Gotówka", "Gotówka", c.Currency, null, null, null, c.Balance, c.BalancePln,
        }));
        rows.Add([]);
        rows.Add(["Razem", null, null, null, null, null, null, null, null, snapshot.TotalPln, snapshot.CostPln, snapshot.UnrealizedPln]);
        return new XlsxWriter().AddSheet("Pozycje", rows).Save();
    }

    public byte[] PivotXlsx(PivotExportModel model)
    {
        var headers = new List<object?>();
        headers.AddRange(model.RowHeaders.Select(h => (object?)H(h)));
        var multiMeasure = model.Measures.Count > 1;
        foreach (var col in model.ColumnLabels)
        {
            for (var i = 0; i < model.Measures.Count; i++)
            {
                var def = model.MeasureDefs[i];
                var agg = def.IsWeightedRatio || model.Measures[i].Aggregate == PivotAggregateKind.Sum
                    ? string.Empty
                    : $" ({PivotCatalog.AggregateName(model.Measures[i].Aggregate)})";
                var label = multiMeasure || col == "Razem"
                    ? (col == "Razem" && model.ColumnLabels.Count == 1 ? $"{def.Title}{agg}" : $"{col} · {def.Title}{agg}")
                    : col;
                headers.Add(H(label));
            }
        }

        var pivotRows = new List<object?[]> { headers.ToArray() };
        foreach (var row in model.Rows)
        {
            var cells = new List<object?>(row.Keys.Count + row.Values.Count);
            foreach (var key in row.Keys)
            {
                cells.Add(row.IsTotal && !string.IsNullOrEmpty(key) ? H(key) : key);
            }

            for (var i = 0; i < row.Values.Count; i++)
            {
                var def = model.MeasureDefs[i % model.MeasureDefs.Count];
                cells.Add(row.Values[i] is { } v
                    ? def.Format == PivotValueFormat.Quantity ? new XlsxQuantity(v) : (object)v
                    : null);
            }

            pivotRows.Add(cells.ToArray());
        }

        var sourceRows = new List<object?[]>
        {
            model.SourceFields.Select(f => (object?)H(f.Title)).ToArray(),
        };
        foreach (var src in model.SourceRows)
        {
            sourceRows.Add(model.SourceFields.Select(f => !f.IsMeasure
                ? (object?)PivotCatalog.GetDimension(src, f.Property)
                : f.Format == PivotValueFormat.Quantity
                    ? (object?)new XlsxQuantity(PivotCatalog.GetMeasure(src, f.Property))
                    : PivotCatalog.GetMeasure(src, f.Property)).ToArray());
        }

        var sheetName = string.IsNullOrWhiteSpace(model.Title) ? "Tabela przestawna" : model.Title;
        return new XlsxWriter(fitColumns: true)
            .AddSheet(sheetName, pivotRows)
            .AddSheet("Dane źródłowe", sourceRows)
            .Save();
    }

    public static List<object?[]> TransactionRows(string[] header, IReadOnlyList<TransactionView> transactions)
    {
        var rows = new List<object?[]> { header.Select(h => (object?)H(h)).ToArray() };
        rows.AddRange(transactions.Select(t => new object?[]
        {
            t.Date, t.TypeName, t.BrokerAccountName, t.Instrument?.QuoteSymbol ?? t.Symbol, t.Instrument?.Name,
            t.Quantity != 0 ? new XlsxQuantity(t.Quantity) : null, t.Price != 0 ? new XlsxRate(t.Price) : null, t.CashCurrency, t.GrossAmount, t.Fee, t.Tax, t.CashEffect,
            t.ExchangeRate is { } fx ? new XlsxRate(fx) : null, t.CashEffectPln,
            t.Note, t.Transaction.Id.ToString(),
        }));
        return rows;
    }

    /// <summary>CSV w UTF-8 z BOM, pola rozdzielone średnikiem (Excel w polskich ustawieniach otwiera go bez kreatora importu).</summary>
    private static byte[] Csv(string[] header, IEnumerable<string[]> rows)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(';', header));
        foreach (var row in rows)
        {
            sb.AppendLine(string.Join(';', row));
        }

        return [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(sb.ToString())];
    }

    /// <summary>Liczba w CSV: przecinek dziesiętny, bez odstępów tysięcy i bez zbędnych zer (skala zapisu w bazie bywa różna).</summary>
    private static string Num(decimal value) => value.ToString("0.##########", Pl);

    private static string Money(decimal value) => value.ToString("N2", Pl) + " zł";

    private static string Signed(decimal value) => (value > 0 ? "+" : "") + Money(value);

    private static string Percent(double value) => (value * 100).ToString("N2", Pl) + "%";
}
