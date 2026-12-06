using FinTeczka.Domain.Common;
using FinTeczka.Domain.Users;

namespace FinTeczka.Domain.Estates;

/// <summary>Rodzaj nieruchomości.</summary>
public enum EstateKind
{
    House = 0,
    Apartment = 1,
    Plot = 2,
    Commercial = 3,
    Garage = 4,
    Other = 5,
}

/// <summary>Rodzaj przeglądu - z domyślnym odstępem między przeglądami.</summary>
public enum InspectionKind
{
    /// <summary>Przewody kominowe (dymowe, spalinowe, wentylacyjne) - Prawo budowlane, art. 62 ust. 1 pkt 1, co najmniej raz w roku.</summary>
    Chimney = 0,
    /// <summary>Instalacja gazowa - art. 62 ust. 1 pkt 1, co najmniej raz w roku.</summary>
    Gas = 1,
    /// <summary>Instalacja elektryczna i piorunochronna - art. 62 ust. 1 pkt 2, co najmniej raz na 5 lat.</summary>
    Electrical = 2,
    /// <summary>Stan techniczny i przydatność do użytkowania budynku - art. 62 ust. 1 pkt 2, co najmniej raz na 5 lat.</summary>
    Building = 3,
    /// <summary>Elementy budynku narażone na warunki atmosferyczne (dach, elewacja) - co roku, poza domami jednorodzinnymi.</summary>
    BuildingAnnual = 4,
    /// <summary>Kocioł, piec albo pompa ciepła - serwis (zwykle warunek gwarancji), nie przegląd budowlany.</summary>
    Heating = 5,
    /// <summary>Klimatyzacja albo rekuperacja - serwis.</summary>
    AirConditioning = 6,
    Other = 7,
}

/// <summary>Wpis najmu: przychód (czynsz), koszt (np. naprawy, opłaty) albo podatek (ryczałt od przychodów z najmu).</summary>
public enum EstateEntryKind
{
    Income = 0,
    Cost = 1,
    Tax = 2,
}

public static class EstateKindExtensions
{
    public static string DisplayName(this EstateKind kind) => kind switch
    {
        EstateKind.House => "Dom",
        EstateKind.Apartment => "Mieszkanie",
        EstateKind.Plot => "Działka",
        EstateKind.Commercial => "Lokal użytkowy",
        EstateKind.Garage => "Garaż / miejsce postojowe",
        _ => "Inna",
    };

    public static string DisplayName(this InspectionKind kind) => kind switch
    {
        InspectionKind.Chimney => "Kominiarski",
        InspectionKind.Gas => "Instalacja gazowa",
        InspectionKind.Electrical => "Instalacja elektryczna i odgromowa",
        InspectionKind.Building => "Stan techniczny budynku (5-letni)",
        InspectionKind.BuildingAnnual => "Budynek - przegląd roczny",
        InspectionKind.Heating => "Kocioł / pompa ciepła",
        InspectionKind.AirConditioning => "Klimatyzacja / rekuperacja",
        _ => "Inny",
    };

    /// <summary>Domyślny odstęp do następnego przeglądu w miesiącach.</summary>
    public static int DefaultIntervalMonths(this InspectionKind kind) => kind switch
    {
        InspectionKind.Electrical or InspectionKind.Building => 60,
        _ => 12,
    };

    /// <summary>Skąd obowiązek (albo że to tylko serwis) - podpowiedź przy wyborze rodzaju przeglądu.</summary>
    public static string Hint(this InspectionKind kind) => kind switch
    {
        InspectionKind.Chimney => "Obowiązkowy co najmniej raz w roku (Prawo budowlane, art. 62) - także w domu jednorodzinnym; wykonuje mistrz kominiarski.",
        InspectionKind.Gas => "Obowiązkowy co najmniej raz w roku (Prawo budowlane, art. 62) - także w domu jednorodzinnym.",
        InspectionKind.Electrical => "Obowiązkowy co najmniej raz na 5 lat (Prawo budowlane, art. 62) - instalacja elektryczna i piorunochronna.",
        InspectionKind.Building => "Obowiązkowy co najmniej raz na 5 lat (Prawo budowlane, art. 62) - stan techniczny i przydatność budynku do użytkowania.",
        InspectionKind.BuildingAnnual => "Coroczne sprawdzenie dachu, elewacji i obróbek (art. 62) - właściciel domu jednorodzinnego jest z niego zwolniony.",
        InspectionKind.Heating => "Serwis urządzenia - zwykle warunek gwarancji producenta, nie przegląd budowlany.",
        InspectionKind.AirConditioning => "Serwis urządzenia - zalecany co roku.",
        _ => "Własny rodzaj przeglądu - nazwa i odstęp do następnego do wpisania.",
    };

    public static string DisplayName(this EstateEntryKind kind) => kind switch
    {
        EstateEntryKind.Income => "Przychód",
        EstateEntryKind.Cost => "Koszt",
        _ => "Podatek",
    };
}

