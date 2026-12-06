using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;

namespace FinTeczka.Application.Security;

/// <summary>
/// AES-256-GCM wbudowany w .NET (ze sprzętowym wsparciem procesora): szyfrogram = nonce (12 B) | znacznik (16 B) | dane.
/// Dodatkowe dane uwierzytelniane (AAD) wiążą szyfrogram z miejscem, np. z wierszem i właścicielem - przeniesiony gdzie indziej się nie otworzy,
/// a każda zmiana szyfrogramu albo AAD kończy się odmową odszyfrowania.
/// </summary>
public static class Aead
{
    public const int KeyBytes = 32;
    public const int NonceBytes = 12;
    public const int TagBytes = 16;
    public const int Overhead = NonceBytes + TagBytes;

    public static byte[] Seal(ReadOnlySpan<byte> key, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> aad)
    {
        var output = new byte[Overhead + plaintext.Length];
        Seal(key, plaintext, aad, output);
        return output;
    }

    /// <summary>Szyfruje do <paramref name="output"/> o długości dokładnie <see cref="Overhead"/> + długość danych.</summary>
    public static void Seal(ReadOnlySpan<byte> key, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> aad, Span<byte> output)
    {
        if (output.Length != Overhead + plaintext.Length)
        {
            throw new ArgumentException("Bufor szyfrogramu ma złą długość.", nameof(output));
        }

        var nonce = output[..NonceBytes];
        RandomNumberGenerator.Fill(nonce);
        using var gcm = new AesGcm(key, TagBytes);
        gcm.Encrypt(nonce, plaintext, output[Overhead..], output.Slice(NonceBytes, TagBytes), aad);
    }

    /// <summary>Odszyfrowanie; false - zły klucz, inne AAD albo zmieniony szyfrogram.</summary>
    public static bool TryOpen(ReadOnlySpan<byte> key, ReadOnlySpan<byte> sealedData, ReadOnlySpan<byte> aad, [NotNullWhen(true)] out byte[]? plaintext)
    {
        plaintext = null;
        if (sealedData.Length < Overhead)
        {
            return false;
        }

        var result = new byte[sealedData.Length - Overhead];
        try
        {
            using var gcm = new AesGcm(key, TagBytes);
            gcm.Decrypt(sealedData[..NonceBytes], sealedData[Overhead..], sealedData.Slice(NonceBytes, TagBytes), result, aad);
            plaintext = result;
            return true;
        }
        catch (AuthenticationTagMismatchException)
        {
            CryptographicOperations.ZeroMemory(result);
            return false;
        }
    }
}
