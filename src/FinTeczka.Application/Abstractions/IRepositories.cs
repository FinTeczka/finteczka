using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Bonds;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.RedFolder;
using FinTeczka.Domain.Tax;
using FinTeczka.Domain.Transactions;
using FinTeczka.Domain.Users;
using FinTeczka.Domain.Valuation;

namespace FinTeczka.Application.Abstractions;

// Warstwa repozytoriów: jedyny punkt styku logiki z magazynem danych.
// Implementacja: EF Core/SQLite (Infrastructure/Persistence/EfCore); inna baza - nowa implementacja tych interfejsów albo inny dostawca EF Core.
// Każda metoda zapisująca jest atomowa (jedna operacja = jeden zapis), dzięki czemu nie potrzeba Unit of Work.

public interface IUserRepository
{
    Task<User?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<User?> GetByUserNameAsync(string userName, CancellationToken ct = default);
    Task<IReadOnlyList<User>> GetAllAsync(CancellationToken ct = default);
    Task<int> CountAsync(CancellationToken ct = default);
    Task AddAsync(User user, CancellationToken ct = default);
    Task UpdateAsync(User user, CancellationToken ct = default);
    /// <summary>Zmienia wybrane pola bieżącego rekordu (bez nadpisywania pozostałych kopią odczytaną wcześniej).</summary>
    Task PatchAsync(Guid id, Action<User> change, CancellationToken ct = default);
}

public interface IWatchlistRepository
{
    Task<IReadOnlyList<WatchlistItem>> GetByUserAsync(Guid userId, CancellationToken ct = default);
    /// <summary>Instrumenty obserwowane przez kogokolwiek - do odświeżania notowań.</summary>
    Task<IReadOnlySet<Guid>> GetWatchedInstrumentIdsAsync(CancellationToken ct = default);
    Task AddAsync(WatchlistItem item, CancellationToken ct = default);
    Task DeleteAsync(Guid userId, Guid instrumentId, CancellationToken ct = default);
    Task DeleteByInstrumentAsync(Guid instrumentId, CancellationToken ct = default);
    /// <summary>Przenosi obserwowanie waloru na inny (scalenie duplikatów); kto obserwuje oba - zostaje jeden wpis.</summary>
    Task ReassignInstrumentAsync(Guid fromInstrumentId, Guid toInstrumentId, CancellationToken ct = default);
}

public interface IShareRepository
{
    Task<IReadOnlyList<PortfolioShare>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default);
    Task<IReadOnlyList<PortfolioShare>> GetByGranteeAsync(Guid granteeUserId, CancellationToken ct = default);
    Task AddAsync(PortfolioShare share, CancellationToken ct = default);
    Task DeleteAsync(Guid id, CancellationToken ct = default);
}

public interface IBrokerAccountRepository
{
    /// <summary>Zwraca konto wraz z rachunkami pieniężnymi i papierów.</summary>
    Task<BrokerAccount?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<BrokerAccount>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default);
    Task<IReadOnlyList<BrokerAccount>> GetByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default);
    Task<IReadOnlyList<BrokerAccount>> GetAllAsync(CancellationToken ct = default);
    Task AddAsync(BrokerAccount account, CancellationToken ct = default);
    /// <summary>Zapisuje konto oraz synchronizuje listy rachunków (dodane/usunięte/zmienione).</summary>
    Task UpdateAsync(BrokerAccount account, CancellationToken ct = default);
    Task DeleteAsync(Guid id, CancellationToken ct = default);
}

