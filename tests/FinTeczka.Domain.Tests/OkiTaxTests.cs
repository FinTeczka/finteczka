using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Tax;

namespace FinTeczka.Domain.Tests;

/// <summary>Podatek od wartości aktywów OKI (ustawa z 3.07.2026, Opis.txt pkt 80).</summary>
public class OkiTaxTests
{
    [Fact]
    public void Exemptions_take_savings_up_to_25_thousand_then_domestic_up_to_100_thousand_in_total()
    {
        // 120 000 zł w polskich akcjach: zwolnione 100 000, podatek 0,85% × 20 000 = 170 zł (przykład z omówień ustawy).
        var shares = OkiTax.Calculate(2027, [0m, 120_000m, 0m]);
        Assert.Equal((100_000m, 20_000m, 0.0085m, true, 170m), (shares.DomesticExemption, shares.TaxBase, shares.Rate, shares.RateKnown, shares.Tax));

        // 30 000 oszczędności + 90 000 krajowych: 25 000 + 75 000 zwolnienia.
        var mixed = OkiTax.Calculate(2027, [30_000m, 90_000m, 0m]);
        Assert.Equal((25_000m, 75_000m, 20_000m), (mixed.SavingsExemption, mixed.DomesticExemption, mixed.TaxBase));

        // Aktywa bez zwolnienia (np. zagraniczne akcje) w całości w podstawie.
        Assert.Equal(425m, OkiTax.Calculate(2027, [0m, 50_000m, 50_000m]).Tax);
        Assert.Equal(new DateOnly(2028, 5, 31), shares.DueDate);
    }

    [Fact]
    public void Rate_is_19_percent_of_the_nbp_reference_rate_rounded_down_with_a_minimum()
    {
        Assert.Equal(0.0085m, OkiTax.RateFromReference(0.045m));  // 0,855% → 0,85%
        Assert.Equal(0.001m, OkiTax.RateFromReference(0.004m));   // 0,076% → najmniej 0,1%
        Assert.Equal((0.0085m, false), OkiTax.RateFor(2028));      // przed ogłoszeniem - ostatnia znana
    }

    [Fact]
    public void Average_adds_deposits_of_a_day_up_to_its_withdrawals()
    {
        OkiDay[] days =
        [
            new(new DateOnly(2027, 1, 1), [0m, 1_000m, 0m], Inflow: 1_000m, Outflow: 0m),  // wpłata bez wypłaty - odpada
            new(new DateOnly(2027, 1, 2), [0m, 500m, 0m], Inflow: 300m, Outflow: 800m),    // 300 wpłaty do wysokości wypłat
        ];

        Assert.Equal([0m, 900m, 0m], OkiTax.Averages(days)); // (1 000 + 500 + 300) / 2
    }

    [Fact]
    public void Asset_groups_follow_the_currency_issuer_and_fund_composition()
    {
        Instrument Of(InstrumentType type, string currency, string? country = null) => new() { Symbol = "X", Type = type, Currency = currency, Country = country };

        Assert.Equal(OkiAssetGroup.Savings, OkiTax.GroupOf(Of(InstrumentType.TreasuryBond, "PLN"), null));
        Assert.Equal(OkiAssetGroup.Domestic, OkiTax.GroupOf(Of(InstrumentType.Stock, "PLN", "PL"), null));
        Assert.Equal(OkiAssetGroup.Other, OkiTax.GroupOf(Of(InstrumentType.Stock, "USD", "US"), null));
        Assert.Equal(OkiAssetGroup.Domestic, OkiTax.GroupOf(Of(InstrumentType.Etf, "PLN"), 0.86m));
        Assert.Equal(OkiAssetGroup.Other, OkiTax.GroupOf(Of(InstrumentType.Etf, "PLN"), 0.5m)); // np. ETF na S&P 500 notowany w Warszawie
        Assert.Equal(OkiAssetGroup.Savings, OkiTax.CashGroupOf("PLN", BrokerKind.TreasuryBonds));
        Assert.Equal(OkiAssetGroup.Domestic, OkiTax.CashGroupOf("PLN", BrokerKind.Xtb));
        Assert.Equal(OkiAssetGroup.Other, OkiTax.CashGroupOf("EUR", BrokerKind.Xtb));

        // Ręczne oznaczenie (np. fundusz SRI 1 → Oszczędnościowe do 25 tys., spółka GPW z kapitałem w EUR → Bez zwolnienia).
        Assert.Equal(OkiAssetGroup.Savings, OkiTax.GroupOf(Of(InstrumentType.Fund, "PLN"), null, OkiAssetGroup.Savings));
        Assert.Equal(OkiAssetGroup.Other, OkiTax.GroupOf(Of(InstrumentType.Stock, "PLN", "PL"), null, OkiAssetGroup.Other));
        Assert.True(OkiTax.IsUnsupportedOnOki(InstrumentType.Option));
        Assert.True(OkiTax.IsUnsupportedOnOki(InstrumentType.Cfd));
        Assert.True(OkiTax.IsUnsupportedOnOki(InstrumentType.Crypto));
        Assert.False(OkiTax.IsUnsupportedOnOki(InstrumentType.Etf));

        // Waloryzacja limitów od 2030 r. i próg opłacalności względem 19% Belki.
        var res2027 = OkiTax.Calculate(2027, [0m, 120_000m, 0m]);
        Assert.True(res2027.LimitsKnown);
        Assert.InRange(res2027.BreakEvenReturn, 0.044m, 0.045m);
        var res2030 = OkiTax.Calculate(2030, [0m, 120_000m, 0m]);
        Assert.False(res2030.LimitsKnown);

        // Lokata bankowa na koncie OKI bez 19% podatku Belki.
        var dep = new Domain.Budget.BankDeposit
        {
            Amount = 10_000m,
            StartDate = new DateOnly(2027, 1, 1),
            EndDate = new DateOnly(2028, 1, 1),
            RatePercent = 5m,
        };
        Assert.Equal(405m, dep.NetInterestAtEnd(taxFree: false));
        Assert.Equal(500m, dep.NetInterestAtEnd(taxFree: true));
    }
}
