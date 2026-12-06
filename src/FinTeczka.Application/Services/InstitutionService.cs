using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Settings;

namespace FinTeczka.Application.Services;

/// <param name="Contact">Infolinia, opiekun, oddział.</param>
/// <param name="Note">Informacje dla bliskich.</param>
/// <param name="Website">Strona www - z niej pobiera się ikona.</param>
public sealed record InstitutionInput(string Name, InstitutionKind Kind, string? Contact = null, string? Website = null, string? Note = null);

/// <summary>
/// Lista instytucji użytkownika (B6 w Opis.txt): banki, domy maklerskie, giełdy kryptowalut, TFI - wspólny rodzic kont bankowych, rachunków
/// inwestycyjnych i kredytów. Lista to tabela <c>Institutions</c> (nazwa, kontakt, strona i notatka kluczem portfela); konta wskazują instytucję identyfikatorem i trzymają
/// kopię jej nazwy (<see cref="BrokerAccount.InstitutionName"/>, <see cref="BankAccount.BankName"/>), więc dotychczasowe wyświetlanie działa bez
/// zmian, a zmiana nazwy instytucji poprawia kopie. Instytucję wpisaną przy koncie po nazwie odnajduje się bez względu na wielkość liter, kropki
/// i dopiski w nawiasach (<see cref="InstitutionNames.Key"/>) albo dopisuje do listy - lista buduje się z wpisów użytkownika.
/// Lista zapisana przez starsze wersje w ustawieniu użytkownika (JSON) jest czytana, dopóki go nie ma w tabeli, a przy pierwszej zmianie
/// (zapis, usunięcie, powiązanie kont przy wizycie właściciela) przenoszona do tabeli z tymi samymi identyfikatorami.
/// </summary>
public sealed class InstitutionService(
    IInstitutionRepository repository,
    SettingsService settings,
    IBrokerAccountRepository brokerAccounts,
    IBankRepository bankAccounts,
    IUserRepository users,
    IRedFolderRepository redFolder,
    Security.UserKeyStore keyStore,
    IAppClock clock,
    AppEvents events)
{
    /// <summary>
    /// Najdłuższa nazwa instytucji - tyle, ile nazwa banku w oknie konta (120): krótszy limit tutaj odrzucał nazwę już zapisaną przy koncie
    /// i każda wizyta na stronie kont kończyła się błędem przy wiązaniu kont z instytucjami.
    /// </summary>
    public const int MaxNameLength = 120;

    public const int MaxInstitutions = 200;

    /// <summary>Instytucje właściciela od A do Z (oglądający udostępniony portfel widzi je, gdy ma klucz portfela właściciela).</summary>
    public async Task<IReadOnlyList<Institution>> GetAsync(Guid userId, CancellationToken ct = default)
    {
        var list = await repository.GetByOwnerAsync(userId, ct);
        return Sorted(list.Count > 0 ? list : await settings.GetLegacyInstitutionsAsync(userId, ct));
    }

    /// <summary>Dodaje albo zmienia instytucję; zmiana nazwy poprawia kopie nazwy na jej kontach.</summary>
    public async Task<Institution> SaveAsync(Guid userId, Guid? institutionId, InstitutionInput input, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        var name = Clean(input.Name, MaxNameLength) ?? throw new DomainException("Podaj nazwę instytucji.");
        var all = await LoadForChangeAsync(userId, ct);
        if (all.Any(i => i.Id != institutionId && InstitutionNames.Key(i.Name) == InstitutionNames.Key(name)))
        {
            throw new DomainException($"Instytucja „{name}” już jest na liście.");
        }

        var existing = institutionId is { } id ? all.FirstOrDefault(i => i.Id == id) ?? throw new DomainException("Instytucja nie istnieje.") : null;
        if (existing is null && all.Count >= MaxInstitutions)
        {
            throw new DomainException($"Lista może mieć najwyżej {MaxInstitutions} instytucji.");
        }

        var previousName = existing?.Name;
        var saved = existing ?? new Institution { OwnerUserId = userId };
        (saved.Name, saved.Kind, saved.Contact, saved.Website, saved.Note) =
            (name, input.Kind, Clean(input.Contact, 300), CleanWebsite(input.Website), Clean(input.Note, 2000));
        await repository.UpsertAsync(saved, ct);
        if (previousName is not null && previousName != saved.Name)
        {
            await CopyNameAsync(userId, saved, previousName, ct);
        }

        events.RaisePortfolioChanged(userId);
        return saved;
    }

    /// <summary>Kredyty właściciela (Majątek, ustawienie kluczem wydatków) z tą instytucją - sprawdzane tutaj, a nie flagą z okna.</summary>
    private async Task<bool> HasLoansAsync(Guid userId, Guid institutionId, CancellationToken ct)
    {
        if (await settings.GetUserSettingAsync(userId, SettingKeys.NetWorthLoans, ct) is not { Length: > 0 } json)
        {
            return false;
        }

        try
        {
            return (System.Text.Json.JsonSerializer.Deserialize<List<Domain.NetWorth.Loan>>(json) ?? []).Any(l => l.InstitutionId == institutionId);
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    /// <summary>Usuwa instytucję bez kont i kredytów (konta trzeba najpierw przypisać innej instytucji).</summary>
    public async Task DeleteAsync(Guid userId, Guid institutionId, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        var used = (await brokerAccounts.GetByOwnerAsync(userId, ct)).Any(a => a.InstitutionId == institutionId)
                   || (await bankAccounts.GetAccountsAsync(userId, ct)).Any(a => a.InstitutionId == institutionId);
        if (used || await HasLoansAsync(userId, institutionId, ct))
        {
            throw new DomainException("Instytucja ma konta albo kredyty - przypisz je najpierw innej instytucji.");
        }

        await LoadForChangeAsync(userId, ct); // starsza lista najpierw do tabeli - inaczej usunięta instytucja wróciłaby z ustawienia
        await repository.DeleteAsync(userId, institutionId, ct);
        events.RaisePortfolioChanged(userId);
    }

    /// <summary>
    /// Instytucja o tej nazwie z listy albo nowa (dopisana do listy) - przy zapisie konta z nazwą instytucji wpisaną albo wybraną z podpowiedzi.
    /// Pusta nazwa - null.
    /// </summary>
    public async Task<Institution?> ResolveAsync(Guid userId, string? name, InstitutionKind kind, CancellationToken ct = default)
    {
        var cleaned = Clean(name, MaxNameLength);
        if (cleaned is null)
        {
            return null;
        }

        var all = await LoadForChangeAsync(userId, ct);
        var found = Find(all, cleaned);
        if (found is not null)
        {
            return found;
        }

        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        var created = new Institution { OwnerUserId = userId, Name = cleaned, Kind = kind };
        await repository.UpsertAsync(created, ct);
        return created;
    }

    /// <summary>
    /// Przypisuje instytucje kontom, które jeszcze ich nie mają (albo wskazują usuniętą): nazwa z rodzaju konta (XTB, mBank, PKO BP…) albo
    /// wpisana przy koncie; ta sama nazwa - ta sama instytucja, więc konto w mBanku i mBank eMakler trafiają do jednej. Kontakt z rachunku
    /// przechodzi do instytucji, gdy ta go nie ma. Konta gotówkowe i „inny bank” bez nazwy zostają bez instytucji. Tylko właściciel (otwarte klucze).
    /// </summary>
    public async Task LinkAccountsAsync(Guid ownerId, CancellationToken ct = default)
    {
        if (await users.GetByIdAsync(ownerId, ct) is not { IsDemo: false })
        {
            return;
        }

        // Zamknięte klucze: nazwy kont czytają się jako puste - zamiast błędu zapisu wyjaśnienie, jak otworzyć dane.
        keyStore.EnsureOpen(ownerId);

        var all = await LoadForChangeAsync(ownerId, ct);
        var ids = all.Select(i => i.Id).ToHashSet();
        var changed = new HashSet<Institution>();
        Institution Take(string name, InstitutionKind kind, string? contact)
        {
            var found = Find(all, name);
            if (found is null)
            {
                found = new Institution { OwnerUserId = ownerId, Name = name, Kind = kind, Contact = contact };
                all.Add(found);
                changed.Add(found);
            }
            else if (found.Contact is null && contact is not null)
            {
                found.Contact = contact;
                changed.Add(found);
            }

            return found;
        }

        foreach (var account in (await brokerAccounts.GetByOwnerAsync(ownerId, ct)).Where(a => a.InstitutionId is not { } id || !ids.Contains(id)))
        {
            // Rodzaj ze stałą instytucją (XTB, mBank…) - jej nazwa; bank, inna instytucja i giełda kryptowalut - nazwa wpisana przy rachunku.
            var name = InstitutionNames.Of(account.Broker)?.Name ?? Fit(account.InstitutionName);
            if (name is null)
            {
                continue;
            }

            var institution = Take(name, InstitutionNames.KindOf(account.Broker), Fit(account.InstitutionContact, 300));
            account.InstitutionId = institution.Id;
            account.InstitutionName = institution.Name;
            await brokerAccounts.UpdateAsync(account, ct);
        }

        foreach (var account in (await bankAccounts.GetAccountsAsync(ownerId, ct)).Where(a => a.InstitutionId is not { } id || !ids.Contains(id)))
        {
            var name = InstitutionNames.Of(account.Bank)?.Name ?? (account.Bank == BankKind.Other ? Fit(account.BankName) : null);
            if (name is null)
            {
                continue;
            }

            var institution = Take(name, InstitutionKind.Bank, null);
            account.InstitutionId = institution.Id;
            await bankAccounts.UpsertAccountAsync(account, ct);
        }

        foreach (var institution in changed)
        {
            await repository.UpsertAsync(institution, ct);
        }
    }

    /// <summary>Strona www instytucji (z niej ikona) podana przy dodawaniu albo zmianie konta; puste - bez zmian.</summary>
    public async Task SetWebsiteAsync(Guid userId, Guid institutionId, string? website, CancellationToken ct = default)
    {
        var site = CleanWebsite(website);
        if (site is null || (await LoadForChangeAsync(userId, ct)).FirstOrDefault(i => i.Id == institutionId) is not { } institution
            || institution.Website == site)
        {
            return;
        }

        institution.Website = site;
        await repository.UpsertAsync(institution, ct);
    }

    /// <summary>Strona www instytucji (adres z http(s):// albo sama domena, np. ing.pl) po oczyszczeniu; błędna - wyjątek. Konta sprawdzają ją przed zapisem, żeby błąd nie zostawił połowy zmian.</summary>
    public static string? CleanWebsite(string? value)
    {
        var text = Clean(value, 200);
        return text is null || InstitutionNames.HostOf(text) is not null
            ? text
            : throw new DomainException("Strona www to adres albo nazwa domeny, np. ing.pl albo https://www.ing.pl.");
    }

    /// <summary>Instytucja o nazwie równoważnej (<see cref="InstitutionNames.Key"/>); null - brak na liście.</summary>
    public static Institution? Find(IEnumerable<Institution> institutions, string name)
    {
        var key = InstitutionNames.Key(name);
        return institutions.FirstOrDefault(i => InstitutionNames.Key(i.Name) == key);
    }

    /// <summary>Nowa nazwa instytucji w kopiach na jej rachunkach inwestycyjnych i kontach bankowych (kredyty biorą nazwę z listy przy odczycie).</summary>
    private async Task CopyNameAsync(Guid userId, Institution institution, string previousName, CancellationToken ct)
    {
        foreach (var account in (await brokerAccounts.GetByOwnerAsync(userId, ct)).Where(a => a.InstitutionId == institution.Id))
        {
            account.InstitutionName = institution.Name;
            await brokerAccounts.UpdateAsync(account, ct);
        }

        // Rodzaj banku (format wyciągów) zostaje - zmienia się tylko pokazywana nazwa.
        var renamed = new HashSet<Guid>();
        foreach (var account in (await bankAccounts.GetAccountsAsync(userId, ct)).Where(a => a.InstitutionId == institution.Id))
        {
            account.BankName = institution.Name;
            await bankAccounts.UpsertAccountAsync(account, ct);
            renamed.Add(account.Id);
        }

        // Wpisy teczki tych kont z dotychczasową nazwą banku - nowa nazwa (bank wpisany we wpisie inaczej zostaje, jak przy zmianie konta).
        foreach (var entry in (await redFolder.GetByOwnerAsync(userId, ct))
                     .Where(e => e.BankAccountId is { } id && renamed.Contains(id) && e.Institution == previousName))
        {
            (entry.Institution, entry.UpdatedAtUtc) = (institution.Name, clock.UtcNow);
            await redFolder.UpdateAsync(entry, ct);
        }
    }

    /// <summary>
    /// Instytucje właściciela do zmiany: z tabeli, a gdy jej jeszcze nie ma - starsza lista z ustawienia przeniesiona do tabeli (te same
    /// identyfikatory, na które wskazują konta i kredyty) i usunięta z ustawień.
    /// </summary>
    private async Task<List<Institution>> LoadForChangeAsync(Guid ownerId, CancellationToken ct)
    {
        var list = (await repository.GetByOwnerAsync(ownerId, ct)).ToList();
        if (list.Count > 0 || await settings.GetLegacyInstitutionsAsync(ownerId, ct) is not { Count: > 0 } legacy)
        {
            return list;
        }

        foreach (var institution in legacy)
        {
            institution.OwnerUserId = ownerId;
            await repository.UpsertAsync(institution, ct);
        }

        await settings.ClearLegacyInstitutionsAsync(ownerId, ct);
        return [.. legacy];
    }

    private static List<Institution> Sorted(IEnumerable<Institution> institutions) =>
        institutions.OrderBy(i => i.Name, StringComparer.CurrentCulture).ToList();

    private static string? Clean(string? value, int max)
    {
        var text = value?.Trim();
        return string.IsNullOrEmpty(text) ? null : text.Length > max ? throw new DomainException($"Tekst może mieć najwyżej {max} znaków.") : text;
    }

    /// <summary>Nazwa zapisana wcześniej przy koncie (wiązanie z instytucją przy wizycie) - przycięta do limitu zamiast błędu na całej stronie.</summary>
    private static string? Fit(string? text, int max = MaxNameLength)
    {
        var trimmed = text?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed.Length > max ? trimmed[..max] : trimmed;
    }
}
