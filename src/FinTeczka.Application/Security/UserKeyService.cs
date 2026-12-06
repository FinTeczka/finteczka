using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Users;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Application.Security;

/// <summary>Parametry kluczy użytkowników (testy zmniejszają liczbę iteracji, żeby logowanie w testach nie trwało pół sekundy).</summary>
public sealed class UserKeyOptions
{
    public int PasswordIterations { get; init; } = UserKeyDerivation.DefaultPasswordIterations;

    /// <summary>Ważność sesji kluczy - jak ciasteczka logowania (przedłużana przy używaniu).</summary>
    public TimeSpan SessionLifetime { get; init; } = TimeSpan.FromDays(14);
}

public enum KeyOpenStatus
{
    /// <summary>Konto bez szyfrowania (demonstracyjne - jego hasło jest publiczne).</summary>
    NotUsed = 0,
    Opened = 1,
    /// <summary>Szyfrowanie włączone przy tym logowaniu - trzeba pokazać kod odzyskiwania.</summary>
    Enabled = 2,
    /// <summary>Administrator ustawił nowe hasło (albo sekret serwera jest inny niż przy zawinięciu) - dane otworzy kod odzyskiwania.</summary>
    NeedsRecoveryCode = 3,
    /// <summary>Sekret serwera jest nieczytelny (zamknięty sejf kluczy) - dane otworzą się po otwarciu sejfu przez administratora.</summary>
    Unavailable = 4,
    /// <summary>Dane otwarte kodem odzyskiwania - nowy kod do pokazania.</summary>
    Recovered = 5,
}

/// <summary>Sesja kluczy do ciasteczka logowania: identyfikator i klucz (Base64), którym zawinięty jest w bazie klucz główny.</summary>
public sealed record KeySessionTicket(Guid SessionId, string SessionKey);

public sealed record KeyOpenResult(KeyOpenStatus Status, KeySessionTicket? Session = null);

/// <param name="NeedsRecoveryCode">Hasło zmienił administrator - dane otworzy kod odzyskiwania.</param>
public sealed record UserKeyStatus(bool Enabled, bool Unlocked, DateTime? EnabledAtUtc, DateTime? RecoveryCreatedAtUtc, bool EmergencyAccess, bool NeedsRecoveryCode);

