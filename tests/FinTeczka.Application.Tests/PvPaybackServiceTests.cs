using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Bonds;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Estates;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.Settings;
using FinTeczka.Domain.Users;
using FinTeczka.Domain.Utilities;

namespace FinTeczka.Application.Tests;

public class PvPaybackServiceTests
{
    /// <summary>Pobór 1000 kWh i oddanie 2500 kWh rocznie od uruchomienia 1.01.2023 (bez odczytów sprzed - bez autokonsumpcji).</summary>
    private static async Task<(TestHost Host, Guid UserId)> ScenarioAsync()
    {
        var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var media = host.Get<UtilityService>();
        var day = await media.SaveMeterAsync(user.Id, null, new UtilityMeterInput("Prąd dzień", UtilityMedium.Electricity, "kWh", UtilityMeterRole.Consumption));
        var dayOut = await media.SaveMeterAsync(user.Id, null,
            new UtilityMeterInput("Prąd oddany dzień", UtilityMedium.Electricity, "kWh", UtilityMeterRole.Export, day.Id, 0.8m));
        await media.SaveReadingsAsync(user.Id,
        [
            new(day.Id, new DateOnly(2022, 12, 31), 0), new(day.Id, new DateOnly(2023, 12, 31), 1000), new(day.Id, new DateOnly(2024, 12, 31), 2000),
            new(dayOut.Id, new DateOnly(2022, 12, 31), 0), new(dayOut.Id, new DateOnly(2023, 12, 31), 2500), new(dayOut.Id, new DateOnly(2024, 12, 31), 5000),
        ]);
        await host.Get<IInflationRepository>().UpsertAsync(Enumerable.Range(0, 57)
            .Select(i => new DateOnly(2021, 1, 1).AddMonths(i))
            .Select(m => new InflationRate { Year = m.Year, Month = m.Month, CpiIndex = 105m, MonthIndex = 100.4m }).ToList());
        host.Offer.SeriesPages["EDO0133"] = new TreasuryBondSeries
        {
            Series = "EDO0133", BondType = TreasuryBondType.Edo, FirstPeriodRate = 6.95m, Margin = 1.25m, EarlyRedemptionFee = 2m,
        };
        return (host, user.Id);
    }

    [Fact]
    public async Task Saved_installation_and_own_prices_give_payback_and_comparison_with_edo_from_the_start_month()
    {
        var (host, userId) = await ScenarioAsync();
        using var disposeHost = host;
        var pv = host.Get<PvPaybackService>();
        await pv.SaveAsync(userId, new PvInstallation
            {
                StartDate = new DateOnly(2023, 1, 1), CostPln = 4000, SubsidyPln = 1000, PaidInCash = true, Settlement = PvSettlement.NetMetering,
            },
            new Dictionary<int, ElectricityPrice> { [2023] = new(1.00m, 0.50m), [2024] = new(1.00m, 0.50m) }, 3m);

        var view = await pv.GetAsync(userId);
        var result = view.Result!;

        // Cały pobór (1000 kWh) odebrany z opustów (0,8 × 2500 = 2000) po 1 zł z własnej tabeli; w 2025 r. cena wbudowana TAURON G12w 1,0710 zł -
        // koszt netto 3000 zł zwraca się 7.12.2025 (2000 zł po 2024 r. + 1000 z 1071 zł).
        Assert.Equal((3000m, "EDO0133", 3m, false), (view.Installation!.NetCostPln, view.BondSeries, view.PriceGrowthPercent, view.PriceGrowthIsDefault));
        Assert.Equal([1000m, 1000m, 1071m], result.Years.Take(3).Select(y => y.Savings));
        Assert.Equal(new DateOnly(2025, 12, 7), result.SimplePayback);
        Assert.True(result.HasBondComparison);
        Assert.True(result.Years[0].BondValue > 3000m);
        Assert.True(result.BondPayback > result.SimplePayback);
        Assert.Equal(new ElectricityPrice(1.00m, 0.50m), view.Prices.Single(p => p.Year == 2023).Effective);
        Assert.Equal(ElectricityTariffs.TauronG12W[2025], view.Prices.Single(p => p.Year == 2025).Effective); // bez własnej ceny - wbudowana
    }

