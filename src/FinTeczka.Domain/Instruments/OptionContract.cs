using System.Globalization;
using System.Text.RegularExpressions;

namespace FinTeczka.Domain.Instruments;

/// <summary>Rodzaj opcji: kupna (call) albo sprzedaży (put).</summary>
public enum OptionRight
{
    /// <summary>Opcja kupna - prawo kupna instrumentu bazowego po cenie wykonania.</summary>
    Call = 0,
    /// <summary>Opcja sprzedaży - prawo sprzedaży instrumentu bazowego po cenie wykonania.</summary>
    Put = 1,
}

/// <summary>
/// Warunki kontraktu opcyjnego (<see cref="InstrumentType.Option"/>): instrument bazowy, rodzaj, cena wykonania, termin i mnożnik (liczba
/// akcji na kontrakt, zwykle 100). Liczba opcji w operacjach i partiach to akcje (kontrakty × mnożnik), a kurs - cena za akcję, tak jak
/// w raportach Interactive Brokers (cena za akcję, kwota = kontrakty × cena × mnożnik).
/// </summary>
public sealed partial record OptionContract(string Underlying, OptionRight Right, decimal Strike, DateOnly Expiry, decimal Multiplier = OptionContract.DefaultMultiplier)
{
    public const decimal DefaultMultiplier = 100m;

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    /// <summary>Litera rodzaju w symbolach giełdowych: C albo P.</summary>
    public char RightLetter => Right == OptionRight.Call ? 'C' : 'P';

    /// <summary>Rodzaj po polsku z nazwą rynkową w nawiasie.</summary>
    public string RightName => Right == OptionRight.Call ? "kupna (call)" : "sprzedaży (put)";

    /// <summary>
    /// Symbol OCC bez wypełnienia spacjami, jak u Yahoo: instrument bazowy (spacja → „-”), termin RRMMDD, C/P i cena wykonania × 1000
    /// na 8 cyfrach, np. AAPL250117C00200000.
    /// </summary>
    public string OccSymbol =>
        $"{Underlying.Trim().Replace(' ', '-')}{Expiry.ToString("yyMMdd", Invariant)}{RightLetter}{decimal.ToInt64(decimal.Round(Strike * 1000m)).ToString("D8", Invariant)}";

    /// <summary>Opis jak w raportach Interactive Brokers, np. „AAPL 17JAN25 200 C” - symbol waloru opcji w programie.</summary>
    public string IbSymbol =>
        $"{Underlying.Trim()} {Expiry.ToString("ddMMMyy", Invariant).ToUpperInvariant()} {Strike.ToString("0.#####", Invariant)} {RightLetter}";

    /// <summary>Nazwa dla użytkownika, np. „Opcja kupna (call) AAPL, cena wykonania 200, termin 17.01.2025”.</summary>
    public string DisplayName =>
        $"Opcja {RightName} {Underlying.Trim()}, cena wykonania {Strike.ToString("0.#####", CultureInfo.GetCultureInfo("pl-PL"))}, termin {Expiry:dd.MM.yyyy}";

    /// <summary>Opcja wygasła: dzień po terminie (w dniu terminu jeszcze się nią handluje).</summary>
    public bool IsExpired(DateOnly today) => today > Expiry;

    /// <summary>Opis z raportu Interactive Brokers: „AAPL 17JAN25 200 C”, „AMAT 18AUG17 37.0 P”, „BRK B 19JAN18 105.0 C”.</summary>
    public static bool TryParseIb(string? text, decimal multiplier, out OptionContract contract)
    {
        contract = null!;
        var m = IbPattern().Match(text?.Trim() ?? string.Empty);
        if (!m.Success
            || !DateOnly.TryParseExact(m.Groups["date"].Value, "ddMMMyy", Invariant, DateTimeStyles.None, out var expiry)
            || !decimal.TryParse(m.Groups["strike"].Value, NumberStyles.AllowDecimalPoint, Invariant, out var strike) || strike <= 0)
        {
            return false;
        }

        contract = new OptionContract(m.Groups["under"].Value.Trim(), m.Groups["right"].Value == "C" ? OptionRight.Call : OptionRight.Put, strike, expiry,
            multiplier > 0 ? multiplier : DefaultMultiplier);
        return true;
    }

    /// <summary>
    /// Symbol OCC: z wypełnieniem spacjami do 6 znaków („AFSI  170915P00010000”, jak w raportach IB) albo bez (Yahoo: „AAPL250117C00200000”,
    /// „BRK-B250117C00400000”).
    /// </summary>
    public static bool TryParseOcc(string? text, decimal multiplier, out OptionContract contract)
    {
        contract = null!;
        var m = OccPattern().Match(text?.Trim() ?? string.Empty);
        if (!m.Success
            || !DateOnly.TryParseExact(m.Groups["date"].Value, "yyMMdd", Invariant, DateTimeStyles.None, out var expiry)
            || !long.TryParse(m.Groups["strike"].Value, NumberStyles.None, Invariant, out var strike) || strike <= 0)
        {
            return false;
        }

        contract = new OptionContract(m.Groups["under"].Value.Trim(), m.Groups["right"].Value == "C" ? OptionRight.Call : OptionRight.Put, strike / 1000m,
            expiry, multiplier > 0 ? multiplier : DefaultMultiplier);
        return true;
    }

    [GeneratedRegex(@"^(?<under>[A-Z0-9][A-Z0-9 .\-/]*?)\s+(?<date>\d{2}[A-Z]{3}\d{2})\s+(?<strike>\d+(?:\.\d+)?)\s+(?<right>[CP])$", RegexOptions.CultureInvariant)]
    private static partial Regex IbPattern();

    [GeneratedRegex(@"^(?<under>[A-Z0-9][A-Z0-9 .\-]{0,5}?)\s*(?<date>\d{6})(?<right>[CP])(?<strike>\d{8})$", RegexOptions.CultureInvariant)]
    private static partial Regex OccPattern();
}
