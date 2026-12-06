using System.Text.Json;
using System.Text.Json.Nodes;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Notifications;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Bonds;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.NetWorth;
using FinTeczka.Domain.Transactions;
using FinTeczka.Domain.Settings;
using FinTeczka.Infrastructure.Persistence.EfCore;
using Microsoft.EntityFrameworkCore;

namespace FinTeczka.Application.Tests;

/// <summary>Dane, które po usunięciu albo scaleniu rodzica zostawały bez niego (przegląd schematu bazy 15.11.2026, pkt 1).</summary>
public class OrphanDataTests
{
    [Fact]
    public async Task Deleting_a_brokerage_account_removes_its_import_batches_and_moves_shared_ones_to_the_other_account()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var first = await host.CreateAccountAsync(jan.Id, "IB U1");
        var second = await host.CreateAccountAsync(jan.Id, "IB U2");
        var batches = host.Get<IImportBatchRepository>();
        // Plik z jednym kontem, plik z dwoma kontami (paczka zapisana na pierwszym) i plik drugiego konta.
        var own = await BatchAsync(host, jan.Id, first.Id, (first, 100m));
        var shared = await BatchAsync(host, jan.Id, first.Id, (first, 200m), (second, 300m));
        var other = await BatchAsync(host, jan.Id, second.Id, (second, 400m));

        await host.Accounts.DeleteAsync(jan.Id, first.Id, deleteTransactions: true);