public interface ITransactionRepository
{
    Task<Transaction?> GetByIdAsync(Guid id, CancellationToken ct = default);
    /// <summary>Transakcje kont (także te, w których konto jest stroną przeciwną przelewu).</summary>
    Task<IReadOnlyList<Transaction>> GetByBrokerAccountsAsync(IReadOnlyCollection<Guid> brokerAccountIds, CancellationToken ct = default);
    /// <summary>Najnowsze transakcje kont (od najnowszej daty) - np. lista ostatnich operacji na Pulpicie bez wczytywania całej historii.</summary>
    Task<IReadOnlyList<Transaction>> GetRecentByBrokerAccountsAsync(IReadOnlyCollection<Guid> brokerAccountIds, int limit, CancellationToken ct = default);
    Task<IReadOnlySet<string>> GetExternalIdsAsync(Guid brokerAccountId, CancellationToken ct = default);
    Task<IReadOnlyList<Guid>> GetInstrumentIdsInUseAsync(CancellationToken ct = default);
    /// <summary>Walory w operacjach właściciela (także powiązane) - z jawnych kolumn, bez jego kluczy.</summary>
    Task<IReadOnlyList<Guid>> GetInstrumentIdsInUseAsync(Guid ownerUserId, CancellationToken ct = default);
    /// <summary>Czy walor występuje w czyjejś operacji - jako walor albo walor powiązany (klucz obcy blokuje wtedy usunięcie waloru).</summary>
    Task<bool> AnyForInstrumentAsync(Guid instrumentId, CancellationToken ct = default);
    /// <summary>Operacje waloru u wszystkich użytkowników (np. ceny transakcji jako punkt odniesienia dla pliku z historią notowań).</summary>
    Task<IReadOnlyList<Transaction>> GetByInstrumentAsync(Guid instrumentId, CancellationToken ct = default);
    Task AddAsync(Transaction transaction, CancellationToken ct = default);
    Task AddRangeAsync(IReadOnlyCollection<Transaction> transactions, CancellationToken ct = default);
    Task UpdateAsync(Transaction transaction, CancellationToken ct = default);
    Task DeleteAsync(Guid id, CancellationToken ct = default);
    /// <summary>Usunięcie, zmiana i dodanie operacji jednym zapisem - wszystko albo nic (zatwierdzenie i wycofanie importu).</summary>
    Task ApplyChangesAsync(IReadOnlyCollection<Guid> delete, IReadOnlyCollection<Transaction> update, IReadOnlyCollection<Transaction> add,
        CancellationToken ct = default);
    Task<int> DeleteByImportBatchAsync(Guid importBatchId, CancellationToken ct = default);
    Task<int> DeleteByBrokerAccountAsync(Guid brokerAccountId, CancellationToken ct = default);
    /// <summary>
    /// Scalenie duplikatów w katalogu: operacje wszystkich użytkowników (walor i walor powiązany) oraz operacje zapamiętane do wycofania
    /// importu przechodzą z jednego waloru na drugi. Zwraca liczbę przeniesionych operacji.
    /// </summary>
    Task<int> ReassignInstrumentAsync(Guid fromInstrumentId, Guid toInstrumentId, CancellationToken ct = default);
    /// <summary>Walory scalone przez administratora: usunięty → docelowy (do przenoszenia operacji przywracanych przy wycofaniu importu).</summary>
    Task<IReadOnlyDictionary<Guid, Guid>> GetInstrumentAliasesAsync(CancellationToken ct = default);
}

/// <summary>Instytucje użytkownika (B6) - wspólny rodzic kont bankowych, rachunków inwestycyjnych i kredytów.</summary>
public interface IInstitutionRepository
{
    Task<IReadOnlyList<Institution>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default);
    Task UpsertAsync(Institution institution, CancellationToken ct = default);
    Task DeleteAsync(Guid ownerUserId, Guid id, CancellationToken ct = default);
}

public interface IImportBatchRepository
{
    Task<IReadOnlyList<ImportBatch>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default);
    Task<ImportBatch?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task AddAsync(ImportBatch batch, CancellationToken ct = default);
    Task DeleteAsync(Guid id, CancellationToken ct = default);

    /// <summary>
    /// Po usunięciu rachunku z operacjami: jego paczka z operacjami innych rachunków (plik z kilkoma kontami) przechodzi na rachunek pierwszej
    /// z nich, paczka bez operacji znika - jej wycofanie nie miałoby już czego usunąć ani przywrócić.
    /// </summary>
    Task DetachBrokerAccountAsync(Guid brokerAccountId, CancellationToken ct = default);
}

