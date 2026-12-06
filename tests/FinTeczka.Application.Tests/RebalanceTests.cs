using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Portfolio.Analytics;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Tests;

/// <summary>Docelowa struktura portfela i rebalansowanie (Opis.txt pkt 57).</summary>
public class RebalanceTests
{
    private static readonly string Stock = AllocationClasses.Key(InstrumentType.Stock);

    [Fact]
    public async Task Rebalancing_uses_the_owners_targets_for_the_viewed_portfolio_and_estimates_the_tax_of_sales()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var anna = await host.RegisterAsync("anna");
        var analytics = host.Get<PortfolioAnalyticsService>();
        var account = await host.CreateAccountAsync(jan.Id, "Główne");
        await host.DepositAsync(jan.Id, account, 10_000m, new DateTime(2025, 9, 1));
        var stock = await host.AddInstrumentAsync("AAA.WA", 100m, "PLN", exchange: "WSE");
        await host.TradeAsync(jan.Id, account, stock, TransactionType.Buy, 60, 50m, new DateTime(2025, 9, 2, 10, 0, 0));
        var request = new PerformanceRequest { ViewerId = jan.Id, OwnerId = jan.Id };

        // Bez celów nie ma planu; cele muszą dawać 100% i dotyczyć znanych klas.
        Assert.Null((await analytics.GetRebalanceAsync(request, 0m, false)).Plan);
        await Assert.ThrowsAsync<DomainException>(() => analytics.SaveTargetAllocationAsync(jan.Id, new Dictionary<string, decimal> { [Stock] = 70m }));
        await Assert.ThrowsAsync<DomainException>(() => analytics.SaveTargetAllocationAsync(jan.Id, new Dictionary<string, decimal> { ["Dom"] = 100m }));
        await analytics.SaveTargetAllocationAsync(jan.Id, new Dictionary<string, decimal> { [Stock] = 70m, [AllocationClasses.Cash] = 30m });

        // Akcje 6 000 zł (60 × 100), gotówka 7 000 zł: cel akcji 9 100 zł - z gotówki ponad cel 3 100 zł na akcje, bez sprzedaży.
        var plan = (await analytics.GetRebalanceAsync(request, 0m, false)).Plan!;
        Assert.Equal([(Stock, 6_000m, 3_100m), (AllocationClasses.Cash, 7_000m, -3_100m)], plan.Lines.Select(l => (l.Class, l.ValuePln, l.TradePln)));
        // Dopłata 7 000 zł: razem 20 000 zł, cel akcji 14 000 zł - brakuje 8 000 zł, gotówki jest o 1 000 zł za dużo.
        var withMoney = (await analytics.GetRebalanceAsync(request, 7_000m, false)).Plan!;
        Assert.Equal([8_000m, -1_000m], withMoney.Lines.Select(l => l.TradePln));

        // Odwrotne cele wymagają sprzedaży: akcje do 2 600 zł - sprzedaż 3 400 zł z partii kupionej po 50 zł → zysk 1 700 zł, podatek 19%.
        await analytics.SaveTargetAllocationAsync(jan.Id, new Dictionary<string, decimal> { [Stock] = 20m, [AllocationClasses.Cash] = 80m });
        var selling = (await analytics.GetRebalanceAsync(request, 0m, true)).Plan!;
        var sale = Assert.Single(selling.Sales);
        Assert.Equal(("AAA", 3_400m, 1_700m, true, 323m), (sale.Symbol, sale.AmountPln, sale.GainPln, sale.Taxable, selling.TaxPln));

        // Widz udostępnionego portfela widzi plan właściciela; bez udostępnienia - brak dostępu. Własnych celów Anna nie ma.
        await Assert.ThrowsAsync<AccessDeniedException>(() => analytics.GetRebalanceAsync(new PerformanceRequest { ViewerId = anna.Id, OwnerId = jan.Id }, 0m, false));
        await host.Shares.ShareAsync(jan.Id, "anna", includeRedFolder: false);
        Assert.Equal(20m, (await analytics.GetRebalanceAsync(new PerformanceRequest { ViewerId = anna.Id, OwnerId = jan.Id }, 0m, false)).Targets[Stock]);
        Assert.Empty((await analytics.GetRebalanceAsync(new PerformanceRequest { ViewerId = anna.Id, OwnerId = anna.Id }, 0m, false)).Targets);

