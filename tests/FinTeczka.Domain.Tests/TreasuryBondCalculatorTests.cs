using FinTeczka.Domain.Bonds;

namespace FinTeczka.Domain.Tests;

public class TreasuryBondCalculatorTests
{
    // Przykład z nagłówka calculate-polish-bond-interest.php: EDO, zakup 2024-09-23, 6,55% / marża 1,50%.
    private static readonly TreasuryBondParameters Edo = new(TreasuryBondType.Edo, 6.55m, 1.50m);
    private static readonly DateOnly Purchase = new(2024, 9, 23);

    private static CpiTable Cpi(params (int Y, int M, decimal V)[] values) => new(values.Select(v => (v.Y, v.M, v.V)));

    [Fact]
    public void Value_on_purchase_day_equals_nominal()
    {
        var v = TreasuryBondCalculator.Value(Edo, Purchase, Purchase, CpiTable.Empty);
        Assert.Equal(100.00m, v.Value);
        Assert.Equal(0m, v.AccruedInterest);
        Assert.Equal(1, v.CurrentPeriod);
    }

    [Fact]
    public void First_period_accrues_linearly_with_actual_days()
    {
        // 2024-09-23 + 100 dni = 2025-01-01; okres 365 dni: 100 * (1 + 0.0655 * 100/365) = 101.7945 -> 101.79
        var v = TreasuryBondCalculator.Value(Edo, Purchase, new DateOnly(2025, 1, 1), CpiTable.Empty);
        Assert.Equal(101.79m, v.Value);
        Assert.Equal(6.55m, v.CurrentRatePercent);
    }

    [Fact]
    public void Second_period_uses_cpi_from_two_months_before_period_start_and_capitalizes()
    {
        // Okres 2 od 2025-09-23 -> CPI za lipiec 2025 = 103,1 -> stopa 3,1 + 1,5 = 4,6%
        var cpi = Cpi((2025, 7, 103.1m), (2025, 8, 102.9m));
        var start = TreasuryBondCalculator.Value(Edo, Purchase, new DateOnly(2025, 9, 23), cpi);
        Assert.Equal(106.55m, start.Value);
        Assert.Equal(2, start.CurrentPeriod);
        Assert.Equal(4.6m, start.CurrentRatePercent);

        // 181 dni z 365: 106.55 * (1 + 0.046 * 181/365) = 108.9805 -> 108.98
        var mid = TreasuryBondCalculator.Value(Edo, Purchase, new DateOnly(2026, 3, 23), cpi);
        Assert.Equal(108.98m, mid.Value);
        Assert.Equal(2025, mid.Periods[1].CpiYear);
        Assert.Equal(7, mid.Periods[1].CpiMonth);
    }

    [Fact]
    public void Latest_inflation_reading_is_the_newest_month_and_deflation_counts_as_zero()
    {
        Assert.Equal(3.5m, Cpi((2026, 9, 104.1m), (2026, 10, 103.5m), (2025, 12, 102.4m)).LatestInflationPercent);
        Assert.Equal(0m, Cpi((2026, 10, 99.4m)).LatestInflationPercent);
        Assert.Null(CpiTable.Empty.LatestInflationPercent);
    }

    [Fact]
    public void Deflation_is_treated_as_zero_inflation()
    {
        var cpi = Cpi((2025, 7, 99.4m));
        var v = TreasuryBondCalculator.Value(Edo, Purchase, new DateOnly(2025, 10, 1), cpi);
        Assert.Equal(1.50m, v.CurrentRatePercent);
    }

    [Fact]
    public void Missing_cpi_falls_back_to_latest_and_reports_warning()
    {
        var cpi = Cpi((2025, 5, 104.0m));
        var v = TreasuryBondCalculator.Value(Edo, Purchase, new DateOnly(2025, 10, 1), cpi);
        Assert.True(v.Periods[1].IsRateEstimated);
        Assert.Equal(5.5m, v.CurrentRatePercent);
        Assert.NotEmpty(v.Warnings);
    }

