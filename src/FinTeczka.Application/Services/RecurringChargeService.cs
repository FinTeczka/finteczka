using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Settings;

namespace FinTeczka.Application.Services;

/// <summary>Pozycja listy stałych obciążeń na stronie Wydatków, w czerwonej teczce i w kalendarzu.</summary>
/// <param name="Account">Nazwa konta; „—” przy usłudze spoza kont w programie.</param>
public sealed record RecurringChargeView(RecurringChargeState State, string Account)
{
    public Guid Id => State.Item.Id;
    public string Name => State.Item.Name;
    public RecurringChargeSource Source => State.Item.Source;
    public string SourceName => Source switch
    {
        RecurringChargeSource.Detected => "wykryte",
        RecurringChargeSource.Linked => "z operacji konta",
        _ => "wpisane ręcznie",
    };
    public ChargeCadence Cadence => State.Cadence;
    public string CadenceName => State.Cadence.DisplayName();
    public decimal Amount => State.Amount;
    public string Currency => State.Item.Currency;
    public DateOnly? LastDate => State.LastDate;
    public DateOnly? NextDate => State.NextDate;
    public decimal? MonthlyPln => State.MonthlyPln;
    public bool IsActive => State.IsActive;
    public string? Status => State.Status;
    /// <summary>Stan do tabeli: „aktywne” albo powód, dla którego pozycja się nie liczy.</summary>
    public string StatusName => IsActive ? "aktywne" : Status ?? "nieaktywne";
    public string? Note => State.Item.Note;
}

/// <param name="IsManaged">Użytkownik prowadzi listę (wykrywał albo dodał pozycję); bez tego czerwona teczka i kalendarz biorą obciążenia wykryte samoczynnie.</param>
/// <param name="NewDetected">Obciążenia widoczne w operacjach, których nie ma na liście - doda je „Wykryj stałe obciążenia”.</param>
public sealed record RecurringChargesView(bool IsManaged, IReadOnlyList<RecurringChargeView> Items, IReadOnlyList<DismissedCharge> Dismissed, int NewDetected)
{
    public IEnumerable<RecurringChargeView> Active => Items.Where(i => i.IsActive);
    /// <summary>Suma aktywnych pozycji na miesiąc w złotych (bez pozycji w walucie obcej bez kwoty w złotych - <see cref="WithoutPln"/>).</summary>
    public decimal MonthlyPln => Active.Sum(i => i.MonthlyPln ?? 0m);
    public int WithoutPln => Active.Count(i => i.MonthlyPln is null);
}

/// <summary>
/// Nowa pozycja albo zmiana. Z <paramref name="PayeeKey"/> - powiązanie z odbiorcą z operacji konta (kwota i dni z operacji), bez niego -
/// pozycja wpisana ręcznie (kwota, waluta i termin wymagane, konto opcjonalne).
/// </summary>
public sealed record RecurringChargeInput(string Name, ChargeCadence Cadence, string? Note = null, Guid? BankAccountId = null, string? PayeeKey = null,
    decimal? Amount = null, string? Currency = null, DateOnly? NextDate = null);

/// <summary>Odbiorca z operacji do wyboru w oknie pozycji.</summary>
public sealed record RecurringPayeeOption(ChargePayee Payee, string Account)
{
    /// <summary>Klucz wyboru: konto, waluta i odbiorca.</summary>
    public string Key => $"{Payee.BankAccountId:N}|{Payee.Currency}|{Payee.PayeeKey}";
    public string Label => $"{Payee.Name} · {Account} · obciążeń: {Payee.Count}";
}

/// <summary>Przewidywany termin stałego obciążenia do kalendarza.</summary>
public sealed record RecurringChargeDate(DateOnly Date, string Name, decimal Amount, string Currency, ChargeCadence Cadence, string Account);

