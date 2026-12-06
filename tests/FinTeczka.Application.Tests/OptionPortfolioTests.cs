using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Tests;

/// <summary>Opcje w portfelu: wystawiona opcja to zobowiązanie (ujemna wartość), wynik liczy się od premii, po terminie - wartość 0. Kwoty zmyślone.</summary>
public class OptionPortfolioTests
{
    private static async Task<Transaction> OptionTradeAsync(TestHost host, Guid userId, BrokerAccount account, Instrument option, TransactionType type,
        decimal shares, decimal price, decimal fee, DateTime date, PositionEffect effect) =>
        (await host.Transactions.CreateAsync(userId, new TransactionInput
        {
            Type = type, BrokerAccountId = account.Id, CashAccountId = account.CashAccounts.Single(c => c.Currency == "USD").Id,
            SecuritiesAccountId = account.SecuritiesAccounts[0].Id, InstrumentId = option.Id, Date = date, Quantity = shares, Price = price, Fee = fee,
            PositionEffect = effect,
        })).Value;

    [Fact]
    public async Task Option_from_an_occ_symbol_gets_its_terms_and_the_underlying_from_the_catalog()
    {
        using var host = new TestHost();
        var stock = await host.AddInstrumentAsync("XYZ", 41m, "USD", exchange: "NMS");
        var put = await host.AddInstrumentAsync("XYZ251121P00040000", 1.50m, "USD", "OPTION", exchange: "OPR");

        Assert.Equal((InstrumentType.Option, "XYZ 21NOV25 40 P", (Guid?)stock.Id, "US"), (put.Type, put.Symbol, put.UnderlyingInstrumentId, put.Country));
        Assert.Equal(new OptionContract("XYZ", OptionRight.Put, 40m, new DateOnly(2025, 11, 21)), put.Option);
    }

    [Fact]
    public async Task Written_put_is_a_liability_with_the_premium_as_negative_cost_and_after_its_term_is_worth_zero_with_a_warning()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var put = await host.AddInstrumentAsync("XYZ251121P00040000", 1.50m, "USD", "OPTION", exchange: "OPR");
        var account = await host.CreateAccountAsync(user.Id, "IB", BrokerKind.InteractiveBrokers, AccountWrapper.Standard, "USD");
        await host.DepositAsync(user.Id, account, 5000m, new DateTime(2025, 9, 1), "USD");
        await OptionTradeAsync(host, user.Id, account, put, TransactionType.Sell, 100, 2.50m, 1m, new DateTime(2025, 10, 1, 15, 0, 0), PositionEffect.Open);

        var snapshot = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        var agenda = await host.Get<AgendaService>().GetAsync(user.Id, user.Id, new DateOnly(2025, 10, 15), new DateOnly(2025, 12, 31));
        var expiry = Assert.Single(agenda, i => i.Kind == AgendaKind.OptionExpiry);
        Assert.Equal((new DateOnly(2025, 11, 21), "Termin opcji: XYZ 21NOV25 40 P", "1 kontr., wystawiona"), (expiry.Date, expiry.Title, expiry.Detail));

        var holding = Assert.Single(snapshot.Holdings);
        // Wartość: -100 × 1,50 × 4,00; koszt: (1 - 250) × 4,00; wynik: premia minus dzisiejszy koszt odkupu.
        Assert.Equal((-100m, -600m, -996m, 396m), (holding.Quantity, holding.ValuePln, holding.CostPln, holding.UnrealizedPln));
        Assert.Equal(396m / 996m * 100m, holding.UnrealizedPercent);
        Assert.Equal(2.49m, holding.AveragePrice);
        Assert.Equal((5000m + 249m) * 4m - 600m, snapshot.TotalPln);
        Assert.DoesNotContain(snapshot.ByAssetClass, s => s.Label == InstrumentType.Option.DisplayName());

        host.Time.SetUtcNow(new DateTimeOffset(2025, 11, 24, 10, 0, 0, TimeSpan.Zero));
        var expired = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        Assert.Equal(0m, Assert.Single(expired.Holdings).ValuePln);
        Assert.Contains(expired.Warnings, w => w.Contains("termin opcji minął 21.11.2025", StringComparison.Ordinal));

        // Wygaśnięcie zamyka pozycję: premia jest wynikiem zrealizowanym.
        await OptionTradeAsync(host, user.Id, account, put, TransactionType.Buy, 100, 0m, 0m, new DateTime(2025, 11, 21, 16, 20, 0), PositionEffect.Expiry);
        var closed = await host.Portfolio.GetSnapshotAsync(user.Id, user.Id);
        Assert.Empty(closed.Holdings);
        Assert.Equal(249m * 4m, closed.RealizedPln);
    }

    [Fact]
    public async Task Expired_option_drops_out_of_quote_refreshing()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var put = await host.AddInstrumentAsync("XYZ251121P00040000", 1.50m, "USD", "OPTION", exchange: "OPR");
        var account = await host.CreateAccountAsync(user.Id, "IB", BrokerKind.InteractiveBrokers, AccountWrapper.Standard, "USD");
        await host.DepositAsync(user.Id, account, 5000m, new DateTime(2025, 9, 1), "USD");
        await OptionTradeAsync(host, user.Id, account, put, TransactionType.Buy, 100, 1.50m, 1m, new DateTime(2025, 10, 1), PositionEffect.Open);
        var marketData = host.Get<MarketDataService>();

        Assert.Contains(await marketData.GetRefreshSetAsync(), i => i.Id == put.Id);
        host.Time.SetUtcNow(new DateTimeOffset(2025, 11, 22, 10, 0, 0, TimeSpan.Zero));
        Assert.DoesNotContain(await marketData.GetRefreshSetAsync(), i => i.Id == put.Id);
    }

    [Fact]
    public async Task Buyback_of_an_option_never_written_is_refused_in_the_form()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var put = await host.AddInstrumentAsync("XYZ251121P00040000", 1.50m, "USD", "OPTION", exchange: "OPR");
        var account = await host.CreateAccountAsync(user.Id, "IB", BrokerKind.InteractiveBrokers, AccountWrapper.Standard, "USD");
        await host.DepositAsync(user.Id, account, 5000m, new DateTime(2025, 9, 1), "USD");

        var error = await Assert.ThrowsAsync<DomainException>(() =>
            OptionTradeAsync(host, user.Id, account, put, TransactionType.Buy, 100, 1m, 1m, new DateTime(2025, 10, 1), PositionEffect.Close));
        Assert.Contains("bez jej wystawienia w historii", error.Message, StringComparison.Ordinal);

        // Zwykły wpis (bez zaznaczonego zamknięcia) otwiera pozycję długą, a skutek dla pozycji zostaje tylko przy opcjach.
        var bought = await OptionTradeAsync(host, user.Id, account, put, TransactionType.Buy, 100, 1m, 1m, new DateTime(2025, 10, 1), PositionEffect.Open);
        Assert.Equal(PositionEffect.Open, bought.PositionEffect);
        var stock = await host.AddInstrumentAsync("ABC", 10m, "USD");
        var shares = await host.TradeAsync(user.Id, account, stock, TransactionType.Buy, 1, 10m, new DateTime(2025, 10, 2), cashCurrency: "USD");
        Assert.Equal(PositionEffect.None, shares.PositionEffect);
    }
}