        Assert.Null(await batches.GetByIdAsync(own)); // wycofanie nie miałoby już czego usunąć
        Assert.Equal(second.Id, (await batches.GetByIdAsync(shared))!.BrokerAccountId);
        Assert.Equal(second.Id, (await batches.GetByIdAsync(other))!.BrokerAccountId);
        // Paczki dalej da się wycofać - każda zabiera swoją operację drugiego konta.
        Assert.Equal(2, await host.Import.UndoAsync(jan.Id, other) + await host.Import.UndoAsync(jan.Id, shared));
    }

    [Fact]
    public async Task Deleted_bank_account_leaves_no_balance_states_and_states_of_older_deletions_vanish_on_the_owners_visit()
    {
        using var host = new TestHost(); // dziś 15.10.2025
        var jan = await host.RegisterAsync("jan");
        var netWorth = host.Get<NetWorthService>();
        var kept = await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Konto", BankKind.Other, "PLN", null, "Bank Przykład"));
        var archived = await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Stare", BankKind.Other, "PLN", null, "Bank Przykład"));
        var deleted = await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Zamknięte", BankKind.Other, "PLN", null, "Bank Przykład"));
        foreach (var account in new[] { kept, archived, deleted })
        {
            await netWorth.SetBankBalanceAsync(jan.Id, account.Id, new BalanceAnchor(new DateOnly(2025, 9, 30), 1_000m));
        }

        await host.Bank.SetArchivedAsync(jan.Id, archived.Id, true);
        await host.Bank.DeleteAccountAsync(jan.Id, deleted.Id);
        Assert.Equal(new[] { kept.Id, archived.Id }.Order(), (await netWorth.GetBankStatesAsync(jan.Id)).Keys.Order());

        // Stan konta usuniętego przez starszą wersję (bez sprzątania) - znika przy otwarciu majątku; konto w archiwum zachowuje stany.
        var states = (await netWorth.GetBankStatesAsync(jan.Id)).ToDictionary(s => s.Key, s => s.Value);
        states[Guid.NewGuid()] = [new BalanceAnchor(new DateOnly(2025, 9, 30), 5m)];
        await host.Settings.SetUserSettingAsync(jan.Id, SettingKeys.NetWorthBankStates, JsonSerializer.Serialize(states));

        await netWorth.GetAsync(jan.Id);

        Assert.Equal(new[] { kept.Id, archived.Id }.Order(), (await netWorth.GetBankStatesAsync(jan.Id)).Keys.Order());
    }

    [Fact]
    public async Task Merging_instruments_moves_settings_keyed_by_the_duplicate_and_the_targets_own_entries_win()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var jan = await host.RegisterAsync("jan");
        var target = await host.AddInstrumentAsync("CDR.WA", 300m, "PLN", exchange: "WSE", name: "CD Projekt");
        var duplicate = await host.Instruments.CreateManualAsync(admin.Id, new InstrumentInput { Symbol = "CDR", Name = "CD Projekt (ręcznie)", Currency = "PLN" });

        // Ustawienia Jana (zaszyfrowane jego kluczami - administrator ich nie przepisze) i dane publiczne kluczowane walorem.
        await host.Settings.SetOwnPricesAsync(jan.Id, new Dictionary<Guid, IReadOnlyList<OwnPrice>>
        {
            [duplicate.Id] = [new OwnPrice(new DateOnly(2025, 10, 1), 10m), new OwnPrice(new DateOnly(2025, 10, 2), 11m)],
            [target.Id] = [new OwnPrice(new DateOnly(2025, 10, 2), 20m)],
        });
        await host.Settings.SetFundCompositionAsync(jan.Id, duplicate.Id, new Dictionary<string, decimal> { ["Akcje"] = 100m });
        await host.Settings.SetUserSettingAsync(jan.Id, SettingKeys.FundCountries,
            JsonSerializer.Serialize(new Dictionary<Guid, Dictionary<string, decimal>> { [duplicate.Id] = new() { ["PL"] = 100m } }));
        await host.Notifications.AddAlertAsync(jan.Id, duplicate.Id, PriceAlertKind.Above, 400m);
        var settings = host.Get<ISettingsRepository>();
        await settings.SetAsync(SettingKeys.IsinChecks, JsonSerializer.Serialize(new Dictionary<string, string> { [duplicate.Id.ToString()] = "2025-10-01" }));
        await settings.SetAsync(SettingKeys.FundProfiles, Json((duplicate.Id, "{\"Source\":\"duplikat\"}"), (target.Id, "{\"Source\":\"docelowy\"}")));

        await host.Instruments.MergeAsync(admin.Id, duplicate.Id, target.Id);

        var prices = await host.Settings.GetOwnPricesAsync(jan.Id);
        Assert.Equal([target.Id], prices.Keys);
        Assert.Equal([(new DateOnly(2025, 10, 1), 10m), (new DateOnly(2025, 10, 2), 20m)], prices[target.Id].Select(p => (p.Date, p.Close)));
        Assert.Equal(100m, (await host.Settings.GetFundCompositionsAsync(jan.Id))[target.Id]["Akcje"]);
        Assert.Equal(100m, (await host.Get<FundProfileService>().GetManualCountriesAsync(jan.Id))[target.Id]["PL"]);
        Assert.Equal(target.Id, Assert.Single(await host.Notifications.GetAlertsAsync(jan.Id)).Alert.InstrumentId);
        Assert.Equal([target.Id.ToString()], Keys(await settings.GetAsync(SettingKeys.IsinChecks)));
        var profiles = JsonNode.Parse((await settings.GetAsync(SettingKeys.FundProfiles))!)!.AsObject();
        Assert.Equal("docelowy", Assert.Single(profiles).Value!["Source"]!.GetValue<string>()); // wpis docelowy wygrywa
    }

    [Fact]
    public async Task Startup_cleanup_detaches_import_batches_of_deleted_accounts_and_rewrites_public_data_of_merged_and_removed_instruments()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var jan = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(jan.Id, "XTB");
        var target = await host.AddInstrumentAsync("CDR.WA", 300m, "PLN", exchange: "WSE", name: "CD Projekt");
        var duplicate = await host.Instruments.CreateManualAsync(admin.Id, new InstrumentInput { Symbol = "CDR", Name = "CD Projekt (ręcznie)", Currency = "PLN" });
        await host.Instruments.MergeAsync(admin.Id, duplicate.Id, target.Id);
        // Stan po starszych wersjach: paczki usuniętego rachunku i dane publiczne scalonego oraz usuniętego waloru.
        var gone = Guid.NewGuid();
        var batches = host.Get<IImportBatchRepository>();
        var empty = await BatchAsync(host, jan.Id, gone);
        var shared = await BatchAsync(host, jan.Id, gone, (account, 100m));
        var settings = host.Get<ISettingsRepository>();
        await settings.SetAsync(SettingKeys.CorporateCalendar, Json((duplicate.Id, "{}"), (Guid.NewGuid(), "{}")));

        await host.Get<IDataStoreInitializer>().InitializeAsync();

        Assert.Null(await batches.GetByIdAsync(empty));
        Assert.Equal(account.Id, (await batches.GetByIdAsync(shared))!.BrokerAccountId);
        Assert.Equal([target.Id.ToString()], Keys(await settings.GetAsync(SettingKeys.CorporateCalendar)));
    }

    [Fact]
    public async Task Restoring_an_older_backup_repairs_orphans_like_deleting_their_parent_would_and_refuses_blocking_ones()
    {
        // Kopia sprzed kluczy obcych: notowania i obserwowany walor usuniętego waloru (kaskada), seria obligacji z usuniętym walorem (zerowanie).
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var store = host.Get<IBackupStore>();
        var snapshot = await store.ReadAllAsync();
        var gone = Guid.NewGuid();
        snapshot.Prices.Add(new PricePoint { InstrumentId = gone, Date = new DateOnly(2024, 1, 2), Close = 10m });
        snapshot.Watchlist.Add(new WatchlistItem { UserId = jan.Id, InstrumentId = gone });
        snapshot.BondSeries.Add(new TreasuryBondSeries { Series = "EDO0134", InstrumentId = gone, FirstPeriodRate = 6.8m });

        await store.ReplaceAllAsync(snapshot);

        Assert.Empty(await host.Get<IPriceHistoryRepository>().GetAsync(gone));
        Assert.Empty(await host.Get<IWatchlistRepository>().GetByUserAsync(jan.Id));
        Assert.Null((await host.Get<IBondSeriesRepository>().GetAllAsync()).Single(s => s.Series == "EDO0134").InstrumentId);

        // Operacja usuniętego rachunku blokowałaby jego usunięcie - kopii nie da się odtworzyć bez utraty danych: odmowa z opisem.
        var blocked = await store.ReadAllAsync();
        var account = await host.CreateAccountAsync(jan.Id, "XTB");
        var deposit = await host.DepositAsync(jan.Id, account, 100m, new DateTime(2025, 9, 1));
        blocked.Transactions.Add(deposit);
        blocked.Transactions[^1].BrokerAccountId = Guid.NewGuid();
        var error = await Assert.ThrowsAsync<DomainException>(() => store.ReplaceAllAsync(blocked));
        Assert.Contains("Transactions", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Rewriting_json_keeps_other_keys_and_ignores_records_that_are_not_objects()
    {
        var (duplicate, target, removed, kept) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var aliases = new Dictionary<Guid, Guid> { [duplicate] = target };

        var json = Json((duplicate, "1"), (removed, "2"), (kept, "3")).Replace("{", "{\"wersja\":7,", StringComparison.Ordinal);

        var rewritten = InstrumentKeyedData.RewriteJson(json, aliases, new HashSet<Guid> { target, kept });

        Assert.Equal(new[] { "wersja", kept.ToString(), target.ToString() }.Order(StringComparer.Ordinal), Keys(rewritten).Order(StringComparer.Ordinal));
        Assert.Equal(1, JsonNode.Parse(rewritten!)![target.ToString()]!.GetValue<int>()); // wpis duplikatu na walorze docelowym
        Assert.Null(InstrumentKeyedData.RewriteJson(Json((kept, "3")), aliases, new HashSet<Guid> { kept })); // bez zmian
        Assert.Null(InstrumentKeyedData.RewriteJson("[1,2]", aliases, null));
        Assert.Null(InstrumentKeyedData.RewriteJson("{uszkodzony", aliases, null));
    }

    private static async Task<Guid> BatchAsync(TestHost host, Guid ownerId, Guid brokerAccountId, params (Domain.Accounts.BrokerAccount Account, decimal Amount)[] deposits)
    {
        var batch = new ImportBatch
        {
            OwnerUserId = ownerId, BrokerAccountId = brokerAccountId, Source = "test", FileName = "plik.csv", ImportedAtUtc = DateTime.UtcNow,
            TransactionCount = deposits.Length,
        };
        // Paczka nieistniejącego rachunku - stan sprzed kluczy obcych, dziś możliwy już tylko w kopii zapasowej starszej wersji.
        await AsOlderVersionAsync(host, async db =>
        {
            db.ImportBatches.Add(batch);
            await db.SaveChangesAsync();
        });
        var repository = host.Get<ITransactionRepository>();
        foreach (var (account, amount) in deposits)
        {
            var deposit = await host.DepositAsync(ownerId, account, amount, new DateTime(2025, 9, 1));
            deposit.ImportBatchId = batch.Id;
            await repository.UpdateAsync(deposit);
        }

        return batch.Id;
    }

    /// <summary>Zapis z wyłączonymi kluczami obcymi tylko na tym połączeniu (baza testów bez puli połączeń) - jak w bazie starszej wersji.</summary>
    private static async Task AsOlderVersionAsync(TestHost host, Func<FinTeczkaDbContext, Task> write)
    {
        await using var db = await host.Get<IDbContextFactory<FinTeczkaDbContext>>().CreateDbContextAsync();
        await db.Database.OpenConnectionAsync();
        await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF;");
        await write(db);
    }

    private static string Json(params (Guid Id, string Value)[] entries) =>
        "{" + string.Join(",", entries.Select(e => $"\"{e.Id}\":{e.Value}")) + "}";

    private static IEnumerable<string> Keys(string? json) => JsonNode.Parse(json!)!.AsObject().Select(p => p.Key);
}
