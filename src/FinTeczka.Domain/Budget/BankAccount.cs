using FinTeczka.Domain.Common;
using FinTeczka.Domain.Users;

namespace FinTeczka.Domain.Budget;

/// <summary>Bank, z którego pochodzi wyciąg - decyduje o ikonie i podpowiedzi formatu pliku.</summary>
public enum BankKind
{
    Other = 0,
    MBank = 1,
    Pekao = 2,
    Alior = 3,
    UniCredit = 4,
    Zen = 5,
    /// <summary>Gotówka (portfel, skarbonka) - konto bez wyciągów, operacje wpisuje się ręcznie.</summary>
    Cash = 6,
    PkoBp = 7,
    Ing = 8,
    Millennium = 9,
    /// <summary>Erste Bank Polska - dawny Santander Bank Polska (nazwa od 2026 r.), ten sam format wyciągów.</summary>
    Erste = 10,
    Revolut = 11,
    Wise = 12,
    Nest = 13,
    BnpParibas = 14,
}

public static class BankKindExtensions
{
    public static string DisplayName(this BankKind bank) => bank switch
    {
        BankKind.MBank => "mBank",
        BankKind.Pekao => "Bank Pekao",
        BankKind.Alior => "Alior Bank",
        BankKind.UniCredit => "UniCredit (oddział w Polsce)",
        BankKind.Zen => "ZEN",
        BankKind.Cash => "Gotówka",
        BankKind.PkoBp => "PKO BP",
        BankKind.Ing => "ING Bank Śląski",
        BankKind.Millennium => "Bank Millennium",
        BankKind.Erste => "Erste Bank Polska (dawny Santander)",
        BankKind.Revolut => "Revolut",
        BankKind.Wise => "Wise",
        BankKind.Nest => "Nest Bank",
        BankKind.BnpParibas => "BNP Paribas",
        _ => "Inny bank",
    };

    /// <summary>Strona banku - źródło ikony przy nazwach kont.</summary>
    public static string? Website(this BankKind bank) => bank switch
    {
        BankKind.MBank => "mbank.pl",
        BankKind.Pekao => "pekao.com.pl",
        BankKind.Alior => "aliorbank.pl",
        BankKind.UniCredit => "unicreditgroup.eu",
        BankKind.Zen => "zen.com",
        BankKind.PkoBp => "pkobp.pl",
        BankKind.Ing => "ing.pl",
        BankKind.Millennium => "bankmillennium.pl",
        BankKind.Erste => "santander.pl",
        BankKind.Revolut => "revolut.com",
        BankKind.Wise => "wise.com",
        BankKind.Nest => "nestbank.pl",
        BankKind.BnpParibas => "bnpparibas.pl",
        _ => null,
    };

    /// <summary>Banki z rozpoznawanym formatem wyciągu i gotówka - podpowiedzi w polu „Bank”.</summary>
    public static IReadOnlyList<BankKind> Known { get; } =
    [
        BankKind.MBank, BankKind.PkoBp, BankKind.Ing, BankKind.Pekao, BankKind.Erste, BankKind.Millennium, BankKind.Alior, BankKind.BnpParibas,
        BankKind.UniCredit, BankKind.Nest, BankKind.Revolut, BankKind.Wise, BankKind.Zen, BankKind.Cash,
    ];

    /// <summary>
    /// Bank wpisany tekstem: nazwa banku z listy znanych (bez względu na wielkość liter) daje jego rodzaj - z ikoną i rozpoznawaniem
    /// wyciągów - a każda inna zostaje własną nazwą przy rodzaju „inny bank”. Pusty tekst - inny bank bez nazwy.
    /// </summary>
    public static (BankKind Bank, string? Name) Parse(string? text)
    {
        var name = text?.Trim();
        if (string.IsNullOrEmpty(name) || string.Equals(name, BankKind.Other.DisplayName(), StringComparison.CurrentCultureIgnoreCase))
        {
            return (BankKind.Other, null);
        }

        foreach (var known in Known)
        {
            if (string.Equals(name, known.DisplayName(), StringComparison.CurrentCultureIgnoreCase) || string.Equals(name, known.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                return (known, null);
            }
        }

        return (BankKind.Other, name);
    }
}

public static class BankAccountNumbers
{
    /// <summary>
    /// Numer do czytania przez ludzi: NRB w grupach („61 1090 1014 0000 0712 1981 2874”), IBAN w grupach po 4 znaki („PL61 1090 …”),
    /// inny zapis (np. sama końcówka) bez zmian.
    /// </summary>
    public static string? Format(string? number)
    {
        if (string.IsNullOrWhiteSpace(number))
        {
            return null;
        }

        var compact = string.Concat(number.Where(char.IsLetterOrDigit)).ToUpperInvariant();
        if (compact.Length == 26 && compact.All(char.IsAsciiDigit))
        {
            return compact[..2] + " " + Groups(compact[2..]);
        }

        return compact.Length is >= 15 and <= 34 && char.IsAsciiLetter(compact[0]) && char.IsAsciiLetter(compact[1]) && compact[2..].All(char.IsAsciiLetterOrDigit)
               && char.IsAsciiDigit(compact[2]) && char.IsAsciiDigit(compact[3])
            ? Groups(compact)
            : number.Trim();
    }

