using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Portfolio.Analytics;

namespace FinTeczka.Domain.Tests;

/// <summary>Rebalansowanie do docelowej struktury (Opis.txt pkt 57).</summary>
public class RebalancerTests
{
    private static readonly string Stock = AllocationClasses.Key(InstrumentType.Stock);
    private static readonly string Bonds = AllocationClasses.Key(InstrumentType.TreasuryBond);
    private static readonly Dictionary<string, decimal> Targets = new() { [Stock] = 50m, [Bonds] = 40m, [AllocationClasses.Cash] = 10m };

    private static RebalanceHolding Holding(string symbol, string kind, bool taxable, params (decimal Value, decimal Cost)[] lots) =>
        new(symbol, taxable ? "Zwykłe" : "IKE", kind, lots.Sum(l => l.Value), taxable, lots.Select(l => new RebalanceLot(l.Value, l.Cost)).ToList());

    [Fact]
    public void Contribution_goes_to_the_classes_below_their_target_in_proportion_to_what_is_missing()
    {
        RebalanceHolding[] holdings = [Holding("AAA", Stock, true, (60_000m, 40_000m)), Holding("EDO", Bonds, true, (30_000m, 28_000m))];

        // 100 000 zł + dopłata 20 000 zł: cele 60 / 48 / 12 tys. - akcje już ponad cel, brakuje 18 tys. obligacji i 2 tys. gotówki.
        var plan = Rebalancer.Plan(holdings, 10_000m, Targets, 20_000m, withSales: false);

        Assert.Equal([(Stock, 60_000m, 60m, 50m, 0m), (Bonds, 30_000m, 30m, 40m, 18_000m), (AllocationClasses.Cash, 10_000m, 10m, 10m, 2_000m)],
            plan.Lines.Select(l => (l.Class, l.ValuePln, l.SharePercent, l.TargetPercent!.Value, l.TradePln)));
        Assert.Equal((120_000m, 10m, 0m), (plan.ManagedPln, plan.MaxDeviationPoints, plan.TaxPln));
        Assert.Empty(plan.Sales);
        Assert.Equal(["Akcje", "Obligacje skarbowe", "Gotówka"], plan.Lines.Select(l => AllocationClasses.Label(l.Class)));

        // Bez dopłaty do podziału jest gotówka ponad swój cel: 30 tys. przy celu 10 tys. - po 10 tys. na akcje i obligacje.
        var fromCash = Rebalancer.Plan([Holding("AAA", Stock, true, (40_000m, 30_000m)), Holding("EDO", Bonds, true, (30_000m, 28_000m))], 30_000m, Targets, 0m, false);
        Assert.Equal([10_000m, 10_000m, -20_000m], fromCash.Lines.Select(l => l.TradePln));
        // Portfel już w celu - nic do zrobienia.
        var balanced = Rebalancer.Plan([Holding("AAA", Stock, true, (50_000m, 30_000m)), Holding("EDO", Bonds, true, (40_000m, 38_000m))], 10_000m, Targets, 0m, false);
        Assert.All(balanced.Lines, l => Assert.Equal(0m, l.TradePln));
    }

    [Fact]
    public void Sales_bring_every_class_to_its_target_starting_with_the_cheapest_tax()
    {
        RebalanceHolding[] holdings =
        [
            // Zwykłe konto: 40 tys. zł z dwóch partii - starsza z dużym zyskiem; IKE: 20 tys. zł bez podatku; strata 5 tys. zł na zwykłym.
            Holding("ZYSK", Stock, true, (20_000m, 5_000m), (20_000m, 15_000m)),
            Holding("IKE", Stock, false, (20_000m, 12_000m)),
            Holding("STRATA", Stock, true, (5_000m, 9_000m)),
            Holding("EDO", Bonds, true, (20_000m, 19_000m)),
        ];

        // 65 tys. akcji, 20 tys. obligacji, 15 tys. gotówki = 100 tys.: akcje do 50 tys. (sprzedaż 15 tys.), obligacje +20 tys., gotówka -5 tys.
        var plan = Rebalancer.Plan(holdings, 15_000m, Targets, 0m, withSales: true);

        Assert.Equal([-15_000m, 20_000m, -5_000m], plan.Lines.Select(l => l.TradePln));
        // Najpierw strata (obniża podatek), potem konto bez podatku; pozycja z zyskiem zostaje nietknięta.
        Assert.Equal([("STRATA", 5_000m, -4_000m, true), ("IKE", 10_000m, 4_000m, false)], plan.Sales.Select(s => (s.Symbol, s.AmountPln, s.GainPln, s.Taxable)));
        Assert.Equal((-4_000m, 0m), (plan.TaxableGainPln, plan.TaxPln));

        // Sama pozycja z zyskiem: schodzi najstarsza partia - 10 tys. zł wartości o koszcie 2,5 tys. zł → zysk 7,5 tys. zł, podatek 19%.
        // (40 tys. akcji i 20 tys. obligacji, cel po połowie - akcje do 30 tys.)
        var taxed = Rebalancer.Plan([holdings[0], holdings[3]], 0m, new Dictionary<string, decimal> { [Stock] = 50m, [Bonds] = 50m }, 0m, true);
        var sale = Assert.Single(taxed.Sales);
        Assert.Equal(("ZYSK", 10_000m, 7_500m, 1_425m), (sale.Symbol, sale.AmountPln, sale.GainPln, taxed.TaxPln));

        // Podpowiedź sprzedaży niesie walor pozycji - symbol jest linkiem do jego strony.
        var walor = Guid.NewGuid();
        var linked = Rebalancer.Plan([holdings[0] with { InstrumentId = walor }, holdings[3]], 0m, new Dictionary<string, decimal> { [Stock] = 50m, [Bonds] = 50m }, 0m, true);
        Assert.Equal(walor, Assert.Single(linked.Sales).InstrumentId);
    }

