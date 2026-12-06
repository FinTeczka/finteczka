using FinTeczka.Application.Common;
using FinTeczka.Application.Security;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Common;

namespace FinTeczka.Application.Tests;

public class UserServiceTests
{
    [Fact]
    public async Task First_registered_user_becomes_admin_and_later_users_do_not()
    {
        using var host = new TestHost();
        Assert.True(await host.Users.IsFirstRunAsync());
        Assert.True(await host.Users.CanRegisterAsync());

        var admin = await host.Users.RegisterAsync(" Admin ", "Administrator", TestHost.Password, " admin@example.com ");
        var jan = await host.Users.RegisterAsync("jan", "  ", TestHost.Password);

        Assert.True(admin.IsAdmin);
        Assert.Equal("admin", admin.UserName);
        Assert.Equal("Administrator", admin.DisplayName);
        Assert.Equal("admin@example.com", admin.Email);
        Assert.Equal(TestHost.DefaultNow.UtcDateTime, admin.CreatedAtUtc);
        Assert.NotEqual(TestHost.Password, admin.PasswordHash);
        Assert.False(jan.IsAdmin);
        Assert.Equal("jan", jan.DisplayName);
        Assert.Null(jan.Email);
        Assert.False(await host.Users.IsFirstRunAsync());
        Assert.Equal(["admin", "jan"], (await host.Users.GetAllAsync()).Select(u => u.UserName));
    }

    [Fact]
    public async Task Duplicate_user_name_is_rejected_case_insensitively()
    {
        using var host = new TestHost();
        await host.RegisterAsync("jan");

        var ex = await Assert.ThrowsAsync<DomainException>(() => host.Users.RegisterAsync(" JAN ", "Jan 2", TestHost.Password));
        Assert.Contains("już istnieje", ex.Message, StringComparison.Ordinal);
        Assert.Single(await host.Users.GetAllAsync());
    }

    [Theory]
    [InlineData("ab", TestHost.Password)]
    [InlineData("jan kowalski", TestHost.Password)]
    [InlineData("jan", "krotkie")]
    [InlineData("jan", "")]
    public async Task Invalid_user_name_or_too_short_password_is_rejected(string userName, string password)
    {
        using var host = new TestHost();
        await Assert.ThrowsAsync<DomainException>(() => host.Users.RegisterAsync(userName, userName, password));
        Assert.True(await host.Users.IsFirstRunAsync());
    }

    [Fact]
    public async Task Disabled_registration_blocks_new_users_but_admin_can_still_create_accounts()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        await host.Settings.SetRegistrationEnabledAsync(admin.Id, false);

        Assert.False(await host.Users.CanRegisterAsync());
        var ex = await Assert.ThrowsAsync<DomainException>(() => host.RegisterAsync("jan"));
        Assert.Contains("wyłączona", ex.Message, StringComparison.Ordinal);