/// <summary>
/// Nieruchomość (Opis.txt pkt 48) - prywatna, tylko dla właściciela; należą do niej liczniki mediów, przeglądy, ubezpieczenia i wpisy najmu.
/// Wrażliwe pola są w zaszyfrowanym pakiecie (klucz obszaru mediów).
/// </summary>
public class Estate : Entity, ISealedEntity
{
    /// <summary>Nazwa nieruchomości, do której trafiają liczniki sprzed nieruchomości (dawne menu Media).</summary>
    public const string DefaultName = "Moja nieruchomość";

    public Guid OwnerUserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public EstateKind Kind { get; set; }
    public string? Address { get; set; }
    /// <summary>Numer księgi wieczystej (np. „KR1P/00012345/6”).</summary>
    public string? LandRegistryNumber { get; set; }
    /// <summary>Numer działki ewidencyjnej.</summary>
    public string? PlotNumber { get; set; }
    /// <summary>Powierzchnia użytkowa w m².</summary>
    public decimal? Area { get; set; }
    /// <summary>Powierzchnia działki w m² (Opis.txt pkt 51) - gruntu pod domem albo samej działki; mieszkanie zwykle jej nie ma.</summary>
    public decimal? PlotArea { get; set; }
    public int? YearBuilt { get; set; }
    public DateOnly? PurchaseDate { get; set; }
    public decimal? PurchasePrice { get; set; }
    /// <summary>Szacowana wartość dziś - do stopy zwrotu z najmu (bez niej - cena zakupu).</summary>
    public decimal? EstimatedValue { get; set; }
    /// <summary>Wynajmowana - pokazuje najem i liczy jego dochód w analizach (Wskaźniki → Dochód pasywny).</summary>
    public bool IsRented { get; set; }
    public string? Notes { get; set; }
    public int SortOrder { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>Zaszyfrowany pakiet wrażliwych pól (nazwa, adres, księga wieczysta, kwoty, notatki); null - wiersz jawny.</summary>
    public string? Sealed { get; set; }

    /// <summary>Wartość do stopy zwrotu z najmu: szacowana, a bez niej cena zakupu.</summary>
    public decimal? ValueForYield => EstimatedValue ?? PurchasePrice;
}

/// <summary>Wykonany przegląd: data, następny po <see cref="IntervalMonths"/> miesiącach (0 - bez następnego), wykonawca i koszt.</summary>
public class EstateInspection : Entity, ISealedEntity
{
    public Guid OwnerUserId { get; set; }
    public Guid EstateId { get; set; }
    public InspectionKind Kind { get; set; }
    /// <summary>Nazwa przeglądu rodzaju <see cref="InspectionKind.Other"/> (przy innych - opcjonalne doprecyzowanie).</summary>
    public string? Title { get; set; }
    public DateOnly Date { get; set; }
    public int IntervalMonths { get; set; }
    public string? Performer { get; set; }
    public decimal? Cost { get; set; }
    public string? Note { get; set; }
    public string? Sealed { get; set; }

    public DateOnly? NextDate => IntervalMonths > 0 ? Date.AddMonths(IntervalMonths) : null;

    /// <summary>Nazwa do wyświetlenia: własna przy rodzaju „Inny”, inaczej nazwa rodzaju.</summary>
    public string DisplayName => Kind == InspectionKind.Other && !string.IsNullOrWhiteSpace(Title) ? Title : Kind.DisplayName();
}

/// <summary>Polisa ubezpieczenia nieruchomości: ubezpieczyciel, numer, zakres, okres, składka i suma ubezpieczenia.</summary>
public class EstateInsurance : Entity, ISealedEntity
{
    public Guid OwnerUserId { get; set; }
    public Guid EstateId { get; set; }
    public string Insurer { get; set; } = string.Empty;
    public string? PolicyNumber { get; set; }
    /// <summary>Zakres, np. „mury, ruchomości, OC w życiu prywatnym”.</summary>
    public string? Scope { get; set; }
    public DateOnly StartDate { get; set; }
    public DateOnly EndDate { get; set; }
    /// <summary>Składka za cały okres polisy.</summary>
    public decimal? Premium { get; set; }
    public decimal? SumInsured { get; set; }
    public string? Note { get; set; }
    public string? Sealed { get; set; }
}

/// <summary>Wpis najmu: przychód, koszt albo podatek w złotych (kwota dodatnia - znaczenie daje rodzaj).</summary>
public class EstateEntry : Entity, ISealedEntity
{
    public Guid OwnerUserId { get; set; }
    public Guid EstateId { get; set; }
    public DateOnly Date { get; set; }
    public EstateEntryKind Kind { get; set; }
    public decimal Amount { get; set; }
    public string? Note { get; set; }
    public string? Sealed { get; set; }
}
