using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Serialization;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Settings;
using FinTeczka.Infrastructure.Persistence.EfCore;
using Microsoft.EntityFrameworkCore;

namespace FinTeczka.Infrastructure.Backup;

/// <summary>Jedna tabela w kopii: plik XML w archiwum, odczyt z bazy, usunięcie i zapis przy przywracaniu.</summary>
internal interface IBackupCollection
{
    string Name { get; }
    Type EntityType { get; }
    int Count(BackupSnapshot snapshot);
    void Serialize(BackupSnapshot snapshot, Stream output);
    void Deserialize(BackupSnapshot snapshot, Stream input);
    Task LoadAsync(FinTeczkaDbContext db, BackupSnapshot snapshot, CancellationToken ct);
    Task DeleteAllAsync(FinTeczkaDbContext db, CancellationToken ct);
    Task InsertAsync(FinTeczkaDbContext db, BackupSnapshot snapshot, CancellationToken ct);
}

/// <summary>
/// Tabela w kopii: <paramref name="stored"/> - które wiersze trafiają do kopii (domyślnie wszystkie), <paramref name="scrub"/> - zmiana wiersza przed
/// zapisem (np. bez notowania z usługi danych), przygotowana na bazie tej samej transakcji. Odtwarzanie wstawia to, co jest w pliku.
/// </summary>
internal sealed class BackupCollection<T>(string name, Func<BackupSnapshot, List<T>> get, Action<BackupSnapshot, List<T>> set,
    Func<IQueryable<T>, IQueryable<T>>? stored = null, Func<FinTeczkaDbContext, CancellationToken, Task<Action<T>>>? scrub = null) : IBackupCollection
    where T : class
{
    private const int InsertBatch = 2_000;

    // Serializator z własnym korzeniem tworzy przy każdym wywołaniu konstruktora nowy zestaw typów - jeden na typ.
    private static readonly XmlSerializer Serializer = new(typeof(List<T>), new XmlRootAttribute("Items"));

    public string Name => name;
    public Type EntityType => typeof(T);
    public int Count(BackupSnapshot snapshot) => get(snapshot).Count;
    public void Serialize(BackupSnapshot snapshot, Stream output)
    {
        using var writer = BackupCollections.SafeWriter(output);
        Serializer.Serialize(writer, get(snapshot));
    }
    public void Deserialize(BackupSnapshot snapshot, Stream input)
    {
        using var reader = BackupCollections.SafeReader(input);
        set(snapshot, (List<T>?)Serializer.Deserialize(reader) ?? []);
    }

    public async Task LoadAsync(FinTeczkaDbContext db, BackupSnapshot snapshot, CancellationToken ct)
    {
        var query = db.Set<T>().AsNoTracking();
        var rows = await (stored is null ? query : stored(query)).ToListAsync(ct);
        if (scrub is not null)
        {
            rows.ForEach(await scrub(db, ct));
        }

        set(snapshot, rows);
    }

    public Task DeleteAllAsync(FinTeczkaDbContext db, CancellationToken ct) => db.Set<T>().ExecuteDeleteAsync(ct);

    public async Task InsertAsync(FinTeczkaDbContext db, BackupSnapshot snapshot, CancellationToken ct)
    {
        foreach (var batch in get(snapshot).Chunk(InsertBatch))
        {
            db.Set<T>().AddRange(batch);
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
        }
    }
}

internal static class BackupCollections
{
    /// <summary>Rachunki kont maklerskich są zapisywane razem z kontem (jak w modelu EF: konto z rachunkami) - nie mają osobnego pliku.</summary>
    public static readonly Type[] NestedEntityTypes = [typeof(CashAccount), typeof(SecuritiesAccount)];

    /// <summary>Tabele poza kopią: sesje kluczy działają tylko z ciasteczkiem logowania, a przywrócenie i tak wylogowuje wszystkich.</summary>
    public static readonly Type[] TransientEntityTypes = [typeof(Domain.Users.UserKeySession)];