/// <remarks>
/// Wyszukiwanie po symbolu, ISIN-ie i tekście bez użytkownika - tylko baza główna; z <c>visibleTo</c> - także prywatne walory tego
/// użytkownika (baza główna ma pierwszeństwo). Cudze walory prywatne nie są znajdowane nigdy.
/// </remarks>
public interface IInstrumentRepository
{
    Task<Instrument?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task<Instrument?> GetByQuoteSymbolAsync(string quoteSymbol, CancellationToken ct = default);
    Task<Instrument?> GetByQuoteSymbolAsync(string quoteSymbol, Guid visibleTo, CancellationToken ct = default);
    Task<Instrument?> GetBySymbolAsync(string symbol, string? exchange, CancellationToken ct = default);
    Task<Instrument?> GetBySymbolAsync(string symbol, string? exchange, Guid visibleTo, CancellationToken ct = default);
    /// <summary>Najstarszy instrument o symbolu i jednym z typów (np. CFD „GOLD” obok akcji Barrick „GOLD”).</summary>
    Task<Instrument?> GetBySymbolOfTypeAsync(string symbol, IReadOnlyCollection<InstrumentType> types, CancellationToken ct = default);
    Task<Instrument?> GetBySymbolOfTypeAsync(string symbol, IReadOnlyCollection<InstrumentType> types, Guid visibleTo, CancellationToken ct = default);
    Task<Instrument?> GetByIsinAsync(string isin, CancellationToken ct = default);
    Task<Instrument?> GetByIsinAsync(string isin, Guid visibleTo, CancellationToken ct = default);
    /// <summary>Wszystkie notowania z tym ISIN-em widoczne dla użytkownika (fundusz bywa na kilku giełdach w różnych walutach), od najstarszego.</summary>
    Task<IReadOnlyList<Instrument>> GetAllByIsinAsync(string isin, Guid visibleTo, CancellationToken ct = default);
    Task<IReadOnlyList<Instrument>> GetAllAsync(CancellationToken ct = default);
    Task<IReadOnlyList<Instrument>> GetByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default);
    Task<IReadOnlyList<Instrument>> GetWatchedAsync(CancellationToken ct = default);
    Task<IReadOnlyList<Instrument>> SearchAsync(string text, int maxResults, CancellationToken ct = default);
    Task<IReadOnlyList<Instrument>> SearchAsync(string text, int maxResults, Guid visibleTo, CancellationToken ct = default);
    Task AddAsync(Instrument instrument, CancellationToken ct = default);
    Task UpdateAsync(Instrument instrument, CancellationToken ct = default);
    Task UpdateRangeAsync(IReadOnlyCollection<Instrument> instruments, CancellationToken ct = default);

    /// <summary>
    /// Zmienia wybrane pola na aktualnym stanie rekordów (odczyt i zapis w jednej operacji). Dla zadań w tle, które między
    /// odczytem a zapisem czekają na sieć - zapis całego, nieaktualnego obiektu nadpisałby zmiany wprowadzone w międzyczasie.
    /// </summary>
    Task PatchAsync(IReadOnlyDictionary<Guid, Action<Instrument>> changes, CancellationToken ct = default);
    Task DeleteAsync(Guid id, CancellationToken ct = default);
}

/// <summary>Własne wersje walorów z bazy głównej (prywatne - każdy użytkownik ma swoje).</summary>
public interface IInstrumentOverrideRepository
{
    Task<IReadOnlyList<InstrumentOverride>> GetForUserAsync(Guid userId, CancellationToken ct = default);
    Task<InstrumentOverride?> GetAsync(Guid userId, Guid instrumentId, CancellationToken ct = default);
    /// <summary>Dodaje albo zastępuje wersję (klucz: użytkownik i walor).</summary>
    Task UpsertAsync(InstrumentOverride item, CancellationToken ct = default);
    Task DeleteAsync(Guid userId, Guid instrumentId, CancellationToken ct = default);
    /// <summary>Walory będące źródłem notowań w czyichś wersjach - do odświeżania notowań.</summary>
    Task<IReadOnlyList<Guid>> GetQuoteInstrumentIdsAsync(CancellationToken ct = default);
    /// <summary>Usunięcie waloru: wersje użytkowników tego waloru i wskazania na niego jako źródło notowań.</summary>
    Task DeleteForInstrumentAsync(Guid instrumentId, CancellationToken ct = default);
    /// <summary>Scalenie walorów: wersje przechodzą na walor docelowy (u kogo już tam są - zostają tamte), wskazania źródła też.</summary>
    Task ReassignInstrumentAsync(Guid fromInstrumentId, Guid toInstrumentId, CancellationToken ct = default);
}

