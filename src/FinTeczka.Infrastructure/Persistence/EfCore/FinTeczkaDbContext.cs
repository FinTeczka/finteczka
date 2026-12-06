using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Ai;
using FinTeczka.Domain.Bonds;
using FinTeczka.Domain.Estates;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.RedFolder;
using FinTeczka.Domain.Settings;
using FinTeczka.Domain.Tax;
using FinTeczka.Domain.Transactions;
using FinTeczka.Domain.Users;
using FinTeczka.Domain.Utilities;
using FinTeczka.Domain.Valuation;
using FinTeczka.Application.Security;
using FinTeczka.Infrastructure.Persistence.EfCore.Sealing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace FinTeczka.Infrastructure.Persistence.EfCore;

/// <summary>
/// Kontekst EF Core. Mapowanie nie używa funkcji specyficznych dla SQLite - zmiana dostawcy
/// (PostgreSQL, SQL Server) sprowadza się do innego UseXxx() i nowych migracji.
/// </summary>
public sealed class FinTeczkaDbContext : DbContext
{
    public FinTeczkaDbContext(DbContextOptions<FinTeczkaDbContext> options) : base(options) =>
        ChangeTracker.Tracked += (_, e) => SealingInterceptor.OnTracked(e);

    /// <summary>
    /// Kopia zapasowa: zaszyfrowane pakiety wierszy (<see cref="ISealedEntity"/>) są przenoszone bez odszyfrowywania i szyfrowania - w kopii
    /// i po przywróceniu zostają szyfrogramy, a kolumny wrażliwych pól mają wartości neutralne.
    /// </summary>
    public bool RawSealing { get; set; }

    /// <summary>Klucze danych z kontenera aplikacji, który utworzył kontekst (null - kontekst bez kontenera, np. migracje przy budowie bazy testowej).</summary>
    internal ISealingKeyProvider? SealingKeys => _sealingKeys ??=
        this.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider?.GetService<ISealingKeyProvider>();

    private ISealingKeyProvider? _sealingKeys;

    /// <summary>Prawdziwe wartości encji na czas zapisu (w bazie lądują wartości neutralne) - przywracane po zapisie (<see cref="SealingInterceptor"/>).</summary>
    internal List<SealingInterceptor.PendingValue>? PendingSealedValues { get; set; }

