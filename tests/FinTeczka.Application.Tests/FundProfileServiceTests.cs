using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Tests;

public class FundProfileServiceTests
{
    private static readonly FundProfile World = FundProfile.FromHoldings("Emitent", new DateOnly(2025, 9, 30),
    [
        new FundPosition("Alfa Inc", 0.6m) { Isin = "US0000000001", Country = "US", Sector = "Technologia" },
        new FundPosition("Beta KK", 0.3m) { Isin = "JP0000000002", Country = "JP", Sector = "Finanse" },
        new FundPosition("Gotówka", 0.1m) { Class = FundAssetClass.Cash },
    ], DateTime.UnixEpoch);

    /// <summary>Jan ma ETF „WORLD” (ISIN znany, 10 szt. po 100 zł) i akcje PKN (10 szt. po 60 zł, dziś 66 zł).</summary>
    private static async Task<(TestHost Host, Domain.Users.User Jan, Instrument Fund)> ScenarioAsync()
    {
        var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(jan.Id);
        await host.DepositAsync(jan.Id, account, 10_000m, new DateTime(2025, 9, 1));
        var pkn = await host.AddInstrumentAsync("PKN.WA", 66m, "PLN", exchange: "WSE");
        var fund = await host.AddInstrumentAsync("WORLD.DE", 100m, "PLN", type: "ETF", exchange: "GER", name: "Emitent Świat UCITS ETF");
        await host.Get<IInstrumentRepository>().PatchAsync(new Dictionary<Guid, Action<Instrument>> { [fund.Id] = i => i.Isin = "IE00AAAAAAA1" });
        await host.TradeAsync(jan.Id, account, pkn, TransactionType.Buy, 10, 60m, new DateTime(2025, 9, 2, 10, 0, 0));
        await host.TradeAsync(jan.Id, account, fund, TransactionType.Buy, 10, 100m, new DateTime(2025, 9, 2, 10, 0, 0));
        var prices = new List<PricePoint>();
        for (var day = new DateOnly(2025, 8, 25); day <= TestHost.Today; day = day.AddDays(1))
        {
            prices.Add(new PricePoint { InstrumentId = pkn.Id, Date = day, Close = day < new DateOnly(2025, 10, 1) ? 60m : 66m });
            prices.Add(new PricePoint { InstrumentId = fund.Id, Date = day, Close = 100m });
        }

        await host.Get<IPriceHistoryRepository>().UpsertAsync(prices);
        return (host, jan, fund);
    }

    [Fact]
    public async Task After_saving_the_eulerpool_key_funds_without_countries_are_fetched_again_at_once()
    {
        var (host, jan, fund) = await ScenarioAsync();
        using var disposeHost = host;
        var service = host.Get<FundProfileService>();
        // Dotąd tylko sektory ze źródła notowań (bez krajów) - świeże, więc zadanie dzienne pobrałoby je dopiero po tygodniu.
        host.FundProfiles.Set("IE00AAAAAAA1", new FundProfile { Source = "Yahoo", Sectors = new Dictionary<string, decimal> { ["Technologia"] = 1m } });
        await service.RefreshAsync();
        Assert.False((await service.GetAllAsync())[fund.Id].HasCountries);

        host.FundProfiles.Set("IE00AAAAAAA1", World); // np. kraje z Eulerpool po zapisaniu klucza
        Assert.Equal(1, await service.RefetchWithoutCountriesAsync(jan.Id));
        Assert.Equal(0.6m, (await service.GetAllAsync())[fund.Id].Countries["US"]);

        // Fundusz z krajami nie jest pytany ponownie.
        var requests = host.FundProfiles.Requests.Count;
        Assert.Equal(0, await service.RefetchWithoutCountriesAsync(jan.Id));
        Assert.Equal(requests, host.FundProfiles.Requests.Count);
    }

