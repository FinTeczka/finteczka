using System.Globalization;
using System.Text.Json;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Estates;
using FinTeczka.Domain.NetWorth;
using FinTeczka.Domain.Users;

namespace FinTeczka.Domain.RedFolder;

/// <summary>Kategorie "czerwonej teczki" - wszystko, czego bliscy potrzebują w razie nagłej sytuacji.</summary>
public enum RedFolderCategory
{
    BankAccount = 0,
    Investment = 1,
    Insurance = 2,
    Pension = 3,
    RealEstate = 4,
    Vehicle = 5,
    Liability = 6,
    Receivable = 7,
    Crypto = 8,
    Document = 9,
    Contact = 10,
    DigitalAccess = 11,
    Instruction = 12,
    /// <summary>Kosztowności: kruszce, kamienie szlachetne, biżuteria, kolekcje (ruchomości z Majątku i wpisy własne).</summary>
    Valuables = 13,
    /// <summary>Praca i działalność gospodarcza: pracodawca (kadry, przełożony, pożyczki w firmie) albo własna firma (NIP, REGON, księgowa, wspólnicy).</summary>
    Work = 14,
    Other = 99,
}

public static class RedFolderCategoryExtensions
{
    /// <summary>
    /// Kolejność sekcji na stronie i w PDF (numery rodzajów są w bazie, więc nowe sekcje dostają kolejne numery, a miejsce - tutaj):
    /// praca po emeryturze, kosztowności po pojazdach.
    /// </summary>
    public static IReadOnlyList<RedFolderCategory> Ordered => OrderedCategories;

    private static readonly RedFolderCategory[] OrderedCategories =
    [
        RedFolderCategory.BankAccount, RedFolderCategory.Investment, RedFolderCategory.Insurance, RedFolderCategory.Pension, RedFolderCategory.Work,
        RedFolderCategory.RealEstate, RedFolderCategory.Vehicle, RedFolderCategory.Valuables, RedFolderCategory.Liability, RedFolderCategory.Receivable,
        RedFolderCategory.Crypto, RedFolderCategory.Document, RedFolderCategory.Contact, RedFolderCategory.DigitalAccess, RedFolderCategory.Instruction,
        RedFolderCategory.Other,
    ];

    /// <summary>Miejsce sekcji w <see cref="Ordered"/>; rodzaj spoza listy - na końcu.</summary>
    public static int Order(this RedFolderCategory c) => Array.IndexOf(OrderedCategories, c) is >= 0 and var index ? index : int.MaxValue;

    public static string DisplayName(this RedFolderCategory c) => c switch
    {
        RedFolderCategory.BankAccount => "Rachunki bankowe",
        RedFolderCategory.Investment => "Inne inwestycje",
        RedFolderCategory.Insurance => "Ubezpieczenia",
        RedFolderCategory.Pension => "Emerytura (ZUS, OFE)",
        RedFolderCategory.RealEstate => "Nieruchomości",
        RedFolderCategory.Vehicle => "Pojazdy",
        RedFolderCategory.Liability => "Zobowiązania (kredyty, pożyczki)",
        RedFolderCategory.Receivable => "Należności (pożyczone innym)",
        RedFolderCategory.Crypto => "Kryptowaluty",
        RedFolderCategory.Document => "Dokumenty (testament, akty)",
        RedFolderCategory.Contact => "Ważne kontakty",
        RedFolderCategory.DigitalAccess => "Dostępy cyfrowe",
        RedFolderCategory.Instruction => "Instrukcje i życzenia",
        RedFolderCategory.Valuables => "Kosztowności (kruszce, biżuteria, kolekcje)",
        RedFolderCategory.Work => "Praca i działalność gospodarcza",
        _ => "Inne",
    };