    public DbSet<User> Users => Set<User>();
    public DbSet<PortfolioShare> Shares => Set<PortfolioShare>();
    public DbSet<WatchlistItem> Watchlist => Set<WatchlistItem>();
    public DbSet<BrokerAccount> BrokerAccounts => Set<BrokerAccount>();
    public DbSet<CashAccount> CashAccounts => Set<CashAccount>();
    public DbSet<SecuritiesAccount> SecuritiesAccounts => Set<SecuritiesAccount>();
    public DbSet<Transaction> Transactions => Set<Transaction>();
    public DbSet<ImportBatch> ImportBatches => Set<ImportBatch>();
    public DbSet<Instrument> Instruments => Set<Instrument>();
    public DbSet<InstrumentOverride> InstrumentOverrides => Set<InstrumentOverride>();
    public DbSet<PricePoint> Prices => Set<PricePoint>();
    public DbSet<InstrumentLogo> Logos => Set<InstrumentLogo>();
    public DbSet<FxRate> FxRates => Set<FxRate>();
    public DbSet<InflationRate> Inflation => Set<InflationRate>();
    public DbSet<TreasuryBondSeries> BondSeries => Set<TreasuryBondSeries>();
    public DbSet<RedFolderEntry> RedFolder => Set<RedFolderEntry>();
    public DbSet<RedFolderAlert> RedFolderAlerts => Set<RedFolderAlert>();
    public DbSet<RedFolderRecipient> RedFolderRecipients => Set<RedFolderRecipient>();
    public DbSet<RedFolderAlertEvent> RedFolderAlertEvents => Set<RedFolderAlertEvent>();
    public DbSet<TaxLoss> TaxLosses => Set<TaxLoss>();
    public DbSet<TaxTreatyRate> TaxTreatyRates => Set<TaxTreatyRate>();
    public DbSet<InstrumentFundamentals> Fundamentals => Set<InstrumentFundamentals>();
    public DbSet<TargetPriceAssumption> TargetPriceAssumptions => Set<TargetPriceAssumption>();
    public DbSet<BankAccount> BankAccounts => Set<BankAccount>();
    public DbSet<BankTransaction> BankTransactions => Set<BankTransaction>();
    public DbSet<BankImportBatch> BankImportBatches => Set<BankImportBatch>();
    public DbSet<BankRule> BankRules => Set<BankRule>();
    public DbSet<BankCategory> BankCategories => Set<BankCategory>();
    public DbSet<BankCategoryRule> BankCategoryRules => Set<BankCategoryRule>();
    public DbSet<UtilityMeter> UtilityMeters => Set<UtilityMeter>();
    public DbSet<UtilityReading> UtilityReadings => Set<UtilityReading>();
    public DbSet<Estate> Estates => Set<Estate>();
    public DbSet<EstateInspection> EstateInspections => Set<EstateInspection>();
    public DbSet<EstateInsurance> EstateInsurances => Set<EstateInsurance>();
    public DbSet<EstateEntry> EstateEntries => Set<EstateEntry>();
    public DbSet<AppSetting> Settings => Set<AppSetting>();
    public DbSet<UserSetting> UserSettings => Set<UserSetting>();
    public DbSet<UserKeySet> UserKeySets => Set<UserKeySet>();
    public DbSet<UserPasskey> UserPasskeys => Set<UserPasskey>();
    public DbSet<UserAreaKey> UserAreaKeys => Set<UserAreaKey>();
    public DbSet<UserKeySession> UserKeySessions => Set<UserKeySession>();
    public DbSet<ShareKey> ShareKeys => Set<ShareKey>();
    public DbSet<RedFolderPreparedPdf> RedFolderPreparedPdfs => Set<RedFolderPreparedPdf>();
    public DbSet<RedFolderTestPdf> RedFolderTestPdfs => Set<RedFolderTestPdf>();
    public DbSet<InstrumentAlias> InstrumentAliases => Set<InstrumentAlias>();
    public DbSet<AiAnalysis> AiAnalyses => Set<AiAnalysis>();
    public DbSet<Institution> Institutions => Set<Institution>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<User>(e =>
        {
            e.HasIndex(x => x.UserName).IsUnique();
            e.Property(x => x.UserName).HasMaxLength(64);
            e.Property(x => x.DisplayName).HasMaxLength(128);
            e.Property(x => x.Theme).HasMaxLength(16);
            e.Property(x => x.BaseCurrency).HasMaxLength(8);
        });

        modelBuilder.Entity<WatchlistItem>(e => e.HasIndex(x => new { x.UserId, x.InstrumentId }).IsUnique());

        modelBuilder.Entity<PortfolioShare>(e =>
        {
            e.HasIndex(x => x.OwnerUserId);
            e.HasIndex(x => x.GranteeUserId);
        });

        modelBuilder.Entity<BrokerAccount>(e =>
        {
            e.HasIndex(x => x.OwnerUserId);
            e.Property(x => x.Name).HasMaxLength(128);
            e.Property(x => x.BaseCurrency).HasMaxLength(8);
            e.Property(x => x.BrokerCountry).HasMaxLength(2);
            e.HasMany(x => x.CashAccounts).WithOne().HasForeignKey(x => x.BrokerAccountId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.SecuritiesAccounts).WithOne().HasForeignKey(x => x.BrokerAccountId).OnDelete(DeleteBehavior.Cascade);
            e.Navigation(x => x.CashAccounts).AutoInclude();
            e.Navigation(x => x.SecuritiesAccounts).AutoInclude();
        });

