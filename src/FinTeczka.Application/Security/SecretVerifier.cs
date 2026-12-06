using System.Security.Cryptography;

namespace FinTeczka.Application.Security;

/// <summary>
/// Weryfikator sekretu o małej losowości (np. trzy jednowyrazowe odpowiedzi bliskich): PBKDF2 z solą i sekretem serwera z sejfu.
/// Sprawdza odpowiedzi bez przechowywania ich w postaci odwracalnej, a sama baza nie wystarcza do zgadywania - brakuje sekretu serwera.
/// Format: <c>v1.{iteracje}.{identyfikator sekretu serwera}.{sól}.{skrót}</c>.
/// </summary>
public static class SecretVerifier
{
    public static string Create(string secret, ServerPepper pepper, int iterations)
    {
        var salt = RandomNumberGenerator.GetBytes(UserKeyDerivation.SaltBytes);
        var hash = UserKeyDerivation.PasswordKey(secret, salt, iterations, pepper.Value);
        return $"v1.{iterations}.{pepper.Id}.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(hash)}";
    }

    /// <summary>Czy weryfikator da się sprawdzić tym sekretem serwera (znany format, ten sam sekret) - bez liczenia PBKDF2.</summary>
    public static bool CanCheck(string verifier, ServerPepper pepper) =>
        verifier.Split('.') is ["v1", var iterationsText, var pepperId, _, _] && int.TryParse(iterationsText, out _) && pepperId == pepper.Id;

    /// <summary>Czy sekret pasuje; null - nie da się sprawdzić (nieznany format albo weryfikator powstał z innym sekretem serwera).</summary>
    public static bool? Matches(string verifier, string secret, ServerPepper pepper)
    {
        var parts = verifier.Split('.');
        if (parts is not ["v1", var iterationsText, var pepperId, var saltText, var hashText] || !int.TryParse(iterationsText, out var iterations)
            || pepperId != pepper.Id)
        {
            return null;
        }

        var expected = Convert.FromBase64String(hashText);
        var actual = UserKeyDerivation.PasswordKey(secret, Convert.FromBase64String(saltText), iterations, pepper.Value);
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }
}