    public static string Hint(this RedFolderCategory c) => c switch
    {
        RedFolderCategory.BankAccount => "Bank, numer rachunku, współwłaściciel, pełnomocnik, dyspozycja na wypadek śmierci - bez loginów i haseł.",
        RedFolderCategory.Investment => "Instytucja, numer umowy, co i gdzie (fundusze poza rachunkami z programu, udziały, pożyczki społecznościowe).",
        RedFolderCategory.Insurance => "Ubezpieczyciel, numer polisy, suma ubezpieczenia, uposażeni, kontakt do agenta.",
        RedFolderCategory.Pension => "Numer ubezpieczenia w ZUS (PESEL), otwarty fundusz emerytalny i osoby uprawnione do środków z OFE. PPK, PPE, IKE i IKZE są rachunkami - osoby uprawnione wpisuje się w oknie rachunku.",
        RedFolderCategory.RealEstate => "Nieruchomość spoza programu: adres, księga wieczysta, akt notarialny, umowa najmu i najemcy.",
        RedFolderCategory.Vehicle => "Pojazd spoza Majątku: numer rejestracyjny, gdzie są dowód rejestracyjny i kluczyki, ubezpieczenie, przegląd, warsztat.",
        RedFolderCategory.Liability => "Kredytodawca, numer umowy, saldo, ubezpieczenie kredytu; karty kredytowe i harmonogram spłat.",
        RedFolderCategory.Receivable => "Komu pożyczono, ile, do kiedy i gdzie jest umowa albo potwierdzenie przelewu.",
        RedFolderCategory.Crypto => "Giełda/portfel i MIEJSCE przechowywania frazy odzyskiwania - nigdy samej frazy.",
        RedFolderCategory.DigitalAccess => "Gdzie jest menedżer haseł i jak bliscy mogą uzyskać dostęp - bez haseł w treści.",
        RedFolderCategory.Document => "Testament (gdzie leży, wykonawca testamentu, notariusz, numer repertorium), akty notarialne, umowy.",
        RedFolderCategory.Contact => "Notariusz, prawnik, księgowa, doradca, agent ubezpieczeniowy, a także hydraulik, złota rączka, mechanik - imię, telefon, e-mail.",
        RedFolderCategory.Instruction => "Co zrobić w pierwszej kolejności, list do bliskich, życzenia co do pogrzebu, opieka nad dziećmi i zwierzętami.",
        RedFolderCategory.Valuables => "Kruszce, kamienie, biżuteria, kolekcje spoza Majątku: co to jest, gdzie leży (sejf, skrytka) i gdzie są certyfikaty.",
        RedFolderCategory.Work => "Pracodawca: firma, przełożony, kadry, pożyczki w firmie. Własna firma: NIP, REGON, wpis w CEIDG, urząd skarbowy, ZUS, księgowa, wspólnicy.",
        _ => string.Empty,
    };
}

/// <summary>
/// Lokata pod kontem bankowym we wpisie teczki - kopia dla bliskich (kluczem teczki), uzupełniana samoczynnie z listy kont właściciela.
/// </summary>
/// <param name="EndDate">Dzień zakończenia - pieniądze wracają tego dnia na konto; null - lokata bez terminu.</param>
public sealed record RedFolderDeposit(string Name, decimal Amount, DateOnly StartDate, DateOnly? EndDate)
{
    public bool IsActiveOn(DateOnly date) => date >= StartDate && (EndDate is null || date < EndDate);

    /// <summary>
    /// Termin lokaty minął, a wpis wciąż ją wymienia - trzeba sprawdzić w banku, czy została przedłużona, czy pieniądze wróciły na konto.
    /// </summary>
    public bool IsExpiredOn(DateOnly date) => EndDate <= date;

    /// <summary>Dopisek dla bliskich przy lokacie, której termin minął.</summary>
    public const string ExpiredNote = "Termin tej lokaty minął - sprawdź w banku, czy została przedłużona, czy pieniądze wróciły na konto.";

    /// <summary>Opis lokaty dla bliskich: nazwa, kwota w walucie konta i okres.</summary>
    public string Describe(string currency)
    {
        var period = EndDate is { } end ? $"od {StartDate:dd.MM.yyyy} do {end:dd.MM.yyyy}" : $"od {StartDate:dd.MM.yyyy}, bez terminu";
        return $"{Name}: {Amount.ToString("N2", CultureInfo.GetCultureInfo("pl-PL"))} {currency}, {period}";
    }
}