    [Fact]
    public async Task Weekly_refresh_keeps_previously_fetched_etf_metadata()
    {
        var (host, jan, fund) = await ScenarioAsync();
        using var disposeHost = host;
        var service = host.Get<FundProfileService>();

        // Ręczne pobranie (RefetchAsync) zapisało skład i parametry ETF (TER, AUM).
        host.FundProfiles.Set("IE00AAAAAAA1", World with { ExpenseRatioPercent = 0.22m, Aum = 12_000_000_000m, AumCurrency = "USD" });
        Assert.True(await service.RefetchAsync(jan.Id, fund.Id));
        Assert.Equal(0.22m, (await service.GetAllAsync())[fund.Id].ExpenseRatioPercent);

        // Tydzień później automatyczne odświeżenie od emitenta (bez pytania Eulerpool o metadane) zachowuje wcześniej pobrany TER i AUM.
        host.Time.Advance(TimeSpan.FromDays(8));
        host.FundProfiles.Set("IE00AAAAAAA1", World);
        Assert.Equal(1, await service.RefreshAsync());
        var refreshed = (await service.GetAllAsync())[fund.Id];
        Assert.Equal((0.22m, 12_000_000_000m, "USD"), (refreshed.ExpenseRatioPercent, refreshed.Aum, refreshed.AumCurrency));
    }

    [Fact]
    public async Task Daily_refresh_fetches_compositions_of_funds_in_use_and_keeps_them_for_a_week()
    {
        var (host, _, fund) = await ScenarioAsync();
        using var disposeHost = host;
        var service = host.Get<FundProfileService>();
        host.FundProfiles.Set("IE00AAAAAAA1", World);
        var watched = await host.AddInstrumentAsync("OTHER.DE", 50m, "EUR", type: "ETF", exchange: "GER"); // nikt go nie ma - bez pobierania

        Assert.Equal(1, await service.RefreshAsync());

        var stored = Assert.Single(await service.GetAllAsync());
        Assert.Equal((fund.Id, "Emitent", new DateOnly(2025, 9, 30), 0.6m), (stored.Key, stored.Value.Source, stored.Value.AsOf, stored.Value.Countries["US"]));
        Assert.Equal(host.Time.GetUtcNow().UtcDateTime, stored.Value.UpdatedAtUtc);
        Assert.Equal(["IE00AAAAAAA1"], host.FundProfiles.Requests); // akcje PKN i fundusz spoza operacji nie są pytane
        Assert.DoesNotContain(watched.Id, (await service.GetAllAsync()).Keys);

        // Skład świeży: kolejne przebiegi niczego nie pobierają; po tygodniu - od nowa.
        host.Time.Advance(TimeSpan.FromDays(6));
        Assert.Equal(0, await service.RefreshAsync());
        Assert.Single(host.FundProfiles.Requests);
        host.Time.Advance(TimeSpan.FromDays(2));
        Assert.Equal(1, await service.RefreshAsync());
        Assert.Equal(2, host.FundProfiles.Requests.Count);
    }

    [Fact]
    public async Task Fund_unknown_to_the_sources_is_remembered_as_empty_and_a_failing_source_keeps_the_last_composition()
    {
        var (host, _, fund) = await ScenarioAsync();
        using var disposeHost = host;
        var service = host.Get<FundProfileService>();

        Assert.Equal(0, await service.RefreshAsync()); // źródła nie znają funduszu
        Assert.True((await service.GetAllAsync())[fund.Id].IsEmpty);
        Assert.Equal(0, await service.RefreshAsync()); // pusty wpis jest świeży - bez kolejnego pytania
        Assert.Single(host.FundProfiles.Requests);

        // Na żądanie (zakładka Struktura): wpis sprzed chwili nie jest pobierany ponownie, po godzinie - tak.
        host.FundProfiles.Set("IE00AAAAAAA1", World);
        Assert.Equal(0, await service.EnsureAsync([fund.Id], force: true));
        host.Time.Advance(TimeSpan.FromHours(2));
        Assert.Equal(0, await service.EnsureAsync([fund.Id])); // bez wymuszenia wpis młodszy niż tydzień zostaje
        Assert.Equal(1, await service.EnsureAsync([fund.Id], force: true));
        Assert.False((await service.GetAllAsync())[fund.Id].IsEmpty);

        // Źródło przestało odpowiadać: zostaje ostatnio pobrany skład, a strona się nie wywraca.
        host.FundProfiles.Unavailable = true;
        host.Time.Advance(TimeSpan.FromDays(8));
        Assert.Equal(0, await service.RefreshAsync());
        Assert.Equal(0, await service.EnsureAsync([fund.Id], force: true));
        Assert.Equal(0.6m, (await service.GetAllAsync())[fund.Id].Countries["US"]);
    }