    /// <summary>Wszystkie tabele bazy. Nowa encja w FinTeczkaDbContext musi trafić także tutaj - pilnuje tego test.</summary>
    public static readonly IReadOnlyList<IBackupCollection> All =
    [
        Of("users", s => s.Users, (s, v) => s.Users = v),
        Of("shares", s => s.Shares, (s, v) => s.Shares = v),
        Of("watchlist", s => s.Watchlist, (s, v) => s.Watchlist = v),
        Of("broker-accounts", s => s.BrokerAccounts, (s, v) => s.BrokerAccounts = v),
        Of("institutions", s => s.Institutions, (s, v) => s.Institutions = v),
        Of("transactions", s => s.Transactions, (s, v) => s.Transactions = v),
        Of("import-batches", s => s.ImportBatches, (s, v) => s.ImportBatches = v),
        // Kopia bez danych pobranych dawniej z wycofanej usługi danych (pochodzenie Hub): po odtworzeniu walory mają stan jak po „Usuń dane
        // z usługi” - bez notowania z usługi, a walor z jej kursami bez znacznika pobranej historii (pobiera się od nowa z wbudowanych źródeł).
        Of("instruments", s => s.Instruments, (s, v) => s.Instruments = v, scrubFrom: async (db, ct) =>
        {
            var withHubPrices = (await EfHubDataStore.InstrumentsWithHubPrices(db).ToListAsync(ct)).ToHashSet();
            return i =>
            {
                if (i.QuoteOrigin == DataOrigin.Hub)
                {
                    i.ClearQuote();
                }

                if (withHubPrices.Contains(i.Id))
                {
                    (i.HistoryLoadedFrom, i.HistoryLoadedUntil) = (null, null);
                }
            };
        }),
        Of("instrument-overrides", s => s.InstrumentOverrides, (s, v) => s.InstrumentOverrides = v),
        Of("prices", s => s.Prices, (s, v) => s.Prices = v, q => q.Where(p => p.Origin != DataOrigin.Hub)),
        Of("logos", s => s.Logos, (s, v) => s.Logos = v, q => q.Where(l => l.Origin != DataOrigin.Hub)),
        Of("fx-rates", s => s.FxRates, (s, v) => s.FxRates = v),
        Of("inflation", s => s.Inflation, (s, v) => s.Inflation = v),
        Of("bond-series", s => s.BondSeries, (s, v) => s.BondSeries = v),
        Of("red-folder", s => s.RedFolder, (s, v) => s.RedFolder = v),
        Of("red-folder-alerts", s => s.RedFolderAlerts, (s, v) => s.RedFolderAlerts = v),
        Of("red-folder-recipients", s => s.RedFolderRecipients, (s, v) => s.RedFolderRecipients = v),
        Of("red-folder-alert-events", s => s.RedFolderAlertEvents, (s, v) => s.RedFolderAlertEvents = v),
        Of("tax-losses", s => s.TaxLosses, (s, v) => s.TaxLosses = v),
        Of("tax-treaty-rates", s => s.TaxTreatyRates, (s, v) => s.TaxTreatyRates = v),
        Of("fundamentals", s => s.Fundamentals, (s, v) => s.Fundamentals = v, q => q.Where(f => f.Origin != DataOrigin.Hub)),
        Of("target-price-assumptions", s => s.TargetPriceAssumptions, (s, v) => s.TargetPriceAssumptions = v),
        Of("bank-accounts", s => s.BankAccounts, (s, v) => s.BankAccounts = v),
        Of("bank-transactions", s => s.BankTransactions, (s, v) => s.BankTransactions = v),
        Of("bank-import-batches", s => s.BankImportBatches, (s, v) => s.BankImportBatches = v),
        Of("bank-rules", s => s.BankRules, (s, v) => s.BankRules = v),
        Of("bank-categories", s => s.BankCategories, (s, v) => s.BankCategories = v),
        Of("bank-category-rules", s => s.BankCategoryRules, (s, v) => s.BankCategoryRules = v),
        Of("utility-meters", s => s.UtilityMeters, (s, v) => s.UtilityMeters = v),
        Of("utility-readings", s => s.UtilityReadings, (s, v) => s.UtilityReadings = v),
        Of("estates", s => s.Estates, (s, v) => s.Estates = v),
        Of("estate-inspections", s => s.EstateInspections, (s, v) => s.EstateInspections = v),
        Of("estate-insurances", s => s.EstateInsurances, (s, v) => s.EstateInsurances = v),
        Of("estate-entries", s => s.EstateEntries, (s, v) => s.EstateEntries = v),
        Of("settings", s => s.Settings, (s, v) => s.Settings = v, scrub: s =>
        {
            if (s.Key is SettingKeys.CorporateCalendar or SettingKeys.FundProfiles)
            {
                s.Value = WithoutHubEntries(s.Value);
            }
            else if (s.Key is SettingKeys.EulerpoolInsights or SettingKeys.EulerpoolMarketPulse)
            {
                s.Value = string.Empty;
            }
        }),
        Of("user-settings", s => s.UserSettings, (s, v) => s.UserSettings = v),
        Of("user-passkeys", s => s.UserPasskeys, (s, v) => s.UserPasskeys = v),
        Of("ai-analyses", s => s.AiAnalyses, (s, v) => s.AiAnalyses = v),
        Of("user-key-sets", s => s.UserKeySets, (s, v) => s.UserKeySets = v),
        Of("user-area-keys", s => s.UserAreaKeys, (s, v) => s.UserAreaKeys = v),
        Of("share-keys", s => s.ShareKeys, (s, v) => s.ShareKeys = v),
        Of("red-folder-prepared-pdfs", s => s.RedFolderPreparedPdfs, (s, v) => s.RedFolderPreparedPdfs = v),
        Of("red-folder-test-pdfs", s => s.RedFolderTestPdfs, (s, v) => s.RedFolderTestPdfs = v),
        Of("instrument-aliases", s => s.InstrumentAliases, (s, v) => s.InstrumentAliases = v),
        Of("secrets", s => s.Secrets, (s, v) => s.Secrets = v),
    ];