/// <summary>
/// Lista stałych obciążeń (Opis.txt pkt 59; Wydatki → Stałe obciążenia): trwała lista użytkownika w ustawieniu <c>Budget.RecurringCharges</c>.
/// „Wykryj stałe obciążenia” dopisuje pozycje znalezione w operacjach kont (<see cref="RecurringChargeDetector"/>), użytkownik zmienia nazwę
/// i notatkę, usuwa pozycje (usunięta wykryta nie wraca przy następnym wykrywaniu) i dodaje własne - powiązane z odbiorcą z operacji albo
/// wpisane ręcznie. Wartości pozycji liczą się na bieżąco z operacji (<see cref="RecurringChargeList"/>). Z listy biorą czerwona teczka
/// i kalendarz; dopóki użytkownik jej nie prowadzi - obciążenia wykryte samoczynnie (<see cref="GetEffectiveAsync"/>). Dane prywatne właściciela.
/// </summary>
public sealed class RecurringChargeService(
    IBankRepository repository,
    SettingsService settings,
    FxService fx,
    IUserRepository users,
    Security.UserKeyStore keyStore,
    AppEvents events,
    IAppClock clock)
{
    public const int MaxItems = 200;
    /// <summary>Najwięcej wpisów „usunięte z wykrywania” - ponad to znikają najstarsze.</summary>
    public const int MaxDismissed = 200;
    public const int MaxNameLength = 80;
    public const int MaxNoteLength = 300;

    /// <summary>Lista użytkownika z wartościami na dziś; <paramref name="operations"/> - już wczytane operacje kont (strona Wydatków).</summary>
    public async Task<RecurringChargesView> GetAsync(Guid userId, IReadOnlyList<BankTransaction>? operations = null, CancellationToken ct = default)
    {
        var (book, managed) = await RecurringChargeStore.ReadAsync(settings, userId, ct);
        return await ViewAsync(userId, book, managed, operations ?? await repository.GetTransactionsAsync(userId, ct), ct);
    }

    /// <summary>
    /// Lista do czerwonej teczki i kalendarza: pozycje użytkownika, a gdy jej nie prowadzi - obciążenia wykryte w operacjach, jakby wszystkie
    /// dopisał. Liczą się tylko pozycje aktywne (<see cref="RecurringChargesView.Active"/>).
    /// </summary>
    public async Task<RecurringChargesView> GetEffectiveAsync(Guid userId, CancellationToken ct = default)
    {
        var (book, managed) = await RecurringChargeStore.ReadAsync(settings, userId, ct);
        var operations = await repository.GetTransactionsAsync(userId, ct);
        if (!managed)
        {
            book = new RecurringChargeBook { Items = RecurringChargeDetector.Detect(operations, clock.Today).Select(NewItem).ToList() };
        }

        return await ViewAsync(userId, book, managed, operations, ct);
    }

    /// <summary>
    /// Liczba obciążeń widocznych w operacjach, których nie ma na prowadzonej liście - do znacznika w menu (<see cref="MenuAttentionService"/>):
    /// lista rośnie tylko po „Wykryj”, więc bez podpowiedzi poza zakładką czerwona teczka starzałaby się po cichu. Bez prowadzonej listy 0 -
    /// teczka i kalendarz biorą wtedy obciążenia wykryte samoczynnie.
    /// </summary>
    public async Task<int> CountNewDetectedAsync(Guid userId, CancellationToken ct = default)
    {
        var (book, managed) = await RecurringChargeStore.ReadAsync(settings, userId, ct);
        return managed
            ? RecurringChargeList.Resolve(book, await repository.GetTransactionsAsync(userId, ct), clock.Today, new Dictionary<string, decimal>()).NewDetected.Count
            : 0;
    }

    /// <summary>Przewidywane terminy aktywnych pozycji w zakresie dat - do kalendarza.</summary>
    public async Task<IReadOnlyList<RecurringChargeDate>> GetDatesAsync(Guid userId, DateOnly from, DateOnly to, CancellationToken ct = default) =>
        (await GetEffectiveAsync(userId, ct)).Active
            .SelectMany(i => RecurringChargeList.Occurrences(i.State, from, to).Select(date => new RecurringChargeDate(date, i.Name, i.Amount, i.Currency, i.Cadence, i.Account)))
            .OrderBy(d => d.Date).ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    /// <summary>Odbiorcy z operacji kont do powiązania z nową pozycją (bez już powiązanych).</summary>
    public async Task<IReadOnlyList<RecurringPayeeOption>> GetPayeesAsync(Guid userId, IReadOnlyList<BankTransaction>? operations = null, CancellationToken ct = default)
    {
        var (book, _) = await RecurringChargeStore.ReadAsync(settings, userId, ct);
        var accounts = (await repository.GetAccountsAsync(userId, ct)).ToDictionary(a => a.Id);
        var linked = book.Items.Where(i => i.Source == RecurringChargeSource.Linked).Select(i => (i.BankAccountId, i.Currency.ToUpperInvariant(), i.PayeeKey)).ToHashSet();
        return RecurringChargeDetector.Payees(operations ?? await repository.GetTransactionsAsync(userId, ct), clock.Today)
            .Where(p => accounts.ContainsKey(p.BankAccountId) && !linked.Contains((p.BankAccountId, p.Currency, p.PayeeKey)))
            .Select(p => new RecurringPayeeOption(p, accounts[p.BankAccountId].Name)).ToList();
    }

    /// <summary>
    /// „Wykryj stałe obciążenia”: dopisuje do listy obciążenia znalezione w operacjach, których na niej nie ma (i których użytkownik nie usunął).
    /// Zwraca liczbę dopisanych; pierwsze wykrywanie zaczyna prowadzenie listy także wtedy, gdy nic nie znalazło.
    /// </summary>
    public async Task<int> DetectAsync(Guid userId, CancellationToken ct = default)
    {
        await EnsureCanModifyAsync(userId, ct);
        var (book, _, resolution) = await ResolveAsync(userId, ct);
        var added = resolution.NewDetected.Take(Math.Max(0, MaxItems - book.Items.Count)).Select(NewItem).ToList();
        await WriteAsync(userId, book, resolution, items => items.Concat(added), ct);
        return added.Count;
    }

    /// <summary>
    /// Dodaje pozycję albo ją zmienia. Pozycji wykrytej zmienia się nazwę i notatkę (kwota i rytm są z operacji), powiązanej - także rytm,
    /// wpisanej ręcznie - wszystko. Nowa pozycja powiązana z odbiorcą zastępuje wykryte pozycje tego odbiorcy (obejmuje wszystkie jego obciążenia;
    /// ich notatki przechodzą do niej, gdy sama notatki nie ma). Pierwsza pozycja na liście, której użytkownik jeszcze nie prowadził, zabiera
    /// na nią obciążenia wykryte samoczynnie - czerwona teczka i kalendarz pokazywały je do tej pory i nie mogą ich po cichu zgubić.
    /// </summary>
    public async Task<RecurringChargeItem> SaveAsync(Guid userId, Guid? itemId, RecurringChargeInput input, CancellationToken ct = default)
    {
        await EnsureCanModifyAsync(userId, ct);
        var name = (input.Name ?? string.Empty).Trim();
        if (name.Length is 0 or > MaxNameLength)
        {
            throw new DomainException($"Podaj nazwę - najwyżej {MaxNameLength} znaków.");
        }

        var note = string.IsNullOrWhiteSpace(input.Note) ? null : input.Note.Trim();
        if (note?.Length > MaxNoteLength)
        {
            throw new DomainException($"Notatka może mieć najwyżej {MaxNoteLength} znaków.");
        }

        if (!Enum.IsDefined(input.Cadence))
        {
            throw new DomainException("Wybierz rytm obciążenia.");
        }

        var (book, managed, resolution) = await ResolveAsync(userId, ct);
        var state = itemId is { } id ? resolution.Items.FirstOrDefault(s => s.Item.Id == id) ?? throw new DomainException("Pozycja nie istnieje.") : null;
        var existing = state is null ? null : Latest(state); // z bieżącą kwotą i dniem z operacji, jak pozostałe pozycje przy zapisie
        if (existing is null && book.Items.Count >= MaxItems)
        {
            throw new DomainException($"Lista może mieć najwyżej {MaxItems} pozycji - usuń te, których już nie potrzebujesz.");
        }

        RecurringChargeItem item;
        if (existing is { Source: RecurringChargeSource.Detected })
        {
            item = existing with { Name = name, Note = note };
        }
        else if (existing is { Source: RecurringChargeSource.Linked })
        {
            item = existing with { Name = name, Note = note, Cadence = input.Cadence };
        }
        else if (existing is null && input.PayeeKey is { Length: > 0 } payee)
        {
            item = await LinkedAsync(userId, book, input, payee, name, note, ct);
        }
        else
        {
            item = await ManualAsync(userId, existing, state?.NextDate, input, name, note, ct);
        }

        // Powiązanie obejmuje wszystkie obciążenia odbiorcy na koncie - pozycje wykryte u niego liczyłyby te same pieniądze drugi raz.
        bool Replaced(RecurringChargeItem other) => item.Source == RecurringChargeSource.Linked && other.Source == RecurringChargeSource.Detected
            && other.BankAccountId == item.BankAccountId && other.PayeeKey == item.PayeeKey && Currencies.Normalize(other.Currency) == Currencies.Normalize(item.Currency);

        // Notatki dla bliskich z zastępowanych pozycji nie giną razem z nimi.
        if (item.Note is null && book.Items.Where(Replaced).Select(i => i.Note).OfType<string>().Distinct().ToList() is { Count: > 0 } notes)
        {
            var carried = string.Join(" · ", notes);
            item = item with { Note = carried.Length > MaxNoteLength ? carried[..MaxNoteLength] : carried };
        }

        var seeded = managed ? [] : resolution.NewDetected.Take(MaxItems - 1).Select(NewItem).ToList();
        await WriteAsync(userId, book, resolution, items => items.Concat(seeded).Where(i => i.Id != item.Id && !Replaced(i)).Append(item), ct);
        return item;
    }

    /// <summary>
    /// Usuwa pozycję. Wykryta, którą program nadal widzi w operacjach, trafia do usuniętych z wykrywania („to nie jest stałe obciążenie”) -
    /// następne „Wykryj” jej nie dopisze, a inne usługi tego samego odbiorcy tak (wpis pamięta kwotę i dzień obciążenia); pozycja nieaktywna
    /// po prostu znika (wznowiona usługa zostanie wykryta od nowa).
    /// </summary>
    public async Task DeleteAsync(Guid userId, Guid itemId, CancellationToken ct = default)
    {
        await EnsureCanModifyAsync(userId, ct);
        var (book, _, resolution) = await ResolveAsync(userId, ct);
        if (resolution.Items.FirstOrDefault(s => s.Item.Id == itemId) is not { } state)
        {
            return;
        }

        if (state is { IsActive: true, Item: { Source: RecurringChargeSource.Detected, BankAccountId: { } account, PayeeKey: { } payee } item })
        {
            book.Dismissed.Add(new DismissedCharge(account, Currencies.Normalize(item.Currency), payee, state.Cadence, item.Name, state.Amount, state.LastDate));
            book.Dismissed.RemoveRange(0, Math.Max(0, book.Dismissed.Count - MaxDismissed));
        }

        await WriteAsync(userId, book, resolution, items => items.Where(i => i.Id != itemId), ct);
    }

    /// <summary>
    /// Przywraca obciążenie usunięte z wykrywania: wraca na listę pod dawną nazwą, jeśli program nadal widzi je w operacjach (wynik: czy wróciło).
    /// Wraca tylko ciąg, który ten wpis ukrywał - inne usunięte usługi tego odbiorcy zostają usunięte.
    /// </summary>
    public async Task<bool> RestoreAsync(Guid userId, DismissedCharge dismissed, CancellationToken ct = default)
    {
        await EnsureCanModifyAsync(userId, ct);
        var (book, _, resolution) = await ResolveAsync(userId, ct);
        var index = book.Dismissed.IndexOf(dismissed);
        if (index < 0)
        {
            return false;
        }

        var hidden = resolution.Hidden[index];
        if (hidden is not null && book.Items.Count >= MaxItems)
        {
            throw new DomainException($"Lista może mieć najwyżej {MaxItems} pozycji - usuń te, których już nie potrzebujesz.");
        }

        book.Dismissed.RemoveAt(index);
        var back = hidden is null ? null : NewItem(hidden);
        if (back is not null && dismissed.Name is { Length: > 0 and <= MaxNameLength } name)
        {
            back = back with { Name = name }; // nazwa nadana przez użytkownika przed usunięciem
        }

        await WriteAsync(userId, book, resolution, items => back is null ? items : items.Append(back), ct);
        return back is not null;
    }

    private async Task<RecurringChargeItem> LinkedAsync(Guid userId, RecurringChargeBook book, RecurringChargeInput input, string payee, string name, string? note,
        CancellationToken ct)
    {
        var account = await OwnAccountAsync(userId, input.BankAccountId, ct) ?? throw new DomainException("Wybierz odbiorcę z operacji konta.");
        var currency = Currencies.Normalize(input.Currency ?? account.Currency);
        var charges = RecurringChargeDetector.ChargesOf(await repository.GetTransactionsAsync(userId, ct), clock.Today, account.Id, currency, payee);
        if (charges.Count == 0)
        {
            throw new DomainException("Na koncie nie ma operacji tego odbiorcy z ostatnich dwóch lat.");
        }

        if (book.Items.Any(i => i.Source == RecurringChargeSource.Linked && i.BankAccountId == account.Id && i.PayeeKey == payee && Currencies.Normalize(i.Currency) == currency))
        {
            throw new DomainException("Ten odbiorca jest już na liście.");
        }

        return new RecurringChargeItem
        {
            Id = Guid.NewGuid(), Name = name, Note = note, Source = RecurringChargeSource.Linked, BankAccountId = account.Id, Currency = currency,
            Cadence = input.Cadence, PayeeKey = payee, Amount = -charges[^1].Amount, LastDate = charges[^1].Date,
        };
    }

    /// <param name="upcoming">Najbliższy termin zmienianej pozycji policzony z jej zapisanego dnia - ten pokazuje okno pozycji.</param>
    private async Task<RecurringChargeItem> ManualAsync(Guid userId, RecurringChargeItem? existing, DateOnly? upcoming, RecurringChargeInput input, string name,
        string? note, CancellationToken ct)
    {
        if (input.Amount is not (> 0 and <= 1_000_000_000m))
        {
            throw new DomainException("Podaj kwotę obciążenia większą od zera.");
        }

        var currency = Currencies.Normalize(input.Currency);
        if (!Currencies.Common.Contains(currency))
        {
            throw new DomainException("Wybierz walutę z listy.");
        }

        // Termin, którego użytkownik nie zmienił (ten sam rytm i dzień z okna albo z zapisu), zostawia zapisany dzień odniesienia: kolejne terminy
        // liczą się od niego (31. dzień nie zmienia się po zapisie w lutym w 28.), a to, jak dawno minął, nie blokuje zmiany nazwy czy notatki.
        var today = clock.Today;
        var kept = existing is { NextDate: { } anchor } && existing.Cadence == input.Cadence && (input.NextDate == upcoming || input.NextDate == anchor) ? anchor : (DateOnly?)null;
        if (kept is null && (input.NextDate is not { } entered || entered < today.AddYears(-1) || entered > today.AddYears(5)))
        {
            throw new DomainException("Podaj dzień najbliższego obciążenia - najdalej rok wstecz i pięć lat naprzód.");
        }

        var account = await OwnAccountAsync(userId, input.BankAccountId, ct);
        return (existing ?? new RecurringChargeItem { Id = Guid.NewGuid(), Source = RecurringChargeSource.Manual }) with
        {
            Name = name, Note = note, Cadence = input.Cadence, Amount = MoneyMath.Round2(input.Amount.Value), Currency = currency, NextDate = kept ?? input.NextDate,
            BankAccountId = account?.Id,
        };
    }

    private async Task<BankAccount?> OwnAccountAsync(Guid userId, Guid? accountId, CancellationToken ct) => accountId is not { } id
        ? null
        : (await repository.GetAccountsAsync(userId, ct)).FirstOrDefault(a => a.Id == id) ?? throw new DomainException("Konto bankowe nie istnieje.");

    private static RecurringChargeItem NewItem(RecurringCharge charge) => new()
    {
        Id = Guid.NewGuid(), Name = charge.Name.Length > MaxNameLength ? charge.Name[..MaxNameLength] : charge.Name, Source = RecurringChargeSource.Detected,
        BankAccountId = charge.BankAccountId, Currency = Currencies.Normalize(charge.Currency), Cadence = charge.Cadence, PayeeKey = charge.PayeeKey,
        Amount = charge.LastAmount, LastDate = charge.LastDate,
    };

    private async Task<(RecurringChargeBook Book, bool Managed, RecurringChargeResolution Resolution)> ResolveAsync(Guid userId, CancellationToken ct)
    {
        var (book, managed) = await RecurringChargeStore.ReadAsync(settings, userId, ct);
        return (book, managed, RecurringChargeList.Resolve(book, await repository.GetTransactionsAsync(userId, ct), clock.Today, await fx.GetCurrentRatesAsync(ct)));
    }

    /// <summary>Pozycja z ostatnio znaną kwotą, dniem i rytmem z operacji (pozycja wpisana ręcznie - bez zmian).</summary>
    private static RecurringChargeItem Latest(RecurringChargeState state) => state.Item.Source == RecurringChargeSource.Manual
        ? state.Item
        : state.Item with { Amount = state.Amount, LastDate = state.LastDate ?? state.Item.LastDate, Cadence = state.Cadence };

    /// <summary>
    /// Zapis listy po zmianie. Pozycje wykryte i powiązane dostają przy okazji ostatnio znaną kwotę, dzień i rytm z operacji - po nich pozycja
    /// znajdzie swój ciąg przy następnym odczycie, także po kolejnej zmianie ceny.
    /// </summary>
    private async Task WriteAsync(Guid userId, RecurringChargeBook book, RecurringChargeResolution resolution,
        Func<IEnumerable<RecurringChargeItem>, IEnumerable<RecurringChargeItem>> change, CancellationToken ct)
    {
        await RecurringChargeStore.WriteAsync(settings, userId, book with { Items = change(resolution.Items.Select(Latest)).ToList() }, ct);
        events.RaiseExpensesChanged(userId);
    }

    /// <summary>
    /// Pozycja wykryta znajduje swój ciąg po ostatnio znanej kwocie (w granicy zmiany ceny), więc lista, której nikt nie zmienia przez kilka
    /// podwyżek, zostałaby przy dawnej kwocie i zgubiła usługę razem z nazwą i notatką. Dlatego odczyt listy właściciela dopisuje do zapisu
    /// bieżącą kwotę, dzień i rytm pozycji wykrytych - bez zdarzenia zmiany (to, co widać, i tak liczy się z operacji). Zapis jest czytany
    /// jeszcze raz tuż przed zmianą: zmiana użytkownika z innej karty zostaje. Nie dla konta demonstracyjnego i nie przy zamkniętych kluczach.
    /// </summary>
    private async Task RememberLatestAsync(Guid userId, RecurringChargeResolution resolution, CancellationToken ct)
    {
        var latest = resolution.Items
            .Where(s => s is { IsActive: true, Item.Source: RecurringChargeSource.Detected }
                && (s.Item.Amount != s.Amount || s.Item.LastDate != s.LastDate || s.Item.Cadence != s.Cadence))
            .ToDictionary(s => s.Item.Id, Latest);
        if (latest.Count == 0 || !keyStore.CanRead(userId) || await users.GetByIdAsync(userId, ct) is { IsDemo: true })
        {
            return;
        }

        var (book, managed) = await RecurringChargeStore.ReadAsync(settings, userId, ct);
        if (managed && book.Items.Any(i => latest.ContainsKey(i.Id)))
        {
            await RecurringChargeStore.WriteAsync(settings, userId, book with
            {
                Items = book.Items.Select(i => latest.TryGetValue(i.Id, out var now) ? i with { Amount = now.Amount, LastDate = now.LastDate, Cadence = now.Cadence } : i).ToList(),
            }, ct);
        }
    }

    private async Task<RecurringChargesView> ViewAsync(Guid userId, RecurringChargeBook book, bool managed, IReadOnlyList<BankTransaction> operations, CancellationToken ct)
    {
        var resolution = RecurringChargeList.Resolve(book, operations, clock.Today, await fx.GetCurrentRatesAsync(ct));
        if (managed)
        {
            await RememberLatestAsync(userId, resolution, ct);
        }

        var accounts = (await repository.GetAccountsAsync(userId, ct)).ToDictionary(a => a.Id, a => a.Name);
        var items = resolution.Items
            .Select(s => new RecurringChargeView(s, s.Item.BankAccountId is { } id && accounts.TryGetValue(id, out var account) ? account : "—"))
            .OrderByDescending(i => i.IsActive).ThenByDescending(i => i.MonthlyPln ?? 0m).ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        return new RecurringChargesView(managed, items, book.Dismissed, resolution.NewDetected.Count);
    }

    /// <summary>Zmiana listy - nie dla konta demonstracyjnego i nie przy zamkniętych kluczach właściciela (zapis nadpisałby listę wartościami neutralnymi).</summary>
    private async Task EnsureCanModifyAsync(Guid userId, CancellationToken ct)
    {
        await DemoGuard.EnsureNotDemoAsync(users, userId, ct);
        keyStore.EnsureOpen(userId);
    }
}

