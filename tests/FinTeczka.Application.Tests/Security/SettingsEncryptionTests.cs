using System.Text;
using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Import;
using FinTeczka.Application.Security;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Portfolio;
using FinTeczka.Domain.Settings;
using FinTeczka.Domain.Tax;
using FinTeczka.Domain.Transactions;
using FinTeczka.Domain.Users;
using FinTeczka.Domain.Valuation;
using FinTeczka.Infrastructure.Persistence.EfCore;
using FinTeczka.Infrastructure.Tests.Import;
using Microsoft.EntityFrameworkCore;

namespace FinTeczka.Application.Tests.Security;

/// <summary>
/// Ustawienia z szyfrowaniem danych (etap 2, krok 5): każde ustawienie użytkownika kluczem obszaru, którego dotyczy - wydatki do zasady 4%
/// i stawki PIT kluczem portfela (widzi je odbiorca udostępnienia), filtr kategorii kluczem wydatków, wykres kluczem profilu; założenia do ceny
/// docelowej kluczem profilu, nazwy rachunków pieniężnych i papierów kluczem portfela, reguły importu z plików brokerów też kluczem portfela.
/// Dawne ustawienia (także reguły importu z tabeli ustawień globalnych) przechodzą do nowej tabeli przy starcie i po przywróceniu kopii ze starszej wersji.
/// </summary>
public sealed class SettingsEncryptionTests
{
    private const string CashName = "Rachunek na wkład własny 2026";
    private const string HiddenCategory = "kategoria-tajna";
    /// <summary>Wzorzec reguły importu - opis operacji z przykładowego pliku mBanku (MBankSamples), domyślnie nierozpoznanej.</summary>
    private const string ImportPattern = "Korekta nieznana";
    private static readonly ExpensePlan Plan = new(2024, 7_654.32m);

    private static async Task<(TestHost Host, User Jan, User Ewa, BrokerAccount Account, Guid InstrumentId)> SetupAsync()
    {
        var host = new TestHost();
        var jan = await host.Users.RegisterAsync("jan", "Jan", TestHost.Password);
        var ewa = await host.Users.RegisterAsync("ewa", "Ewa", TestHost.Password);
        var account = await host.CreateAccountAsync(jan.Id, "XTB");
        await host.Accounts.RenameSubAccountAsync(jan.Id, account.Id, account.CashAccounts[0].Id, CashName);
        var instrument = await host.AddInstrumentAsync("PKN.WA", 60m, "PLN", exchange: "WSE");
        await host.Settings.SetExpensePlanAsync(jan.Id, Plan, 2025);
        await host.Settings.SetIkzeReliefAsync(jan.Id,
            new IkzeReliefPlan(IkzeReliefBracket.ScaleUpper, new Dictionary<int, IkzeReliefBracket> { [2023] = IkzeReliefBracket.ScaleLower }));
        await host.Settings.SetPriceChartStyleAsync(jan.Id, PriceChartStyle.Line);
        await host.Bank.SetCategoryFilterAsync(jan.Id, new BudgetCategoryFilter([HiddenCategory], []));
        await host.Valuation.SaveAssumptionAsync(jan.Id, instrument.Id, new TargetPriceInputs(12.34m, null, 15m, null, null, null, null));
        await host.Shares.ShareAsync(jan.Id, "ewa", includeRedFolder: false);
        return (host, jan, ewa, account, instrument.Id);
    }

    private static async Task<string> CashNameAsync(TestHost host, Guid viewerId, Guid ownerId, Guid cashId) =>
        (await host.Access.GetVisibleAccountsAsync(viewerId, ownerId)).Single().CashAccounts.Single(c => c.Id == cashId).Name;

    private static ImportRule CorrectionRule() => new() { Pattern = ImportPattern, Sign = ImportRuleSign.Negative, Action = ImportRuleAction.Fee };

    private static async Task<ImportRuleSet> ImportRulesAsync(TestHost host, Guid userId) =>
        await host.Get<ImportRulesService>().GetAsync(userId, host.Import.GetImporter("mbank"));

