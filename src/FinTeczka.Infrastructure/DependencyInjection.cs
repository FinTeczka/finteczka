using System.Net;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Import;
using FinTeczka.Application.Services;
using FinTeczka.Infrastructure.Background;
using FinTeczka.Infrastructure.Bonds;
using FinTeczka.Infrastructure.Fx;
using FinTeczka.Infrastructure.Import.Brokers;
using FinTeczka.Infrastructure.Import.PortfolioPerformance;
using FinTeczka.Infrastructure.Inflation;
using FinTeczka.Infrastructure.Logos;
using FinTeczka.Infrastructure.MarketData;
using FinTeczka.Infrastructure.Persistence.EfCore;
using FinTeczka.Infrastructure.Reports;
using FinTeczka.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace FinTeczka.Infrastructure;

public static class DependencyInjection
{
    /// <summary>Własne źródła notowań - program przedstawia się nazwą (użytek prywatny), bez danych instalacji.</summary>
    private const string CustomQuotesUserAgent = "Mozilla/5.0 (compatible; FinTeczka; private use)";
    private const string BrowserUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0 Safari/537.36";

    /// <summary>
    /// Rejestruje infrastrukturę. Konfiguracja:
    /// <list type="bullet">
    /// <item><c>ConnectionStrings:FinTeczka</c> = Data Source=data/finteczka.db</item>
    /// <item><c>Backup:Directory</c> = data/kopie (kopie zabezpieczające przed przywróceniem kopii)</item>
    /// <item><c>MarketData:Provider</c> = Yahoo (domyślnie) | Synthetic</item>
    /// <item><c>BackgroundJobs:Enabled</c> = true</item>
    /// </list>
    /// </summary>
    public static IServiceCollection AddFinTeczkaInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        AddPersistence(services, configuration);
        AddExternalServices(services, configuration);

        services.AddSingleton<IPasswordHasher, IdentityPasswordHasher>();
        services.AddSingleton<IRedFolderPdfRenderer, RedFolderPdfRenderer>();
        services.AddSingleton<IEmailSender, Mail.SmtpEmailSender>();
        services.AddSingleton<IPortfolioExporter, PortfolioExporter>();
        services.AddSingleton<IBankStatementParser, Import.Banks.BankStatementParser>();
        services.AddSingleton<IUtilityImportParser, Import.Utilities.UtilityWorkbookParser>();
        services.AddSingleton<IPriceFileReader, Import.Prices.PriceFileReader>();
        services.AddSingleton<IUtilityExporter, Reports.UtilityExporter>();
        services.AddScoped<DataSeeder>();
        services.AddScoped<IDemoDataSeeder, Demo.DemoDataSeeder>();
        services.AddSingleton<IDemoDataRemover, Demo.DemoDataRemover>();

        services.AddSingleton<ITransactionImporter, PortfolioPerformanceImporter>();
        services.AddSingleton<ITransactionImporter, GenericCsvImporter>();
        services.AddSingleton<ITransactionImporter, XtbImporter>();
        services.AddSingleton<ITransactionImporter, IbkrImporter>();
        services.AddSingleton<ITransactionImporter, IbkrFlexImporter>();
        services.AddSingleton<ITransactionImporter, MBankImporter>();
        services.AddSingleton<ITransactionImporter, TradeRepublicImporter>();
        services.AddSingleton<ITransactionImporter, BossaImporter>();
        services.AddSingleton<ITransactionImporter, ObligacjeSkarboweImporter>();
        services.AddSingleton<ITransactionImporter, GeneraliPpeImporter>();
        services.AddSingleton<ITransactionImporter, PkoSupermaklerImporter>();
        services.AddSingleton<ITransactionImporter, PekaoBrokerImporter>();
        services.AddSingleton<ITransactionImporter, MBankMInwestorImporter>();
        services.AddSingleton<ITransactionImporter, Trading212Importer>();
        services.AddSingleton<ITransactionImporter, RevolutInvestImporter>();
        services.AddSingleton<ITransactionImporter, SchwabImporter>();
        services.AddSingleton<ITransactionImporter, FreetradeImporter>();
        services.AddSingleton<ITransactionImporter, LightyearImporter>();
        services.AddSingleton<ITransactionImporter, ScalableCapitalImporter>();
        services.AddSingleton<IImportSchemaImporterFactory, Import.Schemas.SchemaImporterFactory>();