/// <summary>
/// Klucze danych użytkownika (docs/szyfrowanie-danych.md, punkty 5-6): włączenie szyfrowania przy pierwszym logowaniu (klucz główny, klucze
/// obszarów, kod odzyskiwania, zaszyfrowanie dotychczasowych danych), otwieranie hasłem i z ciasteczka sesji, zmiana i reset hasła, nowy kod
/// odzyskiwania i klucz awaryjny za zgodą użytkownika. Klucz główny nigdy nie trafia do bazy jawnie - tylko w zawinięciach.
/// </summary>
public sealed class UserKeyService(
    IUserKeyRepository repository,
    IShareRepository shares,
    IPasskeyRepository passkeys,
    UserKeyStore store,
    UserKeyPepper pepper,
    ISealedDataMigrator migrator,
    ISecretProtector protector,
    PasswordAttempts attempts,
    UserKeyOptions options,
    TimeProvider time,
    ILogger<UserKeyService> logger)
{
    public const string EmergencyPurpose = "FinTeczka.UserKeys.Emergency";

    /// <summary>
    /// Zmiany zestawu kluczy jednego użytkownika po kolei (odczyt, zmiana, zapis całego zestawu) - np. podwójne „Zaloguj” przy pierwszym
    /// logowaniu tworzyło dwa klucze główne, a dane zaszyfrowane pierwszym nie otwierały się już nigdy; dwa równoległe „zacznij od nowa”
    /// rozjeżdżały zestaw w bazie i w pamięci.
    /// </summary>
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> KeySetGates = new();

    private static async Task<KeySetLock> LockKeySetAsync(Guid userId, CancellationToken ct)
    {
        var gate = KeySetGates.GetOrAdd(userId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        return new KeySetLock(gate);
    }

    private readonly struct KeySetLock(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    /// <summary>Obszary z kluczami użytkownika - brakujące (np. obszar dodany w nowej wersji) powstają przy otwarciu kluczy.</summary>
    public static readonly IReadOnlyList<KeyArea> UserAreas = [KeyArea.Media, KeyArea.RedFolder, KeyArea.Expenses, KeyArea.Portfolio, KeyArea.Profile];

    /// <summary>
    /// Po poprawnym haśle (logowanie, rejestracja): otwiera klucze i tworzy sesję kluczy do ciasteczka, a przy pierwszym logowaniu włącza
    /// szyfrowanie i szyfruje dotychczasowe dane.
    /// </summary>
    public async Task<KeyOpenResult> OpenAsync(User user, string password, CancellationToken ct = default)
    {
        if (user.IsDemo)
        {
            return new KeyOpenResult(KeyOpenStatus.NotUsed);
        }

        using var keySetLock = await LockKeySetAsync(user.Id, ct);
        var keySet = await repository.GetKeySetAsync(user.Id, ct);
        if (keySet is null)
        {
            return await EnableAsync(user.Id, password, ct);
        }

        var serverPepper = await pepper.TryGetAsync(ct);
        if (serverPepper is null)
        {
            logger.LogWarning("Klucze danych użytkownika {UserId} nie otworzyły się - sekret serwera jest nieczytelny (zamknięty sejf kluczy)", user.Id);
            return new KeyOpenResult(KeyOpenStatus.Unavailable);
        }

        byte[]? master = null;
        if (keySet.PasswordWrap is { } passwordWrap && keySet.PepperId == serverPepper.Id)
        {
            master = OpenPasswordWrap(keySet, passwordWrap, password, serverPepper);
            if (master is null)
            {
                logger.LogError("Zawinięcie kluczy użytkownika {UserId} hasłem się nie otworzyło mimo poprawnego hasła", user.Id);
            }
            else if (keySet.PasswordIterations < options.PasswordIterations)
            {
                WrapWithPassword(keySet, master, password, serverPepper); // mocniejsze parametry niż przy zawinięciu
                await repository.SaveKeySetAsync(keySet, ct);
            }
        }
        else if (keySet.PasswordWrap is null && OpenEmergencyWrap(keySet) is { } emergency)
        {
            // Hasło ustawił administrator, a użytkownik zgodził się na klucz awaryjny - dane zostają dostępne.
            master = emergency;
            WrapWithPassword(keySet, master, password, serverPepper);
            await repository.SaveKeySetAsync(keySet, ct);
        }

        if (master is null)
        {
            return new KeyOpenResult(KeyOpenStatus.NeedsRecoveryCode);
        }

        await UnlockAsync(user.Id, master, ct);
        return new KeyOpenResult(KeyOpenStatus.Opened, await CreateSessionAsync(user.Id, master, ct));
    }

    /// <summary>
    /// Otwarcie danych kodem odzyskiwania (po resecie hasła przez administratora albo przywróceniu kopii z innym sekretem serwera) z nowym hasłem
    /// użytkownika - hasło ustawione przez administratora zna administrator, więc nie może ono otwierać danych. Po sprawdzeniu kodu
    /// <paramref name="setPassword"/> zapisuje nowe hasło konta ze zmienionym znacznikiem bezpieczeństwa (inne sesje, także administratora
    /// zalogowanego jako ten użytkownik, przestają działać), klucz główny dostaje zawinięcie nowym hasłem, a w miejsce starego kodu (mógł zostać
    /// ujawniony) - nowy do pokazania. Wszystkie dotychczasowe sesje kluczy się kończą, a bieżąca przeglądarka dostaje nową. Passkeys przestają
    /// otwierać dane, jak przy zmianie hasła. Null - nieprawidłowy kod (nic się nie zmienia).
    /// </summary>
    public async Task<KeyOpenResult?> RecoverAsync(User user, string recoveryCode, string newPassword, Func<CancellationToken, Task> setPassword,
        CancellationToken ct = default)
    {
        using var keySetLock = await LockKeySetAsync(user.Id, ct);
        var keySet = await repository.GetKeySetAsync(user.Id, ct) ?? throw new DomainException("Szyfrowanie danych nie jest włączone.");
        var normalized = RecoveryCode.Normalize(recoveryCode) ?? throw new DomainException(
            $"Kod odzyskiwania ma {RecoveryCode.Length} znaków ({RecoveryCode.Groups} grup po {RecoveryCode.GroupLength}) - sprawdź, czy jest przepisany w całości.");
        if (!Aead.TryOpen(UserKeyDerivation.RecoveryKey(normalized, Convert.FromBase64String(keySet.RecoverySalt)), Convert.FromBase64String(keySet.RecoveryWrap),
                Aad("recovery", user.Id), out var master))
        {
            return null;
        }

        var serverPepper = await pepper.GetOrCreateAsync(ct);

        // Najpierw hasło konta: gdyby dalszy zapis się nie udał, nowe hasło znów prowadzi do kodu odzyskiwania (stary kod działa dalej),
        // zamiast zostawić klucz główny zawinięty hasłem, którego konto nie przyjmuje.
        await setPassword(ct);
        WrapWithPassword(keySet, master, newPassword, serverPepper);
        var code = WrapWithNewRecoveryCode(keySet, master);
        await repository.SaveKeySetAsync(keySet, ct);
        await passkeys.ClearPrfWrapsAsync(user.Id, ct); // jak przy zmianie hasła - passkeys zostają drugim składnikiem

        // Koniec dotychczasowych sesji kluczy (z kluczami w pamięci i oczekującym kodem), potem klucze i nowy kod dla bieżącej przeglądarki.
        await EndAllSessionsAsync(user.Id, ct);
        await UnlockAsync(user.Id, master, ct);
        store.SetPendingRecoveryCode(user.Id, RecoveryCode.Format(code));
        logger.LogInformation("Dane użytkownika {UserId} otwarte kodem odzyskiwania z nowym hasłem - wydano nowy kod, pozostałe sesje zakończone", user.Id);
        return new KeyOpenResult(KeyOpenStatus.Recovered, await CreateSessionAsync(user.Id, master, ct));
    }

    /// <summary>
    /// Sesja kluczy z ciasteczka (każde żądanie, nowe okno aplikacji): po restarcie serwera albo wygaśnięciu kluczy w pamięci otwiera je ponownie.
    /// Sesja sprawdzona w bazie wystarcza przez <see cref="UserKeyStore.VerifiedSessionLifetime"/>, dopóki klucze są otwarte, a klucz z ciasteczka
    /// ten sam - kolejne żądania (także pliki statyczne) nie czytają jej z bazy; wylogowanie i koniec wszystkich sesji usuwają ją z pamięci od razu.
    /// False - sesji nie ma (wylogowanie, zmiana hasła) albo klucz z ciasteczka nie pasuje - trzeba zalogować się ponownie.
    /// </summary>
    public async Task<bool> ResumeSessionAsync(Guid userId, Guid sessionId, string sessionKey, CancellationToken ct = default)
    {
        if (store.IsSessionVerified(userId, sessionId, sessionKey))
        {
            store.Touch(userId, sessionId);
            return true;
        }

        var changesBefore = store.SessionChanges; // przed odczytem - sesja zakończona w trakcie sprawdzania nie trafi do pamięci
        var session = await repository.GetSessionAsync(sessionId, ct);
        var now = time.GetUtcNow().UtcDateTime;
        if (session is null || session.UserId != userId || session.ExpiresAtUtc <= now)
        {
            return false;
        }

        // Klucz z ciasteczka sprawdzany przy każdym żądaniu (AES-GCM to mikrosekundy) - sam identyfikator sesji niczego nie otwiera.
        var key = new byte[Aead.KeyBytes];
        if (!Convert.TryFromBase64String(sessionKey, key, out var written) || written != Aead.KeyBytes
            || !Aead.TryOpen(key, Convert.FromBase64String(session.Wrapped), Aad("session", sessionId, userId), out var master))
        {
            return false;
        }

        if (!store.IsUnlocked(userId))
        {
            await UnlockAsync(userId, master, ct);
        }

        store.Touch(userId, sessionId);
        var expiresAt = session.ExpiresAtUtc;
        if (expiresAt - now < options.SessionLifetime / 2)
        {
            expiresAt = now + options.SessionLifetime;
            await repository.ExtendSessionAsync(sessionId, expiresAt, ct);
        }

        store.RememberSession(userId, sessionId, sessionKey, new DateTimeOffset(DateTime.SpecifyKind(expiresAt, DateTimeKind.Utc)), changesBefore);
        return true;
    }

    /// <summary>Wylogowanie: usuwa sesję kluczy, a klucze w pamięci zamyka, jeśli użytkownik nie ma innej aktywnej sesji.</summary>
    public async Task EndSessionAsync(Guid userId, Guid sessionId, CancellationToken ct = default)
    {
        await repository.DeleteSessionAsync(sessionId, ct);
        store.EndSession(userId, sessionId);
    }

    /// <summary>
    /// Koniec wszystkich sesji użytkownika (zmiana hasła, blokada konta, zmiana uprawnień) - klucze w pamięci się zamykają, a kod odzyskiwania
    /// czekający na pokazanie znika.
    /// </summary>
    public async Task EndAllSessionsAsync(Guid userId, CancellationToken ct = default)
    {
        await repository.DeleteSessionsAsync(userId, ct);
        store.Lock(userId);
    }

    /// <summary>
    /// Zmiana hasła przez użytkownika (zna bieżące): nowe zawinięcie klucza głównego - dane bez zmian, a passkeys przestają otwierać dane
    /// (zostają drugim składnikiem; „Otwieraj nim dane” w Ustawieniach włącza je ponownie). Sesje kluczy kończy <see cref="EndAllSessionsAsync"/>
    /// razem ze zmianą znacznika bezpieczeństwa.
    /// </summary>
    public async Task ChangePasswordAsync(Guid userId, string currentPassword, string newPassword, CancellationToken ct = default)
    {
        using var keySetLock = await LockKeySetAsync(userId, ct);
        if (await repository.GetKeySetAsync(userId, ct) is not { } keySet)
        {
            return;
        }

        var serverPepper = await pepper.TryGetAsync(ct);
        byte[]? master = store.TryGetMasterKey(userId, out var unlocked) ? unlocked : null;
        if (master is null && keySet.PasswordWrap is { } wrap && serverPepper is not null && keySet.PepperId == serverPepper.Id)
        {
            master = OpenPasswordWrap(keySet, wrap, currentPassword, serverPepper);
        }

        if (master is null || serverPepper is null)
        {
            throw new DomainException(keySet.PasswordWrap is null
                ? "Najpierw otwórz swoje dane kodem odzyskiwania - potem zmienisz hasło."
                : "Nie można teraz zmienić hasła: klucze Twoich danych są zamknięte (sejf kluczy serwera). Poproś administratora o otwarcie sejfu.");
        }

        WrapWithPassword(keySet, master, newPassword, serverPepper);
        await repository.SaveKeySetAsync(keySet, ct);

        // Passkey dodany z przejętej sesji (np. skradzionego ciasteczka) nie może dalej otwierać danych po zmianie hasła - zmiana hasła odcina
        // wszystkie zawinięcia PRF; własne passkeys użytkownik włącza ponownie z hasłem.
        await passkeys.ClearPrfWrapsAsync(userId, ct);
    }

    /// <summary>
    /// Reset hasła przez administratora (nie zna starego): z kluczem awaryjnym klucz główny dostaje zawinięcie nowym hasłem, bez niego zawinięcie
    /// hasłem znika, a dane otworzy kod odzyskiwania użytkownika. Wynik - czy dostęp do danych został zachowany.
    /// </summary>
    public async Task<bool> ResetPasswordAsync(Guid userId, string newPassword, CancellationToken ct = default)
    {
        using var keySetLock = await LockKeySetAsync(userId, ct);
        if (await repository.GetKeySetAsync(userId, ct) is not { } keySet)
        {
            return true;
        }

        var kept = false;
        if (OpenEmergencyWrap(keySet) is { } master && await pepper.TryGetAsync(ct) is { } serverPepper)
        {
            WrapWithPassword(keySet, master, newPassword, serverPepper);
            kept = true;
        }
        else
        {
            keySet.PasswordWrap = null;
        }

        await repository.SaveKeySetAsync(keySet, ct);
        await EndAllSessionsAsync(userId, ct);
        logger.LogInformation("Reset hasła użytkownika {UserId} przez administratora - dostęp do danych {Kept}", userId,
            kept ? "zachowany kluczem awaryjnym" : "czeka na kod odzyskiwania");
        return kept;
    }

    /// <summary>
    /// „Zacznij od nowa” - dla użytkownika, którego danych nie otworzy już ani hasło, ani klucz awaryjny (reset hasła przez administratora albo
    /// inny sekret serwera), a kodu odzyskiwania nie ma: usuwa dane zaszyfrowane utraconymi kluczami, zakłada nowe klucze i wydaje nowy kod
    /// odzyskiwania. Jawne jeszcze wiersze (np. obszar dodany w nowszej wersji) zostają i szyfruje je nowy klucz. Odmawia, gdy dane mogą wrócić:
    /// klucze są otwarte, hasło albo klucz awaryjny je otwiera, sejf kluczy serwera jest zamknięty. Hasło musi być sprawdzone wcześniej.
    /// </summary>
    public async Task<KeyOpenResult> StartOverAsync(User user, string password, CancellationToken ct = default)
    {
        using var keySetLock = await LockKeySetAsync(user.Id, ct);
        var keySet = await repository.GetKeySetAsync(user.Id, ct) ?? throw new DomainException("Szyfrowanie danych nie jest włączone - nie ma czego zaczynać od nowa.");
        if (store.IsUnlocked(user.Id))
        {
            throw new DomainException("Twoje dane są otwarte - nie trzeba zaczynać od nowa.");
        }

        var serverPepper = await pepper.TryGetAsync(ct) ?? throw new DomainException(
            "Sejf kluczy serwera jest zamknięty - Twoje dane wrócą, gdy administrator go otworzy. Nie zaczynaj od nowa.");
        if (keySet.PasswordWrap is { } wrap && keySet.PepperId == serverPepper.Id && OpenPasswordWrap(keySet, wrap, password, serverPepper) is not null
            || OpenEmergencyWrap(keySet) is not null)
        {
            throw new DomainException("Twoje hasło otwiera dane - wyloguj się i zaloguj ponownie zamiast zaczynać od nowa.");
        }

        // Passkey z PRF otwiera dane także po resecie hasła przez administratora - zaczęcie od nowa skasowałoby je nieodwracalnie.
        // Gdy urządzenia z passkeyem już nie ma, usunięcie passkeya w Ustawieniach odblokowuje zaczęcie od nowa.
        if ((await passkeys.GetByUserAsync(user.Id, ct)).Any(p => p.PrfWrap is not null))
        {
            throw new DomainException("Twoje dane otwiera passkey - wyloguj się i użyj „Zaloguj się passkeyem” zamiast zaczynać od nowa. "
                + "Jeśli nie masz już tego urządzenia, usuń passkey w Ustawieniach (Logowanie dwuskładnikowe) i wtedy zacznij od nowa.");
        }

        var discarded = await migrator.DiscardOwnerAsync(user.Id, ct);
        foreach (var key in await repository.GetShareKeysForOwnerAsync(user.Id, ct))
        {
            store.RemoveSharedKey(user.Id, key.AreaKeyId, key.GranteeUserId);
        }

        await repository.DeleteAllKeysAsync(user.Id, ct);
        logger.LogWarning("Użytkownik {UserId} zaczął od nowa bez kodu odzyskiwania - usunięto {Count} wierszy zaszyfrowanych utraconymi kluczami",
            user.Id, discarded);
        var result = await EnableAsync(user.Id, password, ct);
        await passkeys.ClearPrfWrapsAsync(user.Id, ct); // zawinięcia starego klucza głównego - passkeys zostają drugim składnikiem

        // Udostępnione mu dane: właściciele z otwartymi kluczami zawijają je od razu dla jego nowego klucza publicznego, pozostali - przy logowaniu.
        foreach (var share in await shares.GetByGranteeAsync(user.Id, ct))
        {
            await SyncSharesAsync(share.OwnerUserId, ct);
        }

        return result;
    }

    /// <summary>
    /// Zawinięcie klucza głównego dla passkeya z PRF - wtedy passkey loguje i otwiera dane bez hasła. Klucze użytkownika muszą być otwarte
    /// (jest zalogowany); null - zamknięte. Klucz zawinięcia powstaje z wyniku PRF (sekret urządzenia) i identyfikatora poświadczenia.
    /// </summary>
    public string? WrapForPasskey(Guid userId, byte[] prfOutput, string credentialId) =>
        store.TryGetMasterKey(userId, out var master)
            ? Convert.ToBase64String(Aead.Seal(PasskeyKey(prfOutput, credentialId), master, Aad("passkey", userId)))
            : null;

    /// <summary>
    /// Logowanie passkeyem z PRF: klucz główny z zawinięcia wynikiem PRF - otwiera dane bez hasła (także po resecie hasła przez administratora
    /// i przy zamkniętym sejfie kluczy serwera, bo nie zależy od sekretu serwera). Null - wynik PRF nie pasuje do zawinięcia.
    /// </summary>
    public async Task<KeyOpenResult?> OpenWithPasskeyAsync(User user, byte[] prfOutput, string credentialId, string wrap, CancellationToken ct = default)
    {
        using var keySetLock = await LockKeySetAsync(user.Id, ct);
        if (await repository.GetKeySetAsync(user.Id, ct) is null
            || !Aead.TryOpen(PasskeyKey(prfOutput, credentialId), Convert.FromBase64String(wrap), Aad("passkey", user.Id), out var master))
        {
            return null;
        }

        await UnlockAsync(user.Id, master, ct);
        return new KeyOpenResult(KeyOpenStatus.Opened, await CreateSessionAsync(user.Id, master, ct));
    }

    private static byte[] PasskeyKey(byte[] prfOutput, string credentialId) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, prfOutput, Aead.KeyBytes, Encoding.UTF8.GetBytes(credentialId), "FinTeczka passkey PRF key v1"u8.ToArray());

    /// <summary>
    /// Nowy kod odzyskiwania (poprzedni przestaje działać); hasło potwierdza zawinięcie nim klucza głównego (limit prób wspólny z logowaniem).
    /// Wynik - kod do pokazania.
    /// </summary>
    public async Task<string> RegenerateRecoveryCodeAsync(Guid userId, string password, CancellationToken ct = default)
    {
        using var keySetLock = await LockKeySetAsync(userId, ct);
        var keySet = await repository.GetKeySetAsync(userId, ct) ?? throw new DomainException("Szyfrowanie danych nie jest włączone.");
        var master = await ConfirmPasswordAsync(keySet, password, ct);
        var code = RecoveryCode.Format(WrapWithNewRecoveryCode(keySet, master));
        await repository.SaveKeySetAsync(keySet, ct);
        return code;
    }

    /// <summary>
    /// Klucz awaryjny (zgoda użytkownika): klucz główny zaszyfrowany kluczami serwera, żeby reset hasła przez administratora nie odbierał dostępu do
    /// danych. Cena - operator serwera może wtedy technicznie odczytać dane tego użytkownika, więc włączenie wymaga bieżącego hasła (klucz główny
    /// z jego zawinięcia, limit prób wspólny z logowaniem) - przejęta sesja nie zamieni chwilowego dostępu w trwały dostęp przez administratora
    /// (reset hasła). Wyłączenie zmniejsza ryzyko, więc hasła nie wymaga.
    /// </summary>
    public async Task SetEmergencyAccessAsync(Guid userId, bool enabled, string? password, CancellationToken ct = default)
    {
        using var keySetLock = await LockKeySetAsync(userId, ct);
        var keySet = await repository.GetKeySetAsync(userId, ct) ?? throw new DomainException("Szyfrowanie danych nie jest włączone.");
        if (!enabled)
        {
            keySet.EmergencyWrap = null;
            await repository.SaveKeySetAsync(keySet, ct);
            logger.LogInformation("Użytkownik {UserId} wyłączył klucz awaryjny", userId);
            return;
        }

        var master = await ConfirmPasswordAsync(keySet, password, ct);
        keySet.EmergencyWrap = protector.Protect(EmergencyPurpose, Convert.ToBase64String(master));
        await repository.SaveKeySetAsync(keySet, ct);
        logger.LogWarning("Użytkownik {UserId} włączył klucz awaryjny - operator serwera może technicznie odczytać jego dane", userId);
    }

    public async Task<UserKeyStatus> GetStatusAsync(Guid userId, CancellationToken ct = default) =>
        await repository.GetKeySetAsync(userId, ct) is { } keySet
            ? new UserKeyStatus(true, store.IsUnlocked(userId), keySet.CreatedAtUtc, keySet.RecoveryCreatedAtUtc, keySet.EmergencyWrap is not null,
                keySet.PasswordWrap is null)
            : new UserKeyStatus(false, false, null, null, false, false);

    /// <summary>Kod odzyskiwania czekający na jednorazowe pokazanie (po włączeniu szyfrowania albo otwarciu danych kodem).</summary>
    public string? TakePendingRecoveryCode(Guid userId) => store.TakePendingRecoveryCode(userId);

    public bool HasPendingRecoveryCode(Guid userId) => store.HasPendingRecoveryCode(userId);

    public string? PeekPendingRecoveryCode(Guid userId) => store.PeekPendingRecoveryCode(userId);

    /// <summary>Czy klucze danych użytkownika są teraz otwarte (zalogowany z sesją kluczy).</summary>
    public bool IsUnlocked(Guid userId) => store.IsUnlocked(userId);

    /// <summary>Czy użytkownik szyfruje dane (od pierwszego logowania po wprowadzeniu szyfrowania).</summary>
    public bool IsEnabled(Guid userId) => store.IsEnabled(userId);

    private async Task<KeyOpenResult> EnableAsync(Guid userId, string password, CancellationToken ct)
    {
        ServerPepper serverPepper;
        try
        {
            serverPepper = await pepper.GetOrCreateAsync(ct);
        }
        catch (DomainException ex)
        {
            logger.LogWarning("Szyfrowanie danych użytkownika {UserId} nie zostało włączone: {Reason}", userId, ex.Message);
            return new KeyOpenResult(KeyOpenStatus.Unavailable);
        }

        var now = time.GetUtcNow().UtcDateTime;
        var master = RandomNumberGenerator.GetBytes(Aead.KeyBytes);
        var keySet = new UserKeySet { UserId = userId, CreatedAtUtc = now };
        WrapWithPassword(keySet, master, password, serverPepper);
        var code = WrapWithNewRecoveryCode(keySet, master);
        var areaKeys = UserAreas.Select(area => NewAreaKey(userId, master, area, now)).ToList();
        await repository.AddAreaKeysAsync(areaKeys.Select(k => k.Entity).ToList(), ct);
        await repository.SaveKeySetAsync(keySet, ct);
        store.MarkEnabled(userId);
        store.SetPendingRecoveryCode(userId, RecoveryCode.Format(code));

        await UnlockAsync(userId, master, ct);
        logger.LogInformation("Włączono szyfrowanie danych użytkownika {UserId}", userId);
        return new KeyOpenResult(KeyOpenStatus.Enabled, await CreateSessionAsync(userId, master, ct));
    }

    /// <summary>Otwiera klucze obszarów (brakujące tworzy), wkłada je do pamięci i szyfruje jawne jeszcze wiersze użytkownika.</summary>
    private async Task UnlockAsync(Guid userId, byte[] master, CancellationToken ct)
    {
        var opened = new List<(KeyArea Area, SealingKey Key, DateTime CreatedAtUtc)>();
        foreach (var stored in await repository.GetAreaKeysAsync(userId, ct))
        {
            if (Aead.TryOpen(master, Convert.FromBase64String(stored.Wrapped), AreaAad(stored.Area, stored.Id, userId), out var value))
            {
                opened.Add((stored.Area, new SealingKey(stored.Id, value), stored.CreatedAtUtc));
            }
            else
            {
                logger.LogError("Klucz obszaru {Area} użytkownika {UserId} nie otworzył się kluczem głównym", stored.Area, userId);
            }
        }

        var missing = UserAreas.Where(area => opened.All(k => k.Area != area)).ToList();
        if (missing.Count > 0)
        {
            var now = time.GetUtcNow().UtcDateTime;
            var created = missing.Select(area => NewAreaKey(userId, master, area, now)).ToList();
            await repository.AddAreaKeysAsync(created.Select(k => k.Entity).ToList(), ct);
            opened.AddRange(created.Select(k => (k.Entity.Area, new SealingKey(k.Entity.Id, k.Value), k.Entity.CreatedAtUtc)));
        }

        store.MarkEnabled(userId);
        store.Unlock(userId, master, opened);

        // Udostępnienia: klucz prywatny ECDH (para powstaje przy pierwszym otwarciu), zawinięcia kluczy dla odbiorców moich udostępnień
        // i klucze obszarów udostępnionych mnie. Błąd nie blokuje logowania - kolejne otwarcie spróbuje ponownie.
        try
        {
            var privateKey = await EnsureKeyPairAsync(userId, master, ct);
            await SyncSharesAsync(userId, privateKey, ct);
            await LoadSharedKeysAsync(userId, privateKey, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Nie udało się przygotować kluczy udostępnień użytkownika {UserId}", userId);
        }

        // Dane sprzed włączenia szyfrowania, z przerwanego włączenia albo z obszarów dodanych w nowej wersji aplikacji. Błąd nie blokuje
        // logowania: wiersze zostają jawne (każdy typ we własnej transakcji) i kolejne otwarcie kluczy spróbuje ponownie.
        try
        {
            if (await migrator.SealOwnerAsync(userId, ct) is > 0 and var count)
            {
                logger.LogInformation("Zaszyfrowano {Count} jawnych wierszy użytkownika {UserId}", count, userId);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Nie udało się zaszyfrować jawnych wierszy użytkownika {UserId} - zostają jawne do następnej próby", userId);
        }
    }

    /// <summary>
    /// Po zmianie udostępnień właściciela (udostępnienie, zmiana dostępu do teczki, cofnięcie): zawinięcia kluczy dla odbiorców zgodne
    /// z udostępnieniami. Wymaga otwartych kluczy właściciela; bez nich (albo bez szyfrowania) nic nie robi - nadrobi to jego kolejne logowanie.
    /// </summary>
    public async Task SyncSharesAsync(Guid ownerId, CancellationToken ct = default)
    {
        if (store.TryGetMasterKey(ownerId, out var master) && await repository.GetKeySetAsync(ownerId, ct) is { PrivateKeyWrap: { } wrap }
            && Aead.TryOpen(master, Convert.FromBase64String(wrap), Aad("ecdh", ownerId), out var privateKey))
        {
            await SyncSharesAsync(ownerId, privateKey, ct);
        }
    }

    /// <summary>
    /// Cofnięcie udostępnienia (albo samej teczki - <paramref name="areas"/>; null - wszystkie obszary): zawinięcia kluczy obszarów właściciela
    /// dla odbiorcy znikają z bazy, a odbiorca traci te klucze także w otwartej sesji. Usuwanie nie wymaga klucza głównego właściciela, więc działa
    /// również przy jego zamkniętych kluczach (po resecie hasła, przy zamkniętym sejfie), gdy <see cref="SyncSharesAsync(Guid, CancellationToken)"/>
    /// nic nie robi.
    /// </summary>
    public async Task RevokeSharedKeysAsync(Guid ownerId, Guid granteeId, IReadOnlyCollection<KeyArea>? areas = null, CancellationToken ct = default)
    {
        // Po kolei z otwieraniem kluczy właściciela - jego równoległe logowanie mogłoby właśnie zawijać klucze dla odbiorcy.
        using var keySetLock = await LockKeySetAsync(ownerId, ct);
        var revoked = (await repository.GetShareKeysForOwnerAsync(ownerId, ct))
            .Where(k => k.GranteeUserId == granteeId && (areas is null || areas.Contains(k.Area))).ToList();
        if (revoked.Count > 0)
        {
            await repository.DeleteShareKeysAsync(revoked.Select(k => k.Id).ToList(), ct);
        }

        // Wszystkie wersje kluczy tych obszarów - także przekazane odbiorcy w pamięci bez zapisanego zawinięcia.
        foreach (var areaKey in (await repository.GetAreaKeysAsync(ownerId, ct)).Where(k => areas is null || areas.Contains(k.Area)))
        {
            store.RemoveSharedKey(ownerId, areaKey.Id, granteeId);
        }

        if (revoked.Count > 0)
        {
            logger.LogInformation("Cofnięto {Count} zawinięć kluczy udostępnionych przez {OwnerId} odbiorcy {GranteeId}", revoked.Count, ownerId, granteeId);
        }
    }

    /// <summary>Obszary udostępniane odbiorcy: portfel zawsze (udostępnienie obejmuje cały portfel), teczka - gdy właściciel ją dołączył.</summary>
    private static IEnumerable<KeyArea> SharedAreas(PortfolioShare share) =>
        share.IncludeRedFolder ? [KeyArea.Portfolio, KeyArea.RedFolder] : [KeyArea.Portfolio];

    private async Task<byte[]> EnsureKeyPairAsync(Guid userId, byte[] master, CancellationToken ct)
    {
        var keySet = await repository.GetKeySetAsync(userId, ct) ?? throw new InvalidOperationException("Brak kluczy użytkownika.");
        if (keySet is { PublicKey: not null, PrivateKeyWrap: { } wrap } && Aead.TryOpen(master, Convert.FromBase64String(wrap), Aad("ecdh", userId), out var existing))
        {
            return existing;
        }

        var (publicKey, privateKey) = ShareKeyCrypto.NewKeyPair();
        keySet.PublicKey = publicKey;
        keySet.PrivateKeyWrap = Convert.ToBase64String(Aead.Seal(master, privateKey, Aad("ecdh", userId)));
        await repository.SaveKeySetAsync(keySet, ct);
        return privateKey;
    }

    /// <summary>
    /// Strona właściciela: zawinięcia bieżących kluczy obszarów dla każdego odbiorcy z kluczem publicznym (odbiorca bez szyfrowania dostanie je
    /// po swoim pierwszym logowaniu i kolejnym otwarciu kluczy właściciela); zbędne - usuwa. Odbiorca zalogowany teraz dostaje klucz od razu.
    /// </summary>
    private async Task SyncSharesAsync(Guid ownerId, byte[] privateKey, CancellationToken ct)
    {
        var wanted = (await shares.GetByOwnerAsync(ownerId, ct)).SelectMany(s => SharedAreas(s).Select(area => (s.GranteeUserId, Area: area))).ToHashSet();
        var current = UserAreas.Where(area => store.TryGetCurrentKey(ownerId, area, out _))
            .ToDictionary(area => area, area => { store.TryGetCurrentKey(ownerId, area, out var key); return key!; });
        var existing = await repository.GetShareKeysForOwnerAsync(ownerId, ct);

        var obsolete = existing.Where(k => !wanted.Contains((k.GranteeUserId, k.Area)) || !current.TryGetValue(k.Area, out var key) || key.Id != k.AreaKeyId).ToList();
        if (obsolete.Count > 0)
        {
            await repository.DeleteShareKeysAsync(obsolete.Select(k => k.Id).ToList(), ct);
            foreach (var key in obsolete)
            {
                store.RemoveSharedKey(ownerId, key.AreaKeyId, key.GranteeUserId);
            }
        }

        var kept = existing.Except(obsolete).Select(k => (k.GranteeUserId, k.Area)).ToHashSet();
        var missing = wanted.Where(w => !kept.Contains(w) && current.ContainsKey(w.Area)).ToList();
        if (missing.Count == 0)
        {
            return;
        }

        var publicKeys = await repository.GetPublicKeysAsync(missing.Select(m => m.GranteeUserId).Distinct().ToList(), ct);
        var now = time.GetUtcNow().UtcDateTime;
        var added = new List<ShareKey>();
        foreach (var (grantee, area) in missing)
        {
            var key = current[area];
            if (publicKeys.TryGetValue(grantee, out var publicKey))
            {
                added.Add(new ShareKey
                {
                    OwnerUserId = ownerId, GranteeUserId = grantee, Area = area, AreaKeyId = key.Id, CreatedAtUtc = now,
                    Wrapped = Convert.ToBase64String(ShareKeyCrypto.Wrap(privateKey, publicKey, key.Value, ownerId, grantee, area, key.Id)),
                });
            }

            if (store.IsUnlocked(grantee))
            {
                store.AddSharedKey(ownerId, key.Id, key.Value, grantee);
            }
        }

        if (added.Count > 0)
        {
            await repository.AddShareKeysAsync(added, ct);
        }
    }

    /// <summary>Strona odbiorcy: klucze obszarów udostępnionych mu przez innych - otwarte jego kluczem prywatnym, w pamięci na czas jego sesji.</summary>
    private async Task LoadSharedKeysAsync(Guid granteeId, byte[] privateKey, CancellationToken ct)
    {
        var keys = await repository.GetShareKeysForGranteeAsync(granteeId, ct);
        if (keys.Count == 0)
        {
            return;
        }

        var owners = await repository.GetPublicKeysAsync(keys.Select(k => k.OwnerUserId).Distinct().ToList(), ct);
        foreach (var key in keys)
        {
            if (owners.TryGetValue(key.OwnerUserId, out var ownerPublic)
                && ShareKeyCrypto.Unwrap(privateKey, ownerPublic, Convert.FromBase64String(key.Wrapped), key.OwnerUserId, granteeId, key.Area, key.AreaKeyId) is { } value)
            {
                store.AddSharedKey(key.OwnerUserId, key.AreaKeyId, value, granteeId);
            }
            else
            {
                logger.LogWarning("Klucz obszaru {Area} udostępniony przez {OwnerId} nie otworzył się kluczem odbiorcy {GranteeId}", key.Area, key.OwnerUserId, granteeId);
            }
        }
    }

    private async Task<KeySessionTicket> CreateSessionAsync(Guid userId, byte[] master, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var sessionKey = RandomNumberGenerator.GetBytes(Aead.KeyBytes);
        var session = new UserKeySession { UserId = userId, CreatedAtUtc = now, ExpiresAtUtc = now + options.SessionLifetime };
        session.Wrapped = Convert.ToBase64String(Aead.Seal(sessionKey, master, Aad("session", session.Id, userId)));
        await repository.AddSessionAsync(session, ct);
        store.Touch(userId, session.Id);
        return new KeySessionTicket(session.Id, Convert.ToBase64String(sessionKey));
    }

    private void WrapWithPassword(UserKeySet keySet, byte[] master, string password, ServerPepper serverPepper)
    {
        var salt = RandomNumberGenerator.GetBytes(UserKeyDerivation.SaltBytes);
        var key = UserKeyDerivation.PasswordKey(password, salt, options.PasswordIterations, serverPepper.Value);
        keySet.PasswordSalt = Convert.ToBase64String(salt);
        keySet.PasswordIterations = options.PasswordIterations;
        keySet.PepperId = serverPepper.Id;
        keySet.PasswordWrap = Convert.ToBase64String(Aead.Seal(key, master, Aad("password", keySet.UserId)));
    }

    /// <summary>Nowy kod odzyskiwania i zawinięcie nim klucza głównego (zastępuje poprzednie). Wynik - kod w postaci znormalizowanej.</summary>
    private string WrapWithNewRecoveryCode(UserKeySet keySet, byte[] master)
    {
        var code = RecoveryCode.Generate();
        var salt = RandomNumberGenerator.GetBytes(UserKeyDerivation.SaltBytes);
        keySet.RecoverySalt = Convert.ToBase64String(salt);
        keySet.RecoveryWrap = Convert.ToBase64String(Aead.Seal(UserKeyDerivation.RecoveryKey(code, salt), master, Aad("recovery", keySet.UserId)));
        keySet.RecoveryCreatedAtUtc = time.GetUtcNow().UtcDateTime;
        return code;
    }

    /// <summary>
    /// Klucz główny z zawinięcia bieżącym hasłem - potwierdzenie hasła z limitem prób wspólnym z logowaniem (<see cref="PasswordAttempts"/>).
    /// Gdy zawinięcia nie otworzy teraz żadne hasło (reset przez administratora, inny albo nieczytelny sekret serwera), odmowa bez liczenia próby.
    /// </summary>
    private async Task<byte[]> ConfirmPasswordAsync(UserKeySet keySet, string? password, CancellationToken ct)
    {
        var serverPepper = await pepper.TryGetAsync(ct) ?? throw new DomainException(
            "Klucze Twoich danych są teraz zamknięte (sejf kluczy serwera) - poproś administratora o otwarcie sejfu.");
        if (keySet.PasswordWrap is not { } wrap || keySet.PepperId != serverPepper.Id)
        {
            throw new DomainException("Najpierw otwórz swoje dane kodem odzyskiwania.");
        }

        return await attempts.ConfirmAsync(keySet.UserId, password, p => OpenPasswordWrap(keySet, wrap, p, serverPepper), "Nieprawidłowe hasło.", ct);
    }

    private static byte[]? OpenPasswordWrap(UserKeySet keySet, string wrap, string password, ServerPepper serverPepper)
    {
        var key = UserKeyDerivation.PasswordKey(password, Convert.FromBase64String(keySet.PasswordSalt), keySet.PasswordIterations, serverPepper.Value);
        return Aead.TryOpen(key, Convert.FromBase64String(wrap), Aad("password", keySet.UserId), out var master) ? master : null;
    }

    private byte[]? OpenEmergencyWrap(UserKeySet keySet)
    {
        if (keySet.EmergencyWrap is not { } wrap || protector.Unprotect(EmergencyPurpose, wrap) is not { } plain)
        {
            return null;
        }

        var master = Convert.FromBase64String(plain);
        return master.Length == Aead.KeyBytes ? master : null;
    }

    private static (UserAreaKey Entity, byte[] Value) NewAreaKey(Guid userId, byte[] master, KeyArea area, DateTime now)
    {
        var value = RandomNumberGenerator.GetBytes(Aead.KeyBytes);
        var entity = new UserAreaKey { UserId = userId, Area = area, CreatedAtUtc = now };
        entity.Wrapped = Convert.ToBase64String(Aead.Seal(master, value, AreaAad(area, entity.Id, userId)));
        return (entity, value);
    }

    private static byte[] AreaAad(KeyArea area, Guid keyId, Guid userId) => Aad($"area:{area}", keyId, userId);

    private static byte[] Aad(string purpose, Guid id, Guid? second = null) =>
        [.. Encoding.ASCII.GetBytes(purpose), .. id.ToByteArray(), .. second?.ToByteArray() ?? []];
}