    [Fact]
    public async Task Composition_is_fetched_again_once_the_fund_gets_an_isin_and_at_once_on_request_for_one_fund()
    {
        var (host, jan, fund) = await ScenarioAsync();
        using var disposeHost = host;
        var service = host.Get<FundProfileService>();
        var repository = host.Get<IInstrumentRepository>();
        await repository.PatchAsync(new Dictionary<Guid, Action<Instrument>> { [fund.Id] = i => i.Isin = null }); // walor dodany z wyszukiwarki
        host.FundProfiles.Set("IE00AAAAAAA1", World);

        Assert.Equal(0, await service.EnsureAsync([fund.Id], force: true)); // bez ISIN źródła go nie znają - pusty wpis
        Assert.True((await service.GetAllAsync())[fund.Id].IsEmpty);

        // Użytkownik dopisuje ISIN w karcie instrumentu: skład sprzed chwili nie blokuje ponownego pobrania.
        await repository.PatchAsync(new Dictionary<Guid, Action<Instrument>> { [fund.Id] = i => i.Isin = "IE00AAAAAAA1" });
        Assert.Equal(1, await service.EnsureAsync([fund.Id], force: true));
        var stored = (await service.GetAllAsync())[fund.Id];
        Assert.Equal(("Emitent", "IE00AAAAAAA1"), (stored.Source, stored.QueriedIsin));
        Assert.Equal(0, await service.EnsureAsync([fund.Id], force: true)); // ISIN bez zmian, skład sprzed chwili
        Assert.Equal(0, await service.RefreshAsync());

        // Przycisk przy funduszu pobiera od razu, bez względu na wiek składu; konto demonstracyjne go nie ma.
        var before = host.FundProfiles.Requests.Count;
        Assert.True(await service.RefetchAsync(jan.Id, fund.Id));
        Assert.Equal(before + 1, host.FundProfiles.Requests.Count);
        host.FundProfiles.Unavailable = true;
        Assert.False(await service.RefetchAsync(jan.Id, fund.Id)); // źródło nie odpowiada - zostaje dotychczasowy skład
        Assert.Equal("Emitent", (await service.GetAllAsync())[fund.Id].Source);
        await host.Get<DemoAccountService>().SetEnabledAsync(jan.Id, true);
        var demo = (await host.Users.GetAllAsync()).Single(u => u.IsDemo);
        await Assert.ThrowsAsync<AccessDeniedException>(() => service.RefetchAsync(demo.Id, fund.Id));
    }