public interface IPriceHistoryRepository
{
    Task<IReadOnlyList<PricePoint>> GetAsync(Guid instrumentId, DateOnly? from = null, DateOnly? to = null, CancellationToken ct = default);
    Task<IReadOnlyDictionary<Guid, IReadOnlyList<PricePoint>>> GetForInstrumentsAsync(IReadOnlyCollection<Guid> instrumentIds,
        DateOnly? from = null, CancellationToken ct = default);
    Task<DateOnly?> GetLastDateAsync(Guid instrumentId, CancellationToken ct = default);
    Task UpsertAsync(IReadOnlyCollection<PricePoint> points, CancellationToken ct = default);
    Task DeleteForInstrumentAsync(Guid instrumentId, CancellationToken ct = default);
}

public interface IFxRateRepository
{
    Task<IReadOnlyList<FxRate>> GetAsync(IReadOnlyCollection<string> currencies, DateOnly from, DateOnly to, CancellationToken ct = default);
    Task<IReadOnlyList<FxRate>> GetLatestAsync(CancellationToken ct = default);
    Task<(DateOnly First, DateOnly Last)?> GetRangeAsync(string currency, CancellationToken ct = default);
    Task UpsertAsync(IReadOnlyCollection<FxRate> rates, CancellationToken ct = default);
}

public interface IInflationRepository
{
    Task<IReadOnlyList<InflationRate>> GetAllAsync(CancellationToken ct = default);
    Task UpsertAsync(IReadOnlyCollection<InflationRate> rates, CancellationToken ct = default);
}

/// <summary>Stawki z umów o unikaniu podwójnego opodatkowania (wspólne dla wszystkich użytkowników).</summary>
public interface ITaxTreatyRateRepository
{
    Task<IReadOnlyList<TaxTreatyRate>> GetAllAsync(CancellationToken ct = default);
    /// <summary>Dodaje albo zastępuje stawkę kraju (klucz: kod kraju).</summary>
    Task UpsertAsync(TaxTreatyRate rate, CancellationToken ct = default);
    Task DeleteAsync(string countryCode, CancellationToken ct = default);
}

/// <summary>Konta bankowe i operacje z wyciągów (prywatne - tylko właściciel).</summary>
public interface IBankRepository
{
    Task<IReadOnlyList<BankAccount>> GetAccountsAsync(Guid ownerUserId, CancellationToken ct = default);
    Task<BankAccount?> GetAccountAsync(Guid id, CancellationToken ct = default);
    /// <summary>Dodaje albo zastępuje konto (klucz: Id).</summary>
    Task UpsertAccountAsync(BankAccount account, CancellationToken ct = default);
    /// <summary>Usuwa konto razem z jego operacjami.</summary>
    Task DeleteAccountAsync(Guid id, CancellationToken ct = default);
    Task<IReadOnlyList<BankTransaction>> GetTransactionsAsync(Guid ownerUserId, CancellationToken ct = default);
    Task<IReadOnlySet<string>> GetExternalIdsAsync(Guid bankAccountId, CancellationToken ct = default);
    Task AddTransactionsAsync(IReadOnlyCollection<BankTransaction> transactions, CancellationToken ct = default);
    /// <summary>Dodaje albo zastępuje operację (klucz: Id) - operacje wpisane ręcznie.</summary>
    Task UpsertTransactionAsync(BankTransaction transaction, CancellationToken ct = default);
    /// <summary>Zmiana rodzaju operacji (wydatek / wpływ / przelew własny) i znacznika ręcznego ustawienia.</summary>
    Task UpdateKindsAsync(IReadOnlyDictionary<Guid, (BankTransactionKind Kind, bool SetByUser)> changes, CancellationToken ct = default);
    /// <summary>Usuwa operację właściciela; false - nie ma takiej.</summary>
    Task<bool> DeleteTransactionAsync(Guid ownerUserId, Guid transactionId, CancellationToken ct = default);
    /// <summary>Kwota pokryta przez innych i notatka operacji.</summary>
    Task UpdateDetailsAsync(Guid transactionId, decimal? coveredAmount, string? note, CancellationToken ct = default);
    /// <summary>Powiązania zwrotów: zakup, którego dotyczy zwrot, i kwota zwrócona przy zakupie.</summary>
    Task UpdateRefundsAsync(IReadOnlyDictionary<Guid, (Guid? RefundOfId, decimal? RefundedAmount)> changes, CancellationToken ct = default);
    /// <summary>Cofnięcie importu: operacje z paczki i jej wpis w historii; zwraca liczbę usuniętych operacji.</summary>
    Task<int> DeleteBatchAsync(Guid ownerUserId, Guid batchId, CancellationToken ct = default);
    Task<IReadOnlyList<BankImportBatch>> GetBatchesAsync(Guid ownerUserId, CancellationToken ct = default);
    Task AddBatchAsync(BankImportBatch batch, CancellationToken ct = default);
    Task<IReadOnlyList<BankRule>> GetRulesAsync(Guid ownerUserId, CancellationToken ct = default);
    /// <summary>Dodaje albo zastępuje regułę (klucz: Id).</summary>
    Task UpsertRuleAsync(BankRule rule, CancellationToken ct = default);
    Task DeleteRuleAsync(Guid ownerUserId, Guid ruleId, CancellationToken ct = default);
    /// <summary>Kategoria operacji i znacznik ręcznego ustawienia.</summary>
    Task UpdateCategoriesAsync(IReadOnlyDictionary<Guid, (string? Key, bool SetByUser)> changes, CancellationToken ct = default);
    Task<IReadOnlyList<BankCategory>> GetCategoriesAsync(Guid ownerUserId, CancellationToken ct = default);
    /// <summary>Dodaje albo zastępuje własną kategorię (klucz: Id).</summary>
    Task UpsertCategoryAsync(BankCategory category, CancellationToken ct = default);
    Task DeleteCategoryAsync(Guid ownerUserId, Guid categoryId, CancellationToken ct = default);
    Task<IReadOnlyList<BankCategoryRule>> GetCategoryRulesAsync(Guid ownerUserId, CancellationToken ct = default);
    /// <summary>Dodaje albo zastępuje regułę kategorii (klucz: Id).</summary>
    Task UpsertCategoryRuleAsync(BankCategoryRule rule, CancellationToken ct = default);
    Task DeleteCategoryRuleAsync(Guid ownerUserId, Guid ruleId, CancellationToken ct = default);
}

