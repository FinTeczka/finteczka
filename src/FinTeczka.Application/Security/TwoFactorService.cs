using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Users;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Application.Security;

/// <param name="OpensData">Passkey otwiera zaszyfrowane dane bez hasła (zawinięcie klucza głównego wynikiem PRF).</param>
/// <param name="PrfCapable">Urządzenie obsługuje PRF - otwieranie danych da się włączyć ponownie (np. po zaczęciu od nowa).</param>
public sealed record PasskeyView(Guid Id, string Name, DateTime CreatedAtUtc, DateTime? LastUsedAtUtc, bool OpensData, bool PrfCapable);

/// <param name="BackupCodesLeft">Niewykorzystane kody zapasowe.</param>
public sealed record TwoFactorStatus(bool TotpEnabled, DateTime? TotpEnabledAtUtc, int BackupCodesLeft, IReadOnlyList<PasskeyView> Passkeys)
{
    /// <summary>Logowanie hasłem wymaga drugiego składnika: kodu z aplikacji, kodu zapasowego albo passkeya.</summary>
    public bool Enabled => TotpEnabled || Passkeys.Count > 0;
}

/// <summary>Nowy sekret kodów z aplikacji - do kodu QR i do przepisania; zapisany dopiero po potwierdzeniu kodem.</summary>
public sealed record TotpSetup(string Secret, string FormattedSecret, string Uri);

public enum SecondFactorResult
{
    Accepted = 0,
    Wrong = 1,
    /// <summary>Za dużo błędnych kodów - chwilowa blokada (kolejne podwajają ją, najwyżej 30 minut).</summary>
    Locked = 2,
}

