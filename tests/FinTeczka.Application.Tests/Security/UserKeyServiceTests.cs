using System.Security.Cryptography;
using System.Text;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Security;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Users;
using FinTeczka.Domain.Utilities;
using FinTeczka.Infrastructure.Persistence.EfCore;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace FinTeczka.Application.Tests.Security;

/// <summary>
/// Szyfrowanie danych użytkownika (etap 2): włączenie przy pierwszym logowaniu, sesje kluczy, zmiana i reset hasła, kod odzyskiwania, klucz awaryjny
/// i kopia zapasowa. Na przykładzie mediów - pierwszego obszaru z zaszyfrowanymi polami.
/// </summary>
public sealed class UserKeyServiceTests
{
    private const string SecretName = "Licznik ŻÓŁW-2731";
    private const string BackupPassword = "kopia-zapasowa-2026";

    /// <summary>Użytkownik bez szyfrowania (rejestracja bez otwarcia kluczy - także w przebiegu FINTECZKA_TEST_ENCRYPTION=1).</summary>
    private static Task<User> RegisterPlainAsync(TestHost host, string userName) => host.Users.RegisterAsync(userName, userName, TestHost.Password);

    private static async Task<UtilityMeter> AddMeterAsync(TestHost host, Guid userId)
    {
        var meter = await host.Media.SaveMeterAsync(userId, null, new UtilityMeterInput(SecretName, UtilityMedium.Electricity, null, UtilityMeterRole.Consumption));
        await host.Media.SaveReadingsAsync(userId, [new UtilityReadingInput(meter.Id, TestHost.Today, 1234.56m, Note: "pod schodami")]);
        return meter;
    }

    /// <summary>Wiersze tak, jak leżą w bazie - bez odszyfrowania.</summary>
    private static async Task<(UtilityMeter Meter, UtilityReading Reading)> StoredAsync(TestHost host, Guid meterId)
    {
        await using var db = await host.Get<IDbContextFactory<FinTeczkaDbContext>>().CreateDbContextAsync();
        db.RawSealing = true;
        return (await db.UtilityMeters.AsNoTracking().SingleAsync(m => m.Id == meterId), await db.UtilityReadings.AsNoTracking().SingleAsync(r => r.MeterId == meterId));
    }

    private static async Task<string> DatabaseFileAsync(TestHost host)
    {
        await using var db = await host.Get<IDbContextFactory<FinTeczkaDbContext>>().CreateDbContextAsync();
        return db.Database.GetDbConnection().DataSource;
    }

    private static async Task<(string Name, decimal Value, string? Note)> VisibleAsync(TestHost host, Guid userId)
    {
        var meter = (await host.Media.GetMetersAsync(userId)).Single();
        var reading = (await host.Media.GetReadingsAsync(userId)).Single();
        return (meter.Name, reading.Value, reading.Note);
    }