    [Fact]
    public void Classes_outside_the_plan_stay_untouched_and_targets_are_normalized()
    {
        var crypto = AllocationClasses.Key(InstrumentType.Crypto);
        RebalanceHolding[] holdings = [Holding("AAA", Stock, true, (30_000m, 20_000m)), Holding("BTC", crypto, true, (20_000m, 5_000m))];

        // Plan obejmuje akcje i gotówkę (cele 3:1, nie w procentach): z 80 tys. zł objętych planem 60 tys. na akcje; krypto poza planem.
        var plan = Rebalancer.Plan(holdings, 50_000m, new Dictionary<string, decimal> { [Stock] = 3m, [AllocationClasses.Cash] = 1m }, 0m, true);

        Assert.Equal([(Stock, 75m, 30_000m), (AllocationClasses.Cash, 25m, -30_000m)], plan.Lines.Take(2).Select(l => (l.Class, l.TargetPercent!.Value, l.TradePln)));
        var outside = plan.Lines[2];
        Assert.Equal((crypto, null, null, 0m, 20m), (outside.Class, outside.TargetPercent, outside.DeviationPoints, outside.TradePln, outside.SharePercent));
        Assert.Empty(plan.Sales); // gotówka to nie sprzedaż
    }

    [Fact]
    public void Fund_with_a_composition_counts_towards_the_classes_of_its_components()
    {
        var etf = AllocationClasses.Key(InstrumentType.Etf);
        var bond = AllocationClasses.Key(InstrumentType.Bond);
        var mixed = Holding("VAGF", etf, true, (50_000m, 40_000m)) with { Composition = new Dictionary<string, decimal> { [Stock] = 80m, [bond] = 20m } };
        var gold = Holding("GOLD", etf, true, (10_000m, 9_000m)); // bez składu - zostaje w klasie „ETF”
        RebalanceHolding[] holdings = [Holding("AAA", Stock, true, (40_000m, 30_000m)), mixed, gold];
        var targets = new Dictionary<string, decimal> { [Stock] = 60m, [bond] = 30m, [etf] = 10m };

        var plan = Rebalancer.Plan(holdings, 0m, targets, 0m, withSales: true);

        // Akcje: 40 000 zł wprost i 40 000 zł przez fundusz; obligacje: 10 000 zł przez fundusz; „ETF”: tylko fundusz bez składu.
        Assert.Equal([(Stock, 80_000m, 40_000m, -20_000m), (bond, 10_000m, 10_000m, 20_000m), (etf, 10_000m, 0m, 0m)],
            plan.Lines.Select(l => (l.Class, l.ValuePln, l.ViaFundsPln, l.TradePln)));
        // Sprzedaż akcji: kandydują akcje i fundusz, którego akcje są głównym składnikiem - najpierw pozycja o mniejszym zysku na złotówkę (fundusz: 20%, akcje: 25%).
        var sale = Assert.Single(plan.Sales);
        Assert.Equal(("VAGF", Stock, 20_000m), (sale.Symbol, sale.Class, sale.AmountPln));
        Assert.Equal(Stock, mixed.MainClass);
        Assert.Equal(etf, gold.MainClass);
        Assert.True(AllocationClasses.CanSplit(InstrumentType.Fund) && !AllocationClasses.CanSplit(InstrumentType.Stock));
    }

    [Fact]
    public void Cash_held_inside_a_fund_is_added_to_the_cash_on_accounts()
    {
        var fund = Holding("MM", AllocationClasses.Key(InstrumentType.Fund), true, (20_000m, 20_000m)) with
        {
            Composition = new Dictionary<string, decimal> { [AllocationClasses.Cash] = 50m, [Stock] = 50m },
        };

        var plan = Rebalancer.Plan([fund], 10_000m, new Dictionary<string, decimal> { [Stock] = 50m, [AllocationClasses.Cash] = 50m }, 0m, withSales: false);

        Assert.Equal([(Stock, 10_000m), (AllocationClasses.Cash, 20_000m)], plan.Lines.Select(l => (l.Class, l.ValuePln)));
        Assert.Equal(5_000m, plan.Lines[0].TradePln); // gotówka ponad cel (15 000 zł) idzie na akcje
    }
}
