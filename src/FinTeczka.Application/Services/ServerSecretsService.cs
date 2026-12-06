using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.RedFolder;
using FinTeczka.Domain.Settings;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Application.Services;

/// <summary>Czytelność sekretu serwera.</summary>
public enum SecretState
{
    NotSet = 0,
    Readable = 1,
    /// <summary>Zapisany, ale nie da się go odszyfrować (utracone albo zamknięte klucze) - trzeba go wpisać ponownie albo otworzyć sejf.</summary>
    Unreadable = 2,
}

/// <summary>Skutki porzucenia zamkniętych kluczy sejfu - co przepadło i co trzeba uzupełnić.</summary>
/// <param name="ClearedSecrets">Nieczytelne sekrety usunięte z ustawień (sekret do kluczy użytkowników i klucz serwera powstają od nowa).</param>
/// <param name="EmergencyKeys">Klucze awaryjne użytkowników, które przepadły.</param>
/// <param name="Answers">Dawne odpowiedzi bliskich (zapis kluczem serwera), które przepadły.</param>
/// <param name="LoggedOut">Wylogowani użytkownicy z szyfrowaniem - przy logowaniu aplikacja poprosi ich o kod odzyskiwania.</param>
public sealed record VaultDiscardResult(int Generations, int KeyFiles, IReadOnlyList<string> ClearedSecrets, int EmergencyKeys, int Answers,
    ServerAreaReset ServerArea, int LoggedOut);

/// <summary>
/// Stan sekretów serwera: zaszyfrowane ustawienia, odpowiedzi bliskich do czerwonej teczki (nieczytelne - czyje i w czyjej teczce) i klucze
/// awaryjne użytkowników.
/// </summary>
/// <param name="EmergencyKeys">Użytkownicy z kluczem awaryjnym (zgoda na reset hasła przez administratora bez utraty dostępu do danych).</param>
/// <param name="UnreadableEmergencyKeys">Ilu z nich ma klucz awaryjny, którego nie da się odczytać - reset ich hasła wymagałby kodu odzyskiwania.</param>
public sealed record ServerSecretsHealth(IReadOnlyList<(string Name, SecretState State)> Settings, int Answers, IReadOnlyList<string> UnreadableAnswers,
    int EmergencyKeys, int UnreadableEmergencyKeys)
{
    public bool AllReadable => Settings.All(s => s.State != SecretState.Unreadable) && UnreadableAnswers.Count == 0 && UnreadableEmergencyKeys == 0;
}

