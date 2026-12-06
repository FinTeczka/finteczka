using System.Security.Cryptography;
using System.Text;
using FinTeczka.Domain.Users;

namespace FinTeczka.Application.Security;

/// <summary>
/// Zawijanie kluczy udostępnianych obszarów (docs/szyfrowanie-danych.md, punkt 7): ECDH P-256 - właściciel uzgadnia sekret swoim kluczem prywatnym
/// i publicznym odbiorcy, odbiorca ten sam sekret swoim prywatnym i publicznym właściciela. Z sekretu HKDF daje klucz AES-256-GCM, a AAD wiąże
/// zawinięcie z właścicielem, odbiorcą, obszarem i kluczem - nie da się go przenieść do innego udostępnienia.
/// </summary>
public static class ShareKeyCrypto
{
    private static readonly byte[] Info = "FinTeczka share key v1"u8.ToArray();

    /// <summary>Nowa para kluczy: publiczny (SubjectPublicKeyInfo, Base64) i prywatny (PKCS#8 - do zawinięcia kluczem głównym).</summary>
    public static (string PublicKey, byte[] PrivateKey) NewKeyPair()
    {
        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        return (Convert.ToBase64String(ecdh.ExportSubjectPublicKeyInfo()), ecdh.ExportPkcs8PrivateKey());
    }

    public static byte[] Wrap(byte[] myPrivateKey, string otherPublicKey, byte[] areaKey, Guid ownerId, Guid granteeId, KeyArea area, Guid keyId)
    {
        var aad = Aad(ownerId, granteeId, area, keyId);
        return Aead.Seal(WrapKey(myPrivateKey, otherPublicKey, aad), areaKey, aad);
    }

    /// <summary>Odwinięcie klucza obszaru; null - zawinięcie nie pasuje (inny klucz, zmienione dane).</summary>
    public static byte[]? Unwrap(byte[] myPrivateKey, string otherPublicKey, byte[] wrapped, Guid ownerId, Guid granteeId, KeyArea area, Guid keyId)
    {
        var aad = Aad(ownerId, granteeId, area, keyId);
        return Aead.TryOpen(WrapKey(myPrivateKey, otherPublicKey, aad), wrapped, aad, out var key) ? key : null;
    }

    private static byte[] WrapKey(byte[] myPrivateKey, string otherPublicKey, byte[] aad)
    {
        using var mine = ECDiffieHellman.Create();
        mine.ImportPkcs8PrivateKey(myPrivateKey, out _);
        using var other = ECDiffieHellman.Create();
        other.ImportSubjectPublicKeyInfo(Convert.FromBase64String(otherPublicKey), out _);
        var secret = mine.DeriveRawSecretAgreement(other.PublicKey);
        try
        {
            var key = new byte[Aead.KeyBytes];
            HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, key, [], [.. Info, .. aad]);
            return key;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    private static byte[] Aad(Guid ownerId, Guid granteeId, KeyArea area, Guid keyId) =>
        [.. Encoding.ASCII.GetBytes($"share:{area}"), .. ownerId.ToByteArray(), .. granteeId.ToByteArray(), .. keyId.ToByteArray()];
}
