using System.Collections.Concurrent;
using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Portfolio;
using FinTeczka.Domain.Settings;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Services;

/// <param name="BankName">Nazwa banku spoza listy znanych - tylko przy <see cref="BankKind.Other"/> (patrz <see cref="BankKindExtensions.Parse"/>).</param>
/// <param name="InstitutionWebsite">Strona www banku (z niej ikona) - zapisywana przy instytucji; puste - bez zmian.</param>
public sealed record BankAccountInput(string Name, BankKind Bank, string Currency, string? AccountNumber, string? BankName = null, string? InstitutionWebsite = null);

/// <summary>Lokata pod kontem: kwota w walucie konta odłożona od dnia <paramref name="StartDate"/> do dnia <paramref name="EndDate"/> (null - bez terminu).</summary>
public sealed record BankDepositInput(Guid BankAccountId, string? Name, decimal Amount, DateOnly StartDate, DateOnly? EndDate = null, decimal? RatePercent = null);

/// <summary>
/// Operacja wpisana ręcznie: kwota ze znakiem (wydatek - ujemna) w walucie konta; rodzaj - wydatek, wpływ albo przelew własny;
/// kategoria null - rozpoznana z opisu. Konto null - konto gotówkowe (nowe „Gotówka”, gdy go nie ma).
/// </summary>
public sealed record ManualBankTransactionInput(Guid? AccountId, DateOnly Date, decimal Amount, BankTransactionKind Kind, string Description,
    string? CategoryKey = null, string? Note = null);

/// <summary>Plik wyciągu z ręcznym przypisaniem kolumn (gdy format nie został rozpoznany).</summary>
public sealed record BankImportFile(string Name, byte[] Content, BankCsvLayout? Layout = null);

/// <summary>
/// Odczyt jednego pliku importu; <see cref="Key"/> - klucz rachunku wierszy bez oznaczenia rachunku (z treści pliku, więc wybrane konto
/// docelowe zostaje przy pliku, gdy inny plik zniknie z listy albo dojdzie); <see cref="LayoutAccountId"/> - konto, według którego
/// zapisanego przypisania odczytano kolumny.
/// </summary>
public sealed record BankFilePreview(int Index, string Name, string Key, BankStatementParseResult Parsed, Guid? LayoutAccountId = null)
{
    public bool LayoutFromAccount => LayoutAccountId is not null;

    /// <summary>Bank i format do wyświetlenia, np. „mBank - lista operacji” albo „ZEN · MT940”.</summary>
    public string Format => BankService.FormatName(Parsed);
}

/// <summary>Rachunek z pliku i proponowane konto docelowe (null - nowe konto o nazwie z pliku).</summary>
public sealed record BankImportSource(string Key, string Name, int Rows, Guid? SuggestedAccountId);

public sealed record BankImportPreview(IReadOnlyList<BankFilePreview> Files, IReadOnlyList<BankImportSource> Sources)
{
    public IReadOnlyList<ParsedBankRow> Rows => Files.SelectMany(f => f.Parsed.Rows).ToList();
    public DateOnly? From => Files.SelectMany(f => f.Parsed.Rows).Select(r => (DateOnly?)r.Date).Min();
    public DateOnly? To => Files.SelectMany(f => f.Parsed.Rows).Select(r => (DateOnly?)r.Date).Max();
}

/// <summary>Import: pliki (z ręcznym przypisaniem kolumn, gdy trzeba) i konta docelowe rachunków z plików (klucze z podglądu).</summary>
public sealed record BankImportRequest(IReadOnlyList<BankImportFile> Files, IReadOnlyDictionary<string, Guid?> Targets, BankKind NewAccountBank)
{
    public BankImportRequest(byte[] content, string fileName, BankCsvLayout? layout, IReadOnlyDictionary<string, Guid?> targets, BankKind newAccountBank)
        : this([new BankImportFile(fileName, content, layout)], targets, newAccountBank)
    {
    }
}

/// <param name="Transfers">Nowe operacje rozpoznane od razu jako przelewy własne.</param>
/// <param name="Suggestions">Podpowiedzi analizatora do sprawdzenia (po imporcie, dla wszystkich operacji).</param>
public sealed record BankImportResult(Guid BatchId, int Added, int Duplicates, int AccountsCreated, int WithoutPlnRate, int Transfers = 0, int Suggestions = 0);

/// <summary>Import w historii: pliki, konta, okres i liczba operacji, które z niego zostały.</summary>
public sealed record BankImportView(Guid BatchId, string FileName, string? Format, DateTime ImportedAtUtc, int Operations, int Duplicates,
    IReadOnlyList<string> Accounts, DateOnly From, DateOnly To);

public sealed record BankRuleInput(BankRuleMatch Match, string Pattern, BankRuleAction Action, string? Label);

public sealed record BankCategoryInput(string Name, string Group, BankCategoryKind Kind);

public sealed record BankCategoryRuleInput(BankRuleMatch Match, string Pattern, string CategoryKey);

/// <summary>Wynik przypisania kategorii: reguła dla podobnych operacji (null - bez reguły) i ile innych operacji dostało przez nią tę kategorię.</summary>
public sealed record CategoryAssignment(BankCategoryRule? Rule, int Similar);

/// <summary>Wynik działania na wielu zaznaczonych operacjach.</summary>
/// <param name="Changed">Ile operacji dostało wybraną wartość - razem z tymi, które już ją miały (tyle ma ją teraz spośród zaznaczonych).</param>
/// <param name="Skipped">Ile pominięto, bo działanie do nich nie pasuje.</param>
public sealed record BulkChange(int Changed, int Skipped);

/// <summary>Kategorie wyłączone z sum w podsumowaniu (puste - liczą się wszystkie; nowe kategorie liczą się od razu).</summary>
public sealed record BudgetCategoryFilter(IReadOnlyList<string> ExcludedExpenses, IReadOnlyList<string> ExcludedIncome)
{
    public static BudgetCategoryFilter All { get; } = new([], []);

    public bool IsActive => ExcludedExpenses.Count > 0 || ExcludedIncome.Count > 0;

    /// <summary>Czy operacja liczy się do sum (bez kategorii - klucz pusty).</summary>
    public bool Counts(BankTransaction t) => t.Kind switch
    {
        BankTransactionKind.Expense => !ExcludedExpenses.Contains(t.CategoryKey ?? BudgetCategories.None),
        BankTransactionKind.Income => !ExcludedIncome.Contains(t.CategoryKey ?? BudgetCategories.None),
        _ => false,
    };
}

public sealed record BankSummary(
    IReadOnlyList<MonthlyBudget> Months,
    IReadOnlyList<YearlyBudget> Years,
    YearlyBudget? LastTwelveMonths,
    int Operations);

/// <summary>
/// Wersja danych (<see cref="AppEvents.DataVersion"/>), przy której operacje bankowe użytkownika przeliczono ostatnio (<see cref="BankService.ReclassifyAsync"/>) -
/// wejście na stronę wydatków przelicza je od nowa tylko po zmianie danych portfela albo po starcie aplikacji.
/// </summary>
public sealed class BankReclassification
{
    private readonly ConcurrentDictionary<Guid, long> _versions = new();

    public bool IsCurrent(Guid userId, long dataVersion) => _versions.TryGetValue(userId, out var version) && version == dataVersion;

    public void Mark(Guid userId, long dataVersion) => _versions[userId] = dataVersion;
}