/// <summary>
/// Informacja we wpisie teczki uzupełniana samoczynnie z danych programu - np. adres, księga wieczysta i działka nieruchomości.
/// Kopia dla bliskich (kluczem teczki): czytają teczkę bez kluczy do pozostałych danych właściciela.
/// </summary>
public sealed record RedFolderFact(string Label, string Value);

public class RedFolderEntry : Entity, ISealedEntity
{
    public Guid OwnerUserId { get; set; }
    public RedFolderCategory Category { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? Institution { get; set; }
    /// <summary>Numer rachunku / polisy / umowy.</summary>
    public string? Identifier { get; set; }
    public decimal? Amount { get; set; }
    public string? Currency { get; set; }
    public string? ContactPerson { get; set; }
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public string? Website { get; set; }
    /// <summary>Gdzie znajdują się dokumenty / dostęp.</summary>
    public string? Location { get; set; }
    public string? Beneficiaries { get; set; }
    public string? Notes { get; set; }
    public int SortOrder { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>Konto z listy kont bankowych, którego dotyczy wpis - nazwa, bank, numer i waluta idą za kontem.</summary>
    public Guid? BankAccountId { get; set; }

    /// <summary>Nieruchomość z programu, której dotyczy wpis - nazwa, wartość i szczegóły (<see cref="Facts"/>) idą za nią.</summary>
    public Guid? EstateId { get; set; }

    /// <summary>
    /// Kredyt z Majątku, którego dotyczy wpis - nazwa, kredytodawca, kapitał do spłaty i szczegóły (<see cref="Facts"/>) idą za nim;
    /// numer umowy i pozostałe informacje dla bliskich dopisuje właściciel w teczce.
    /// </summary>
    public Guid? LoanId { get; set; }

    /// <summary>
    /// Ruchomość z Majątku (kruszec, biżuteria, pojazd…), której dotyczy wpis - nazwa, wartość i szczegóły (<see cref="Facts"/>) idą za nią;
    /// informacje dla bliskich (gdzie są dokumenty i kluczyki, kontakt) dopisuje właściciel w teczce.
    /// </summary>
    public Guid? MovableId { get; set; }

    /// <summary>Wpis prowadzony przez program (nieruchomość, kredyt albo ruchomość): tytuł, kwota i szczegóły idą za danymi programu, a wpis znika razem z nimi.</summary>
    public bool IsSynced => EstateId is not null || LoanId is not null || MovableId is not null;

    /// <summary>Szczegóły uzupełniane samoczynnie (lista <see cref="RedFolderFact"/> jako JSON) - dane nieruchomości albo kredytu z programu.</summary>
    public string? Facts { get; set; }

    /// <summary>Lokaty pod kontem (lista <see cref="RedFolderDeposit"/> jako JSON) - tylko we wpisie konta z listy kont, uzupełniane samoczynnie.</summary>
    public string? Deposits { get; set; }

    /// <summary>
    /// Dzień (rrrr-MM-dd), na który <see cref="Amount"/> jest saldem konta z Majątku - kwota aktualizuje się wtedy sama; null - kwota wpisana ręcznie.
    /// </summary>
    public string? AmountAsOf { get; set; }

    /// <summary>Treść wpisu zaszyfrowana kluczem teczki właściciela (<see cref="ISealedEntity"/>).</summary>
    public string? Sealed { get; set; }

    /// <summary>Lokaty pod kontem zapisane we wpisie; uszkodzony zapis - jak brak.</summary>
    public IReadOnlyList<RedFolderDeposit> DepositList
    {
        get
        {
            if (string.IsNullOrEmpty(Deposits))
            {
                return [];
            }

            try
            {
                return JsonSerializer.Deserialize<List<RedFolderDeposit>>(Deposits) ?? [];
            }
            catch (JsonException)
            {
                return [];
            }
        }
    }

    /// <summary>Szczegóły uzupełniane samoczynnie zapisane we wpisie; uszkodzony zapis - jak brak.</summary>
    public IReadOnlyList<RedFolderFact> FactList
    {
        get
        {
            if (string.IsNullOrEmpty(Facts))
            {
                return [];
            }

            try
            {
                return JsonSerializer.Deserialize<List<RedFolderFact>>(Facts) ?? [];
            }
            catch (JsonException)
            {
                return [];
            }
        }
    }

    /// <summary>Szczegóły do zapisania we wpisie; bez żadnych - null.</summary>
    public static string? FactsJson(IEnumerable<RedFolderFact> facts) => facts.ToList() is { Count: > 0 } list ? JsonSerializer.Serialize(list) : null;

    /// <summary>
    /// Czy nieruchomość ma dane warte pokazania bliskim. Pusta - założona tylko pod liczniki mediów, bez adresu, księgi, działki, powierzchni,
    /// wartości i polisy - nie trafia do teczki.
    /// </summary>
    public static bool HasEstateData(Estate estate, bool insured) =>
        insured || estate.ValueForYield is not null || estate.Area is not null || estate.PlotArea is not null
        || !string.IsNullOrWhiteSpace(estate.Address) || !string.IsNullOrWhiteSpace(estate.LandRegistryNumber) || !string.IsNullOrWhiteSpace(estate.PlotNumber);

    /// <summary>
    /// Dane nieruchomości we wpisie: nazwa, wartość (szacowana, a bez niej cena zakupu) i szczegóły dla bliskich - rodzaj, adres, księga
    /// wieczysta, działka, powierzchnia, zakup i polisy (<paramref name="insurances"/> - trwające i przyszłe). Informacje dopisane przez
    /// właściciela w teczce (gdzie są dokumenty, uposażeni, kontakt, notatki) zostają.
    /// </summary>
    /// <param name="loans">Kredyty z Majątku powiązane z nieruchomością, z kapitałem do spłaty - dopisek „Obciążona kredytem”.</param>
    public RedFolderEntry SyncWith(Estate estate, IEnumerable<EstateInsurance> insurances, IEnumerable<(Loan Loan, decimal Balance)>? loans = null)
    {
        var pl = CultureInfo.GetCultureInfo("pl-PL");
        var facts = new List<RedFolderFact>();
        void Add(string label, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                facts.Add(new RedFolderFact(label, value.Trim()));
            }
        }

        static string Join(params string?[] parts) => string.Join(", ", parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()));
        string Money(decimal amount) => amount.ToString("N2", pl) + " zł";
        string Area(decimal area) => area.ToString("#,0.##", pl) + " m²";

        Add("Rodzaj", estate.Kind.DisplayName() + (estate.IsRented ? ", wynajmowana" : string.Empty));
        Add("Adres", estate.Address);
        Add("Księga wieczysta", estate.LandRegistryNumber);
        Add("Działka", Join(estate.PlotNumber, estate.PlotArea is { } plot ? $"powierzchnia {Area(plot)}" : null));
        Add("Powierzchnia użytkowa", Join(estate.Area is { } area ? Area(area) : null, estate.YearBuilt is { } year ? $"rok budowy {year}" : null));
        Add("Zakup", Join(estate.PurchaseDate?.ToString("dd.MM.yyyy", pl), estate.PurchasePrice is { } price ? Money(price) : null));
        Add("Wartość we wpisie", estate.EstimatedValue is not null ? "szacowana przez właściciela" : estate.PurchasePrice is not null ? "cena zakupu (bez wyceny)" : null);
        foreach (var policy in insurances)
        {
            Add("Ubezpieczenie", Join(policy.Insurer, string.IsNullOrWhiteSpace(policy.PolicyNumber) ? null : $"polisa {policy.PolicyNumber.Trim()}", policy.Scope,
                $"do {policy.EndDate.ToString("dd.MM.yyyy", pl)}", policy.SumInsured is { } sum ? $"suma ubezpieczenia {Money(sum)}" : null));
        }

        foreach (var (loan, balance) in loans ?? [])
        {
            Add("Obciążona kredytem", Join(loan.Name, loan.Lender, $"do spłaty {Money(balance)}"));
        }

        (Category, EstateId, Title, Identifier, Amount, Currency, AmountAsOf) = (RedFolderCategory.RealEstate, estate.Id, estate.Name, null, estate.ValueForYield, Currencies.Pln, null);
        Facts = FactsJson(facts);
        return this;
    }

