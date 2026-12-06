using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.NetWorth;
using FinTeczka.Domain.RedFolder;
using FinTeczka.Domain.Tax;

namespace FinTeczka.Application.Services;

/// <param name="Beneficiaries">Osoby wskazane w instytucji na wypadek śmierci (okno rachunku) - np. przy IKE, IKZE, PPK i PPE.</param>
public sealed record RedFolderAccountSection(
    string Name,
    string Broker,
    string Wrapper,
    string? AccountNumber,
    string? Contact,
    decimal TotalPln,
    IReadOnlyList<CashBalanceView> Cash,
    IReadOnlyList<HoldingView> Holdings,
    string? Beneficiaries = null);

/// <summary>Subskrypcja albo inne stałe obciążenie w teczce - co bliscy mają wypowiedzieć.</summary>
/// <param name="Account">Konto obciążane; „—” - usługa spoza kont w programie.</param>
/// <param name="Cadence">Rytm słownie („co miesiąc”).</param>
/// <param name="LastDate">Dzień ostatniego obciążenia z operacji konta; null - pozycja wpisana ręcznie.</param>
/// <param name="MonthlyPln">Średnio na miesiąc w złotych; null - bez kwoty w złotych.</param>
/// <param name="Note">Notatka właściciela dla bliskich (np. jak wypowiedzieć usługę).</param>
public sealed record RedFolderRecurringCharge(string Name, string Account, string Cadence, decimal LastAmount, string Currency, DateOnly? LastDate, decimal? MonthlyPln,
    string? Note = null);

/// <param name="Holder">Dla kogo są obligacje poza portfelem (np. „Dziecko X”) - nie pieniądze właściciela, poza sumą inwestycji; null - właściciela.</param>
public sealed record RedFolderBondLine(string Series, string Account, decimal Quantity, DateTime PurchaseDate, DateOnly? Maturity, decimal ValuePln,
    string? Holder = null);

public sealed record RedFolderChecklistItem(RedFolderCategory Category, bool Done, string Hint);

/// <summary>Instytucja w teczce (B6): kontakt i informacje dla bliskich wpisane raz oraz jej konta, rachunki i kredyty z teczki.</summary>
public sealed record RedFolderInstitution(string Name, string Kind, string? Contact, string? Website, string? Note, IReadOnlyList<string> Items);

public sealed record RedFolderReport
{
    public required string OwnerName { get; init; }
    public DateTime GeneratedAtLocal { get; init; }
    /// <summary>Dzień raportu - względem niego lokata we wpisie konta trwa albo ma miniony termin.</summary>
    public DateOnly Today => DateOnly.FromDateTime(GeneratedAtLocal);
    public decimal InvestmentsPln { get; init; }
    public decimal OtherAssetsPln { get; init; }
    public decimal LiabilitiesPln { get; init; }
    public decimal NetWorthPln => InvestmentsPln + OtherAssetsPln - LiabilitiesPln;
    /// <summary>Wpisy w walucie bez kursu NBP - pominięte w sumach majątku (nie dodane jako złotówki).</summary>
    public IReadOnlyList<string> AmountsWithoutRate { get; init; } = [];
    public IReadOnlyList<RedFolderAccountSection> Accounts { get; init; } = [];
    /// <summary>Instytucje z kontami, rachunkami i kredytami z teczki - jedna pozycja na bank albo dom maklerski.</summary>
    public IReadOnlyList<RedFolderInstitution> Institutions { get; init; } = [];
    public IReadOnlyList<RedFolderBondLine> Bonds { get; init; } = [];
    public IReadOnlyDictionary<RedFolderCategory, IReadOnlyList<RedFolderEntry>> Entries { get; init; } = new Dictionary<RedFolderCategory, IReadOnlyList<RedFolderEntry>>();
    public IReadOnlyList<RedFolderChecklistItem> Checklist { get; init; } = [];
    public decimal? TaxDueThisYearPln { get; init; }
    public int TaxYear { get; init; }
    public IReadOnlyList<string> FirstSteps { get; init; } = [];
    /// <summary>Gdzie zgłosić zgon - urzędy i instytucje z terminami (<see cref="RedFolderNotices"/>).</summary>
    public IReadOnlyList<RedFolderNotice> Notices { get; init; } = [];
    /// <summary>
    /// Subskrypcje i stałe obciążenia z Wydatków (lista właściciela, a gdy jej nie prowadzi - wykryte samoczynnie) - tylko u właściciela
    /// (klucze wydatków), także w PDF dla bliskich.
    /// </summary>
    public IReadOnlyList<RedFolderRecurringCharge> RecurringCharges { get; init; } = [];
    /// <summary>Suma kolumny „Miesięcznie” subskrypcji; null - żadna pozycja nie ma kwoty w złotych, więc wiersza sumy nie ma.</summary>
    public decimal? RecurringMonthlyPln => RecurringCharges.Any(c => c.MonthlyPln is not null) ? RecurringCharges.Sum(c => c.MonthlyPln ?? 0m) : null;
    /// <summary>
    /// Opis wiersza sumy subskrypcji na stronie i w PDF: mówi, ilu pozycji suma nie obejmuje (obciążenie w walucie obcej bez kwoty w złotych) -
    /// inaczej bliscy braliby ją za wszystkie stałe obciążenia.
    /// </summary>
    public string RecurringTotalLabel => RecurringCharges.Count(c => c.MonthlyPln is null) is > 0 and var skipped
        ? $"Razem miesięcznie (bez {skipped} pozycji w walucie obcej)"
        : "Razem miesięcznie";

    /// <summary>Teczka próbna: wszystkie sekcje bez danych, z wyraźnym oznaczeniem próby (sumy jako kreski).</summary>
    public bool IsTest { get; init; }
}

