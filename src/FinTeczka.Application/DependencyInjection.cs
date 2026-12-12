using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Import;
using FinTeczka.Application.Security;
using FinTeczka.Application.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace FinTeczka.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddFinTeczkaApplication(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IAppClock, AppClock>();
        services.AddSingleton<AppEvents>();
        services.AddSingleton<BackgroundSignals>();
        services.AddSingleton<FxDownloadState>();
        services.AddSingleton<IntradayQuoteCache>();
        services.AddSingleton<CorporateEventsMisses>();

        // Szyfrowanie danych użytkowników (docs/szyfrowanie-danych.md, etap 2): klucze w pamięci są wspólne dla całego procesu.
        services.TryAddSingleton(new UserKeyOptions());
        services.AddSingleton<TransactionReadCache>();
        services.AddSingleton<PerformanceHistoryCache>();
        services.AddSingleton<NetWorthSummaryCache>();
        services.AddSingleton(sp =>
        {
            var store = new UserKeyStore(sp.GetRequiredService<TimeProvider>());
            // Migawki portfela, listy transakcji, historia wyników i skrót majątku trzymają dane odszyfrowane (albo zbudowane bez kluczy) - przy zmianie kluczy znikają.
            store.KeysChanged += userId =>
            {
                PortfolioService.Forget(userId);
                sp.GetRequiredService<TransactionReadCache>().Forget(userId);
                sp.GetRequiredService<PerformanceHistoryCache>().Forget(userId);
                sp.GetRequiredService<NetWorthSummaryCache>().Forget(userId);
                foreach (var listener in sp.GetServices<IUserKeyChangeListener>())
                {
                    listener.OnKeysChanged(userId);
                }
            };
            return store;
        });
        services.AddSingleton<ISealingKeyProvider>(sp => sp.GetRequiredService<UserKeyStore>());
        // Blokada po serii błędnych haseł - wspólna dla logowania i potwierdzania hasła w Ustawieniach, w pamięci całego procesu.
        services.AddSingleton<PasswordAttempts>();
        services.AddScoped<AdminConfirmation>();
        services.AddScoped<UserKeyPepper>();
        services.AddScoped<UserSecretSealer>();
        services.AddScoped<ServerDataKey>();
        services.AddScoped<UserKeyService>();
        services.AddScoped<TwoFactorService>();
        services.AddScoped<UserKeyMaintenance>();

        services.AddScoped<AccessService>();
        services.AddScoped<SettingsService>();
        services.AddScoped<ServerSecretsService>();
        services.AddScoped<UserService>();
        services.AddScoped<ShareService>();
        services.AddScoped<AccountService>();
        services.AddScoped<FxService>();
        services.AddScoped<LogoService>();
        services.AddScoped<InstrumentCatalog>();
        services.AddScoped<OwnPriceService>();
        services.AddScoped<OkiService>();
        services.AddScoped<UsEstateTaxService>();
        services.AddScoped<MenuAttentionService>();
        services.AddScoped<InstitutionService>();
        services.AddScoped<HubDataMaintenance>();
        services.AddScoped<TodayPricesService>();
        services.AddScoped<PriceFileService>();
        services.AddScoped<InstitutionOverviewService>();
        services.AddScoped<InstrumentService>();
        services.AddScoped<WatchlistService>();
        services.AddScoped<ImportRulesService>();
        services.AddScoped<CorporateActionsService>();
        // Jedno miejsce wymiany źródeł danych rynkowych: wbudowane źródła (Yahoo, Eulerpool, własne źródła administratora, arkusz).
        services.AddSingleton<DataService.CustomQuoteCache>();
        services.AddScoped<DataService.CustomQuoteSourceService>();
        services.AddScoped<DataService.LocalMarketDataSource>();
        services.AddScoped<IMarketDataSource>(sp => sp.GetRequiredService<DataService.LocalMarketDataSource>());
        services.AddScoped<MarketDataService>();
        services.AddScoped<IsinService>();
        services.AddScoped<TransactionService>();
        services.AddScoped<BondService>();
        services.AddScoped<PortfolioService>();
        services.AddScoped<PivotService>();
        services.AddSingleton<EulerpoolInsightsCache>();
        services.AddScoped<EulerpoolInsightsService>();
        services.AddScoped<PerformanceService>();
        services.AddScoped<PortfolioAnalyticsService>();
        services.AddScoped<ValuationService>();
        services.AddScoped<AiAnalysisService>();
        services.AddScoped<BankService>();
        services.AddScoped<RecurringChargeService>();
        services.AddSingleton<BankReclassification>();
        services.AddScoped<UtilityService>();
        services.AddScoped<EstateService>();
        services.AddScoped<NetWorthService>();
        services.AddScoped<GoalsService>();
        services.AddScoped<AgendaService>();
        services.AddScoped<Import.ImportSchemaService>();
        services.AddScoped<PvPaybackService>();
        services.AddScoped<DemoAccountService>();
        services.AddSingleton<DemoUsageTracker>();
        services.AddScoped<ReportService>();
        services.AddScoped<DataSourceMonitor>();
        services.AddScoped<CorporateCalendarService>();
        services.AddScoped<FundProfileService>();
        services.AddScoped<RedFolderService>();
        services.AddScoped<MailService>();
        services.AddScoped<RedFolderAlertService>();
        services.AddScoped<Notifications.NotificationService>();
        services.AddScoped<BackupService>();
        services.AddScoped<ImportService>();
        services.AddScoped<Import.IbkrFlexService>();

        services.AddSingleton<ILogoSource, GeneratedLogoSource>();

        // Domyślne implementacje punktów rozszerzeń w wydaniu Podstawowym (bez modułu FinTeczka Plus).
        // Moduł Plus (AddFinTeczkaPlusApplication) podmienia je na pełne implementacje.
        services.TryAddScoped<IFeatureGate, CoreOnlyFeatureGate>();
        services.TryAddSingleton<ITaxScheduleFactory, NullTaxScheduleFactory>();
        services.TryAddScoped<ICurrentYearTaxProvider, NullCurrentYearTaxProvider>();
        services.TryAddScoped<IPivotRealizedProvider, NullPivotRealizedProvider>();
        services.TryAddScoped<IPlusReportExporter, NullPlusReportExporter>();
        return services;
    }
}
