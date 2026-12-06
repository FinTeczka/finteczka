using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Security;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Portfolio;
using FinTeczka.Domain.RedFolder;
using FinTeczka.Domain.Settings;
using FinTeczka.Domain.Valuation;
using FinTeczka.Infrastructure.Persistence.EfCore;
using Microsoft.EntityFrameworkCore;

namespace FinTeczka.Application.Tests.Security;

/// <summary>
/// „Zacznij od nowa” - użytkownik bez kodu odzyskiwania po resecie hasła: dane zaszyfrowane utraconymi kluczami znikają, jawne zostają i dostają
/// nowe klucze, udostępnienia odnawiają się w obie strony, a osoby z czerwonej teczki czekają na ponowne odpowiedzi. Gdy dane mogą wrócić - odmowa.
/// </summary>
public sealed class StartOverTests
{
    private const string NewPassword = "Od-admina-123";
    private static readonly RedFolderRecipientInput Anna =
        new("Anna", "anna@example.com", "Jak miał na imię pies?", "W jakim mieście był ślub?", "Ulubiony kolor babci?", "Burek", "Kraków", "zielony");

    private static async Task<int> StoredCountAsync<T>(TestHost host, Func<IQueryable<T>, Task<int>> count) where T : class
    {
        await using var db = await host.Get<IDbContextFactory<FinTeczkaDbContext>>().CreateDbContextAsync();
        db.RawSealing = true;
        return await count(db.Set<T>().AsNoTracking());
    }

    [Fact]
    public async Task Starting_over_discards_only_data_sealed_with_the_lost_keys_and_renews_keys_shares_and_the_recovery_code()
    {
        using var host = new TestHost();
        var admin = await host.Users.RegisterAsync("admin", "Admin", TestHost.Password); // pierwszy zarejestrowany - administrator
        var jan = await host.Users.RegisterAsync("jan", "Jan", TestHost.Password);
        var ewa = await host.Users.RegisterAsync("ewa", "Ewa", TestHost.Password);
        await host.OpenKeysAsync(jan);
        await host.OpenKeysAsync(ewa);
        var account = await host.CreateAccountAsync(jan.Id, "XTB");
        await host.DepositAsync(jan.Id, account, 10_000m, new DateTime(2025, 9, 1));
        await host.RedFolder.SaveAsync(jan.Id, new RedFolderEntry { Category = RedFolderCategory.Insurance, Title = "Polisa na życie" });
        await host.Settings.SetExpensePlanAsync(jan.Id, new ExpensePlan(2024, 5_000m), 2025);
        // Ustawienie kluczem serwera (plan powiadomień czyta zadanie w tle) - nie przepada razem z kluczami Jana.
        await host.Settings.SetUserSettingAsync(jan.Id, FinTeczka.Domain.Settings.SettingKeys.NotifySettings, "{\"Email\":true}");
        await host.Alerts.SaveRecipientAsync(jan.Id, null, Anna);
        await host.CreateAccountAsync(ewa.Id, "Konto Ewy");
        await host.Shares.ShareAsync(jan.Id, "ewa", includeRedFolder: false);
        await host.Shares.ShareAsync(ewa.Id, "jan", includeRedFolder: false);

        // Wiersz obszaru, którego klucze Jana jeszcze nie zaszyfrowały (jak obszar dodany w nowszej wersji) - jest czytelny, więc zostaje.
        var instrument = await host.AddInstrumentAsync("PKN.WA", 60m, "PLN", exchange: "WSE");
        await using (var db = await host.Get<IDbContextFactory<FinTeczkaDbContext>>().CreateDbContextAsync())
        {
            db.RawSealing = true;
            db.TargetPriceAssumptions.Add(new TargetPriceAssumption { UserId = jan.Id, InstrumentId = instrument.Id, Eps = 7.5m });
            await db.SaveChangesAsync();
        }

        // Reset hasła przez administratora bez klucza awaryjnego - dane czekają na kod odzyskiwania, którego Jan nie ma.
        Assert.False(await host.Users.AdminResetPasswordAsync(admin.Id, TestHost.Password, jan.Id, NewPassword));
        Assert.Equal(KeyOpenStatus.NeedsRecoveryCode, (await host.OpenKeysAsync(jan, NewPassword)).Status);
        var keyRepository = host.Get<IUserKeyRepository>();
        var oldKeys = (await keyRepository.GetAreaKeysAsync(jan.Id)).Select(k => k.Id).ToHashSet();
        var keys = host.Get<UserKeyService>();

        var result = await keys.StartOverAsync(jan, NewPassword);

        Assert.Equal(KeyOpenStatus.Enabled, result.Status);
        Assert.NotNull(result.Session);
        Assert.True(keys.IsUnlocked(jan.Id));
        Assert.True(keys.HasPendingRecoveryCode(jan.Id)); // nowy kod do pokazania i zapisania
        Assert.DoesNotContain(await keyRepository.GetAreaKeysAsync(jan.Id), k => oldKeys.Contains(k.Id));

        // Dane zaszyfrowane utraconymi kluczami zniknęły; jawne założenie zostało i ma już nowy klucz.
        Assert.Empty(await host.Get<IBrokerAccountRepository>().GetByOwnerAsync(jan.Id));
        Assert.Equal(0, await StoredCountAsync<Domain.Transactions.Transaction>(host, q => q.CountAsync(t => t.OwnerUserId == jan.Id)));
        Assert.Empty(await host.RedFolder.GetEntriesAsync(jan.Id, jan.Id));
        Assert.Null(await host.Settings.GetExpensePlanAsync(jan.Id));
        Assert.Equal("{\"Email\":true}", await host.Settings.GetUserSettingAsync(jan.Id, FinTeczka.Domain.Settings.SettingKeys.NotifySettings));
        Assert.Equal(7.5m, (await host.Get<IValuationRepository>().GetAssumptionAsync(jan.Id, instrument.Id))!.Eps);
        Assert.Equal(1, await StoredCountAsync<TargetPriceAssumption>(host, q => q.CountAsync(a => a.UserId == jan.Id && a.Sealed != null)));
        Assert.Equal(KeyOpenStatus.Opened, (await host.OpenKeysAsync(jan, NewPassword)).Status); // nowe hasło otwiera nowe klucze

        // Czerwona teczka: Anna została, ale jej odpowiedzi przepadły z kluczem teczki - trzeba je wpisać ponownie.
        var anna = Assert.Single((await host.Alerts.GetAsync(jan.Id)).Recipients);
        Assert.True(anna.AnswersNeeded);
        await Assert.ThrowsAsync<DomainException>(() => host.Alerts.SaveRecipientAsync(jan.Id, anna.Id, Anna with { Answer1 = "", Answer2 = "", Answer3 = "" }));
        await host.Alerts.SaveRecipientAsync(jan.Id, anna.Id, Anna);
        Assert.False(Assert.Single((await host.Alerts.GetAsync(jan.Id)).Recipients).AnswersNeeded);

        // Udostępnienia w obie strony działają z nowymi kluczami, także pod nieobecność drugiej strony.
        await host.CreateAccountAsync(jan.Id, "Nowe konto");
        var store = host.Get<UserKeyStore>();
        store.Lock(jan.Id);
        Assert.Equal("Nowe konto", Assert.Single(await host.Access.GetVisibleAccountsAsync(ewa.Id, jan.Id)).Name);
        await host.OpenKeysAsync(jan, NewPassword);
        store.Lock(ewa.Id);
        Assert.Equal("Konto Ewy", Assert.Single(await host.Access.GetVisibleAccountsAsync(jan.Id, ewa.Id)).Name);
    }

