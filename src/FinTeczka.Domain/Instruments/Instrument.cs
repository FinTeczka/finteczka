using FinTeczka.Domain.Common;

namespace FinTeczka.Domain.Instruments;

/// <summary>
/// Instrument finansowy (ticker). Baza główna (<see cref="OwnerUserId"/> = null) jest wspólna dla wszystkich użytkowników - dane rynkowe
/// z Yahoo; każdy użytkownik widzi ją przez własne zmiany (<see cref="InstrumentOverride"/>), które bazy głównej nie naruszają.
/// Walor dodany ręcznie (spoza Yahoo) jest prywatny - widzi go tylko autor.
/// </summary>
public class Instrument : Entity
{
    /// <summary>Właściciel waloru prywatnego (dodanego ręcznie albo kopii z własnymi notowaniami); null - baza główna.</summary>
    public Guid? OwnerUserId { get; set; }

    /// <summary>Kopia do widoku użytkownika (z jego zmianami) - zmiany kopii nie trafiają do bazy.</summary>
    public Instrument CloneForView() => (Instrument)MemberwiseClone();

    /// <summary>
    /// Bez ostatniego notowania (kurs, pola dnia, notowanie poza sesją) - notowanie pobrane dawniej z usługi danych (<see cref="DataOrigin.Hub"/>)
    /// w kopii zapasowej i po usunięciu tych danych przez administratora. Historia ładowania zostaje - dotyczy świec, nie notowania.
    /// </summary>
    public void ClearQuote()
    {
        (LastPrice, PreviousClose, DayHigh, DayLow, Volume) = (null, null, null, null, null);
        (LastPriceTimeUtc, QuoteUpdatedAtUtc, QuoteSource, QuoteOrigin) = (null, null, null, DataOrigin.Local);
        (ExtendedPrice, ExtendedPriceTimeUtc, ExtendedSession) = (null, null, null);
    }

    /// <summary>Walor widoczny dla użytkownika: z bazy głównej albo jego prywatny.</summary>
    public bool IsVisibleTo(Guid userId) => OwnerUserId is null || OwnerUserId == userId;