        // Zamykanie nieużywanych kluczy danych - zawsze, także bez zadań rynkowych (bezpieczeństwo, nie wygoda).
        services.AddHostedService<UserKeyMaintenanceWorker>();
        if (configuration.GetValue("BackgroundJobs:Enabled", true))
        {
            services.AddHostedService<MarketDataRefreshWorker>();
            services.AddSingleton<DailyMaintenanceWorker>();
            services.AddHostedService(sp => sp.GetRequiredService<DailyMaintenanceWorker>());
            services.AddHostedService<RedFolderAlertWorker>();
            services.AddHostedService<NotificationWorker>();
            services.AddHostedService<IbkrFlexWorker>();
            services.AddHostedService<CustomQuoteSourcesWorker>();
        }

        return services;
    }

    /// <summary>
    /// Szyfrowanie wierszy z wrażliwymi polami (<see cref="Domain.Users.ISealedEntity"/>): przechwytywanie odczytu i zapisu w EF Core, repozytorium
    /// kluczy użytkowników i pierwsze szyfrowanie jawnych danych. Kontekst bazy musi dostać przechwytywanie przez <see cref="UseFinTeczkaSealing"/>.
    /// </summary>
    public static IServiceCollection AddFinTeczkaSealing(this IServiceCollection services)
    {
        services.AddSingleton<IUserKeyRepository, EfUserKeyRepository>();
        services.AddSingleton<IPasskeyRepository, EfPasskeyRepository>();
        services.AddSingleton<ISealedDataMigrator, Persistence.EfCore.Sealing.SealedDataMigrator>();
        return services;
    }

    public static DbContextOptionsBuilder UseFinTeczkaSealing(this DbContextOptionsBuilder options) =>
        options.AddInterceptors(Persistence.EfCore.Sealing.SealingInterceptor.Instance, Persistence.EfCore.Sealing.SqliteSecureDeleteInterceptor.Instance)
            .ReplaceService<IStructuralTypeMaterializerSource, Persistence.EfCore.Sealing.SealingMaterializerSource>();

    private static void AddPersistence(IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("FinTeczka") ?? "Data Source=data/finteczka.db";
        services.AddFinTeczkaSealing();
        services.AddDbContextFactory<FinTeczkaDbContext>(o => o.UseSqlite(connectionString, x => x.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery))
            .UseFinTeczkaSealing());
        services.AddSingleton<IDataStoreInitializer, EfDataStoreInitializer>();
        services.AddSingleton<IUserRepository, EfUserRepository>();
        services.AddSingleton<IShareRepository, EfShareRepository>();
        services.AddSingleton<IWatchlistRepository, EfWatchlistRepository>();
        services.AddSingleton<IBrokerAccountRepository, EfBrokerAccountRepository>();
        services.AddSingleton<ITransactionRepository, EfTransactionRepository>();
        services.AddSingleton<IInstitutionRepository, EfInstitutionRepository>();
        services.AddSingleton<IHubDataStore, EfHubDataStore>();
        services.AddSingleton<IImportBatchRepository, EfImportBatchRepository>();
        services.AddSingleton<IInstrumentRepository, EfInstrumentRepository>();
        services.AddSingleton<IInstrumentOverrideRepository, EfInstrumentOverrideRepository>();
        services.AddSingleton<IPriceHistoryRepository, EfPriceHistoryRepository>();
        services.AddSingleton<IFxRateRepository, EfFxRateRepository>();
        services.AddSingleton<IInflationRepository, EfInflationRepository>();
        services.AddSingleton<IBondSeriesRepository, EfBondSeriesRepository>();
        services.AddSingleton<ILogoRepository, EfLogoRepository>();
        services.AddSingleton<IRedFolderRepository, EfRedFolderRepository>();
        services.AddSingleton<ITaxLossRepository, EfTaxLossRepository>();
        services.AddSingleton<ITaxTreatyRateRepository, EfTaxTreatyRateRepository>();
        services.AddSingleton<IValuationRepository, EfValuationRepository>();
        services.AddSingleton<IBankRepository, EfBankRepository>();
        services.AddSingleton<IUtilityRepository, EfUtilityRepository>();
        services.AddSingleton<IEstateRepository, EfEstateRepository>();
        services.AddSingleton<IRedFolderAlertRepository, EfRedFolderAlertRepository>();
        services.AddSingleton<ISettingsRepository, EfSettingsRepository>();
        services.AddSingleton<IAiAnalysisRepository, EfAiAnalysisRepository>();

        services.AddSingleton<IBackupStore, Backup.EfBackupStore>();
        services.AddSingleton<IBackupFile, Backup.BackupFile>();
        services.AddSingleton<IBackupArchive>(new Backup.BackupArchive(configuration["Backup:Directory"] ?? Path.Combine("data", "kopie")));
    }

    private static void AddExternalServices(IServiceCollection services, IConfiguration configuration)
    {
        static void Browser(HttpClient c, int timeoutSeconds = 30)
        {
            c.DefaultRequestHeaders.UserAgent.ParseAdd(BrowserUserAgent);
            c.DefaultRequestHeaders.Accept.ParseAdd("*/*");
            c.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
        }

        var handler = () => new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All, PooledConnectionLifetime = TimeSpan.FromMinutes(10) };

        if ((configuration["MarketData:Provider"] ?? "Yahoo").Equals("Synthetic", StringComparison.OrdinalIgnoreCase))
        {
            services.AddSingleton<IQuoteProvider, SyntheticQuoteProvider>();
            services.AddSingleton<IIssuerRegistry, NoIssuerRegistry>();
            services.AddSingleton<ICorporateCalendarProvider, NoCorporateCalendarProvider>();
            services.AddSingleton<IFundProfileProvider, MarketData.Funds.NoFundProfileProvider>();
            services.AddSingleton<IBackupMarketData, MarketData.Eulerpool.NoBackupMarketData>();
            services.AddSingleton<IEulerpoolInsightsProvider, MarketData.Eulerpool.NoEulerpoolInsightsProvider>();
            services.AddSingleton<ICustomQuoteFeed, MarketData.Custom.NoCustomQuoteFeed>();
        }
        else
        {
            services.AddHttpClient<IQuoteProvider, YahooFinanceQuoteProvider>(YahooFinanceQuoteProvider.HttpClientName, c => Browser(c, 20))
                .ConfigurePrimaryHttpMessageHandler(handler)
                .AddStandardResilienceHandler();
            // Kalendarz spółek (wyniki, dywidendy): ciasteczko sesji dostawca dołącza sam, więc bez wspólnego pojemnika ciasteczek.
            services.AddHttpClient<ICorporateCalendarProvider, YahooCorporateCalendarProvider>(YahooCorporateCalendarProvider.HttpClientName, c => Browser(c, 20))
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
                {
                    AutomaticDecompression = DecompressionMethods.All, PooledConnectionLifetime = TimeSpan.FromMinutes(10), UseCookies = false,
                });
            // Składy funduszy „na wskroś”: publiczne dane emitentów (każdy ze swoim klientem), zapas - skład ze źródła notowań.
            services.AddHttpClient<MarketData.Funds.IFundIssuerSource, MarketData.Funds.VanguardFundSource>(MarketData.Funds.VanguardFundSource.HttpClientName, c => Browser(c, 60))
                .ConfigurePrimaryHttpMessageHandler(handler);
            services.AddHttpClient<MarketData.Funds.IFundIssuerSource, MarketData.Funds.ISharesFundSource>(MarketData.Funds.ISharesFundSource.HttpClientName, c => Browser(c, 60))
                .ConfigurePrimaryHttpMessageHandler(handler);
            services.AddHttpClient<MarketData.Funds.IFundIssuerSource, MarketData.Funds.XtrackersFundSource>(MarketData.Funds.XtrackersFundSource.HttpClientName, c => Browser(c, 60))
                .ConfigurePrimaryHttpMessageHandler(handler);
            services.AddHttpClient<MarketData.Funds.IFundIssuerSource, MarketData.Funds.AmundiFundSource>(MarketData.Funds.AmundiFundSource.HttpClientName, c => Browser(c, 60))
                .ConfigurePrimaryHttpMessageHandler(handler);
            services.AddHttpClient<MarketData.Funds.IFundIssuerSource, MarketData.Funds.SpdrFundSource>(MarketData.Funds.SpdrFundSource.HttpClientName, c => Browser(c, 60))
                .ConfigurePrimaryHttpMessageHandler(handler);
            // Eulerpool (po podaniu klucza w Ustawieniach): gotowe podziały krajów i sektorów funduszy spoza obsługiwanych emitentów oraz
            // zapasowe dane rynkowe po Yahoo. Bez logów HttpClienta (nagłówek zawiera klucz) i bez ponawiania (każde zapytanie liczy się
            // do miesięcznego limitu) - błąd zostawia ostatnie dane, kolejna próba w następnym przebiegu.
            services.AddHttpClient<MarketData.Eulerpool.EulerpoolClient>(MarketData.Eulerpool.EulerpoolClient.HttpClientName, c =>
                {
                    c.DefaultRequestHeaders.Accept.ParseAdd("application/json");
                    c.Timeout = TimeSpan.FromSeconds(30);
                })
                .ConfigurePrimaryHttpMessageHandler(handler)
                .RemoveAllLoggers();
            services.AddTransient<MarketData.Funds.IFundBreakdownSource, MarketData.Funds.EulerpoolFundSource>();
            services.AddTransient<IBackupMarketData, MarketData.Eulerpool.EulerpoolMarketData>();
            services.AddTransient<IEulerpoolInsightsProvider, MarketData.Eulerpool.EulerpoolInsightsProvider>();
            // EulerpoolLogoSource nie jest rejestrowane w automatycznym łańcuchu logotypów - szkoda miesięcznego limitu 100 zapytań na ikonki.
            services.AddSingleton<MarketData.Funds.FundSourceCache>();
            services.AddTransient<IFundProfileProvider, MarketData.Funds.FundProfileProvider>();
            // Własne źródła notowań administratora (Opis.txt pkt 86): adres podaje administrator - połączenie nie trafi do usług metadanych chmury
            // (także przez przekierowanie), program przedstawia się własną nazwą, a ponawianiem i odstępami rządzi harmonogram źródła.
            services.AddHttpClient<ICustomQuoteFeed, MarketData.Custom.CustomQuoteFeed>(MarketData.Custom.CustomQuoteFeed.HttpClientName, c =>
                {
                    c.DefaultRequestHeaders.UserAgent.ParseAdd(CustomQuotesUserAgent);
                    c.DefaultRequestHeaders.Accept.ParseAdd("*/*");
                    c.Timeout = TimeSpan.FromSeconds(30);
                })
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
                {
                    AutomaticDecompression = DecompressionMethods.All, PooledConnectionLifetime = TimeSpan.FromMinutes(10), MaxAutomaticRedirections = 3,
                    ConnectCallback = Net.PublicAddressConnect.ConnectAsync,
                });
            // Rejestr spółek (Wikidata) - ISIN i kraj emitenta walorów; własny User-Agent zgodnie z zasadami Wikimedia.
            services.AddHttpClient<IIssuerRegistry, WikidataIssuerRegistry>(WikidataIssuerRegistry.HttpClientName, c =>
                {
                    c.DefaultRequestHeaders.UserAgent.ParseAdd(WikidataIssuerRegistry.UserAgent);
                    c.Timeout = TimeSpan.FromSeconds(60);
                })
                .ConfigurePrimaryHttpMessageHandler(handler);
        }

        // Prognozy analityków do ceny docelowej - aktywne po podaniu klucza w Ustawieniach. Bez ponawiania (każde zapytanie zużywa
        // dzienny limit) i bez logów HttpClienta - adres zapytania zawiera klucz API.
        services.AddHttpClient<IFundamentalsProvider, AlphaVantageFundamentalsProvider>(AlphaVantageFundamentalsProvider.HttpClientName, c =>
            {
                c.DefaultRequestHeaders.Accept.ParseAdd("application/json");
                c.Timeout = TimeSpan.FromSeconds(30);
            })
            .ConfigurePrimaryHttpMessageHandler(handler)
            .RemoveAllLoggers();

        // Analiza walorów przez AI - kluczem API użytkownika. Długi limit czasu (model myśli nad analizą; Claude odpowiada strumieniem, więc u niego
        // limit obejmuje tylko czekanie na początek odpowiedzi, a całość ma w kliencie własny limit 10 minut), bez standardowego ponawiania
        // (klient ponawia sam, raz i tylko po przeciążeniu albo błędzie serwera - udane zapytanie kosztuje) i bez logów HttpClienta - nagłówki zawierają klucz.
        // Adres serwera zgodnego z OpenAI podaje użytkownik - połączenie nie trafi do usług metadanych chmury (169.254.x.x) także przez nazwę
        // domeny wskazującą taki adres albo przez przekierowanie (bez przekierowań; API dostawców ich nie używają).
        services.AddHttpClient<IAiClient, Ai.AiClient>(Ai.AiClient.HttpClientName, c =>
            {
                c.DefaultRequestHeaders.Accept.ParseAdd("application/json");
                c.Timeout = TimeSpan.FromMinutes(5);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.All, PooledConnectionLifetime = TimeSpan.FromMinutes(10), AllowAutoRedirect = false,
                ConnectCallback = Net.PublicAddressConnect.ConnectAsync,
            })
            .RemoveAllLoggers();

        // Powiadomienia Pushover - bez logów HttpClienta (adres i treść formularza mogłyby trafić do logu).
        services.AddHttpClient<Application.Notifications.IPushoverClient, Notifications.PushoverClient>(Notifications.PushoverClient.HttpClientName, c =>
            {
                c.BaseAddress = Notifications.PushoverClient.BaseAddress;
                c.Timeout = TimeSpan.FromSeconds(20);
            })
            .ConfigurePrimaryHttpMessageHandler(handler)
            .RemoveAllLoggers();

        // Raporty Flex Query z Interactive Brokers - bez logów HttpClienta (token jest w adresie żądania).
        services.AddHttpClient<IIbkrFlexClient, Import.Brokers.IbkrFlexClient>(Import.Brokers.IbkrFlexClient.HttpClientName, c =>
            {
                c.BaseAddress = Import.Brokers.IbkrFlexClient.BaseAddress;
                Browser(c, 60);
            })
            .ConfigurePrimaryHttpMessageHandler(handler)
            .RemoveAllLoggers();

        // Zapasowe źródło cen (arkusz Google z GOOGLEFINANCE) - aktywne dopiero po podaniu linku w Ustawieniach.
        services.AddHttpClient<IBackupQuoteSource, GoogleSheetBackupQuoteSource>(GoogleSheetBackupQuoteSource.HttpClientName, c => Browser(c, 20))
            .ConfigurePrimaryHttpMessageHandler(handler);

        services.AddHttpClient<IExchangeRateProvider, NbpExchangeRateProvider>(NbpExchangeRateProvider.HttpClientName, c =>
            {
                c.DefaultRequestHeaders.Accept.ParseAdd("application/json");
                c.Timeout = TimeSpan.FromSeconds(30);
            })
            .ConfigurePrimaryHttpMessageHandler(handler)
            .AddStandardResilienceHandler();
        services.AddHttpClient<IInflationProvider, GusInflationProvider>(GusInflationProvider.HttpClientName, c => Browser(c, 40))
            .ConfigurePrimaryHttpMessageHandler(handler);
        services.AddHttpClient<IBondOfferProvider, ObligacjeSkarboweOfferProvider>(ObligacjeSkarboweOfferProvider.HttpClientName, c => Browser(c, 30))
            .ConfigurePrimaryHttpMessageHandler(handler);
        services.AddHttpClient(FmpLogoSource.HttpClientName, c => Browser(c, 15)).ConfigurePrimaryHttpMessageHandler(handler);
        services.AddTransient<ILogoSource>(sp => new FmpLogoSource(sp.GetRequiredService<IHttpClientFactory>().CreateClient(FmpLogoSource.HttpClientName)));
        services.AddTransient<ILogoSource>(sp => new FaviconLogoSource(sp.GetRequiredService<IHttpClientFactory>().CreateClient(FmpLogoSource.HttpClientName)));
        services.AddTransient<IBrokerIconSource>(sp => new BrokerIconSource(sp.GetRequiredService<IHttpClientFactory>().CreateClient(FmpLogoSource.HttpClientName)));
    }
}