    [Fact]
    public async Task First_login_encrypts_existing_data_which_is_readable_only_while_the_keys_are_open()
    {
        using var host = new TestHost();
        var jan = await RegisterPlainAsync(host, "jan");
        var meter = await AddMeterAsync(host, jan.Id);
        Assert.Null((await StoredAsync(host, meter.Id)).Meter.Sealed); // przed włączeniem szyfrowania - jawnie

        var opened = await host.OpenKeysAsync(jan);

        Assert.Equal(KeyOpenStatus.Enabled, opened.Status);
        var code = host.Get<UserKeyService>().TakePendingRecoveryCode(jan.Id);
        Assert.Equal(RecoveryCode.Length + RecoveryCode.Groups - 1, code?.Length); // grupy z myślnikami, do pokazania raz
        Assert.Null(host.Get<UserKeyService>().TakePendingRecoveryCode(jan.Id));
        var (storedMeter, storedReading) = await StoredAsync(host, meter.Id);
        Assert.True(SealedValue.IsSealed(storedMeter.Sealed));
        Assert.True(SealedValue.IsSealed(storedReading.Sealed));
        Assert.Equal((string.Empty, 0m, null), (storedMeter.Name, storedReading.Value, storedReading.Note)); // w kolumnach wartości neutralne
        Assert.Equal((SecretName, 1234.56m, "pod schodami"), await VisibleAsync(host, jan.Id));
        // Dawne jawne wartości nie zostały w wolnym miejscu pliku bazy (PRAGMA secure_delete).
        Assert.Equal(-1, File.ReadAllBytes(await DatabaseFileAsync(host)).AsSpan().IndexOf(Encoding.UTF8.GetBytes(SecretName)));

        // Klucze zamknięte (wylogowanie, restart serwera): dane nieczytelne i nie do nadpisania wartościami neutralnymi.
        host.Get<UserKeyStore>().Lock(jan.Id);
        Assert.Equal((string.Empty, 0m, null), await VisibleAsync(host, jan.Id));
        await Assert.ThrowsAsync<KeysLockedException>(() =>
            host.Media.SaveMeterAsync(jan.Id, meter.Id, new UtilityMeterInput("Nowa nazwa", UtilityMedium.Electricity, null, UtilityMeterRole.Consumption)));
        await Assert.ThrowsAsync<KeysLockedException>(() =>
            host.Media.SaveMeterAsync(jan.Id, null, new UtilityMeterInput("Gaz", UtilityMedium.Gas, null, UtilityMeterRole.Consumption)));

        // Ciasteczko sesji otwiera klucze ponownie - bez hasła; zły klucz z ciasteczka albo zakończona sesja - nie.
        var keys = host.Get<UserKeyService>();
        Assert.False(await keys.ResumeSessionAsync(jan.Id, opened.Session!.SessionId, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))));
        Assert.False(await keys.ResumeSessionAsync(Guid.NewGuid(), opened.Session.SessionId, opened.Session.SessionKey));
        Assert.True(await keys.ResumeSessionAsync(jan.Id, opened.Session.SessionId, opened.Session.SessionKey));
        Assert.Equal((SecretName, 1234.56m, "pod schodami"), await VisibleAsync(host, jan.Id));
        await host.Media.SaveMeterAsync(jan.Id, meter.Id, new UtilityMeterInput("Prąd w garażu", UtilityMedium.Electricity, null, UtilityMeterRole.Consumption));
        Assert.Equal("Prąd w garażu", (await host.Media.GetMetersAsync(jan.Id)).Single().Name);
        Assert.Equal(string.Empty, (await StoredAsync(host, meter.Id)).Meter.Name);

        await keys.EndSessionAsync(jan.Id, opened.Session.SessionId);
        Assert.False(host.Get<UserKeyStore>().IsUnlocked(jan.Id)); // jedyna sesja - klucze zamknięte od razu
        Assert.False(await keys.ResumeSessionAsync(jan.Id, opened.Session.SessionId, opened.Session.SessionKey));
        Assert.Equal(KeyOpenStatus.Opened, (await host.OpenKeysAsync(jan)).Status); // kolejne logowanie hasłem
        Assert.Equal("Prąd w garażu", (await host.Media.GetMetersAsync(jan.Id)).Single().Name);
    }

    [Fact]
    public async Task Verified_key_session_is_not_read_from_the_database_for_a_few_minutes_and_logging_out_ends_it_at_once()
    {
        using var host = new TestHost();
        var jan = await RegisterPlainAsync(host, "jan");
        var keys = host.Get<UserKeyService>();
        var store = host.Get<UserKeyStore>();
        var phone = (await host.OpenKeysAsync(jan)).Session!;
        var laptop = (await host.OpenKeysAsync(jan)).Session!;

        // Klucz z ciasteczka sprawdzany zawsze - zapamiętana sesja nie przepuszcza innego klucza ani innego użytkownika.
        Assert.True(await keys.ResumeSessionAsync(jan.Id, phone.SessionId, phone.SessionKey));
        Assert.False(await keys.ResumeSessionAsync(jan.Id, phone.SessionId, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))));
        Assert.False(await keys.ResumeSessionAsync(Guid.NewGuid(), phone.SessionId, phone.SessionKey));

        // Wylogowanie z telefonu działa od razu, choć jego sesja była przed chwilą sprawdzona, a klucze zostają otwarte dla laptopa.
        Assert.True(await keys.ResumeSessionAsync(jan.Id, phone.SessionId, phone.SessionKey));
        Assert.True(await keys.ResumeSessionAsync(jan.Id, laptop.SessionId, laptop.SessionKey));
        await keys.EndSessionAsync(jan.Id, phone.SessionId);
        Assert.True(store.IsUnlocked(jan.Id));
        Assert.False(await keys.ResumeSessionAsync(jan.Id, phone.SessionId, phone.SessionKey));

        // Sprawdzona sesja nie jest czytana z bazy przez kilka minut. Tu wiersz sesji laptopa znika z pominięciem usługi, czego aplikacja nie robi -
        // koniec sesji zawsze idzie przez EndSessionAsync albo EndAllSessionsAsync, które czyszczą pamięć od razu. Po tym czasie - znów baza.
        await host.Get<IUserKeyRepository>().DeleteSessionAsync(laptop.SessionId);
        Assert.True(await keys.ResumeSessionAsync(jan.Id, laptop.SessionId, laptop.SessionKey));
        host.Time.Advance(UserKeyStore.VerifiedSessionLifetime);
        Assert.False(await keys.ResumeSessionAsync(jan.Id, laptop.SessionId, laptop.SessionKey));

        // Wylogowanie w trakcie sprawdzania sesji w bazie: sesja odczytana przed wylogowaniem nie wraca do pamięci.
        var tablet = (await host.OpenKeysAsync(jan)).Session!;
        var changesBefore = store.SessionChanges;
        await keys.EndSessionAsync(jan.Id, tablet.SessionId);
        store.RememberSession(jan.Id, tablet.SessionId, tablet.SessionKey, DateTimeOffset.MaxValue, changesBefore);
        Assert.False(store.IsSessionVerified(jan.Id, tablet.SessionId, tablet.SessionKey));

        // Koniec wszystkich sesji (zmiana hasła, reset, blokada konta) też działa od razu.
        var desktop = (await host.OpenKeysAsync(jan)).Session!;
        Assert.True(await keys.ResumeSessionAsync(jan.Id, desktop.SessionId, desktop.SessionKey));
        await keys.EndAllSessionsAsync(jan.Id);
        Assert.False(await keys.ResumeSessionAsync(jan.Id, desktop.SessionId, desktop.SessionKey));
    }

    [Fact]
    public async Task Opening_the_keys_again_does_not_wait_for_the_database_write_lock_when_nothing_is_left_to_encrypt()
    {
        using var host = new TestHost();
        var jan = await RegisterPlainAsync(host, "jan");
        await AddMeterAsync(host, jan.Id);
        await host.CreateAccountAsync(jan.Id, "Konto emerytalne");
        Assert.Equal(KeyOpenStatus.Enabled, (await host.OpenKeysAsync(jan)).Status); // pierwsze otwarcie szyfruje wszystkie jawne wiersze

        // Inne połączenie trzyma blokadę zapisu bazy (np. długi import innego użytkownika).
        await using var other = new SqliteConnection($"Data Source={await DatabaseFileAsync(host)};Pooling=False");
        await other.OpenAsync();
        await using var begin = other.CreateCommand();
        begin.CommandText = "BEGIN IMMEDIATE;";
        await begin.ExecuteNonQueryAsync();

        // Kolejne otwarcie kluczy (logowanie, wznowienie sesji po restarcie albo po 30 minutach) sprawdza jawne wiersze bez transakcji -
        // nie czeka na cudzy zapis (bez tego każdy z kilkunastu typów otwierał transakcję z blokadą zapisu).
        var migrator = host.Get<ISealedDataMigrator>();
        Assert.Equal(0, await Task.Run(() => migrator.SealOwnerAsync(jan.Id)).WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Double_submitted_first_login_creates_one_set_of_keys_and_the_data_opens_with_the_password_afterwards()
    {
        using var host = new TestHost();
        var jan = await host.Users.RegisterAsync("jan", "Jan", TestHost.Password);
        await host.CreateAccountAsync(jan.Id, "Konto emerytalne");
        var keys = host.Get<UserKeyService>();

        // Dwa żądania logowania naraz (podwójne kliknięcie) przy pierwszym logowaniu po wprowadzeniu szyfrowania.
        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() => keys.OpenAsync(jan, TestHost.Password))));

        Assert.All(results, r => Assert.Contains(r.Status, new[] { KeyOpenStatus.Enabled, KeyOpenStatus.Opened }));
        Assert.Equal(UserKeyService.UserAreas.Count, (await host.Get<IUserKeyRepository>().GetAreaKeysAsync(jan.Id)).Count);
        host.Get<UserKeyStore>().Lock(jan.Id);
        Assert.Equal(KeyOpenStatus.Opened, (await host.OpenKeysAsync(jan)).Status);
        Assert.Equal("Konto emerytalne", Assert.Single(await host.Access.GetVisibleAccountsAsync(jan.Id, jan.Id)).Name);
    }

    [Fact]
    public async Task Password_change_keeps_the_data_and_an_administrator_reset_needs_the_recovery_code_unless_emergency_access_was_allowed()
    {
        using var host = new TestHost();
        var admin = await RegisterPlainAsync(host, "admin");
        var jan = await RegisterPlainAsync(host, "jan");
        await AddMeterAsync(host, jan.Id);
        await host.OpenKeysAsync(jan);
        var keys = host.Get<UserKeyService>();
        var code = keys.TakePendingRecoveryCode(jan.Id)!;

        await host.Users.ChangePasswordAsync(jan.Id, TestHost.Password, "Nowe-haslo-123");
        Assert.False(host.Get<UserKeyStore>().IsUnlocked(jan.Id)); // zmiana hasła kończy sesje
        Assert.Equal(KeyOpenStatus.Opened, (await host.OpenKeysAsync(jan, "Nowe-haslo-123")).Status);
        Assert.Equal(SecretName, (await VisibleAsync(host, jan.Id)).Name);

        // Reset przez administratora bez klucza awaryjnego: hasło działa, ale dane otworzy dopiero kod odzyskiwania.
        Assert.False(await host.Users.AdminResetPasswordAsync(admin.Id, TestHost.Password, jan.Id, "Od-admina-123"));
        Assert.Equal(KeyOpenStatus.NeedsRecoveryCode, (await host.OpenKeysAsync(jan, "Od-admina-123")).Status);
        Assert.True((await keys.GetStatusAsync(jan.Id)).NeedsRecoveryCode);
        Assert.Equal(string.Empty, (await VisibleAsync(host, jan.Id)).Name);
        await Assert.ThrowsAsync<DomainException>(() => host.Users.RecoverDataAsync(jan.Id, "ŹLE PRZEPISANY KOD", "Od-admina-123", "Po-kodzie-123"));
        Assert.Null(await host.Users.RecoverDataAsync(jan.Id, RecoveryCode.Generate(), "Od-admina-123", "Po-kodzie-123"));

        var recovered = await host.Users.RecoverDataAsync(jan.Id, code.ToLowerInvariant().Replace('-', ' '), "Od-admina-123", "Po-kodzie-123");
        Assert.Equal(KeyOpenStatus.Recovered, recovered?.Keys.Status);
        Assert.Equal(SecretName, (await VisibleAsync(host, jan.Id)).Name);
        var newCode = keys.TakePendingRecoveryCode(jan.Id);
        Assert.NotNull(newCode);
        Assert.NotEqual(code, newCode);
        Assert.Equal(KeyOpenStatus.Opened, (await host.OpenKeysAsync(jan, "Po-kodzie-123")).Status); // nowe hasło otwiera dane
        Assert.Null(await host.Users.RecoverDataAsync(jan.Id, code, "Po-kodzie-123", "Jeszcze-inne-123")); // zużyty kod przestał działać

        // Klucz awaryjny (zgoda użytkownika): włączenie tylko z bieżącym hasłem - przejęta sesja nie zamieni chwilowego dostępu w trwały
        // dostęp przez administratora (reset hasła).
        await Assert.ThrowsAsync<DomainException>(() => keys.SetEmergencyAccessAsync(jan.Id, true, null));
        await Assert.ThrowsAsync<DomainException>(() => keys.SetEmergencyAccessAsync(jan.Id, true, "zle-haslo-123"));
        Assert.False((await keys.GetStatusAsync(jan.Id)).EmergencyAccess);
        await keys.SetEmergencyAccessAsync(jan.Id, true, "Po-kodzie-123");

        // Z kluczem awaryjnym reset przez administratora nie odbiera dostępu do danych.
        Assert.True((await keys.GetStatusAsync(jan.Id)).EmergencyAccess);
        Assert.True(await host.Users.AdminResetPasswordAsync(admin.Id, TestHost.Password, jan.Id, "Drugi-reset-123"));
        Assert.Equal(KeyOpenStatus.Opened, (await host.OpenKeysAsync(jan, "Drugi-reset-123")).Status);
        Assert.Equal(SecretName, (await VisibleAsync(host, jan.Id)).Name);

        // Nowy kod odzyskiwania tylko z poprawnym hasłem; poprzedni przestaje działać.
        await Assert.ThrowsAsync<DomainException>(() => keys.RegenerateRecoveryCodeAsync(jan.Id, "zle-haslo"));
        var regenerated = await keys.RegenerateRecoveryCodeAsync(jan.Id, "Drugi-reset-123");
        await keys.SetEmergencyAccessAsync(jan.Id, false, null); // wyłączenie zmniejsza ryzyko - bez hasła
        Assert.False(await host.Users.AdminResetPasswordAsync(admin.Id, TestHost.Password, jan.Id, "Trzeci-reset-123"));
        Assert.Null(await host.Users.RecoverDataAsync(jan.Id, newCode!, "Trzeci-reset-123", "Moje-wlasne-123"));
        Assert.Equal(KeyOpenStatus.Recovered, (await host.Users.RecoverDataAsync(jan.Id, regenerated, "Trzeci-reset-123", "Moje-wlasne-123"))?.Keys.Status);
    }

    [Fact]
    public async Task Recovery_code_after_an_administrator_reset_sets_a_new_password_the_administrator_does_not_know_and_ends_other_sessions()
    {
        using var host = new TestHost();
        var admin = await RegisterPlainAsync(host, "admin");
        var jan = await RegisterPlainAsync(host, "jan");
        await AddMeterAsync(host, jan.Id);
        await host.OpenKeysAsync(jan);
        var keys = host.Get<UserKeyService>();
        var store = host.Get<UserKeyStore>();
        var code = keys.TakePendingRecoveryCode(jan.Id)!;

        // Reset bez klucza awaryjnego - administrator zna nowe hasło i może się nim zalogować jako Jan (sesja w stanie „kod odzyskiwania”).
        Assert.False(await host.Users.AdminResetPasswordAsync(admin.Id, TestHost.Password, jan.Id, "Od-admina-123"));
        var administratorSession = (await host.Users.ValidateCredentialsAsync("jan", "Od-admina-123"))!.SecurityStamp;

        // Nowe hasło musi być inne niż hasło od administratora, a bieżące - poprawne (limit prób wspólny z logowaniem); nic się wtedy nie zmienia.
        await Assert.ThrowsAsync<DomainException>(() => host.Users.RecoverDataAsync(jan.Id, code, "Od-admina-123", "Od-admina-123"));
        await Assert.ThrowsAsync<DomainException>(() => host.Users.RecoverDataAsync(jan.Id, code, "zle-haslo-123", "Tylko-Jan-zna-1"));
        await Assert.ThrowsAsync<DomainException>(() => host.Users.RecoverDataAsync(jan.Id, code, "Od-admina-123", "krotkie"));
        Assert.Equal(administratorSession, (await host.Users.GetAsync(jan.Id))!.SecurityStamp);

        var recovered = await host.Users.RecoverDataAsync(jan.Id, code, "Od-admina-123", "Tylko-Jan-zna-1");

        Assert.Equal(KeyOpenStatus.Recovered, recovered?.Keys.Status);
        Assert.Equal(SecretName, (await VisibleAsync(host, jan.Id)).Name);
        var newCode = keys.PeekPendingRecoveryCode(jan.Id); // nowy kod do pokazania (stary mógł zostać ujawniony)
        Assert.NotNull(newCode);
        Assert.NotEqual(code, newCode);
        // Nowy znacznik bezpieczeństwa - ciasteczko administratora zalogowanego jako Jan przestaje działać; przeglądarka Jana loguje się
        // ponownie kontem z wyniku (nowy znacznik i nowa sesja kluczy).
        Assert.NotEqual(administratorSession, recovered!.Value.User.SecurityStamp);
        Assert.Equal(recovered.Value.User.SecurityStamp, (await host.Users.GetAsync(jan.Id))!.SecurityStamp);
        var session = recovered.Value.Keys.Session!;
        Assert.True(await keys.ResumeSessionAsync(jan.Id, session.SessionId, session.SessionKey));

        // Hasło od administratora nie loguje i nie otwiera danych - otwiera je tylko nowe hasło Jana.
        Assert.Null(await host.Users.ValidateCredentialsAsync("jan", "Od-admina-123"));
        store.Lock(jan.Id);
        Assert.Equal(KeyOpenStatus.NeedsRecoveryCode, (await host.OpenKeysAsync(jan, "Od-admina-123")).Status);
        Assert.NotNull(await host.Users.ValidateCredentialsAsync("jan", "Tylko-Jan-zna-1"));
        Assert.Equal(KeyOpenStatus.Opened, (await host.OpenKeysAsync(jan, "Tylko-Jan-zna-1")).Status);
        Assert.Equal(SecretName, (await VisibleAsync(host, jan.Id)).Name);
    }

    [Fact]
    public async Task Pending_recovery_code_disappears_when_the_keys_are_locked_or_all_sessions_end()
    {
        using var host = new TestHost();
        var admin = await RegisterPlainAsync(host, "admin");
        var jan = await RegisterPlainAsync(host, "jan");
        var keys = host.Get<UserKeyService>();

        // Włączenie szyfrowania wydaje kod do pokazania - zamknięcie kluczy (wylogowanie, brak aktywności) usuwa go z pamięci od razu,
        // a nie dopiero po 30 minutach.
        await host.OpenKeysAsync(jan);
        var code = keys.PeekPendingRecoveryCode(jan.Id)!;
        host.Get<UserKeyStore>().Lock(jan.Id);
        Assert.Null(keys.PeekPendingRecoveryCode(jan.Id));

        // Koniec wszystkich sesji też - np. administrator blokuje konto, zanim nowy kod (po otwarciu danych kodem) został pokazany.
        Assert.False(await host.Users.AdminResetPasswordAsync(admin.Id, TestHost.Password, jan.Id, "Od-admina-123"));
        Assert.NotNull(await host.Users.RecoverDataAsync(jan.Id, code, "Od-admina-123", "Tylko-Jan-zna-1"));
        Assert.True(keys.HasPendingRecoveryCode(jan.Id));
        await host.Users.AdminSetActiveAsync(admin.Id, jan.Id, false);
        Assert.False(keys.HasPendingRecoveryCode(jan.Id));
    }

    [Fact]
    public async Task Demo_account_is_not_encrypted_and_the_user_keys_survive_a_backup_restored_in_a_new_installation()
    {
        using var source = new TestHost();
        var admin = await RegisterPlainAsync(source, "admin");
        await source.Get<DemoAccountService>().SetEnabledAsync(admin.Id, true);
        var demo = await source.Get<IUserRepository>().GetByUserNameAsync(DemoAccountService.UserName);
        Assert.Equal(KeyOpenStatus.NotUsed, (await source.OpenKeysAsync(demo!, DemoAccountService.Password)).Status);

        var jan = await RegisterPlainAsync(source, "jan");
        await source.Users.UpdateProfileAsync(jan.Id, "Jan Kowalski", "jan@example.com", "auto");
        var meter = await AddMeterAsync(source, jan.Id);
        await source.OpenKeysAsync(jan);
        await source.Get<UserKeyService>().SetEmergencyAccessAsync(jan.Id, true, TestHost.Password);
        using var file = new MemoryStream();
        Assert.Empty((await source.Backups.CreateAsync(admin.Id, BackupPassword, BackupPassword, file)).Warnings);

        // Nowa instalacja: inny klucz serwera i inny sekret do kluczy - wszystko potrzebne przychodzi z kopii.
        using var target = new TestHost();
        file.Position = 0;
        await target.Backups.RestoreAsync(null, file, BackupPassword);
        var restored = (await target.Get<IUserRepository>().GetByUserNameAsync("jan"))!;
        Assert.Equal(("Jan Kowalski", "jan@example.com"), (restored.DisplayName, restored.Email)); // klucz serwera z kopii
        Assert.True(SealedValue.IsSealed((await StoredAsync(target, meter.Id)).Meter.Sealed)); // w bazie dalej szyfrogram
        Assert.Equal(string.Empty, (await VisibleAsync(target, jan.Id)).Name); // bez logowania - zamknięte

        Assert.Equal(KeyOpenStatus.Opened, (await target.OpenKeysAsync(restored)).Status);
        Assert.Equal((SecretName, 1234.56m, "pod schodami"), await VisibleAsync(target, jan.Id));
        var targetAdmin = (await target.Get<IUserRepository>().GetByUserNameAsync("admin"))!;
        Assert.True(await target.Users.AdminResetPasswordAsync(targetAdmin.Id, TestHost.Password, jan.Id, "Po-przywroceniu-1")); // klucz awaryjny z kopii działa
    }
}