    [Fact]
    public async Task Without_installation_only_the_price_table_is_shown_and_invalid_data_is_rejected()
    {
        var (host, userId) = await ScenarioAsync();
        using var disposeHost = host;
        var pv = host.Get<PvPaybackService>();

        var view = await pv.GetAsync(userId);

        Assert.Null(view.Installation);
        Assert.Null(view.Result);
        Assert.True(view.PriceGrowthIsDefault);
        await Assert.ThrowsAsync<DomainException>(() => pv.SaveAsync(userId, new PvInstallation { StartDate = new DateOnly(2023, 1, 1), CostPln = 0 },
            new Dictionary<int, ElectricityPrice>(), null));
        await Assert.ThrowsAsync<DomainException>(() => pv.SaveAsync(userId, new PvInstallation { StartDate = new DateOnly(2030, 1, 1), CostPln = 1000 },
            new Dictionary<int, ElectricityPrice>(), null));
    }

    [Fact]
    public async Task Installation_connected_after_march_2022_is_settled_in_net_billing_with_the_deposit_covering_only_the_energy_part()
    {
        var (host, userId) = await ScenarioAsync();
        using var disposeHost = host;
        var pv = host.Get<PvPaybackService>();
        await pv.SaveAsync(userId, new PvInstallation { StartDate = new DateOnly(2023, 1, 1), CostPln = 4000, PaidInCash = false },
            new Dictionary<int, ElectricityPrice> { [2023] = new(1.00m, 0.50m), [2024] = new(1.00m, 0.50m) }, 3m,
            new Dictionary<int, decimal> { [2023] = 0.40m, [2024] = 0.40m });

        var view = await pv.GetAsync(userId);

        // Depozyt 2500 × 0,40 = 1000 zł (2023 - bez mnożnika 1,23); pokrywa energię czynną z 1000 kWh po 1 zł, a z nadwyżki wraca do 20% wartości
        // energii oddanej (RCEm).
        var used = Math.Min(1000m, 1000m * PvSettlements.EnergyShare(TariffZone.Peak));
        var expected = Math.Round(used + Math.Min(1000m - used, 1000m * PvSettlements.RefundShare), 2);
        Assert.Equal(PvSettlement.NetBilling, view.Result!.Settlement);
        Assert.Equal(expected, view.Result.Years[0].DepositPln);
        Assert.Equal(expected, view.Result.Years[0].Savings);
        Assert.Equal(0.40m, view.Prices.Single(p => p.Year == 2023).EffectiveExport);
        Assert.Equal(ExportPrices.Default[2025], view.Prices.Single(p => p.Year == 2025).EffectiveExport);
        Assert.Equal([PvSettlement.NetMetering, PvSettlement.NetBilling], view.Comparison!.Pv.Select(p => p.Settlement));
        Assert.True(view.Comparison.Pv[0].AnnualSavings > view.Comparison.Pv[1].AnnualSavings); // opusty zwracają cały pobór
        Assert.Empty(view.Comparison.Storage);
    }

    [Fact]
    public async Task Owned_storage_with_a_discharge_meter_is_taken_out_of_the_pv_years_and_counted_on_its_own()
    {
        var (host, userId) = await ScenarioAsync();
        using var disposeHost = host;
        var media = host.Get<UtilityService>();
        var discharge = await media.SaveMeterAsync(userId, null,
            new UtilityMeterInput("Magazyn rozładowanie", UtilityMedium.Electricity, "kWh", UtilityMeterRole.StorageDischarge));
        await media.SaveReadingsAsync(userId, [new(discharge.Id, new DateOnly(2024, 6, 30), 0), new(discharge.Id, new DateOnly(2024, 12, 31), 500)]);
        var pv = host.Get<PvPaybackService>();
        await pv.SaveAsync(userId, new PvInstallation
            {
                StartDate = new DateOnly(2023, 1, 1), CostPln = 4000, PaidInCash = false, Settlement = PvSettlement.NetMetering,
            },
            new Dictionary<int, ElectricityPrice> { [2023] = new(1.00m, 0.50m), [2024] = new(1.00m, 0.50m) }, 3m);
        await pv.SaveStorageAsync(userId, new PvStorage { CapacityKwh = 10, EfficiencyPercent = 90, CostPln = 15000, StartDate = new DateOnly(2024, 6, 30) });

        var view = await pv.GetAsync(userId);

        // 2024: z licznika 500 kWh z magazynu (ładowanie 500 / 0,9) - bez magazynu pobór 1500 kWh, oddanie 2500 + 555,556 kWh.
        var year = view.Result!.Years.Single(y => y.Year == 2024 && !y.Projected);
        Assert.Equal((1500m, 3055.556m), (year.Imported, year.Exported));
        Assert.Contains("Magazyn rozładowanie", view.StorageSource);
        var owned = Assert.Single(view.Comparison!.Storage, s => s.Kind == PvStorageScenarioKind.Owned);
        Assert.Equal(new DateOnly(2024, 6, 30), owned.From);
        Assert.Contains(view.Comparison.Storage, s => s.Kind == PvStorageScenarioKind.FromPvStart);
        Assert.Null(owned.Outcomes.Single(o => o.Settlement == PvSettlement.NetMetering).Payback); // opusty z nadwyżką - magazyn się nie zwraca

        await Assert.ThrowsAsync<DomainException>(() => pv.SaveStorageAsync(userId, new PvStorage { CapacityKwh = 0, CostPln = 1000 }));
        await Assert.ThrowsAsync<DomainException>(() => pv.SaveStorageAsync(userId,
            new PvStorage { CapacityKwh = 5, CostPln = 1000, StartDate = new DateOnly(2030, 1, 1) }));
        await pv.SaveStorageAsync(userId, null);
        Assert.Null((await pv.GetAsync(userId)).Storage);
    }

