using System.Security.Cryptography;
using System.Text;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Security;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Users;
using FinTeczka.Infrastructure.Persistence.EfCore;
using Microsoft.EntityFrameworkCore;

namespace FinTeczka.Application.Tests.Security;

/// <summary>
/// Logowanie dwuskładnikowe (Opis.txt pkt 34): kody z aplikacji uwierzytelniającej (RFC 6238), jednorazowe kody zapasowe, blokada po serii
/// błędnych kodów, reset przez administratora i passkey z PRF, który otwiera zaszyfrowane dane bez hasła.
/// </summary>
public sealed class TwoFactorTests
{
    [Fact]
    public void Codes_match_the_rfc_6238_test_vectors_and_base32_round_trips()
    {
        var key = Encoding.ASCII.GetBytes("12345678901234567890");
        Assert.Equal("287082", Totp.Code(key, 59 / Totp.StepSeconds));
        Assert.Equal("081804", Totp.Code(key, 1_111_111_109 / Totp.StepSeconds));
        Assert.Equal("050471", Totp.Code(key, 1_111_111_111 / Totp.StepSeconds));
        Assert.Equal("005924", Totp.Code(key, 1_234_567_890 / Totp.StepSeconds));
        Assert.Equal("279037", Totp.Code(key, 2_000_000_000 / Totp.StepSeconds));

        var secret = Totp.NewSecret();
        Assert.Equal(32, secret.Length); // 20 bajtów w Base32
        Assert.Equal(Base32.Decode(secret), Base32.Decode(Totp.Format(secret).ToLowerInvariant()));
        Assert.Equal("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", Base32.Encode(key));
        Assert.Null(Base32.Decode("ABC1"));

        // Okno ±1 krok (zegar telefonu), ale nie starszy ani ten sam krok drugi raz.
        var now = DateTimeOffset.FromUnixTimeSeconds(1_234_567_890);
        var step = Totp.Step(now);
        var keyOf = Base32.Decode(secret)!;
        Assert.Equal(step - 1, Totp.Match(secret, Totp.Code(keyOf, step - 1), now, 0));
        Assert.Equal(step + 1, Totp.Match(secret, Totp.Code(keyOf, step + 1)[..3] + " " + Totp.Code(keyOf, step + 1)[3..], now, 0));
        Assert.Null(Totp.Match(secret, Totp.Code(keyOf, step - 2), now, 0));
        Assert.Null(Totp.Match(secret, Totp.Code(keyOf, step), now, step));
        Assert.Null(Totp.Match(secret, "12345", now, 0));
    }

    [Fact]
    public async Task Authenticator_and_backup_codes_guard_the_password_each_code_works_once_and_a_series_of_wrong_codes_locks()
    {
        using var host = new TestHost();
        var jan = await host.Users.RegisterAsync("jan", "Jan", TestHost.Password);
        var twoFactor = host.Get<TwoFactorService>();
        Assert.False(await twoFactor.IsRequiredAsync(jan));
        var setup = TwoFactorService.BeginTotp(jan);
        Assert.StartsWith("otpauth://totp/FinTeczka:jan?secret=" + setup.Secret, setup.Uri);
        string Code(int shift = 0) => Totp.Code(Base32.Decode(setup.Secret)!, Totp.Step(host.Time.GetUtcNow()) + shift);
        string Wrong() => Enumerable.Range(0, 1000).Select(i => i.ToString("D6", System.Globalization.CultureInfo.InvariantCulture))
            .First(c => c != Code(-1) && c != Code() && c != Code(1));

        // Włączenie kodów wymaga bieżącego hasła: przejęta sesja nie włączy kodów z sekretem atakującego (zablokowałaby właścicielowi logowanie).
        await Assert.ThrowsAsync<DomainException>(() => twoFactor.ConfirmTotpAsync(jan.Id, setup.Secret, Code(), null));
        await Assert.ThrowsAsync<DomainException>(() => twoFactor.ConfirmTotpAsync(jan.Id, setup.Secret, Code(), "zle-haslo-123"));
        Assert.False(await twoFactor.IsRequiredAsync((await host.Users.GetAsync(jan.Id))!));
        await Assert.ThrowsAsync<DomainException>(() => twoFactor.ConfirmTotpAsync(jan.Id, setup.Secret, Wrong(), TestHost.Password));
        var backup = await twoFactor.ConfirmTotpAsync(jan.Id, setup.Secret, Code(), TestHost.Password);
        Assert.Equal(TwoFactorService.BackupCodeCount, backup!.Count);
        Assert.True(await twoFactor.IsRequiredAsync((await host.Users.GetAsync(jan.Id))!));

        await using (var db = await host.Get<IDbContextFactory<FinTeczkaDbContext>>().CreateDbContextAsync())
        {
            db.RawSealing = true;
            var stored = await db.Users.AsNoTracking().SingleAsync(u => u.Id == jan.Id);
            Assert.Equal((null, null, true), (stored.TotpSecret, stored.BackupCodes, SealedValue.IsSealed(stored.Sealed))); // sekret tylko w pakiecie serwera
        }

        Assert.Equal(SecondFactorResult.Wrong, await twoFactor.VerifyAsync(jan.Id, Code())); // kod z włączenia drugi raz nie przejdzie
        host.Time.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
        Assert.Equal(SecondFactorResult.Accepted, await twoFactor.VerifyAsync(jan.Id, Code()));
        Assert.Equal(SecondFactorResult.Accepted, await twoFactor.VerifyAsync(jan.Id, backup[0].ToLowerInvariant().Replace('-', ' ')));
        Assert.Equal(SecondFactorResult.Wrong, await twoFactor.VerifyAsync(jan.Id, backup[0])); // kod zapasowy działa raz
        Assert.Equal(TwoFactorService.BackupCodeCount - 1, (await twoFactor.GetStatusAsync(jan.Id)).BackupCodesLeft);

        // Seria błędnych kodów (z ponownym kodem zapasowym pięć z rzędu): chwilowa blokada także dla poprawnego kodu.
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(SecondFactorResult.Wrong, await twoFactor.VerifyAsync(jan.Id, Wrong()));
        }