        // Pusty plan usuwa cele; konto demonstracyjne ich nie zmienia.
        await analytics.SaveTargetAllocationAsync(jan.Id, new Dictionary<string, decimal>());
        Assert.Null((await analytics.GetRebalanceAsync(request, 0m, false)).Plan);
        await host.Get<IUserRepository>().PatchAsync(anna.Id, u => u.IsDemo = true);
        await Assert.ThrowsAsync<AccessDeniedException>(() => analytics.SaveTargetAllocationAsync(anna.Id, new Dictionary<string, decimal> { [Stock] = 100m }));
    }

    [Fact]
    public async Task Funds_get_a_composition_from_the_owner_and_are_then_split_into_asset_classes()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var anna = await host.RegisterAsync("anna");
        var analytics = host.Get<PortfolioAnalyticsService>();
        var account = await host.CreateAccountAsync(jan.Id, "Główne");
        await host.DepositAsync(jan.Id, account, 20_000m, new DateTime(2025, 9, 1));
        var stock = await host.AddInstrumentAsync("AAA.WA", 100m, "PLN", exchange: "WSE");
        var etf = await host.AddInstrumentAsync("VAGF.DE", 100m, "PLN", type: "ETF", exchange: "GER");
        await host.TradeAsync(jan.Id, account, stock, TransactionType.Buy, 50, 100m, new DateTime(2025, 9, 2, 10, 0, 0));
        await host.TradeAsync(jan.Id, account, etf, TransactionType.Buy, 100, 100m, new DateTime(2025, 9, 2, 11, 0, 0));
        var request = new PerformanceRequest { ViewerId = jan.Id, OwnerId = jan.Id };
        var bond = AllocationClasses.Key(InstrumentType.Bond);
        await analytics.SaveTargetAllocationAsync(jan.Id, new Dictionary<string, decimal> { [Stock] = 60m, [bond] = 20m, [AllocationClasses.Cash] = 20m });

        // Bez składu fundusz jest w klasie „ETF” (poza planem) i widać go na liście funduszy - także bez celów.
        var before = await analytics.GetRebalanceAsync(request, 0m, false);
        Assert.Equal((etf.Id, 10_000m, null), (before.Funds.Single().Instrument.Id, before.Funds.Single().ValuePln, before.Funds.Single().Composition));
        Assert.Contains(before.Plan!.Lines, l => l.Class == AllocationClasses.Key(InstrumentType.Etf) && l.TargetPercent is null);

        // Skład musi dawać 100%, dotyczyć znanych składników i funduszu albo ETF-u.
        await Assert.ThrowsAsync<DomainException>(() => analytics.SaveFundCompositionAsync(jan.Id, etf.Id, new Dictionary<string, decimal> { [Stock] = 70m }));
        await Assert.ThrowsAsync<DomainException>(() => analytics.SaveFundCompositionAsync(jan.Id, etf.Id, new Dictionary<string, decimal> { ["Etf"] = 100m }));
        await Assert.ThrowsAsync<DomainException>(() => analytics.SaveFundCompositionAsync(jan.Id, stock.Id, new Dictionary<string, decimal> { [Stock] = 100m }));
        await analytics.SaveFundCompositionAsync(jan.Id, etf.Id, new Dictionary<string, decimal> { [Stock] = 80m, [bond] = 20m });

        var after = await analytics.GetRebalanceAsync(request, 0m, false);
        Assert.Equal([(Stock, 13_000m, 8_000m), (bond, 2_000m, 2_000m), (AllocationClasses.Cash, 5_000m, 0m)],
            after.Plan!.Lines.Select(l => (l.Class, l.ValuePln, l.ViaFundsPln))); // akcje: 5 000 zł wprost i 8 000 zł przez fundusz
        Assert.Equal(80m, after.Funds.Single().Composition![Stock]);
        // Oglądający udostępniony portfel widzi skład właściciela, własny portfel ma własne składy.
        await host.Shares.ShareAsync(jan.Id, "anna", includeRedFolder: false);
        Assert.Equal(80m, (await analytics.GetRebalanceAsync(new PerformanceRequest { ViewerId = anna.Id, OwnerId = jan.Id }, 0m, false)).Funds.Single().Composition![Stock]);

        // Propozycja składu ze źródła notowań i usunięcie składu.
        host.Calendar.SetComposition("VAGF.DE", new Dictionary<string, decimal> { [Stock] = 79m, [bond] = 20m, [AllocationClasses.Cash] = 1m });
        Assert.Equal(79m, (await analytics.SuggestFundCompositionAsync(etf.Id))![Stock]);
        Assert.Null(await analytics.SuggestFundCompositionAsync(stock.Id));
        await analytics.SaveFundCompositionAsync(jan.Id, etf.Id, new Dictionary<string, decimal>());
        Assert.Null((await analytics.GetRebalanceAsync(request, 0m, false)).Funds.Single().Composition);
    }
}
