using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Import;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.RedFolder;
using FinTeczka.Domain.Transactions;
using FinTeczka.Domain.Users;
using FinTeczka.Infrastructure.Demo;
using FinTeczka.Infrastructure.Persistence.EfCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinTeczka.Application.Tests;

public class DemoAccountTests
{
    private static async Task<(TestHost Host, Guid AdminId, Guid DemoId)> EnabledAsync()
    {
        var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        await host.Get<DemoAccountService>().SetEnabledAsync(admin.Id, true);
        var demo = (await host.Users.GetAllAsync()).Single(u => u.IsDemo);
        return (host, admin.Id, demo.Id);
    }

    [Fact]
    public async Task Administrator_enables_demo_with_fictional_data_and_disabling_blocks_the_login()
    {
        var (host, adminId, demoId) = await EnabledAsync();
        using var disposeHost = host;
        var demoService = host.Get<DemoAccountService>();

        var demo = (await host.Users.GetAsync(demoId))!;
        Assert.Equal(("demo", false, true), (demo.UserName, demo.IsAdmin, demo.IsActive));
        Assert.True(await demoService.IsEnabledAsync());
        Assert.NotNull(await host.Users.ValidateCredentialsAsync("demo", "demo")); // stałe hasło, krótsze niż wymagane od zwykłych kont
        var snapshot = await host.Portfolio.GetSnapshotAsync(demoId, demoId);
        Assert.True(snapshot.Accounts.Count >= 4); // XTB, IBKR, mBank i obligacje skarbowe
        Assert.NotEmpty(snapshot.Holdings);
        Assert.NotEmpty(await host.RedFolder.GetEntriesAsync(demoId, demoId));

        var stamp = demo.SecurityStamp;
        await demoService.SetEnabledAsync(adminId, false);
        Assert.Null(await host.Users.ValidateCredentialsAsync("demo", "demo"));
        Assert.NotEqual(stamp, (await host.Users.GetAsync(demoId))!.SecurityStamp); // otwarte sesje demo się kończą

        // Ponowne włączenie nie tworzy drugiego konta ani drugiego zestawu danych.
        await demoService.SetEnabledAsync(adminId, true);
        Assert.Single(await host.Users.GetAllAsync(), u => u.IsDemo);
        Assert.Equal(snapshot.Accounts.Count, (await host.Portfolio.GetSnapshotAsync(demoId, demoId)).Accounts.Count);
        Assert.NotNull(await host.Users.ValidateCredentialsAsync("demo", "demo"));
    }