        var created = await host.Users.AdminCreateUserAsync(admin.Id, TestHost.Password, "jan", "Jan", TestHost.Password);
        Assert.False(created.IsAdmin);
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Users.AdminCreateUserAsync(created.Id, TestHost.Password, "ola", "Ola", TestHost.Password));

        await host.Settings.SetRegistrationEnabledAsync(admin.Id, true);
        Assert.True(await host.Users.CanRegisterAsync());
        Assert.NotNull(await host.RegisterAsync("ola"));
    }

    [Fact]
    public async Task ValidateCredentials_accepts_only_the_correct_password_and_the_login_time_is_recorded_after_a_completed_sign_in()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        host.Time.Advance(TimeSpan.FromHours(1));

        var ok = await host.Users.ValidateCredentialsAsync(" JAN ", TestHost.Password);
        Assert.NotNull(ok);
        Assert.Equal(jan.Id, ok.Id);
        Assert.Null(ok.LastLoginAtUtc); // samo hasło (przed drugim składnikiem) nie jest jeszcze logowaniem
        await host.Users.RecordLoginAsync(ok);
        Assert.Equal(TestHost.DefaultNow.UtcDateTime.AddHours(1), ok.LastLoginAtUtc);
        Assert.Equal(ok.LastLoginAtUtc, (await host.Users.GetAsync(jan.Id))?.LastLoginAtUtc);

        Assert.Null(await host.Users.ValidateCredentialsAsync("jan", "Haslo-12345"));
        Assert.Null(await host.Users.ValidateCredentialsAsync("jan", "haslo-1234"));
        Assert.Null(await host.Users.ValidateCredentialsAsync("nieznany", TestHost.Password));
        Assert.Null(await host.Users.ValidateCredentialsAsync("", TestHost.Password));
        Assert.Null(await host.Users.ValidateCredentialsAsync("jan", ""));
    }

    [Fact]
    public async Task Inactive_user_cannot_log_in()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var jan = await host.RegisterAsync("jan");
        var stamp = (await host.Users.GetAsync(jan.Id))!.SecurityStamp;

        await host.Users.AdminSetActiveAsync(admin.Id, jan.Id, false);

        Assert.Null(await host.Users.ValidateCredentialsAsync("jan", TestHost.Password));
        Assert.NotEqual(stamp, (await host.Users.GetAsync(jan.Id))!.SecurityStamp); // aktywne sesje unieważnione
        await Assert.ThrowsAsync<DomainException>(() => host.Users.AdminSetActiveAsync(admin.Id, admin.Id, false));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Users.AdminSetActiveAsync(jan.Id, admin.Id, false));

        await host.Users.AdminSetActiveAsync(admin.Id, jan.Id, true);
        Assert.NotNull(await host.Users.ValidateCredentialsAsync("jan", TestHost.Password));
    }

    [Fact]
    public async Task Repeated_wrong_passwords_lock_the_login_for_a_while()
    {
        using var host = new TestHost();
        await host.RegisterAsync("jan");

        for (var i = 0; i < Services.UserService.FailedLoginsBeforeLockout; i++)
        {
            Assert.Null(await host.Users.ValidateCredentialsAsync("jan", "zgadywane-" + i));
        }

        // Po serii prób nawet poprawne hasło nie przechodzi, dopóki trwa blokada (1 min, kolejne serie dłużej).
        Assert.Null(await host.Users.ValidateCredentialsAsync("jan", TestHost.Password));
        host.Time.Advance(TimeSpan.FromMinutes(2));
        Assert.NotNull(await host.Users.ValidateCredentialsAsync("jan", TestHost.Password));
        // Udane logowanie zeruje licznik.
        Assert.Null(await host.Users.ValidateCredentialsAsync("jan", "pomyłka"));
        Assert.NotNull(await host.Users.ValidateCredentialsAsync("jan", TestHost.Password));

        // Pojedyncze pomyłki rozłożone w czasie (ponad godzinę odstępu) nie sumują się w blokadę.
        for (var i = 0; i < Services.UserService.FailedLoginsBeforeLockout; i++)
        {
            Assert.Null(await host.Users.ValidateCredentialsAsync("jan", "pomyłka-" + i));
            host.Time.Advance(TimeSpan.FromMinutes(61));
        }

        Assert.NotNull(await host.Users.ValidateCredentialsAsync("jan", TestHost.Password));
    }

    [Fact]
    public async Task Wrong_password_confirmations_in_settings_lock_them_and_the_login_and_wrong_logins_lock_the_confirmations()
    {
        using var host = new TestHost();
        var jan = await host.Users.RegisterAsync("jan", "Jan", TestHost.Password);
        await host.OpenKeysAsync(jan);
        var twoFactor = host.Get<TwoFactorService>();
        var keys = host.Get<UserKeyService>();

        // Przejęte ciasteczko sesji: zgadywanie hasła w Ustawieniach (np. przez /api/passkeys/register/options). Puste hasło nie jest próbą.
        await Assert.ThrowsAsync<DomainException>(() => twoFactor.EnsurePasswordAsync(jan.Id, null));
        for (var i = 0; i < Services.UserService.FailedLoginsBeforeLockout; i++)
        {
            var wrong = await Assert.ThrowsAsync<DomainException>(() => twoFactor.EnsurePasswordAsync(jan.Id, "zgadywane-" + i));
            Assert.Equal("Hasło jest nieprawidłowe.", wrong.Message);
        }

        // Po serii blokada także poprawnego hasła - we wszystkich potwierdzeniach i przy logowaniu, z czasem do końca blokady.
        var locked = await Assert.ThrowsAsync<DomainException>(() => twoFactor.EnsurePasswordAsync(jan.Id, TestHost.Password));
        Assert.StartsWith("Za dużo błędnych haseł - spróbuj ponownie za 1 min.", locked.Message, StringComparison.Ordinal);
        Assert.Equal(locked.Message, (await Assert.ThrowsAsync<DomainException>(() => keys.RegenerateRecoveryCodeAsync(jan.Id, TestHost.Password))).Message);
        Assert.Equal(locked.Message, (await Assert.ThrowsAsync<DomainException>(() => twoFactor.RegenerateBackupCodesAsync(jan.Id, TestHost.Password))).Message);
        Assert.Equal(locked.Message,
            (await Assert.ThrowsAsync<DomainException>(() => host.Users.ChangePasswordAsync(jan.Id, TestHost.Password, "Nowe-haslo-123"))).Message);
        Assert.Null(await host.Users.ValidateCredentialsAsync("jan", TestHost.Password));

        // Po blokadzie poprawne hasło przechodzi i zeruje licznik, a seria złych haseł przy logowaniu blokuje z kolei potwierdzenia w Ustawieniach.
        host.Time.Advance(TimeSpan.FromMinutes(2));
        await twoFactor.EnsurePasswordAsync(jan.Id, TestHost.Password);
        for (var i = 0; i < Services.UserService.FailedLoginsBeforeLockout; i++)
        {
            Assert.Null(await host.Users.ValidateCredentialsAsync("jan", "zgadywane-" + i));
        }

        await Assert.ThrowsAsync<DomainException>(() => keys.RegenerateRecoveryCodeAsync(jan.Id, TestHost.Password));
        host.Time.Advance(TimeSpan.FromMinutes(2));
        Assert.NotNull(await keys.RegenerateRecoveryCodeAsync(jan.Id, TestHost.Password));

        // Równoległe żądania nie omijają limitu: hasła sprawdzane po kolei, więc po piątym błędzie reszta dostaje odmowę bez sprawdzania.
        var messages = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(async () =>
            (await Assert.ThrowsAsync<DomainException>(() => twoFactor.EnsurePasswordAsync(jan.Id, "rownolegle-" + i))).Message)));
        Assert.Equal(Services.UserService.FailedLoginsBeforeLockout, messages.Count(m => m == "Hasło jest nieprawidłowe."));
        Assert.All(messages.Where(m => m != "Hasło jest nieprawidłowe."), m => Assert.StartsWith("Za dużo błędnych haseł", m, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Unknown_logins_also_lock_and_overlong_names_are_rejected_without_being_remembered()
    {
        using var host = new TestHost();
        await host.RegisterAsync("jan");

        // Nieistniejący login blokuje się tak samo jak istniejący - zachowanie nie zdradza, czy konto jest.
        for (var i = 0; i < Services.UserService.FailedLoginsBeforeLockout; i++)
        {
            Assert.Null(await host.Users.ValidateCredentialsAsync("nieznany", "zgadywane-" + i));
        }

        // Login dłuższy niż dopuszczalny (np. 4 MB z formularza) - odrzucony od razu; wcześniej każdy taki zostawał w pamięci do restartu.
        Assert.Null(await host.Users.ValidateCredentialsAsync(new string('x', 1_000_000), "haslo"));
        Assert.NotNull(await host.Users.ValidateCredentialsAsync("jan", TestHost.Password));
    }

    [Fact]
    public async Task Blocked_administrator_loses_admin_operations_immediately()
    {
        using var host = new TestHost();
        var first = await host.RegisterAsync("admin");
        var second = await host.RegisterAsync("drugi");
        await host.Users.AdminSetAdminAsync(first.Id, TestHost.Password, second.Id, true);

        await host.Users.AdminSetActiveAsync(first.Id, second.Id, false);

        // Otwarta karta zablokowanego administratora (obwód Blazor bez sprawdzania ciasteczka) - żadnej furtki.
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Users.AdminCreateUserAsync(second.Id, TestHost.Password, "furtka", "Furtka", TestHost.Password));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Users.AdminSetActiveAsync(second.Id, first.Id, false));
    }

    [Fact]
    public async Task Display_name_cannot_carry_a_link_to_messages_for_relatives()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");

        foreach (var name in new[] { "Kliknij https://zly.example", "Jan www.przyklad.pl", "Jan - zobacz konto-bankowe.xyz" })
        {
            await Assert.ThrowsAsync<DomainException>(() => host.Users.UpdateProfileAsync(jan.Id, name, null, "light"));
        }

        await host.Users.UpdateProfileAsync(jan.Id, "Jan Kowalski", null, "light");
        Assert.Equal("Jan Kowalski", (await host.Users.GetAsync(jan.Id))!.DisplayName);
        await Assert.ThrowsAsync<DomainException>(() => host.Users.RegisterAsync("ola", "Ola http://x.example", TestHost.Password));

        // Bez nazwy - nazwa z loginu, z tym samym warunkiem: login-adres strony wymaga nazwy, login-adres e-mail daje część przed „@”.
        await Assert.ThrowsAsync<DomainException>(() => host.Users.RegisterAsync("pko-bank.pl", "", TestHost.Password));
        Assert.Equal("ola", (await host.Users.RegisterAsync("ola@poczta.pl", "", TestHost.Password)).DisplayName);
        Assert.Equal("pko-bank pl - dostęp", Application.Common.DisplayNames.ForMessages("pko-bank.pl") + " - dostęp"); // zapis starszych wersji
    }

    [Fact]
    public async Task Administrator_actions_on_other_accounts_need_the_administrators_password()
    {
        // Przejęte ciasteczko administratora nie wystarcza do nowego konta administratora, cudzego hasła ani wyłączenia drugiego składnika.
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var jan = await host.RegisterAsync("jan");

        var wrong = await Assert.ThrowsAsync<DomainException>(() => host.Users.AdminSetAdminAsync(admin.Id, "zgadywane", jan.Id, true));
        Assert.Equal(AdminConfirmation.WrongPasswordMessage, wrong.Message);
        await Assert.ThrowsAsync<DomainException>(() => host.Users.AdminSetAdminAsync(admin.Id, null, jan.Id, true));
        await Assert.ThrowsAsync<DomainException>(() => host.Users.AdminResetPasswordAsync(admin.Id, "", jan.Id, "Nowe-haslo-123"));
        await Assert.ThrowsAsync<DomainException>(() => host.Users.AdminCreateUserAsync(admin.Id, "zgadywane", "furtka", "Furtka", TestHost.Password));
        await Assert.ThrowsAsync<DomainException>(() => host.Get<TwoFactorService>().AdminResetAsync(admin.Id, "zgadywane", jan.Id));

        Assert.False((await host.Users.GetAsync(jan.Id))!.IsAdmin);
        Assert.NotNull(await host.Users.ValidateCredentialsAsync("jan", TestHost.Password));
        await host.Users.AdminSetAdminAsync(admin.Id, TestHost.Password, jan.Id, true);
        Assert.True((await host.Users.GetAsync(jan.Id))!.IsAdmin);
    }

    [Fact]
    public async Task Global_settings_check_the_admin_role_in_the_database_and_revoking_it_ends_open_sessions()
    {
        using var host = new TestHost();
        var first = await host.RegisterAsync("admin");
        var second = await host.RegisterAsync("drugi");
        await host.Users.AdminSetAdminAsync(first.Id, TestHost.Password, second.Id, true);
        var stamp = (await host.Users.GetAsync(second.Id))!.SecurityStamp;
        var market = host.Get<Services.MarketDataService>();

        await host.Users.AdminSetAdminAsync(first.Id, TestHost.Password, second.Id, false);

        // Obwód byłego administratora nadal pokazuje sekcję „Administracja” - usługi muszą odmówić same.
        Assert.NotEqual(stamp, (await host.Users.GetAsync(second.Id))!.SecurityStamp);
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Settings.SetRegistrationEnabledAsync(second.Id, false));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Settings.SetQuoteRefreshMinutesAsync(second.Id, 5));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Settings.SetQuoteRefreshEnabledAsync(second.Id, false));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Settings.SetRiskFreeRateAsync(second.Id, 0.2));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Settings.SetBackupQuoteSheetUrlAsync(second.Id, "https://evil.example/ceny.csv"));
        await Assert.ThrowsAsync<AccessDeniedException>(() => market.CheckBackupSourceAsync(second.Id, "https://evil.example/ceny.csv"));
        await Assert.ThrowsAsync<DomainException>(() => market.CheckBackupSourceAsync(first.Id, "http://10.0.0.1/ceny.csv"));
        Assert.True(await host.Users.CanRegisterAsync());

        await host.Settings.SetRegistrationEnabledAsync(first.Id, false);
        Assert.False(await host.Users.CanRegisterAsync());
    }

    [Fact]
    public async Task ChangePassword_requires_current_password_and_rotates_security_stamp()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var stamp = jan.SecurityStamp;

        await Assert.ThrowsAsync<DomainException>(() => host.Users.ChangePasswordAsync(jan.Id, "zle-haslo-123", "Nowe-Haslo-987"));
        await Assert.ThrowsAsync<DomainException>(() => host.Users.ChangePasswordAsync(jan.Id, TestHost.Password, "krotkie"));
        Assert.NotNull(await host.Users.ValidateCredentialsAsync("jan", TestHost.Password));

        await host.Users.ChangePasswordAsync(jan.Id, TestHost.Password, "Nowe-Haslo-987");

        Assert.Null(await host.Users.ValidateCredentialsAsync("jan", TestHost.Password));
        Assert.NotNull(await host.Users.ValidateCredentialsAsync("jan", "Nowe-Haslo-987"));
        Assert.NotEqual(stamp, (await host.Users.GetAsync(jan.Id))!.SecurityStamp);
        await Assert.ThrowsAsync<DomainException>(() => host.Users.ChangePasswordAsync(Guid.NewGuid(), TestHost.Password, "Nowe-Haslo-987"));
    }

    [Fact]
    public async Task Profile_and_theme_are_normalized()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");

        await host.Users.UpdateProfileAsync(jan.Id, "  ", " jan@example.com ", "purple");
        var updated = (await host.Users.GetAsync(jan.Id))!;
        Assert.Equal("jan", updated.DisplayName);
        Assert.Equal("jan@example.com", updated.Email);
        Assert.Equal("auto", updated.Theme);

        await host.Users.SetThemeAsync(jan.Id, "dark");
        Assert.Equal("dark", (await host.Users.GetAsync(jan.Id))!.Theme);

        // Dawny „ciemny czytelny” to dziś ciemny - motywy: jasny, ciemny, systemowy.
        await host.Users.SetThemeAsync(jan.Id, "dark-clear");
        Assert.Equal("dark", (await host.Users.GetAsync(jan.Id))!.Theme);
        Assert.Equal(["light", "dark", "auto"], new[] { "light", "dark-clear", "eye" }.Select(Services.UserService.NormalizeTheme));
    }
}