    [Fact]
    public async Task Starting_over_is_refused_while_the_data_can_still_be_opened()
    {
        using var host = new TestHost();
        var admin = await host.Users.RegisterAsync("admin", "Admin", TestHost.Password);
        var jan = await host.Users.RegisterAsync("jan", "Jan", TestHost.Password);
        await host.OpenKeysAsync(jan);
        await host.RedFolder.SaveAsync(jan.Id, new RedFolderEntry { Category = RedFolderCategory.Insurance, Title = "Polisa na życie" });
        var keys = host.Get<UserKeyService>();
        var store = host.Get<UserKeyStore>();

        // Klucze otwarte albo hasło je otwiera - nie ma czego zaczynać od nowa.
        await Assert.ThrowsAsync<DomainException>(() => keys.StartOverAsync(jan, TestHost.Password));
        store.Lock(jan.Id);
        await Assert.ThrowsAsync<DomainException>(() => keys.StartOverAsync(jan, TestHost.Password));

        // Klucz awaryjny otworzy dane, choć zawinięcia hasłem nie ma.
        await host.OpenKeysAsync(jan);
        await keys.SetEmergencyAccessAsync(jan.Id, true, TestHost.Password);
        var keyRepository = host.Get<IUserKeyRepository>();
        var keySet = (await keyRepository.GetKeySetAsync(jan.Id))!;
        keySet.PasswordWrap = null;
        await keyRepository.SaveKeySetAsync(keySet);
        store.Lock(jan.Id);
        await Assert.ThrowsAsync<DomainException>(() => keys.StartOverAsync(jan, TestHost.Password));
        Assert.Equal(KeyOpenStatus.Opened, (await host.OpenKeysAsync(jan)).Status);

        // Zamknięty sejf kluczy serwera (sekret nieczytelny) - dane wrócą po jego otwarciu, więc nic nie jest usuwane.
        await keys.SetEmergencyAccessAsync(jan.Id, false, null);
        Assert.False(await host.Users.AdminResetPasswordAsync(admin.Id, TestHost.Password, jan.Id, NewPassword));
        await host.Get<ISettingsRepository>().SetAsync(SettingKeys.UserKeyPepper, "nieczytelny");
        await Assert.ThrowsAsync<DomainException>(() => keys.StartOverAsync(jan, NewPassword));
        Assert.Equal(1, await StoredCountAsync<RedFolderEntry>(host, q => q.CountAsync(e => e.OwnerUserId == jan.Id && e.Sealed != null)));
        Assert.NotNull(await keyRepository.GetKeySetAsync(jan.Id));
    }
}