/// <summary>Dane spółek od dostawcy (wspólne) i założenia użytkowników do ceny docelowej (prywatne).</summary>
public interface IValuationRepository
{
    Task<InstrumentFundamentals?> GetFundamentalsAsync(Guid instrumentId, CancellationToken ct = default);
    /// <summary>Dodaje albo zastępuje dane waloru (klucz: walor).</summary>
    Task UpsertFundamentalsAsync(InstrumentFundamentals fundamentals, CancellationToken ct = default);
    Task<TargetPriceAssumption?> GetAssumptionAsync(Guid userId, Guid instrumentId, CancellationToken ct = default);
    /// <summary>Dodaje albo zastępuje założenia (klucz: użytkownik i walor).</summary>
    Task UpsertAssumptionAsync(TargetPriceAssumption assumption, CancellationToken ct = default);
    Task DeleteAssumptionAsync(Guid userId, Guid instrumentId, CancellationToken ct = default);
    /// <summary>Usunięcie waloru z katalogu: jego dane i założenia wszystkich użytkowników.</summary>
    Task DeleteForInstrumentAsync(Guid instrumentId, CancellationToken ct = default);
    /// <summary>Scalenie walorów: założenia przechodzą na walor docelowy (u kogo już tam są - zostają tamte), dane duplikatu znikają.</summary>
    Task ReassignInstrumentAsync(Guid fromInstrumentId, Guid toInstrumentId, CancellationToken ct = default);
}

public interface IBondSeriesRepository
{
    Task<IReadOnlyList<TreasuryBondSeries>> GetAllAsync(CancellationToken ct = default);
    Task<TreasuryBondSeries?> GetBySeriesAsync(string series, CancellationToken ct = default);
    Task UpsertAsync(TreasuryBondSeries series, CancellationToken ct = default);
    Task DeleteAsync(Guid id, CancellationToken ct = default);
}

