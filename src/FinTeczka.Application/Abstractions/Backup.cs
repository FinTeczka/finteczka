using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Bonds;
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

namespace FinTeczka.Application.Abstractions;

/// <summary>
/// Komplet danych instalacji do kopii zapasowej - wszystkie tabele bazy (rachunki gotówkowe i papierów razem z kontem maklerskim).
/// </summary>
public sealed class BackupSnapshot
{
    public List<User> Users { get; set; } = [];
    public List<PortfolioShare> Shares { get; set; } = [];
    public List<WatchlistItem> Watchlist { get; set; } = [];
    public List<BrokerAccount> BrokerAccounts { get; set; } = [];
    public List<Transaction> Transactions { get; set; } = [];
    public List<ImportBatch> ImportBatches { get; set; } = [];
    public List<Instrument> Instruments { get; set; } = [];
    public List<InstrumentOverride> InstrumentOverrides { get; set; } = [];
    public List<PricePoint> Prices { get; set; } = [];
    public List<InstrumentLogo> Logos { get; set; } = [];
    public List<FxRate> FxRates { get; set; } = [];
    public List<InflationRate> Inflation { get; set; } = [];
    public List<TreasuryBondSeries> BondSeries { get; set; } = [];
    public List<RedFolderEntry> RedFolder { get; set; } = [];
    public List<RedFolderAlert> RedFolderAlerts { get; set; } = [];
    public List<RedFolderRecipient> RedFolderRecipients { get; set; } = [];
    public List<RedFolderAlertEvent> RedFolderAlertEvents { get; set; } = [];
    public List<TaxLoss> TaxLosses { get; set; } = [];
    public List<TaxTreatyRate> TaxTreatyRates { get; set; } = [];
    public List<InstrumentFundamentals> Fundamentals { get; set; } = [];
    public List<TargetPriceAssumption> TargetPriceAssumptions { get; set; } = [];
    public List<Domain.Accounts.Institution> Institutions { get; set; } = [];
    public List<BankAccount> BankAccounts { get; set; } = [];
    public List<BankTransaction> BankTransactions { get; set; } = [];
    public List<BankImportBatch> BankImportBatches { get; set; } = [];
    public List<BankRule> BankRules { get; set; } = [];
    public List<BankCategory> BankCategories { get; set; } = [];
    public List<BankCategoryRule> BankCategoryRules { get; set; } = [];
    public List<UtilityMeter> UtilityMeters { get; set; } = [];
    public List<UtilityReading> UtilityReadings { get; set; } = [];
    public List<Domain.Estates.Estate> Estates { get; set; } = [];
    public List<Domain.Estates.EstateInspection> EstateInspections { get; set; } = [];
    public List<Domain.Estates.EstateInsurance> EstateInsurances { get; set; } = [];
    public List<Domain.Estates.EstateEntry> EstateEntries { get; set; } = [];
    public List<AppSetting> Settings { get; set; } = [];
    public List<UserSetting> UserSettings { get; set; } = [];
    public List<Domain.Users.UserPasskey> UserPasskeys { get; set; } = [];
    public List<Domain.Ai.AiAnalysis> AiAnalyses { get; set; } = [];

    /// <summary>
    /// Zawinięcia kluczy danych użytkowników i klucze obszarów - bez nich zaszyfrowane wiersze kopii byłyby nie do otwarcia. Do otwarcia potrzebne
    /// jest i tak hasło użytkownika (z sekretem serwera z części sekretów) albo jego kod odzyskiwania. Sesje kluczy nie trafiają do kopii.
    /// </summary>
    public List<UserKeySet> UserKeySets { get; set; } = [];
    public List<UserAreaKey> UserAreaKeys { get; set; } = [];
    public List<ShareKey> ShareKeys { get; set; } = [];

    /// <summary>PDF teczek przygotowane zawczasu (zaszyfrowane) - po przywróceniu teczka działa, zanim właściciel znów się zaloguje.</summary>
    public List<RedFolderPreparedPdf> RedFolderPreparedPdfs { get; set; } = [];
    public List<RedFolderTestPdf> RedFolderTestPdfs { get; set; } = [];
    public List<InstrumentAlias> InstrumentAliases { get; set; } = [];

    /// <summary>
    /// Sekrety odszyfrowane kluczami Data Protection tej instalacji (hasło SMTP, odpowiedzi bliskich). Cała kopia jest zaszyfrowana hasłem,
    /// a przy przywracaniu sekrety są szyfrowane kluczami instalacji docelowej - kopia nie zależy od katalogu keys.
    /// </summary>
    public List<BackupSecret> Secrets { get; set; } = [];
}

public sealed class BackupSecret
{
    public string Kind { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
}

/// <summary>Opis kopii - pokazywany przed przywróceniem.</summary>
public sealed class BackupManifest
{
    public int FormatVersion { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public string AppVersion { get; set; } = string.Empty;

    /// <summary>Ostatnia migracja bazy, z której zrobiono kopię - nowszej niż znana aplikacji nie da się bezpiecznie przywrócić.</summary>
    public string SchemaVersion { get; set; } = string.Empty;

    public string CreatedBy { get; set; } = string.Empty;
    public List<string> UserNames { get; set; } = [];
    public List<BackupCount> Counts { get; set; } = [];
}

public sealed class BackupCount
{
    public string Name { get; set; } = string.Empty;
    public int Count { get; set; }
}

/// <summary>Odczyt i podmiana całej bazy.</summary>
public interface IBackupStore
{
    Task<BackupSnapshot> ReadAllAsync(CancellationToken ct = default);

    /// <summary>Usuwa wszystkie dane i zapisuje kopię - w jednej transakcji (błąd w połowie nie zostawia bazy w pół drogi).</summary>
    Task ReplaceAllAsync(BackupSnapshot snapshot, CancellationToken ct = default);

    Task<string> GetSchemaVersionAsync(CancellationToken ct = default);

    /// <summary>Czy aplikacja zna tę wersję schematu (kopia nie pochodzi z nowszej wersji aplikacji).</summary>
    bool IsKnownSchemaVersion(string schemaVersion);
}

/// <summary>Plik kopii: dane w plikach XML spakowane do ZIP i zaszyfrowane kluczem wyprowadzonym z hasła.</summary>
public interface IBackupFile
{
    int FormatVersion { get; }

    /// <summary>Zapisuje kopię; uzupełnia liczności w <paramref name="manifest"/>.</summary>
    Task WriteAsync(BackupSnapshot snapshot, BackupManifest manifest, string password, Stream output, CancellationToken ct = default);

    Task<BackupManifest> ReadManifestAsync(Stream input, string password, CancellationToken ct = default);

    Task<(BackupManifest Manifest, BackupSnapshot Snapshot)> ReadAsync(Stream input, string password, CancellationToken ct = default);
}

/// <summary>Katalog na serwerze z kopiami zabezpieczającymi, robionymi automatycznie przed przywróceniem kopii.</summary>
public interface IBackupArchive
{
    /// <summary>Nowy plik; gdy nazwa jest zajęta (dwa przywrócenia w tej samej sekundzie), z kolejnym numerem - <paramref name="savedAs"/>.</summary>
    Stream Create(string fileName, out string savedAs);
    IReadOnlyList<BackupArchiveFile> List();
    string? GetPath(string fileName);
    void Prune(int keep);
}

public sealed record BackupArchiveFile(string FileName, long Size, DateTime CreatedAtUtc);
