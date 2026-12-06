using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.DataService;
using FinTeczka.Application.Import;
using FinTeczka.Application.Notifications;
using FinTeczka.Application.Security;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Licensing;
using FinTeczka.Domain.Portfolio;
using FinTeczka.Domain.Settings;
using FinTeczka.Domain.Users;

namespace FinTeczka.Application.Tests.Licensing;

/// <summary>
/// Pilnuje obietnicy „nigdy nie zamykać” (Opis.txt B8) oraz czystej granicy Open-Core:
/// serwisy Podstawowej nie zależą od bramki licencyjnej, a aplikacja uruchamia się i działa
/// w czystym wydaniu Core-only (bez modułu FinTeczka Plus).
/// </summary>
public class ProArchitectureTests
{
    private static readonly Type[] AlwaysFreeServices =
    [
        typeof(ImportService),
        typeof(BackupService),
        typeof(UserKeyService),
        typeof(TwoFactorService),
        typeof(RedFolderService),
        typeof(RedFolderAlertService),
        typeof(NotificationService),
        typeof(AiAnalysisService),
        typeof(OkiService),
        typeof(FundProfileService),
        typeof(CustomQuoteSourceService),
        typeof(PerformanceService),
        typeof(BondService),
    ];

    [Fact]
    public void Always_free_services_never_depend_on_feature_gate()
    {
        var offenders = AlwaysFreeServices
            .Where(t => t.GetConstructors().SelectMany(c => c.GetParameters())
                .Any(p => p.ParameterType == typeof(IFeatureGate)))
            .Select(t => t.Name)
            .ToList();

        Assert.Empty(offenders);
    }

    [Fact]
    public void Pro_license_setting_uses_server_key_area_for_background_workers_and_backup()
    {
        Assert.Contains(SettingKeys.ProLicense, SettingKeys.ServerAreaKeys);
        Assert.Equal(KeyArea.Server, SettingKeys.AreaOf(SettingKeys.ProLicense));
    }

    [Fact]
    public async Task Core_only_host_runs_without_plus_module()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("coreuser");

        var gate = host.Get<IFeatureGate>();
        Assert.False(gate.IsPlusInstalled);
        Assert.False(await gate.HasProAsync(user.Id, ProFeature.TaxPitDetails));
        await Assert.ThrowsAsync<ProRequiredException>(() => gate.EnsureProAsync(user.Id, ProFeature.BondSwitchCalculator));

        Assert.Null(await host.Get<ICurrentYearTaxProvider>().GetCurrentYearAsync(user.Id, user.Id));

        var perf = await host.Get<PerformanceService>().CalculateAsync(new PerformanceRequest { ViewerId = user.Id, OwnerId = user.Id });
        Assert.False(perf.Real.HasTax);

        var folder = await host.Get<RedFolderService>().BuildReportAsync(user.Id, user.Id);
        Assert.Null(folder.TaxDueThisYearPln);

        var holdings = await host.Get<PivotService>().GetRowsAsync(user.Id, user.Id, PivotDataset.Holdings);
        Assert.Empty(holdings);
        await Assert.ThrowsAsync<ProRequiredException>(() => host.Get<PivotService>().GetRowsAsync(user.Id, user.Id, PivotDataset.Realized));

        var export = await host.Get<ReportService>().ExportHoldingsAsync(user.Id, user.Id, TableFormat.Csv);
        Assert.NotEmpty(export.Content);
        await Assert.ThrowsAsync<ProRequiredException>(() => host.Get<ReportService>().ExportAnnualReportAsync(user.Id, user.Id, 2026));
    }
}