        // Instytucje (B6): nazwa, kontakt, strona i notatka w zaszyfrowanym pakiecie - wyszukiwanie po nazwie w pamięci (InstitutionNames.Key).
        modelBuilder.Entity<Institution>(e =>
        {
            e.HasIndex(x => x.OwnerUserId);
            e.Property(x => x.Name).HasMaxLength(80);
            e.Property(x => x.Contact).HasMaxLength(300);
            e.Property(x => x.Website).HasMaxLength(200);
            e.Property(x => x.Note).HasMaxLength(2000);
        });

        modelBuilder.Entity<CashAccount>(e =>
        {
            e.HasIndex(x => x.OwnerUserId);
            e.Property(x => x.Currency).HasMaxLength(8);
        });
        modelBuilder.Entity<SecuritiesAccount>(e => e.HasIndex(x => x.OwnerUserId));

        modelBuilder.Entity<Transaction>(e =>
        {
            e.HasIndex(x => x.BrokerAccountId);
            e.HasIndex(x => x.CounterBrokerAccountId);
            e.HasIndex(x => x.InstrumentId);
            e.HasIndex(x => x.ImportBatchId);
            // Odcisk operacji jest w zaszyfrowanym pakiecie (w kolumnie wartość neutralna) - duplikaty importu porównuje się w pamięci.
            e.Property(x => x.Currency).HasMaxLength(8);
            e.Property(x => x.PriceCurrency).HasMaxLength(8);
            e.Property(x => x.CounterCurrency).HasMaxLength(8);
            e.Property(x => x.Source).HasMaxLength(64);
            e.Property(x => x.LotKey).HasMaxLength(64);
            e.Property(x => x.HolderLabel).HasMaxLength(100);
        });

        modelBuilder.Entity<ImportBatch>(e => e.HasIndex(x => x.OwnerUserId));

        modelBuilder.Entity<Instrument>(e =>
        {
            e.HasIndex(x => x.QuoteSymbol);
            e.HasIndex(x => x.Symbol);
            e.HasIndex(x => x.Isin);
            e.Property(x => x.Symbol).HasMaxLength(32);
            e.Property(x => x.QuoteSymbol).HasMaxLength(32);
            e.Property(x => x.Currency).HasMaxLength(8);
            e.Property(x => x.BackupQuoteFormula).HasMaxLength(InstrumentLimits.BackupQuoteFormulaLength);
            e.HasIndex(x => x.OwnerUserId);
            e.Property(x => x.UnderlyingSymbol).HasMaxLength(InstrumentLimits.UnderlyingSymbolLength);
            e.HasIndex(x => x.UnderlyingInstrumentId);
            e.Ignore(x => x.Option); // warunki opcji z kolumn powyżej - nie osobna tabela
        });