    [Fact]
    public async Task Exposure_of_the_portfolio_looks_through_the_fund_and_pasted_countries_replace_those_of_the_source()
    {
        var (host, jan, fund) = await ScenarioAsync();
        using var disposeHost = host;
        var service = host.Get<FundProfileService>();
        var ola = await host.RegisterAsync("ola");
        await host.Shares.ShareAsync(jan.Id, "ola", includeRedFolder: false);
        host.FundProfiles.Set("IE00AAAAAAA1", World);
        await service.RefreshAsync();
        var analytics = host.Get<PortfolioAnalyticsService>();
        var request = new PerformanceRequest { ViewerId = jan.Id, OwnerId = jan.Id };

        var exposure = await analytics.GetExposureAsync(request);

        // PKN 660 zł (Polska), fundusz 1000 zł: USA 60%, Japonia 30%, gotówka funduszu bez kraju.
        Assert.Equal([("PL", 660m), ("US", 600m), ("JP", 300m), ("", 100m)], exposure.CountryCodes.Select(c => (c.Label, c.ValuePln)));
        Assert.Contains(exposure.Sectors, s => s is { Label: "Technologia", ValuePln: 600m });
        Assert.Equal("Emitent", Assert.Single(exposure.Funds).Profile!.Source);
        Assert.Equal(["PKN", "Alfa Inc", "Beta KK", "WORLD - pozostałe pozycje"], exposure.TopLookThrough.Select(t => t.Label));

        // Właściciel wkleja kraje z tabeli emitenta: zastępują kraje ze źródła, sektory i pozycje zostają.
        var pasted = await service.SaveManualCountriesAsync(jan.Id, fund.Id, "Stany Zjednoczone\t50,5%\nGermany 40%\nInne 5%\nAtlantyda 4,5%");

        Assert.Equal((2, 90.5m), (pasted.Shares.Count, pasted.TotalPercent));
        Assert.Equal(["Atlantyda 4,5%"], pasted.Unrecognized);
        exposure = await analytics.GetExposureAsync(request);
        Assert.Equal([("PL", 660m), ("US", 505m), ("DE", 400m), ("", 95m)], exposure.CountryCodes.Select(c => (c.Label, c.ValuePln)));
        Assert.True(Assert.Single(exposure.Funds).Profile!.ManualCountries);
        Assert.Contains(exposure.Sectors, s => s is { Label: "Technologia", ValuePln: 600m });

        // Odbiorca udostępnienia widzi portfel z krajami właściciela, ale sam ich nie zmienia (własne ustawienie niczego w cudzym portfelu nie rusza).
        var shared = await analytics.GetExposureAsync(new PerformanceRequest { ViewerId = ola.Id, OwnerId = jan.Id });
        Assert.Equal(505m, shared.CountryCodes.Single(c => c.Label == "US").ValuePln);
        await service.SaveManualCountriesAsync(ola.Id, fund.Id, "Japonia 100");
        Assert.Equal(505m, (await analytics.GetExposureAsync(request)).CountryCodes.Single(c => c.Label == "US").ValuePln);

        // Puste pole przywraca kraje ze źródła.
        await service.SaveManualCountriesAsync(jan.Id, fund.Id, "  ");
        Assert.Equal(600m, (await analytics.GetExposureAsync(request)).CountryCodes.Single(c => c.Label == "US").ValuePln);
    }

    [Fact]
    public async Task Pasted_countries_are_validated_and_the_demo_account_cannot_change_them()
    {
        var (host, jan, fund) = await ScenarioAsync();
        using var disposeHost = host;
        var service = host.Get<FundProfileService>();

        await Assert.ThrowsAsync<DomainException>(() => service.SaveManualCountriesAsync(jan.Id, fund.Id, "to nie jest tabela"));
        await Assert.ThrowsAsync<DomainException>(() => service.SaveManualCountriesAsync(jan.Id, fund.Id, "USA 70\nJapan 40")); // ponad 100%
        Assert.Empty(await service.GetManualCountriesAsync(jan.Id));

        await host.Get<DemoAccountService>().SetEnabledAsync(jan.Id, true); // pierwszy zarejestrowany jest administratorem
        var demo = (await host.Users.GetAllAsync()).Single(u => u.IsDemo);
        await Assert.ThrowsAsync<AccessDeniedException>(() => service.SaveManualCountriesAsync(demo.Id, fund.Id, "USA 100"));
    }

    [Theory]
    [InlineData("Stany Zjednoczone 62,5%", "US", 0.625)]
    [InlineData("62.5 % United States", "US", 0.625)]
    [InlineData("Japan\t5,53", "JP", 0.0553)]
    [InlineData("DE; 3", "DE", 0.03)]
    [InlineData("Korea (South) - 1,2%", "KR", 0.012)]
    [InlineData("Wielka Brytania: 4%", "GB", 0.04)]
    public void Pasted_table_row_gives_the_country_and_its_share(string row, string code, double share)
    {
        var pasted = FundProfileService.ParseCountries(row);

        Assert.Equal((code, (decimal)share), (Assert.Single(pasted.Shares).Key, pasted.Shares[code]));
        Assert.Empty(pasted.Unrecognized);
    }

    [Fact]
    public void Pasted_table_skips_headers_and_the_rest_rows_and_adds_up_repeated_countries()
    {
        var pasted = FundProfileService.ParseCountries("Kraj\tUdział\nUSA 40%\nUnited States 20%\nInne 10%\nGotówka 2%\nOther 1%\n\nKraina Czarów 3%");

        Assert.Equal(0.6m, Assert.Single(pasted.Shares).Value);
        Assert.Equal(["Kraina Czarów 3%"], pasted.Unrecognized);
        Assert.Empty(FundProfileService.ParseCountries(null).Shares);
    }
}