    /// <summary>
    /// Dane kredytu z Majątku we wpisie zobowiązań: nazwa, kredytodawca, kapitał do spłaty na dzień ostatniej raty albo nadpłaty i szczegóły
    /// dla bliskich - rodzaj, nieruchomość, oprocentowanie, najbliższa rata, koniec spłaty i notatki kredytu. Numer umowy i informacje dopisane
    /// przez właściciela w teczce (kontakt, gdzie są dokumenty, uposażeni z ubezpieczenia kredytu) zostają.
    /// </summary>
    public RedFolderEntry SyncWith(LoanSchedule schedule, DateOnly today, string? estateName)
    {
        var pl = CultureInfo.GetCultureInfo("pl-PL");
        var loan = schedule.Loan;
        var facts = new List<RedFolderFact>();
        void Add(string label, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                facts.Add(new RedFolderFact(label, value.Trim()));
            }
        }

        string Money(decimal amount) => amount.ToString("N2", pl) + " zł";
        Add("Rodzaj", $"{loan.Kind.DisplayName()}, {loan.Installment.DisplayName()}");
        Add("Nieruchomość", estateName);
        Add("Oprocentowanie", loan.RateOn(today).ToString("0.##", pl) + "% rocznie");
        // Kapitał we wpisie jest po racie z dzisiejszego dnia, więc najbliższa rata to pierwsza po dziś.
        if (schedule.NextInstallment(today.AddDays(1)) is { } next)
        {
            Add("Najbliższa rata", $"{next.Date.ToString("dd.MM.yyyy", pl)}, {Money(next.Payment)}");
            Add("Koniec spłaty", $"{schedule.EndDate.ToString("dd.MM.yyyy", pl)} (pozostało rat: {schedule.Installments.Count(i => i.Date > today)})");
        }