    [Fact]
    public void Matured_edo_returns_full_capitalized_value()
    {
        var cpi = new CpiTable(Enumerable.Range(2024, 12).SelectMany(y => Enumerable.Range(1, 12).Select(m => (y, m, 103m))));
        var v = TreasuryBondCalculator.Value(Edo, Purchase, new DateOnly(2035, 1, 1), cpi);
        Assert.True(v.IsMatured);
        // 1.0655 * 1.045^9 = 1.580... -> wartość zaokrąglona do grosza
        var expected = Math.Round(100m * 1.0655m * (decimal)Math.Pow(1.045, 9), 2);
        Assert.Equal(expected, v.Value, 2);
        Assert.Equal(new DateOnly(2034, 9, 23), v.MaturityDate);
    }

    [Fact]
    public void Coi_pays_coupons_and_value_restarts_from_nominal()
    {
        var coi = new TreasuryBondParameters(TreasuryBondType.Coi, 5.00m, 1.25m);
        var cpi = Cpi((2025, 7, 103.1m));
        var v = TreasuryBondCalculator.Value(coi, Purchase, new DateOnly(2025, 9, 23), cpi);
        Assert.Equal(100.00m, v.Value);
        Assert.Single(v.PaidCoupons);
        Assert.Equal(5.00m, v.PaidCoupons[0].Amount);
        Assert.Equal(4.35m, v.CurrentRatePercent);
    }

    [Fact]
    public void Ror_pays_monthly_coupons_of_one_twelfth_of_the_annual_rate()
    {
        var ror = new TreasuryBondParameters(TreasuryBondType.Ror, 6.00m, 0m);
        var v = TreasuryBondCalculator.Value(ror, new DateOnly(2025, 5, 10), new DateOnly(2025, 8, 10), CpiTable.Empty);

        Assert.Equal([0.50m, 0.50m, 0.50m], v.PaidCoupons.Select(c => c.Amount)); // 100 × 6% / 12 co miesiąc
        Assert.Equal(100.00m, v.Value); // odsetki wypłacone - wartość wraca do nominału
    }

    [Fact]
    public void Early_redemption_fee_is_capped_at_accrued_interest_and_taxed()
    {
        var v = TreasuryBondCalculator.Value(Edo, Purchase, Purchase.AddDays(10), CpiTable.Empty);
        // 10 dni: 100 * 0.0655 * 10/365 = 0.179 -> 100.18 ; opłata 3 zł ograniczona do 0.18
        var quote = TreasuryBondCalculator.QuoteRedemption(v, 10, 100m, 3.00m);
        Assert.True(quote.IsEarly);
        Assert.Equal(1.80m, quote.Fee);
        Assert.Equal(0m, quote.Tax);
        Assert.Equal(1000m, quote.NetProceeds);
    }

    [Fact]
    public void Redemption_on_a_tax_exempt_account_has_no_belka_tax()
    {
        // IKE-Obligacje: odsetki nie są pomniejszane o podatek - wykup to wartość minus opłata; na zwykłym rachunku podatek od odsetek ponad opłatę.
        var v = TreasuryBondCalculator.Value(Edo, Purchase, Purchase.AddDays(200), CpiTable.Empty);
        var taxed = TreasuryBondCalculator.QuoteRedemption(v, 10, 100m, 3.00m);
        var exempt = TreasuryBondCalculator.QuoteRedemption(v, 10, 100m, 3.00m, taxed: false);

        Assert.True(taxed.Tax > 0m);
        Assert.Equal((0m, 0m), (exempt.TaxableIncome, exempt.Tax));
        Assert.Equal((taxed.GrossValue, taxed.Interest, taxed.Fee), (exempt.GrossValue, exempt.Interest, exempt.Fee));
        Assert.Equal(exempt.GrossValue - exempt.Fee, exempt.NetProceeds);
        Assert.Equal(taxed.NetProceeds + taxed.Tax, exempt.NetProceeds);
    }