        host.Time.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
        Assert.Equal(SecondFactorResult.Locked, await twoFactor.VerifyAsync(jan.Id, Code()));
        host.Time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(SecondFactorResult.Accepted, await twoFactor.VerifyAsync(jan.Id, Code()));

        // Nowe kody zapasowe i wyłączenie - tylko z hasłem; bez passkeys znika całe logowanie dwuskładnikowe.
        await Assert.ThrowsAsync<DomainException>(() => twoFactor.RegenerateBackupCodesAsync(jan.Id, "zle-haslo-123"));
        var fresh = await twoFactor.RegenerateBackupCodesAsync(jan.Id, TestHost.Password);
        Assert.Equal(SecondFactorResult.Wrong, await twoFactor.VerifyAsync(jan.Id, backup[1]));
        Assert.Equal(SecondFactorResult.Accepted, await twoFactor.VerifyAsync(jan.Id, fresh[1]));
        await Assert.ThrowsAsync<DomainException>(() => twoFactor.DisableTotpAsync(jan.Id, "zle-haslo-123"));
        await twoFactor.DisableTotpAsync(jan.Id, TestHost.Password);
        var status = await twoFactor.GetStatusAsync(jan.Id);
        Assert.Equal((false, false, 0), (status.Enabled, status.TotpEnabled, status.BackupCodesLeft));
    }

    [Fact]
    public async Task Backup_code_pasted_with_spaces_a_tab_and_line_breaks_works_like_a_typed_one()
    {
        using var host = new TestHost();
        var jan = await host.Users.RegisterAsync("jan", "Jan", TestHost.Password);
        var twoFactor = host.Get<TwoFactorService>();
        var setup = TwoFactorService.BeginTotp(jan);
        var backup = (await twoFactor.ConfirmTotpAsync(jan.Id, setup.Secret, Totp.Code(Base32.Decode(setup.Secret)!, Totp.Step(host.Time.GetUtcNow())),
            TestHost.Password))!;
        Assert.All(backup, code => Assert.Matches("^[0-9A-HJKMNP-TV-Z]{5}-[0-9A-HJKMNP-TV-Z]{5}$", code)); // alfabet Crockforda jak w kodzie odzyskiwania

        // Wklejony z notatki albo wiadomości: spacje, tabulator, końce wierszy w środku i na końcu, małe litery - jak kod odzyskiwania.
        var pasted = $" \t{backup[0][..5].ToLowerInvariant()}\r\n{backup[0][6..]}\n";
        Assert.Equal(SecondFactorResult.Accepted, await twoFactor.VerifyAsync(jan.Id, pasted));
        Assert.Equal(SecondFactorResult.Wrong, await twoFactor.VerifyAsync(jan.Id, backup[0])); // ten sam kod drugi raz nie przejdzie
        Assert.Equal(TwoFactorService.BackupCodeCount - 1, (await twoFactor.GetStatusAsync(jan.Id)).BackupCodesLeft);
    }

    [Fact]
    public async Task Parallel_second_factor_requests_accept_each_code_once_keep_every_backup_code_use_and_stay_within_the_attempt_limit()
    {
        using var host = new TestHost();
        var jan = await host.Users.RegisterAsync("jan", "Jan", TestHost.Password);
        var twoFactor = host.Get<TwoFactorService>();
        var setup = TwoFactorService.BeginTotp(jan);
        string Code(int shift = 0) => Totp.Code(Base32.Decode(setup.Secret)!, Totp.Step(host.Time.GetUtcNow()) + shift);
        var backup = (await twoFactor.ConfirmTotpAsync(jan.Id, setup.Secret, Code(), TestHost.Password))!;
        host.Time.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
        Task<SecondFactorResult[]> AllAtOnce(int count, Func<int, string> code) =>
            Task.WhenAll(Enumerable.Range(0, count).Select(i => Task.Run(() => twoFactor.VerifyAsync(jan.Id, code(i)))));

        // Ten sam kod z aplikacji i ten sam kod zapasowy w kilku żądaniach naraz (np. z przejętym ciasteczkiem drugiego kroku) - przechodzi raz.
        var totp = Code();
        Assert.Single(await AllAtOnce(10, _ => totp), r => r == SecondFactorResult.Accepted);
        host.Time.Advance(TimeSpan.FromMinutes(31)); // koniec blokady po błędnych powtórzeniach
        Assert.Single(await AllAtOnce(10, _ => backup[0]), r => r == SecondFactorResult.Accepted);
        host.Time.Advance(TimeSpan.FromMinutes(31));

        // Różne kody zapasowe naraz: każde zużycie zostaje zapisane - wcześniej równoległe zapisy gubiły się i zużyte kody znów działały.
        Assert.All(await AllAtOnce(5, i => backup[1 + i]), r => Assert.Equal(SecondFactorResult.Accepted, r));
        Assert.Equal(TwoFactorService.BackupCodeCount - 6, (await twoFactor.GetStatusAsync(jan.Id)).BackupCodesLeft);

        // Seria błędnych kodów naraz nie omija limitu prób: po piątym błędzie reszta dostaje blokadę bez sprawdzania kodu.
        var wrong = Enumerable.Range(0, 1000).Select(i => i.ToString("D6", System.Globalization.CultureInfo.InvariantCulture))
            .First(c => c != Code(-1) && c != Code() && c != Code(1));
        var results = await AllAtOnce(20, _ => wrong);
        Assert.Equal(5, results.Count(r => r == SecondFactorResult.Wrong));
        Assert.Equal(15, results.Count(r => r == SecondFactorResult.Locked));
    }

    [Fact]
    public async Task Wrong_codes_and_wrong_passwords_lock_separately_with_the_same_rules()
    {
        using var host = new TestHost();
        var jan = await host.Users.RegisterAsync("jan", "Jan", TestHost.Password);
        var twoFactor = host.Get<TwoFactorService>();
        var setup = TwoFactorService.BeginTotp(jan);
        string Code(int shift = 0) => Totp.Code(Base32.Decode(setup.Secret)!, Totp.Step(host.Time.GetUtcNow()) + shift);
        string Wrong() => Enumerable.Range(0, 1000).Select(i => i.ToString("D6", System.Globalization.CultureInfo.InvariantCulture))
            .First(c => c != Code(-1) && c != Code() && c != Code(1));
        await twoFactor.ConfirmTotpAsync(jan.Id, setup.Secret, Code(), TestHost.Password);
        host.Time.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));

        // Seria błędnych kodów blokuje drugi składnik (licznik tej samej budowy co hasła), ale nie hasło...
        for (var i = 0; i < PasswordAttempts.FailuresBeforeLockout; i++)
        {
            Assert.Equal(SecondFactorResult.Wrong, await twoFactor.VerifyAsync(jan.Id, Wrong()));
        }

        Assert.Equal(SecondFactorResult.Locked, await twoFactor.VerifyAsync(jan.Id, Code()));
        Assert.NotNull(await host.Users.ValidateCredentialsAsync("jan", TestHost.Password));

        // ...a seria błędnych haseł blokuje hasło, ale nie kody drugiego składnika.
        host.Time.Advance(TimeSpan.FromMinutes(2));
        for (var i = 0; i < PasswordAttempts.FailuresBeforeLockout; i++)
        {
            Assert.Null(await host.Users.ValidateCredentialsAsync("jan", "zle-haslo-123"));
        }

        Assert.Null(await host.Users.ValidateCredentialsAsync("jan", TestHost.Password));
        Assert.Equal(SecondFactorResult.Accepted, await twoFactor.VerifyAsync(jan.Id, Code()));
    }

    [Fact]
    public async Task Administrator_opens_a_locked_vault_with_its_recovery_password_on_the_second_factor_step_and_still_has_to_enter_the_code()
    {
        using var host = new TestHost();
        var admin = await host.Users.RegisterAsync("admin", "Admin", TestHost.Password);
        var jan = await host.Users.RegisterAsync("jan", "Jan", TestHost.Password);
        var twoFactor = host.Get<TwoFactorService>();
        var secrets = host.Get<ServerSecretsService>();
        host.KeyVault.Status = new ServerKeyVaultStatus(true, "/etc/finteczka/hostkey/host.key", 1, 0, null);
        await secrets.SetRecoveryPasswordAsync(admin.Id, TestHost.Password, "haslo-odzyskiwania-sejfu", "haslo-odzyskiwania-sejfu");
        var adminTotp = TwoFactorService.BeginTotp(admin);
        var janTotp = TwoFactorService.BeginTotp(jan);
        string Code(TotpSetup setup) => Totp.Code(Base32.Decode(setup.Secret)!, Totp.Step(host.Time.GetUtcNow()));
        await twoFactor.ConfirmTotpAsync(admin.Id, adminTotp.Secret, Code(adminTotp), TestHost.Password);
        await twoFactor.ConfirmTotpAsync(jan.Id, janTotp.Secret, Code(janTotp), TestHost.Password);
        host.Time.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));
        Assert.False(twoFactor.CodesUnreadable);
        Assert.False(twoFactor.CanUnlockVault(admin));

        // Nowy plik klucza z hosta (restart): klucze sprzed zmiany czekają w sejfie na hasło odzyskiwania, sekret TOTP jest nieczytelny,
        // a wymóg drugiego składnika (jawna data włączenia) zostaje - bez otwarcia sejfu nikt z kodami się nie zaloguje.
        var protector = (FakeSecretProtector)host.Get<ISecretProtector>();
        var previousKeys = protector.ChangeKeys();
        host.KeyVault.Status = host.KeyVault.Status with { Generations = 2, LockedGenerations = 1 };
        host.KeyVault.Unlocked = () => protector.RestoreKeys(previousKeys);
        host.Get<UserKeyStore>().LockAll();
        await host.Get<UserKeyMaintenance>().LoadAsync();
        var lockedAdmin = (await host.Users.GetAsync(admin.Id))!;
        Assert.True(twoFactor.CodesUnreadable);
        Assert.True(await twoFactor.IsRequiredAsync(lockedAdmin));
        Assert.Equal(SecondFactorResult.Wrong, await twoFactor.VerifyAsync(admin.Id, Code(adminTotp))); // poprawny kod nie przejdzie
        Assert.True(twoFactor.CanUnlockVault(lockedAdmin));
        Assert.False(twoFactor.CanUnlockVault((await host.Users.GetAsync(jan.Id))!)); // tylko administrator
        await Assert.ThrowsAsync<Common.AccessDeniedException>(() => twoFactor.UnlockVaultAsync(jan.Id, "haslo-odzyskiwania-sejfu"));

        // Błędne hasło sejfu liczy się do blokady drugiego kroku - z kodem wyżej to piąty błąd, więc chwilowa blokada także dla dobrego hasła.
        for (var i = 1; i <= 4; i++)
        {
            Assert.Equal(SecondFactorResult.Wrong, await twoFactor.UnlockVaultAsync(admin.Id, $"zgadywane-haslo-{i}"));
        }

        Assert.Equal(SecondFactorResult.Locked, await twoFactor.UnlockVaultAsync(admin.Id, "haslo-odzyskiwania-sejfu"));
        Assert.Equal(1, secrets.GetStatus().LockedGenerations);
        host.Time.Advance(TimeSpan.FromMinutes(2));

        Assert.Equal(SecondFactorResult.Accepted, await twoFactor.UnlockVaultAsync(admin.Id, "haslo-odzyskiwania-sejfu"));

        // Sejf otwarty tą samą drogą co w Ustawieniach, ale drugiego składnika to nie zastępuje - kody z aplikacji znów działają (u wszystkich).
        Assert.Equal((0, 1), (secrets.GetStatus().LockedGenerations, host.KeyRing.Refreshes));
        Assert.False(twoFactor.CodesUnreadable);
        Assert.False(twoFactor.CanUnlockVault((await host.Users.GetAsync(admin.Id))!));
        Assert.Equal(SecondFactorResult.Accepted, await twoFactor.VerifyAsync(admin.Id, Code(adminTotp)));
        Assert.Equal(SecondFactorResult.Accepted, await twoFactor.VerifyAsync(jan.Id, Code(janTotp)));
        Assert.Equal(SecondFactorResult.Accepted, await twoFactor.UnlockVaultAsync(admin.Id, "cokolwiek")); // już otwarty (np. podwójne kliknięcie)
    }

    [Fact]
    public async Task Administrator_turns_off_two_factor_sign_in_for_a_user_who_lost_the_phone()
    {
        using var host = new TestHost();
        var admin = await host.Users.RegisterAsync("admin", "Admin", TestHost.Password);
        var jan = await host.Users.RegisterAsync("jan", "Jan", TestHost.Password);
        var twoFactor = host.Get<TwoFactorService>();
        var setup = TwoFactorService.BeginTotp(jan);
        await twoFactor.ConfirmTotpAsync(jan.Id, setup.Secret, Totp.Code(Base32.Decode(setup.Secret)!, Totp.Step(host.Time.GetUtcNow())), TestHost.Password);
        await host.Get<IPasskeyRepository>().AddAsync(new UserPasskey { UserId = jan.Id, CredentialId = "c1", PublicKey = "AA==", Name = "Telefon" });
        Assert.Contains(jan.Id, await twoFactor.GetEnabledUserIdsAsync());

        await Assert.ThrowsAsync<Common.AccessDeniedException>(() => twoFactor.AdminResetAsync(jan.Id, TestHost.Password, jan.Id));
        await twoFactor.AdminResetAsync(admin.Id, TestHost.Password, jan.Id);

        var status = await twoFactor.GetStatusAsync(jan.Id);
        Assert.Equal((false, 0, 0), (status.Enabled, status.Passkeys.Count, status.BackupCodesLeft));
        Assert.DoesNotContain(jan.Id, await twoFactor.GetEnabledUserIdsAsync());

        // Własnego 2FA administrator nie wyłączy z listy użytkowników (bez hasła - np. z przejętej sesji), tylko w swojej karcie z hasłem.
        var adminTotp = TwoFactorService.BeginTotp(admin);
        await twoFactor.ConfirmTotpAsync(admin.Id, adminTotp.Secret, Totp.Code(Base32.Decode(adminTotp.Secret)!, Totp.Step(host.Time.GetUtcNow())),
            TestHost.Password);
        var own = await Assert.ThrowsAsync<DomainException>(() => twoFactor.AdminResetAsync(admin.Id, TestHost.Password, admin.Id));
        Assert.Contains("w swojej karcie", own.Message, StringComparison.Ordinal);
        Assert.True((await twoFactor.GetStatusAsync(admin.Id)).TotpEnabled);
        await twoFactor.DisableTotpAsync(admin.Id, TestHost.Password);
        Assert.False((await twoFactor.GetStatusAsync(admin.Id)).Enabled);
    }

    [Fact]
    public async Task Two_factor_is_not_turned_off_while_the_server_key_vault_is_closed_and_codes_left_in_the_sealed_data_do_not_work_after_it_opens()
    {
        using var host = new TestHost();
        var admin = await host.Users.RegisterAsync("admin", "Admin", TestHost.Password);
        var jan = await host.Users.RegisterAsync("jan", "Jan", TestHost.Password);
        var twoFactor = host.Get<TwoFactorService>();
        var passkeys = host.Get<IPasskeyRepository>();
        var setup = TwoFactorService.BeginTotp(jan);
        string Code() => Totp.Code(Base32.Decode(setup.Secret)!, Totp.Step(host.Time.GetUtcNow()));
        var backup = (await twoFactor.ConfirmTotpAsync(jan.Id, setup.Secret, Code(), TestHost.Password))!;
        await passkeys.AddAsync(new UserPasskey { UserId = jan.Id, CredentialId = "c1", PublicKey = "AA==", Name = "Telefon" });
        host.Time.Advance(TimeSpan.FromSeconds(Totp.StepSeconds));

        // Nowy plik klucza z hosta: sejf zamknięty, klucz serwera nieczytelny - zamknięty wiersz użytkownika zmienia tylko jawne kolumny.
        var protector = (FakeSecretProtector)host.Get<ISecretProtector>();
        var previousKeys = protector.ChangeKeys();
        await host.Get<UserKeyMaintenance>().LoadAsync();
        Assert.True(twoFactor.CodesUnreadable);

        // Wyłączenie przez użytkownika i przez administratora - odmowa z podpowiedzią; nic nie znika (także passkey).
        var own = await Assert.ThrowsAsync<DomainException>(() => twoFactor.DisableTotpAsync(jan.Id, TestHost.Password));
        Assert.Contains("najpierw otwórz sejf", own.Message, StringComparison.Ordinal);
        var byAdmin = await Assert.ThrowsAsync<DomainException>(() => twoFactor.AdminResetAsync(admin.Id, TestHost.Password, jan.Id));
        Assert.Contains("najpierw otwórz sejf", byAdmin.Message, StringComparison.Ordinal);
        var status = await twoFactor.GetStatusAsync(jan.Id);
        Assert.Equal((true, 1), (status.TotpEnabled, status.Passkeys.Count));

        // Tak kończyło się wcześniej wyłączenie przy zamkniętym sejfie: zmienione tylko jawne kolumny, a sekret i kody zostały w pakiecie...
        await host.Get<IUserRepository>().PatchAsync(jan.Id, u => (u.TotpSecret, u.TotpEnabledAtUtc, u.TotpLastStep, u.BackupCodes) = (null, null, 0, null));
        await passkeys.DeleteAllAsync(jan.Id);
        protector.RestoreKeys(previousKeys);
        await host.Get<UserKeyMaintenance>().LoadAsync();
        var reopened = (await host.Users.GetAsync(jan.Id))!;
        Assert.Equal((false, true, true), (twoFactor.CodesUnreadable, reopened.TotpSecret is not null, reopened.BackupCodes is not null));

        // ...ale po otwarciu sejfu nie działają: według jawnych kolumn logowanie dwuskładnikowe jest wyłączone.
        Assert.False(await twoFactor.IsRequiredAsync(reopened));
        Assert.Equal(SecondFactorResult.Wrong, await twoFactor.VerifyAsync(jan.Id, Code()));
        Assert.Equal(SecondFactorResult.Wrong, await twoFactor.VerifyAsync(jan.Id, backup[0]));
    }

    [Fact]
    public async Task Turning_two_factor_on_again_issues_new_backup_codes_and_the_codes_left_from_before_stop_working_while_another_factor_keeps_them()
    {
        using var host = new TestHost();
        var jan = await host.Users.RegisterAsync("jan", "Jan", TestHost.Password);
        var twoFactor = host.Get<TwoFactorService>();
        var passkeys = host.Get<IPasskeyRepository>();
        var protector = (FakeSecretProtector)host.Get<ISecretProtector>();
        async Task<IReadOnlyList<string>?> AddPasskeyAsync(string credentialId)
        {
            await passkeys.AddAsync(new UserPasskey { UserId = jan.Id, CredentialId = credentialId, PublicKey = "AA==", Name = credentialId });
            return await twoFactor.BackupCodesForNewPasskeyAsync(jan.Id);
        }

        // Usunięcie ostatniego passkeya przy zamkniętym sejfie (nowy plik klucza z hosta): zamknięty wiersz użytkownika nie zmienia pakietu,
        // więc kody zapasowe zostają w nim także po wyłączeniu logowania dwuskładnikowego.
        async Task DeleteTheLastPasskeyWhileTheVaultIsClosedAsync()
        {
            var previousKeys = protector.ChangeKeys();
            await host.Get<UserKeyMaintenance>().LoadAsync();
            Assert.True(twoFactor.CodesUnreadable);
            await twoFactor.DeletePasskeyAsync(jan.Id, Assert.Single(await passkeys.GetByUserAsync(jan.Id)).Id, TestHost.Password);
            protector.RestoreKeys(previousKeys);
            await host.Get<UserKeyMaintenance>().LoadAsync();
            var reopened = (await host.Users.GetAsync(jan.Id))!;
            Assert.Equal((false, true), (await twoFactor.IsRequiredAsync(reopened), reopened.BackupCodes is not null));
        }

        var first = (await AddPasskeyAsync("c1"))!; // pierwszy passkey włącza logowanie dwuskładnikowe - kody do zanotowania
        Assert.Equal(TwoFactorService.BackupCodeCount, first.Count);
        await DeleteTheLastPasskeyWhileTheVaultIsClosedAsync();

        // Ponowne włączenie kodem z aplikacji: nowe kody do zanotowania (wcześniej wracały stare, bo wydawane były tylko, gdy żadnych nie było).
        var setup = TwoFactorService.BeginTotp(jan);
        var second = await twoFactor.ConfirmTotpAsync(jan.Id, setup.Secret, Totp.Code(Base32.Decode(setup.Secret)!, Totp.Step(host.Time.GetUtcNow())),
            TestHost.Password);
        Assert.Equal(TwoFactorService.BackupCodeCount, second!.Count);
        Assert.Empty(second.Intersect(first));
        Assert.Equal(SecondFactorResult.Wrong, await twoFactor.VerifyAsync(jan.Id, first[0]));
        Assert.Equal(SecondFactorResult.Accepted, await twoFactor.VerifyAsync(jan.Id, second[0]));

        // Kolejny składnik przy włączonym logowaniu dwuskładnikowym nie zmienia kodów - zapisane dalej działają (także po wyłączeniu kodów z aplikacji).
        Assert.Null(await AddPasskeyAsync("c2"));
        await twoFactor.DisableTotpAsync(jan.Id, TestHost.Password);
        Assert.Equal(SecondFactorResult.Accepted, await twoFactor.VerifyAsync(jan.Id, second[1]));

        // Ponowne włączenie pierwszym passkeyem po takim samym wyłączeniu - też nowe kody, a stare przestają działać.
        await DeleteTheLastPasskeyWhileTheVaultIsClosedAsync();
        var third = (await AddPasskeyAsync("c3"))!;
        Assert.Equal(TwoFactorService.BackupCodeCount, third.Count);
        Assert.Equal(SecondFactorResult.Wrong, await twoFactor.VerifyAsync(jan.Id, second[2]));
        Assert.Equal(SecondFactorResult.Accepted, await twoFactor.VerifyAsync(jan.Id, third[0]));
        Assert.Equal(TwoFactorService.BackupCodeCount - 1, (await twoFactor.GetStatusAsync(jan.Id)).BackupCodesLeft);
    }

    [Fact]
    public async Task Passkey_changes_need_the_current_password_and_a_password_change_stops_passkeys_opening_the_data_but_keeps_them_as_a_second_factor()
    {
        using var host = new TestHost();
        var jan = await host.Users.RegisterAsync("jan", "Jan", TestHost.Password);
        await host.OpenKeysAsync(jan);
        var twoFactor = host.Get<TwoFactorService>();
        var keys = host.Get<UserKeyService>();
        var passkeys = host.Get<IPasskeyRepository>();
        var prf = RandomNumberGenerator.GetBytes(32);
        await passkeys.AddAsync(new UserPasskey
        {
            UserId = jan.Id, CredentialId = "cred-1", PublicKey = "AA==", Name = "Telefon Jana", PrfCapable = true, PrfWrap = keys.WrapForPasskey(jan.Id, prf, "cred-1"),
        });
        await passkeys.AddAsync(new UserPasskey
        {
            UserId = jan.Id, CredentialId = "cred-2", PublicKey = "AA==", Name = "Klucz z sesji", PrfCapable = true,
            PrfWrap = keys.WrapForPasskey(jan.Id, RandomNumberGenerator.GetBytes(32), "cred-2"),
        });

        // Samo zalogowanie (np. przejęte ciasteczko) nie wystarcza do dodania passkeya, otwierania nim danych ani usunięcia passkeya.
        await Assert.ThrowsAsync<DomainException>(() => twoFactor.EnsurePasswordAsync(jan.Id, null));
        await Assert.ThrowsAsync<DomainException>(() => twoFactor.EnsurePasswordAsync(jan.Id, "zle-haslo-123"));
        await twoFactor.EnsurePasswordAsync(jan.Id, TestHost.Password);
        var foreign = (await twoFactor.GetStatusAsync(jan.Id)).Passkeys.Single(p => p.Name == "Klucz z sesji");
        await Assert.ThrowsAsync<DomainException>(() => twoFactor.DeletePasskeyAsync(jan.Id, foreign.Id, "zle-haslo-123"));
        Assert.Equal(2, (await twoFactor.GetStatusAsync(jan.Id)).Passkeys.Count(p => p.OpensData));

        // Zmiana hasła odcina otwieranie danych wszystkimi passkeys - także dodanym z przejętej sesji; zostają drugim składnikiem.
        await host.Users.ChangePasswordAsync(jan.Id, TestHost.Password, "Nowe-haslo-123");
        var status = await twoFactor.GetStatusAsync(jan.Id);
        Assert.Equal((true, 2), (status.Enabled, status.Passkeys.Count));
        Assert.All(status.Passkeys, p => Assert.Equal((false, true), (p.OpensData, p.PrfCapable)));
        Assert.All(await passkeys.GetByUserAsync(jan.Id), p => Assert.Null(p.PrfWrap));
        Assert.True(await twoFactor.IsRequiredAsync((await host.Users.GetAsync(jan.Id))!));

        // Usunięcie obcego passkeya i ponowne „Otwieraj nim dane” własnym - już z nowym hasłem.
        await Assert.ThrowsAsync<DomainException>(() => twoFactor.DeletePasskeyAsync(jan.Id, foreign.Id, TestHost.Password));
        await twoFactor.DeletePasskeyAsync(jan.Id, foreign.Id, "Nowe-haslo-123");
        Assert.Equal(KeyOpenStatus.Opened, (await host.OpenKeysAsync(jan, "Nowe-haslo-123")).Status);
        var phone = Assert.Single(await passkeys.GetByUserAsync(jan.Id));
        await passkeys.UpdateAsync(phone.Id, p => p.PrfWrap = keys.WrapForPasskey(jan.Id, prf, "cred-1"));
        host.Get<UserKeyStore>().Lock(jan.Id);
        Assert.Equal(KeyOpenStatus.Opened, (await keys.OpenWithPasskeyAsync(jan, prf, "cred-1", (await passkeys.GetByUserAsync(jan.Id)).Single().PrfWrap!))!.Status);
    }

    [Fact]
    public async Task Passkey_with_prf_opens_the_data_without_a_password_even_after_a_password_reset_and_starting_over_is_refused_while_it_exists()
    {
        using var host = new TestHost();
        var admin = await host.Users.RegisterAsync("admin", "Admin", TestHost.Password);
        var jan = await host.Users.RegisterAsync("jan", "Jan", TestHost.Password);
        await host.OpenKeysAsync(jan);
        await host.CreateAccountAsync(jan.Id, "Konto emerytalne");
        var keys = host.Get<UserKeyService>();
        var store = host.Get<UserKeyStore>();
        var prf = RandomNumberGenerator.GetBytes(32);
        var wrap = keys.WrapForPasskey(jan.Id, prf, "cred-1");
        Assert.NotNull(wrap);
        var passkeys = host.Get<IPasskeyRepository>();
        await passkeys.AddAsync(new UserPasskey { UserId = jan.Id, CredentialId = "cred-1", PublicKey = "AA==", Name = "Telefon Jana", PrfCapable = true, PrfWrap = wrap });
        await using (var db = await host.Get<IDbContextFactory<FinTeczkaDbContext>>().CreateDbContextAsync())
        {
            db.RawSealing = true;
            Assert.Equal(string.Empty, (await db.UserPasskeys.AsNoTracking().SingleAsync()).Name); // nazwa kluczem serwera
        }

        store.Lock(jan.Id);
        Assert.Null(keys.WrapForPasskey(jan.Id, prf, "cred-1")); // zawinięcie tylko przy otwartych kluczach

        // Reset hasła przez administratora: hasło nie otwiera już danych, passkey z PRF - tak (inny sekret urządzenia ani passkey - nie).
        Assert.False(await host.Users.AdminResetPasswordAsync(admin.Id, TestHost.Password, jan.Id, "Od-admina-123"));
        Assert.Equal(KeyOpenStatus.NeedsRecoveryCode, (await host.OpenKeysAsync(jan, "Od-admina-123")).Status);
        Assert.Null(await keys.OpenWithPasskeyAsync(jan, RandomNumberGenerator.GetBytes(32), "cred-1", wrap!));
        Assert.Null(await keys.OpenWithPasskeyAsync(jan, prf, "cred-2", wrap!));
        var opened = await keys.OpenWithPasskeyAsync(jan, prf, "cred-1", wrap!);
        Assert.Equal(KeyOpenStatus.Opened, opened!.Status);
        Assert.NotNull(opened.Session);
        Assert.Equal("Konto emerytalne", Assert.Single(await host.Access.GetVisibleAccountsAsync(jan.Id, jan.Id)).Name);

        // Zaczęcie od nowa skasowałoby dane, które ten passkey otwiera - odmowa z podpowiedzią; dane zostają.
        store.Lock(jan.Id);
        var refused = await Assert.ThrowsAsync<DomainException>(() => keys.StartOverAsync(jan, "Od-admina-123"));
        Assert.Contains("Zaloguj się passkeyem", refused.Message, StringComparison.Ordinal);
        Assert.Equal(KeyOpenStatus.Opened, (await keys.OpenWithPasskeyAsync(jan, prf, "cred-1", wrap!))!.Status);
        Assert.Equal("Konto emerytalne", Assert.Single(await host.Access.GetVisibleAccountsAsync(jan.Id, jan.Id)).Name);

        // Urządzenia z passkeyem już nie ma: po usunięciu passkeya można zacząć od nowa.
        store.Lock(jan.Id);
        await passkeys.DeleteAsync(jan.Id, Assert.Single(await passkeys.GetByUserAsync(jan.Id)).Id);
        await keys.StartOverAsync(jan, "Od-admina-123");
        Assert.True(store.IsUnlocked(jan.Id));
        Assert.Empty(await host.Get<IBrokerAccountRepository>().GetByOwnerAsync(jan.Id)); // konto zaszyfrowane utraconym kluczem
    }
}