        Add("Notatki z Majątku", loan.Notes);

        // Kapitał zmienia się w dniu raty albo nadpłaty - wpis nosi ten dzień, więc między ratami się nie zmienia.
        var changed = schedule.Balances.Where(b => b.Date <= today).Select(b => (DateOnly?)b.Date).LastOrDefault() ?? loan.StartDate;
        (Category, LoanId, Title, Institution, Amount, Currency, AmountAsOf) = (RedFolderCategory.Liability, loan.Id, loan.Name,
            string.IsNullOrWhiteSpace(loan.Lender) ? null : loan.Lender.Trim(), schedule.BalanceOn(today), Currencies.Pln,
            changed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        Facts = FactsJson(facts);
        return this;
    }

    /// <summary>
    /// Dane ruchomości z Majątku we wpisie: pojazd w „Pojazdach”, reszta w „Kosztownościach”; nazwa, dzisiejsza wartość i szczegóły dla bliskich -
    /// rodzaj i waga kruszcu, zakup, skąd wartość, gdzie leży, a przy pojeździe numer rejestracyjny, VIN, polisa, badanie techniczne i warsztat.
    /// Informacje dopisane przez właściciela w teczce (gdzie są dokumenty i kluczyki, kontakt, notatki) zostają.
    /// </summary>
    public RedFolderEntry SyncWith(Movable movable, MovableValue value)
    {
        var pl = CultureInfo.GetCultureInfo("pl-PL");
        var facts = new List<RedFolderFact>();
        void Add(string label, string? text)
        {
            if (!string.IsNullOrWhiteSpace(text))
            {
                facts.Add(new RedFolderFact(label, text.Trim()));
            }
        }

        static string Join(params string?[] parts) => string.Join(", ", parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()));
        string Money(decimal amount) => amount.ToString("N2", pl) + " zł";
        string Date(DateOnly date) => date.ToString("dd.MM.yyyy", pl);

