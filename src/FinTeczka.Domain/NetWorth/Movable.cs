using System.Globalization;
using FinTeczka.Domain.Common;

namespace FinTeczka.Domain.NetWorth;

/// <summary>Rodzaj ruchomości: kruszec z notowaniami, kamienie, biżuteria, pojazd, kolekcja albo inna rzecz wartościowa.</summary>
public enum MovableKind
{
    Gold = 0,
    Silver = 1,
    Platinum = 2,
    Palladium = 3,
    Gemstone = 4,
    Jewelry = 5,
    Vehicle = 6,
    Collection = 7,
    Other = 99,
}

/// <summary>Jednostka wagi czystego kruszcu: gramy albo uncje trojańskie (jak na monetach bulionowych).</summary>
public enum MetalWeightUnit
{
    Gram = 0,
    TroyOunce = 1,
}

/// <summary>Skąd jest dzisiejsza wartość ruchomości.</summary>
public enum MovableValueSource
{
    /// <summary>Bez wartości - ani ceny zakupu, ani wyceny.</summary>
    None = 0,
    /// <summary>Cena zakupu (brak notowań i własnej wyceny).</summary>
    Purchase = 1,
    /// <summary>Waga czystego kruszcu × notowanie kruszcu w złotych.</summary>
    Market = 2,
    /// <summary>Wycena wpisana przez właściciela (np. cena odkupu mennicy, wycena rzeczoznawcy).</summary>
    Own = 3,
}

public static class MovableKindExtensions
{
    public static string DisplayName(this MovableKind kind) => kind switch
    {
        MovableKind.Gold => "Złoto",
        MovableKind.Silver => "Srebro",
        MovableKind.Platinum => "Platyna",
        MovableKind.Palladium => "Pallad",
        MovableKind.Gemstone => "Kamienie szlachetne",
        MovableKind.Jewelry => "Biżuteria",
        MovableKind.Vehicle => "Pojazd",
        MovableKind.Collection => "Kolekcja",
        _ => "Inne",
    };

    /// <summary>Kruszec z notowaniami - wartość z wagi czystego kruszcu i notowania (<see cref="PreciousMetals"/>).</summary>
    public static bool IsMetal(this MovableKind kind) => kind is MovableKind.Gold or MovableKind.Silver or MovableKind.Platinum or MovableKind.Palladium;

    public static string Label(this MetalWeightUnit unit) => unit == MetalWeightUnit.TroyOunce ? "oz" : "g";

    public static string DisplayName(this MovableValueSource source) => source switch
    {
        MovableValueSource.Market => "z notowań",
        MovableValueSource.Own => "własna wycena",
        MovableValueSource.Purchase => "cena zakupu",
        _ => "bez wartości",
    };
}

