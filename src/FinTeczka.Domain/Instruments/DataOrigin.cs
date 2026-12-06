namespace FinTeczka.Domain.Instruments;

/// <summary>
/// Pochodzenie danych rynkowych zapisanych w bazie instalacji: kursy, ostatni kurs waloru, logotyp, dane spółki.
/// Kursy wpisane ręcznie przez użytkownika nie są tu potrzebne - trzyma je jego ustawienie (<c>Portfolio.OwnPrices</c>, <c>OwnPriceService</c>).
/// </summary>
public enum DataOrigin
{
    /// <summary>Wbudowane źródła aplikacji (Yahoo, Eulerpool, własne źródła administratora, arkusz).</summary>
    Local = 0,

    /// <summary>
    /// Wycofana usługa danych rynkowych - dane pobrane z niej w starszych wersjach zostają w bazie, ale nie w kopii zapasowej; administrator
    /// może je usunąć („Usuń dane z usługi” w Ustawieniach). Wartość zostaje, bo takie wiersze mogą być w bazie.
    /// </summary>
    Hub = 1,

    /// <summary>Dane syntetyczne (<c>MarketData:Provider=Synthetic</c>, konto demonstracyjne, praca bez sieci).</summary>
    Synthetic = 2,
}