        var vehicle = movable.Kind == MovableKind.Vehicle;
        if (vehicle)
        {
            // Rodzaju nie powtarza - sekcja to „Pojazdy”; numer rejestracyjny jest tylko tu, nie w ogólnym polu „Numer”.
            Add("Numer rejestracyjny", movable.Registration);
            Add("VIN", movable.Vin);
            Add("Ubezpieczenie", Join(movable.Insurer, string.IsNullOrWhiteSpace(movable.PolicyNumber) ? null : $"polisa {movable.PolicyNumber.Trim()}",
                movable.InsuranceEnd is { } end ? $"do {Date(end)}" : null));
            Add("Badanie techniczne", movable.InspectionDue is { } due ? $"do {Date(due)}" : null);
            Add("Warsztat", movable.Workshop);
        }
        else
        {
            Add("Rodzaj", Join(movable.Kind.DisplayName(), movable.Kind.IsMetal() && movable.WeightText is { } weight ? $"czysty kruszec {weight}" : null,
                !movable.Kind.IsMetal() && movable.Pieces > 1 ? $"{movable.Pieces} szt." : null));
        }

        Add("Gdzie jest", movable.Location);
        Add("Zakup", Join(movable.PurchaseDate is { } bought ? Date(bought) : null, movable.PurchasePrice is { } price ? Money(price) : null));
        Add("Wartość we wpisie", value.Source switch
        {
            MovableValueSource.Market => "z notowań kruszcu (waga czystego kruszcu × cena uncji, przeliczona na złote)",
            MovableValueSource.Own => "wycena właściciela" + (movable.OwnValueDate is { } valued ? $" z {Date(valued)}" : string.Empty),
            MovableValueSource.Purchase => "cena zakupu (bez wyceny)",
            _ => null,
        });
        Add("Notatki z Majątku", movable.Notes);

        (Category, MovableId, Title, Identifier, Amount, Currency, AmountAsOf) = (vehicle ? RedFolderCategory.Vehicle : RedFolderCategory.Valuables, movable.Id,
            movable.Name, null, value.Pln, Currencies.Pln, null);
        Facts = FactsJson(facts);
        return this;
    }

    /// <summary>Dzień, na który kwota wpisu jest saldem konta z Majątku; null - kwota wpisana ręcznie.</summary>
    public DateOnly? AmountDate =>
        DateOnly.TryParseExact(AmountAsOf, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    /// <summary>Lokaty do zapisania we wpisie; bez lokat - null.</summary>
    public static string? DepositsJson(IEnumerable<RedFolderDeposit> deposits) => deposits.ToList() is { Count: > 0 } list ? JsonSerializer.Serialize(list) : null;

    /// <summary>Wpis dla konta z listy kont bankowych: nazwa, bank, jego strona, numer i waluta z konta.</summary>
    public static RedFolderEntry ForBankAccount(BankAccount account) => new RedFolderEntry
    {
        OwnerUserId = account.OwnerUserId,
        Category = RedFolderCategory.BankAccount,
        Title = account.Name,
        Website = account.Bank.Website(),
        BankAccountId = account.Id,
    }.SyncWith(account);

    /// <summary>
    /// Dane konta we wpisie: numer i waluta zawsze z konta; nazwa i bank idą za kontem, o ile wpis nie ma własnych, nadanych kiedyś
    /// w teczce (wpis z nazwą albo bankiem innym niż dotychczasowe na koncie zostaje bez zmian - nic nie ginie).
    /// </summary>
    /// <param name="previousName">Nazwa konta sprzed zmiany; null - konto się nie zmieniło.</param>
    /// <param name="previousBank">Bank konta sprzed zmiany (<see cref="BankAccount.BankLabel"/>); null - bez zmiany albo bez nazwy.</param>
    public RedFolderEntry SyncWith(BankAccount account, string? previousName = null, string? previousBank = null)
    {
        Identifier = BankAccountNumbers.Format(account.AccountNumber);
        Currency = account.Currency;
        if (previousName is not null && Title == previousName)
        {
            Title = account.Name;
        }

        if (account.HasBankName && (string.IsNullOrWhiteSpace(Institution) || Institution == previousBank))
        {
            Institution = account.BankLabel;
        }

        return this;
    }
}
