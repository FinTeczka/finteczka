using System.Globalization;

namespace FinTeczka.Domain.Budget;

/// <summary>
/// Wyszukiwanie operacji po kwocie - bez znaku (wydatek i wpływ), w walucie operacji albo w złotych: „588,38” - dokładnie, „588” - cała złotówka
/// (588,00-588,99), „100-200” - zakres, „&gt;500” i „&lt;50” - powyżej i poniżej (włącznie). Separatory tysięcy (spacje) i kropka dziesiętna są dozwolone.
/// </summary>
public sealed record BankAmountFilter(decimal Min, decimal Max)
{
    /// <summary>Filtr z wpisanego tekstu; null - pusty albo nie da się go odczytać.</summary>
    public static BankAmountFilter? Parse(string? text)
    {
        var value = new string((text ?? string.Empty).Where(c => !char.IsWhiteSpace(c)).ToArray()).Replace(',', '.');
        if (value.Length == 0)
        {
            return null;
        }

        if (value[0] is '>' or '<')
        {
            var bound = value.TrimStart('>', '<', '=');
            return Number(bound) is { } limit ? value[0] == '>' ? new BankAmountFilter(limit, decimal.MaxValue) : new BankAmountFilter(0m, limit) : null;
        }

        var dash = value.IndexOf('-', 1); // „-588” na początku to znak, nie zakres
        if (dash > 0)
        {
            return Number(value[..dash]) is { } from && Number(value[(dash + 1)..]) is { } to
                ? new BankAmountFilter(Math.Min(from, to), Math.Max(from, to))
                : null;
        }

        if (Number(value) is not { } exact)
        {
            return null;
        }

        // Bez groszy - cała złotówka (np. „588” znajdzie 588,38).
        return value.Contains('.', StringComparison.Ordinal) ? new BankAmountFilter(exact, exact) : new BankAmountFilter(exact, exact + 0.99m);
    }

    /// <summary>Kwota w walucie operacji albo w złotych mieści się w filtrze (bez znaku).</summary>
    public bool Matches(BankTransaction t) => Fits(t.Amount) || t.AmountPln is { } pln && Fits(pln);

    private bool Fits(decimal amount) => Math.Abs(amount) >= Min && Math.Abs(amount) <= Max;

    private static decimal? Number(string text) =>
        decimal.TryParse(text.TrimStart('-', '+'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number) ? number : null;
}
