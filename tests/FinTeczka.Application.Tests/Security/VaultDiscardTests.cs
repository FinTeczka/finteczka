using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Security;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Common;

namespace FinTeczka.Application.Tests.Security;

/// <summary>
/// Porzucenie zamkniętych kluczy sejfu (zmieniony plik z hosta, bez hasła odzyskiwania i kopii): nieczytelne sekrety znikają, sekret do kluczy
/// użytkowników i klucz serwera powstają od nowa, a użytkownicy otwierają dane kodem odzyskiwania. Dane z utraconym kluczem serwera wracają
/// do stanu jawnego (nazwa = login, bez adresu e-mail), a osoby z czerwonych teczek trzeba dodać ponownie.
/// </summary>
public sealed class VaultDiscardTests
{
    private static readonly RedFolderRecipientInput Anna =
        new("Anna", "anna@example.com", "Jak miał na imię pies?", "W jakim mieście był ślub?", "Ulubiony kolor babci?", "Burek", "Kraków", "zielony");

    [Fact]
    public async Task Discarding_locked_vault_keys_clears_unreadable_secrets_and_users_open_their_data_with_recovery_codes()
    {
        using var host = new TestHost();
        var admin = await host.Users.RegisterAsync("admin", "Administrator", TestHost.Password);
        var jan = await host.Users.RegisterAsync("jan", "Jan Kowalski", TestHost.Password);
        await host.OpenKeysAsync(admin);
        await host.OpenKeysAsync(jan);
        var keys = host.Get<UserKeyService>();
        var code = keys.TakePendingRecoveryCode(jan.Id)!;
        await host.Users.UpdateProfileAsync(jan.Id, "Jan Kowalski", "jan@example.com", "auto");
        await host.CreateAccountAsync(jan.Id, "Konto emerytalne");
        await host.Get<MailService>().SaveSettingsAsync(admin.Id,
            new MailSettingsInput("smtp.example.com", 587, true, "jan", "haslo-aplikacji", "finteczka@example.com", "FinTeczka", "https://finteczka.example.com/"));
        await host.Alerts.SaveRecipientAsync(jan.Id, null, Anna);
        await keys.SetEmergencyAccessAsync(jan.Id, true, TestHost.Password);
        var totp = TwoFactorService.BeginTotp(jan);
        await host.Get<TwoFactorService>().ConfirmTotpAsync(jan.Id, totp.Secret, Totp.Code(Base32.Decode(totp.Secret)!, Totp.Step(host.Time.GetUtcNow())),
            TestHost.Password);

        // Nowy Proxmox z nowym plikiem klucza (restart): wcześniejsze klucze Data Protection są zamknięte, a hasła odzyskiwania sejfu nie ma.
        ((FakeSecretProtector)host.Get<ISecretProtector>()).ChangeKeys();
        host.KeyVault.Status = new ServerKeyVaultStatus(true, "/etc/finteczka/hostkey/host.key", 2, 1, null);
        host.KeyRing.UnreadableKeyFiles = 3;
        host.Get<UserKeyStore>().LockAll();
        await host.Get<UserKeyMaintenance>().LoadAsync();
        Assert.Equal(KeyOpenStatus.Unavailable, (await host.OpenKeysAsync(jan)).Status); // dane czekają na otwarcie sejfu - bez końca

        var secrets = host.Get<ServerSecretsService>();
        await Assert.ThrowsAsync<AccessDeniedException>(() => secrets.DiscardLockedKeysAsync(jan.Id, TestHost.Password, ServerSecretsService.DiscardConfirmation));
        await Assert.ThrowsAsync<DomainException>(() => secrets.DiscardLockedKeysAsync(admin.Id, TestHost.Password, "porzucam"));

        var result = await secrets.DiscardLockedKeysAsync(admin.Id, TestHost.Password, ServerSecretsService.DiscardConfirmation);

        Assert.Equal((1, 3, 1, 2), (result.Generations, result.KeyFiles, result.EmergencyKeys, result.LoggedOut));
        Assert.Equal(["Hasło poczty wychodzącej (SMTP)", "Sekret do kluczy użytkowników", "Klucz serwera do adresów e-mail i nazw"], result.ClearedSecrets);
        Assert.Equal((2, 1), (result.ServerArea.Users, result.ServerArea.Recipients));
        Assert.Equal(0, host.KeyVault.GetStatus().LockedGenerations);
        Assert.True((await secrets.CheckAsync()).AllReadable);
        Assert.Empty((await host.Alerts.GetAsync(jan.Id)).Recipients);
        var reset = (await host.Users.GetAsync(jan.Id))!;
        Assert.Equal(("jan", null), (reset.DisplayName, reset.Email));
        Assert.NotEqual(jan.SecurityStamp, reset.SecurityStamp); // wylogowany - przy logowaniu dostanie prośbę o kod

        // Jan otwiera dane kodem odzyskiwania - konto jest całe, klucz awaryjny przepadł, a adres e-mail wpisuje ponownie (nowy klucz serwera).
        Assert.Equal(KeyOpenStatus.NeedsRecoveryCode, (await host.OpenKeysAsync(jan)).Status);
        Assert.Equal(KeyOpenStatus.Recovered, (await host.Users.RecoverDataAsync(jan.Id, code, TestHost.Password, "Nowe-haslo-po-sejfie"))?.Keys.Status);
        Assert.Equal("Konto emerytalne", Assert.Single(await host.Access.GetVisibleAccountsAsync(jan.Id, jan.Id)).Name);
        Assert.False((await keys.GetStatusAsync(jan.Id)).EmergencyAccess);
        Assert.False((await host.Get<TwoFactorService>().GetStatusAsync(jan.Id)).TotpEnabled); // sekret TOTP przepadł z kluczem serwera - logowanie hasłem działa
        await host.Users.UpdateProfileAsync(jan.Id, "Jan Kowalski", "jan@example.com", "auto");
        Assert.Equal(("Jan Kowalski", "jan@example.com"), ((await host.Users.GetAsync(jan.Id))!.DisplayName, (await host.Users.GetAsync(jan.Id))!.Email));
    }

