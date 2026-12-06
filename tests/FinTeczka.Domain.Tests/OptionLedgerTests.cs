using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Portfolio;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Domain.Tests;

/// <summary>
/// Opcje w księdze FIFO: pozycje długie jak akcje, wystawione - partie krótkie rozliczane przy zamknięciu według interpretacji Dyrektora KIS
/// z 7.11.2025 (premia przychodem w dniu zamknięcia po kursie sprzed tego dnia, prowizja od wystawienia - kosztem po kursie sprzed wystawienia).
/// Liczba w akcjach (kontrakty × 100), kurs za akcję - jak w raportach IB. Kwoty zmyślone.
/// </summary>
public class OptionLedgerTests
{
    private static (Scenario S, Instrument Option) Setup(OptionRight right = OptionRight.Put, decimal strike = 50m)
    {
        var s = new Scenario(currencies: "USD");
        var option = s.Stock($"XYZ 20MAR26 {strike} {(right == OptionRight.Put ? 'P' : 'C')}", "USD", "CBOE", "US", InstrumentType.Option);
        (option.UnderlyingSymbol, option.OptionRight, option.StrikePrice, option.ExpiryDate) = ("XYZ", right, strike, new DateOnly(2026, 3, 20));
        s.Add(TransactionType.Deposit, new DateTime(2025, 1, 2), gross: 10_000, currency: "USD");
        return (s, option);
    }

    /// <summary>Wynik w walucie rachunku (USD bez kursów NBP w scenariuszu - bez kwot w złotych).</summary>
    private static decimal Profit(RealizedLot r) => r.Revenue - r.Cost - r.SaleCosts;

    private static Transaction Trade(Scenario s, TransactionType type, DateTime date, Instrument option, decimal shares, decimal price, decimal fee,
        PositionEffect effect)
    {
        var tx = s.Add(type, date, option, shares, price, fee: fee, currency: "USD");
        tx.PositionEffect = effect;
        return tx;
    }

    [Fact]
    public void Written_put_that_expires_is_revenue_on_the_expiry_day_at_the_rate_from_the_day_before()
    {
        var (s, put) = Setup();
        s.Rate("USD", new DateOnly(2026, 2, 9), 4.00m).Rate("USD", new DateOnly(2026, 2, 10), 4.10m)
            .Rate("USD", new DateOnly(2026, 3, 19), 3.80m).Rate("USD", new DateOnly(2026, 3, 20), 3.70m);
        Trade(s, TransactionType.Sell, new DateTime(2026, 2, 10, 15, 0, 0), put, 100, 2.50m, 1.05m, PositionEffect.Open);

        var open = s.Ledger();
        var lot = Assert.Single(open.OpenLots);
        Assert.Equal((true, -100m, -248.95m), (lot.IsShort, lot.Quantity, lot.RemainingCost));
        Assert.Empty(open.Realized);
        Assert.Empty(open.Warnings);
        Assert.Equal(10_000m + 250m - 1.05m, open.CashBalance(s.Cash("USD")));

        Trade(s, TransactionType.Buy, new DateTime(2026, 3, 20, 16, 20, 0), put, 100, 0m, 0m, PositionEffect.Expiry);

        var tax = s.Ledger(ConversionMode.Tax);
        var closed = Assert.Single(tax.Realized);
        Assert.True(closed.IsShort);
        Assert.Equal((250m, 1.05m, 0m), (closed.Revenue, closed.Cost, closed.SaleCosts));
        Assert.Equal((950m, 4.20m, 945.80m), (closed.RevenuePln!.Value, closed.CostPln!.Value, closed.ProfitPln!.Value)); // 250 × 3,80; 1,05 × 4,00
        Assert.Equal((new DateOnly(2026, 3, 20), new DateOnly(2026, 3, 19)), (closed.SellTaxDate, closed.SellRateDate!.Value));
        Assert.Empty(tax.OpenLots);

        // Wycena: premia po kursie z dnia jej otrzymania.
        Assert.Equal(1025m - 4.31m, s.Ledger().Realized.Single().ProfitPln);
    }