/// <summary>Odczyt i zapis listy stałych obciążeń w ustawieniu użytkownika (<see cref="SettingKeys.RecurringCharges"/>).</summary>
internal static class RecurringChargeStore
{
    /// <summary>Lista i to, czy użytkownik ją prowadzi (zapis istnieje); uszkodzony zapis - jak brak.</summary>
    public static async Task<(RecurringChargeBook Book, bool Managed)> ReadAsync(SettingsService settings, Guid userId, CancellationToken ct)
    {
        if (await settings.GetUserSettingAsync(userId, SettingKeys.RecurringCharges, ct) is not { Length: > 0 } json)
        {
            return (new RecurringChargeBook(), false);
        }

        try
        {
            return JsonSerializer.Deserialize<RecurringChargeBook>(json) is { } book ? (Tidy(book), true) : (new RecurringChargeBook(), false);
        }
        catch (JsonException)
        {
            return (new RecurringChargeBook(), false);
        }
    }

    /// <summary>
    /// Zapis po odczycie: puste (null) listy, wpisy i teksty z pliku, którego nie zapisał ten program w tej wersji (kopia przenoszona między
    /// wersjami, zapis poprawiany ręcznie), nie mogą wywrócić Wydatków, czerwonej teczki i kalendarza - brakujące zostają pominięte.
    /// </summary>
    private static RecurringChargeBook Tidy(RecurringChargeBook book)
    {
        IEnumerable<T> Present<T>(IEnumerable<T?>? entries) where T : class => (entries ?? []).OfType<T>();

        return new RecurringChargeBook
        {
            Items = Present<RecurringChargeItem>(book.Items)
                .Select(i => i with { Name = i.Name ?? string.Empty, Currency = Currencies.Normalize(i.Currency) }).ToList(),
            Dismissed = Present<DismissedCharge>(book.Dismissed).Where(d => d.PayeeKey is not null)
                .Select(d => d with { Name = d.Name ?? string.Empty, Currency = Currencies.Normalize(d.Currency) }).ToList(),
        };
    }