    [Fact]
    public void Coupon_bond_early_redemption_fee_is_capped_at_accrued_interest_only_in_the_first_period()
    {
        // Karty serii COI, ROR i DOR na obligacjeskarbowe.pl: w pierwszym okresie odsetkowym opłata do wysokości narosłych odsetek,
        // w kolejnych w pełnej wysokości z należności do wykupu - także gdy odsetki są niższe.
        var coi = new TreasuryBondParameters(TreasuryBondType.Coi, 5.00m, 1.25m);
        var cpi = Cpi((2025, 7, 103.1m));

        // 10 dni po zakupie: 100 * 0.05 * 10/365 = 0.137 -> 100.14; opłata 0,70 zł ograniczona do 0,14 - wypłata równa nominałowi.
        var first = TreasuryBondCalculator.QuoteRedemption(TreasuryBondCalculator.Value(coi, Purchase, Purchase.AddDays(10), cpi), 500, 100m, 0.70m);
        Assert.Equal((70m, 0m, 50000m), (first.Fee, first.Tax, first.NetProceeds));

        // 10 dni po pierwszym kuponie (4,35%): 100 * 0.0435 * 10/365 = 0.119 -> 100.12; opłata 0,70 zł w pełnej wysokości - wypłata poniżej nominału.
        var second = TreasuryBondCalculator.QuoteRedemption(TreasuryBondCalculator.Value(coi, Purchase, new DateOnly(2025, 10, 3), cpi), 500, 100m, 0.70m);
        Assert.Equal((350m, 0m, 49710m), (second.Fee, second.Tax, second.NetProceeds));

        // ROR - okres to miesiąc: w pierwszym 100 * 0.005 * 10/31 -> 100.16 i opłata do 0,16; w drugim 100 * 0.005 * 10/30 -> 100.17 i pełne 0,50 zł.
        var ror = new TreasuryBondParameters(TreasuryBondType.Ror, 6.00m, 0m);
        var rorPurchase = new DateOnly(2025, 5, 10);
        Assert.Equal(16m, TreasuryBondCalculator.QuoteRedemption(TreasuryBondCalculator.Value(ror, rorPurchase, new DateOnly(2025, 5, 20), CpiTable.Empty), 100, 100m, 0.50m).Fee);
        Assert.Equal(50m, TreasuryBondCalculator.QuoteRedemption(TreasuryBondCalculator.Value(ror, rorPurchase, new DateOnly(2025, 6, 20), CpiTable.Empty), 100, 100m, 0.50m).Fee);
    }

    [Fact]
    public void Redemption_tax_is_19_percent_of_interest_after_fee()
    {
        var v = TreasuryBondCalculator.Value(Edo, Purchase, new DateOnly(2025, 9, 22), CpiTable.Empty);
        var quote = TreasuryBondCalculator.QuoteRedemption(v, 100, 100m, 3.00m);
        var interest = (v.Value - 100m) * 100;
        Assert.Equal(300m, quote.Fee);
        Assert.Equal(Math.Round((interest - 300m) * 0.19m, 2, MidpointRounding.AwayFromZero), quote.Tax);
    }

    [Fact]
    public void Leap_day_purchase_anniversary_falls_on_last_day_of_february()
    {
        Assert.Equal(new DateOnly(2025, 2, 28), TreasuryBondCalculator.Anniversary(new DateOnly(2024, 2, 29), 1));
        Assert.Equal(new DateOnly(2028, 2, 29), TreasuryBondCalculator.Anniversary(new DateOnly(2024, 2, 29), 4));
    }

