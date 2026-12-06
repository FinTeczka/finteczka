namespace FinTeczka.Domain.Instruments;

/// <summary>Numer ISIN (ISO 6166): dwie litery kraju, dziewięć znaków i cyfra kontrolna liczona algorytmem Luhna po zamianie liter na liczby.</summary>
public static class Isin
{
    /// <summary>ISIN wielkimi literami, bez spacji; null - pusty albo nieprawidłowy (zła długość, znaki albo cyfra kontrolna).</summary>
    public static string? Normalize(string? value)
    {
        var isin = (value ?? string.Empty).Trim().ToUpperInvariant();
        return IsValid(isin) ? isin : null;
    }

    /// <summary>ISIN z pliku brokera - tylko format (bez cyfry kontrolnej, jak dotąd sama długość); null - pusty albo w złym formacie.</summary>
    public static string? FromFile(string? value)
    {
        var isin = (value ?? string.Empty).Trim().ToUpperInvariant();
        return HasFormat(isin) ? isin : null;
    }

    public static bool IsValid(string? value)
    {
        if (value is not { } isin || !HasFormat(isin))
        {
            return false;
        }

        // Litery jako liczby (A = 10 … Z = 35), potem Luhn od prawej: co druga cyfra, zaczynając od ostatniej, podwojona.
        var digits = string.Concat(isin[..11].Select(c => char.IsAsciiDigit(c) ? c.ToString() : (c - 'A' + 10).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        var sum = 0;
        var doubled = true;
        for (var i = digits.Length - 1; i >= 0; i--)
        {
            var d = digits[i] - '0';
            if (doubled)
            {
                d *= 2;
                if (d > 9)
                {
                    d -= 9;
                }
            }

            sum += d;
            doubled = !doubled;
        }

        return (10 - sum % 10) % 10 == isin[11] - '0';
    }

    private static bool HasFormat(string isin) =>
        isin.Length == 12 && char.IsAsciiLetterUpper(isin[0]) && char.IsAsciiLetterUpper(isin[1]) && char.IsAsciiDigit(isin[11])
        && isin.All(c => char.IsAsciiDigit(c) || char.IsAsciiLetterUpper(c));
}
