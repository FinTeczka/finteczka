using FinTeczka.Infrastructure.Persistence.EfCore;
using FinTeczka.Infrastructure.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace FinTeczka.Infrastructure.Tests.Persistence;

/// <summary>Kontrakt repozytoriów dla EF Core + SQLite (plik w katalogu tymczasowym, migracje jak w aplikacji).</summary>
public sealed class EfCoreRepositoryContractTests : RepositoryContractTests
{
    private readonly TempDirectory _dir = new("finteczka-ef");

    protected override async Task<RepositorySet> OpenAsync()
    {
        // Podkatalog jeszcze nie istnieje - inicjalizator ma go utworzyć. Bez puli połączeń, by plik dało się usunąć.
        var path = Path.Combine(_dir.Path, "data", "finteczka.db");
        var options = new DbContextOptionsBuilder<FinTeczkaDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options;
        var factory = new TestDbContextFactory(options);
        await new EfDataStoreInitializer(factory).InitializeAsync();

        return new RepositorySet(
            new EfUserRepository(factory),
            new EfShareRepository(factory),
            new EfBrokerAccountRepository(factory),
            new EfTransactionRepository(factory),
            new EfImportBatchRepository(factory),
            new EfInstrumentRepository(factory),
            new EfPriceHistoryRepository(factory),
            new EfFxRateRepository(factory),
            new EfInflationRepository(factory),
            new EfBondSeriesRepository(factory),
            new EfLogoRepository(factory),
            new EfRedFolderRepository(factory),
            new EfTaxLossRepository(factory),
            new EfSettingsRepository(factory),
            new EfWatchlistRepository(factory),
            new EfTaxTreatyRateRepository(factory),
            new EfValuationRepository(factory),
            new EfBankRepository(factory),
            new EfInstrumentOverrideRepository(factory),
            new EfUtilityRepository(factory),
            new EfRedFolderAlertRepository(factory),
            new EfInstitutionRepository(factory));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _dir.Dispose();
        }

        base.Dispose(disposing);
    }

    [Fact]
    public async Task Initializer_creates_database_directory_and_is_idempotent()
    {
        var path = Path.Combine(_dir.Path, "data", "finteczka.db");
        Assert.True(File.Exists(path));
        await OpenAsync(); // ponowna migracja na istniejącej bazie nie zmienia danych ani nie rzuca wyjątku
        Assert.True(File.Exists(path));
    }

    private sealed class TestDbContextFactory(DbContextOptions<FinTeczkaDbContext> options) : IDbContextFactory<FinTeczkaDbContext>
    {
        public FinTeczkaDbContext CreateDbContext() => new(options);
    }
}
