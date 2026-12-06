namespace FinTeczka.Domain.Common;

public static class Currencies
{
    public const string Pln = "PLN";
    public const string Usd = "USD";
    public const string Eur = "EUR";
    public const string Gbp = "GBP";
    public const string Chf = "CHF";

    /// <summary>Waluty, dla których NBP publikuje kursy w tabeli A i które najczęściej występują u brokerów.</summary>
    public static readonly IReadOnlyList<string> Common =
        [Pln, Usd, Eur, Gbp, Chf, "JPY", "CAD", "AUD", "SEK", "NOK", "DKK", "CZK", "HUF", "HKD", "CNY"];

    /// <summary>
    /// Kod waluty wielkimi literami (puste - PLN). Pensy londyńskie „GBp” zostają odrębną jednostką („GBX”): same wielkie litery zrobiłyby
    /// z nich funty i kurs albo dywidenda w pensach przeszłyby porównanie z walutą waloru jako kwota 100 razy większa (Opis.txt pkt 84).
    /// Kwoty w jednostkach podrzędnych przelicza na walutę główną <see cref="ToMajor"/>.
    /// </summary>
    public static string Normalize(string? currency)
    {
        var c = (currency ?? string.Empty).Trim();
        return c.Length == 0 ? Pln : c == "GBp" ? "GBX" : c.ToUpperInvariant();
    }

    /// <summary>
    /// Waluta główna i dzielnik kwot dla jednostek podrzędnych, w których źródła podają notowania i dywidendy giełd w Londynie (pensy
    /// GBp / GBX), Johannesburgu (centy ZAc) i Tel Awiwie (agory ILA) - FinTeczka liczy w walucie głównej. Inna waluta - ona sama, dzielnik 1.
    /// </summary>
    public static (string Currency, decimal Divisor) ToMajor(string? currency) => Normalize(currency) switch
    {
        "GBX" => (Gbp, 100m),
        "ZAC" => ("ZAR", 100m),
        "ILA" => ("ILS", 100m),
        var c => (c, 1m),
    };

    /// <summary>
    /// Dzielnik jednostki podrzędnej waluty głównej, w której źródła bywają niekonsekwentne (funt - pensy, rand - centy, szekel - agory: 100);
    /// inna waluta - null.
    /// </summary>
    public static decimal? MinorUnitDivisor(string? currency) => Normalize(currency) switch
    {
        Gbp or "ZAR" or "ILS" => 100m,
        _ => null,
    };

    public static bool IsPln(string? currency) => Normalize(currency) == Pln;
}
