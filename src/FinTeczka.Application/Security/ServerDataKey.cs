using System.Security.Cryptography;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Settings;

namespace FinTeczka.Application.Security;

/// <summary>
/// Klucz serwera do danych obszaru <see cref="Domain.Users.KeyArea.Server"/> - adresów e-mail i nazw, które serwer czyta także bez właściciela
/// (powiadomienia czerwonej teczki, lista użytkowników). Losowe 32 bajty w ustawieniach, zaszyfrowane kluczami Data Protection z sejfu:
/// sama baza ani jej kopia tych danych nie zdradza. Kopia zapasowa przenosi klucz odszyfrowany (<see cref="Services.ProtectedSecrets"/>).
/// </summary>
public sealed class ServerDataKey(ISettingsRepository settings, ISecretProtector protector, UserKeyStore store)
{
    public const string Purpose = "FinTeczka.ServerDataKey";

    private static readonly SemaphoreSlim LoadGate = new(1, 1);

    /// <summary>
    /// Wczytuje klucz do pamięci, a przy pierwszym uruchomieniu go tworzy. False - zapisany, ale nieczytelny (zamknięty sejf kluczy):
    /// zaszyfrowane nim pola są wtedy puste, dopóki administrator nie otworzy sejfu hasłem odzyskiwania.
    /// </summary>
    public async Task<bool> LoadAsync(CancellationToken ct = default)
    {
        await LoadGate.WaitAsync(ct);
        try
        {
            byte[] value;
            if (await settings.GetAsync(SettingKeys.ServerDataKey, ct) is { Length: > 0 } stored)
            {
                if (protector.Unprotect(Purpose, stored) is not { } plain)
                {
                    store.SetServerKey(null);
                    return false;
                }

                value = Convert.FromBase64String(plain);
            }
            else
            {
                value = RandomNumberGenerator.GetBytes(Aead.KeyBytes);
                await settings.SetAsync(SettingKeys.ServerDataKey, protector.Protect(Purpose, Convert.ToBase64String(value)), ct);
            }

            store.SetServerKey(new SealingKey(IdOf(value), value));
            return true;
        }
        finally
        {
            LoadGate.Release();
        }
    }

    /// <summary>Identyfikator klucza w pakietach - stały dla tej samej wartości, także po przywróceniu kopii.</summary>
    public static Guid IdOf(byte[] value) => new(SHA256.HashData(value).AsSpan(0, 16));
}
