using System.Diagnostics.CodeAnalysis;

namespace FinTeczka.Application.Security;

/// <summary>
/// Zaszyfrowane pola jednego wiersza zapisane w jednej kolumnie: <c>s1.</c> + Base64(identyfikator klucza (16 B) | nonce | znacznik | szyfrogram).
/// Identyfikator klucza mówi, którym kluczem obszaru (np. wydatków konkretnego użytkownika) otworzyć pakiet; razem z AAD podanym przez
/// wywołującego (typ encji, identyfikator wiersza, właściciel) jest uwierzytelniany, więc pakietu nie da się przenieść do innego wiersza.
/// </summary>
public static class SealedValue
{
    public const string Prefix = "s1.";
    private const int KeyIdBytes = 16;

    public static bool IsSealed([NotNullWhen(true)] string? value) => value is not null && value.StartsWith(Prefix, StringComparison.Ordinal);

    public static string Seal(Guid keyId, ReadOnlySpan<byte> key, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> aad)
    {
        var buffer = new byte[KeyIdBytes + Aead.Overhead + plaintext.Length];
        keyId.TryWriteBytes(buffer.AsSpan(0, KeyIdBytes));
        Aead.Seal(key, plaintext, FullAad(buffer.AsSpan(0, KeyIdBytes), aad), buffer.AsSpan(KeyIdBytes));
        return Prefix + Convert.ToBase64String(buffer);
    }

    /// <summary>Identyfikator klucza z pakietu - bez odszyfrowania (wybór klucza z pęku).</summary>
    public static bool TryGetKeyId(string? value, out Guid keyId)
    {
        keyId = Guid.Empty;
        if (!TryDecode(value, out var data) || data.Length < KeyIdBytes + Aead.Overhead)
        {
            return false;
        }

        keyId = new Guid(data.AsSpan(0, KeyIdBytes));
        return true;
    }

    public static bool TryOpen(string? value, ReadOnlySpan<byte> key, ReadOnlySpan<byte> aad, [NotNullWhen(true)] out byte[]? plaintext)
    {
        plaintext = null;
        return TryDecode(value, out var data) && data.Length >= KeyIdBytes + Aead.Overhead
            && Aead.TryOpen(key, data.AsSpan(KeyIdBytes), FullAad(data.AsSpan(0, KeyIdBytes), aad), out plaintext);
    }

    private static bool TryDecode(string? value, [NotNullWhen(true)] out byte[]? data)
    {
        data = null;
        if (!IsSealed(value))
        {
            return false;
        }

        var encoded = value.AsSpan(Prefix.Length);
        var buffer = new byte[encoded.Length * 3 / 4];
        if (!Convert.TryFromBase64Chars(encoded, buffer, out var written))
        {
            return false;
        }

        data = buffer[..written];
        return true;
    }

    private static byte[] FullAad(ReadOnlySpan<byte> keyId, ReadOnlySpan<byte> aad) => [.. "s1"u8, .. keyId, .. aad];
}
