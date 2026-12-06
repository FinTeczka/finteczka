using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Tax;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Tests;

/// <summary>Podatek od spadków USA z portfela: walory spółek z USA ze wszystkich rachunków i punkt w pierwszych krokach czerwonej teczki.</summary>
public class UsEstateTaxServiceTests
{
    [Fact]
    public async Task Us_shares_from_all_accounts_over_60000_usd_give_the_estimated_tax_and_a_first_step_for_the_family()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var standard = await host.CreateAccountAsync(jan.Id, "Zwykłe", BrokerKind.InteractiveBrokers, AccountWrapper.Standard, "USD");
        var ike = await host.CreateAccountAsync(jan.Id, "IKE", BrokerKind.Xtb, AccountWrapper.Ike, "USD");
        var repository = host.Get<IInstrumentRepository>();
        var foo = await host.AddInstrumentAsync("FOO", 500m, "USD");
        var adr = await host.AddInstrumentAsync("TSX", 150m, "USD");
        (foo.Country, adr.Isin, adr.Country) = ("US", "US0000000003", "TW");
        await repository.UpdateAsync(foo);
        await repository.UpdateAsync(adr);
        var day = new DateTime(2025, 10, 1);
        await host.DepositAsync(jan.Id, standard, 200_000m, day, "USD");
        await host.DepositAsync(jan.Id, ike, 50_000m, day, "USD");
        await host.TradeAsync(jan.Id, standard, foo, TransactionType.Buy, 150, 500m, day, cashCurrency: "USD");
        await host.TradeAsync(jan.Id, ike, foo, TransactionType.Buy, 50, 500m, day, cashCurrency: "USD");
        await host.TradeAsync(jan.Id, standard, adr, TransactionType.Buy, 10, 150m, day, cashCurrency: "USD");

        var estimate = await host.Get<UsEstateTaxService>().GetAsync(jan.Id, jan.Id);

        var position = Assert.Single(estimate.Positions);
        Assert.Equal((100_000m, 2), (position.ValueUsd, position.Accounts.Count)); // 200 akcji z dwóch rachunków, także z IKE
        Assert.Equal((true, 40_000m, 10_800m), (estimate.OverThreshold, estimate.ExcessUsd, estimate.TaxUsd));
        // Interactive Brokers (zaświadczenie IRS przy wydaniu) 75 000 USD - ponad próg; IKE w XTB 25 000 USD - poniżej; podatek od całości.
        Assert.Equal((75_000m, 25_000m), (estimate.AtUsBrokersUsd, estimate.ElsewhereUsd));
        // Złote tym samym kursem co wycena portfela: suma w złotych z przeliczenia dolarów = suma wartości walorów w złotych.
        Assert.NotNull(estimate.UsdPln);
        Assert.Equal(estimate.SitusPln, estimate.Pln(estimate.SitusUsd));
        Assert.Equal(Math.Round(40_000m * estimate.UsdPln!.Value, 2), estimate.Pln(estimate.ExcessUsd));
        Assert.Equal(UsSitus.Uncertain, Assert.Single(estimate.Uncertain).Situs); // ADR poza sumą

        var report = await host.Get<RedFolderService>().BuildReportAsync(jan.Id, jan.Id);
        // Osobno rachunki u brokerów z USA (zaświadczenie IRS), u polskich i europejskich (polskie dokumenty) i zastrzeżenie o przepisach i praktyce.
        Assert.Contains(report.FirstSteps, s => s.StartsWith("Akcje spółek z USA u brokerów z USA", StringComparison.Ordinal) && s.Contains("75", StringComparison.Ordinal)
                                                && s.Contains("Form 706-NA", StringComparison.Ordinal));
        Assert.Contains(report.FirstSteps, s => s.StartsWith("Akcje spółek z USA u brokerów polskich i europejskich", StringComparison.Ordinal)
                                                && s.Contains("polskich dokumentów", StringComparison.Ordinal));
        Assert.Contains(report.FirstSteps, s => s.StartsWith("Zastrzeżenie:", StringComparison.Ordinal) && s.Contains("praktyką, a nie zwolnieniem", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Portfolio_without_us_shares_has_no_estate_tax_step()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");

        Assert.Empty((await host.Get<UsEstateTaxService>().GetAsync(jan.Id, jan.Id)).Positions);
        Assert.DoesNotContain((await host.Get<RedFolderService>().BuildReportAsync(jan.Id, jan.Id)).FirstSteps,
            s => s.Contains("USA", StringComparison.Ordinal));
    }
}