        modelBuilder.Entity<InstrumentOverride>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.InstrumentId }).IsUnique();
            e.HasIndex(x => x.QuoteInstrumentId);
            e.Property(x => x.Symbol).HasMaxLength(32);
            e.Property(x => x.Name).HasMaxLength(200);
            e.Property(x => x.Isin).HasMaxLength(20);
            e.Property(x => x.Exchange).HasMaxLength(32);
            e.Property(x => x.Country).HasMaxLength(2);
            e.Property(x => x.Sector).HasMaxLength(100);
            e.Property(x => x.Website).HasMaxLength(200);
        });
        modelBuilder.Entity<PricePoint>(e => e.HasKey(x => new { x.InstrumentId, x.Date }));
        modelBuilder.Entity<InstrumentLogo>(e => e.HasKey(x => x.InstrumentId));
        modelBuilder.Entity<FxRate>(e =>
        {
            e.HasKey(x => new { x.Currency, x.Date });
            e.Property(x => x.Currency).HasMaxLength(8);
        });
        modelBuilder.Entity<InflationRate>(e => e.HasKey(x => new { x.Year, x.Month }));
        modelBuilder.Entity<TreasuryBondSeries>(e => e.HasIndex(x => x.Series).IsUnique());
        modelBuilder.Entity<RedFolderEntry>(e =>
        {
            e.HasIndex(x => x.OwnerUserId);
            e.HasIndex(x => x.BankAccountId);
            e.HasIndex(x => x.EstateId);
            e.HasIndex(x => x.LoanId);
            e.HasIndex(x => x.MovableId);
            e.Ignore(x => x.DepositList); // odczyt z kolumny Deposits (JSON) - nie powiązanie tabel
            e.Ignore(x => x.FactList); // odczyt z kolumny Facts (JSON)
            e.Property(x => x.AmountAsOf).HasMaxLength(10);
        });
        modelBuilder.Entity<RedFolderAlert>(e =>
        {
            e.HasIndex(x => x.OwnerUserId).IsUnique();
            e.HasIndex(x => x.CheckInTokenHash);
            e.Property(x => x.Message).HasMaxLength(2000);
            e.Property(x => x.CheckInTokenHash).HasMaxLength(64);
        });
        modelBuilder.Entity<RedFolderRecipient>(e =>
        {
            e.HasIndex(x => x.OwnerUserId);
            e.HasIndex(x => x.AccessTokenHash);
            e.HasIndex(x => x.BlockTokenHash);
            e.Property(x => x.Name).HasMaxLength(80);
            e.Property(x => x.Email).HasMaxLength(254);
            e.Property(x => x.Question1).HasMaxLength(200);
            e.Property(x => x.Question2).HasMaxLength(200);
            e.Property(x => x.Question3).HasMaxLength(200);
            e.Property(x => x.AccessTokenHash).HasMaxLength(64);
            e.Property(x => x.BlockTokenHash).HasMaxLength(64);
            e.Property(x => x.DownloadTicketHash).HasMaxLength(64);
        });
        modelBuilder.Entity<RedFolderAlertEvent>(e =>
        {
            e.HasIndex(x => new { x.OwnerUserId, x.AtUtc });
            e.Property(x => x.Detail).HasMaxLength(300);
        });
        modelBuilder.Entity<TaxLoss>(e => e.HasIndex(x => x.OwnerUserId));
        modelBuilder.Entity<TaxTreatyRate>(e =>
        {
            e.HasIndex(x => x.CountryCode).IsUnique();
            e.Property(x => x.CountryCode).HasMaxLength(2);
            e.Property(x => x.Note).HasMaxLength(500);
        });
        modelBuilder.Entity<InstrumentFundamentals>(e =>
        {
            e.HasIndex(x => x.InstrumentId).IsUnique();
            e.Property(x => x.Symbol).HasMaxLength(32);
            e.Property(x => x.Source).HasMaxLength(64);
            e.Property(x => x.Error).HasMaxLength(500);
        });
        modelBuilder.Entity<TargetPriceAssumption>(e => e.HasIndex(x => new { x.UserId, x.InstrumentId }).IsUnique());
        modelBuilder.Entity<BankAccount>(e =>
        {
            e.HasIndex(x => x.OwnerUserId);
            e.Property(x => x.Name).HasMaxLength(128);
            e.Property(x => x.BankName).HasMaxLength(120);
            e.Property(x => x.Currency).HasMaxLength(8);
            e.Property(x => x.AccountNumber).HasMaxLength(64);
            e.Property(x => x.SourceKey).HasMaxLength(200);
        });
        modelBuilder.Entity<BankTransaction>(e =>
        {
            e.HasIndex(x => x.OwnerUserId);
            // Odcisk operacji jest w zaszyfrowanym pakiecie (w kolumnie wartość neutralna) - indeks tylko po koncie, duplikaty porównuje się w pamięci.
            e.HasIndex(x => x.BankAccountId);
            e.Property(x => x.Currency).HasMaxLength(8);
            e.Property(x => x.Description).HasMaxLength(1000);
            e.Property(x => x.Counterparty).HasMaxLength(300);
            e.Property(x => x.CounterpartyAccount).HasMaxLength(64);
            e.Property(x => x.Category).HasMaxLength(100);
            e.Property(x => x.ExternalId).HasMaxLength(64);
            e.Property(x => x.Note).HasMaxLength(500);
            e.Property(x => x.CategoryKey).HasMaxLength(64);
        });
        modelBuilder.Entity<BankCategory>(e =>
        {
            e.HasIndex(x => x.OwnerUserId);
            e.Property(x => x.Name).HasMaxLength(60);
            e.Property(x => x.Group).HasMaxLength(60);
        });
        modelBuilder.Entity<BankCategoryRule>(e =>
        {
            e.HasIndex(x => x.OwnerUserId);
            e.Property(x => x.Pattern).HasMaxLength(300);
            e.Property(x => x.CategoryKey).HasMaxLength(64);
        });
        modelBuilder.Entity<UtilityMeter>(e =>
        {
            e.HasIndex(x => x.OwnerUserId);
            e.HasIndex(x => x.EstateId);
            e.Property(x => x.Name).HasMaxLength(60);
            e.Property(x => x.Unit).HasMaxLength(16);
        });
        // Nieruchomości: nazwy, adresy, numery i kwoty w zaszyfrowanych pakietach (kolumny z wartościami neutralnymi) - porządek i wyszukiwanie w pamięci.
        modelBuilder.Entity<Estate>(e =>
        {
            e.HasIndex(x => x.OwnerUserId);
            e.Property(x => x.Name).HasMaxLength(80);
            e.Property(x => x.Address).HasMaxLength(300);
            e.Property(x => x.LandRegistryNumber).HasMaxLength(40);
            e.Property(x => x.PlotNumber).HasMaxLength(100);
            e.Property(x => x.Notes).HasMaxLength(2000);
        });
        modelBuilder.Entity<EstateInspection>(e =>
        {
            e.HasIndex(x => new { x.OwnerUserId, x.EstateId });
            e.Property(x => x.Title).HasMaxLength(80);
            e.Property(x => x.Performer).HasMaxLength(120);
            e.Property(x => x.Note).HasMaxLength(500);
        });
        modelBuilder.Entity<EstateInsurance>(e =>
        {
            e.HasIndex(x => new { x.OwnerUserId, x.EstateId });
            e.Property(x => x.Insurer).HasMaxLength(120);
            e.Property(x => x.PolicyNumber).HasMaxLength(60);
            e.Property(x => x.Scope).HasMaxLength(300);
            e.Property(x => x.Note).HasMaxLength(500);
        });
        modelBuilder.Entity<EstateEntry>(e =>
        {
            e.HasIndex(x => new { x.OwnerUserId, x.EstateId, x.Date });
            e.Property(x => x.Note).HasMaxLength(300);
        });
        modelBuilder.Entity<UtilityReading>(e =>
        {
            e.HasIndex(x => new { x.OwnerUserId, x.MeterId, x.Date });
            e.Property(x => x.Note).HasMaxLength(300);
        });
        modelBuilder.Entity<BankImportBatch>(e =>
        {
            e.HasIndex(x => x.OwnerUserId);
            e.Property(x => x.FileName).HasMaxLength(1000);
            e.Property(x => x.Format).HasMaxLength(200);
        });
        modelBuilder.Entity<BankRule>(e =>
        {
            e.HasIndex(x => x.OwnerUserId);
            e.Property(x => x.Pattern).HasMaxLength(300);
            e.Property(x => x.Label).HasMaxLength(200);
        });
        modelBuilder.Entity<AppSetting>(e => e.HasKey(x => x.Key));
        modelBuilder.Entity<UserSetting>(e =>
        {
            e.HasIndex(x => new { x.OwnerUserId, x.Key }).IsUnique();
            e.Property(x => x.Key).HasMaxLength(64);
        });
        modelBuilder.Entity<UserKeySet>(e =>
        {
            e.HasKey(x => x.UserId);
            e.Property(x => x.PepperId).HasMaxLength(32);
        });
        modelBuilder.Entity<UserAreaKey>(e => e.HasIndex(x => x.UserId));
        modelBuilder.Entity<UserPasskey>(e =>
        {
            e.HasIndex(x => x.CredentialId).IsUnique();
            e.HasIndex(x => x.UserId);
        });
        modelBuilder.Entity<UserKeySession>(e =>
        {
            e.HasIndex(x => x.UserId);
            e.HasIndex(x => x.ExpiresAtUtc);
        });
        modelBuilder.Entity<ShareKey>(e =>
        {
            e.HasIndex(x => x.OwnerUserId);
            e.HasIndex(x => x.GranteeUserId);
        });
        modelBuilder.Entity<RedFolderPreparedPdf>(e =>
        {
            e.HasIndex(x => x.OwnerUserId);
            e.Property(x => x.SourceStamp).HasMaxLength(64);
        });
        modelBuilder.Entity<AiAnalysis>(e =>
        {
            e.HasIndex(x => new { x.OwnerUserId, x.InstrumentId });
            e.HasIndex(x => x.InstrumentId);
            e.Property(x => x.Model).HasMaxLength(200);
            e.Property(x => x.Scenario).HasMaxLength(32);
        });

        ConfigureReferences(modelBuilder);
    }

    /// <summary>
    /// Klucze obce między tabelami. Dane waloru, konta bankowego, nieruchomości i licznika znikają razem z rodzicem;
    /// operacje blokują usunięcie waloru, rachunku i konta (usuwa się je świadomie, operacje najpierw) - jako NO ACTION, nie RESTRICT, bo RESTRICT
    /// w SQLite działa od razu także przy odroczonych kluczach (odtwarzanie kopii, usuwanie danych właściciela); odwołania pomocnicze są zerowane.
    /// Bez kluczy: właściciel (<c>OwnerUserId</c> - użytkowników się nie usuwa), instytucja (<c>InstitutionId</c> - listę ze starszych wersji
    /// przenosi do tabeli <c>InstitutionService</c> dopiero przy kluczach właściciela), paczka operacji bankowej i odwołania z JSON w ustawieniach.
    /// </summary>
    private static void ConfigureReferences(ModelBuilder b)
    {
        b.Entity<PricePoint>().HasOne<Instrument>().WithMany().HasForeignKey(x => x.InstrumentId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<InstrumentLogo>().HasOne<Instrument>().WithMany().HasForeignKey(x => x.InstrumentId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<InstrumentOverride>().HasOne<Instrument>().WithMany().HasForeignKey(x => x.InstrumentId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<InstrumentOverride>().HasOne<Instrument>().WithMany().HasForeignKey(x => x.QuoteInstrumentId).OnDelete(DeleteBehavior.SetNull);
        b.Entity<InstrumentAlias>().HasOne<Instrument>().WithMany().HasForeignKey(x => x.TargetInstrumentId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<WatchlistItem>().HasOne<Instrument>().WithMany().HasForeignKey(x => x.InstrumentId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<InstrumentFundamentals>().HasOne<Instrument>().WithMany().HasForeignKey(x => x.InstrumentId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<TargetPriceAssumption>().HasOne<Instrument>().WithMany().HasForeignKey(x => x.InstrumentId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<AiAnalysis>().HasOne<Instrument>().WithMany().HasForeignKey(x => x.InstrumentId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<TreasuryBondSeries>().HasOne<Instrument>().WithMany().HasForeignKey(x => x.InstrumentId).OnDelete(DeleteBehavior.SetNull);
        b.Entity<Instrument>().HasOne<Instrument>().WithMany().HasForeignKey(x => x.UnderlyingInstrumentId).OnDelete(DeleteBehavior.SetNull);

        b.Entity<Transaction>(e =>
        {
            e.HasOne<Instrument>().WithMany().HasForeignKey(x => x.InstrumentId).OnDelete(DeleteBehavior.NoAction);
            e.HasOne<Instrument>().WithMany().HasForeignKey(x => x.RelatedInstrumentId).OnDelete(DeleteBehavior.NoAction);
            e.HasOne<BrokerAccount>().WithMany().HasForeignKey(x => x.BrokerAccountId).OnDelete(DeleteBehavior.NoAction);
            e.HasOne<BrokerAccount>().WithMany().HasForeignKey(x => x.CounterBrokerAccountId).OnDelete(DeleteBehavior.NoAction);
            e.HasOne<CashAccount>().WithMany().HasForeignKey(x => x.CashAccountId).OnDelete(DeleteBehavior.NoAction);
            e.HasOne<CashAccount>().WithMany().HasForeignKey(x => x.CounterCashAccountId).OnDelete(DeleteBehavior.NoAction);
            e.HasOne<SecuritiesAccount>().WithMany().HasForeignKey(x => x.SecuritiesAccountId).OnDelete(DeleteBehavior.NoAction);
            e.HasOne<SecuritiesAccount>().WithMany().HasForeignKey(x => x.CounterSecuritiesAccountId).OnDelete(DeleteBehavior.NoAction);
            e.HasOne<ImportBatch>().WithMany().HasForeignKey(x => x.ImportBatchId).OnDelete(DeleteBehavior.SetNull);
        });
        b.Entity<ImportBatch>().HasOne<BrokerAccount>().WithMany().HasForeignKey(x => x.BrokerAccountId).OnDelete(DeleteBehavior.NoAction);
        b.Entity<SecuritiesAccount>().HasOne<CashAccount>().WithMany().HasForeignKey(x => x.DefaultCashAccountId).OnDelete(DeleteBehavior.SetNull);

        b.Entity<BankTransaction>(e =>
        {
            e.HasOne<BankAccount>().WithMany().HasForeignKey(x => x.BankAccountId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<BankTransaction>().WithMany().HasForeignKey(x => x.RefundOfId).OnDelete(DeleteBehavior.SetNull);
            // ImportBatchId bez klucza: operacje z importów sprzed zapisywania historii mają paczkę bez wiersza (BankService.GetImportsAsync).
        });

        b.Entity<EstateEntry>().HasOne<Estate>().WithMany().HasForeignKey(x => x.EstateId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<EstateInspection>().HasOne<Estate>().WithMany().HasForeignKey(x => x.EstateId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<EstateInsurance>().HasOne<Estate>().WithMany().HasForeignKey(x => x.EstateId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<UtilityReading>().HasOne<UtilityMeter>().WithMany().HasForeignKey(x => x.MeterId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<UtilityMeter>().HasOne<Estate>().WithMany().HasForeignKey(x => x.EstateId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<UtilityMeter>().HasOne<UtilityMeter>().WithMany().HasForeignKey(x => x.BalanceMeterId).OnDelete(DeleteBehavior.SetNull);

        b.Entity<RedFolderEntry>().HasOne<BankAccount>().WithMany().HasForeignKey(x => x.BankAccountId).OnDelete(DeleteBehavior.SetNull);
        // Powiązanie z nieruchomością mają tylko wpisy prowadzone przez program (RefreshEstateEntriesAsync) - znikają razem z nieruchomością.
        b.Entity<RedFolderEntry>().HasOne<Estate>().WithMany().HasForeignKey(x => x.EstateId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<RedFolderAlertEvent>().HasOne<RedFolderRecipient>().WithMany().HasForeignKey(x => x.RecipientId).OnDelete(DeleteBehavior.SetNull);
    }
}