    public static Task WriteAsync(SettingsService settings, Guid userId, RecurringChargeBook book, CancellationToken ct) =>
        settings.SetUserSettingAsync(userId, SettingKeys.RecurringCharges, JsonSerializer.Serialize(book), ct);

    /// <summary>
    /// Usunięte konto: pozycje wykryte i powiązane z jego operacjami znikają razem z nimi, pozycja wpisana ręcznie zostaje bez konta
    /// (odwołania w JSON ustawień sprząta kod - nie ma tu klucza obcego).
    /// </summary>
    public static async Task RemoveAccountAsync(SettingsService settings, Guid userId, Guid accountId, CancellationToken ct)
    {
        var (book, managed) = await ReadAsync(settings, userId, ct);
        if (!managed || (book.Items.All(i => i.BankAccountId != accountId) && book.Dismissed.All(d => d.BankAccountId != accountId)))
        {
            return;
        }

        await WriteAsync(settings, userId, new RecurringChargeBook
        {
            Items = book.Items.Where(i => i.BankAccountId != accountId || i.Source == RecurringChargeSource.Manual)
                .Select(i => i.BankAccountId == accountId ? i with { BankAccountId = null } : i).ToList(),
            Dismissed = book.Dismissed.Where(d => d.BankAccountId != accountId).ToList(),
        }, ct);
    }
}