    private static string Groups(string value) =>
        string.Join(' ', Enumerable.Range(0, (value.Length + 3) / 4).Select(i => value.Substring(i * 4, Math.Min(4, value.Length - i * 4))));
}

/// <summary>
/// Konto bankowe (osobiste, oszczędnościowe, lokacyjne, karta) - jedna lista dla całego programu: Wydatki liczą z niego wydatki i wpływy
/// z wyciągów, Majątek - saldo z wpisanych stanów i lokat pod kontem, czerwona teczka - wpis dla bliskich. Bez wpływu na wycenę portfela.
/// Prywatne: widzi je tylko właściciel. Konto zlikwidowane trafia do archiwum (<see cref="IsArchived"/>): znika z list, majątku i teczki,
/// a jego operacje zostają w historii wydatków.
/// </summary>
public class BankAccount : Entity, ISealedEntity
{
    public Guid OwnerUserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public BankKind Bank { get; set; }
    /// <summary>Nazwa banku wpisana przez użytkownika, gdy banku nie ma na liście znanych (<see cref="BankKind.Other"/>); null - bez nazwy.</summary>
    public string? BankName { get; set; }
    /// <summary>Instytucja z listy użytkownika (bank), która prowadzi konto; null - nieprzypisane (np. gotówka).</summary>
    public Guid? InstitutionId { get; set; }
    public string Currency { get; set; } = Currencies.Pln;
    /// <summary>Numer rachunku (cały albo końcówka) - przelewy na własne konta nie liczą się jako wydatki.</summary>
    public string? AccountNumber { get; set; }
    /// <summary>Oznaczenie rachunku w plikach banku (np. „eKonto 1234 ... 5678”) - kolejne importy trafiają na to konto same.</summary>
    public string? SourceKey { get; set; }
    /// <summary>Ręczne przypisanie kolumn pliku (JSON), gdy format nie został rozpoznany - użyte przy kolejnych importach.</summary>
    public string? ImportLayoutJson { get; set; }
    /// <summary>Odciski operacji skasowanych przez użytkownika (po jednym w wierszu) - ponowny import tego okresu ich nie przywraca.</summary>
    public string? DeletedExternalIds { get; set; }
    public bool IsArchived { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>Nazwa, nazwa banku, numer rachunku, oznaczenie w plikach banku, układ kolumn i odciski skasowanych operacji - kluczem wydatków właściciela.</summary>
    public string? Sealed { get; set; }

    /// <summary>Bank do pokazania: nazwa wpisana przez użytkownika albo nazwa banku z listy („Inny bank”, gdy nie podano żadnej).</summary>
    public string BankLabel => string.IsNullOrWhiteSpace(BankName) ? Bank.DisplayName() : BankName;

    /// <summary>Bank znany z nazwy - wpisany przez użytkownika albo z listy; false dla „innego banku” bez nazwy.</summary>
    public bool HasBankName => Bank != BankKind.Other || !string.IsNullOrWhiteSpace(BankName);
}

/// <summary>
/// Lokata pod kontem bankowym: kwota odłożona z konta na określony czas - po zakończeniu pieniądze wracają na konto, więc lokata liczy się
/// do majątku tylko w czasie trwania (od dnia założenia do dnia przed zakończeniem). Waluta jak na koncie.
/// </summary>
public sealed record BankDeposit
{
    /// <summary>Podatek od odsetek (Belki), potrącany przez bank przy wypłacie.</summary>
    public const decimal InterestTaxRate = 0.19m;

    public Guid Id { get; init; }
    public Guid BankAccountId { get; init; }
    public string Name { get; init; } = string.Empty;
    public decimal Amount { get; init; }
    public DateOnly StartDate { get; init; }
    /// <summary>Dzień zakończenia - tego dnia pieniądze są już z powrotem na koncie; null - lokata bez terminu (do usunięcia).</summary>
    public DateOnly? EndDate { get; init; }
    /// <summary>Oprocentowanie roczne w procentach; null - nieznane.</summary>
    public decimal? RatePercent { get; init; }

    public bool IsActiveOn(DateOnly date) => date >= StartDate && (EndDate is null || date < EndDate);

