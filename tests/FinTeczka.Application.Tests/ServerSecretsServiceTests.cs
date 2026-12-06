using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Security;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.RedFolder;
using FinTeczka.Domain.Settings;

namespace FinTeczka.Application.Tests;

public sealed class ServerSecretsServiceTests
{
    [Fact]
    public async Task Alpha_vantage_key_is_stored_encrypted_and_a_plain_one_from_an_older_version_still_works_until_it_is_encrypted_again()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var stored = host.Get<ISettingsRepository>();

        await host.Settings.SetAlphaVantageKeyAsync(admin.Id, "NOWYKLUCZ1234567");
        Assert.DoesNotContain("NOWYKLUCZ1234567", await stored.GetAsync(SettingKeys.AlphaVantageApiKey));
        Assert.Equal("NOWYKLUCZ1234567", await host.Settings.GetAlphaVantageKeyAsync());

        // Wersja sprzed szyfrowania zapisała klucz jawnie - działa dalej, a start aplikacji (także bez sejfu) go szyfruje.
        var secrets = host.Get<ServerSecretsService>();
        Assert.False(await secrets.ProtectPlainAlphaVantageKeyAsync()); // już zaszyfrowany - bez zmian
        await stored.SetAsync(SettingKeys.AlphaVantageApiKey, "STARYKLUCZ123456");
        Assert.Equal("STARYKLUCZ123456", await host.Settings.GetAlphaVantageKeyAsync());
        Assert.True(await secrets.ProtectPlainAlphaVantageKeyAsync());
        Assert.DoesNotContain("STARYKLUCZ123456", await stored.GetAsync(SettingKeys.AlphaVantageApiKey));
        Assert.Equal("STARYKLUCZ123456", await host.Settings.GetAlphaVantageKeyAsync());

