using System.Text;
using FinTeczka.Domain.Users;

namespace FinTeczka.Application.Security;

/// <summary>
/// Pojedyncze wartości szyfrowane kluczem obszaru właściciela poza szyfrowaniem całych wierszy - np. odpowiedzi bliskich w wierszu, którego
/// pozostałe pola chroni klucz serwera. Ten sam format pakietu i te same klucze co wiersze (<see cref="SealedValue"/>).
/// </summary>
public sealed class UserSecretSealer(ISealingKeyProvider keys)
{
    /// <summary>Szyfruje wartość; null - właściciel nie szyfruje danych (konto sprzed włączenia szyfrowania, demonstracyjne).</summary>
    /// <exception cref="KeysLockedException">Właściciel szyfruje dane, ale jego klucze są zamknięte.</exception>
    public string? TrySeal(KeyArea area, Guid ownerId, string plaintext, string context) =>
        keys.ForWrite(area, ownerId) is { } key ? SealedValue.Seal(key.Id, key.Value, Encoding.UTF8.GetBytes(plaintext), Aad(area, ownerId, context)) : null;

    /// <summary>Odszyfrowana wartość; null - klucze właściciela zamknięte albo pakiet nie pasuje.</summary>
    public string? Open(KeyArea area, Guid ownerId, string sealedValue, string context) =>
        SealedValue.TryGetKeyId(sealedValue, out var keyId) && keys.ForRead(area, ownerId, keyId) is { } key
        && SealedValue.TryOpen(sealedValue, key, Aad(area, ownerId, context), out var plain)
            ? Encoding.UTF8.GetString(plain)
            : null;

    private static byte[] Aad(KeyArea area, Guid ownerId, string context) => Encoding.UTF8.GetBytes($"{area}|{ownerId:N}|{context}");
}