    [Fact]
    public async Task Settings_are_encrypted_with_the_key_of_their_area_and_portfolio_ones_stay_readable_for_a_grantee_while_the_owner_is_away()
    {
        var (host, jan, ewa, account, instrumentId) = await SetupAsync();
        using var _ = host;
        var cashId = account.CashAccounts[0].Id;
        await host.OpenKeysAsync(ewa);
        await host.OpenKeysAsync(jan); // pierwsze logowanie: szyfrowanie ustawień, założeń i nazw rachunków

        var areaOfKey = (await host.Get<IUserKeyRepository>().GetAreaKeysAsync(jan.Id)).ToDictionary(k => k.Id, k => k.Area);
        await using (var db = await host.Get<IDbContextFactory<FinTeczkaDbContext>>().CreateDbContextAsync())
        {
            db.RawSealing = true;
            var stored = await db.UserSettings.AsNoTracking().Where(s => s.OwnerUserId == jan.Id).ToListAsync();
            Assert.Equal(6, stored.Count);
            Assert.All(stored, s => Assert.Equal(string.Empty, s.Value));
            KeyArea AreaOf(string? sealedValue) => SealedValue.TryGetKeyId(sealedValue, out var keyId) ? areaOfKey[keyId] : KeyArea.Server;
            KeyArea SettingArea(string key) => AreaOf(stored.Single(s => s.Key == key).Sealed);
            Assert.Equal(
                [KeyArea.Portfolio, KeyArea.Portfolio, KeyArea.Portfolio, KeyArea.Portfolio, KeyArea.Expenses, KeyArea.Profile],
                [SettingArea(SettingKeys.ExpensesBaseYear), SettingArea(SettingKeys.MonthlyExpenses), SettingArea(SettingKeys.IkzeReliefBracket),
                    SettingArea(SettingKeys.IkzeReliefBracketsByYear), SettingArea(SettingKeys.BankCategoryFilter), SettingArea(SettingKeys.PriceChartStyle)]);
            // Instytucja założona przy pierwszym rachunku (XTB, B6) - wiersz tabeli z nazwą kluczem portfela.
            var institution = await db.Institutions.AsNoTracking().SingleAsync();
            Assert.Equal((string.Empty, jan.Id, KeyArea.Portfolio), (institution.Name, institution.OwnerUserId, AreaOf(institution.Sealed)));
            var assumption = await db.TargetPriceAssumptions.AsNoTracking().SingleAsync();
            Assert.Equal((null, null, true), (assumption.Eps, assumption.PeMedian, SealedValue.IsSealed(assumption.Sealed)));
            Assert.All(await db.CashAccounts.AsNoTracking().ToListAsync(),
                c => Assert.Equal((string.Empty, jan.Id, true), (c.Name, c.OwnerUserId, SealedValue.IsSealed(c.Sealed))));
            Assert.All(await db.SecuritiesAccounts.AsNoTracking().ToListAsync(), s => Assert.Equal((string.Empty, jan.Id), (s.Name, s.OwnerUserId)));
            var file = File.ReadAllBytes(db.Database.GetDbConnection().DataSource);
            foreach (var secret in new[] { "7654.32", CashName, HiddenCategory, "12.34" })
            {
                Assert.Equal(-1, file.AsSpan().IndexOf(Encoding.UTF8.GetBytes(secret)));
            }
        }

        // Właściciel widzi wszystko jak przed szyfrowaniem.
        Assert.Equal(Plan, await host.Settings.GetExpensePlanAsync(jan.Id));
        var relief = await host.Settings.GetIkzeReliefAsync(jan.Id);
        Assert.Equal((IkzeReliefBracket.ScaleUpper, IkzeReliefBracket.ScaleLower), (relief.Default, relief.Years[2023]));
        Assert.Equal(PriceChartStyle.Line, await host.Settings.GetPriceChartStyleAsync(jan.Id));
        Assert.Equal([HiddenCategory], (await host.Bank.GetCategoryFilterAsync(jan.Id)).ExcludedExpenses);
        Assert.Equal((12.34m, 15m), ((await host.Get<IValuationRepository>().GetAssumptionAsync(jan.Id, instrumentId))!.Eps,
            (await host.Get<IValuationRepository>().GetAssumptionAsync(jan.Id, instrumentId))!.PeMedian));
        Assert.Equal(CashName, await CashNameAsync(host, jan.Id, jan.Id, cashId));

        // Jana nie ma: Ewa (ma jego klucz portfela) widzi wydatki do zasady 4%, stawki PIT i nazwy rachunków; ustawień profilu i wydatków - nie.
        var store = host.Get<UserKeyStore>();
        store.Lock(jan.Id);
        Assert.Equal(Plan, await host.Settings.GetExpensePlanAsync(jan.Id));
        Assert.Equal(IkzeReliefBracket.ScaleUpper, (await host.Settings.GetIkzeReliefAsync(jan.Id)).Default);
        Assert.Equal(CashName, await CashNameAsync(host, ewa.Id, jan.Id, cashId));
        Assert.Equal(PriceChartStyle.Candles, await host.Settings.GetPriceChartStyleAsync(jan.Id));
        Assert.Empty((await host.Bank.GetCategoryFilterAsync(jan.Id)).ExcludedExpenses);
        Assert.Null((await host.Get<IValuationRepository>().GetAssumptionAsync(jan.Id, instrumentId))!.Eps);
        // Zapis bez kluczy właściciela się nie uda - zamiast nadpisać zaszyfrowaną wartość jawną.
        await Assert.ThrowsAsync<KeysLockedException>(() => host.Settings.SetPriceChartStyleAsync(jan.Id, PriceChartStyle.Candles));

        store.Lock(ewa.Id);
        Assert.Null(await host.Settings.GetExpensePlanAsync(jan.Id));
        Assert.Equal(IkzeReliefBracket.None, (await host.Settings.GetIkzeReliefAsync(jan.Id)).Default);
    }

