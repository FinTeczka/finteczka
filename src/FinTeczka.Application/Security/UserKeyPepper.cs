using System.Security.Cryptography;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Settings;

namespace FinTeczka.Application.Security;

/// <param name="Id">Skrót identyfikujący sekret (bez ujawniania go) - zawinięcia kluczy pamiętają, z którym sekretem powstały.</param>
public sealed record ServerPepper(string Id, byte[] Value);

/// <summary>
/// Sekret serwera do kluczy użytkowników („pieprz”): losowe 32 bajty w ustawieniach, zaszyfrowane kluczami Data Protection, które zamyka sejf
/// kluczy serwera. Kopia zapasowa przenosi go odszyfrowanego (cały plik kopii jest zaszyfrowany hasłem), a przywrócenie szyfruje go kluczami
/// nowej instalacji (<see cref="Services.ProtectedSecrets"/>). Gdy sejf jest zamknięty (zmienił się plik klucza z hosta), sekret jest nieczytelny,
/// dopóki administrator nie otworzy sejfu hasłem odzyskiwania - wtedy dane użytkowników otwiera tylko ich kod odzyskiwania.
/// </summary>
public sealed class UserKeyPepper(ISettingsRepository settings, ISecretProtector protector)
{
    public const string Purpose = "FinTeczka.UserKeys.Pepper";
    private const int PepperBytes = 32;

    // Jeden proces aplikacji - dwa równoczesne pierwsze logowania nie utworzą dwóch różnych sekretów.
    private static readonly SemaphoreSlim CreateGate = new(1, 1);

    /// <summary>Sekret, jeśli istnieje i da się go odczytać; null - jeszcze nie utworzony albo nieczytelny (zamknięty sejf).</summary>
    public async Task<ServerPepper?> TryGetAsync(CancellationToken ct = default) =>
        await settings.GetAsync(SettingKeys.UserKeyPepper, ct) is { Length: > 0 } stored && protector.Unprotect(Purpose, stored) is { } plain
            ? FromBase64(plain)
            : null;

    /// <summary>Sekret do nowych zawinięć - przy pierwszym użyciu tworzy go; zapisany, ale nieczytelny nigdy nie jest zastępowany.</summary>
    public async Task<ServerPepper> GetOrCreateAsync(CancellationToken ct = default)
    {
        await CreateGate.WaitAsync(ct);
        try
        {
            var stored = await settings.GetAsync(SettingKeys.UserKeyPepper, ct);
            if (stored is { Length: > 0 })
            {
                return protector.Unprotect(Purpose, stored) is { } plain
                    ? FromBase64(plain)
                    : throw new DomainException("Sekret do kluczy użytkowników jest nieczytelny - administrator musi otworzyć sejf kluczy hasłem odzyskiwania (Ustawienia).");
            }

            var pepper = RandomNumberGenerator.GetBytes(PepperBytes);
            await settings.SetAsync(SettingKeys.UserKeyPepper, protector.Protect(Purpose, Convert.ToBase64String(pepper)), ct);
            return new ServerPepper(IdOf(pepper), pepper);
        }
        finally
        {
            CreateGate.Release();
        }
    }

    private static ServerPepper FromBase64(string plain)
    {
        var value = Convert.FromBase64String(plain);
        return new ServerPepper(IdOf(value), value);
    }

    private static string IdOf(byte[] pepper) => Convert.ToHexString(SHA256.HashData(pepper), 0, 8);
}