    /// <summary>Ticker wyświetlany użytkownikowi, np. "PKN", "AAPL", "WIG20".</summary>
    public string Symbol { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Isin { get; set; }
    /// <summary>Giełda notowań, np. "WSE", "NASDAQ", "XETRA".</summary>
    public string? Exchange { get; set; }
    public string Currency { get; set; } = Currencies.Pln;
    public InstrumentType Type { get; set; }

    /// <summary>Polska nazwa rodzaju - do filtrów tabel (wyszukiwarka filtra szuka w tekście pola). Wyliczana, bez zapisu w bazie.</summary>
    public string TypeName => Type.DisplayName();

    /// <summary>Symbol u dostawcy notowań (Yahoo), np. "PKN.WA". Brak = instrument wyceniany ręcznie.</summary>
    public string? QuoteSymbol { get; set; }

    /// <summary>Kraj emitenta (ISO 3166 alfa-2) - potrzebny do PIT/ZG.</summary>
    public string? Country { get; set; }
    public string? Sector { get; set; }
    public string? Website { get; set; }

    /// <summary>Na domyślnej liście obserwowanych - kopiowanej użytkownikowi przy pierwszym użyciu (listy są prywatne, <see cref="WatchlistItem"/>).</summary>
    public bool IsWatched { get; set; }
    public int WatchOrder { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>Kto dodał walor ręcznie; null - z wyszukiwarki notowań, z importu albo sprzed zapisywania autora.</summary>
    public Guid? CreatedByUserId { get; set; }

    /// <summary>
    /// Wpis ręczny użytkownika bez roli administratora - do sprawdzenia: katalog jest wspólny, a importy innych mogą się z nim związać.
    /// Zdejmuje go administrator (edycja, „Sprawdzony” albo scalenie z innym walorem).
    /// </summary>
    public bool NeedsReview { get; set; }

    // --- Ostatnie notowanie (aktualizowane przez usługę odświeżania) ---
    public decimal? LastPrice { get; set; }
    public decimal? PreviousClose { get; set; }
    public decimal? DayHigh { get; set; }
    public decimal? DayLow { get; set; }
    public long? Volume { get; set; }
    public DateTime? LastPriceTimeUtc { get; set; }
    public DateTime? QuoteUpdatedAtUtc { get; set; }
    /// <summary>Źródło ostatniego notowania: null = dostawca podstawowy (Yahoo), inaczej nazwa źródła zapasowego.</summary>
    public string? QuoteSource { get; set; }
    /// <summary>Pochodzenie ostatniego notowania (<see cref="LastPrice"/> i pól dnia).</summary>
    public DataOrigin QuoteOrigin { get; set; }
    public DateOnly? HistoryLoadedUntil { get; set; }
    /// <summary>Od jakiej daty pobrano historię notowań (pobieranie wstecz tylko raz - także dla instrumentów notowanych krócej).</summary>
    public DateOnly? HistoryLoadedFrom { get; set; }
    /// <summary>Własna formuła ceny do arkusza Google (zapasowe źródło), gdy automatyczny symbol Google Finance nie istnieje - wynik w walucie instrumentu.</summary>
    public string? BackupQuoteFormula { get; set; }

    /// <summary>
    /// Wartość nominalna jednej obligacji (np. 100 albo 1000 zł) - tylko <see cref="InstrumentType.Bond"/>. Obligacje na Catalyst są notowane
    /// w procentach nominału, a walor ma cenę jednej sztuki: kurs z pliku × nominał / 100 (<see cref="PercentOfNominalFactor"/>).
    /// </summary>
    public decimal? NominalValue { get; set; }

    /// <summary>
    /// Mnożnik kursu w procentach nominału na cenę jednej obligacji; null - walor nie jest obligacją z wartością nominalną (kurs to cena sztuki).
    /// Cena czysta - bez narosłych odsetek, których program nie liczy dla obligacji spoza listy skarbowej.
    /// </summary>
    public decimal? PercentOfNominalFactor => Type == InstrumentType.Bond && NominalValue is > 0 and var nominal ? nominal / 100m : null;

    // --- Warunki opcji (tylko InstrumentType.Option) - jawne kolumny, dane publiczne jak symbol ---
    /// <summary>Walor bazowy opcji w katalogu (null - nie ma go w katalogu albo nie dopasowano).</summary>
    public Guid? UnderlyingInstrumentId { get; set; }
    /// <summary>Symbol instrumentu bazowego, np. „AAPL”, „BRK B” - także bez waloru bazowego w katalogu.</summary>
    public string? UnderlyingSymbol { get; set; }
    public OptionRight? OptionRight { get; set; }
    /// <summary>Cena wykonania w walucie waloru.</summary>
    public decimal? StrikePrice { get; set; }
    /// <summary>Termin wygaśnięcia (ostatni dzień obrotu).</summary>
    public DateOnly? ExpiryDate { get; set; }
    /// <summary>Liczba akcji na kontrakt (zwykle 100); null - 100.</summary>
    public decimal? ContractMultiplier { get; set; }

    /// <summary>Warunki opcji; null - walor nie jest opcją albo brakuje warunków (wpis niepełny).</summary>
    public OptionContract? Option => Type == InstrumentType.Option && UnderlyingSymbol is { Length: > 0 } underlying && OptionRight is { } right
        && StrikePrice is > 0 and var strike && ExpiryDate is { } expiry
            ? new OptionContract(underlying, right, strike, expiry, ContractMultiplier is > 0 and var multiplier ? multiplier : OptionContract.DefaultMultiplier)
            : null;

    /// <summary>Po tylu dniach bez nowszego notowania (przy zapisanym dawnym kursie) walor traktowany jest jako prawdopodobnie wycofany z giełdy.</summary>
    public static readonly TimeSpan StaleDelistedAge = TimeSpan.FromDays(90);

    /// <summary>Czy walor ma zapisane ostatnie notowanie starsze niż <see cref="StaleDelistedAge"/> (np. spółka wycofana z giełdy albo przejęta).</summary>
    public bool IsLikelyDelisted(DateTime utcNow) => LastPriceTimeUtc is { } last && utcNow - last > StaleDelistedAge;

    /// <summary>Opcja po terminie wygaśnięcia - bez notowań, a niezamknięta pozycja jest warta 0.</summary>
    public bool IsExpiredOption(DateOnly today) => Option is { } option && option.IsExpired(today);

    /// <summary>Kurs do wyceny na dziś: ostatnie notowanie, a opcja po terminie - 0 (wygasła bez wartości albo została rozliczona).</summary>
    public decimal? CurrentPrice(DateOnly today) => IsExpiredOption(today) ? 0m : LastPrice;

    // --- Notowanie poza sesją regularną (giełdy USA) - informacja przy cenie, poza wyceną portfela i historią ---
    public decimal? ExtendedPrice { get; set; }
    public DateTime? ExtendedPriceTimeUtc { get; set; }
    public ExtendedSession? ExtendedSession { get; set; }

    /// <summary>Notowanie pozasesyjne nowsze niż ostatnie z sesji regularnej (w trakcie sesji regularnej - nieaktualne).</summary>
    public bool HasCurrentExtendedPrice =>
        ExtendedPrice is > 0 && ExtendedPriceTimeUtc is { } extended && (LastPriceTimeUtc is not { } regular || extended > regular);

    /// <summary>Zmiana ceny pozasesyjnej względem ostatniej ceny z sesji regularnej (przed sesją - wczorajsze zamknięcie), w %.</summary>
    public decimal? ExtendedChangePercent => HasCurrentExtendedPrice && LastPrice is > 0 and var last ? (ExtendedPrice!.Value / last - 1) * 100m : null;

    // --- Logo (obrazek i jego źródło - w tabeli logotypów) ---
    /// <summary>Kiedy ostatnio szukano logo waloru (także bez skutku) - ponowne szukanie dopiero po czasie.</summary>
    public DateTime? LogoCheckedAtUtc { get; set; }

    public decimal? DayChange => LastPrice is { } p && PreviousClose is { } pc ? p - pc : null;

    public decimal? DayChangePercent => LastPrice is { } p && PreviousClose is { } pc && pc != 0
        ? (p - pc) / pc * 100m
        : null;

    public string DisplayLabel => string.IsNullOrWhiteSpace(Name) || Name == Symbol ? Symbol : $"{Symbol} – {Name}";
}

/// <summary>Faza notowań poza sesją regularną.</summary>
public enum ExtendedSession
{
    /// <summary>Przed sesją (pre-market, w USA 4:00-9:30 czasu nowojorskiego).</summary>
    PreMarket = 1,
    /// <summary>Po sesji (after-hours, w USA 16:00-20:00 czasu nowojorskiego).</summary>
    AfterHours = 2,
}

public static class InstrumentLimits
{
    public const int BackupQuoteFormulaLength = 500;
    /// <summary>Najwyższa wartość nominalna obligacji (obligacje hurtowe bywają po 100 000 i więcej).</summary>
    public const decimal MaxNominalValue = 100_000_000m;
    /// <summary>Najwyższy mnożnik kontraktu opcyjnego (akcje na kontrakt; zwykle 100, bywa 10 albo 1000).</summary>
    public const decimal MaxContractMultiplier = 100_000m;
    public const int UnderlyingSymbolLength = 32;
}