/// <summary>
/// Logowanie dwuskładnikowe (Opis.txt pkt 34): kody z aplikacji uwierzytelniającej (TOTP), jednorazowe kody zapasowe i passkeys jako drugi
/// składnik po haśle. Sekret TOTP i kody zapasowe są w wierszu użytkownika zaszyfrowane kluczem serwera - serwer sprawdza je przy logowaniu,
/// zanim klucze danych użytkownika są otwarte (przy zamkniętym sejfie kluczy serwera administrator otwiera go na kroku drugiego składnika).
/// Nie zmienia szyfrowania danych: klucze danych nadal otwiera hasło (albo passkey z PRF).
/// </summary>
public sealed class TwoFactorService(
    IUserRepository users,
    IPasswordHasher hasher,
    PasswordAttempts attempts,
    IPasskeyRepository passkeys,
    UserKeyStore store,
    ServerSecretsService secrets,
    TimeProvider time,
    ILogger<TwoFactorService> logger)
{
    public const int BackupCodeCount = 10;

    /// <summary>Kod zapasowy: 10 znaków w 2 grupach po 5, alfabet i normalizacja wpisu jak w kodzie odzyskiwania (<see cref="CrockfordCode"/>).</summary>
    private const int BackupCodeLength = 10;
    private const int BackupGroupLength = 5;

    /// <summary>
    /// Wyłączenie drugiego składnika przy zamkniętym sejfie (<see cref="CodesUnreadable"/>) zmieniłoby tylko jawną datę włączenia kodów: sekret
    /// i kody zapasowe są w pakiecie zaszyfrowanym kluczem serwera, którego zamknięty wiersz nie zmienia, więc po otwarciu sejfu wróciłyby.
    /// </summary>
    private const string VaultClosedMessage = "Sejf kluczy serwera jest zamknięty - najpierw otwórz sejf (administrator, Ustawienia → Sejf kluczy serwera), "
        + "potem spróbuj ponownie. Teraz sekret kodów z aplikacji i kody zapasowe zostałyby w zaszyfrowanych danych i po otwarciu sejfu znów by działały.";

    /// <summary>
    /// Sprawdzenie i zużycie kodu, licznik błędnych prób oraz zmiany kodów jednego użytkownika po kolei (aplikacja działa w jednym procesie),
    /// ze stanem odczytanym po wejściu w blokadę - równoległe żądania przyjmowały ten sam kod z aplikacji albo zapasowy dwa razy, omijały limit
    /// prób (sprawdzenie i zapis licznika z oczekiwaniem pomiędzy), a zapis kodów zapasowych (zużycie, nowe kody) gubił równoległą zmianę.
    /// </summary>
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> UserGates = new();

    private static async Task<UserGate> LockUserAsync(Guid userId, CancellationToken ct)
    {
        var gate = UserGates.GetOrAdd(userId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        return new UserGate(gate);
    }

    private readonly struct UserGate(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    public async Task<TwoFactorStatus> GetStatusAsync(Guid userId, CancellationToken ct = default)
    {
        var user = await users.GetByIdAsync(userId, ct) ?? throw new DomainException("Użytkownik nie istnieje.");
        var keys = await passkeys.GetByUserAsync(userId, ct);
        return new TwoFactorStatus(user.TotpEnabledAtUtc is not null, user.TotpEnabledAtUtc, BackupHashes(user.BackupCodes).Hashes.Count,
            keys.OrderBy(k => k.CreatedAtUtc).Select(k => new PasskeyView(k.Id, k.Name, k.CreatedAtUtc, k.LastUsedAtUtc, k.PrfWrap is not null, k.PrfCapable)).ToList());
    }

    /// <summary>Użytkownicy z logowaniem dwuskładnikowym (kody z aplikacji albo passkeys) - lista użytkowników u administratora.</summary>
    public async Task<IReadOnlySet<Guid>> GetEnabledUserIdsAsync(CancellationToken ct = default)
    {
        var enabled = (await users.GetAllAsync(ct)).Where(u => u.TotpEnabledAtUtc is not null).Select(u => u.Id).ToHashSet();
        enabled.UnionWith(await passkeys.GetUserIdsAsync(ct));
        return enabled;
    }

    /// <summary>Czy logowanie hasłem wymaga drugiego składnika.</summary>
    public async Task<bool> IsRequiredAsync(User user, CancellationToken ct = default) =>
        user.TotpEnabledAtUtc is not null || await passkeys.CountAsync(user.Id, ct) > 0;

    /// <summary>
    /// Kody z aplikacji i kody zapasowe są teraz nieczytelne: są zaszyfrowane kluczem serwera, a sejf kluczy serwera jest zamknięty (np. nowy
    /// plik klucza z hosta). Wymóg drugiego składnika wynika z jawnej daty włączenia kodów, więc do otwarcia sejfu żaden kod nie przejdzie
    /// (passkey - tak, nie zależy od klucza serwera).
    /// </summary>
    public bool CodesUnreadable => store.ServerKey is null;

    /// <summary>
    /// Sejf da się otworzyć na kroku drugiego składnika: kody są nieczytelne, sejf ma klucze zamknięte po zmianie pliku z hosta, a logujący się
    /// jest administratorem - inaczej nikt z kodami z aplikacji, także administrator, nie zalogowałby się, żeby otworzyć sejf w Ustawieniach.
    /// </summary>
    public bool CanUnlockVault(User user) =>
        CodesUnreadable && user is { IsAdmin: true, IsActive: true, IsDemo: false } && secrets.GetStatus() is { Enabled: true, LockedGenerations: > 0 };

    /// <summary>
    /// Otwarcie sejfu hasłem odzyskiwania na kroku drugiego składnika - ta sama droga co karta sejfu w Ustawieniach (tylko administrator).
    /// Drugiego składnika to nie zastępuje: po otwarciu sejfu kody znów działają i trzeba podać kod. Błędne hasło liczy się jak błędny kod
    /// (blokada po serii) i do limitu prób hasła sejfu wspólnego z kartą sejfu w Ustawieniach (przy jego blokadzie - <see cref="DomainException"/>
    /// z czasem do końca), więc hasła sejfu nie da się tu zgadywać. Accepted - sejf jest otwarty (teraz albo w międzyczasie).
    /// </summary>
    public async Task<SecondFactorResult> UnlockVaultAsync(Guid userId, string? recoveryPassword, CancellationToken ct = default)
    {
        using var gate = await LockUserAsync(userId, ct);
        if (IsLocked(userId))
        {
            return SecondFactorResult.Locked;
        }

        // Sejf otwarty w międzyczasie (np. podwójne kliknięcie albo drugi administrator) - nie ma czego otwierać, kody już działają.
        if (!CodesUnreadable)
        {
            return SecondFactorResult.Accepted;
        }

        if (await secrets.UnlockAsync(userId, recoveryPassword ?? string.Empty, ct) > 0)
        {
            logger.LogInformation("Sejf kluczy otwarty hasłem odzyskiwania przy logowaniu administratora {UserId} (krok drugiego składnika)", userId);
            return SecondFactorResult.Accepted;
        }

        if (!CodesUnreadable)
        {
            return SecondFactorResult.Accepted; // równoległe żądanie otworzyło sejf, zanim to sprawdziło hasło - nie było już czego otwierać
        }

        CountFailure(userId);
        return SecondFactorResult.Wrong;
    }

    public static TotpSetup BeginTotp(User user)
    {
        var secret = Totp.NewSecret();
        return new TotpSetup(secret, Totp.Format(secret), Totp.Uri(user.UserName, secret));
    }

    /// <summary>
    /// Włącza kody z aplikacji po wpisaniu pierwszego kodu (dowód, że aplikacja ma sekret) i bieżącego hasła - samo ciasteczko sesji nie
    /// wystarcza: przejęta sesja włączyłaby kody z sekretem atakującego i zablokowała właścicielowi logowanie. Wynik - nowe kody zapasowe
    /// do pokazania (<see cref="BackupCodesOnEnable"/>), null - zostają dotychczasowe.
    /// </summary>
    public async Task<IReadOnlyList<string>?> ConfirmTotpAsync(Guid userId, string secret, string code, string? password, CancellationToken ct = default)
    {
        var user = await EditableUserAsync(userId, ct);
        await ConfirmPasswordAsync(user, password, ct);
        if (Totp.Match(secret, code, time.GetUtcNow(), 0) is not { } step)
        {
            throw new DomainException("Kod nie pasuje - sprawdź, czy zegar telefonu jest ustawiony automatycznie, i wpisz kod widoczny teraz w aplikacji.");
        }

        using var gate = await LockUserAsync(userId, ct);
        // Stan po wejściu w blokadę - logowanie dwuskładnikowe mógł już włączyć (i wydać kody) równolegle dodany pierwszy passkey.
        var current = await EditableUserAsync(userId, ct);
        var codes = BackupCodesOnEnable(current, await IsRequiredAsync(current, ct));
        await users.PatchAsync(userId, u =>
        {
            (u.TotpSecret, u.TotpEnabledAtUtc, u.TotpLastStep) = (secret, time.GetUtcNow().UtcDateTime, step);
            if (codes is not null)
            {
                u.BackupCodes = SerializeBackup(codes);
            }
        }, ct);
        logger.LogInformation("Użytkownik {UserId} włączył kody z aplikacji uwierzytelniającej", userId);
        return codes;
    }

    /// <summary>
    /// Wyłącza kody z aplikacji (potwierdzenie hasłem); bez passkeys znika też drugi składnik razem z kodami zapasowymi. Przy zamkniętym sejfie
    /// kluczy serwera - odmowa (<see cref="VaultClosedMessage"/>).
    /// </summary>
    public async Task DisableTotpAsync(Guid userId, string password, CancellationToken ct = default)
    {
        var user = await EditableUserAsync(userId, ct);
        await ConfirmPasswordAsync(user, password, ct);
        using var gate = await LockUserAsync(userId, ct);
        EnsureVaultOpen();
        var hasPasskeys = await passkeys.CountAsync(userId, ct) > 0;
        await users.PatchAsync(userId, u =>
        {
            (u.TotpSecret, u.TotpEnabledAtUtc, u.TotpLastStep) = (null, null, 0);
            if (!hasPasskeys)
            {
                u.BackupCodes = null;
            }
        }, ct);
        logger.LogInformation("Użytkownik {UserId} wyłączył kody z aplikacji uwierzytelniającej", userId);
    }

    /// <summary>Nowe kody zapasowe (potwierdzenie hasłem) - poprzednie przestają działać.</summary>
    public async Task<IReadOnlyList<string>> RegenerateBackupCodesAsync(Guid userId, string password, CancellationToken ct = default)
    {
        var user = await EditableUserAsync(userId, ct);
        await ConfirmPasswordAsync(user, password, ct);
        using var gate = await LockUserAsync(userId, ct);
        if (!await IsRequiredAsync(await EditableUserAsync(userId, ct), ct))
        {
            throw new DomainException("Kody zapasowe są częścią logowania dwuskładnikowego - najpierw włącz kody z aplikacji albo dodaj passkey.");
        }

        var codes = NewBackupCodes();
        await users.PatchAsync(userId, u => u.BackupCodes = SerializeBackup(codes), ct);
        return codes;
    }

    /// <summary>
    /// Kody zapasowe po dodaniu passkeya (już zapisanego): nowe do pokazania, gdy to on włączył logowanie dwuskładnikowe
    /// (<see cref="BackupCodesOnEnable"/>), null - zostają dotychczasowe.
    /// </summary>
    public async Task<IReadOnlyList<string>?> BackupCodesForNewPasskeyAsync(Guid userId, CancellationToken ct = default)
    {
        using var gate = await LockUserAsync(userId, ct);
        var user = await EditableUserAsync(userId, ct);
        // Drugi składnik był włączony już wcześniej: kody z aplikacji albo passkey inny niż właśnie dodany.
        var wasEnabled = user.TotpEnabledAtUtc is not null || await passkeys.CountAsync(userId, ct) > 1;
        if (BackupCodesOnEnable(user, wasEnabled) is not { } codes)
        {
            return null;
        }

        await users.PatchAsync(userId, u => u.BackupCodes = SerializeBackup(codes), ct);
        return codes;
    }

    /// <summary>
    /// Kody zapasowe przy dodaniu drugiego składnika. Gdy logowanie dwuskładnikowe dopiero się włącza (także ponownie) - zawsze nowe, a wcześniejsze
    /// przestają działać: inaczej wróciłyby kody sprzed wyłączenia, np. zostawione w zaszyfrowanym pakiecie po usunięciu ostatniego passkeya
    /// przy zamkniętym sejfie (zamknięty wiersz nie zmienia pakietu). Gdy już było włączone - zostają dotychczasowe (null), chyba że konto
    /// żadnych nie ma. Nowe kody wywołujący pokazuje do zanotowania - nie mogą zastąpić zapisanych wcześniej po cichu.
    /// </summary>
    private static List<string>? BackupCodesOnEnable(User user, bool wasEnabled) => !wasEnabled || user.BackupCodes is null ? NewBackupCodes() : null;

    /// <summary>
    /// Drugi składnik przy logowaniu hasłem: kod z aplikacji (bieżący ±30 s, każdy tylko raz) albo kod zapasowy (zużywa się). Seria błędnych
    /// kodów blokuje konto na chwilę - także dla poprawnych kodów, jak blokada po błędnych hasłach. Kody działają tylko wtedy, gdy są włączone
    /// według jawnych kolumn: kod z aplikacji - przy dacie włączenia, kod zapasowy - przy włączonym drugim składniku. Sekret albo kody zostawione
    /// w zaszyfrowanym pakiecie po wyłączeniu przy zamkniętym sejfie (przed odmową w <see cref="DisableTotpAsync"/>) nie wracają po jego otwarciu.
    /// </summary>
    public async Task<SecondFactorResult> VerifyAsync(Guid userId, string? code, CancellationToken ct = default)
    {
        using var gate = await LockUserAsync(userId, ct);
        if (IsLocked(userId))
        {
            return SecondFactorResult.Locked;
        }

        var accepted = false;
        if (await users.GetByIdAsync(userId, ct) is { } user) // stan po wejściu w blokadę - poprzednie żądanie mogło właśnie zużyć kod
        {
            if (user is { TotpEnabledAtUtc: not null, TotpSecret: { } secret } && Totp.Match(secret, code, time.GetUtcNow(), user.TotpLastStep) is { } step)
            {
                // Krok zapisany w bieżącym wierszu - ten sam kod nie przejdzie drugi raz (równoległe żądania czekają na blokadę użytkownika).
                await users.PatchAsync(userId, u =>
                {
                    if (step > u.TotpLastStep)
                    {
                        u.TotpLastStep = step;
                        accepted = true;
                    }
                }, ct);
            }
            else if (NormalizeBackup(code) is { } normalized && BackupHashes(user.BackupCodes).Hashes.Count > 0 && await IsRequiredAsync(user, ct))
            {
                await users.PatchAsync(userId, u =>
                {
                    var stored = BackupHashes(u.BackupCodes);
                    var hash = HashBackup(stored.Salt, normalized);
                    var index = stored.Hashes.FindIndex(h => CryptographicOperations.FixedTimeEquals(Convert.FromBase64String(h), hash));
                    if (index >= 0)
                    {
                        stored.Hashes.RemoveAt(index);
                        u.BackupCodes = JsonSerializer.Serialize(stored);
                        accepted = true;
                    }
                }, ct);
                if (accepted)
                {
                    logger.LogInformation("Użytkownik {UserId} zalogował się kodem zapasowym", userId);
                }
            }
        }

        if (accepted)
        {
            attempts.Reset(PasswordAttempts.SecondFactorKey(userId));
            return SecondFactorResult.Accepted;
        }

        CountFailure(userId);
        return SecondFactorResult.Wrong;
    }

    /// <summary>Przy zamkniętym sejfie kluczy serwera drugiego składnika nie da się wyłączyć (<see cref="VaultClosedMessage"/>).</summary>
    private void EnsureVaultOpen()
    {
        if (CodesUnreadable)
        {
            throw new DomainException(VaultClosedMessage);
        }
    }

    /// <summary>
    /// Blokada drugiego składnika po serii błędnych kodów - licznik tej samej budowy co hasła (<see cref="PasswordAttempts"/>: po 5 błędach
    /// 1 minuta, każda kolejna seria dwa razy dłużej, najwyżej 30 minut), pod osobnym kluczem (<see cref="PasswordAttempts.SecondFactorKey"/>).
    /// </summary>
    private bool IsLocked(Guid userId) => attempts.IsLocked(PasswordAttempts.SecondFactorKey(userId));

    /// <summary>Błędny kod albo hasło sejfu na kroku drugiego składnika - liczy się do blokady (<see cref="IsLocked"/>).</summary>
    private void CountFailure(Guid userId)
    {
        if (attempts.CountFailure(PasswordAttempts.SecondFactorKey(userId), existingAccount: true) is { } lockedFor)
        {
            logger.LogWarning("Logowanie dwuskładnikowe użytkownika {UserId} zablokowane na {Minutes} min po serii błędnych kodów", userId, lockedFor.TotalMinutes);
        }
    }

    /// <summary>
    /// Bieżące hasło przed zmianą passkeys (dodanie, otwieranie nim danych): samo ciasteczko sesji nie wystarcza - przejęte dawałoby trwały
    /// dostęp do odszyfrowanych danych bez hasła i drugiego składnika.
    /// </summary>
    public async Task EnsurePasswordAsync(Guid userId, string? password, CancellationToken ct = default) =>
        await ConfirmPasswordAsync(await EditableUserAsync(userId, ct), password, ct);

    /// <summary>
    /// Usuwa passkey (potwierdzenie hasłem - przejęta sesja nie osłabi logowania); gdy znika ostatni drugi składnik (bez kodów z aplikacji),
    /// znikają też kody zapasowe.
    /// </summary>
    public async Task DeletePasskeyAsync(Guid userId, Guid passkeyId, string password, CancellationToken ct = default)
    {
        var user = await EditableUserAsync(userId, ct);
        await ConfirmPasswordAsync(user, password, ct);
        using var gate = await LockUserAsync(userId, ct);
        await passkeys.DeleteAsync(userId, passkeyId, ct);
        if ((await EditableUserAsync(userId, ct)).TotpEnabledAtUtc is null && await passkeys.CountAsync(userId, ct) == 0)
        {
            await users.PatchAsync(userId, u => u.BackupCodes = null, ct);
        }
    }

    /// <summary>
    /// Administrator wyłącza (ze swoim hasłem) logowanie dwuskładnikowe użytkownikowi, który stracił telefon i kody zapasowe (kody, sekret i passkeys). Własnego nie -
    /// to robi się w swojej karcie z hasłem, bo jedno kliknięcie bez hasła z przejętej sesji administratora osłabiłoby jego logowanie.
    /// Przy zamkniętym sejfie kluczy serwera - odmowa (<see cref="VaultClosedMessage"/>), zanim cokolwiek zniknie.
    /// </summary>
    public async Task AdminResetAsync(Guid adminId, string? adminPassword, Guid userId, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, adminId, ct);
        if (adminId == userId)
        {
            throw new DomainException("Własne logowanie dwuskładnikowe wyłączasz w swojej karcie „Logowanie dwuskładnikowe” w Ustawieniach - z hasłem.");
        }

        await ConfirmPasswordAsync(await users.GetByIdAsync(adminId, ct) ?? throw new AccessDeniedException(), adminPassword, ct);
        _ = await users.GetByIdAsync(userId, ct) ?? throw new DomainException("Użytkownik nie istnieje.");
        using var gate = await LockUserAsync(userId, ct);
        EnsureVaultOpen();
        await users.PatchAsync(userId, u => (u.TotpSecret, u.TotpEnabledAtUtc, u.TotpLastStep, u.BackupCodes) = (null, null, 0, null), ct);
        await passkeys.DeleteAllAsync(userId, ct);
        attempts.Reset(PasswordAttempts.SecondFactorKey(userId));
        logger.LogWarning("Administrator {AdminId} wyłączył logowanie dwuskładnikowe użytkownika {UserId}", adminId, userId);
    }

    private async Task<User> EditableUserAsync(Guid userId, CancellationToken ct)
    {
        var user = await users.GetByIdAsync(userId, ct) ?? throw new DomainException("Użytkownik nie istnieje.");
        return user.IsDemo ? throw new AccessDeniedException(DemoGuard.Message) : user;
    }

    /// <summary>Bieżące hasło przed zmianą drugiego składnika - z limitem prób wspólnym z logowaniem (<see cref="PasswordAttempts"/>).</summary>
    private Task ConfirmPasswordAsync(User user, string? password, CancellationToken ct) =>
        attempts.ConfirmAsync(user.Id, password, p => hasher.Verify(user.PasswordHash, p, out _) ? user : null, "Hasło jest nieprawidłowe.", ct);

    // ---------------------------------------------------------------- kody zapasowe

    private sealed class BackupState
    {
        public string Salt { get; set; } = string.Empty;
        public List<string> Hashes { get; set; } = [];
    }

    private static BackupState BackupHashes(string? json)
    {
        try
        {
            return json is { Length: > 0 } ? JsonSerializer.Deserialize<BackupState>(json) ?? new BackupState() : new BackupState();
        }
        catch (JsonException)
        {
            return new BackupState();
        }
    }

    private static List<string> NewBackupCodes()
    {
        var codes = new List<string>(BackupCodeCount);
        for (var i = 0; i < BackupCodeCount; i++)
        {
            codes.Add(CrockfordCode.Format(CrockfordCode.Generate(BackupCodeLength), BackupGroupLength));
        }

        return codes;
    }

    // Kody są losowe (50 bitów), więc wystarczy skrót z solą użytkownika - nie trzeba wolnego wyprowadzania jak dla haseł.
    private static string SerializeBackup(IReadOnlyList<string> codes)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var state = new BackupState
        {
            Salt = Convert.ToBase64String(salt),
            Hashes = codes.Select(c => Convert.ToBase64String(HashBackup(Convert.ToBase64String(salt), NormalizeBackup(c)!))).ToList(),
        };
        return JsonSerializer.Serialize(state);
    }

    private static byte[] HashBackup(string salt, string normalized) =>
        SHA256.HashData([.. Convert.FromBase64String(salt), .. Encoding.ASCII.GetBytes(normalized)]);

    /// <summary>
    /// Kod zapasowy wpisany albo wklejony (także ze spacjami, tabulatorami i końcami wierszy) w postaci do skrótu - normalizacja wspólna
    /// z kodem odzyskiwania (<see cref="CrockfordCode.Normalize"/>); null - to nie kod zapasowy.
    /// </summary>
    private static string? NormalizeBackup(string? code) => CrockfordCode.Normalize(code, BackupCodeLength);
}
