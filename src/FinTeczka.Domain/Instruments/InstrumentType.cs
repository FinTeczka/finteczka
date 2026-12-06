namespace FinTeczka.Domain.Instruments;

public enum InstrumentType
{
    Stock = 0,
    Etf = 1,
    Bond = 2,
    TreasuryBond = 3,
    Index = 4,
    Fund = 5,
    Crypto = 6,
    Currency = 7,
    Commodity = 8,
    /// <summary>Kontrakt CFD - wynik rozliczany gotówkowo, bez pozycji na rachunku papierów.</summary>
    Cfd = 9,
    /// <summary>Kontrakt terminowy (futures) - wynik rozliczany gotówkowo, bez pozycji na rachunku papierów.</summary>
    Future = 10,
    /// <summary>
    /// Opcja na akcje albo ETF (np. z Interactive Brokers) - warunki kontraktu w <see cref="Instrument.Option"/>. Pozycja długa (kupiona) albo
    /// krótka (wystawiona); liczba w akcjach (kontrakty × mnożnik), kurs za akcję.
    /// </summary>
    Option = 11,
    Other = 99,
}

public static class InstrumentTypeExtensions
{
    public static string DisplayName(this InstrumentType type) => type switch
    {
        InstrumentType.Stock => "Akcje",
        InstrumentType.Etf => "ETF",
        InstrumentType.Bond => "Obligacje",
        InstrumentType.TreasuryBond => "Obligacje skarbowe",
        InstrumentType.Index => "Indeks",
        InstrumentType.Fund => "Fundusz",
        InstrumentType.Crypto => "Kryptowaluta",
        InstrumentType.Currency => "Waluta",
        InstrumentType.Commodity => "Surowiec",
        InstrumentType.Cfd => "Kontrakt CFD",
        InstrumentType.Future => "Kontrakt terminowy",
        InstrumentType.Option => "Opcja",
        _ => "Inne",
    };

    /// <summary>Czy instrument może być przedmiotem transakcji na rachunku papierów.</summary>
    public static bool IsTradable(this InstrumentType type) => type is not InstrumentType.Index and not InstrumentType.Currency && !type.IsCashSettledDerivative();

    /// <summary>Instrument pochodny rozliczany gotówkowo (CFD, kontrakt terminowy) - wynik zamiast pozycji, bez wyszukiwania notowań.</summary>
    public static bool IsCashSettledDerivative(this InstrumentType type) => type is InstrumentType.Cfd or InstrumentType.Future;

    /// <summary>
    /// Walor, który można wystawić (sprzedać bez posiadania) - pozycja krótka z partiami do odkupu (<see cref="InstrumentType.Option"/>).
    /// Sprzedaż ponad stan innych walorów to brak nabycia w historii, a nie pozycja krótka.
    /// </summary>
    public static bool AllowsShort(this InstrumentType type) => type == InstrumentType.Option;

    /// <summary>
    /// Walor poza strukturą portfela (alokacja, sektory, kraje, rebalansowanie, składy funduszy) - opcja to zakład na cenę innego waloru, a nie
    /// jego część; wartość wystawionej opcji jest ujemna.
    /// </summary>
    public static bool IsOutsideAllocation(this InstrumentType type) => type == InstrumentType.Option;
}