/// <summary>Renderowanie raportu "czerwonej teczki" do PDF (implementacja: własny generator PDF).</summary>
public interface IRedFolderPdfRenderer
{
    /// <param name="password">Hasło otwarcia pliku (AES-256) - null: plik bez hasła.</param>
    byte[] Render(RedFolderReport report, string? password = null);
}

/// <summary>Informacje dla bliskich o koncie bankowym - sekcja „Dla bliskich” w oknie konta.</summary>
/// <param name="Amount">Orientacyjna kwota na koncie wpisana ręcznie; pomijana, gdy konto liczy się do majątku - wtedy kwotą jest jego saldo.</param>
public sealed record BankFolderDetails(string? Beneficiaries, string? ContactPerson = null, string? Phone = null, string? Email = null, string? Website = null,
    string? Location = null, string? Notes = null, decimal? Amount = null);

/// <summary>
/// "Czerwona teczka" - komplet informacji o finansach dla bliskich: konta i ich zawartość (z systemu),
/// pozostałe aktywa, zobowiązania, polisy, kontakty, dokumenty i instrukcje (wpisy użytkownika).
/// </summary>
public sealed class RedFolderService(
    IRedFolderRepository entries,
    IBankRepository bankAccounts,
    IEstateRepository estates,
    BankService bank,
    NetWorthService netWorth,
    Security.UserKeyStore keyStore,
    IUserRepository users,
    AccessService access,
    PortfolioService portfolio,
    InstitutionService institutions,
    BondService bonds,
    ICurrentYearTaxProvider currentYearTax,
    FxService fx,
    RecurringChargeService recurringCharges,
    IRedFolderPdfRenderer pdf,
    AppEvents events,
    IAppClock clock)
{
    private static readonly RedFolderCategory[] Recommended =
    [
        RedFolderCategory.BankAccount, RedFolderCategory.Insurance, RedFolderCategory.Pension, RedFolderCategory.Work, RedFolderCategory.Document,
        RedFolderCategory.Contact, RedFolderCategory.DigitalAccess, RedFolderCategory.Instruction,
    ];

    public async Task<IReadOnlyList<RedFolderEntry>> GetEntriesAsync(Guid viewerId, Guid ownerId, CancellationToken ct = default)
    {
        if (!await access.CanViewRedFolderAsync(viewerId, ownerId, ct))
        {
            throw new AccessDeniedException("Czerwona teczka nie została Ci udostępniona.");
        }

        return (await entries.GetByOwnerAsync(ownerId, ct)).OrderBy(e => e.Category.Order()).ThenBy(e => e.SortOrder).ThenBy(e => e.Title).ToList();
    }

    public async Task SaveAsync(Guid userId, RedFolderEntry entry, CancellationToken ct = default)
    {
        await access.EnsureCanModifyAsync(userId, ct);
        if (string.IsNullOrWhiteSpace(entry.Title))
        {
            throw new DomainException("Podaj tytuł wpisu.");
        }

        entry.UpdatedAtUtc = clock.UtcNow;
        var existing = await entries.GetByIdAsync(entry.Id, ct);
        if (existing is null)
        {
            entry.OwnerUserId = userId;
            entry.BankAccountId = null; // powiązanie z kontem tylko przez AddBankAccountAsync
            (entry.EstateId, entry.LoanId, entry.MovableId, entry.Facts) = (null, null, null, null); // wpisy nieruchomości, kredytów i ruchomości z programu powstają same (RefreshLinkedEntriesAsync)
            await entries.AddAsync(entry, ct);
        }
        else
        {
            if (existing.OwnerUserId != userId)
            {
                throw new AccessDeniedException();
            }

            entry.OwnerUserId = userId;
            // Wpis konta z listy kont zostaje rachunkiem bankowym, a numer, waluta, lokaty i saldo z Majątku pochodzą z konta - formularz ich nie zmienia.
            entry.BankAccountId = existing.BankAccountId;
            (entry.Deposits, entry.AmountAsOf) = (existing.Deposits, existing.AmountAsOf);
            // Wpis nieruchomości albo ruchomości z programu: nazwa, wartość i szczegóły idą za nią - formularz zmienia tylko informacje dla bliskich.
            (entry.EstateId, entry.LoanId, entry.MovableId, entry.Facts) = (existing.EstateId, existing.LoanId, existing.MovableId, existing.Facts);
            if (existing.EstateId is not null || existing.MovableId is not null)
            {
                (entry.Category, entry.Title, entry.Identifier, entry.Amount, entry.Currency) =
                    (existing.Category, existing.Title, existing.Identifier, existing.Amount, existing.Currency);
            }

            // Wpis kredytu z Majątku: nazwa, kredytodawca i kapitał do spłaty idą za kredytem - numer umowy i informacje dla bliskich są z formularza.
            if (existing.LoanId is not null)
            {
                (entry.Category, entry.Title, entry.Institution, entry.Amount, entry.Currency, entry.AmountAsOf) =
                    (existing.Category, existing.Title, existing.Institution, existing.Amount, existing.Currency, existing.AmountAsOf);
            }

            if (entry.BankAccountId is { } bankAccountId && await bankAccounts.GetAccountAsync(bankAccountId, ct) is { } account)
            {
                entry.Category = RedFolderCategory.BankAccount;
                entry.SyncWith(account);
            }

            await entries.UpdateAsync(entry, ct);
        }

        events.RaisePortfolioChanged(userId);
    }

    /// <summary>Konta z listy kont bankowych, które są w czerwonej teczce właściciela.</summary>
    public async Task<IReadOnlySet<Guid>> GetBankAccountsInFolderAsync(Guid userId, CancellationToken ct = default) =>
        (await entries.GetByOwnerAsync(userId, ct)).Where(e => e.BankAccountId is not null).Select(e => e.BankAccountId!.Value).ToHashSet();

    /// <summary>Dodaje konto z listy kont bankowych do teczki jako rachunek - nazwa, bank, numer i waluta z konta; informacje dla bliskich dopisuje się w oknie konta.</summary>
    public async Task<RedFolderEntry> AddBankAccountAsync(Guid userId, Guid bankAccountId, CancellationToken ct = default)
    {
        await access.EnsureCanModifyAsync(userId, ct);
        var account = await bankAccounts.GetAccountAsync(bankAccountId, ct);
        if (account is null || account.OwnerUserId != userId)
        {
            throw new AccessDeniedException();
        }

        if (account.Bank == BankKind.Cash)
        {
            throw new DomainException($"{account.Name} to gotówka, nie rachunek bankowy - gotówkę w domu opisz w teczce osobnym wpisem.");
        }

        var own = await entries.GetByOwnerAsync(userId, ct);
        if (own.FirstOrDefault(e => e.BankAccountId == bankAccountId) is { } existing)
        {
            return existing;
        }

        var entry = RedFolderEntry.ForBankAccount(account);
        entry.SortOrder = own.Where(e => e.Category == RedFolderCategory.BankAccount).Select(e => e.SortOrder + 1).DefaultIfEmpty(0).Max();
        entry.UpdatedAtUtc = clock.UtcNow;
        await entries.AddAsync(entry, ct);
        await RefreshBankEntriesAsync(userId, ct); // lokaty i saldo z Majątku od razu we wpisie
        events.RaisePortfolioChanged(userId);
        return await entries.GetByIdAsync(entry.Id, ct) ?? entry;
    }

    /// <summary>
    /// Wpisy kont bankowych idą za danymi właściciela: lokaty spod konta trafiają do wpisu (bliscy czytają teczkę bez kluczy wydatków), a kwota
    /// wpisu konta liczonego do majątku staje się jego dzisiejszym saldem (bez lokat - te są wypisane osobno); konto zdjęte z majątku traci kwotę
    /// wyliczoną, a wpisana ręcznie zostaje. Działa tylko przy otwartych kluczach właściciela - przy jego wizycie w teczce i w zadaniu w tle dla
    /// zalogowanych - i nie dla konta demonstracyjnego. Zapisuje tylko zmiany (saldo potwierdza raz dziennie).
    /// </summary>
    public async Task RefreshBankEntriesAsync(Guid ownerId, CancellationToken ct = default)
    {
        var linked = (await entries.GetByOwnerAsync(ownerId, ct)).Where(e => e.BankAccountId is not null).ToList();
        if (linked.Count == 0 || (keyStore.IsEnabled(ownerId) && !keyStore.IsUnlocked(ownerId)) || await users.GetByIdAsync(ownerId, ct) is not { IsDemo: false })
        {
            return;
        }

        var deposits = (await bank.GetDepositsAsync(ownerId, ct)).ToLookup(d => d.BankAccountId);
        var balances = await netWorth.GetBankBalancesAsync(ownerId, ct);
        var today = clock.Today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        foreach (var entry in linked)
        {
            var accountId = entry.BankAccountId!.Value;
            var json = RedFolderEntry.DepositsJson(deposits[accountId].OrderBy(d => d.StartDate).ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(d => new RedFolderDeposit(d.Name, d.Amount, d.StartDate, d.EndDate)));
            var (amount, asOf) = balances.TryGetValue(accountId, out var balance) ? (MoneyMath.Round2(balance), today)
                : (entry.AmountAsOf is null ? entry.Amount : null, (string?)null);
            if (entry.Deposits == json && entry.Amount == amount && entry.AmountAsOf == asOf)
            {
                continue;
            }

            (entry.Deposits, entry.Amount, entry.AmountAsOf, entry.UpdatedAtUtc) = (json, amount, asOf, clock.UtcNow);
            await entries.UpdateAsync(entry, ct);
        }
    }

    /// <summary>Wpis czerwonej teczki dla konta z listy kont bankowych; null - konta nie ma w teczce.</summary>
    public async Task<RedFolderEntry?> GetBankEntryAsync(Guid userId, Guid bankAccountId, CancellationToken ct = default) =>
        (await entries.GetByOwnerAsync(userId, ct)).FirstOrDefault(e => e.BankAccountId == bankAccountId);

    /// <summary>
    /// Informacje dla bliskich o koncie, wpisywane w oknie konta: dodaje konto do teczki, gdy go tam jeszcze nie ma, i zapisuje szczegóły;
    /// null - usuwa wpis konta z teczki.
    /// </summary>
    public async Task SaveBankDetailsAsync(Guid userId, Guid bankAccountId, BankFolderDetails? details, CancellationToken ct = default)
    {
        if (details is null)
        {
            await RemoveBankAccountAsync(userId, bankAccountId, ct);
            return;
        }

        var entry = await AddBankAccountAsync(userId, bankAccountId, ct);
        static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        (entry.Beneficiaries, entry.ContactPerson, entry.Phone, entry.Email, entry.Website, entry.Location, entry.Notes, entry.Amount) =
            (Clean(details.Beneficiaries), Clean(details.ContactPerson), Clean(details.Phone), Clean(details.Email), Clean(details.Website),
                Clean(details.Location), Clean(details.Notes), details.Amount);
        entry.AmountAsOf = null; // kwota z formularza jest wpisana ręcznie - konto liczone do majątku dostanie niżej saldo
        entry.UpdatedAtUtc = clock.UtcNow;
        await entries.UpdateAsync(entry, ct);
        await RefreshBankEntriesAsync(userId, ct); // konto liczone do majątku ma kwotę z salda, nie z formularza
        events.RaisePortfolioChanged(userId);
    }

    /// <summary>Usuwa z teczki wpis konta bankowego (razem z dopisanymi informacjami dla bliskich); konto na liście kont zostaje.</summary>
    public async Task RemoveBankAccountAsync(Guid userId, Guid bankAccountId, CancellationToken ct = default)
    {
        await access.EnsureCanModifyAsync(userId, ct);
        foreach (var entry in (await entries.GetByOwnerAsync(userId, ct)).Where(e => e.BankAccountId == bankAccountId))
        {
            await entries.DeleteAsync(entry.Id, ct);
        }

        events.RaisePortfolioChanged(userId);
    }

    public async Task DeleteAsync(Guid userId, Guid entryId, CancellationToken ct = default)
    {
        await access.EnsureCanModifyAsync(userId, ct);
        var existing = await entries.GetByIdAsync(entryId, ct);
        if (existing is null || existing.OwnerUserId != userId)
        {
            throw new AccessDeniedException();
        }

        if (existing.EstateId is not null)
        {
            throw new DomainException("Wpis nieruchomości z programu jest w teczce samoczynnie - zniknie razem z nieruchomością usuniętą w Nieruchomościach.");
        }

        if (existing.LoanId is not null)
        {
            throw new DomainException("Wpis kredytu z Majątku jest w teczce samoczynnie - zniknie, gdy kredyt zostanie spłacony albo usunięty w Majątku.");
        }

        if (existing.MovableId is not null)
        {
            throw new DomainException("Wpis ruchomości z Majątku jest w teczce samoczynnie - zniknie razem z ruchomością usuniętą w Majątku.");
        }

        await entries.DeleteAsync(entryId, ct);
        events.RaisePortfolioChanged(userId);
    }

    /// <summary>
    /// Wpisy teczki powiązane z danymi programu - konta bankowe (lokaty, saldo), nieruchomości, kredyty i ruchomości - doprowadzone do bieżącego stanu. Bliscy
    /// czytają teczkę bez kluczy do tych danych, więc ich kopia jest we wpisach; odświeża ją wizyta właściciela w teczce i zadanie w tle dla
    /// zalogowanych (przed przygotowaniem PDF dla bliskich).
    /// </summary>
    public async Task RefreshLinkedEntriesAsync(Guid ownerId, CancellationToken ct = default)
    {
        // Po kolei dla jednego właściciela: wizyta na stronie i przygotowanie PDF w tle naraz dopisałyby te same brakujące wpisy dwa razy.
        var gate = RefreshGates.GetOrAdd(ownerId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            await RefreshBankEntriesAsync(ownerId, ct);
            await RefreshEstateEntriesAsync(ownerId, ct);
            await RefreshLoanEntriesAsync(ownerId, ct);
            await RefreshMovableEntriesAsync(ownerId, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SemaphoreSlim> RefreshGates = new();

    /// <summary>Wpisy z danych programu powstają tylko przy otwartych kluczach właściciela i nie dla konta demonstracyjnego.</summary>
    private async Task<bool> CanRefreshAsync(Guid ownerId, CancellationToken ct) =>
        keyStore.CanRead(ownerId) && await users.GetByIdAsync(ownerId, ct) is { IsDemo: false };

    /// <summary>Kredyty z Majątku z kapitałem do spłaty na dziś (spłacone pominięte), z harmonogramem.</summary>
    private async Task<List<(Loan Loan, LoanSchedule Schedule, decimal Balance)>> ActiveLoansAsync(Guid ownerId, DateOnly today, CancellationToken ct) =>
        (await netWorth.GetLoansAsync(ownerId, ct)).Select(l => (Loan: l, Schedule: LoanCalculator.Schedule(l)))
            .Select(x => (x.Loan, x.Schedule, Balance: x.Schedule.BalanceOn(today))).Where(x => x.Balance > 0).ToList();

    /// <summary>
    /// Kredyty z Majątku są w teczce samoczynnie: każdy z kapitałem do spłaty ma wpis zobowiązania z nazwą, kredytodawcą, kwotą do spłaty
    /// i szczegółami - rodzajem, nieruchomością, oprocentowaniem, najbliższą ratą, końcem spłaty i notatkami kredytu - a numer umowy i informacje
    /// dopisane w teczce przez właściciela zostają. Wpis kredytu spłaconego albo usuniętego z Majątku znika. Zapisuje tylko zmiany.
    /// </summary>
    public async Task RefreshLoanEntriesAsync(Guid ownerId, CancellationToken ct = default)
    {
        if (!await CanRefreshAsync(ownerId, ct))
        {
            return;
        }

        var own = await entries.GetByOwnerAsync(ownerId, ct);
        var linked = own.Where(e => e.LoanId is not null).GroupBy(e => e.LoanId!.Value).ToDictionary(g => g.Key, g => g.First());
        var today = clock.Today;
        var loans = await ActiveLoansAsync(ownerId, today, ct);
        if (loans.Count == 0 && linked.Count == 0)
        {
            return;
        }

        var names = loans.Any(l => l.Loan.EstateId is not null) ? (await estates.GetEstatesAsync(ownerId, ct)).ToDictionary(e => e.Id, e => e.Name) : [];
        var order = own.Where(e => e.Category == RedFolderCategory.Liability).Select(e => e.SortOrder + 1).DefaultIfEmpty(0).Max();
        foreach (var (loan, schedule, _) in loans)
        {
            var estateName = loan.EstateId is { } estateId ? names.GetValueOrDefault(estateId) : null;
            if (linked.Remove(loan.Id, out var entry))
            {
                var before = (entry.Category, entry.Title, entry.Institution, entry.Amount, entry.Currency, entry.AmountAsOf, entry.Facts);
                entry.SyncWith(schedule, today, estateName);
                if (before != (entry.Category, entry.Title, entry.Institution, entry.Amount, entry.Currency, entry.AmountAsOf, entry.Facts))
                {
                    entry.UpdatedAtUtc = clock.UtcNow;
                    await entries.UpdateAsync(entry, ct);
                }
            }
            else
            {
                await entries.AddAsync(new RedFolderEntry { OwnerUserId = ownerId, SortOrder = order++, UpdatedAtUtc = clock.UtcNow }.SyncWith(schedule, today, estateName), ct);
            }
        }

        // Kredyt spłacony albo usunięty z Majątku - jego wpis znika razem z nim.
        foreach (var orphan in own.Where(e => e.LoanId is { } id && linked.ContainsKey(id)))
        {
            await entries.DeleteAsync(orphan.Id, ct);
        }
    }

    /// <summary>
    /// Nieruchomości z programu są w teczce samoczynnie: każda (poza pustą, założoną tylko pod liczniki mediów) ma wpis z nazwą, wartością
    /// i szczegółami - adresem, księgą wieczystą, działką, powierzchnią, zakupem, polisami i kredytami z Majątku, które ją obciążają -
    /// a informacje dopisane w teczce przez właściciela zostają. Wpis nieruchomości usuniętej z programu znika. Tylko przy otwartych kluczach właściciela i nie dla konta demonstracyjnego;
    /// zapisuje tylko zmiany.
    /// </summary>
    public async Task RefreshEstateEntriesAsync(Guid ownerId, CancellationToken ct = default)
    {
        if (!await CanRefreshAsync(ownerId, ct))
        {
            return;
        }

        var own = await entries.GetByOwnerAsync(ownerId, ct);
        var linked = own.Where(e => e.EstateId is not null).GroupBy(e => e.EstateId!.Value).ToDictionary(g => g.Key, g => g.First());
        var owned = await estates.GetEstatesAsync(ownerId, ct);
        if (owned.Count == 0 && linked.Count == 0)
        {
            return;
        }

        var today = clock.Today;
        // Kredyty z Majątku powiązane z nieruchomością - dopisek „Obciążona kredytem” we wpisie nieruchomości.
        var mortgages = (await ActiveLoansAsync(ownerId, today, ct)).Where(l => l.Loan.EstateId is not null).ToLookup(l => l.Loan.EstateId!.Value, l => (l.Loan, l.Balance));
        var policies = (await estates.GetInsurancesAsync(ownerId, ct)).Where(i => i.EndDate >= today).OrderBy(i => i.EndDate).ToLookup(i => i.EstateId);
        var order = own.Where(e => e.Category == RedFolderCategory.RealEstate).Select(e => e.SortOrder + 1).DefaultIfEmpty(0).Max();
        foreach (var estate in owned.OrderBy(e => e.SortOrder).ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var insurances = policies[estate.Id].ToList();
            if (linked.Remove(estate.Id, out var entry))
            {
                var before = (entry.Category, entry.Title, entry.Identifier, entry.Amount, entry.Currency, entry.AmountAsOf, entry.Facts);
                entry.SyncWith(estate, insurances, mortgages[estate.Id]);
                if (before != (entry.Category, entry.Title, entry.Identifier, entry.Amount, entry.Currency, entry.AmountAsOf, entry.Facts))
                {
                    entry.UpdatedAtUtc = clock.UtcNow;
                    await entries.UpdateAsync(entry, ct);
                }
            }
            else if (RedFolderEntry.HasEstateData(estate, insurances.Count > 0) || mortgages.Contains(estate.Id))
            {
                await entries.AddAsync(
                    new RedFolderEntry { OwnerUserId = ownerId, SortOrder = order++, UpdatedAtUtc = clock.UtcNow }.SyncWith(estate, insurances, mortgages[estate.Id]), ct);
            }
        }

        // Nieruchomości już nie ma w programie - jej wpis znika razem z nią.
        foreach (var orphan in own.Where(e => e.EstateId is { } id && (linked.ContainsKey(id) || owned.All(o => o.Id != id))))
        {
            await entries.DeleteAsync(orphan.Id, ct);
        }
    }

    /// <summary>
    /// Ruchomości z Majątku są w teczce samoczynnie: każda ma wpis z nazwą, dzisiejszą wartością i szczegółami (pojazd w „Pojazdach”, reszta
    /// w „Kosztownościach”), a informacje dopisane w teczce przez właściciela zostają. Wpis ruchomości usuniętej z Majątku znika. Tylko przy
    /// otwartych kluczach właściciela i nie dla konta demonstracyjnego; zapisuje tylko zmiany.
    /// </summary>
    public async Task RefreshMovableEntriesAsync(Guid ownerId, CancellationToken ct = default)
    {
        if (!await CanRefreshAsync(ownerId, ct))
        {
            return;
        }

        var own = await entries.GetByOwnerAsync(ownerId, ct);
        var linked = own.Where(e => e.MovableId is not null).GroupBy(e => e.MovableId!.Value).ToDictionary(g => g.Key, g => g.First());
        var movables = await netWorth.GetMovableViewsAsync(ownerId, ct);
        if (movables.Count == 0 && linked.Count == 0)
        {
            return;
        }

        var order = own.Where(e => e.Category is RedFolderCategory.Valuables or RedFolderCategory.Vehicle).Select(e => e.SortOrder + 1).DefaultIfEmpty(0).Max();
        foreach (var item in movables)
        {
            if (linked.Remove(item.Movable.Id, out var entry))
            {
                var (before, amount) = ((entry.Category, entry.Title, entry.Identifier, entry.Currency, entry.AmountAsOf, entry.Facts), entry.Amount);
                entry.SyncWith(item.Movable, item.Value);
                var changed = before != (entry.Category, entry.Title, entry.Identifier, entry.Currency, entry.AmountAsOf, entry.Facts);
                if (changed || amount != entry.Amount)
                {
                    // Kwota z notowań kruszcu zmienia się kilka razy na godzinę: sama nowa kwota nie zmienia chwili wpisu, od której zależy
                    // ponowne przygotowanie PDF dla bliskich (GetEntriesStampAsync) - PDF i tak powstaje od nowa raz na dobę z bieżącą kwotą.
                    if (changed || item.Value.Source != MovableValueSource.Market)
                    {
                        entry.UpdatedAtUtc = clock.UtcNow;
                    }

                    await entries.UpdateAsync(entry, ct);
                }
            }
            else
            {
                await entries.AddAsync(new RedFolderEntry { OwnerUserId = ownerId, SortOrder = order++, UpdatedAtUtc = clock.UtcNow }.SyncWith(item.Movable, item.Value), ct);
            }
        }

        // Ruchomości już nie ma w Majątku - jej wpis znika razem z nią.
        foreach (var orphan in own.Where(e => e.MovableId is { } id && linked.ContainsKey(id)))
        {
            await entries.DeleteAsync(orphan.Id, ct);
        }
    }

    public async Task<RedFolderReport> BuildReportAsync(Guid viewerId, Guid ownerId, CancellationToken ct = default)
    {
        if (viewerId == ownerId)
        {
            await RefreshLinkedEntriesAsync(ownerId, ct); // wizyta właściciela: konta (lokaty, salda) i nieruchomości we wpisach są bieżące
        }

        var list = await GetEntriesAsync(viewerId, ownerId, ct);
        var owner = await users.GetByIdAsync(ownerId, ct);
        var snapshot = await portfolio.GetSnapshotAsync(viewerId, ownerId, ct);
        var usEstate = UsEstateTaxService.Estimate(snapshot.Holdings, UsEstateTaxService.UsdPln(await fx.GetCurrentRatesAsync(ct)));
        var bondHoldings = await bonds.GetHoldingsAsync(viewerId, ownerId, ct);
        CurrentYearTaxSnapshot? tax = null;
        try
        {
            tax = await currentYearTax.GetCurrentYearAsync(viewerId, ownerId, ct);
        }
        catch (DomainException)
        {
        }

        var accounts = snapshot.Accounts
            .Where(a => !a.Account.IsArchived || a.TotalPln != 0)
            .Select(a => new RedFolderAccountSection(a.Account.Name, a.Account.InstitutionDisplayName, a.Account.Wrapper.DisplayName(),
                a.Account.AccountNumber, a.Account.InstitutionContact, a.TotalPln, a.Cash.Where(c => c.Balance != 0).ToList(), a.Holdings, a.Account.Beneficiaries))
            .ToList();

        var grouped = list.GroupBy(e => e.Category).ToDictionary(g => g.Key, g => (IReadOnlyList<RedFolderEntry>)g.ToList());
        var institutionSections = viewerId == ownerId ? await InstitutionSectionsAsync(ownerId, list, snapshot, ct) : [];
        var recurring = viewerId == ownerId ? await RecurringChargesAsync(ownerId, ct) : [];
        var insurers = list.Where(e => e.Category is RedFolderCategory.Insurance or RedFolderCategory.Vehicle).Select(e => e.Institution).OfType<string>().ToList();
        if (viewerId == ownerId)
        {
            // Ubezpieczyciele z polis nieruchomości i pojazdów z Majątku (prywatne - tylko u właściciela).
            insurers.AddRange((await estates.GetInsurancesAsync(ownerId, ct)).Where(i => i.EndDate >= clock.Today).Select(i => i.Insurer));
            insurers.AddRange((await netWorth.GetMovablesAsync(ownerId, ct)).Select(m => m.Insurer).OfType<string>());
        }

        // Kwoty wpisów w ich walutach przeliczane bieżącym kursem NBP; bez kursu wpis nie trafia do sum (zamiast liczyć EUR jak złotówki).
        var rates = await fx.GetCurrentRatesAsync(ct);
        var withoutRate = new List<string>();
        var today = clock.Today;
        decimal Sum(params RedFolderCategory[] categories)
        {
            decimal total = 0;
            foreach (var e in list.Where(e => categories.Contains(e.Category)))
            {
                // Rachunek bankowy: kwota konta i trwające lokaty pod nim (lokata z minionym terminem nie - pieniądze wróciły albo wymaga sprawdzenia).
                var amount = Math.Max(e.Amount ?? 0m, 0m) + e.DepositList.Where(d => d.IsActiveOn(today)).Sum(d => d.Amount);
                if (amount <= 0)
                {
                    continue;
                }

                var currency = Currencies.Normalize(e.Currency ?? Currencies.Pln);
                if (rates.TryGetValue(currency, out var rate) && rate > 0)
                {
                    total += amount * rate;
                }
                else
                {
                    withoutRate.Add($"{e.Title} ({amount.ToString("N2", System.Globalization.CultureInfo.GetCultureInfo("pl-PL"))} {currency})");
                }
            }

            return MoneyMath.Round2(total);
        }

        var otherAssets = Sum(RedFolderCategory.BankAccount, RedFolderCategory.Investment, RedFolderCategory.RealEstate,
            RedFolderCategory.Vehicle, RedFolderCategory.Valuables, RedFolderCategory.Receivable, RedFolderCategory.Crypto, RedFolderCategory.Pension);
        var liabilities = Sum(RedFolderCategory.Liability);

        return new RedFolderReport
        {
            OwnerName = owner is null ? "?" : string.IsNullOrWhiteSpace(owner.DisplayName) ? owner.UserName : owner.DisplayName,
            GeneratedAtLocal = clock.LocalNow,
            InvestmentsPln = snapshot.TotalPln,
            OtherAssetsPln = otherAssets,
            LiabilitiesPln = liabilities,
            AmountsWithoutRate = withoutRate,
            Accounts = accounts,
            Institutions = institutionSections,
            Bonds = bondHoldings.Select(b => new RedFolderBondLine(b.Instrument.Symbol, b.BrokerAccountName, b.Quantity, b.Lot.OpenDate,
                b.Valuation?.MaturityDate, b.Value, b.OutsidePortfolio ? b.Holder : null)).ToList(),
            Entries = grouped,
            Checklist = Recommended.Select(c => new RedFolderChecklistItem(c, grouped.ContainsKey(c), c.Hint())).ToList(),
            TaxDueThisYearPln = tax?.TotalTaxDuePln,
            TaxYear = clock.Today.Year,
            FirstSteps =
            [
                "Zachowaj spokój - żadna z poniższych spraw nie wymaga decyzji w pierwszych dniach.",
                "Skontaktuj się z osobami z sekcji „Ważne kontakty” (doradca, notariusz).",
                "Banki i biura maklerskie: zgłoś zgon i zapytaj o dyspozycję na wypadek śmierci oraz wymagane dokumenty (akt zgonu, postępowanie spadkowe).",
                "Ubezpieczenia: zgłoś roszczenia z polis na życie - uposażeni otrzymują świadczenie poza spadkiem.",
                "Obligacje skarbowe: dyspozycja w PKO BP; obligacje można przenieść na spadkobierców bez opłaty za przedterminowy wykup.",
                .. (tax is null ? Array.Empty<string>() : [$"Podatki: rozliczenie PIT-38 za {clock.Today.Year} r. - szacowany podatek do zapłaty: {tax.TotalTaxDuePln:N0} zł."]),
                .. UsEstateSteps(usEstate),
            ],
            Notices = RedFolderNotices.Build(insurers, grouped.ContainsKey(RedFolderCategory.Vehicle), recurring.Count > 0),
            RecurringCharges = recurring,
        };
    }

    /// <summary>
    /// Subskrypcje i stałe obciążenia właściciela: aktywne pozycje jego listy z Wydatków, a gdy jej nie prowadzi - obciążenia wykryte
    /// w operacjach kont (<see cref="RecurringChargeService.GetEffectiveAsync"/>).
    /// </summary>
    private async Task<IReadOnlyList<RedFolderRecurringCharge>> RecurringChargesAsync(Guid ownerId, CancellationToken ct) =>
        (await recurringCharges.GetEffectiveAsync(ownerId, ct)).Active
            .Select(c => new RedFolderRecurringCharge(c.Name, c.Account, c.CadenceName, c.Amount, c.Currency, c.LastDate, c.MonthlyPln, c.Note))
            .ToList();

    /// <summary>
    /// Akcje i fundusze spółek z USA w portfelu - podatek od spadków USA nierezydenta (próg 60 000 USD, Form 706-NA): osobno rachunki u brokerów
    /// z USA (wydają papiery dopiero po zaświadczeniu IRS) i u brokerów polskich i europejskich (spadek według polskich dokumentów, zwykle bez
    /// zaświadczenia IRS), a na końcu zastrzeżenie: przepisy USA nie rozróżniają brokerów, praktyka może się zmienić - przy kwocie ponad próg doradca.
    /// </summary>
    private static IEnumerable<string> UsEstateSteps(UsEstateTaxEstimate estimate)
    {
        if (estimate.Positions.Count == 0)
        {
            yield break;
        }

        var threshold = $"{UsEstateTax.ExemptionUsd:N0} USD";
        if (estimate.AtUsBrokersUsd > 0)
        {
            yield return $"Akcje spółek z USA u brokerów z USA (Schwab, Interactive Brokers) - ok. {estimate.AtUsBrokersUsd:N0} USD: broker wyda je "
                         + "spadkobiercom dopiero po zaświadczeniu urzędu skarbowego USA (IRS, transfer certificate). Gdy wszystkie akcje spółek z USA są warte "
                         + $"więcej niż {threshold}, zaświadczenie wymaga złożenia zeznania Form 706-NA (do {UsEstateTax.ReturnDueMonths} miesięcy od śmierci) "
                         + "i zapłaty podatku od spadku w USA - potrzebny doradca znający prawo podatkowe USA.";
        }

        if (estimate.ElsewhereUsd > 0)
        {
            yield return $"Akcje spółek z USA u brokerów polskich i europejskich - ok. {estimate.ElsewhereUsd:N0} USD: broker trzyma je na koncie zbiorczym "
                         + "i wydaje spadkobiercom na podstawie polskich dokumentów (postanowienie sądu albo akt poświadczenia dziedziczenia); z doświadczeń "
                         + "klientów wynika, że zaświadczenia IRS nie żąda.";
        }

        yield return $"Zastrzeżenie: przepisy USA obejmują akcje spółek z USA bez względu na brokera - łącznie ok. {estimate.SitusUsd:N0} USD, "
                     + (estimate.OverThreshold
                         ? $"czyli ponad próg {threshold} (szacunek podatku według przepisów: {estimate.TaxUsd:N0} USD). "
                         : $"czyli poniżej progu {threshold} - podatku w USA nie ma. ")
                     + "To, że brokerzy spoza USA nie żądają zaświadczenia, jest praktyką, a nie zwolnieniem, i może się zmienić"
                     + (estimate.OverThreshold ? " - zanim zdecydujecie, czy składać Form 706-NA, zapytajcie doradcę znającego prawo podatkowe USA." : ".");
    }

    /// <summary>
    /// Instytucje dla bliskich (B6): każda raz, z kontaktem i informacjami, a pod nią konta bankowe z teczki, rachunki inwestycyjne i kredyty.
    /// Tylko u właściciela (otwarte klucze kont bankowych i kredytów) - także PDF dla bliskich, przygotowywany w czasie jego sesji.
    /// </summary>
    private async Task<IReadOnlyList<RedFolderInstitution>> InstitutionSectionsAsync(Guid ownerId, IReadOnlyList<RedFolderEntry> list, PortfolioSnapshot snapshot,
        CancellationToken ct)
    {
        var known = (await institutions.GetAsync(ownerId, ct)).ToDictionary(i => i.Id);
        if (known.Count == 0)
        {
            return [];
        }

        var items = known.Keys.ToDictionary(id => id, _ => new List<string>());
        var bankById = (await bankAccounts.GetAccountsAsync(ownerId, ct)).ToDictionary(a => a.Id);
        foreach (var e in list.Where(e => e.BankAccountId is { } id && bankById.TryGetValue(id, out var a) && a.InstitutionId is { } i && items.ContainsKey(i)))
        {
            var account = bankById[e.BankAccountId!.Value];
            items[account.InstitutionId!.Value].Add($"Konto bankowe: {e.Title}{(account.AccountNumber is { } number ? $" (nr {number})" : "")}"
                                                    + (e.DepositList.Count > 0 ? $", lokaty: {e.DepositList.Count}" : ""));
        }

        foreach (var a in snapshot.Accounts.Where(a => (!a.Account.IsArchived || a.TotalPln != 0) && a.Account.InstitutionId is { } i && items.ContainsKey(i)))
        {
            items[a.Account.InstitutionId!.Value].Add($"Rachunek inwestycyjny: {a.Account.Name} ({a.Account.Wrapper.DisplayName()})"
                                                      + (a.Account.AccountNumber is { } number ? $", nr {number}" : ""));
        }

        var loansById = (await netWorth.GetLoansAsync(ownerId, ct)).ToDictionary(l => l.Id);
        foreach (var e in list.Where(e => e.LoanId is { } id && loansById.TryGetValue(id, out var l) && l.InstitutionId is { } i && items.ContainsKey(i)))
        {
            items[loansById[e.LoanId!.Value].InstitutionId!.Value].Add($"Kredyt: {e.Title}");
        }

        return known.Values
            .Where(i => items[i.Id].Count > 0)
            .OrderBy(i => i.Name, StringComparer.CurrentCulture)
            .Select(i => new RedFolderInstitution(i.Name, i.Kind.DisplayName(), i.Contact, i.Website, i.Note, items[i.Id]))
            .ToList();
    }

    public async Task<byte[]> RenderPdfAsync(Guid viewerId, Guid ownerId, CancellationToken ct = default) =>
        pdf.Render(await BuildReportAsync(viewerId, ownerId, ct));

    /// <summary>PDF zaszyfrowany hasłem - dla zaufanych osób z powiadomienia (dane właściciela, bez sprawdzania udostępnienia).</summary>
    internal async Task<byte[]> RenderProtectedPdfAsync(Guid ownerId, string password, CancellationToken ct = default) =>
        pdf.Render(await BuildReportAsync(ownerId, ownerId, ct), password);

    /// <summary>
    /// Pusta teczka próbna zaszyfrowana hasłem z odpowiedzi osoby: ten sam układ co prawdziwa (nagłówek z imieniem, wszystkie sekcje), bez danych -
    /// bliska osoba sprawdza, czy otworzy plik, nie widząc jeszcze niczego z teczki.
    /// </summary>
    internal async Task<byte[]> RenderEmptyTestPdfAsync(Guid ownerId, string password, CancellationToken ct = default)
    {
        var owner = await users.GetByIdAsync(ownerId, ct);
        return pdf.Render(new RedFolderReport
        {
            OwnerName = owner is null ? "?" : string.IsNullOrWhiteSpace(owner.DisplayName) ? owner.UserName : owner.DisplayName,
            GeneratedAtLocal = clock.LocalNow,
            IsTest = true,
            TaxYear = clock.Today.Year,
            Entries = Enum.GetValues<RedFolderCategory>().ToDictionary(c => c, _ => (IReadOnlyList<RedFolderEntry>)[]),
            Notices = RedFolderNotices.Build([], false, false),
            FirstSteps =
            [
                "To teczka próbna - w prawdziwej w tym miejscu są pierwsze kroki: z kim się skontaktować, co zgłosić w bankach, biurach maklerskich i u ubezpieczycieli.",
                "Skoro widzisz ten tekst, plik otwiera się Twoimi odpowiedziami - prawdziwa teczka otworzy się tak samo.",
            ],
        }, password);
    }

    /// <summary>Ten sam raport w kilku PDF z różnymi hasłami (osoby z powiadomienia) - raport liczony raz.</summary>
    internal async Task<IReadOnlyList<byte[]>> RenderProtectedPdfsAsync(Guid ownerId, IReadOnlyList<string> passwords, CancellationToken ct = default)
    {
        var report = await BuildReportAsync(ownerId, ownerId, ct);
        return passwords.Select(password => pdf.Render(report, password)).ToList();
    }

    /// <summary>Znacznik zmian wpisów teczki (identyfikatory i chwile zmian) - czy PDF przygotowany zawczasu jest aktualny.</summary>
    internal async Task<string> GetEntriesStampAsync(Guid ownerId, CancellationToken ct = default)
    {
        var list = await entries.GetByOwnerAsync(ownerId, ct);
        var text = string.Join(';', list.OrderBy(e => e.Id).Select(e => $"{e.Id:N}:{e.UpdatedAtUtc.Ticks}"));
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)), 0, 16);
    }
}