/// <summary>
/// Sekrety serwera zaszyfrowane kluczami Data Protection i sejf tych kluczy (docs/szyfrowanie-danych.md, załącznik A): sprawdzanie, czy sekrety
/// dają się odczytać (po utracie albo zmianie kluczy link z czerwonej teczki przestałby działać po cichu), ponowne szyfrowanie bieżącym kluczem
/// po wymianie kluczy i hasło odzyskiwania sejfu - zmiany tylko dla administratora.
/// </summary>
public sealed class ServerSecretsService(
    IServerKeyVault vault,
    IKeyRingRefresher keyRing,
    ISecretProtector protector,
    ISettingsRepository settings,
    IRedFolderAlertRepository redFolder,
    IUserRepository users,
    Security.UserKeyMaintenance userKeys,
    Security.UserKeyPepper pepper,
    IUserKeyRepository keyRepository,
    ISealedDataMigrator migrator,
    Security.PasswordAttempts attempts,
    Security.AdminConfirmation adminConfirmation,
    ILogger<ServerSecretsService> logger)
{
    public const int MinRecoveryPasswordLength = 12;

    /// <summary>Potwierdzenie porzucenia zamkniętych kluczy sejfu - wpisywane przez administratora.</summary>
    public const string DiscardConfirmation = "porzucam zamknięte klucze";

    public ServerKeyVaultStatus GetStatus() => vault.GetStatus();

    public async Task<ServerSecretsHealth> CheckAsync(CancellationToken ct = default)
    {
        var states = new List<(string, SecretState)>();
        foreach (var setting in ProtectedSecrets.Settings)
        {
            var stored = await settings.GetAsync(setting.Key, ct);
            states.Add((setting.Name, stored is not { Length: > 0 } ? SecretState.NotSet
                : ProtectedSecrets.Read(protector, setting, stored) is null ? SecretState.Unreadable : SecretState.Readable));
        }

        var answers = await ProtectedAnswersAsync(ct);
        var unreadable = answers.Where(a => protector.Unprotect(RedFolderAlertService.AnswersPurpose, a.Recipient.AnswersProtected) is null)
            .Select(a => $"{a.Recipient.Name} (teczka: {a.OwnerName})").ToList();
        var emergency = await keyRepository.GetEmergencyKeySetsAsync(ct);
        var unreadableEmergency = emergency.Count(k => protector.Unprotect(Security.UserKeyService.EmergencyPurpose, k.EmergencyWrap!) is null);
        return new ServerSecretsHealth(states, answers.Count, unreadable, emergency.Count, unreadableEmergency);
    }

    /// <summary>
    /// Szyfruje ponownie bieżącym kluczem wszystkie czytelne sekrety (ustawienia, odpowiedzi bliskich, klucze awaryjne użytkowników) - po wymianie
    /// kluczy (pierwszy start z sejfem) stare klucze można potem usunąć. Jawny klucz Alpha Vantage z wersji sprzed szyfrowania zostaje zaszyfrowany.
    /// Wynik - liczba zaszyfrowanych sekretów.
    /// </summary>
    public async Task<int> ReprotectAllAsync(CancellationToken ct = default)
    {
        var count = 0;
        foreach (var setting in ProtectedSecrets.Settings)
        {
            if (await settings.GetAsync(setting.Key, ct) is { Length: > 0 } stored && ProtectedSecrets.Read(protector, setting, stored) is { } plain)
            {
                await settings.SetAsync(setting.Key, protector.Protect(setting.Purpose, plain), ct);
                count++;
            }
        }

        foreach (var (recipient, _) in await ProtectedAnswersAsync(ct))
        {
            var reprotected = false;
            await redFolder.UpdateRecipientAsync(recipient.Id, r =>
            {
                // Bieżący wiersz w transakcji - odpowiedzi zmienione w międzyczasie przez właściciela nie zostaną cofnięte.
                if (protector.Unprotect(RedFolderAlertService.AnswersPurpose, r.AnswersProtected) is { } answers)
                {
                    r.AnswersProtected = protector.Protect(RedFolderAlertService.AnswersPurpose, answers);
                    reprotected = true;
                }
            }, ct);
            count += reprotected ? 1 : 0;
        }

        // Klucze awaryjne (zgoda użytkownika) - też chronione kluczami Data Protection, jak w kopii zapasowej; bez ponownego zaszyfrowania
        // przestawały się otwierać po skasowaniu jawnych kluczy, a reset hasła przez administratora odbierał wtedy dostęp do danych.
        // Wywołanie przy starcie aplikacji, przed pierwszym żądaniem - zapis całego zestawu kluczy niczego równoległego nie cofnie.
        foreach (var keySet in await keyRepository.GetEmergencyKeySetsAsync(ct))
        {
            if (protector.Unprotect(Security.UserKeyService.EmergencyPurpose, keySet.EmergencyWrap!) is { } master)
            {
                keySet.EmergencyWrap = protector.Protect(Security.UserKeyService.EmergencyPurpose, master);
                await keyRepository.SaveKeySetAsync(keySet, ct);
                count++;
            }
        }

        return count;
    }

    /// <summary>
    /// Klucz Alpha Vantage zapisany jawnie przez wersję sprzed szyfrowania - szyfruje go przy starcie aplikacji, także bez sejfu kluczy.
    /// Wynik - czy był do zaszyfrowania.
    /// </summary>
    public async Task<bool> ProtectPlainAlphaVantageKeyAsync(CancellationToken ct = default)
    {
        if (await settings.GetAsync(SettingKeys.AlphaVantageApiKey, ct) is not { Length: > 0 } stored
            || protector.Unprotect(SettingsService.AlphaVantagePurpose, stored) is not null
            || SettingsService.ReadAlphaVantageKey(protector, stored) is not { } plain)
        {
            return false;
        }

        await settings.SetAsync(SettingKeys.AlphaVantageApiKey, protector.Protect(SettingsService.AlphaVantagePurpose, plain), ct);
        return true;
    }

    /// <summary>
    /// Ustawia (albo zmienia) hasło odzyskiwania sejfu. Wymaga bieżącego hasła konta administratora - przejęta sesja nie ustawi własnego hasła
    /// sejfu; złe hasła liczą się do blokady wspólnej z logowaniem (<see cref="Security.PasswordAttempts.ConfirmAsync{T}"/>).
    /// </summary>
    public async Task SetRecoveryPasswordAsync(Guid adminId, string? accountPassword, string password, string confirmation, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, adminId, ct);
        EnsureEnabled();
        if (password != confirmation)
        {
            throw new DomainException("Hasła odzyskiwania nie są identyczne.");
        }

        if (password.Length < MinRecoveryPasswordLength)
        {
            throw new DomainException($"Hasło odzyskiwania musi mieć co najmniej {MinRecoveryPasswordLength} znaków - najlepiej kilka słów, które zapiszesz poza serwerem.");
        }

        await adminConfirmation.EnsureAsync(adminId, accountPassword, ct);
        await Task.Run(() => vault.SetRecoveryPassword(password), ct); // wyprowadzenie klucza z hasła trwa ułamek sekundy - nie w wątku interfejsu
        logger.LogInformation("Sejf kluczy: administrator {AdminId} ustawił hasło odzyskiwania", adminId);
    }

    /// <summary>
    /// Czy hasło otwiera sejf - bez żadnych zmian (warto co jakiś czas upewnić się, że zapisane hasło jest właściwe). Błędne hasła liczą się
    /// do limitu prób administratora wspólnego z otwieraniem sejfu (<see cref="Security.PasswordAttempts.ConfirmVaultPasswordAsync{T}"/>).
    /// </summary>
    public async Task<bool> CheckRecoveryPasswordAsync(Guid adminId, string password, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, adminId, ct);
        EnsureEnabled();
        return await attempts.ConfirmVaultPasswordAsync<bool>(adminId, async () =>
        {
            if (password.Length == 0)
            {
                return (false, null);
            }

            var matches = await Task.Run(() => vault.CheckRecoveryPassword(password), ct);
            return (matches, matches);
        }, ct);
    }

    /// <summary>
    /// Otwiera hasłem odzyskiwania klucze zamknięte po zmianie pliku klucza z hosta (np. kontener odtworzony na nowym Proxmoxie) - sekrety zapisane
    /// wcześniej znów są czytelne, a sejf otwiera się odtąd sam. Wynik - liczba otwartych kluczy (0 - hasło nie pasuje). Błędne hasła - także
    /// z kroku drugiego składnika - liczą się do limitu prób administratora (<see cref="Security.PasswordAttempts.ConfirmVaultPasswordAsync{T}"/>).
    /// </summary>
    public async Task<int> UnlockAsync(Guid adminId, string password, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, adminId, ct);
        EnsureEnabled();
        var opened = await attempts.ConfirmVaultPasswordAsync<int>(adminId, async () =>
        {
            if (password.Length == 0)
            {
                return (0, null);
            }

            var count = await Task.Run(() => vault.Unlock(password), ct);
            // Zero bez zamkniętych kluczy - otworzył je w międzyczasie ktoś inny, więc nie było czego sprawdzać (bez liczenia próby).
            return (count, count > 0 ? true : vault.GetStatus().LockedGenerations == 0 ? null : false);
        }, ct);
        if (opened > 0)
        {
            keyRing.Refresh();
            logger.LogInformation("Sejf kluczy: hasłem odzyskiwania otwarto {Count} kluczy", opened);
            await userKeys.LoadAsync(ct); // klucz serwera do adresów e-mail i nazw znów czytelny
        }

        return opened;
    }

    /// <summary>
    /// Porzucenie zamkniętych kluczy sejfu - gdy zmienił się plik klucza z hosta, a nie ma ani hasła odzyskiwania sejfu, ani kopii .ftkopia:
    /// usuwa zamknięte klucze sejfu i zaszyfrowane nimi klucze Data Protection, a nieczytelne sekrety czyści. Sekret do kluczy użytkowników
    /// powstaje od nowa - użytkownicy otworzą dane kodem odzyskiwania (kto go nie ma, zacznie od nowa); klucz serwera też - nazwy użytkowników
    /// wracają do loginów, adresy e-mail i wiadomości osobiste znikają, a osoby z czerwonych teczek i przygotowane PDF są usuwane. Użytkownicy
    /// z szyfrowaniem są wylogowani, żeby przy logowaniu dostali prośbę o kod. Sekrety czytelne (zapisane po zmianie pliku) zostają. Nie do cofnięcia -
    /// z hasłem administratora (<see cref="AdminConfirmation"/>).
    /// </summary>
    public async Task<VaultDiscardResult> DiscardLockedKeysAsync(Guid adminId, string? adminPassword, string? confirmation, CancellationToken ct = default)
    {
        await adminConfirmation.EnsureAsync(adminId, adminPassword, ct);
        EnsureEnabled();
        if (vault.GetStatus().LockedGenerations == 0)
        {
            throw new DomainException("Sejf nie ma zamkniętych kluczy - nie ma czego porzucać.");
        }

        if (!string.Equals(confirmation?.Trim(), DiscardConfirmation, StringComparison.OrdinalIgnoreCase))
        {
            throw new DomainException($"Na potwierdzenie wpisz „{DiscardConfirmation}”.");
        }

        var unreadable = new List<ProtectedSetting>();
        foreach (var setting in ProtectedSecrets.Settings)
        {
            if (await settings.GetAsync(setting.Key, ct) is { Length: > 0 } stored && ProtectedSecrets.Read(protector, setting, stored) is null)
            {
                unreadable.Add(setting);
            }
        }

        var generations = vault.DiscardLocked();
        var keyFiles = keyRing.RemoveUnreadableKeys();
        keyRing.Refresh();
        foreach (var setting in unreadable)
        {
            await settings.SetAsync(setting.Key, string.Empty, ct);
        }

        var pepperLost = unreadable.Any(s => s.Key == SettingKeys.UserKeyPepper);
        if (pepperLost)
        {
            await pepper.GetOrCreateAsync(ct); // od razu nowy - logowanie poprosi o kod odzyskiwania zamiast zgłaszać zamknięty sejf
        }

        var serverArea = unreadable.Any(s => s.Key == SettingKeys.ServerDataKey) ? await migrator.ResetServerAreaAsync(ct) : ServerAreaReset.None;

        // Klucze awaryjne (zgoda użytkownika) i dawne odpowiedzi bliskich - zaszyfrowane porzuconymi kluczami Data Protection.
        var enabledUsers = await keyRepository.GetEnabledUserIdsAsync(ct);
        var emergency = 0;
        foreach (var keySet in await keyRepository.GetEmergencyKeySetsAsync(ct))
        {
            if (protector.Unprotect(Security.UserKeyService.EmergencyPurpose, keySet.EmergencyWrap!) is null)
            {
                keySet.EmergencyWrap = null;
                await keyRepository.SaveKeySetAsync(keySet, ct);
                emergency++;
            }
        }

        var answers = 0;
        foreach (var (recipient, _) in await ProtectedAnswersAsync(ct))
        {
            if (protector.Unprotect(RedFolderAlertService.AnswersPurpose, recipient.AnswersProtected) is null)
            {
                await redFolder.UpdateRecipientAsync(recipient.Id, r => r.AnswersProtected = string.Empty, ct);
                answers++;
            }
        }

        await userKeys.LoadAsync(ct); // nowy klucz serwera (gdy stary przepadł) od razu szyfruje jawne już nazwy i adresy

        var loggedOut = 0;
        if (pepperLost)
        {
            foreach (var userId in enabledUsers)
            {
                await users.PatchAsync(userId, u => u.SecurityStamp = Guid.NewGuid().ToString("N"), ct);
                loggedOut++;
            }
        }

        logger.LogWarning("Sejf kluczy: porzucono {Generations} zamkniętych kluczy sejfu i {Files} plików kluczy; usunięte nieczytelne sekrety: {Secrets}; "
                          + "klucze awaryjne: {Emergency}, odpowiedzi bliskich: {Answers}, nazwy użytkowników przywrócone: {Users}, osoby z teczek usunięte: {Recipients}",
            generations, keyFiles, string.Join(", ", unreadable.Select(s => s.Name)), emergency, answers, serverArea.Users, serverArea.Recipients);
        return new VaultDiscardResult(generations, keyFiles, unreadable.Select(s => s.Name).ToList(), emergency, answers, serverArea, loggedOut);
    }

    private void EnsureEnabled()
    {
        if (!vault.GetStatus().Enabled)
        {
            throw new DomainException("Sejf kluczy jest wyłączony - na serwerze włącz go plikiem klucza z hosta (instrukcja w README).");
        }
    }

    /// <summary>
    /// Osoby z czerwonych teczek z odpowiedziami w dawnym zapisie kluczem serwera i nazwy właścicieli ich teczek, w kolejności użytkowników i ich
    /// osób - dwa zapytania (sprawdzanie przy starcie i w Ustawieniach, ponowne szyfrowanie, porzucenie kluczy) zamiast osobnego o osoby każdego
    /// użytkownika.
    /// </summary>
    private async Task<List<(RedFolderRecipient Recipient, string OwnerName)>> ProtectedAnswersAsync(CancellationToken ct)
    {
        var byOwner = (await redFolder.GetRecipientsWithProtectedAnswersAsync(ct)).ToLookup(r => r.OwnerUserId);
        return (await users.GetAllAsync(ct)).SelectMany(owner => byOwner[owner.Id].Select(r => (Recipient: r, OwnerName: owner.DisplayName))).ToList();
    }
}
