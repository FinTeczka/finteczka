using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Settings;
using FinTeczka.Domain.Valuation;
using FinTeczka.Infrastructure.Persistence.EfCore;
using Microsoft.EntityFrameworkCore;

namespace FinTeczka.Application.Tests.DataService;

/// <summary>
/// Dane pobrane dawniej z wycofanej usługi danych rynkowych (pochodzenie <see cref="DataOrigin.Hub"/>) zostają w instalacji: widzą je wszyscy,
/// kopia zapasowa ich nie zawiera (po odtworzeniu pobierają je wbudowane źródła), a usunąć je może tylko administrator.
/// </summary>
public class HubDataTests
{
    private static readonly DateOnly Day1 = new(2025, 10, 10);
    private static readonly DateOnly Day2 = new(2025, 10, 13);
    private static readonly DateOnly Day3 = new(2025, 10, 14);

    [Fact]
    public async Task Hub_data_is_visible_to_everyone_with_own_prices_on_top()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var ola = await host.RegisterAsync("ola");
        var instrument = await HubInstrumentAsync(host);
        await host.Get<OwnPriceService>().SaveAsync(ola.Id, instrument.Id, Day3, 199m);
        var catalog = host.Get<InstrumentCatalog>();

        Assert.Equal((201m, DataOrigin.Hub), ((await catalog.GetAsync(jan.Id, instrument.Id))!.LastPrice, (await catalog.GetAsync(jan.Id, instrument.Id))!.QuoteOrigin));
        Assert.Equal([190m, 195m, 201m], (await catalog.GetHistoryAsync(jan.Id, instrument.Id)).Select(p => p.Close));
        Assert.Equal(199m, (await catalog.GetAsync(ola.Id, instrument.Id))!.LastPrice); // własny kurs nad notowaniem z usługi
        Assert.Equal([(Day1, 190m), (Day2, 195m), (Day3, 199m)], (await catalog.GetHistoryAsync(ola.Id, instrument.Id)).Select(p => (p.Date, p.Close)));
    }

    [Fact]
    public async Task Only_the_administrator_removes_hub_data_and_the_history_is_fetched_again()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var jan = await host.RegisterAsync("jan");
        var instrument = await HubInstrumentAsync(host);
        var maintenance = host.Get<HubDataMaintenance>();
        var prices = host.Get<IPriceHistoryRepository>();
        var other = Guid.NewGuid();
        var settings = host.Get<ISettingsRepository>();
        await settings.SetAsync(SettingKeys.CorporateCalendar, System.Text.Json.JsonSerializer.Serialize(new Dictionary<Guid, FinTeczka.Domain.Market.CorporateEvents>
        {
            [instrument.Id] = new() { Origin = DataOrigin.Hub, ExDividendDate = Day3 }, [other] = new() { ExDividendDate = Day2 },
        }));
        await settings.SetAsync(SettingKeys.FundProfiles, System.Text.Json.JsonSerializer.Serialize(new Dictionary<Guid, FinTeczka.Domain.Market.FundProfile>
        {
            [instrument.Id] = new() { Origin = DataOrigin.Hub },
        }));
        Assert.True(await maintenance.AnyAsync());

        await Assert.ThrowsAsync<AccessDeniedException>(() => maintenance.RemoveAllAsync(jan.Id));
        Assert.StartsWith("Usunięto dane z usługi danych: 2 notowań", await maintenance.RemoveAllAsync(admin.Id), StringComparison.Ordinal);

        Assert.Equal([(Day1, DataOrigin.Local)], (await prices.GetAsync(instrument.Id)).Select(p => (p.Date, p.Origin)));
        var stored = (await host.Get<IInstrumentRepository>().GetByIdAsync(instrument.Id))!;
        Assert.Equal(((decimal?)null, DataOrigin.Local), (stored.LastPrice, stored.QuoteOrigin));
        Assert.False(await maintenance.AnyAsync());
        // Historia bez kursów z usługi pobiera się od nowa (znacznik zostawiłby dziurę), a wydarzenia i składy z usługi znikają z ustawień.
        Assert.Equal(((DateOnly?)null, (DateOnly?)null), (stored.HistoryLoadedFrom, stored.HistoryLoadedUntil));
        Assert.Equal([other], (await host.Get<CorporateCalendarService>().GetAllAsync()).Keys);
        Assert.Empty(await host.Get<FundProfileService>().GetAllAsync());
    }

    [Fact]
    public async Task The_backup_leaves_out_hub_prices_logos_company_data_and_quotes()
    {
        using var host = new TestHost();
        await host.RegisterAsync("jan");
        var instrument = await HubInstrumentAsync(host);
        var local = Guid.NewGuid();
        await host.Get<ILogoRepository>().SaveAsync(new InstrumentLogo { InstrumentId = instrument.Id, Data = [1], Source = "usługa", Origin = DataOrigin.Hub });
        await host.Get<IValuationRepository>().UpsertFundamentalsAsync(new InstrumentFundamentals
        {
            InstrumentId = instrument.Id, Symbol = "AAPL", Source = "usługa", DataJson = "{}", Origin = DataOrigin.Hub,
        });
        var settings = host.Get<ISettingsRepository>();
        await settings.SetAsync(SettingKeys.CorporateCalendar, System.Text.Json.JsonSerializer.Serialize(new Dictionary<Guid, FinTeczka.Domain.Market.CorporateEvents>
        {
            [instrument.Id] = new() { Origin = DataOrigin.Hub, ExDividendDate = Day3 }, [local] = new() { ExDividendDate = Day2 },
        }));
        await settings.SetAsync(SettingKeys.FundProfiles, System.Text.Json.JsonSerializer.Serialize(new Dictionary<Guid, FinTeczka.Domain.Market.FundProfile>
        {
            [instrument.Id] = new() { Origin = DataOrigin.Hub },
        }));

        var snapshot = await host.Get<IBackupStore>().ReadAllAsync();

        Assert.Equal([Day1], snapshot.Prices.Where(p => p.InstrumentId == instrument.Id).Select(p => p.Date));
        Assert.DoesNotContain(snapshot.Logos, l => l.InstrumentId == instrument.Id);
        Assert.DoesNotContain(snapshot.Fundamentals, f => f.InstrumentId == instrument.Id);
        // Walor w kopii jak po „Usuń dane z usługi”: bez notowania z usługi i bez znacznika historii - po odtworzeniu pobiera się od nowa.
        var copy = snapshot.Instruments.Single(i => i.Id == instrument.Id);
        Assert.Equal(((decimal?)null, DataOrigin.Local, (DateOnly?)null, (DateOnly?)null),
            (copy.LastPrice, copy.QuoteOrigin, copy.HistoryLoadedFrom, copy.HistoryLoadedUntil));
        var calendar = snapshot.Settings.Single(s => s.Key == SettingKeys.CorporateCalendar).Value;
        Assert.DoesNotContain(instrument.Id.ToString(), calendar, StringComparison.Ordinal);
        Assert.Contains(local.ToString(), calendar, StringComparison.Ordinal);
        Assert.DoesNotContain(instrument.Id.ToString(), snapshot.Settings.Single(s => s.Key == SettingKeys.FundProfiles).Value, StringComparison.Ordinal);

        var stored = (await host.Get<IInstrumentRepository>().GetByIdAsync(instrument.Id))!; // baza bez zmian
        Assert.Equal((201m, DataOrigin.Hub, (DateOnly?)Day3), (stored.LastPrice, stored.QuoteOrigin, stored.HistoryLoadedUntil));
        Assert.Equal(3, (await host.Get<IPriceHistoryRepository>().GetAsync(instrument.Id)).Count);
    }

    [Fact]
    public async Task Installations_in_the_data_service_disappear_at_startup_and_after_restoring_an_older_backup()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var factory = host.Get<IDbContextFactory<FinTeczkaDbContext>>();

        // Stan po starszej wersji: zapisana instalacja użytkownika w usłudze danych rynkowych.
        async Task MakeLegacyAsync()
        {
            await using var db = await factory.CreateDbContextAsync();
            db.RawSealing = true;
            db.UserSettings.Add(new UserSetting { OwnerUserId = jan.Id, Key = "DataService.Installation", Value = "{}" });
            await db.SaveChangesAsync();
        }

        async Task<bool> AnyInstallationAsync()
        {
            await using var db = await factory.CreateDbContextAsync();
            db.RawSealing = true;
            return await db.UserSettings.AnyAsync(s => s.Key == "DataService.Installation");
        }

        await MakeLegacyAsync();
        Assert.True(await AnyInstallationAsync());
        await host.Get<IDataStoreInitializer>().InitializeAsync(); // start nowej wersji na starszej bazie
        Assert.False(await AnyInstallationAsync());

        await MakeLegacyAsync();
        var backupStore = host.Get<IBackupStore>();
        var backup = await backupStore.ReadAllAsync();
        Assert.Contains(backup.UserSettings, s => s.Key == "DataService.Installation");
        await backupStore.ReplaceAllAsync(backup); // przywrócenie kopii ze starszej wersji
        Assert.False(await AnyInstallationAsync());
    }

    /// <summary>Walor z ostatnim notowaniem z usługi i historią: dzień z wbudowanych źródeł i dwa z usługi.</summary>
    private static async Task<Instrument> HubInstrumentAsync(TestHost host)
    {
        var instrument = new Instrument
        {
            Symbol = "AAPL", Name = "Apple", Currency = "USD", QuoteSymbol = "AAPL", Type = InstrumentType.Stock,
            LastPrice = 201m, PreviousClose = 195m, LastPriceTimeUtc = Day3.ToDateTime(new TimeOnly(20, 0), DateTimeKind.Utc), QuoteOrigin = DataOrigin.Hub,
            HistoryLoadedFrom = Day1, HistoryLoadedUntil = Day3,
        };
        await host.Get<IInstrumentRepository>().AddAsync(instrument);
        await host.Get<IPriceHistoryRepository>().UpsertAsync(
        [
            new PricePoint { InstrumentId = instrument.Id, Date = Day1, Close = 190m },
            new PricePoint { InstrumentId = instrument.Id, Date = Day2, Close = 195m, Origin = DataOrigin.Hub },
            new PricePoint { InstrumentId = instrument.Id, Date = Day3, Close = 201m, Origin = DataOrigin.Hub },
        ]);
        return instrument;
    }
}