/// <summary>
/// Konta bankowe i wydatki (Opis.txt pkt 33): import wyciągów CSV i MT940, rozpoznanie przelewów własnych (pewne od razu, niepewne
/// w podpowiedziach analizatora), reguły użytkownika, miesięczne wydatki i wpływy oraz średnia do zasady 3% / 4%. Dane prywatne - każdy
/// widzi tylko swoje konta.
/// </summary>
public sealed class BankService(
    IBankRepository repository,
    IRedFolderRepository redFolder,
    IBankStatementParser parser,
    IBrokerAccountRepository brokerAccounts,
    ITransactionRepository transactions,
    FxService fx,
    SettingsService settings,
    IUserRepository users,
    Security.UserKeyStore keyStore,
    AppEvents events,
    BankReclassification reclassification,
    InstitutionService institutions,
    IAppClock clock)
{
    /// <summary>Najwięcej lokat jednego użytkownika (razem z zakończonymi, których nie usunął).</summary>
    public const int MaxDeposits = 200;
    /// <summary>Największy przyjmowany plik wyciągu.</summary>
    public const int MaxFileBytes = 10 * 1024 * 1024;
    /// <summary>Najwięcej plików w jednym imporcie (np. wyciągi miesięczne z dwóch lat).</summary>
    public const int MaxFiles = 50;

    public Task<IReadOnlyList<BankAccount>> GetAccountsAsync(Guid userId, CancellationToken ct = default) => repository.GetAccountsAsync(userId, ct);

    /// <summary>
    /// Zmiana wydatków - nie dla konta demonstracyjnego i nie przy zamkniętych kluczach właściciela: na wartościach neutralnych przeliczenie
    /// rodzajów skasowałoby ręczne powiązania zwrotów, a skasowana operacja wróciłaby przy ponownym imporcie (bez odcisku).
    /// </summary>
    private async Task EnsureCanModifyAsync(Guid userId, CancellationToken ct)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        keyStore.EnsureOpen(userId);
    }

    public Task<IReadOnlyList<BankTransaction>> GetTransactionsAsync(Guid userId, CancellationToken ct = default) => repository.GetTransactionsAsync(userId, ct);

    public async Task<BankAccount> SaveAccountAsync(Guid userId, Guid? accountId, BankAccountInput input, CancellationToken ct = default)
    {
        await EnsureCanModifyAsync(userId, ct);
        var name = input.Name?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            throw new DomainException("Podaj nazwę konta.");
        }

        var currency = Currencies.Normalize(input.Currency?.Trim() ?? Currencies.Pln);
        if (currency.Length != 3)
        {
            throw new DomainException("Waluta konta to trzyliterowy kod, np. PLN albo EUR.");
        }

        _ = InstitutionService.CleanWebsite(input.InstitutionWebsite); // błędna strona - przed dopisaniem instytucji i zapisem konta

        var account = accountId is { } id ? await OwnAccountAsync(userId, id, ct) : new BankAccount { OwnerUserId = userId, CreatedAtUtc = clock.UtcNow };
        if (input.Bank == BankKind.Cash && account.Bank != BankKind.Cash && accountId is { } existingId)
        {
            // Zmiana rachunku w gotówkę kasowałaby numer (także we wpisie czerwonej teczki), a kolejny import wyciągu założyłby nowe
            // konto i zdublował operacje - gotówka to osobne konto.
            var fromStatements = account.SourceKey is not null || (await repository.GetTransactionsAsync(userId, ct)).Any(t => t.BankAccountId == existingId && !t.IsManual);
            if (fromStatements || (await redFolder.GetByOwnerAsync(userId, ct)).Any(e => e.BankAccountId == existingId))
            {
                throw new DomainException($"{account.Name} ma operacje z wyciągów albo jest w czerwonej teczce - nie może stać się gotówką. Na gotówkę dodaj osobne konto.");
            }
        }

        var bankName = input.Bank == BankKind.Other && !string.IsNullOrWhiteSpace(input.BankName) ? input.BankName.Trim() : null;
        if (name.Length > 128 || bankName?.Length > 120)
        {
            throw new DomainException("Nazwa konta może mieć najwyżej 128 znaków, a nazwa banku - 120.");
        }

        // Instytucja konta (B6): bank z listy znanych albo nazwa wpisana - z listy instytucji albo dopisana do niej. Nazwa instytucji zmieniona
        // przez użytkownika nie zmienia rodzaju banku (format wyciągów) - konto mBanku pod nazwą „Mój mBank” dalej czyta wyciągi mBanku.
        var bankKind = input.Bank;
        var current = account.InstitutionId is { } linkedId ? (await institutions.GetAsync(userId, ct)).FirstOrDefault(i => i.Id == linkedId) : null;
        if (bankKind == BankKind.Other && bankName is not null && current is not null && account.Bank is not (BankKind.Other or BankKind.Cash)
            && InstitutionNames.Key(current.Name) == InstitutionNames.Key(bankName))
        {
            bankKind = account.Bank;
        }

        var institution = bankKind == BankKind.Cash ? null
            : await institutions.ResolveAsync(userId, bankName ?? InstitutionNames.Of(bankKind)?.Name, InstitutionKind.Bank, ct);
        var (previousName, previousBank) = (accountId is null ? null : account.Name, accountId is null || !account.HasBankName ? null : account.BankLabel);
        (account.Name, account.Bank, account.BankName, account.Currency, account.AccountNumber) = (name, bankKind, bankName, currency,
            string.IsNullOrWhiteSpace(input.AccountNumber) || bankKind == BankKind.Cash ? null : input.AccountNumber.Trim());
        account.InstitutionId = institution?.Id;
        if (institution is not null)
        {
            await institutions.SetWebsiteAsync(userId, institution.Id, input.InstitutionWebsite, ct);
        }
        await repository.UpsertAccountAsync(account, ct);
        await SyncRedFolderAsync(userId, account.Id, previousName, previousBank, ct);
        await ReclassifyAsync(userId, ct); // numer rachunku - inne przelewy własne
        return account;
    }

    /// <summary>
    /// Usuwa konto z operacjami. Wpis w czerwonej teczce zostaje (to nadal prawdziwy rachunek), tylko bez powiązania z kontem i bez lokat
    /// skopiowanych z programu (znikają razem z kontem - inaczej lokata bez terminu liczyłaby się bliskim w nieskończoność); kwota zostaje
    /// z datą stanu, z którego pochodzi.
    /// </summary>
    public async Task DeleteAccountAsync(Guid userId, Guid accountId, CancellationToken ct = default)
    {
        await EnsureCanModifyAsync(userId, ct);
        await OwnAccountAsync(userId, accountId, ct);
        await repository.DeleteAccountAsync(accountId, ct);
        await BankStatesStore.RemoveAccountAsync(settings, userId, accountId, ct); // stany konta w majątku
        await RecurringChargeStore.RemoveAccountAsync(settings, userId, accountId, ct); // stałe obciążenia z operacji konta
        foreach (var entry in (await redFolder.GetByOwnerAsync(userId, ct)).Where(e => e.BankAccountId == accountId))
        {
            (entry.BankAccountId, entry.Deposits) = (null, null);
            entry.UpdatedAtUtc = clock.UtcNow;
            await redFolder.UpdateAsync(entry, ct);
        }

        var deposits = await GetDepositsAsync(userId, ct);
        if (deposits.Any(d => d.BankAccountId == accountId))
        {
            await WriteDepositsAsync(userId, deposits.Where(d => d.BankAccountId != accountId), ct);
        }

        var okiIds = await GetOkiAccountIdsAsync(userId, ct);
        if (okiIds.Contains(accountId))
        {
            await WriteOkiAccountIdsAsync(userId, okiIds.Where(id => id != accountId), ct);
        }

        await ReclassifyAsync(userId, ct);
    }

    /// <summary>
    /// Przenosi konto do archiwum albo je przywraca. Konto w archiwum (zlikwidowane) znika z list, z majątku i z czerwonej teczki - jego wpis
    /// w teczce jest usuwany - a operacje zostają w historii wydatków.
    /// </summary>
    public async Task SetArchivedAsync(Guid userId, Guid accountId, bool archived, CancellationToken ct = default)
    {
        await EnsureCanModifyAsync(userId, ct);
        var account = await OwnAccountAsync(userId, accountId, ct);
        if (account.IsArchived == archived)
        {
            return;
        }

        account.IsArchived = archived;
        await repository.UpsertAccountAsync(account, ct);
        if (archived)
        {
            foreach (var entry in (await redFolder.GetByOwnerAsync(userId, ct)).Where(e => e.BankAccountId == accountId))
            {
                await redFolder.DeleteAsync(entry.Id, ct);
            }
        }

        events.RaisePortfolioChanged(userId);
    }

    /// <summary>
    /// Przenosi rachunek wpisany ręcznie w czerwonej teczce na listę kont: zakłada konto z nazwą, bankiem, numerem i walutą wpisu i wiąże
    /// z nim wpis - informacje dla bliskich zostają we wpisie.
    /// </summary>
    public async Task<BankAccount> AdoptFolderEntryAsync(Guid userId, Guid entryId, CancellationToken ct = default)
    {
        await EnsureCanModifyAsync(userId, ct);
        var entry = (await redFolder.GetByOwnerAsync(userId, ct)).FirstOrDefault(e => e.Id == entryId) ?? throw new DomainException("Wpis nie istnieje.");
        if (entry.Category != Domain.RedFolder.RedFolderCategory.BankAccount || entry.BankAccountId is not null)
        {
            throw new DomainException("Na listę kont można przenieść tylko rachunek bankowy wpisany ręcznie w teczce.");
        }

        var (kind, bankName) = BankKindExtensions.Parse(entry.Institution);
        if (kind == BankKind.Cash)
        {
            (kind, bankName) = (BankKind.Other, entry.Institution?.Trim()); // gotówka nie jest rachunkiem bankowym
        }

        var currency = Currencies.Normalize(entry.Currency);
        var account = await SaveAccountAsync(userId, null, new BankAccountInput(entry.Title.Length > 128 ? entry.Title[..128] : entry.Title, kind,
            currency.Length == 3 ? currency : Currencies.Pln, entry.Identifier?.Length > 64 ? null : entry.Identifier,
            bankName?.Length > 120 ? bankName[..120] : bankName), ct);
        entry.BankAccountId = account.Id;
        entry.SyncWith(account);
        entry.UpdatedAtUtc = clock.UtcNow;
        await redFolder.UpdateAsync(entry, ct);
        events.RaisePortfolioChanged(userId);
        return account;
    }

    // ---------------------------------------------------------------- lokaty pod kontami

    public async Task<IReadOnlyList<BankDeposit>> GetDepositsAsync(Guid userId, CancellationToken ct = default)
    {
        if (await settings.GetUserSettingAsync(userId, SettingKeys.BankDeposits, ct) is not { Length: > 0 } json)
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<BankDeposit>>(json) ?? [];
        }
        catch (JsonException)
        {
            return []; // uszkodzony zapis - jak brak
        }
    }

    /// <summary>Dodaje albo zmienia lokatę pod kontem - w walucie konta; po dniu zakończenia przestaje się liczyć do majątku.</summary>
    public async Task<BankDeposit> SaveDepositAsync(Guid userId, Guid? depositId, BankDepositInput input, CancellationToken ct = default)
    {
        await EnsureCanModifyAsync(userId, ct);
        var account = await OwnAccountAsync(userId, input.BankAccountId, ct);
        if (account.Bank == BankKind.Cash)
        {
            throw new DomainException("Lokatę dopisuje się pod rachunkiem bankowym, nie pod gotówką.");
        }

        var name = string.IsNullOrWhiteSpace(input.Name) ? "Lokata" : input.Name.Trim();
        if (name.Length > 80)
        {
            throw new DomainException("Nazwa lokaty może mieć najwyżej 80 znaków.");
        }

        if (input.Amount is <= 0 or > 1_000_000_000m)
        {
            throw new DomainException("Podaj kwotę lokaty większą od zera.");
        }

        if (input.StartDate < clock.Today.AddYears(-50) || input.StartDate > clock.Today.AddYears(1))
        {
            throw new DomainException("Dzień założenia lokaty jest poza dopuszczalnym zakresem.");
        }

        if (input.EndDate <= input.StartDate || input.EndDate > input.StartDate.AddYears(30))
        {
            throw new DomainException("Lokata kończy się po dniu założenia, najpóźniej po 30 latach.");
        }

        if (input.RatePercent is < 0 or > 50m)
        {
            throw new DomainException("Oprocentowanie roczne - od 0% do 50%.");
        }

        var deposits = (await GetDepositsAsync(userId, ct)).ToList();
        var existing = depositId is { } id ? deposits.FirstOrDefault(d => d.Id == id) ?? throw new DomainException("Lokata nie istnieje.") : null;
        if (existing is null && deposits.Count >= MaxDeposits)
        {
            throw new DomainException($"Można mieć najwyżej {MaxDeposits} lokat - usuń zakończone.");
        }

        var deposit = (existing ?? new BankDeposit { Id = Guid.NewGuid() }) with
        {
            BankAccountId = account.Id, Name = name, Amount = MoneyMath.Round2(input.Amount), StartDate = input.StartDate, EndDate = input.EndDate,
            RatePercent = input.RatePercent,
        };
        await WriteDepositsAsync(userId, deposits.Where(d => d.Id != deposit.Id).Append(deposit), ct);
        return deposit;
    }

    public async Task DeleteDepositAsync(Guid userId, Guid depositId, CancellationToken ct = default)
    {
        await EnsureCanModifyAsync(userId, ct);
        await WriteDepositsAsync(userId, (await GetDepositsAsync(userId, ct)).Where(d => d.Id != depositId), ct);
    }

    private async Task WriteDepositsAsync(Guid userId, IEnumerable<BankDeposit> deposits, CancellationToken ct)
    {
        await settings.SetUserSettingAsync(userId, SettingKeys.BankDeposits,
            JsonSerializer.Serialize(deposits.OrderBy(d => d.StartDate).ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToList()), ct);
        events.RaisePortfolioChanged(userId);
    }

    // ---------------------------------------------------------------- bankowe konta OKI

    /// <summary>Identyfikatory kont bankowych właściciela oznaczonych jako OKI (bez 19% Belki od lokat, wliczane do grupy oszczędnościowej OKI).</summary>
    public async Task<HashSet<Guid>> GetOkiAccountIdsAsync(Guid userId, CancellationToken ct = default)
    {
        if (await settings.GetUserSettingAsync(userId, SettingKeys.OkiBankAccounts, ct) is not { Length: > 0 } json)
        {
            return [];
        }

        try
        {
            return (JsonSerializer.Deserialize<List<Guid>>(json) ?? []).ToHashSet();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>Oznacza albo odznacza konto bankowe jako Osobiste Konto Inwestycyjne (OKI).</summary>
    public async Task SetOkiAccountAsync(Guid userId, Guid accountId, bool isOki, CancellationToken ct = default)
    {
        await EnsureCanModifyAsync(userId, ct);
        var account = await OwnAccountAsync(userId, accountId, ct);
        if (isOki && account.Bank == BankKind.Cash)
        {
            throw new DomainException("Gotówka (portfel, skarbonka) nie może być oznaczona jako rachunek OKI.");
        }

        var ids = await GetOkiAccountIdsAsync(userId, ct);
        var changed = isOki ? ids.Add(accountId) : ids.Remove(accountId);
        if (changed)
        {
            await WriteOkiAccountIdsAsync(userId, ids, ct);
        }
    }

    private async Task WriteOkiAccountIdsAsync(Guid userId, IEnumerable<Guid> ids, CancellationToken ct)
    {
        await settings.SetUserSettingAsync(userId, SettingKeys.OkiBankAccounts, JsonSerializer.Serialize(ids.Distinct().ToList()), ct);
        events.RaisePortfolioChanged(userId);
    }

    /// <summary>Numer i waluta wpisów czerwonej teczki powiązanych z kontami - po zmianie konta albo uzupełnieniu numeru z wyciągu.</summary>
    /// <summary>Wpis czerwonej teczki konta idzie za kontem: numer, waluta, a nazwa i bank - o ile wpis nie ma własnych.</summary>
    private async Task SyncRedFolderAsync(Guid userId, Guid accountId, string? previousName, string? previousBank, CancellationToken ct)
    {
        var linked = (await redFolder.GetByOwnerAsync(userId, ct)).Where(e => e.BankAccountId == accountId).ToList();
        if (linked.Count == 0 || await repository.GetAccountAsync(accountId, ct) is not { } account)
        {
            return;
        }

        foreach (var entry in linked)
        {
            var before = (entry.Title, entry.Institution, entry.Identifier, entry.Currency);
            entry.SyncWith(account, previousName, previousBank);
            if (before != (entry.Title, entry.Institution, entry.Identifier, entry.Currency))
            {
                entry.UpdatedAtUtc = clock.UtcNow;
                await redFolder.UpdateAsync(entry, ct);
            }
        }
    }

    /// <summary>Odczyt jednego pliku (zgodność z dotychczasowym wywołaniem).</summary>
    public Task<BankImportPreview> PreviewAsync(Guid userId, byte[] content, string fileName, BankCsvLayout? layout = null, Guid? accountId = null,
        CancellationToken ct = default) =>
        PreviewAsync(userId, [new BankImportFile(fileName, content, layout)], accountId, ct);

    /// <summary>
    /// Odczyt plików i propozycja kont docelowych. Gdy kolumn pliku nie rozpoznano, a konto (wybrane albo dowolne z zapisanym ręcznym
    /// przypisaniem, które daje operacje) ma takie przypisanie - plik jest czytany według niego.
    /// </summary>
    public async Task<BankImportPreview> PreviewAsync(Guid userId, IReadOnlyList<BankImportFile> files, Guid? accountId = null, CancellationToken ct = default)
    {
        await EnsureCanModifyAsync(userId, ct);
        EnsureFiles(files);
        var accounts = (await repository.GetAccountsAsync(userId, ct)).Where(a => !a.IsArchived && a.Bank != BankKind.Cash).ToList();
        var parsed = files.Select((f, i) => ParseFile(f, i, accounts, accountId is { } id ? [id] : [])).ToList();

        var sources = Sources(parsed).Select(s =>
        {
            var detected = parsed[s.FileIndex].Parsed.DetectedBank;
            // Plik bez oznaczeń rachunku: konto, którego przypisanie kolumn pasowało, albo jedyne konto rozpoznanego banku.
            var match = (s.AccountKey is { } key ? accounts.FirstOrDefault(a => a.SourceKey == key) ?? accounts.FirstOrDefault(a => string.Equals(a.Name, key, StringComparison.OrdinalIgnoreCase))
                            ?? (LooksLikeAccountNumber(key) ? accounts.FirstOrDefault(a => SameAccountNumber(a.AccountNumber, key)) : null) : null)
                        ?? (accountId is { } chosen ? accounts.FirstOrDefault(a => a.Id == chosen) : null)
                        ?? (s.AccountKey is null && parsed[s.FileIndex].LayoutAccountId is { } layoutAccount ? accounts.FirstOrDefault(a => a.Id == layoutAccount) : null)
                        ?? (s.AccountKey is null && detected != BankKind.Other && accounts.Count(a => a.Bank == detected) == 1 ? accounts.Single(a => a.Bank == detected) : null);
            return new BankImportSource(s.Key, s.Name, s.Rows.Count, match?.Id);
        }).ToList();
        return new BankImportPreview(parsed, sources);
    }

    public async Task<BankImportResult> ImportAsync(Guid userId, BankImportRequest request, CancellationToken ct = default)
    {
        await EnsureCanModifyAsync(userId, ct);
        EnsureFiles(request.Files);
        var accounts = (await repository.GetAccountsAsync(userId, ct)).ToDictionary(a => a.Id);
        var targetIds = request.Targets.Values.OfType<Guid>().ToList();
        var parsed = request.Files.Select((f, i) => ParseFile(f, i, accounts.Values.Where(a => !a.IsArchived).ToList(), targetIds)).ToList();
        if (parsed.All(p => p.Parsed.Rows.Count == 0))
        {
            throw new DomainException("W plikach nie ma operacji do zaimportowania.");
        }

        var sources = Sources(parsed);
        var created = 0;
        var target = new Dictionary<string, BankAccount>();
        foreach (var source in sources)
        {
            var file = parsed[source.FileIndex];
            BankAccount account;
            if (request.Targets.GetValueOrDefault(source.Key) is { } id)
            {
                account = accounts.TryGetValue(id, out var existing) ? existing : throw new DomainException("Wybrane konto bankowe nie istnieje.");
                if (account.Bank == BankKind.Cash)
                {
                    throw new DomainException($"{account.Name} to gotówka - wyciągi importuje się na konta bankowe, a operacje gotówką wpisuje ręcznie.");
                }
            }
            else
            {
                var bank = file.Parsed.DetectedBank == BankKind.Other ? request.NewAccountBank : file.Parsed.DetectedBank;
                // Oznaczeniem rachunku bywa sam numer (MT940) - czytelniej: bank i końcówka numeru (pełny numer trafia do numeru rachunku).
                var name = source.AccountKey is { } number && LooksLikeAccountNumber(number)
                    ? $"{(bank == BankKind.Other ? "Konto" : bank.DisplayName())} …{BankTransactionClassifier.Digits(number)[^4..]}"
                    : source.Name;
                account = new BankAccount
                {
                    OwnerUserId = userId, Name = Limit(name, 128)!, Bank = bank,
                    Currency = source.Rows.GroupBy(r => Currencies.Normalize(r.Row.Currency)).OrderByDescending(c => c.Count()).First().Key, CreatedAtUtc = clock.UtcNow,
                };
                accounts[account.Id] = account;
                created++;
            }

            if (source.AccountKey is { } key)
            {
                account.SourceKey = key;
                // Pełny numer rachunku z pliku (np. pole :25: MT940) - przelewy na to konto z innych banków rozpoznają się same.
                account.AccountNumber ??= LooksLikeAccountNumber(key) ? Limit(key.Trim(), 64) : null;
            }

            if (request.Files[source.FileIndex].Layout is { } layout)
            {
                account.ImportLayoutJson = JsonSerializer.Serialize(layout); // ręczne przypisanie kolumn - do kolejnych importów
            }

            await repository.UpsertAccountAsync(account, ct);
            target[source.Key] = account;
        }

        foreach (var account in target.Values)
        {
            await SyncRedFolderAsync(userId, account.Id, null, null, ct); // numer uzupełniony z pliku trafia też do wpisu w teczce
        }

        // Kursy NBP do przeliczenia operacji walutowych (z dnia roboczego przed operacją).
        var allRows = parsed.SelectMany(p => p.Parsed.Rows).ToList();
        var foreign = allRows.Select(r => Currencies.Normalize(r.Currency)).Where(c => !Currencies.IsPln(c)).Distinct().ToList();
        var rates = foreign.Count > 0
            ? await fx.GetTableAsync(foreign, allRows.Min(r => r.Date).AddDays(-10), allRows.Max(r => r.Date), ensure: true, ct)
            : null;

        var batchId = Guid.NewGuid();
        var added = new List<BankTransaction>();
        var duplicates = 0;
        var withoutRate = 0;
        // Odciski wierszy: kolejny numer wystąpienia - w obrębie pliku (dwa identyczne bilety tego samego dnia); pliki z nakładającym się
        // okresem dają te same odciski, więc wspólny okres liczy się raz.
        var pending = new List<(BankAccount Account, ParsedBankRow Row, string ExternalId)>();
        foreach (var source in sources)
        {
            foreach (var fileRows in source.Rows.GroupBy(r => r.FileIndex))
            {
                var occurrences = new Dictionary<string, int>();
                foreach (var (_, row) in fileRows)
                {
                    var basis = $"{row.Date:yyyy-MM-dd}|{row.Amount}|{Currencies.Normalize(row.Currency)}|{BankTransactionClassifier.Normalize(row.Description)}|{BankTransactionClassifier.Normalize(row.Counterparty)}";
                    occurrences[basis] = occurrences.GetValueOrDefault(basis) + 1;
                    pending.Add((target[source.Key], row, Fingerprint($"{basis}|{occurrences[basis]}")));
                }
            }
        }

        // Operacje z wcześniejszych importów (bez wpisanych ręcznie) - do rozpoznania tej samej operacji, której odcisk zmienił nowszy odczyt
        // pliku (np. kontrahent z kolumny, której program dawniej nie znał).
        var imported = (await repository.GetTransactionsAsync(userId, ct))
            .Where(t => !t.ExternalId.StartsWith(BankTransaction.ManualPrefix, StringComparison.Ordinal)).ToLookup(t => t.BankAccountId);
        foreach (var group in pending.GroupBy(p => p.Account.Id))
        {
            var account = group.First().Account;
            var rows = group.ToList();
            // Operacje już zapisane i skasowane przez użytkownika - ponowny import ich nie dodaje.
            var ids = (await repository.GetExternalIdsAsync(account.Id, ct)).Concat(DeletedIds(account)).ToHashSet();
            var stored = imported[account.Id].ToList();
            var storedIds = stored.Select(t => t.ExternalId).ToHashSet(StringComparer.Ordinal);
            var unclaimed = stored.GroupBy(t => SameOperation(t.Date, t.Amount, t.Currency)).ToDictionary(g => g.Key, g => g.Count());

            // Najpierw wiersze o znanym odcisku - zajmują swoje zapisane operacje; dopiero reszta szuka zapisanej operacji z tym samym dniem,
            // kwotą i walutą, której nie zajął żaden wiersz (inaczej nowy bilet za 5 zł zabrałby miejsce zapisanemu).
            var claimed = new HashSet<string>(StringComparer.Ordinal);
            var remaining = new List<(ParsedBankRow Row, string ExternalId)>();
            foreach (var (_, row, externalId) in rows)
            {
                if (!ids.Contains(externalId))
                {
                    remaining.Add((row, externalId));
                    continue;
                }

                duplicates++;
                if (storedIds.Contains(externalId) && claimed.Add(externalId))
                {
                    Take(unclaimed, SameOperation(row.Date, row.Amount, row.Currency));
                }
            }

            foreach (var (row, externalId) in remaining)
            {
                if (!ids.Add(externalId) || Take(unclaimed, SameOperation(row.Date, row.Amount, row.Currency)))
                {
                    duplicates++;
                    continue;
                }

                var currency = Currencies.Normalize(row.Currency);
                decimal? pln = Currencies.IsPln(currency) ? row.Amount
                    : rates?.GetRateOnOrBefore(currency, row.Date.AddDays(-1))?.Rate is { } rate ? MoneyMath.Round2(row.Amount * rate) : null;
                withoutRate += pln is null ? 1 : 0;
                added.Add(new BankTransaction
                {
                    OwnerUserId = userId, BankAccountId = account.Id, Date = row.Date, Amount = row.Amount, Currency = currency, AmountPln = pln,
                    Description = Limit(row.Description, 1000) ?? "", Counterparty = Limit(row.Counterparty, 300), CounterpartyAccount = Limit(row.CounterpartyAccount, 64),
                    Category = Limit(row.Category, 100), Kind = row.Amount < 0 ? BankTransactionKind.Expense : BankTransactionKind.Income,
                    ExternalId = externalId, ImportBatchId = batchId, ImportedAtUtc = clock.UtcNow,
                });
            }
        }

        if (added.Count == 0)
        {
            return new BankImportResult(batchId, 0, duplicates, created, 0, 0, (await GetSuggestionsAsync(userId, ct)).Count);
        }

        // Najpierw paczka - operacje odwołują się do niej kluczem obcym.
        await repository.AddBatchAsync(new BankImportBatch
        {
            Id = batchId, OwnerUserId = userId, FileName = Limit(string.Join(", ", request.Files.Select(f => f.Name)), 1000)!,
            Format = Limit(string.Join(", ", parsed.Where(p => p.Parsed.Rows.Count > 0).Select(p => p.Format).Distinct()), 200)!,
            Added = added.Count, Duplicates = duplicates, ImportedAtUtc = clock.UtcNow,
        }, ct);
        await repository.AddTransactionsAsync(added, ct);

        // Analizator po każdym imporcie: pewne przelewy własne od razu, niepewne - podpowiedzi do sprawdzenia.
        await ReclassifyAsync(userId, ct);
        var newIds = added.Select(t => t.Id).ToHashSet();
        var transfers = (await repository.GetTransactionsAsync(userId, ct)).Count(t => newIds.Contains(t.Id) && t.Kind == BankTransactionKind.Transfer);
        return new BankImportResult(batchId, added.Count, duplicates, created, withoutRate, transfers, (await GetSuggestionsAsync(userId, ct)).Count);
    }

    /// <summary>Historia importów - od najnowszego; importy sprzed zapisywania historii mają opis z daty.</summary>
    public async Task<IReadOnlyList<BankImportView>> GetImportsAsync(Guid userId, CancellationToken ct = default)
    {
        var batches = (await repository.GetBatchesAsync(userId, ct)).ToDictionary(b => b.Id);
        var accounts = (await repository.GetAccountsAsync(userId, ct)).ToDictionary(a => a.Id, a => a.Name);
        return (await repository.GetTransactionsAsync(userId, ct))
            .Where(t => t.ImportBatchId is not null)
            .GroupBy(t => t.ImportBatchId!.Value)
            .Select(g =>
            {
                var batch = batches.GetValueOrDefault(g.Key);
                return new BankImportView(g.Key, batch?.FileName ?? "Import bez zapisanej nazwy pliku", batch?.Format, batch?.ImportedAtUtc ?? g.Min(t => t.ImportedAtUtc),
                    g.Count(), batch?.Duplicates ?? 0, g.Select(t => accounts.GetValueOrDefault(t.BankAccountId, "—")).Distinct().Order(StringComparer.CurrentCulture).ToList(),
                    g.Min(t => t.Date), g.Max(t => t.Date));
            })
            .OrderByDescending(v => v.ImportedAtUtc)
            .ToList();
    }

    /// <summary>Wycofanie dowolnego importu z historii - jego operacje znikają, rozpoznanie przelewów liczy się od nowa.</summary>
    public async Task<int> UndoImportAsync(Guid userId, Guid batchId, CancellationToken ct = default)
    {
        await EnsureCanModifyAsync(userId, ct);
        var removed = await repository.DeleteBatchAsync(userId, batchId, ct);
        await ReclassifyAsync(userId, ct);
        return removed;
    }

    /// <summary>
    /// Operacja wpisana ręcznie - np. wydatek z gotówki wypłaconej dawno (wypłaty nie ma już w wyciągach). Rodzaj jest ustawiony ręcznie,
    /// kategoria - wybrana albo rozpoznana z opisu jak przy operacjach z wyciągów. Zmienić w całości można tylko operację wpisaną ręcznie.
    /// </summary>
    public async Task<BankTransaction> SaveManualTransactionAsync(Guid userId, Guid? transactionId, ManualBankTransactionInput input, CancellationToken ct = default)
    {
        await EnsureCanModifyAsync(userId, ct);
        var existing = transactionId is { } id ? await OwnTransactionAsync(userId, id, ct) : null;
        if (existing is { IsManual: false })
        {
            throw new DomainException("W operacji z wyciągu zmienia się tylko rodzaj, kategorię i notatkę.");
        }

        var description = input.Description?.Trim();
        if (string.IsNullOrEmpty(description) || description.Length > 1000)
        {
            throw new DomainException("Podaj opis operacji (najwyżej 1000 znaków), np. „Zakupy gotówką”.");
        }

        var amount = MoneyMath.Round2(input.Amount);
        var signFits = input.Kind switch
        {
            BankTransactionKind.Expense => amount < 0,
            BankTransactionKind.Income or BankTransactionKind.Refund => amount > 0,
            BankTransactionKind.Transfer or BankTransactionKind.Excluded => amount != 0,
            _ => false,
        };
        if (!signFits)
        {
            throw new DomainException("Podaj kwotę większą od zera: wydatek, wpływ, przelew własny, pominięta albo zwrot zakupu.");
        }

        if (input.Date > clock.Today || input.Date.Year < 1990)
        {
            throw new DomainException("Podaj datę operacji - nie późniejszą niż dziś.");
        }

        var note = string.IsNullOrWhiteSpace(input.Note) ? null : input.Note.Trim();
        if (note is { Length: > 500 })
        {
            throw new DomainException("Notatka może mieć najwyżej 500 znaków.");
        }

        var key = string.IsNullOrWhiteSpace(input.CategoryKey) || input.Kind == BankTransactionKind.Transfer ? null : input.CategoryKey;
        if (key is not null)
        {
            var category = (await GetCategoriesAsync(userId, ct)).FirstOrDefault(c => c.Key == key) ?? throw new DomainException("Kategoria nie istnieje.");
            if (category.Kind != (amount < 0 ? BankCategoryKind.Expense : BankCategoryKind.Income))
            {
                throw new DomainException("Kategorie wydatków pasują do wydatków, a kategorie wpływów - do wpływów.");
            }
        }

        var account = input.AccountId is { } accountId ? await OwnAccountAsync(userId, accountId, ct) : await CashAccountAsync(userId, ct);
        decimal? pln = amount;
        if (!Currencies.IsPln(account.Currency))
        {
            var rates = await fx.GetTableAsync([account.Currency], input.Date.AddDays(-10), input.Date, ensure: true, ct);
            pln = rates.GetRateOnOrBefore(account.Currency, input.Date.AddDays(-1))?.Rate is { } rate ? MoneyMath.Round2(amount * rate) : null;
        }

        var transaction = existing ?? new BankTransaction
        {
            OwnerUserId = userId, ExternalId = BankTransaction.ManualPrefix + Guid.NewGuid().ToString("N"), ImportedAtUtc = clock.UtcNow,
        };
        (transaction.BankAccountId, transaction.Date, transaction.Amount, transaction.Currency, transaction.AmountPln, transaction.Description, transaction.Note) =
            (account.Id, input.Date, amount, account.Currency, pln, description, note);
        (transaction.Kind, transaction.KindSetByUser, transaction.CategoryKey, transaction.CategorySetByUser) = (input.Kind, true, key, key is not null);
        if (amount > 0)
        {
            transaction.CoveredAmount = null;
        }

        await repository.UpsertTransactionAsync(transaction, ct);
        await ReclassifyAsync(userId, ct); // kategoria z opisu i powiązania zwrotów
        return transaction;
    }

    /// <summary>Konto gotówkowe na operacje wpisane bez wyboru konta - pierwsze istniejące albo nowe „Gotówka” w złotych.</summary>
    private async Task<BankAccount> CashAccountAsync(Guid userId, CancellationToken ct)
    {
        if ((await repository.GetAccountsAsync(userId, ct)).FirstOrDefault(a => a.Bank == BankKind.Cash && !a.IsArchived) is { } cash)
        {
            return cash;
        }

        var account = new BankAccount { OwnerUserId = userId, Name = "Gotówka", Bank = BankKind.Cash, Currency = Currencies.Pln, CreatedAtUtc = clock.UtcNow };
        await repository.UpsertAccountAsync(account, ct);
        return account;
    }

    /// <summary>
    /// Kasuje operację (np. błędną albo zdublowaną przez bank). Odcisk operacji z wyciągu zostaje przy koncie, więc ponowny import tego samego
    /// okresu jej nie przywróci.
    /// </summary>
    public Task DeleteTransactionAsync(Guid userId, Guid transactionId, CancellationToken ct = default) =>
        DeleteTransactionsAsync(userId, [transactionId], ct);

    /// <summary>
    /// Skasowanie wielu operacji naraz (zaznaczone w tabeli). Identyfikatory operacji z wyciągów zostają przy koncie - ponowny import tego
    /// okresu ich nie przywróci; rozpoznawanie pozostałych operacji przebiega raz, po wszystkich. Operacja, która zniknęła w międzyczasie
    /// (skasowana w innej karcie przeglądarki), nie przerywa pozostałych - inaczej skasowane wcześniej zostałyby bez zapamiętanego
    /// identyfikatora i wróciłyby z ponownego importu.
    /// </summary>
    /// <returns>Liczba skasowanych operacji.</returns>
    public async Task<int> DeleteTransactionsAsync(Guid userId, IReadOnlyCollection<Guid> transactionIds, CancellationToken ct = default)
    {
        await EnsureCanModifyAsync(userId, ct);
        var selected = await OwnTransactionsAsync(userId, transactionIds, ct);
        var deleted = new List<BankTransaction>(selected.Count);
        foreach (var transaction in selected)
        {
            if (await repository.DeleteTransactionAsync(userId, transaction.Id, ct))
            {
                deleted.Add(transaction);
            }
        }

        if (deleted.Count == 0 && selected.Count > 0)
        {
            throw new DomainException("Operacja nie istnieje.");
        }

        foreach (var imported in deleted.Where(t => t.ExternalId.Length > 0 && !t.IsManual).GroupBy(t => t.BankAccountId))
        {
            if (await repository.GetAccountAsync(imported.Key, ct) is { } account)
            {
                account.DeletedExternalIds = string.Join('\n', DeletedIds(account).Concat(imported.Select(t => t.ExternalId)).Distinct());
                await repository.UpsertAccountAsync(account, ct);
            }
        }

        await ReclassifyAsync(userId, ct); // para przelewu własnego mogła stracić drugą stronę
        return deleted.Count;
    }

    private static IEnumerable<string> DeletedIds(BankAccount account) =>
        (account.DeletedExternalIds ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Dlaczego operacja nie może dostać tego rodzaju (null - rozpoznawanie automatyczne); null - może.</summary>
    private static string? KindRefusal(BankTransaction transaction, BankTransactionKind? kind) =>
        kind is null && transaction.IsManual ? "Operacja wpisana ręcznie nie ma rozpoznawania z wyciągu - wybierz jej rodzaj."
        : kind == BankTransactionKind.Refund && transaction.Amount <= 0 ? "Zwrot zakupu to wpływ - wydatek nie może być zwrotem."
        : null;

    /// <summary>
    /// Rodzaj ustawiony ręcznie wielu operacjom naraz (zaznaczone w tabeli; null - z powrotem rozpoznawanie automatyczne). Operacje, do których
    /// rodzaj nie pasuje (jak przy jednej: zwrot zakupu przy wydatku, rozpoznawanie automatyczne przy wpisanej ręcznie), są pomijane.
    /// </summary>
    public async Task<BulkChange> SetKindAsync(Guid userId, IReadOnlyCollection<Guid> transactionIds, BankTransactionKind? kind, CancellationToken ct = default)
    {
        await EnsureCanModifyAsync(userId, ct);
        var selected = await OwnTransactionsAsync(userId, transactionIds, ct);
        var fitting = selected.Where(t => KindRefusal(t, kind) is null).ToList();
        if (fitting.Count > 0)
        {
            await repository.UpdateKindsAsync(fitting.ToDictionary(t => t.Id, t => (kind ?? t.Kind, kind is not null)), ct);
            await ReclassifyAsync(userId, ct); // rozpoznanie automatyczne, powiązania zwrotów z zakupami, pary przelewów własnych
        }

        return new BulkChange(fitting.Count, selected.Count - fitting.Count);
    }

    /// <summary>Ręczna zmiana rodzaju operacji; null - powrót do rozpoznawania automatycznego (nie dla operacji wpisanych ręcznie).</summary>
    public async Task SetKindAsync(Guid userId, Guid transactionId, BankTransactionKind? kind, CancellationToken ct = default)
    {
        await EnsureCanModifyAsync(userId, ct);
        var transaction = await OwnTransactionAsync(userId, transactionId, ct);
        if (KindRefusal(transaction, kind) is { } refusal)
        {
            throw new DomainException(refusal);
        }

        await repository.UpdateKindsAsync(new Dictionary<Guid, (BankTransactionKind, bool)> { [transaction.Id] = (kind ?? transaction.Kind, kind is not null) }, ct);
        if (kind is null || kind == BankTransactionKind.Refund || transaction.Kind == BankTransactionKind.Refund || transaction.RefundedAmount is not null)
        {
            await ReclassifyAsync(userId, ct); // automatyczne rozpoznanie albo powiązania zwrotu z zakupem
        }
        else
        {
            events.RaiseExpensesChanged(userId);
        }
    }

    /// <summary>
    /// Decyzja w podpowiedzi analizatora: przelew własny albo zostawienie rodzaju (wydatek / wpływ) - w obu przypadkach operacje
    /// przestają być podpowiadane.
    /// </summary>
    public async Task ConfirmAsync(Guid userId, IReadOnlyCollection<Guid> transactionIds, bool ownTransfer, CancellationToken ct = default)
    {
        await EnsureCanModifyAsync(userId, ct);
        var own = (await repository.GetTransactionsAsync(userId, ct)).Where(t => transactionIds.Contains(t.Id)).ToList();
        await repository.UpdateKindsAsync(own.ToDictionary(t => t.Id, t => (ownTransfer ? BankTransactionKind.Transfer : t.Kind, true)), ct);
        events.RaiseExpensesChanged(userId);
    }

    /// <summary>
    /// Wpływ to zwrot podanego zakupu (decyzja w podpowiedzi albo zakup wskazany ręcznie - u dowolnego sprzedawcy i na dowolnym koncie): nie jest
    /// wpływem, a zakup pomniejsza się o zwróconą kwotę, także częściowo (np. zwrot 90 z 100 po potrąceniu kosztów). Zwraca nadwyżkę zwrotów
    /// ponad kwotę zakupu (0 - zwrot się mieści): zakup pomniejsza się najwyżej do zera, a nadwyżka nie liczy się ani do wydatków, ani do wpływów.
    /// </summary>
    public async Task<decimal> ConfirmRefundAsync(Guid userId, Guid refundId, Guid purchaseId, CancellationToken ct = default)
    {
        await EnsureCanModifyAsync(userId, ct);
        var refund = await OwnTransactionAsync(userId, refundId, ct);
        var purchase = await OwnTransactionAsync(userId, purchaseId, ct);
        if (refund.Amount <= 0 || purchase.Amount >= 0 || refund.Currency != purchase.Currency)
        {
            throw new DomainException("Zwrot to wpływ w walucie zakupu, a zakup - wydatek.");
        }

        if (purchase.Kind != BankTransactionKind.Expense)
        {
            throw new DomainException($"Zwrot pomniejsza wydatek, a ta operacja ma rodzaj „{purchase.Kind.DisplayName()}” - zmień go najpierw na wydatek.");
        }

        if (purchase.Date > refund.Date)
        {
            throw new DomainException("Zakup musi być wcześniejszy niż zwrot (albo z tego samego dnia).");
        }

        await repository.UpdateKindsAsync(new Dictionary<Guid, (BankTransactionKind, bool)> { [refund.Id] = (BankTransactionKind.Refund, true) }, ct);
        await repository.UpdateRefundsAsync(new Dictionary<Guid, (Guid?, decimal?)> { [refund.Id] = (purchase.Id, null) }, ct);
        await ReclassifyAsync(userId, ct);

        // Część zwrotu ponad niezwróconą część zakupu po ponownym rozpoznaniu (najwyżej cały ten zwrot) - liczona tak samo jak „Niezwrócone”
        // w okienku wyboru zakupu, więc okienko zapowiada tę nadwyżkę.
        return Math.Max(0m, refund.Amount - BankRefundMatcher.Unrefunded(purchase, refund, await repository.GetTransactionsAsync(userId, ct)));
    }

    /// <summary>Kwota wydatku pokryta przez innych (np. oddana gotówką; null albo 0 - brak) i notatka.</summary>
    public async Task SetDetailsAsync(Guid userId, Guid transactionId, decimal? coveredAmount, string? note, CancellationToken ct = default)
    {
        await EnsureCanModifyAsync(userId, ct);
        var transaction = await OwnTransactionAsync(userId, transactionId, ct);
        var covered = coveredAmount is null or 0m ? null : coveredAmount;
        if (covered is not null)
        {
            if (transaction.Amount >= 0)
            {
                throw new DomainException("Kwotę pokrytą przez innych podaje się przy wydatkach.");
            }

            if (covered < 0 || covered > Math.Abs(transaction.Amount))
            {
                throw new DomainException($"Kwota pokryta przez innych musi mieścić się między 0 a kwotą wydatku ({Math.Abs(transaction.Amount):N2} {transaction.Currency}).");
            }
        }

        var text = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (text is { Length: > 500 })
        {
            throw new DomainException("Notatka może mieć najwyżej 500 znaków.");
        }

        await repository.UpdateDetailsAsync(transaction.Id, covered is { } c ? MoneyMath.Round2(c) : null, text, ct);
    }

    public Task<IReadOnlyList<BankRule>> GetRulesAsync(Guid userId, CancellationToken ct = default) => repository.GetRulesAsync(userId, ct);

    /// <summary>Zapamiętana decyzja (np. „to moje konto w Revolut”) - działa od razu i przy kolejnych importach; ta sama reguła się nie dubluje.</summary>
    public async Task<BankRule> SaveRuleAsync(Guid userId, Guid? ruleId, BankRuleInput input, CancellationToken ct = default)
    {
        await EnsureCanModifyAsync(userId, ct);
        var pattern = input.Pattern?.Trim() ?? "";
        if (input.Match == BankRuleMatch.CounterpartyAccount && BankTransactionClassifier.Digits(pattern).Length < 8)
        {
            throw new DomainException("Numer rachunku w regule to cały numer albo co najmniej 8 ostatnich cyfr.");
        }

        if (input.Match == BankRuleMatch.Text && BankTransactionClassifier.PatternLength(pattern) < 3)
        {
            throw new DomainException("Fragment opisu w regule musi mieć co najmniej 3 litery lub cyfry (poza znakami %).");
        }

        if (pattern.Length > 300 || input.Label?.Trim().Length > 200)
        {
            throw new DomainException("Wzorzec reguły może mieć najwyżej 300 znaków, a opis 200.");
        }

        var rules = await repository.GetRulesAsync(userId, ct);
        string Key(BankRuleMatch match, string value) => match == BankRuleMatch.CounterpartyAccount ? BankTransactionClassifier.Digits(value) : BankTransactionClassifier.Normalize(value);
        var rule = (ruleId is { } id ? rules.FirstOrDefault(r => r.Id == id) ?? throw new DomainException("Reguła nie istnieje.") : null)
                   ?? rules.FirstOrDefault(r => r.Match == input.Match && Key(r.Match, r.Pattern) == Key(input.Match, pattern))
                   ?? new BankRule { OwnerUserId = userId };
        (rule.Match, rule.Pattern, rule.Action, rule.Label) = (input.Match, pattern, input.Action, string.IsNullOrWhiteSpace(input.Label) ? null : input.Label.Trim());
        rule.CreatedAtUtc = clock.UtcNow; // najnowsza decyzja ma pierwszeństwo
        await repository.UpsertRuleAsync(rule, ct);
        await ReclassifyAsync(userId, ct);
        return rule;
    }

    public async Task DeleteRuleAsync(Guid userId, Guid ruleId, CancellationToken ct = default)
    {
        await EnsureCanModifyAsync(userId, ct);
        await repository.DeleteRuleAsync(userId, ruleId, ct);
        await ReclassifyAsync(userId, ct);
    }

    // ---------------------------------------------------------------- kategorie

    /// <summary>Kategorie wbudowane i własne użytkownika.</summary>
    public async Task<IReadOnlyList<BudgetCategory>> GetCategoriesAsync(Guid userId, CancellationToken ct = default) =>
        BudgetCategories.All(await repository.GetCategoriesAsync(userId, ct));

    public async Task<BankCategory> SaveCategoryAsync(Guid userId, Guid? categoryId, BankCategoryInput input, CancellationToken ct = default)
    {
        await EnsureCanModifyAsync(userId, ct);
        var name = input.Name?.Trim() ?? "";
        if (name.Length is < 2 or > 60)
        {
            throw new DomainException("Nazwa kategorii musi mieć od 2 do 60 znaków.");
        }

        var group = input.Kind == BankCategoryKind.Income ? BudgetCategories.IncomeGroup
            : BudgetCategories.Groups.Contains(input.Group) && input.Group != BudgetCategories.IncomeGroup ? input.Group : BudgetCategories.OwnGroup;
        var own = await repository.GetCategoriesAsync(userId, ct);
        var category = categoryId is { } id ? own.FirstOrDefault(c => c.Id == id) ?? throw new DomainException("Kategoria nie istnieje.")
            : new BankCategory { OwnerUserId = userId, CreatedAtUtc = clock.UtcNow };
        if (BudgetCategories.All(own).Any(c => c.Key != BudgetCategories.UserKey(category.Id) && c.Kind == input.Kind
                                               && string.Equals(c.Name, name, StringComparison.CurrentCultureIgnoreCase)))
        {
            throw new DomainException($"Kategoria „{name}” już jest.");
        }

        (category.Name, category.Group, category.Kind) = (name, group, input.Kind);
        await repository.UpsertCategoryAsync(category, ct);
        await ReclassifyAsync(userId, ct);
        return category;
    }

    /// <summary>Usuwa własną kategorię: jej operacje wracają do kategorii automatycznych, jej reguły znikają.</summary>
    public async Task DeleteCategoryAsync(Guid userId, Guid categoryId, CancellationToken ct = default)
    {
        await EnsureCanModifyAsync(userId, ct);
        var key = BudgetCategories.UserKey(categoryId);
        var assigned = (await repository.GetTransactionsAsync(userId, ct)).Where(t => t.CategoryKey == key).ToDictionary(t => t.Id, _ => ((string?)null, false));
        if (assigned.Count > 0)
        {
            await repository.UpdateCategoriesAsync(assigned, ct);
        }

        foreach (var rule in (await repository.GetCategoryRulesAsync(userId, ct)).Where(r => r.CategoryKey == key))
        {
            await repository.DeleteCategoryRuleAsync(userId, rule.Id, ct);
        }

        await repository.DeleteCategoryAsync(userId, categoryId, ct);
        await ReclassifyAsync(userId, ct);
    }

    /// <summary>
    /// Kategoria ustawiona ręcznie wielu operacjom naraz (zaznaczone w tabeli; null - z powrotem automatycznie) - bez reguły dla podobnych
    /// operacji: wybór dotyczy dokładnie zaznaczonych. Operacje, do których kategoria nie pasuje (kategoria wydatków przy wpływie
    /// i odwrotnie), są pomijane.
    /// </summary>
    public async Task<BulkChange> AssignCategoryAsync(Guid userId, IReadOnlyCollection<Guid> transactionIds, string? categoryKey, CancellationToken ct = default)
    {
        await EnsureCanModifyAsync(userId, ct);
        var selected = await OwnTransactionsAsync(userId, transactionIds, ct);
        var key = string.IsNullOrWhiteSpace(categoryKey) ? null : categoryKey;
        var fitting = selected;
        if (key is not null)
        {
            var category = (await GetCategoriesAsync(userId, ct)).FirstOrDefault(c => c.Key == key) ?? throw new DomainException("Kategoria nie istnieje.");
            fitting = selected.Where(t => BudgetCategories.Fits(category, t)).ToList();
        }

        if (fitting.Count > 0)
        {
            await repository.UpdateCategoriesAsync(fitting.ToDictionary(t => t.Id, _ => (key, key is not null)), ct);
            await ReclassifyAsync(userId, ct);
        }

        return new BulkChange(fitting.Count, selected.Count - fitting.Count);
    }

    /// <summary>
    /// Kategoria operacji ustawiona ręcznie (null - z powrotem automatycznie). Z <paramref name="similar"/> powstaje reguła dla podobnych
    /// operacji - według podanego wzorca albo wyznaczonego z operacji (rachunek kontrahenta albo nazwa sprzedawcy, np. „allegro”) - i od razu
    /// obejmuje operacje bez kategorii ustawionej ręcznie, także z kolejnych importów.
    /// </summary>
    public async Task<CategoryAssignment> AssignCategoryAsync(Guid userId, Guid transactionId, string? categoryKey, bool similar = true,
        BankRuleMatch? match = null, string? pattern = null, CancellationToken ct = default)
    {
        await EnsureCanModifyAsync(userId, ct);
        var transaction = await OwnTransactionAsync(userId, transactionId, ct);
        var key = string.IsNullOrWhiteSpace(categoryKey) ? null : categoryKey;
        if (key is not null)
        {
            var category = (await GetCategoriesAsync(userId, ct)).FirstOrDefault(c => c.Key == key) ?? throw new DomainException("Kategoria nie istnieje.");
            if (!BudgetCategories.Fits(category, transaction))
            {
                throw new DomainException("Kategorie wydatków pasują do obciążeń, a kategorie wpływów - do uznań.");
            }
        }

        // Reguła sprawdzona przed zapisem kategorii - błędny wzorzec nie zostawia operacji z nową kategorią bez reguły i bez ponownego
        // rozpoznania pozostałych; wzorzec wyznaczony z operacji, który nie nadaje się na regułę - sama kategoria operacji.
        BankCategoryRuleInput? ruleInput = null;
        if (key is not null && similar && match is { } m && !string.IsNullOrWhiteSpace(pattern))
        {
            ruleInput = new BankCategoryRuleInput(m, pattern.Trim(), key);
            if (RuleProblem(ruleInput) is { } problem)
            {
                throw new DomainException(problem);
            }
        }
        else if (key is not null && similar && BankCategorizer.SimilarPattern(transaction) is { } derived
                 && RuleProblem(new BankCategoryRuleInput(derived.Match, derived.Pattern, key)) is null)
        {
            ruleInput = new BankCategoryRuleInput(derived.Match, derived.Pattern, key);
        }

        await repository.UpdateCategoriesAsync(new Dictionary<Guid, (string?, bool)> { [transaction.Id] = (key, key is not null) }, ct);
        var rule = ruleInput is null ? null : await UpsertCategoryRuleAsync(userId, null, ruleInput, ct);

        await ReclassifyAsync(userId, ct);
        var count = rule is null ? 0
            : (await repository.GetTransactionsAsync(userId, ct)).Count(t => t.Id != transaction.Id && t.CategoryKey == key && !t.CategorySetByUser && rule.Matches(t));
        return new CategoryAssignment(rule, count);
    }

    public Task<IReadOnlyList<BankCategoryRule>> GetCategoryRulesAsync(Guid userId, CancellationToken ct = default) => repository.GetCategoryRulesAsync(userId, ct);

    public async Task<BankCategoryRule> SaveCategoryRuleAsync(Guid userId, Guid? ruleId, BankCategoryRuleInput input, CancellationToken ct = default)
    {
        await EnsureCanModifyAsync(userId, ct);
        if ((await GetCategoriesAsync(userId, ct)).All(c => c.Key != input.CategoryKey))
        {
            throw new DomainException("Wybierz kategorię reguły.");
        }

        var rule = await UpsertCategoryRuleAsync(userId, ruleId, input, ct);
        await ReclassifyAsync(userId, ct);
        return rule;
    }

    public async Task DeleteCategoryRuleAsync(Guid userId, Guid ruleId, CancellationToken ct = default)
    {
        await EnsureCanModifyAsync(userId, ct);
        await repository.DeleteCategoryRuleAsync(userId, ruleId, ct);
        await ReclassifyAsync(userId, ct);
    }

    /// <summary>Reguła kategorii bez dublowania: ten sam wzorzec zmienia kategorię istniejącej reguły (najnowsza decyzja ma pierwszeństwo).</summary>
    private async Task<BankCategoryRule> UpsertCategoryRuleAsync(Guid userId, Guid? ruleId, BankCategoryRuleInput input, CancellationToken ct)
    {
        if (RuleProblem(input) is { } problem)
        {
            throw new DomainException(problem);
        }

        var pattern = input.Pattern.Trim();
        var rules = await repository.GetCategoryRulesAsync(userId, ct);
        string Key(BankRuleMatch match, string value) => match == BankRuleMatch.CounterpartyAccount ? BankTransactionClassifier.Digits(value) : BankTransactionClassifier.Normalize(value);
        var rule = (ruleId is { } id ? rules.FirstOrDefault(r => r.Id == id) ?? throw new DomainException("Reguła nie istnieje.") : null)
                   ?? rules.FirstOrDefault(r => r.Match == input.Match && Key(r.Match, r.Pattern) == Key(input.Match, pattern))
                   ?? new BankCategoryRule { OwnerUserId = userId };
        (rule.Match, rule.Pattern, rule.CategoryKey, rule.CreatedAtUtc) = (input.Match, pattern, input.CategoryKey, clock.UtcNow);
        await repository.UpsertCategoryRuleAsync(rule, ct);
        return rule;
    }

    /// <summary>Dlaczego wzorzec nie nadaje się na regułę kategorii; null - nadaje się.</summary>
    private static string? RuleProblem(BankCategoryRuleInput input)
    {
        var pattern = input.Pattern?.Trim() ?? "";
        return input.Match == BankRuleMatch.CounterpartyAccount && BankTransactionClassifier.Digits(pattern).Length < 8
            ? "Numer rachunku w regule to cały numer albo co najmniej 8 ostatnich cyfr."
            : input.Match == BankRuleMatch.Text && BankTransactionClassifier.PatternLength(pattern) < 3
                ? "Słowo z opisu w regule musi mieć co najmniej 3 litery lub cyfry (poza znakami %)."
                : pattern.Length > 300 ? "Wzorzec reguły może mieć najwyżej 300 znaków." : null;
    }

    public async Task<BudgetCategoryFilter> GetCategoryFilterAsync(Guid userId, CancellationToken ct = default) =>
        await settings.GetUserSettingAsync(userId, SettingKeys.BankCategoryFilter, ct) is { Length: > 0 } json
            ? JsonSerializer.Deserialize<BudgetCategoryFilter>(json) ?? BudgetCategoryFilter.All
            : BudgetCategoryFilter.All;

    /// <summary>Kategorie, które nie liczą się do sum w podsumowaniu (i do średniej przenoszonej do zasady 3%).</summary>
    public async Task SetCategoryFilterAsync(Guid userId, BudgetCategoryFilter filter, CancellationToken ct = default)
    {
        await EnsureCanModifyAsync(userId, ct);
        var clean = new BudgetCategoryFilter(filter.ExcludedExpenses.Distinct().ToList(), filter.ExcludedIncome.Distinct().ToList());
        await settings.SetUserSettingAsync(userId, SettingKeys.BankCategoryFilter, JsonSerializer.Serialize(clean), ct);
    }

    /// <summary>Podpowiedzi analizatora: operacje, które mogą być przelewami własnymi, ale wymagają decyzji użytkownika.</summary>
    public async Task<IReadOnlyList<BankSuggestion>> GetSuggestionsAsync(Guid userId, CancellationToken ct = default) =>
        await GetSuggestionsAsync(userId, await repository.GetTransactionsAsync(userId, ct), ct);

    /// <summary>Podpowiedzi z operacji użytkownika wczytanych już przez wywołującego (<see cref="GetTransactionsAsync"/>) - strona wydatków czyta je raz.</summary>
    public async Task<IReadOnlyList<BankSuggestion>> GetSuggestionsAsync(Guid userId, IReadOnlyList<BankTransaction> all, CancellationToken ct = default)
    {
        if (all.Count == 0)
        {
            return [];
        }

        var accounts = await repository.GetAccountsAsync(userId, ct);
        var user = await users.GetByIdAsync(userId, ct);
        var refunds = BankRefundMatcher.Suggest(all);
        var inRefunds = refunds.SelectMany(s => s.TransactionIds).ToHashSet();
        return refunds.Concat(BankTransferAnalyzer.Analyze(all, accounts.ToDictionary(a => a.Id, a => a.AccountNumber), await repository.GetRulesAsync(userId, ct),
            [user?.DisplayName]).Where(s => !s.TransactionIds.Any(inRefunds.Contains))).ToList();
    }

    /// <summary>
    /// Przeliczenie przy wejściu na stronę wydatków - tylko gdy od ostatniego zmieniły się dane portfela (wpłaty na rachunki inwestycyjne i ich
    /// numery łączą się z przelewami z wyciągów) albo aplikacja wystartowała od nowa (nowsze rozpoznawanie dla operacji zaimportowanych wcześniej);
    /// zmiany w wydatkach przeliczają operacje od razu przy zapisie. Przy zamkniętych kluczach właściciela pominięte (dane i tak są nieczytelne).
    /// </summary>
    public Task ReclassifyIfNeededAsync(Guid userId, CancellationToken ct = default) =>
        keyStore.IsEnabled(userId) && !keyStore.IsUnlocked(userId) || reclassification.IsCurrent(userId, events.DataVersion)
            ? Task.CompletedTask
            : ReclassifyAsync(userId, ct);

    /// <summary>Ponowne rozpoznanie przelewów własnych - po imporcie, zmianie kont, numerów rachunków albo reguł.</summary>
    public async Task ReclassifyAsync(Guid userId, CancellationToken ct = default)
    {
        keyStore.EnsureOpen(userId); // na wartościach neutralnych (kwoty 0, puste opisy) rozpoznanie skasowałoby ręczne powiązania zwrotów
        var version = events.DataVersion; // zmiana danych portfela w trakcie - kolejne wejście na stronę przeliczy jeszcze raz
        var all = await repository.GetTransactionsAsync(userId, ct);
        if (all.Count == 0)
        {
            reclassification.Mark(userId, version);
            events.RaiseExpensesChanged(userId);
            return;
        }

        var before = all.ToDictionary(t => t.Id, t => (t.Kind, t.KindSetByUser, t.RefundOfId, t.RefundedAmount));

        // Operacja wpisana ręcznie ma rodzaj zawsze ustawiony ręcznie (nie ma jej w wyciągu). Wersja z 4-5.11.2026 pozwalała ustawić jej „Auto” -
        // wtedy rozpoznawała się i łączyła w pary jak operacja z wyciągu, a lista rodzajów nie miała dla niej pasującej opcji. Obecny rodzaj
        // zostaje jako ustawiony ręcznie - jednorazowa poprawa danych tutaj, a nie przy starcie, bo znacznik operacji ręcznej jest w zaszyfrowanym odcisku.
        foreach (var t in all.Where(t => t.IsManual && !t.KindSetByUser))
        {
            t.KindSetByUser = true;
        }

        var bankAccounts = await repository.GetAccountsAsync(userId, ct);
        var investment = await brokerAccounts.GetByOwnerAsync(userId, ct);
        var flows = (await transactions.GetByBrokerAccountsAsync(investment.Select(a => a.Id).ToList(), ct))
            .Where(t => t.Type is TransactionType.Deposit or TransactionType.Withdrawal && Currencies.IsPln(t.Currency))
            .Select(t => new InvestmentFlow(t.TradeDate, t.Type == TransactionType.Deposit ? t.GrossAmount : -t.GrossAmount))
            .ToList();
        BankTransactionClassifier.Classify(all, bankAccounts.ToDictionary(a => a.Id, a => a.AccountNumber),
            investment.Select(a => a.AccountNumber), flows, await repository.GetRulesAsync(userId, ct), bankAccounts.ToDictionary(a => a.Id, a => a.Bank));
        BankRefundMatcher.Link(all); // zwroty zakupów - po rodzajach (zwrot to wpływ bez decyzji użytkownika)
        var changed = all.Where(t => t.Kind != before[t.Id].Kind || t.KindSetByUser != before[t.Id].KindSetByUser).ToDictionary(t => t.Id, t => (t.Kind, t.KindSetByUser));
        if (changed.Count > 0)
        {
            await repository.UpdateKindsAsync(changed, ct);
        }

        var refunds = all.Where(t => t.RefundOfId != before[t.Id].RefundOfId || t.RefundedAmount != before[t.Id].RefundedAmount)
            .ToDictionary(t => t.Id, t => (t.RefundOfId, t.RefundedAmount));
        if (refunds.Count > 0)
        {
            await repository.UpdateRefundsAsync(refunds, ct);
        }

        // Kategorie automatyczne (bez ustawionych ręcznie): reguły kategorii, kategoria banku, znani sprzedawcy.
        var categoriesBefore = all.ToDictionary(t => t.Id, t => t.CategoryKey);
        BankCategorizer.Categorize(all, await repository.GetCategoryRulesAsync(userId, ct), await GetCategoriesAsync(userId, ct));
        var recategorized = all.Where(t => t.CategoryKey != categoriesBefore[t.Id]).ToDictionary(t => t.Id, t => (t.CategoryKey, t.CategorySetByUser));
        if (recategorized.Count > 0)
        {
            await repository.UpdateCategoriesAsync(recategorized, ct);
        }

        reclassification.Mark(userId, version);
        events.RaiseExpensesChanged(userId); // podpowiedzi „Do sprawdzenia” mogły się zmienić
    }

    /// <summary>Podsumowanie - sumy i średnie tylko z kategorii, które liczą się według filtra użytkownika.</summary>
    public async Task<BankSummary> GetSummaryAsync(Guid userId, CancellationToken ct = default) =>
        await GetSummaryAsync(userId, await repository.GetTransactionsAsync(userId, ct), ct);

    /// <summary>Podsumowanie z operacji użytkownika wczytanych już przez wywołującego (<see cref="GetTransactionsAsync"/>).</summary>
    public async Task<BankSummary> GetSummaryAsync(Guid userId, IReadOnlyList<BankTransaction> all, CancellationToken ct = default)
    {
        var filter = await GetCategoryFilterAsync(userId, ct);
        var months = BudgetCalculator.Monthly(all, filter.IsActive ? filter.Counts : null);
        return new BankSummary(months, BudgetCalculator.Yearly(months), BudgetCalculator.LastTwelveMonths(months, clock.Today), all.Count);
    }

    /// <summary>Średnie miesięczne wydatki z roku jako podstawa zasady 3% / 4% (Wskaźniki → Zasada 3%).</summary>
    public async Task UseForWithdrawalRuleAsync(Guid userId, int year, decimal monthlyExpenses, CancellationToken ct = default) =>
        await settings.SetExpensePlanAsync(userId, new ExpensePlan(year, MoneyMath.Round2(monthlyExpenses)), clock.Today.Year, ct);

    /// <summary>Bank i format do wyświetlenia (bez powtarzania nazwy banku, gdy format ją zawiera).</summary>
    public static string FormatName(BankStatementParseResult parsed) =>
        parsed.Format.StartsWith(parsed.DetectedBank.DisplayName(), StringComparison.Ordinal) || parsed.DetectedBank == BankKind.Other
            ? parsed.Format
            : $"{parsed.DetectedBank.DisplayName()} · {parsed.Format}";

    /// <summary>Rachunek z plików importu: klucz (oznaczenie z pliku albo numer pliku bez oznaczeń), nazwa nowego konta i jego operacje.</summary>
    private sealed record Source(string Key, string? AccountKey, string Name, int FileIndex, List<(int FileIndex, ParsedBankRow Row)> Rows);

    /// <summary>
    /// Rachunki z plików: wiersze z oznaczeniem rachunku (plik kilku kont, MT940) łączą się między plikami - np. wyciągi miesięczne tego
    /// samego konta; plik bez oznaczeń to osobny rachunek (klucz z treści pliku, nie z jego miejsca na liście).
    /// </summary>
    private static List<Source> Sources(IReadOnlyList<BankFilePreview> files)
    {
        var result = new Dictionary<string, Source>();
        foreach (var file in files)
        {
            foreach (var row in file.Parsed.Rows)
            {
                var accountKey = string.IsNullOrWhiteSpace(row.AccountKey) ? null : row.AccountKey;
                var key = accountKey ?? file.Key;
                if (!result.TryGetValue(key, out var source))
                {
                    result[key] = source = new Source(key, accountKey, accountKey ?? Path.GetFileNameWithoutExtension(file.Name), file.Index, []);
                }

                source.Rows.Add((file.Index, row));
            }
        }

        return result.Values.ToList();
    }

    /// <summary>Odczyt pliku; nierozpoznane kolumny - według przypisania zapisanego przy koncie (najpierw przy wskazanych kontach).</summary>
    private BankFilePreview ParseFile(BankImportFile file, int index, IReadOnlyList<BankAccount> accounts, IReadOnlyCollection<Guid> preferred)
    {
        var parsed = parser.Parse(file.Content, file.Name, file.Layout);
        var key = "#" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file.Content))[..12].ToLowerInvariant();
        if (file.Layout is null && parsed.Rows.Count == 0 && parsed.Headers.Count > 0)
        {
            foreach (var account in accounts.Where(a => a.ImportLayoutJson is not null).OrderBy(a => preferred.Contains(a.Id) ? 0 : 1))
            {
                if (JsonSerializer.Deserialize<BankCsvLayout>(account.ImportLayoutJson!) is { } saved && parser.Parse(file.Content, file.Name, saved) is { Rows.Count: > 0 } again)
                {
                    return new BankFilePreview(index, file.Name, key, again, account.Id);
                }
            }
        }

        return new BankFilePreview(index, file.Name, key, parsed);
    }

    /// <summary>Oznaczenie rachunku z pliku wygląda na pełny numer (IBAN/NRB), a nie na skrót typu „1111 ... 2222”.</summary>
    /// <summary>Ten sam numer rachunku (same cyfry - bez spacji i prefiksu kraju; numer krótszy niż 16 cyfr się nie liczy).</summary>
    private static bool SameAccountNumber(string? saved, string key)
    {
        var (a, b) = (BankTransactionClassifier.Digits(saved), BankTransactionClassifier.Digits(key));
        return a.Length >= 16 && b.Length >= 16 && (a.EndsWith(b, StringComparison.Ordinal) || b.EndsWith(a, StringComparison.Ordinal));
    }

    private static bool LooksLikeAccountNumber(string key)
    {
        var compact = key.Replace(" ", "", StringComparison.Ordinal).TrimStart('/');
        var digits = BankTransactionClassifier.Digits(compact).Length;
        return !key.Contains("...", StringComparison.Ordinal) && !key.Contains('…', StringComparison.Ordinal) && digits >= 16 && digits >= compact.Length - 4;
    }

    private async Task<BankAccount> OwnAccountAsync(Guid userId, Guid accountId, CancellationToken ct) =>
        await repository.GetAccountAsync(accountId, ct) is { } account && account.OwnerUserId == userId
            ? account
            : throw new AccessDeniedException("Konto bankowe nie istnieje albo należy do innego użytkownika.");

    private async Task<BankTransaction> OwnTransactionAsync(Guid userId, Guid transactionId, CancellationToken ct) =>
        (await repository.GetTransactionsAsync(userId, ct)).FirstOrDefault(t => t.Id == transactionId) ?? throw new DomainException("Operacja nie istnieje.");

    /// <summary>Operacje użytkownika o podanych identyfikatorach (każda raz); brak którejś - <see cref="DomainException"/>.</summary>
    private async Task<List<BankTransaction>> OwnTransactionsAsync(Guid userId, IReadOnlyCollection<Guid> transactionIds, CancellationToken ct)
    {
        var own = (await repository.GetTransactionsAsync(userId, ct)).ToDictionary(t => t.Id);
        return transactionIds.Distinct().Select(id => own.GetValueOrDefault(id) ?? throw new DomainException("Operacja nie istnieje.")).ToList();
    }

    private static void EnsureFiles(IReadOnlyList<BankImportFile> files)
    {
        if (files.Count == 0 || files.Count > MaxFiles)
        {
            throw new DomainException($"Wybierz od 1 do {MaxFiles} plików wyciągów.");
        }

        foreach (var file in files)
        {
            if (file.Content.Length == 0 || file.Content.Length > MaxFileBytes)
            {
                throw new DomainException($"Plik {file.Name} musi mieć od 1 bajta do {MaxFileBytes / 1024 / 1024} MB.");
            }
        }
    }

    private static string? Limit(string? value, int length) => value is null ? null : value.Length > length ? value[..length] : value;

    /// <summary>Ta sama operacja na koncie bez względu na opis i kontrahenta: dzień, kwota i waluta.</summary>
    private static (DateOnly Date, decimal Amount, string Currency) SameOperation(DateOnly date, decimal amount, string currency) =>
        (date, amount, Currencies.Normalize(currency));

    /// <summary>Zajmuje jedną z niezajętych zapisanych operacji; false - takiej już nie ma.</summary>
    private static bool Take<TKey>(Dictionary<TKey, int> unclaimed, TKey key) where TKey : notnull
    {
        if (unclaimed.GetValueOrDefault(key) <= 0)
        {
            return false;
        }

        unclaimed[key]--;
        return true;
    }

    private static string Fingerprint(string text) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..32].ToLowerInvariant();
}