        // Ponowne szyfrowanie sekretów (pierwszy start z sejfem) też szyfruje jawny klucz.
        await stored.SetAsync(SettingKeys.AlphaVantageApiKey, "STARYKLUCZ123456");
        await secrets.ReprotectAllAsync();
        Assert.DoesNotContain("STARYKLUCZ123456", await stored.GetAsync(SettingKeys.AlphaVantageApiKey));
        Assert.Equal("STARYKLUCZ123456", await host.Settings.GetAlphaVantageKeyAsync());
    }

    [Fact]
    public async Task Check_lists_secrets_that_cannot_be_decrypted_and_reprotect_rewrites_only_readable_ones()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var jan = await host.RegisterAsync("jan");
        var settings = host.Get<ISettingsRepository>();
        var protector = host.Get<ISecretProtector>();
        var secrets = host.Get<ServerSecretsService>();
        Assert.True((await secrets.CheckAsync()).AllReadable); // nic nie ustawiono

        await settings.SetAsync(SettingKeys.SmtpPassword, protector.Protect(MailService.PasswordPurpose, "haslo-smtp"));
        await host.Alerts.SaveRecipientAsync(jan.Id, null,
            new RedFolderRecipientInput("Anna", "anna@example.com", "Imię kota?", "Ulubione miejsce?", "Drzewo w ogrodzie?", "Mruczek", "Morze", "Lipa"));
        await host.Alerts.SaveRecipientAsync(jan.Id, null,
            new RedFolderRecipientInput("Piotr", "piotr@example.com", "Imię kota?", "Ulubione miejsce?", "Drzewo w ogrodzie?", "Mruczek", "Góry", "Dąb"));
        var piotr = (await host.Get<IRedFolderAlertRepository>().GetRecipientsAsync(jan.Id)).Single(r => r.Name == "Piotr");

        // Odpowiedzi Piotra zaszyfrowane kluczem, którego już nie ma (np. przepadł przy przenoszeniu) - link z teczki nie zadziała.
        await host.Get<IRedFolderAlertRepository>().UpdateRecipientAsync(piotr.Id, r => r.AnswersProtected = "inny-klucz:xyz");
        await settings.SetAsync(SettingKeys.AlphaVantageApiKey, "inny-klucz:abc");

        var health = await secrets.CheckAsync();

        Assert.False(health.AllReadable);
        // Klucz serwera do adresów e-mail i nazw powstaje przy starcie; sekret do kluczy użytkowników - przy pierwszym włączeniu szyfrowania.
        Assert.Equal(new[]
        {
            ("Hasło poczty wychodzącej (SMTP)", SecretState.Readable), ("Klucz Alpha Vantage", SecretState.Unreadable),
            ("Klucz Eulerpool", SecretState.NotSet), ("Sekret do kluczy użytkowników", TestHost.EncryptAllUsers ? SecretState.Readable : SecretState.NotSet),
            ("Klucz serwera do adresów e-mail i nazw", SecretState.Readable),
        }, health.Settings);
        // Odpowiedzi kluczem serwera są tylko u właścicieli bez szyfrowania danych - u szyfrujących chroni je klucz teczki (Anna), a Piotr ma
        // w teście nieczytelny zapis kluczem serwera.
        Assert.Equal(TestHost.EncryptAllUsers ? 1 : 2, health.Answers);
        Assert.Equal(["Piotr (teczka: jan)"], health.UnreadableAnswers);
        // Hasło SMTP i klucz serwera, do tego odpowiedzi Anny (bez szyfrowania danych) albo sekret do kluczy (z szyfrowaniem); nieczytelnych nie ruszamy.
        Assert.Equal(3, await secrets.ReprotectAllAsync());
        Assert.Equal("inny-klucz:xyz", (await host.Get<IRedFolderAlertRepository>().GetRecipientsAsync(jan.Id)).Single(r => r.Name == "Piotr").AnswersProtected);
    }

    [Fact]
    public async Task Check_names_unreadable_answers_with_the_owner_of_each_folder_in_the_order_of_users_and_their_people()
    {
        using var host = new TestHost();
        await host.Users.RegisterAsync("admin", "Administrator", TestHost.Password);
        var jan = await host.Users.RegisterAsync("jan", "Jan", TestHost.Password);
        var ewa = await host.Users.RegisterAsync("ewa", "Ewa", TestHost.Password);
        var repository = host.Get<IRedFolderAlertRepository>();
        async Task<Guid> AddAsync(Guid ownerId, string name) => await host.Alerts.SaveRecipientAsync(ownerId, null,
            new RedFolderRecipientInput(name, $"{name.ToLowerInvariant()}@example.com", "Imię kota?", "Ulubione miejsce?", "Drzewo w ogrodzie?", "Mruczek", "Morze", "Lipa"));
        var zofia = await AddAsync(jan.Id, "Zofia");
        var adam = await AddAsync(jan.Id, "Adam");
        await AddAsync(jan.Id, "Celina");
        var piotr = await AddAsync(ewa.Id, "Piotr");

        // Odpowiedzi Zofii, Adama i Piotra zaszyfrowane kluczem, którego już nie ma - odpowiedzi Celiny są czytelne.
        foreach (var lost in new[] { zofia, adam, piotr })
        {
            await repository.UpdateRecipientAsync(lost, r => r.AnswersProtected = "inny-klucz:xyz");
        }

        var health = await host.Get<ServerSecretsService>().CheckAsync();

        // Użytkownicy po loginie (ewa przed jan), osoby w kolejności z teczki (Zofia dodana przed Adamem) - każda z właścicielem swojej teczki.
        Assert.Equal(4, health.Answers);
        Assert.Equal(["Piotr (teczka: Ewa)", "Zofia (teczka: Jan)", "Adam (teczka: Jan)"], health.UnreadableAnswers);
    }

    [Fact]
    public async Task Replacing_the_plain_keys_reprotects_emergency_keys_too_and_the_check_reports_unreadable_ones()
    {
        using var host = new TestHost();
        var admin = await host.Users.RegisterAsync("admin", "Administrator", TestHost.Password);
        var jan = await host.Users.RegisterAsync("jan", "Jan", TestHost.Password);
        var ewa = await host.Users.RegisterAsync("ewa", "Ewa", TestHost.Password);
        await host.OpenKeysAsync(jan);
        await host.OpenKeysAsync(ewa);
        var keys = host.Get<UserKeyService>();
        await keys.SetEmergencyAccessAsync(jan.Id, true, TestHost.Password);
        await keys.SetEmergencyAccessAsync(ewa.Id, true, TestHost.Password);
        var secrets = host.Get<ServerSecretsService>();

        // Pierwszy start z sejfem (KeyVaultStartup): nowy, zaszyfrowany klucz Data Protection, ponowne zaszyfrowanie sekretów nim, a potem
        // skasowanie plików jawnych kluczy.
        var protector = (FakeSecretProtector)host.Get<ISecretProtector>();
        protector.AddNewKey();
        Assert.Equal(4, await secrets.ReprotectAllAsync()); // sekret do kluczy użytkowników, klucz serwera i dwa klucze awaryjne
        protector.ForgetOlderKeys();

        var health = await secrets.CheckAsync();
        Assert.True(health.AllReadable);
        Assert.Equal((2, 0), (health.EmergencyKeys, health.UnreadableEmergencyKeys));
        // Klucz awaryjny dalej działa - reset hasła przez administratora nie odbiera Janowi dostępu do danych.
        Assert.True(await host.Users.AdminResetPasswordAsync(admin.Id, TestHost.Password, jan.Id, "Od-admina-123"));
        Assert.Equal(KeyOpenStatus.Opened, (await host.OpenKeysAsync(jan, "Od-admina-123")).Status);

        // Klucz awaryjny zaszyfrowany kluczem, którego już nie ma (status Ewy pokazywałby dalej „włączony”) - kontrola sekretów go wskazuje.
        var repository = host.Get<IUserKeyRepository>();
        var ewaKeys = (await repository.GetKeySetAsync(ewa.Id))!;
        ewaKeys.EmergencyWrap = "inny-klucz:xyz";
        await repository.SaveKeySetAsync(ewaKeys);
        health = await secrets.CheckAsync();
        Assert.False(health.AllReadable);
        Assert.Equal((2, 1), (health.EmergencyKeys, health.UnreadableEmergencyKeys));
    }

    [Fact]
    public async Task Recovery_password_and_opening_the_vault_are_for_the_administrator_with_a_long_confirmed_password()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var jan = await host.RegisterAsync("jan");
        var secrets = host.Get<ServerSecretsService>();

        // Sejf wyłączony (bez pliku klucza z hosta) - nie ma czego zabezpieczać hasłem.
        await Assert.ThrowsAsync<DomainException>(() => secrets.SetRecoveryPasswordAsync(admin.Id, TestHost.Password, "haslo-odzyskiwania", "haslo-odzyskiwania"));

        host.KeyVault.Status = new ServerKeyVaultStatus(true, "/etc/finteczka/hostkey/host.key", 1, 0, null);
        await Assert.ThrowsAsync<AccessDeniedException>(() => secrets.SetRecoveryPasswordAsync(jan.Id, TestHost.Password, "haslo-odzyskiwania", "haslo-odzyskiwania"));
        await Assert.ThrowsAsync<DomainException>(() => secrets.SetRecoveryPasswordAsync(admin.Id, TestHost.Password, "krotkie", "krotkie"));
        await Assert.ThrowsAsync<DomainException>(() => secrets.SetRecoveryPasswordAsync(admin.Id, TestHost.Password, "haslo-odzyskiwania", "haslo-odzyskiwanie"));
        // Bez hasła konta albo ze złym hasłem konta (przejęta sesja) - odmowa, hasło sejfu bez zmian.
        await Assert.ThrowsAsync<DomainException>(() => secrets.SetRecoveryPasswordAsync(admin.Id, null, "haslo-odzyskiwania", "haslo-odzyskiwania"));
        var wrong = await Assert.ThrowsAsync<DomainException>(() => secrets.SetRecoveryPasswordAsync(admin.Id, "zle-haslo", "haslo-odzyskiwania", "haslo-odzyskiwania"));
        Assert.Equal(AdminConfirmation.WrongPasswordMessage, wrong.Message);
        Assert.False(secrets.GetStatus().RecoveryPasswordSet);
        await secrets.SetRecoveryPasswordAsync(admin.Id, TestHost.Password, "haslo-odzyskiwania", "haslo-odzyskiwania");
        Assert.True(secrets.GetStatus().RecoveryPasswordSet);
        Assert.True(await secrets.CheckRecoveryPasswordAsync(admin.Id, "haslo-odzyskiwania"));
        Assert.False(await secrets.CheckRecoveryPasswordAsync(admin.Id, "inne-haslo"));
        await Assert.ThrowsAsync<AccessDeniedException>(() => secrets.CheckRecoveryPasswordAsync(jan.Id, "haslo-odzyskiwania"));

        // Po zmianie pliku z hosta: złe hasło nic nie otwiera, dobre otwiera klucze i odświeża pęk kluczy Data Protection.
        host.KeyVault.Status = host.KeyVault.Status with { Generations = 2, LockedGenerations = 1 };
        Assert.Equal(0, await secrets.UnlockAsync(admin.Id, "inne-haslo"));
        Assert.Equal(0, host.KeyRing.Refreshes);
        Assert.Equal(1, await secrets.UnlockAsync(admin.Id, "haslo-odzyskiwania"));
        Assert.Equal((1, 0), (host.KeyRing.Refreshes, secrets.GetStatus().LockedGenerations));
        await Assert.ThrowsAsync<AccessDeniedException>(() => secrets.UnlockAsync(jan.Id, "haslo-odzyskiwania"));
    }

    [Fact]
    public async Task Wrong_account_passwords_when_setting_the_vault_password_lock_the_account_like_wrong_logins()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var secrets = host.Get<ServerSecretsService>();
        host.KeyVault.Status = new ServerKeyVaultStatus(true, "/etc/finteczka/hostkey/host.key", 1, 0, null);

        for (var i = 0; i < PasswordAttempts.FailuresBeforeLockout; i++)
        {
            await Assert.ThrowsAsync<DomainException>(() => secrets.SetRecoveryPasswordAsync(admin.Id, $"zle-haslo-{i}", "haslo-odzyskiwania", "haslo-odzyskiwania"));
        }

        // Blokada wspólna z logowaniem: poprawne hasło konta też chwilowo nie przechodzi - ani tu, ani przy logowaniu.
        var locked = await Assert.ThrowsAsync<DomainException>(() => secrets.SetRecoveryPasswordAsync(admin.Id, TestHost.Password, "haslo-odzyskiwania", "haslo-odzyskiwania"));
        Assert.Contains("spróbuj ponownie", locked.Message, StringComparison.Ordinal);
        Assert.Null(await host.Users.ValidateCredentialsAsync("admin", TestHost.Password));
        Assert.False(secrets.GetStatus().RecoveryPasswordSet);
    }

    [Fact]
    public async Task Wrong_recovery_passwords_lock_the_vault_password_of_the_administrator_also_on_the_second_factor_step()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var secrets = host.Get<ServerSecretsService>();
        var twoFactor = host.Get<TwoFactorService>();
        host.KeyVault.Status = new ServerKeyVaultStatus(true, "/etc/finteczka/hostkey/host.key", 1, 0, null);
        await secrets.SetRecoveryPasswordAsync(admin.Id, TestHost.Password, "haslo-odzyskiwania", "haslo-odzyskiwania");

        // Nowy plik klucza z hosta: sejf zamknięty, klucz serwera (a z nim kody z aplikacji) nieczytelny.
        host.KeyVault.Status = host.KeyVault.Status with { Generations = 2, LockedGenerations = 1 };
        host.Get<UserKeyStore>().SetServerKey(null);

        // Sprawdzenie i otwarcie w Ustawieniach liczą się razem; puste hasło się nie liczy.
        Assert.False(await secrets.CheckRecoveryPasswordAsync(admin.Id, string.Empty));
        for (var i = 1; i <= 2; i++)
        {
            Assert.False(await secrets.CheckRecoveryPasswordAsync(admin.Id, $"zgadywane-{i}"));
        }

        for (var i = 3; i <= 5; i++)
        {
            Assert.Equal(0, await secrets.UnlockAsync(admin.Id, $"zgadywane-{i}"));
        }

        // Po 5 błędach hasło sejfu przez minutę nie jest sprawdzane - także poprawne i także na kroku drugiego składnika przy logowaniu.
        var locked = await Assert.ThrowsAsync<DomainException>(() => secrets.CheckRecoveryPasswordAsync(admin.Id, "haslo-odzyskiwania"));
        Assert.Equal("Za dużo błędnych haseł odzyskiwania sejfu - spróbuj ponownie za 1 min.", locked.Message);
        await Assert.ThrowsAsync<DomainException>(() => secrets.UnlockAsync(admin.Id, "haslo-odzyskiwania"));
        await Assert.ThrowsAsync<DomainException>(() => twoFactor.UnlockVaultAsync(admin.Id, "haslo-odzyskiwania"));
        Assert.Equal(1, secrets.GetStatus().LockedGenerations);

        // Błąd zaraz po końcu blokady - kolejna jest dwa razy dłuższa; poprawne hasło po niej otwiera sejf i zeruje licznik.
        host.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(SecondFactorResult.Wrong, await twoFactor.UnlockVaultAsync(admin.Id, "zgadywane-6"));
        Assert.Contains("za 2 min", (await Assert.ThrowsAsync<DomainException>(() => secrets.UnlockAsync(admin.Id, "haslo-odzyskiwania"))).Message);
        host.Time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(1, await secrets.UnlockAsync(admin.Id, "haslo-odzyskiwania"));
        Assert.False(await secrets.CheckRecoveryPasswordAsync(admin.Id, "zgadywane-7"));
        Assert.True(await secrets.CheckRecoveryPasswordAsync(admin.Id, "haslo-odzyskiwania"));

        // Hasło konta administratora - osobny licznik: zgadywanie hasła sejfu nie blokuje logowania.
        Assert.NotNull(await host.Users.ValidateCredentialsAsync("admin", TestHost.Password));
    }
}