    [Fact]
    public async Task Portfolio_is_never_shared_with_the_demo_account_whose_password_is_public()
    {
        var (host, adminId, demoId) = await EnabledAsync();
        using var disposeHost = host;

        var refused = await Assert.ThrowsAsync<DomainException>(() => host.Shares.ShareAsync(adminId, "demo", includeRedFolder: true));
        Assert.Contains("demonstracyjnego", refused.Message, StringComparison.Ordinal);

        // Udostępnienie zapisane wcześniej (przed tą blokadą) - konto demo i tak go nie widzi.
        await host.Get<IShareRepository>().AddAsync(new Domain.Users.PortfolioShare { OwnerUserId = adminId, GranteeUserId = demoId, IncludeRedFolder = true });
        Assert.Empty(await host.Access.GetSharedWithMeAsync(demoId));
        Assert.False(await host.Access.CanViewRedFolderAsync(demoId, adminId));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Portfolio.GetSnapshotAsync(demoId, adminId));
    }

    [Fact]
    public async Task Demo_account_is_read_only_everywhere_but_can_view_and_switch_the_theme()
    {
        var (host, _, demoId) = await EnabledAsync();
        using var disposeHost = host;
        var account = (await host.Access.GetOwnAccountsAsync(demoId)).First(a => a.CashAccounts.Any(c => c.Currency == "PLN"));
        var tx = (await host.Transactions.GetAsync(demoId, demoId, null))[0];
        var instrument = await host.AddInstrumentAsync("PKN.WA", 60m, "PLN", exchange: "WSE");

        Task Denied(Func<Task> action) => Assert.ThrowsAsync<AccessDeniedException>(action);
        await Denied(() => host.DepositAsync(demoId, account, 1m, new DateTime(2025, 9, 1)));
        await Denied(() => host.Transactions.DeleteAsync(demoId, tx.Transaction.Id));
        await Denied(() => host.Accounts.CreateAsync(demoId, new AccountInput { Name = "Nowe" }));
        await Denied(() => host.Accounts.SetArchivedAsync(demoId, account.Id, true));
        await Denied(() => host.RedFolder.SaveAsync(demoId, new RedFolderEntry { Title = "Wpis", Category = RedFolderCategory.Other }));
        await Denied(() => host.Shares.ShareAsync(demoId, "admin", false));
        await Denied(() => host.Get<WatchlistService>().SetAsync(demoId, instrument.Id, true));
        await Denied(() => host.Instruments.CreateManualAsync(demoId, new InstrumentInput { Symbol = "XYZ", Name = "Xyz", Currency = "PLN" }));
        await Denied(() => host.Users.ChangePasswordAsync(demoId, "demo", "Nowe-Haslo-123"));
        await Denied(() => host.Users.UpdateProfileAsync(demoId, "Ktoś", null, "dark"));
        await Denied(() => host.Settings.SetExpensePlanAsync(demoId, new Domain.Portfolio.ExpensePlan(2025, 5000m), 2025));
        // Import z mapowaniem „Utwórz nowe konto” - bez blokady zapisywał konta, operacje i walory do bazy głównej.
        var parsed = new ImportParseResult { Source = "test" };
        parsed.Accounts.Add(new ImportedBrokerAccount("a", "Nowe", BrokerKind.Other, "PLN", [new ImportedCashAccount("a-pln", "PLN", "PLN")], []));
        parsed.Transactions.Add(new ImportedTransaction
        {
            ExternalId = "demo:1", Type = TransactionType.Deposit, Date = new DateTime(2025, 9, 1), CashKey = "a-pln", GrossAmount = 100m, Currency = "PLN",
        });
        await Denied(() => host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = demoId, FileName = "x.csv", Parsed = parsed }));

        await host.Users.SetThemeAsync(demoId, "dark"); // wygląd - nie dane
        Assert.Equal("dark", (await host.Users.GetAsync(demoId))!.Theme);
        Assert.NotEmpty(await host.Transactions.GetAsync(demoId, demoId, null));
    }

    [Fact]
    public async Task Demo_account_never_becomes_administrator_and_regular_users_cannot_enable_it()
    {
        var (host, adminId, demoId) = await EnabledAsync();
        using var disposeHost = host;
        var jan = await host.RegisterAsync("jan");

        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Get<DemoAccountService>().SetEnabledAsync(jan.Id, false));
        await Assert.ThrowsAsync<DomainException>(() => host.Users.AdminSetAdminAsync(adminId, TestHost.Password, demoId, true));
        await Assert.ThrowsAsync<DomainException>(() => host.Users.AdminResetPasswordAsync(adminId, TestHost.Password, demoId, "Inne-Haslo-123"));
        await Assert.ThrowsAsync<DomainException>(() => host.Users.AdminSetActiveAsync(adminId, demoId, false));
        await Assert.ThrowsAsync<DomainException>(() => host.Users.RegisterAsync("demo", "Demo 2", TestHost.Password));
        Assert.False((await host.Users.GetAsync(demoId))!.IsAdmin);
    }

    [Fact]
    public async Task Development_turns_the_old_demo_administrator_into_the_demo_account_and_the_next_user_becomes_administrator()
    {
        using var host = new TestHost();
        var old = await host.Users.RegisterAsync("demo", "Jan Demo", "demodemo"); // dawny seeder: pierwszy użytkownik = administrator
        await host.Settings.SetRegistrationEnabledAsync(old.Id, false);
        Assert.True(old.IsAdmin);
        var withData = await host.CreateAccountAsync(old.Id, "XTB (demo)");
        await host.DepositAsync(old.Id, withData, 1000m, new DateTime(2025, 9, 1));
        await host.CreateAccountAsync(old.Id, "XTB (test importu)"); // puste - demo tylko do podglądu nie usunie go później
        var target = await host.CreateAccountAsync(old.Id, "Cel przelewu");
        await host.Transactions.CreateAsync(old.Id, new TransactionInput
        {
            Type = TransactionType.CashTransfer,
            BrokerAccountId = withData.Id,
            CashAccountId = withData.CashAccounts[0].Id,
            CounterCashAccountId = target.CashAccounts[0].Id,
            GrossAmount = 100m,
            Date = new DateTime(2025, 9, 2),
        });

        await host.Get<DemoAccountService>().EnsureForDevelopmentAsync();

        // Puste konto znika; konto, które ma operacje tylko jako strona przelewu, zostaje.
        Assert.Equal(["Cel przelewu", "XTB (demo)"], (await host.Access.GetOwnAccountsAsync(old.Id)).Select(a => a.Name).Order());

        var demo = (await host.Users.GetAsync(old.Id))!;
        Assert.Equal((true, false), (demo.IsDemo, demo.IsAdmin));
        Assert.NotNull(await host.Users.ValidateCredentialsAsync("demo", "demo"));
        Assert.Null(await host.Users.ValidateCredentialsAsync("demo", "demodemo"));

        // Nikt nie jest administratorem - rejestracja działa mimo wyłączenia i pierwsze konto przejmuje rolę.
        Assert.True(await host.Users.NeedsAdminAsync());
        Assert.True(await host.Users.CanRegisterAsync());
        var first = await host.RegisterAsync("piotr");
        Assert.True(first.IsAdmin);
        Assert.False(await host.Users.CanRegisterAsync()); // jest administrator, a rejestracja wyłączona
        await Assert.ThrowsAsync<DomainException>(() => host.RegisterAsync("ola"));
    }

    [Fact]
    public async Task Enabling_demo_does_not_take_over_a_regular_account_named_demo()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var regular = await host.Users.RegisterAsync("demo", "Zwykły Demo", TestHost.Password);

        var ex = await Assert.ThrowsAsync<DomainException>(() => host.Get<DemoAccountService>().SetEnabledAsync(admin.Id, true));

        Assert.Contains("zwykłego konta", ex.Message, StringComparison.Ordinal);
        Assert.False((await host.Users.GetAsync(regular.Id))!.IsDemo);
        Assert.False(await host.Get<DemoAccountService>().IsEnabledAsync());
    }

    [Fact]
    public async Task Demo_account_is_populated_with_taxes_expenses_net_worth_goals_and_red_folder()
    {
        var (host, _, demoId) = await EnabledAsync();
        using var disposeHost = host;
        var today = host.Get<IAppClock>().Today;

        // Transakcje: zrealizowane sprzedaże i dywidendy zagraniczne w poprzednim i bieżącym roku, strata z lat ubiegłych oraz IKE/IKZE.
        var allTx = await host.Transactions.GetAsync(demoId, demoId, null);
        Assert.Contains(allTx, t => t.Transaction.Type == TransactionType.Sell && t.Transaction.Date.Year == today.Year - 1);
        Assert.Contains(allTx, t => t.Transaction.Type == TransactionType.Sell && t.Transaction.Date.Year == today.Year);
        Assert.Contains(allTx, t => t.Transaction.Type == TransactionType.Dividend && t.Transaction.Date.Year == today.Year && t.Transaction.Currency != "PLN");
        Assert.NotEmpty(await host.Get<ITaxLossRepository>().GetByOwnerAsync(demoId));
        var accounts = await host.Access.GetOwnAccountsAsync(demoId);
        Assert.Contains(accounts, a => a.Wrapper == AccountWrapper.Ike);
        Assert.Contains(accounts, a => a.Wrapper == AccountWrapper.Ikze);

        // Wydatki: 3 konta bankowe, aktywne lokaty, historia operacji i miesięczne podsumowania.
        var bank = host.Get<BankService>();
        Assert.Equal(3, (await bank.GetAccountsAsync(demoId)).Count);
        Assert.Equal(2, (await bank.GetDepositsAsync(demoId)).Count);
        var bankTx = await bank.GetTransactionsAsync(demoId);
        Assert.True(bankTx.Count >= 200);
        Assert.Contains(bankTx, t => t.Kind == Domain.Budget.BankTransactionKind.Transfer);
        Assert.Contains(bankTx, t => t.Kind == Domain.Budget.BankTransactionKind.Refund && t.RefundOfId is not null);
        Assert.Contains(bankTx, t => t.CoveredAmount > 0);
        var summary = await bank.GetSummaryAsync(demoId);
        Assert.True(summary.Months.Count >= 12);

        // Majątek, cele, wskaźniki i czerwona teczka.
        var wealth = await host.Get<NetWorthService>().GetAsync(demoId);
        Assert.Equal(3, wealth.Bank.Count);
        Assert.Equal(2, wealth.Estates.Count);
        var loan = Assert.Single(wealth.Loans);
        Assert.NotNull(loan.EstateName);
        Assert.True(loan.Balance > 0);

        var goals = await host.Get<GoalsService>().GetAsync(demoId);
        Assert.Equal(3, goals.Goals.Count);
        Assert.NotNull(await host.Settings.GetExpensePlanAsync(demoId));
        Assert.NotEmpty(await host.Settings.GetTargetAllocationAsync(demoId));
        Assert.True((await host.RedFolder.GetEntriesAsync(demoId, demoId)).Count >= 8);
    }

    /// <summary>
    /// Subskrypcje w teczce demo to tylko prawdziwe stałe obciążenia: zakupy i paliwo co miesiąc w zmiennych kwotach (zbliżona kwota wraca
    /// co kilka miesięcy), wyjazd wakacyjny i prezenty co roku nimi nie są - bez względu na dzień, w którym dane powstają.
    /// </summary>
    [Theory]
    [InlineData(2025, 10, 15, false)]
    [InlineData(2026, 5, 25, true)] // polisa samochodu rok po roku - to stałe obciążenie
    [InlineData(2026, 7, 25, false)] // wakacje rok po roku
    [InlineData(2026, 12, 20, false)] // prezenty rok po roku
    public async Task Demo_red_folder_lists_only_real_recurring_charges(int year, int month, int day, bool carPolicy)
    {
        using var host = new TestHost();
        host.Time.SetUtcNow(new DateTimeOffset(year, month, day, 10, 0, 0, TimeSpan.Zero));
        var admin = await host.RegisterAsync("admin");
        await host.Get<DemoAccountService>().SetEnabledAsync(admin.Id, true);
        var demoId = (await host.Users.GetAllAsync()).Single(u => u.IsDemo).Id;

        // Wykrywanie na operacjach konta demo: tylko abonamenty i opłaty stałe.
        var detected = Domain.Budget.RecurringChargeDetector.Detect(await host.Bank.GetTransactionsAsync(demoId), host.Get<IAppClock>().Today);
        string[] expected = ["Gmina Piaseczno", "Klub Sportowy", "Orange Polska", "Play", "Streaming / Cloud", .. carPolicy ? ["PZU"] : Array.Empty<string>()];
        Assert.Equal(expected.Order(StringComparer.Ordinal), detected.Select(c => c.Name.Split(" - ")[0]).Order(StringComparer.Ordinal));

        // Teczka pokazuje listę konta demo z Wydatków: wykryte obciążenia, rachunki powiązane z odbiorcą i usługę wpisaną ręcznie.
        var report = await host.RedFolder.BuildReportAsync(demoId, demoId);
        string[] listed = [.. expected, "Gaz", "Prąd", "Woda i ścieki", "Prenumerata tygodnika"];
        Assert.Equal(listed.Order(StringComparer.Ordinal), report.RecurringCharges.Select(c => c.Name.Split(" - ")[0]).Order(StringComparer.Ordinal));

        // Lista demo obejmuje wszystko, co program widzi w operacjach - konto tylko do odczytu nie zgasiłoby znacznika „spoza listy” w menu.
        Assert.Equal(0, await host.Get<RecurringChargeService>().CountNewDetectedAsync(demoId));
        Assert.DoesNotContain(await host.Get<MenuAttentionService>().GetAsync(demoId, demoId, refresh: true), m => m.Reason.StartsWith("Stałe obciążenia", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Demo_usage_counter_tracks_logins_and_page_views_for_admin_only_and_can_be_reset()
    {
        var (host, adminId, _) = await EnabledAsync();
        using var disposeHost = host;
        var jan = await host.RegisterAsync("jan");
        var demoService = host.Get<DemoAccountService>();

        demoService.RecordLoginPageView();
        demoService.RecordLoginPageView();
        demoService.RecordLogin();

        // Zdarzenia liczą się w pamięci (ekran logowania nie czeka na bazę) - licznik pokazuje je od razu, a zapis jest zbiorczy.
        Assert.Null(await host.Get<ISettingsRepository>().GetAsync(Domain.Settings.SettingKeys.DemoUsageStats));
        var stats = await demoService.GetUsageStatsAsync(adminId);
        Assert.Equal(1, stats.TotalLogins);
        Assert.Equal(1, stats.TodayLogins);
        Assert.Equal(1, stats.Last7DaysLogins);
        Assert.Equal(1, stats.Last30DaysLogins);
        Assert.Equal(2, stats.TotalLoginPageViews);
        Assert.Equal(2, stats.TodayLoginPageViews);
        Assert.NotNull(stats.LastLoginAtUtc);

        await Assert.ThrowsAsync<AccessDeniedException>(() => demoService.GetUsageStatsAsync(jan.Id));
        await Assert.ThrowsAsync<AccessDeniedException>(() => demoService.ResetUsageStatsAsync(jan.Id));

        // Po zapisie zbiorczym licznik się nie dubluje, a kolejne zdarzenia dochodzą do zapisanych.
        await host.Get<DemoUsageTracker>().FlushAsync();
        Assert.Contains("\"TotalLoginPageViews\":2", await host.Get<ISettingsRepository>().GetAsync(Domain.Settings.SettingKeys.DemoUsageStats), StringComparison.Ordinal);
        demoService.RecordLogin();
        var afterFlush = await demoService.GetUsageStatsAsync(adminId);
        Assert.Equal((2, 2, 2), (afterFlush.TotalLogins, afterFlush.TodayLogins, afterFlush.TotalLoginPageViews));

        await demoService.ResetUsageStatsAsync(adminId);
        var cleared = await demoService.GetUsageStatsAsync(adminId);
        Assert.Equal((0, 0, 0, 0), (cleared.TotalLogins, cleared.TodayLogins, cleared.TotalLoginPageViews, cleared.TodayLoginPageViews));
        Assert.Null(cleared.LastLoginAtUtc);
    }

    [Fact]
    public async Task Stale_demo_data_is_created_anew_at_night_and_the_old_account_disappears_with_all_its_rows()
    {
        var (host, adminId, demoId) = await EnabledAsync();
        using var disposeHost = host;
        var demoService = host.Get<DemoAccountService>();
        var adminAccount = await host.CreateAccountAsync(adminId, "Konto administratora");
        await host.DepositAsync(adminId, adminAccount, 1000m, new DateTime(2025, 10, 1));
        await host.Users.SetThemeAsync(demoId, "dark");
        var adminRows = await RowsOfAsync(host, adminId);
        Assert.True(await RowsOfAsync(host, demoId) > 300);

        // Świeże dane zostają; nieaktualne poza nocą też - podmiana konta kończy otwarte sesje demo.
        Assert.False(await demoService.RefreshStaleDataAsync(quietHours: true));
        host.Time.Advance(DemoAccountService.DataLifetime);
        Assert.False(await demoService.RefreshStaleDataAsync(quietHours: false));

        Assert.True(await demoService.RefreshStaleDataAsync(quietHours: true));

        var demo = Assert.Single(await host.Users.GetAllAsync(), DemoAccountService.IsDemoOwned);
        Assert.NotEqual(demoId, demo.Id);
        Assert.Equal(("demo", true, false, true, "dark"), (demo.UserName, demo.IsDemo, demo.IsAdmin, demo.IsActive, demo.Theme));
        Assert.NotNull(await host.Users.ValidateCredentialsAsync("demo", "demo"));
        Assert.Null(await host.Users.GetAsync(demoId));
        Assert.Equal(0, await RowsOfAsync(host, demoId));
        Assert.Equal(adminRows, await RowsOfAsync(host, adminId)); // dane innych użytkowników nietknięte

        // Nowe dane liczą się od dnia odświeżenia: operacje bankowe sięgają dzisiejszego miesiąca, lokaty trwają.
        var today = host.Get<IAppClock>().Today;
        var bank = host.Get<BankService>();
        Assert.Contains(await bank.GetTransactionsAsync(demo.Id), t => t.Date > today.AddDays(-DemoAccountService.DataLifetime.Days));
        Assert.All(await bank.GetDepositsAsync(demo.Id), d => Assert.True(d.EndDate > today));
        Assert.False(await demoService.RefreshStaleDataAsync(quietHours: true));

        // Serwer wyłączany na noc: dane starsze niż dwa okresy są odświeżane o dowolnej porze; wyłączonego konta demo się nie odświeża.
        host.Time.Advance(DemoAccountService.DataLifetime * 2);
        await demoService.SetEnabledAsync(adminId, false);
        Assert.False(await demoService.RefreshStaleDataAsync(quietHours: false));
        await demoService.SetEnabledAsync(adminId, true); // włączenie po przerwie od razu zakłada dane od nowa
        var afterBreak = (await host.Users.GetAllAsync()).Single(u => u.IsDemo);
        Assert.NotEqual(demo.Id, afterBreak.Id);

        // Podmiana przerwana zatrzymaniem programu (stare konto usunięte, nowe jeszcze bez loginu demo): kolejny przebieg zakłada konto
        // od nowa i sprząta konto robocze.
        await host.Get<IDemoDataRemover>().RemoveAsync(afterBreak.Id);
        await host.Get<IUserRepository>().AddAsync(new User { UserName = DemoAccountService.PendingUserPrefix + "przerwane", DisplayName = "Jan Demo", PasswordHash = "x" });
        Assert.True(await demoService.RefreshStaleDataAsync(quietHours: false));
        Assert.Equal("demo", Assert.Single(await host.Users.GetAllAsync(), DemoAccountService.IsDemoOwned).UserName);
        Assert.NotNull(await host.Users.ValidateCredentialsAsync("demo", "demo"));
    }

    [Fact]
    public async Task Demo_data_made_by_an_older_version_of_the_program_is_created_anew_at_once_after_the_update()
    {
        var (host, adminId, demoId) = await EnabledAsync();
        using var disposeHost = host;
        var demoService = host.Get<DemoAccountService>();
        var settings = host.Get<ISettingsRepository>();
        var version = host.Get<IDemoDataSeeder>().DataVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(version, await settings.GetAsync(Domain.Settings.SettingKeys.DemoDataVersion));
        Assert.False(await demoService.RefreshStaleDataAsync(quietHours: false));

        // Konto założone wczoraj starszą wersją programu (inny zestaw danych): nie czeka tygodnia ani nocy.
        await settings.SetAsync(Domain.Settings.SettingKeys.DemoDataVersion, "1");
        host.Time.Advance(TimeSpan.FromDays(1));
        Assert.True(await demoService.RefreshStaleDataAsync(quietHours: false));

        var refreshed = (await host.Users.GetAllAsync()).Single(u => u.IsDemo);
        Assert.NotEqual(demoId, refreshed.Id);
        Assert.Equal(version, await settings.GetAsync(Domain.Settings.SettingKeys.DemoDataVersion));
        Assert.False(await demoService.RefreshStaleDataAsync(quietHours: false));

        // Konto sprzed zapisywania wersji (brak znacznika) też jest odświeżane od razu.
        await host.Get<IDbContextFactory<FinTeczkaDbContext>>().CreateDbContext().Settings
            .Where(x => x.Key == Domain.Settings.SettingKeys.DemoDataVersion).ExecuteDeleteAsync();
        Assert.True(await demoService.RefreshStaleDataAsync(quietHours: false));
        Assert.Equal(host.Get<IAppClock>().UtcNow, await demoService.GetDataCreatedAtAsync(adminId));
    }

    [Fact]
    public async Task Administrator_can_create_the_demo_data_anew_on_demand()
    {
        var (host, adminId, demoId) = await EnabledAsync();
        using var disposeHost = host;
        var demoService = host.Get<DemoAccountService>();
        var jan = await host.RegisterAsync("jan");

        await Assert.ThrowsAsync<AccessDeniedException>(() => demoService.RefreshDataNowAsync(jan.Id));
        await Assert.ThrowsAsync<AccessDeniedException>(() => demoService.GetDataCreatedAtAsync(jan.Id));
        await Assert.ThrowsAsync<AccessDeniedException>(() => demoService.RefreshDataNowAsync(demoId));

        await demoService.RefreshDataNowAsync(adminId); // świeże dane, środek dnia - na żądanie bez warunków

        var demo = (await host.Users.GetAllAsync()).Single(u => u.IsDemo);
        Assert.NotEqual(demoId, demo.Id);
        Assert.Equal(0, await RowsOfAsync(host, demoId));
        Assert.Equal(3, (await host.Get<BankService>().GetAccountsAsync(demo.Id)).Count);

        await demoService.SetEnabledAsync(adminId, false);
        var refused = await Assert.ThrowsAsync<DomainException>(() => demoService.RefreshDataNowAsync(adminId));
        Assert.Contains("wyłączone", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Demo_data_from_the_previous_year_is_created_anew_so_the_current_year_is_not_empty()
    {
        var (host, _, demoId) = await EnabledAsync(); // zegar testów: 15.10.2025
        using var disposeHost = host;
        host.Time.SetUtcNow(new DateTimeOffset(2025, 12, 30, 12, 0, 0, TimeSpan.Zero));
        Assert.True(await host.Get<DemoAccountService>().RefreshStaleDataAsync(quietHours: true));
        var december = (await host.Users.GetAllAsync()).Single(u => u.IsDemo).Id;

        // Trzy dni później jest nowy rok: dane sprzed tygodnia nie są jeszcze stare, ale „bieżący rok” byłby pusty.
        host.Time.SetUtcNow(new DateTimeOffset(2026, 1, 2, 2, 30, 0, TimeSpan.Zero));
        Assert.True(await host.Get<DemoAccountService>().RefreshStaleDataAsync(quietHours: true));

        var january = (await host.Users.GetAllAsync()).Single(u => u.IsDemo).Id;
        Assert.NotEqual(december, january);
        Assert.Contains(await host.Transactions.GetAsync(january, january, null), t => t.Transaction.Type == TransactionType.Sell && t.Transaction.Date.Year == 2026);
        Assert.Equal(0, await RowsOfAsync(host, demoId) + await RowsOfAsync(host, december));
    }

    [Fact]
    public async Task Failed_seeding_leaves_no_half_made_demo_account_and_the_working_account_is_removed()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var failing = new DemoAccountService(host.Get<IUserRepository>(), host.Get<IBrokerAccountRepository>(), host.Get<ITransactionRepository>(),
            host.Get<IPasswordHasher>(), host.Settings, new FailingSeeder(host), host.Get<IDemoDataRemover>(), host.Get<DemoUsageTracker>(),
            host.Get<IAppClock>(), NullLogger<DemoAccountService>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() => failing.SetEnabledAsync(admin.Id, true));

        // Konto robocze (z rachunkiem założonym przed błędem) znika, konto demo nie powstało i nie jest włączone.
        var only = Assert.Single(await host.Users.GetAllAsync());
        Assert.Equal(admin.Id, only.Id);
        Assert.False(await failing.IsEnabledAsync());
        Assert.Null(await host.Users.ValidateCredentialsAsync("demo", "demo"));

        // Kolejne włączenie zakłada pełne dane - nie zastaje konta demo z połową danych.
        await host.Get<DemoAccountService>().SetEnabledAsync(admin.Id, true);
        var demo = (await host.Users.GetAllAsync()).Single(u => u.IsDemo);
        Assert.Equal(3, (await host.Get<BankService>().GetAccountsAsync(demo.Id)).Count);
    }

    [Fact]
    public async Task Only_the_demo_account_can_be_removed_with_its_data()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");

        await Assert.ThrowsAsync<InvalidOperationException>(() => host.Get<IDemoDataRemover>().RemoveAsync(jan.Id));

        Assert.NotNull(await host.Users.GetAsync(jan.Id));
        // Loginu konta roboczego nie da się zarejestrować - usuwanie pozostałości po przerwanym zakładaniu nie trafi w zwykłe konto.
        await Assert.ThrowsAsync<DomainException>(() => host.Users.RegisterAsync(DemoAccountService.PendingUserPrefix + "abc", "Ktoś", TestHost.Password));
    }

    [Fact]
    public void Every_table_is_either_owned_by_a_user_or_shared()
    {
        using var host = new TestHost();
        using var db = host.Get<IDbContextFactory<FinTeczkaDbContext>>().CreateDbContext();
        var owned = DemoDataRemover.UserTables(db.Model).Select(t => t.Entity.ClrType).ToHashSet();
        // Tabele wspólne dla wszystkich użytkowników - usuwanie konta demo ich nie dotyka. Nowa tabela bez kolumny użytkownika musi tu trafić
        // świadomie; tabela danych użytkownika potrzebuje kolumny OwnerUserId albo UserId, inaczej zostałaby po usuniętym koncie demo.
        Type[] shared =
        [
            typeof(User), typeof(Domain.Instruments.PricePoint), typeof(Domain.Instruments.InstrumentLogo), typeof(Domain.Market.FxRate),
            typeof(Domain.Market.InflationRate), typeof(Domain.Bonds.TreasuryBondSeries), typeof(Domain.Tax.TaxTreatyRate),
            typeof(Domain.Valuation.InstrumentFundamentals), typeof(Domain.Settings.AppSetting), typeof(Domain.Instruments.InstrumentAlias),
        ];

        Assert.Empty(db.Model.GetEntityTypes().Select(e => e.ClrType).Where(t => !owned.Contains(t) && !shared.Contains(t)).Select(t => t.Name));
        Assert.Empty(shared.Where(owned.Contains).Select(t => t.Name));
    }

    /// <summary>Wiersze z identyfikatorem użytkownika we wszystkich tabelach danych użytkowników.</summary>
    private static async Task<int> RowsOfAsync(TestHost host, Guid userId)
    {
        await using var db = await host.Get<IDbContextFactory<FinTeczkaDbContext>>().CreateDbContextAsync();
        var total = 0;
        foreach (var (entity, column) in DemoDataRemover.UserTables(db.Model))
        {
            var sql = $"SELECT COUNT(*) AS \"Value\" FROM \"{entity.GetTableName()}\" WHERE \"{entity.FindProperty(column)!.GetColumnName()}\" = {{0}}";
            total += await db.Database.SqlQueryRaw<int>(sql, userId).SingleAsync();
        }

        return total;
    }

    /// <summary>Zakładanie danych przerwane błędem po pierwszym zapisie.</summary>
    private sealed class FailingSeeder(TestHost host) : IDemoDataSeeder
    {
        public int DataVersion => 1;

        public async Task SeedAsync(Guid userId, CancellationToken ct = default)
        {
            await host.CreateAccountAsync(userId, "Rachunek sprzed błędu");
            throw new InvalidOperationException("Błąd zakładania danych.");
        }
    }
}