    [Fact]
    public void Written_call_bought_back_in_two_parts_splits_premium_and_fees_proportionally()
    {
        var (s, call) = Setup(OptionRight.Call, 60m);
        Trade(s, TransactionType.Sell, new DateTime(2025, 5, 5), call, 300, 1.20m, 3.15m, PositionEffect.Open); // 3 kontrakty: premia 360
        Trade(s, TransactionType.Buy, new DateTime(2025, 6, 2), call, 100, 0.40m, 1.05m, PositionEffect.Close); // odkup 40
        Trade(s, TransactionType.Buy, new DateTime(2025, 7, 1), call, 200, 2.00m, 2.10m, PositionEffect.Close); // odkup 400

        var ledger = s.Ledger(ConversionMode.Tax); // rachunek w USD bez kursów - kwoty w walucie
        Assert.Equal(2, ledger.Realized.Count);
        var (first, second) = (ledger.Realized[0], ledger.Realized[1]);
        Assert.Equal((100m, 120m, 40m + 1.05m, 1.05m), (first.Quantity, first.Revenue, first.Cost, first.SaleCosts));
        Assert.Equal((200m, 240m, 400m + 2.10m, 2.10m), (second.Quantity, second.Revenue, second.Cost, second.SaleCosts));
        Assert.Equal((1.20m, 0.40m, 2.00m), (first.SellUnitPrice, first.BuyUnitPrice, second.BuyUnitPrice));
        Assert.Empty(ledger.OpenLots);
        Assert.Equal(10_000m + 360m - 3.15m - 41.05m - 402.10m, ledger.CashBalance(s.Cash("USD")));
    }

    [Fact]
    public void Position_opened_in_one_year_and_closed_in_the_next_counts_only_in_the_year_of_closing()
    {
        var (s, put) = Setup();
        s.Rate("USD", new DateOnly(2025, 12, 1), 4.00m).Rate("USD", new DateOnly(2026, 1, 9), 3.60m);
        Trade(s, TransactionType.Sell, new DateTime(2025, 12, 2), put, 100, 3m, 1m, PositionEffect.Open);
        Trade(s, TransactionType.Buy, new DateTime(2026, 1, 12), put, 100, 1m, 1m, PositionEffect.Close);

        var closed = Assert.Single(s.Ledger(ConversionMode.Tax).Realized);

        Assert.Equal(2026, closed.SellTaxDate.Year);
        Assert.Equal(new DateOnly(2025, 12, 2), DateOnly.FromDateTime(closed.BuyDate!.Value));
        // Przychód: 300 × 3,60 (kurs sprzed zamknięcia); koszt: odkup 100 × 3,60 + prowizja od wystawienia 1 × 4,00; prowizja od odkupu 1 × 3,60.
        Assert.Equal((1080m, 364m, 3.60m), (closed.RevenuePln!.Value, closed.CostPln!.Value, closed.SaleCostsPln!.Value));
    }

    [Fact]
    public void Bought_option_is_an_ordinary_lot_and_expiry_without_value_is_a_loss_of_premium_and_fee()
    {
        var (s, call) = Setup(OptionRight.Call, 60m);
        Trade(s, TransactionType.Buy, new DateTime(2025, 4, 1), call, 200, 1.50m, 2.10m, PositionEffect.Open);
        Trade(s, TransactionType.Sell, new DateTime(2025, 4, 15), call, 100, 2.00m, 1.05m, PositionEffect.Close);
        Trade(s, TransactionType.Sell, new DateTime(2026, 3, 20, 16, 20, 0), call, 100, 0m, 0m, PositionEffect.Expiry);

        var ledger = s.Ledger(ConversionMode.Tax);

        Assert.Equal(2, ledger.Realized.Count);
        Assert.All(ledger.Realized, r => Assert.False(r.IsShort));
        Assert.Equal((200m, 151.05m, 1.05m), (ledger.Realized[0].Revenue, ledger.Realized[0].Cost, ledger.Realized[0].SaleCosts));
        Assert.Equal((0m, 151.05m), (ledger.Realized[1].Revenue, ledger.Realized[1].Cost));
        Assert.Empty(ledger.OpenLots);
        Assert.Empty(ledger.Warnings);
    }

    [Fact]
    public void Buying_more_than_the_written_position_closes_it_and_opens_a_long_lot_with_the_rest_of_the_amount()
    {
        var (s, call) = Setup(OptionRight.Call, 60m);
        Trade(s, TransactionType.Sell, new DateTime(2025, 5, 5), call, 100, 1.00m, 1m, PositionEffect.Open);
        Trade(s, TransactionType.Buy, new DateTime(2025, 5, 6), call, 300, 0.50m, 3m, PositionEffect.None);

        var ledger = s.Ledger();

        var closed = Assert.Single(ledger.Realized);
        Assert.Equal((100m, 100m, 50m + 1m, 1m), (closed.Quantity, closed.Revenue, closed.Cost, closed.SaleCosts));
        var lot = Assert.Single(ledger.OpenLots);
        Assert.Equal((false, 200m, 100m + 2m), (lot.IsShort, lot.Quantity, lot.RemainingCost));
    }