    [Fact]
    public async Task Saving_assumptions_with_unchanged_values_or_from_an_object_with_an_old_package_keeps_the_current_values_encrypted()
    {
        var (host, jan, _, _, instrumentId) = await SetupAsync();
        using var owner = host;
        await host.OpenKeysAsync(jan);
        var repository = host.Get<IValuationRepository>();

        async Task AssertStoredAsync(decimal eps, MultipleMethod? method)
        {
            var assumption = await repository.GetAssumptionAsync(jan.Id, instrumentId);
            Assert.Equal((eps, 15m, method), (assumption!.Eps, assumption.PeMedian, assumption.Method));
            await using var db = await host.Get<IDbContextFactory<FinTeczkaDbContext>>().CreateDbContextAsync();
            db.RawSealing = true;
            var stored = await db.TargetPriceAssumptions.AsNoTracking().SingleAsync();
            Assert.Equal((null, null, true), (stored.Eps, stored.PeMedian, SealedValue.IsSealed(stored.Sealed)));
        }

        // Zmiana samej metody (nowy obiekt bez pakietu, pola pakietu bez zmian) - wcześniej zapisywała pusty pakiet i założenia znikały.
        await host.Valuation.SaveAssumptionAsync(jan.Id, instrumentId, new TargetPriceInputs(12.34m, null, 15m, null, null, null, null), MultipleMethod.Median);
        await AssertStoredAsync(12.34m, MultipleMethod.Median);

        // Obiekt odczytany wcześniej, zmieniony i zapisany dwa razy: przy drugim zapisie ma już bieżące wartości, ale stary pakiet z odczytu.
        var edited = (await repository.GetAssumptionAsync(jan.Id, instrumentId))!;
        edited.Eps = 20m;
        await repository.UpsertAssumptionAsync(edited);
        await repository.UpsertAssumptionAsync(edited);
        await AssertStoredAsync(20m, MultipleMethod.Median);
    }

    [Fact]
    public async Task Import_rules_are_saved_encrypted_with_the_portfolio_key_and_the_import_still_uses_them()
    {
        using var host = new TestHost();
        var jan = await host.Users.RegisterAsync("jan", "Jan", TestHost.Password);
        await host.OpenKeysAsync(jan);

        await host.Get<ImportRulesService>().SaveAsync(jan.Id, "mbank", [CorrectionRule()]);

        // Wcześniej reguły (wzorce to fragmenty opisów operacji - bywają w nich nazwiska i numery) leżały jawnie w tabeli ustawień globalnych.
        var areaOfKey = (await host.Get<IUserKeyRepository>().GetAreaKeysAsync(jan.Id)).ToDictionary(k => k.Id, k => k.Area);
        await using (var db = await host.Get<IDbContextFactory<FinTeczkaDbContext>>().CreateDbContextAsync())
        {
            db.RawSealing = true;
            Assert.DoesNotContain(await db.Settings.AsNoTracking().ToListAsync(), s => s.Key.StartsWith(SettingKeys.ImportRulesPrefix, StringComparison.Ordinal));
            var stored = await db.UserSettings.AsNoTracking().SingleAsync(s => s.OwnerUserId == jan.Id && s.Key == SettingKeys.ImportRules("mbank"));
            Assert.Equal(string.Empty, stored.Value);
            Assert.True(SealedValue.TryGetKeyId(stored.Sealed, out var keyId));
            Assert.Equal(KeyArea.Portfolio, areaOfKey[keyId]);
            var file = File.ReadAllBytes(db.Database.GetDbConnection().DataSource);
            Assert.Equal(-1, file.AsSpan().IndexOf(Encoding.UTF8.GetBytes(ImportPattern)));
        }

        // Podgląd importu (i zapis według niego) korzysta z zapisanych reguł.
        var saved = await ImportRulesAsync(host, jan.Id);
        Assert.Equal((true, ImportPattern), (saved.IsCustom, saved.Rules.Single().Pattern));
        var parsed = await host.Import.ParseAsync("mbank", MBankSamples.Files(), jan.Id);
        var correction = parsed.Transactions.Single(t => t.SourceLabel == ImportPattern);
        Assert.Equal((TransactionType.Fee, false), (correction.Type, correction.IsUnclassified));
    }