    /// <summary>
    /// Czytnik XML bez DTD i zewnętrznych odwołań - plik kopii przychodzi z zewnątrz. Przyjmuje odwołania do znaków spoza XML 1.0,
    /// które zapisuje <see cref="SafeWriter"/>.
    /// </summary>
    public static XmlReader SafeReader(Stream input) =>
        XmlReader.Create(input, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, CloseInput = false, CheckCharacters = false });

    /// <summary>
    /// Zapis tabeli zachowujący każdy tekst z bazy: znaki sterujące niedozwolone w XML 1.0 (np. bajt 0x02 z opisu w wyciągu CSV)
    /// jako odwołania znakowe zamiast wyjątku, który blokował całą kopię, a końce wierszy CR bez zamiany na LF.
    /// </summary>
    public static XmlWriter SafeWriter(Stream output) =>
        XmlWriter.Create(output, new XmlWriterSettings
        {
            CheckCharacters = false, NewLineHandling = NewLineHandling.Entitize, Encoding = new UTF8Encoding(false), CloseOutput = false,
        });

    /// <summary>
    /// Dane walorów w JSON ustawień (walor → wpis) bez wpisów z usługi danych (<c>"Origin": 1</c>) - wydarzenia spółek i składy funduszy pobiorą
    /// po odtworzeniu wbudowane źródła. JSON nieczytelny - bez zmian.
    /// </summary>
    internal static string WithoutHubEntries(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject entries)
            {
                return json;
            }

            var hub = entries.Where(e => e.Value is JsonObject entry && entry["Origin"] is JsonValue origin && origin.TryGetValue<int>(out var value)
                                         && value == (int)DataOrigin.Hub).Select(e => e.Key).ToList();
            if (hub.Count == 0)
            {
                return json;
            }

            hub.ForEach(key => entries.Remove(key));
            return entries.ToJsonString();
        }
        catch (JsonException)
        {
            return json;
        }
    }

    /// <summary>Tabele bazy - bez sekretów, które istnieją tylko w pliku kopii.</summary>
    public static IEnumerable<IBackupCollection> Stored => All.Where(c => c.EntityType != typeof(BackupSecret));

    private static BackupCollection<T> Of<T>(string name, Func<BackupSnapshot, List<T>> get, Action<BackupSnapshot, List<T>> set,
        Func<IQueryable<T>, IQueryable<T>>? stored = null, Action<T>? scrub = null,
        Func<FinTeczkaDbContext, CancellationToken, Task<Action<T>>>? scrubFrom = null) where T : class =>
        new(name, get, set, stored, scrubFrom ?? (scrub is null ? null : (_, _) => Task.FromResult(scrub)));
}
