using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Instruments;

namespace FinTeczka.Application.Tests;

public class SettingsServiceTests
{
    [Fact]
    public async Task Price_chart_style_defaults_to_candles_is_kept_per_user_and_the_shared_demo_account_cannot_change_it()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var jan = await host.RegisterAsync("jan");

        Assert.Equal(PriceChartStyle.Candles, await host.Settings.GetPriceChartStyleAsync(jan.Id));
        await host.Settings.SetPriceChartStyleAsync(jan.Id, PriceChartStyle.Line);
        Assert.Equal((PriceChartStyle.Line, PriceChartStyle.Candles),
            (await host.Settings.GetPriceChartStyleAsync(jan.Id), await host.Settings.GetPriceChartStyleAsync(admin.Id)));

        // Konto demonstracyjne jest wspólne dla gości - wybór jednego nie zmienia wykresu pozostałym.
        await host.Get<DemoAccountService>().SetEnabledAsync(admin.Id, true);
        var demo = (await host.Users.GetAllAsync()).Single(u => u.IsDemo);
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Settings.SetPriceChartStyleAsync(demo.Id, PriceChartStyle.Line));
        Assert.Equal(PriceChartStyle.Candles, await host.Settings.GetPriceChartStyleAsync(demo.Id));
    }

    [Fact]
    public async Task Performance_period_is_kept_per_user_and_the_shared_demo_account_cannot_change_it()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var jan = await host.RegisterAsync("jan");

        Assert.Null(await host.Settings.GetPerformancePeriodAsync(jan.Id));
        await host.Settings.SetPerformancePeriodAsync(jan.Id, "1R");
        Assert.Equal(("1R", (string?)null), (await host.Settings.GetPerformancePeriodAsync(jan.Id), await host.Settings.GetPerformancePeriodAsync(admin.Id)));

        // Konto demonstracyjne jest wspólne dla gości - wybór jednego nie zmienia okresu pozostałym.
        await host.Get<DemoAccountService>().SetEnabledAsync(admin.Id, true);
        var demo = (await host.Users.GetAllAsync()).Single(u => u.IsDemo);
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Settings.SetPerformancePeriodAsync(demo.Id, "1R"));
        Assert.Null(await host.Settings.GetPerformancePeriodAsync(demo.Id));
    }

    [Fact]
    public async Task Instrument_types_chosen_in_the_catalog_filter_are_kept_per_user_but_not_for_the_shared_demo_account()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var jan = await host.RegisterAsync("jan");

        Assert.Empty(await host.Settings.GetCatalogTypesAsync(jan.Id)); // bez wyboru - wszystkie rodzaje
        await host.Settings.SetCatalogTypesAsync(jan.Id, [InstrumentType.Etf, InstrumentType.Stock, InstrumentType.Etf]);
        Assert.Equal([InstrumentType.Stock, InstrumentType.Etf], await host.Settings.GetCatalogTypesAsync(jan.Id));
        Assert.Empty(await host.Settings.GetCatalogTypesAsync(admin.Id));
        await host.Settings.SetCatalogTypesAsync(jan.Id, []);
        Assert.Empty(await host.Settings.GetCatalogTypesAsync(jan.Id));

        await host.Get<DemoAccountService>().SetEnabledAsync(admin.Id, true);
        var demo = (await host.Users.GetAllAsync()).Single(u => u.IsDemo);
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Settings.SetCatalogTypesAsync(demo.Id, [InstrumentType.Stock]));
    }

    [Fact]
    public async Task Unheld_bonds_are_hidden_in_the_catalog_by_default_and_the_choice_is_kept_per_user_but_not_for_the_shared_demo_account()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var jan = await host.RegisterAsync("jan");

        Assert.False(await host.Settings.GetShowUnheldBondsAsync(jan.Id));
        await host.Settings.SetShowUnheldBondsAsync(jan.Id, true);
        Assert.Equal((true, false), (await host.Settings.GetShowUnheldBondsAsync(jan.Id), await host.Settings.GetShowUnheldBondsAsync(admin.Id)));
        await host.Settings.SetShowUnheldBondsAsync(jan.Id, false);
        Assert.False(await host.Settings.GetShowUnheldBondsAsync(jan.Id));

        await host.Get<DemoAccountService>().SetEnabledAsync(admin.Id, true);
        var demo = (await host.Users.GetAllAsync()).Single(u => u.IsDemo);
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Settings.SetShowUnheldBondsAsync(demo.Id, true));
        Assert.False(await host.Settings.GetShowUnheldBondsAsync(demo.Id));
    }

    [Fact]
    public async Task Held_only_catalog_filter_is_off_by_default_and_kept_per_user_but_not_for_the_shared_demo_account()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var jan = await host.RegisterAsync("jan");

        Assert.False(await host.Settings.GetCatalogHeldOnlyAsync(jan.Id));
        await host.Settings.SetCatalogHeldOnlyAsync(jan.Id, true);
        Assert.Equal((true, false), (await host.Settings.GetCatalogHeldOnlyAsync(jan.Id), await host.Settings.GetCatalogHeldOnlyAsync(admin.Id)));
        await host.Settings.SetCatalogHeldOnlyAsync(jan.Id, false);
        Assert.False(await host.Settings.GetCatalogHeldOnlyAsync(jan.Id));

        await host.Get<DemoAccountService>().SetEnabledAsync(admin.Id, true);
        var demo = (await host.Users.GetAllAsync()).Single(u => u.IsDemo);
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Settings.SetCatalogHeldOnlyAsync(demo.Id, true));
        Assert.False(await host.Settings.GetCatalogHeldOnlyAsync(demo.Id));
    }

    [Fact]
    public async Task Last_seen_release_is_kept_per_user_and_blocked_for_the_shared_demo_account()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var jan = await host.RegisterAsync("jan");

        Assert.Null(await host.Settings.GetLastSeenReleaseAsync(jan.Id));
        await host.Settings.SetLastSeenReleaseAsync(jan.Id, "v2026-12-09");
        Assert.Equal(("v2026-12-09", (string?)null), (await host.Settings.GetLastSeenReleaseAsync(jan.Id), await host.Settings.GetLastSeenReleaseAsync(admin.Id)));

        await host.Get<DemoAccountService>().SetEnabledAsync(admin.Id, true);
        var demo = (await host.Users.GetAllAsync()).Single(u => u.IsDemo);
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Settings.SetLastSeenReleaseAsync(demo.Id, "v2026-12-09"));
        Assert.Null(await host.Settings.GetLastSeenReleaseAsync(demo.Id));
    }
}