    [Fact]
    public void Selling_more_than_held_opens_a_written_position_with_the_rest_unless_the_sale_is_a_closing()
    {
        var (s, put) = Setup();
        Trade(s, TransactionType.Buy, new DateTime(2025, 5, 5), put, 100, 1.00m, 1m, PositionEffect.Open);
        Trade(s, TransactionType.Sell, new DateTime(2025, 5, 6), put, 300, 2.00m, 3m, PositionEffect.None);

        var ledger = s.Ledger();

        var sold = Assert.Single(ledger.Realized);
        Assert.Equal((100m, 200m, 101m, 1m), (sold.Quantity, sold.Revenue, sold.Cost, sold.SaleCosts));
        var written = Assert.Single(ledger.OpenLots);
        Assert.Equal((true, -200m, 2m - 400m), (written.IsShort, written.Quantity, written.RemainingCost));
        Assert.Equal(-200m, ledger.QuantityOf(s.Securities(), put.Id));

        var (s2, put2) = Setup();
        Trade(s2, TransactionType.Sell, new DateTime(2025, 5, 6), put2, 100, 2.00m, 1m, PositionEffect.Close);
        var closing = s2.Ledger();
        Assert.Empty(closing.OpenLots);
        Assert.Contains(closing.Warnings, w => w.Shortage == 100m);
        Assert.True(Assert.Single(closing.Realized).CostMissing);
    }

    [Fact]
    public void Buyback_without_writing_in_history_warns_and_leaves_no_position()
    {
        var (s, put) = Setup();
        Trade(s, TransactionType.Buy, new DateTime(2025, 6, 2), put, 100, 0.40m, 1m, PositionEffect.Close);

        var ledger = s.Ledger();

        Assert.Empty(ledger.OpenLots);
        var line = Assert.Single(ledger.Realized);
        Assert.Equal((true, true, (decimal?)null), (line.IsShort, line.CostMissing, line.ProfitPln));
        var warning = Assert.Single(ledger.Warnings);
        Assert.Contains("bez jej wystawienia w historii", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Writing_and_buyback_on_the_same_day_without_time_are_processed_opening_first()
    {
        var (s, put) = Setup();
        var buyback = Trade(s, TransactionType.Buy, new DateTime(2025, 6, 2), put, 100, 0.40m, 1m, PositionEffect.Close);
        var writing = Trade(s, TransactionType.Sell, new DateTime(2025, 6, 2), put, 100, 1.00m, 1m, PositionEffect.Open);
        Assert.True(buyback.CreatedAtUtc < writing.CreatedAtUtc);

        var ledger = s.Ledger();

        Assert.Empty(ledger.Warnings);
        Assert.Equal(100m - 40m - 2m, Profit(Assert.Single(ledger.Realized)));
    }

    [Fact]
    public void Assigned_put_closes_the_option_with_its_premium_and_the_shares_cost_the_strike()
    {
        var (s, put) = Setup();
        var stock = s.Stock("XYZ", "USD", "NMS", "US");
        Trade(s, TransactionType.Sell, new DateTime(2026, 2, 10), put, 100, 2.50m, 1.05m, PositionEffect.Open);
        Trade(s, TransactionType.Buy, new DateTime(2026, 3, 20, 16, 20, 0), put, 100, 0m, 0m, PositionEffect.Assignment);
        s.Add(TransactionType.Buy, new DateTime(2026, 3, 20, 16, 20, 0), stock, 100, 50m, currency: "USD");

        var ledger = s.Ledger();

        Assert.Equal(250m - 1.05m, Profit(Assert.Single(ledger.Realized)));
        var shares = Assert.Single(ledger.OpenLots);
        Assert.Equal((stock.Id, 100m, 5000m), (shares.InstrumentId, shares.Quantity, shares.RemainingCost));
    }

    [Fact]
    public void Written_position_from_an_opening_balance_has_no_cash_effect()
    {
        var (s, call) = Setup(OptionRight.Call, 60m);
        var opening = s.Add(TransactionType.DeliveryOut, new DateTime(2025, 1, 3), call, 100, 1.50m, gross: 150m, currency: "USD");
        opening.PositionEffect = PositionEffect.Open;
        Trade(s, TransactionType.Buy, new DateTime(2025, 2, 3), call, 100, 0.50m, 1m, PositionEffect.Close);

        var ledger = s.Ledger();

        Assert.Equal(150m - 50m - 1m, Profit(Assert.Single(ledger.Realized)));
        Assert.Equal(10_000m - 51m, ledger.CashBalance(s.Cash("USD")));
        Assert.Empty(ledger.Warnings);
    }

    [Fact]
    public void Shares_sold_beyond_holdings_are_still_a_missing_purchase_and_not_a_short_position()
    {
        var s = new Scenario();
        var pkn = s.Stock("PKN");
        s.Add(TransactionType.Sell, new DateTime(2025, 3, 3), pkn, 10, 50);

        var ledger = s.Ledger();

        Assert.Empty(ledger.OpenLots);
        Assert.Contains(ledger.Warnings, w => w.Shortage == 10m);
    }
}