public interface ILogoRepository
{
    Task<InstrumentLogo?> GetAsync(Guid instrumentId, CancellationToken ct = default);
    /// <summary>Źródło zapisanego logo waloru (bez obrazka); null - walor nie ma logo.</summary>
    Task<string?> GetSourceAsync(Guid instrumentId, CancellationToken ct = default);
    /// <summary>Źródła logotypów wszystkich walorów, które je mają (walor → źródło).</summary>
    Task<IReadOnlyDictionary<Guid, string>> GetSourcesAsync(CancellationToken ct = default);
    Task SaveAsync(InstrumentLogo logo, CancellationToken ct = default);
    Task DeleteAsync(Guid instrumentId, CancellationToken ct = default);
}

public interface IRedFolderRepository
{
    Task<IReadOnlyList<RedFolderEntry>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default);
    Task<RedFolderEntry?> GetByIdAsync(Guid id, CancellationToken ct = default);
    Task AddAsync(RedFolderEntry entry, CancellationToken ct = default);
    Task UpdateAsync(RedFolderEntry entry, CancellationToken ct = default);
    Task DeleteAsync(Guid id, CancellationToken ct = default);
}

public interface ITaxLossRepository
{
    Task<IReadOnlyList<TaxLoss>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default);
    Task AddAsync(TaxLoss loss, CancellationToken ct = default);
    Task UpdateAsync(TaxLoss loss, CancellationToken ct = default);
    Task DeleteAsync(Guid id, CancellationToken ct = default);
}

public interface ISettingsRepository
{
    Task<string?> GetAsync(string key, CancellationToken ct = default);
    Task<IReadOnlyDictionary<string, string>> GetAllAsync(CancellationToken ct = default);
    Task SetAsync(string key, string value, CancellationToken ct = default);

    /// <summary>Ustawienie użytkownika (null - brak albo zaszyfrowane, a klucze właściciela i udostępnione są zamknięte).</summary>
    Task<string?> GetForUserAsync(Guid userId, string key, CancellationToken ct = default);
    /// <summary>Zapis ustawienia użytkownika - szyfrowany kluczem obszaru ustawienia (bez kluczy właściciela: <c>KeysLockedException</c>).</summary>
    Task SetForUserAsync(Guid userId, string key, string value, CancellationToken ct = default);
}

/// <summary>
/// Fikcyjne dane konta demonstracyjnego (rachunki, operacje, obligacje, wydatki, majątek, czerwona teczka) - zakładane razem z kontem
/// i od nowa przy każdym odświeżeniu danych (<c>DemoAccountService.RefreshStaleDataAsync</c>).
/// </summary>
public interface IDemoDataSeeder
{
    /// <summary>
    /// Numer zestawu danych. Podbija się go przy każdej zmianie tego, co zakłada <see cref="SeedAsync"/> - istniejące konto demonstracyjne
    /// dostaje wtedy nowe dane od razu po aktualizacji programu, a nie dopiero w terminie zwykłego odświeżenia.
    /// </summary>
    int DataVersion { get; }

    Task SeedAsync(Guid userId, CancellationToken ct = default);
}

/// <summary>
/// Usuwa konto demonstracyjne (albo konto robocze, na którym powstają jego dane) razem ze wszystkimi wierszami tego użytkownika - dane demo
/// zakłada program, więc przy odświeżeniu stare konto znika w całości. Innego konta nie usuwa (<c>DemoAccountService.IsDemoOwned</c>).
/// </summary>
public interface IDemoDataRemover
{
    Task RemoveAsync(Guid userId, CancellationToken ct = default);
}

/// <summary>Inicjalizacja magazynu (migracje schematu, utworzenie plików).</summary>
public interface IDataStoreInitializer
{
    Task InitializeAsync(CancellationToken ct = default);
}

/// <summary>
/// Dane pobrane dawniej z wycofanej usługi danych rynkowych (pochodzenie <see cref="DataOrigin.Hub"/>): kursy, logotypy, dane spółek i ostatnie
/// notowania walorów - zostają w bazie (poza kopią zapasową), usuwa je administrator („Usuń dane z usługi”).
/// </summary>
public interface IHubDataStore
{
    Task<bool> AnyAsync(CancellationToken ct = default);

    /// <summary>
    /// Usuwa kursy, logotypy i dane spółek z usługi, czyści ostatnie notowania z niej i znacznik pobranej historii walorów, którym zniknęły kursy;
    /// wynik - liczba usuniętych kursów.
    /// </summary>
    Task<int> DeleteAllAsync(CancellationToken ct = default);
}
