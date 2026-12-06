using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Import;
using FinTeczka.Application.Security;
using FinTeczka.Application.Services;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;
using FinTeczka.Domain.Users;
using FinTeczka.Infrastructure;
using FinTeczka.Infrastructure.Import.Brokers;
using FinTeczka.Infrastructure.Import.PortfolioPerformance;
using FinTeczka.Infrastructure.Persistence.EfCore;
using FinTeczka.Infrastructure.Reports;
using FinTeczka.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace FinTeczka.Application.Tests.TestSupport;

/// <summary>
/// Kontener z prawdziwymi usługami aplikacji, repozytoriami EF Core na własnej bazie SQLite w katalogu tymczasowym i atrapami dostawców
/// zewnętrznych. Czas zatrzymany na <see cref="DefaultNow"/> (2025-10-15 10:00 UTC = 12:00 w Warszawie).
/// </summary>
public class TestHost : IDisposable
{
    public const string Password = "Haslo-1234";
    public static readonly DateTimeOffset DefaultNow = new(2025, 10, 15, 10, 0, 0, TimeSpan.Zero);
    public static readonly DateOnly Today = new(2025, 10, 15);

    /// <summary>Baza po migracjach tworzona raz na przebieg testów - testy dostają jej kopie (migracje dla każdego testu trwałyby za długo).</summary>
    private static readonly Lazy<string> MigratedTemplate = new(() =>
    {
        var directory = Path.Combine(Path.GetTempPath(), $"finteczka-apptests-template-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "template.db");
        var options = new DbContextOptionsBuilder<FinTeczkaDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options;
        using (var db = new FinTeczkaDbContext(options))
        {
            db.Database.Migrate();
            db.Database.ExecuteSqlRaw("PRAGMA journal_mode=DELETE;"); // bez pliku -wal: kopia samego pliku bazy jest kompletna
        }

        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
        };
        return path;
    });

    private readonly string _directory;
    private readonly IServiceScope _scope;

    public TestHost(DateTimeOffset? now = null, Action<IServiceCollection>? configureExtra = null)
    {
        _directory = Path.Combine(Path.GetTempPath(), $"finteczka-apptests-{Guid.NewGuid():N}");
        Time = new FakeTimeProvider(now ?? DefaultNow);
        Nbp = new FakeExchangeRateProvider(Time);

        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(Logs));
        // Przed AddFinTeczkaApplication - tam TimeProvider jest rejestrowany przez TryAdd.
        services.AddSingleton<TimeProvider>(Time);
        // Klucz z hasła z 1000 iteracji zamiast 600 000 - logowanie w testach nie może trwać pół sekundy.
        services.AddSingleton(new UserKeyOptions { PasswordIterations = 1_000 });
        services.AddFinTeczkaApplication();