    /// <summary>
    /// Szacunek odsetek na koniec (odsetki proste za rzeczywistą liczbę dni, rok 365 dni); dla zwykłego konta po podatku 19% (Belki),
    /// a dla konta OKI (<paramref name="taxFree"/> = true) bez podatku Belki; null - bez terminu albo oprocentowania.
    /// </summary>
    public decimal? NetInterestAtEnd(bool taxFree = false) => EndDate is { } end && RatePercent is { } rate
        ? Math.Round(Amount * rate / 100m * (end.DayNumber - StartDate.DayNumber) / 365m * (taxFree ? 1m : 1m - InterestTaxRate), 2)
        : null;
}

/// <summary>Rodzaj operacji na koncie bankowym z punktu widzenia budżetu.</summary>
public enum BankTransactionKind
{
    /// <summary>Wydatek - liczy się do średnich miesięcznych wydatków.</summary>
    Expense = 0,
    /// <summary>Wpływ (wynagrodzenie, odsetki, zwrot).</summary>
    Income = 1,
    /// <summary>Przelew między własnymi kontami albo na rachunek inwestycyjny - pomijany w wydatkach i wpływach.</summary>
    Transfer = 2,
    /// <summary>Pominięta przez użytkownika (np. wydatek pokryty potem przez kogoś innego) - nie liczy się do wydatków ani wpływów.</summary>
    Excluded = 3,
    /// <summary>Zwrot zakupu (np. zwrot do sklepu) - nie jest wpływem; pomniejsza powiązany zakup w jego miesiącu (<see cref="BankTransaction.RefundOfId"/>).</summary>
    Refund = 4,
}

public static class BankTransactionKindExtensions
{
    public static string DisplayName(this BankTransactionKind kind) => kind switch
    {
        BankTransactionKind.Expense => "Wydatek",
        BankTransactionKind.Income => "Wpływ",
        BankTransactionKind.Transfer => "Przelew własny",
        BankTransactionKind.Refund => "Zwrot zakupu",
        _ => "Pominięta",
    };
}

/// <summary>Operacja z wyciągu bankowego.</summary>
public class BankTransaction : Entity, ISealedEntity
{
    public Guid OwnerUserId { get; set; }
    public Guid BankAccountId { get; set; }
    public DateOnly Date { get; set; }
    /// <summary>Kwota ze znakiem (wydatek - ujemna) w walucie <see cref="Currency"/>.</summary>
    public decimal Amount { get; set; }
    public string Currency { get; set; } = Currencies.Pln;
    /// <summary>Kwota w złotych (dla walut - kurs średni NBP z poprzedniego dnia roboczego); null - brak kursu.</summary>
    public decimal? AmountPln { get; set; }
    public string Description { get; set; } = string.Empty;
    public string? Counterparty { get; set; }
    public string? CounterpartyAccount { get; set; }
    /// <summary>Kategoria nadana przez bank (np. mBank) - podpowiedź dla kategorii FinTeczka.</summary>
    public string? Category { get; set; }
    /// <summary>Kategoria FinTeczka (klucz wbudowanej albo własnej, <see cref="BudgetCategories"/>); null - bez kategorii.</summary>
    public string? CategoryKey { get; set; }
    /// <summary>Kategoria ustawiona ręcznie - rozpoznawanie automatyczne jej nie zmienia.</summary>
    public bool CategorySetByUser { get; set; }
    public BankTransactionKind Kind { get; set; }
    /// <summary>Rodzaj ustawiony ręcznie - automatyczne rozpoznawanie go nie zmienia.</summary>
    public bool KindSetByUser { get; set; }
    /// <summary>Część wydatku pokryta przez innych (np. oddana gotówką) w walucie operacji - do wydatków liczy się tylko reszta.</summary>
    public decimal? CoveredAmount { get; set; }
    /// <summary>Notatka użytkownika, np. kto pokrył wydatek albo dlaczego operacja jest pominięta.</summary>
    public string? Note { get; set; }
    /// <summary>Przy zwrocie (<see cref="BankTransactionKind.Refund"/>) - zakup, którego dotyczy.</summary>
    public Guid? RefundOfId { get; set; }
    /// <summary>Przy zakupie - suma powiązanych zwrotów w walucie operacji (wyliczana); do wydatków liczy się tylko reszta.</summary>
    public decimal? RefundedAmount { get; set; }
    /// <summary>Odcisk operacji - ponowny import tego samego okresu nie tworzy duplikatów.</summary>
    public string ExternalId { get; set; } = string.Empty;
    public Guid? ImportBatchId { get; set; }
    public DateTime ImportedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>Kwoty, opis, kontrahent, jego rachunek, kategorie, notatka i odcisk - kluczem wydatków właściciela (<see cref="ISealedEntity"/>).</summary>
    public string? Sealed { get; set; }

    /// <summary>Początek odcisku operacji wpisanej ręcznie.</summary>
    public const string ManualPrefix = "manual:";

    /// <summary>Operacja wpisana ręcznie (nie z wyciągu) - można ją zmienić w całości.</summary>
    public bool IsManual => ExternalId.StartsWith(ManualPrefix, StringComparison.Ordinal);
}