    [Fact]
    public async Task Discarding_is_refused_when_nothing_is_locked_and_keeps_secrets_written_after_the_change()
    {
        using var host = new TestHost();
        var admin = await host.Users.RegisterAsync("admin", "Administrator", TestHost.Password);
        var secrets = host.Get<ServerSecretsService>();
        await Assert.ThrowsAsync<DomainException>(() => secrets.DiscardLockedKeysAsync(admin.Id, TestHost.Password, ServerSecretsService.DiscardConfirmation)); // sejf wyłączony
        host.KeyVault.Status = new ServerKeyVaultStatus(true, "/etc/finteczka/hostkey/host.key", 1, 0, DateTime.UtcNow);
        await Assert.ThrowsAsync<DomainException>(() => secrets.DiscardLockedKeysAsync(admin.Id, TestHost.Password, ServerSecretsService.DiscardConfirmation)); // nic zamkniętego

        // Hasło SMTP wpisane po zmianie pliku z hosta jest czytelne - zostaje; znika tylko to, czego nie da się odczytać.
        ((FakeSecretProtector)host.Get<ISecretProtector>()).ChangeKeys();
        await host.Get<MailService>().SaveSettingsAsync(admin.Id,
            new MailSettingsInput("smtp.example.com", 587, true, "jan", "nowe-haslo", "finteczka@example.com", "FinTeczka", "https://finteczka.example.com/"));
        host.KeyVault.Status = new ServerKeyVaultStatus(true, "/etc/finteczka/hostkey/host.key", 2, 1, null);
        var result = await secrets.DiscardLockedKeysAsync(admin.Id, TestHost.Password, ServerSecretsService.DiscardConfirmation);
        Assert.DoesNotContain("Hasło poczty wychodzącej (SMTP)", result.ClearedSecrets);
        Assert.True((await host.Get<MailService>().GetSettingsAsync()).IsConfigured);
    }
}