/// <summary>
/// Ruchomość w Majątku: kruszec (złoto, srebro, platyna, pallad - monety i sztabki), kamienie szlachetne, biżuteria, pojazd, kolekcja albo
/// inna rzecz wartościowa. Kwoty w złotych za wszystkie sztuki razem. Lista jest w ustawieniu użytkownika (JSON, kluczem wydatków - jak kredyty)
/// i trafia samoczynnie do czerwonej teczki: pojazdy do „Pojazdów”, reszta do „Kosztowności”.
/// </summary>
public sealed record Movable
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public MovableKind Kind { get; init; }

    /// <summary>Liczba sztuk (monet, sztabek) - waga kruszcu i kwoty dotyczą wszystkich razem.</summary>
    public int Pieces { get; init; } = 1;

    /// <summary>Waga czystego kruszcu w jednej sztuce (np. 31,1035 g albo 1 oz w uncji złota) - tylko przy kruszcach.</summary>
    public decimal? FineWeight { get; init; }

    public MetalWeightUnit WeightUnit { get; init; }

    public DateOnly? PurchaseDate { get; init; }

    /// <summary>Cena zakupu wszystkich sztuk w złotych.</summary>
    public decimal? PurchasePrice { get; init; }

    /// <summary>Własna wycena wszystkich sztuk w złotych - zastępuje wartość z notowań i cenę zakupu.</summary>
    public decimal? OwnValue { get; init; }

    /// <summary>Dzień własnej wyceny.</summary>
    public DateOnly? OwnValueDate { get; init; }

    /// <summary>Gdzie leży rzecz albo jej dokumenty (sejf, skrytka bankowa, garaż).</summary>
    public string? Location { get; init; }

    public string? Notes { get; init; }

    // ------------------------------------------------ pojazd

    /// <summary>Numer rejestracyjny pojazdu.</summary>
    public string? Registration { get; init; }

    /// <summary>Numer VIN pojazdu.</summary>
    public string? Vin { get; init; }

    /// <summary>Ubezpieczyciel pojazdu (OC/AC).</summary>
    public string? Insurer { get; init; }

    public string? PolicyNumber { get; init; }

    /// <summary>Ostatni dzień ochrony z polisy - termin w kalendarzu.</summary>
    public DateOnly? InsuranceEnd { get; init; }

    /// <summary>Termin badania technicznego - termin w kalendarzu.</summary>
    public DateOnly? InspectionDue { get; init; }

    /// <summary>Warsztat, który zna pojazd (nazwa, telefon).</summary>
    public string? Workshop { get; init; }

    /// <summary>Waga czystego kruszcu wszystkich sztuk w uncjach trojańskich; null - nie kruszec albo bez wagi.</summary>
    public decimal? TroyOunces => Kind.IsMetal() && FineWeight is > 0 and var weight ? PreciousMetals.TroyOunces(weight * Pieces, WeightUnit) : null;

    /// <summary>Opis wagi kruszcu, np. „10 × 31,1 g” albo „1 oz”; null - nie kruszec albo bez wagi.</summary>
    public string? WeightText
    {
        get
        {
            if (!Kind.IsMetal() || FineWeight is not { } weight || weight <= 0)
            {
                return null;
            }

            var text = $"{weight.ToString("0.####", CultureInfo.GetCultureInfo("pl-PL"))} {WeightUnit.Label()}";
            return Pieces > 1 ? $"{Pieces} × {text}" : text;
        }
    }
}

/// <summary>Dzisiejsza wartość ruchomości w złotych i jej źródło.</summary>
public sealed record MovableValue(decimal? Pln, MovableValueSource Source);

/// <summary>Kruszce z notowaniami: kontrakty terminowe w dolarach za uncję trojańską (jak złoto na liście domyślnej notowań).</summary>
public static class PreciousMetals
{
    /// <summary>Uncja trojańska w gramach.</summary>
    public const decimal GramsPerTroyOunce = 31.1034768m;

    /// <summary>Waluta notowań kruszców.</summary>
    public const string Currency = "USD";

    /// <summary>Notowania kruszców: symbol źródła, symbol i nazwa waloru.</summary>
    public static readonly IReadOnlyList<(MovableKind Kind, string QuoteSymbol, string Symbol, string Name)> Quotes =
    [
        (MovableKind.Gold, "GC=F", "ZŁOTO", "Złoto (kontrakt)"),
        (MovableKind.Silver, "SI=F", "SREBRO", "Srebro (kontrakt)"),
        (MovableKind.Platinum, "PL=F", "PLATYNA", "Platyna (kontrakt)"),
        (MovableKind.Palladium, "PA=F", "PALLAD", "Pallad (kontrakt)"),
    ];

    /// <summary>Symbol notowań kruszcu; null - rodzaj bez notowań.</summary>
    public static string? QuoteSymbol(MovableKind kind) => Quotes.FirstOrDefault(q => q.Kind == kind).QuoteSymbol;

    public static decimal TroyOunces(decimal weight, MetalWeightUnit unit) => unit == MetalWeightUnit.TroyOunce ? weight : weight / GramsPerTroyOunce;

    /// <summary>
    /// Dzisiejsza wartość: własna wycena, a bez niej - przy kruszcu z wagą i notowaniem waga czystego kruszcu × cena uncji w złotych,
    /// w pozostałych przypadkach cena zakupu.
    /// </summary>
    /// <param name="ouncePln">Cena uncji trojańskiej kruszcu w złotych; null - brak notowania albo kursu dolara.</param>
    public static MovableValue Value(Movable movable, decimal? ouncePln)
    {
        if (movable.OwnValue is { } own)
        {
            return new MovableValue(own, MovableValueSource.Own);
        }

        if (movable.TroyOunces is { } ounces && ouncePln is > 0 and var price)
        {
            return new MovableValue(MoneyMath.Round2(ounces * price), MovableValueSource.Market);
        }

        return movable.PurchasePrice is { } paid ? new MovableValue(paid, MovableValueSource.Purchase) : new MovableValue(null, MovableValueSource.None);
    }
}