        // Repozytoria EF Core jak w Infrastructure/DependencyInjection.cs - każdy test na kopii raz zmigrowanej bazy SQLite.
        Directory.CreateDirectory(_directory);
        var database = Path.Combine(_directory, "finteczka.db");
        File.Copy(MigratedTemplate.Value, database);
        services.AddFinTeczkaSealing();
        services.AddDbContextFactory<FinTeczkaDbContext>(o => o.UseSqlite($"Data Source={database};Pooling=False",
            x => x.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery)).UseFinTeczkaSealing());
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
        services.AddSingleton<IBankStatementParser, Infrastructure.Import.Banks.BankStatementParser>();
        services.AddSingleton<IUtilityRepository, EfUtilityRepository>();
        services.AddSingleton<IEstateRepository, EfEstateRepository>();
        services.AddSingleton<IRedFolderAlertRepository, EfRedFolderAlertRepository>();
        services.AddSingleton<IUtilityImportParser, Infrastructure.Import.Utilities.UtilityWorkbookParser>();
        services.AddSingleton<IPriceFileReader, Infrastructure.Import.Prices.PriceFileReader>();
        services.AddSingleton<IUtilityExporter, Infrastructure.Reports.UtilityExporter>();
        services.AddScoped<IDemoDataSeeder, Infrastructure.Demo.DemoDataSeeder>();
        services.AddSingleton<IDemoDataRemover, Infrastructure.Demo.DemoDataRemover>();
        services.AddSingleton<ISettingsRepository, EfSettingsRepository>();
        services.AddSingleton<IAiAnalysisRepository, EfAiAnalysisRepository>();
        services.AddSingleton<IBackupStore, Infrastructure.Backup.EfBackupStore>();
        services.AddSingleton<IBackupFile, Infrastructure.Backup.BackupFile>();
        services.AddSingleton<IBackupArchive>(new Infrastructure.Backup.BackupArchive(Path.Combine(_directory, "kopie")));

        // Dostawcy zewnętrzni - atrapy; hashowanie haseł i PDF - prawdziwe implementacje.
        services.AddSingleton<IQuoteProvider>(Quotes);
        services.AddSingleton<IBackupQuoteSource>(Backup);
        services.AddSingleton<IExchangeRateProvider>(Nbp);
        services.AddSingleton<IInflationProvider>(Inflation);
        services.AddSingleton<IBondOfferProvider>(Offer);
        services.AddSingleton<IFundamentalsProvider>(Fundamentals);
        services.AddSingleton<IIssuerRegistry>(Issuers);
        services.AddSingleton<ICorporateCalendarProvider>(Calendar);
        services.AddSingleton<IFundProfileProvider>(FundProfiles);
        services.AddSingleton<IBackupMarketData>(BackupData);
        services.AddSingleton<IEulerpoolInsightsProvider, Infrastructure.MarketData.Eulerpool.NoEulerpoolInsightsProvider>();
        services.AddSingleton<ICustomQuoteFeed>(CustomQuotes);
        services.AddSingleton<IAiClient>(Ai);
        services.AddSingleton<IPasswordHasher, IdentityPasswordHasher>();
        services.AddSingleton<IRedFolderPdfRenderer, RedFolderPdfRenderer>();
        services.AddSingleton<IEmailSender>(Mail);
        services.AddSingleton<Application.Notifications.IPushoverClient>(Pushover);
        services.AddSingleton<IIbkrFlexClient>(IbkrFlex);
        services.AddSingleton<ISecretProtector, FakeSecretProtector>();
        services.AddSingleton<IServerKeyVault>(KeyVault);
        services.AddSingleton<IKeyRingRefresher>(KeyRing);
        services.AddSingleton<IPortfolioExporter, PortfolioExporter>();
        services.AddSingleton<ITransactionImporter, GenericCsvImporter>();
        services.AddSingleton<IImportSchemaImporterFactory, Infrastructure.Import.Schemas.SchemaImporterFactory>();
        services.AddSingleton<ITransactionImporter, PortfolioPerformanceImporter>();
        services.AddSingleton<ITransactionImporter, XtbMockImporter>();
        services.AddSingleton<ITransactionImporter, XtbImporter>();
        services.AddSingleton<ITransactionImporter, IbkrImporter>();
        services.AddSingleton<ITransactionImporter, IbkrFlexImporter>();
        services.AddSingleton<ITransactionImporter, MBankImporter>();
        services.AddSingleton<ITransactionImporter, TradeRepublicImporter>();
        services.AddSingleton<ITransactionImporter, BossaImporter>();
        services.AddSingleton<ITransactionImporter, ObligacjeSkarboweImporter>();
        services.AddSingleton<ITransactionImporter, PkoSupermaklerImporter>();
        services.AddSingleton<ITransactionImporter, PekaoBrokerImporter>();
        services.AddSingleton<ITransactionImporter, MBankMInwestorImporter>();
        services.AddSingleton<ITransactionImporter, Trading212Importer>();
        services.AddSingleton<ITransactionImporter, RevolutInvestImporter>();
        services.AddSingleton<ITransactionImporter, SchwabImporter>();
        services.AddSingleton<ITransactionImporter, FreetradeImporter>();
        services.AddSingleton<ITransactionImporter, LightyearImporter>();
        services.AddSingleton<ITransactionImporter, ScalableCapitalImporter>();
        configureExtra?.Invoke(services);

        Provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        _scope = Provider.CreateScope();
        // Jak DataSeeder przy starcie aplikacji: opcjonalne dane startowe modułu Plus (np. tabela stawek z umów podatkowych).
        foreach (var init in _scope.ServiceProvider.GetServices<IPlusStartupInitializer>())
        {
            init.InitializeAsync().GetAwaiter().GetResult();
        }
        // Jak start aplikacji: klucz serwera (adresy e-mail i nazwy użytkowników są nim szyfrowane we wszystkich testach) i lista szyfrujących.
        Get<UserKeyMaintenance>().LoadAsync().GetAwaiter().GetResult();
    }

    public FakeTimeProvider Time { get; }
    public FakeQuoteProvider Quotes { get; } = new();
    public FakeServerKeyVault KeyVault { get; } = new();
    public FakeKeyRingRefresher KeyRing { get; } = new();
    public FakeBackupQuoteSource Backup { get; } = new();
    public FakeExchangeRateProvider Nbp { get; }
    public FakeInflationProvider Inflation { get; } = new();
    public FakeBondOfferProvider Offer { get; } = new();
    public FakeFundamentalsProvider Fundamentals { get; } = new();
    public FakeIssuerRegistry Issuers { get; } = new();
    public FakeCorporateCalendarProvider Calendar { get; } = new();
    public FakeFundProfileProvider FundProfiles { get; } = new();
    public FakeBackupMarketData BackupData { get; } = new();
    public FakeCustomQuoteFeed CustomQuotes { get; } = new();
    public FakeEmailSender Mail { get; } = new();
    public FakePushoverClient Pushover { get; } = new();
    public FakeIbkrFlexClient IbkrFlex { get; } = new();
    public FakeAiClient Ai { get; } = new();

    /// <summary>Log aplikacji (kategorie FinTeczka).</summary>
    public FakeLoggerProvider Logs { get; } = new();
    public ServiceProvider Provider { get; }

    public T Get<T>() where T : notnull => _scope.ServiceProvider.GetRequiredService<T>();

    public IServiceScope CreateScope() => Provider.CreateScope();

    public UserService Users => Get<UserService>();
    public AccessService Access => Get<AccessService>();
    public ShareService Shares => Get<ShareService>();
    public AccountService Accounts => Get<AccountService>();
    public TransactionService Transactions => Get<TransactionService>();
    public InstrumentService Instruments => Get<InstrumentService>();
    public PortfolioService Portfolio => Get<PortfolioService>();
    public BondService Bonds => Get<BondService>();
    public ImportService Import => Get<ImportService>();
    public PerformanceService Performance => Get<PerformanceService>();
    public RedFolderService RedFolder => Get<RedFolderService>();
    public SettingsService Settings => Get<SettingsService>();
    public ValuationService Valuation => Get<ValuationService>();
    public BankService Bank => Get<BankService>();
    public UtilityService Media => Get<UtilityService>();
    public EstateService Estates => Get<EstateService>();
    public RedFolderAlertService Alerts => Get<RedFolderAlertService>();
    public BackupService Backups => Get<BackupService>();
    public AiAnalysisService AiAnalysis => Get<AiAnalysisService>();
    public Application.Notifications.NotificationService Notifications => Get<Application.Notifications.NotificationService>();

    // ---------------------------------------------------------------- scenariusze

    /// <summary>
    /// Szyfrowanie danych wszystkich rejestrowanych użytkowników (zmienna środowiskowa FINTECZKA_TEST_ENCRYPTION=1) - cały zestaw testów
    /// przechodzi wtedy na zaszyfrowanych wierszach, co wychwytuje zapytania liczone przez bazę na polach z pakietu.
    /// </summary>
    public static bool EncryptAllUsers { get; } = Environment.GetEnvironmentVariable("FINTECZKA_TEST_ENCRYPTION") == "1";

    public async Task<User> RegisterAsync(string userName, string? displayName = null)
    {
        var user = await Users.RegisterAsync(userName, displayName ?? userName, Password);
        if (EncryptAllUsers)
        {
            await Get<UserKeyService>().OpenAsync(user, Password);
        }

        return user;
    }

    /// <summary>Logowanie z otwarciem kluczy danych (pierwsze włącza szyfrowanie i szyfruje dotychczasowe dane użytkownika).</summary>
    public Task<KeyOpenResult> OpenKeysAsync(User user, string password = Password) => Get<UserKeyService>().OpenAsync(user, password);

    public Task<BrokerAccount> CreateAccountAsync(Guid userId, string name = "Konto", BrokerKind broker = BrokerKind.Xtb,
        AccountWrapper wrapper = AccountWrapper.Standard, params string[] additionalCurrencies) =>
        Accounts.CreateAsync(userId, new AccountInput
        {
            Name = name,
            Broker = broker,
            Wrapper = wrapper,
            BaseCurrency = "PLN",
            AdditionalCurrencies = additionalCurrencies.ToList(),
        });

    public async Task<Transaction> CashAsync(Guid userId, BrokerAccount account, TransactionType type, decimal amount, DateTime date,
        string currency = "PLN", decimal tax = 0, Guid? instrumentId = null)
    {
        var result = await Transactions.CreateAsync(userId, new TransactionInput
        {
            Type = type,
            BrokerAccountId = account.Id,
            CashAccountId = account.CashAccounts.Single(c => c.Currency == currency).Id,
            InstrumentId = instrumentId,
            Date = date,
            GrossAmount = amount,
            Tax = tax,
        });
        return result.Value;
    }

    public Task<Transaction> DepositAsync(Guid userId, BrokerAccount account, decimal amount, DateTime date, string currency = "PLN") =>
        CashAsync(userId, account, TransactionType.Deposit, amount, date, currency);

    public async Task<Transaction> TradeAsync(Guid userId, BrokerAccount account, Instrument instrument, TransactionType type, decimal quantity,
        decimal price, DateTime date, decimal fee = 0, string cashCurrency = "PLN")
    {
        var result = await Transactions.CreateAsync(userId, new TransactionInput
        {
            Type = type,
            BrokerAccountId = account.Id,
            CashAccountId = account.CashAccounts.Single(c => c.Currency == cashCurrency).Id,
            SecuritiesAccountId = account.SecuritiesAccounts[0].Id,
            InstrumentId = instrument.Id,
            Date = date,
            Quantity = quantity,
            Price = price,
            Fee = fee,
        });
        return result.Value;
    }

    /// <summary>Instrument utworzony tak jak z wyszukiwarki: na podstawie notowania u dostawcy.</summary>
    public Task<Instrument> AddInstrumentAsync(string quoteSymbol, decimal price, string currency, string type = "EQUITY", string? exchange = "NMS",
        decimal? previousClose = null, string? name = null)
    {
        Quotes.Set(quoteSymbol, price, currency, type, exchange, name, previousClose);
        return Instruments.GetOrCreateFromQuoteSymbolAsync(quoteSymbol);
    }

    public void Dispose()
    {
        _scope.Dispose();
        Provider.Dispose();
        try
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }
}