    [Theory]
    // Stopa OTS jest roczna, a okres trwa 3 miesiące: odsetki = N · r · 3/12 (wzór PHP N·(1 + r·ak/ACT) ze stopą okresu r·3/12).
    [InlineData(3.00, 100.75, 100.38)] // 100 · 0,03 · 3/12 = 0,75; połowa okresu (46/92 dni): 100,375 -> 100,38
    [InlineData(2.50, 100.63, 100.31)] // 0,625 -> 100,63; połowa okresu: 100,3125 -> 100,31
    public void Ots_annual_rate_is_accrued_for_three_month_period_only(decimal rate, decimal atMaturity, decimal halfway)
    {
        var ots = new TreasuryBondParameters(TreasuryBondType.Ots, rate, 0m);
        var purchase = new DateOnly(2026, 10, 5);
        var maturity = TreasuryBondCalculator.MaturityDate(TreasuryBondType.Ots, purchase);
        Assert.Equal(new DateOnly(2027, 1, 5), maturity); // 92 dni

        var mid = TreasuryBondCalculator.Value(ots, purchase, purchase.AddDays(46), CpiTable.Empty);
        Assert.Equal(halfway, mid.Value);
        Assert.Equal(rate, mid.CurrentRatePercent); // stopa pokazywana w skali roku, jak w ofercie

        var final = TreasuryBondCalculator.Value(ots, purchase, maturity, CpiTable.Empty);
        Assert.True(final.IsMatured);
        Assert.Equal(atMaturity, final.Value);

        var series = TreasuryBondCalculator.DailySeries(ots, purchase, maturity, CpiTable.Empty);
        Assert.Equal(93, series.Count);
        Assert.Equal(halfway, series[46].Value);
        Assert.Equal((maturity, atMaturity), series[^1]);

        // Wykup 100 szt. w terminie: podatek Belki od 100 · (wartość - 100 zł).
        var quote = TreasuryBondCalculator.QuoteRedemption(final, 100, 100m, 0m);
        Assert.Equal(atMaturity * 100, quote.GrossValue);
        Assert.Equal(Math.Round((atMaturity - 100m) * 100 * 0.19m, 2, MidpointRounding.AwayFromZero), quote.Tax);
    }

    [Fact]
    public void Daily_series_matches_point_valuation()
    {
        var cpi = Cpi((2025, 7, 103.1m));
        var to = new DateOnly(2026, 1, 15);
        var series = TreasuryBondCalculator.DailySeries(Edo, Purchase, to, cpi);
        Assert.Equal(to.DayNumber - Purchase.DayNumber + 1, series.Count);
        Assert.Equal(TreasuryBondCalculator.Value(Edo, Purchase, to, cpi).Value, series[^1].Value);
    }

    [Theory]
    [InlineData("EDO0435", TreasuryBondType.Edo, 2035, 4, 2025, 4)]
    [InlineData("COI1030", TreasuryBondType.Coi, 2030, 10, 2026, 10)]
    [InlineData("OTS0127", TreasuryBondType.Ots, 2027, 1, 2026, 10)]
    [InlineData("ROD0937", TreasuryBondType.Rod, 2037, 9, 2025, 9)]
    [InlineData("ROR0526", TreasuryBondType.Ror, 2026, 5, 2025, 5)]
    [InlineData("DOR0527", TreasuryBondType.Dor, 2027, 5, 2025, 5)]
    public void Series_code_is_parsed(string code, TreasuryBondType type, int my, int mm, int sy, int sm)
    {
        Assert.True(TreasuryBondSeries.TryParse(code, out var t, out var maturity));
        Assert.Equal(type, t);
        Assert.Equal(new DateOnly(my, mm, 1), maturity);
        var series = new TreasuryBondSeries { Series = code, BondType = type };
        Assert.Equal(new DateOnly(sy, sm, 1), series.SaleMonth);
        Assert.Equal(code, TreasuryBondSeries.SeriesCodeFor(type, new DateOnly(sy, sm, 15)));
    }

    [Theory]
    [InlineData("EDO10", TreasuryBondType.Edo)]
    [InlineData("ROS12", TreasuryBondType.Rod)]
    [InlineData("coi4", TreasuryBondType.Coi)]
    public void Php_aliases_are_supported(string alias, TreasuryBondType expected)
    {
        Assert.True(TreasuryBondDefinition.TryParseCode(alias, out var t));
        Assert.Equal(expected, t);
    }

    [Fact]
    public void Early_redemption_fee_depends_on_sale_date()
    {
        var edo = TreasuryBondDefinition.For(TreasuryBondType.Edo);
        Assert.Equal(2.00m, edo.EarlyRedemptionFeeFor(new DateOnly(2024, 8, 1)));
        Assert.Equal(3.00m, edo.EarlyRedemptionFeeFor(new DateOnly(2024, 9, 1)));
    }

    [Fact]
    public void Next_period_rate_is_reported_when_cpi_is_already_published()
    {
        var cpi = Cpi((2025, 7, 103.1m));
        var v = TreasuryBondCalculator.Value(Edo, Purchase, new DateOnly(2025, 9, 1), cpi);
        Assert.Equal(new DateOnly(2025, 9, 23), v.NextPeriodStart);
        Assert.Equal(4.6m, v.NextPeriodRatePercent);
    }