    [Fact]
    public async Task Settings_and_account_owners_from_an_older_version_move_at_startup_and_after_restoring_an_older_backup()
    {
        using var host = new TestHost();
        var jan = await host.Users.RegisterAsync("jan", "Jan", TestHost.Password);
        var account = await host.CreateAccountAsync(jan.Id, "XTB");
        var settings = host.Get<ISettingsRepository>();
        var legacyKey = $"user:{jan.Id:N}:{SettingKeys.MonthlyExpenses}";
        var legacyRulesKey = $"Import.Rules.mbank.{jan.Id:N}";
        var legacyResetKey = $"Import.Rules.xtb.{jan.Id:N}"; // przywrócone reguły domyślne - pusta wartość
        var factory = host.Get<IDbContextFactory<FinTeczkaDbContext>>();

        // Stan po starszej wersji: ustawienia użytkownika i jego reguły importu w tabeli ustawień globalnych, rachunki bez właściciela.
        async Task MakeLegacyAsync()
        {
            await settings.SetAsync($"user:{jan.Id:N}:{SettingKeys.ExpensesBaseYear}", "2024");
            await settings.SetAsync(legacyKey, "5000");
            await settings.SetAsync(legacyRulesKey, JsonSerializer.Serialize(new { Version = 2, Rules = new[] { CorrectionRule() } }));
            await settings.SetAsync(legacyResetKey, string.Empty);
            await using var db = await factory.CreateDbContextAsync();
            await db.UserSettings.ExecuteDeleteAsync();
            await db.CashAccounts.ExecuteUpdateAsync(u => u.SetProperty(c => c.OwnerUserId, Guid.Empty));
            await db.SecuritiesAccounts.ExecuteUpdateAsync(u => u.SetProperty(s => s.OwnerUserId, Guid.Empty));
        }

        async Task AssertMovedAsync()
        {
            Assert.Equal(new ExpensePlan(2024, 5000m), await host.Settings.GetExpensePlanAsync(jan.Id));
            Assert.Null(await settings.GetAsync(legacyKey));
            var rules = await ImportRulesAsync(host, jan.Id);
            Assert.Equal((true, ImportPattern), (rules.IsCustom, rules.Rules.Single().Pattern));
            Assert.Null(await settings.GetAsync(legacyRulesKey));
            Assert.Null(await settings.GetAsync(legacyResetKey));
            await using var db = await factory.CreateDbContextAsync();
            db.RawSealing = true;
            Assert.False(await db.UserSettings.AnyAsync(s => s.Key == SettingKeys.ImportRules("xtb"))); // pusta wartość tylko znika
            Assert.All(await db.CashAccounts.AsNoTracking().ToListAsync(), c => Assert.Equal(jan.Id, c.OwnerUserId));
            Assert.All(await db.SecuritiesAccounts.AsNoTracking().ToListAsync(), s => Assert.Equal(jan.Id, s.OwnerUserId));
        }

        await MakeLegacyAsync();
        await host.Get<IDataStoreInitializer>().InitializeAsync(); // start nowej wersji na starszej bazie
        await AssertMovedAsync();

        await MakeLegacyAsync();
        var backupStore = host.Get<IBackupStore>();
        await backupStore.ReplaceAllAsync(await backupStore.ReadAllAsync()); // przywrócenie kopii ze starszej wersji
        await AssertMovedAsync();

        // Przy najbliższym otwarciu kluczy właściciela przeniesione wiersze są szyfrowane, a nazwy rachunków dalej się otwierają.
        await host.OpenKeysAsync(jan);
        await using (var db = await factory.CreateDbContextAsync())
        {
            db.RawSealing = true;
            Assert.All(await db.UserSettings.AsNoTracking().ToListAsync(), s => Assert.True(SealedValue.IsSealed(s.Sealed)));
        }

        Assert.Equal(new ExpensePlan(2024, 5000m), await host.Settings.GetExpensePlanAsync(jan.Id));
        Assert.Equal(ImportPattern, (await ImportRulesAsync(host, jan.Id)).Rules.Single().Pattern);
        Assert.Equal(account.CashAccounts[0].Name, await CashNameAsync(host, jan.Id, jan.Id, account.CashAccounts[0].Id));
    }
}
