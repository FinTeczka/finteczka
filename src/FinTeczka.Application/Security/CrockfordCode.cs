using System.Security.Cryptography;
using System.Text;

namespace FinTeczka.Application.Security;

/// <summary>
/// Kody do przepisania z kartki albo wklejenia - kod odzyskiwania danych (<see cref="RecoveryCode"/>) i kody zapasowe logowania dwuskładnikowego
/// (<see cref="TwoFactorService"/>): alfabet Crockforda (bez I, L, O i U, więc bez pomyłek przy przepisywaniu), losowanie, postać z grupami
/// rozdzielonymi myślnikami i jedna normalizacja wpisu. Różnią się tylko długością i wielkością grup.
/// </summary>
internal static class CrockfordCode
{
    public const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    /// <summary>Losowy kod: każdy znak to 5 bitów losowości.</summary>
    public static string Generate(int length) => RandomNumberGenerator.GetString(Alphabet, length);

    /// <summary>Postać do pokazania: grupy po <paramref name="groupLength"/> znaków rozdzielone myślnikami.</summary>
    public static string Format(string code, int groupLength) =>
        string.Join('-', Enumerable.Range(0, code.Length / groupLength).Select(g => code.Substring(g * groupLength, groupLength)));

    /// <summary>
    /// Kod wpisany albo wklejony przez użytkownika w postaci kanonicznej: wielkie litery, bez spacji, tabulatorów, końców wierszy i myślników,
    /// O jako 0, I i L jako 1. Null - niedozwolony znak albo inna długość niż <paramref name="length"/>.
    /// </summary>
    public static string? Normalize(string? input, int length)
    {
        if (input is null)
        {
            return null;
        }

        var result = new StringBuilder(length);
        foreach (var c in input.ToUpperInvariant())
        {
            if (c is ' ' or '-' or '\t' or '\r' or '\n')
            {
                continue;
            }

            var mapped = c switch { 'O' => '0', 'I' or 'L' => '1', _ => c };
            if (!Alphabet.Contains(mapped))
            {
                return null;
            }

            result.Append(mapped);
        }

        return result.Length == length ? result.ToString() : null;
    }
}