    [Fact]
    public void Edo_value_grows_every_day_of_holding_even_through_deflation_and_inflation_spikes()
    {
        // 10 lat od marca 2017: deflacja (CPI 98,5 → 0%), niska i bardzo wysoka inflacja - wartość nigdy nie spada,
        // a w każdym okresie rośnie co najmniej o marżę.
        var edo = new TreasuryBondParameters(TreasuryBondType.Edo, 2.70m, 1.00m);
        var purchase = new DateOnly(2017, 3, 15);
        decimal[] yearly = [98.5m, 100.7m, 104.3m, 102.6m, 109.4m, 116.6m, 103.7m, 104.9m, 102.1m, 103.0m];
        var cpi = Cpi(yearly.SelectMany((v, i) => Enumerable.Range(1, 12).Select(m => (2017 + i, m, v))).ToArray());

        var series = TreasuryBondCalculator.DailySeries(edo, purchase, TreasuryBondCalculator.MaturityDate(TreasuryBondType.Edo, purchase), cpi);

        Assert.True(series.Count > 3600);
        Assert.Equal(100m, series[0].Value);
        for (var i = 1; i < series.Count; i++)
        {
            Assert.True(series[i].Value >= series[i - 1].Value, $"Spadek wartości {series[i - 1].Date} → {series[i].Date}: {series[i - 1].Value} → {series[i].Value}");
        }

        var periods = TreasuryBondCalculator.Value(edo, purchase, series[^1].Date, cpi).Periods;
        Assert.All(periods.Skip(1), p => Assert.True(p.RatePercent >= 1.00m)); // deflacja liczona jako 0% + marża
    }

    [Theory]
    [InlineData(TreasuryBondType.Edo)]
    [InlineData(TreasuryBondType.Coi)]
    [InlineData(TreasuryBondType.Ots)]
    public void Values_on_chosen_days_equal_the_daily_series_and_are_empty_outside_the_holding_period(TreasuryBondType type)
    {
        // Wykres obligacji liczy wartość tylko w swoich dniach (co kilka dni przez całe lata) - ma dawać to samo co szereg dzienny.
        var bond = new TreasuryBondParameters(type, 6.20m, 1.50m);
        decimal[] yearly = [104.2m, 103.1m, 98.5m, 109.4m, 102.0m, 103.5m, 102.5m, 104.0m, 101.5m, 102.8m, 103.0m];
        var cpi = Cpi(yearly.SelectMany((v, i) => Enumerable.Range(1, 12).Select(m => (2024 + i, m, v))).ToArray());
        var maturity = TreasuryBondCalculator.MaturityDate(type, Purchase);
        var daily = TreasuryBondCalculator.DailySeries(bond, Purchase, maturity, cpi).ToDictionary(p => p.Date, p => p.Value);

        // Dni co 7 i każdy dzień przełomu okresów, do tego dni sprzed zakupu i po wykupie.
        var days = Enumerable.Range(-3, maturity.DayNumber - Purchase.DayNumber + 10).Select(Purchase.AddDays)
            .Where(d => (d.DayNumber - Purchase.DayNumber) % 7 == 0 || d.Day == Purchase.Day || d.AddDays(1).Day == Purchase.Day || d < Purchase || d > maturity)
            .ToList();
        var values = TreasuryBondCalculator.ValuesAt(bond, Purchase, days, cpi);

        Assert.Equal(days.Count, values.Count);
        Assert.Contains(maturity, days);
        for (var i = 0; i < days.Count; i++)
        {
            Assert.Equal(daily.TryGetValue(days[i], out var expected) ? expected : (decimal?)null, values[i]);
        }

        Assert.Empty(TreasuryBondCalculator.ValuesAt(bond, Purchase, [], cpi));
        // Dni w złej kolejności dałyby po cichu wartości z późniejszego okresu - odmowa zamiast błędnego wyniku.
        Assert.Throws<ArgumentException>(() => TreasuryBondCalculator.ValuesAt(bond, Purchase, [Purchase.AddYears(2), Purchase.AddYears(1)], cpi));
    }
}