    [Fact]
    public async Task Each_estate_has_its_own_installation_and_the_shared_one_of_older_versions_moves_to_the_first_estate_saved()
    {
        var (host, userId) = await ScenarioAsync();
        using var disposeHost = host;
        var pv = host.Get<PvPaybackService>();
        var settings = host.Get<SettingsService>();
        var house = await host.Estates.SaveEstateAsync(userId, null, new EstateInput("Dom", EstateKind.House));
        var cottage = await host.Estates.SaveEstateAsync(userId, null, new EstateInput("Domek", EstateKind.House));
        var noPrices = new Dictionary<int, ElectricityPrice>();
        // Zapis starszych wersji: jedna instalacja i jeden magazyn na użytkownika (bez nieruchomości).
        await pv.SaveAsync(userId, new PvInstallation { StartDate = new DateOnly(2020, 6, 1), CostPln = 20000, Settlement = PvSettlement.NetMetering }, noPrices, null);
        await pv.SaveStorageAsync(userId, new PvStorage { CapacityKwh = 10, EfficiencyPercent = 90, CostPln = 15000 });

        // Do pierwszego zapisu w którejś nieruchomości obie pokazują wspólną instalację (jak dawniej).
        Assert.Equal(PvSettlement.NetMetering, await pv.GetSettlementAsync(userId, house.Id));
        Assert.Equal(PvSettlement.NetMetering, await pv.GetSettlementAsync(userId, cottage.Id));

        await pv.SaveAsync(userId, new PvInstallation { StartDate = new DateOnly(2023, 1, 1), CostPln = 30000 }, noPrices, null, estateId: cottage.Id);

        // Domek ma własną instalację (net-billing z dnia uruchomienia) i przejęty magazyn; wspólny zapis zniknął z domu i widoku bez nieruchomości.
        var inCottage = await pv.GetAsync(userId, cottage.Id);
        Assert.Equal((new DateOnly(2023, 1, 1), PvSettlement.NetBilling), (inCottage.Installation!.StartDate, inCottage.Installation.EffectiveSettlement));
        Assert.Equal(10m, inCottage.Storage!.CapacityKwh);
        Assert.Null((await pv.GetAsync(userId, house.Id)).Installation);
        Assert.Null(await pv.GetSettlementAsync(userId));

        await pv.SaveAsync(userId, new PvInstallation { StartDate = new DateOnly(2020, 6, 1), CostPln = 20000, Settlement = PvSettlement.NetMetering }, noPrices, null,
            estateId: house.Id);
        await pv.SaveStorageAsync(userId, new PvStorage { CapacityKwh = 5, EfficiencyPercent = 90, CostPln = 9000 }, house.Id);

        Assert.Equal((PvSettlement.NetMetering, PvSettlement.NetBilling),
            (await pv.GetSettlementAsync(userId, house.Id), await pv.GetSettlementAsync(userId, cottage.Id)));
        Assert.Equal((5m, 10m), ((await pv.GetAsync(userId, house.Id)).Storage!.CapacityKwh, (await pv.GetAsync(userId, cottage.Id)).Storage!.CapacityKwh));
        Assert.Equal(KeyArea.Media, SettingKeys.AreaOf(SettingKeys.PvInstallationOf(house.Id)));
        Assert.Equal(KeyArea.Media, SettingKeys.AreaOf(SettingKeys.PvStorageOf(house.Id)));

        // Usunięcie nieruchomości usuwa też opis jej instalacji i magazynu.
        await host.Estates.DeleteEstateAsync(userId, cottage.Id);
        Assert.True(string.IsNullOrEmpty(await settings.GetUserSettingAsync(userId, SettingKeys.PvInstallationOf(cottage.Id))));
        Assert.True(string.IsNullOrEmpty(await settings.GetUserSettingAsync(userId, SettingKeys.PvStorageOf(cottage.Id))));
        Assert.Equal(PvSettlement.NetMetering, await pv.GetSettlementAsync(userId, house.Id));
    }
}
