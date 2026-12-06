using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Portfolio;

namespace FinTeczka.Application.Services;

public enum TableFormat
{
    Csv,
    Xlsx,
}

public sealed record ExportedFile(byte[] Content, string ContentType, string FileName);

/// <summary>Pliki eksportu portfela w wersji Podstawowej (CSV / XLSX: operacje, pozycje, tabela przestawna).</summary>
public interface IPortfolioExporter
{
    byte[] Transactions(IReadOnlyList<TransactionView> transactions, TableFormat format);

    byte[] Holdings(PortfolioSnapshot snapshot, TableFormat format);

    /// <summary>Arkusz przekroju tabeli przestawnej z drugim arkuszem odfiltrowanych danych źródłowych.</summary>
    byte[] PivotXlsx(PivotExportModel model);
}

/// <summary>
/// Eksport i raporty (Opis.txt pkt 62): operacje i pozycje do CSV / Excela, roczny raport PDF i zestawienie dla księgowego. Dostęp jak
/// do portfela - serwisy portfela sprawdzają, czy oglądający widzi dane właściciela.
/// </summary>
public sealed class ReportService(
    TransactionService transactions,
    PortfolioService portfolio,
    IPortfolioExporter exporter,
    PivotService pivot,
    IPlusReportExporter plusReports,
    IAppClock clock)
{
    private const string XlsxType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    private const string CsvType = "text/csv";

    /// <summary>Operacje portfela, opcjonalnie z jednego roku.</summary>
    public async Task<ExportedFile> ExportTransactionsAsync(Guid viewerId, Guid ownerId, int? year, TableFormat format, CancellationToken ct = default)
    {
        var rows = await YearTransactionsAsync(viewerId, ownerId, year, ct);
        var name = year is { } y ? $"transakcje-{y}" : $"transakcje-{clock.Today:yyyy-MM-dd}";
        return new ExportedFile(exporter.Transactions(rows, format), ContentType(format), $"{name}.{Extension(format)}");
    }

    /// <summary>Pozycje portfela na dziś.</summary>
    public async Task<ExportedFile> ExportHoldingsAsync(Guid viewerId, Guid ownerId, TableFormat format, CancellationToken ct = default)
    {
        var snapshot = await portfolio.GetSnapshotAsync(viewerId, ownerId, ct);
        return new ExportedFile(exporter.Holdings(snapshot, format), ContentType(format), $"pozycje-{clock.Today:yyyy-MM-dd}.{Extension(format)}");
    }

    /// <summary>
    /// Przekrój tabeli przestawnej według podanego układu (także niezapisanego) z arkuszem odfiltrowanych danych źródłowych. Dane czyta
    /// serwis tabeli przestawnej - z tym samym sprawdzeniem dostępu co strona (wydatki zawsze oglądającego).
    /// </summary>
    public async Task<ExportedFile> ExportPivotAsync(Guid viewerId, Guid ownerId, PivotProfile profile, CancellationToken ct = default)
    {
        var rows = await pivot.GetRowsAsync(viewerId, ownerId, profile.Dataset, ct);
        var model = PivotCatalog.BuildExport(profile, PivotCatalog.ApplyFilters(rows, profile));
        var name = string.Concat(profile.Name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-')).Trim('-');
        return new ExportedFile(exporter.PivotXlsx(model), XlsxType, $"{(name.Length > 0 ? name : "tabela-przestawna")}.xlsx");
    }

    public Task<ExportedFile> ExportAnnualReportAsync(Guid viewerId, Guid ownerId, int year, CancellationToken ct = default) =>
        plusReports.ExportAnnualReportAsync(viewerId, ownerId, year, ct);

    public Task<ExportedFile> ExportAccountantAsync(Guid viewerId, Guid ownerId, int year, CancellationToken ct = default) =>
        plusReports.ExportAccountantAsync(viewerId, ownerId, year, ct);

    /// <summary>Lata, za które są operacje - do wyboru roku raportu (od najnowszego; bez operacji - rok bieżący).</summary>
    public async Task<IReadOnlyList<int>> GetYearsAsync(Guid viewerId, Guid ownerId, CancellationToken ct = default)
    {
        var all = await transactions.GetAsync(viewerId, ownerId, null, ct);
        var first = all.Count > 0 ? all.Min(t => t.Transaction.Date.Year) : clock.Today.Year;
        return Enumerable.Range(first, Math.Max(1, clock.Today.Year - first + 1)).Reverse().ToList();
    }

    private async Task<IReadOnlyList<TransactionView>> YearTransactionsAsync(Guid viewerId, Guid ownerId, int? year, CancellationToken ct)
    {
        var all = await transactions.GetAsync(viewerId, ownerId, null, ct);
        return all.Where(t => year is null || t.Transaction.Date.Year == year).OrderBy(t => t.Transaction.Date).ToList();
    }

    private static string ContentType(TableFormat format) => format == TableFormat.Xlsx ? XlsxType : CsvType;

    private static string Extension(TableFormat format) => format == TableFormat.Xlsx ? "xlsx" : "csv";
}
