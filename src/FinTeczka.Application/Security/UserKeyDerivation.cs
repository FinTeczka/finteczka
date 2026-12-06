using System.Security.Cryptography;
using System.Text;

namespace FinTeczka.Application.Security;

/// <summary>
/// Klucze zawijające klucz główny użytkownika (docs/szyfrowanie-danych.md, punkt 5.1): z hasła i z kodu odzyskiwania.
/// Niezależne od hasha logowania - inna sól, inny algorytm i inny cel, więc hash z bazy nie jest kluczem.
/// </summary>
public static class UserKeyDerivation
{
    public const int SaltBytes = 16;

    /// <summary>PBKDF2-HMAC-SHA256 - zalecenie OWASP (ok. 0,3-0,5 s raz przy logowaniu).</summary>
    public const int DefaultPasswordIterations = 600_000;

    private static readonly byte[] PasswordInfo = "FinTeczka user key: password v1"u8.ToArray();
    private static readonly byte[] RecoveryInfo = "FinTeczka user key: recovery code v1"u8.ToArray();

    /// <summary>
    /// Klucz z hasła: PBKDF2(hasło w postaci NFC, sól, iteracje), a potem HKDF z pieprzem serwera z sejfu kluczy jako solą.
    /// Sama baza nie wystarcza więc nawet do zgadywania haseł - potrzebny jest jeszcze pieprz spoza bazy i jej kopii.
    /// </summary>
    public static byte[] PasswordKey(string password, ReadOnlySpan<byte> salt, int iterations, ReadOnlySpan<byte> pepper)
    {
        var stretched = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password.Normalize(NormalizationForm.FormC)), salt, iterations,
            HashAlgorithmName.SHA256, Aead.KeyBytes);
        try
        {
            var key = new byte[Aead.KeyBytes];
            HKDF.DeriveKey(HashAlgorithmName.SHA256, stretched, key, pepper, PasswordInfo);
            return key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(stretched);
        }
    }

    /// <summary>
    /// Klucz z kodu odzyskiwania (160 bitów losowości - zgadywanie nie wchodzi w grę, więc wystarcza HKDF bez kosztownego PBKDF2).
    /// Bez pieprzu: sam kod z kopią bazy otwiera dane użytkownika także wtedy, gdy przepadł sejf kluczy serwera.
    /// </summary>
    public static byte[] RecoveryKey(string normalizedCode, ReadOnlySpan<byte> salt)
    {
        var key = new byte[Aead.KeyBytes];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.ASCII.GetBytes(normalizedCode), key, salt, RecoveryInfo);
        return key;
    }
}
