using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Portfolio;
using FinTeczka.Domain.Tax;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Tests;

public class PerformanceServiceTests
{
    private static List<PricePoint> Prices(Guid instrumentId, DateOnly from, DateOnly to, Func<DateOnly, decimal> close)
    {
        var list = new List<PricePoint>();
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            {
                list.Add(new PricePoint { InstrumentId = instrumentId, Date = d, Close = close(d) });
            }
        }

        return list;
    }

    /// <summary>Wpłata 10 000 zł 1.09, zakup 10 PKN po 60 zł 2.09; od 1.10 kurs 66 zł => wartość 10 060 zł.</summary>
    private static async Task<(TestHost Host, Guid UserId)> ScenarioAsync()
    {
        var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id);
        await host.DepositAsync(user.Id, account, 10_000m, new DateTime(2025, 9, 1));
        var pkn = await host.AddInstrumentAsync("PKN.WA", 66m, "PLN", exchange: "WSE");
        await host.TradeAsync(user.Id, account, pkn, TransactionType.Buy, 10, 60m, new DateTime(2025, 9, 2, 10, 0, 0));
        await host.Get<IPriceHistoryRepository>().UpsertAsync(Prices(pkn.Id, new DateOnly(2025, 8, 25), TestHost.Today,
            d => d < new DateOnly(2025, 10, 1) ? 60m : 66m));
        return (host, user.Id);
    }

    [Fact]
    public async Task Real_return_accounts_for_inflation_and_capital_gains_tax_on_a_regular_account()
    {
        var (host, userId) = await ScenarioAsync();
        using var disposeHost = host;
        await host.Get<IInflationRepository>().UpsertAsync(
        [
            new() { Year = 2025, Month = 8, CpiIndex = 103, MonthIndex = 100m },
            new() { Year = 2025, Month = 9, CpiIndex = 103, MonthIndex = 100m },
            new() { Year = 2025, Month = 10, CpiIndex = 103, MonthIndex = 101m },
        ]);

        var result = await host.Performance.CalculateAsync(new PerformanceRequest { ViewerId = userId, OwnerId = userId });
        var real = result.Real;

        Assert.False(real.HasTax);
        Assert.Equal(0.01, real.InflationTotal!.Value, 9);
        Assert.Equal((2025, 10), real.CpiUntil);
        Assert.True(real.Real < result.Metrics.Mwr);
    }

    [Fact]
    public async Task Account_filter_keeps_cost_of_shares_moved_in_from_an_account_outside_the_filter()
    {
        // Migracja rachunku: zakup na U75, przeniesienie na U15; we Wskaźnikach wybrane tylko U15.
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var u75 = await host.CreateAccountAsync(user.Id, "U75");
        var u15 = await host.CreateAccountAsync(user.Id, "U15");
        await host.DepositAsync(user.Id, u75, 10_000m, new DateTime(2025, 9, 1));
        var pkn = await host.AddInstrumentAsync("PKN.WA", 66m, "PLN", exchange: "WSE");
        await host.TradeAsync(user.Id, u75, pkn, TransactionType.Buy, 10, 60m, new DateTime(2025, 9, 2, 10, 0, 0));
        await host.Transactions.CreateAsync(user.Id, new TransactionInput
        {
            Type = TransactionType.SecurityTransfer,
            BrokerAccountId = u75.Id,
            SecuritiesAccountId = u75.SecuritiesAccounts[0].Id,
            CounterSecuritiesAccountId = u15.SecuritiesAccounts[0].Id,
            InstrumentId = pkn.Id,
            Quantity = 10,
            Date = new DateTime(2025, 9, 3, 12, 0, 0),
        });
        await host.Get<IPriceHistoryRepository>().UpsertAsync(Prices(pkn.Id, new DateOnly(2025, 8, 25), TestHost.Today,
            d => d < new DateOnly(2025, 10, 1) ? 60m : 66m));
        var request = new PerformanceRequest { ViewerId = user.Id, OwnerId = user.Id, AccountIds = [u15.Id] };

        var result = await host.Performance.CalculateAsync(request);
        var attribution = await host.Get<PortfolioAnalyticsService>().GetAttributionAsync(request);
        var exposure = await host.Get<PortfolioAnalyticsService>().GetExposureAsync(request);

        // Partia przyszła z kosztem 60 zł/szt.: zysk 60 zł, podatek od niego - a nie strata całej wartości i brak pozycji.
        Assert.Equal(660m, result.Metrics.Series[^1].Value);
        Assert.Equal(60m, Assert.Single(attribution.Lines).ProfitPln);
        Assert.Equal(0m, attribution.Other.ProfitPln);
        Assert.Equal(1, exposure.Positions);
        Assert.Equal(0m, result.Real.TaxLiabilityEndPln);
    }

    [Fact]
    public async Task Calculate_returns_daily_series_and_time_weighted_return()
    {
        var (host, userId) = await ScenarioAsync();
        using var disposeHost = host;

        var result = await host.Performance.CalculateAsync(new PerformanceRequest { ViewerId = userId, OwnerId = userId });
        var m = result.Metrics;

        Assert.Equal(new DateOnly(2025, 9, 1), m.From);
        Assert.Equal(TestHost.Today, m.To);
        Assert.Equal(45, m.Series.Count); // każdy dzień kalendarzowy od 1.09 do 15.10
        Assert.Equal(0m, m.StartValue);
        Assert.Equal(10_060m, m.EndValue);
        Assert.Equal(10_000m, m.NetFlows);
        Assert.Equal(60m, m.Gain);
        Assert.Equal(0.006, m.Twr, 9);
        Assert.Equal(0, m.MaxDrawdown, 9);
        Assert.NotNull(m.Mwr);
        Assert.True(m.Mwr > 0);
        Assert.Equal(10_000m, m.Series[0].Invested);
        Assert.Equal(1.006, m.Series[^1].TwrIndex, 9);

        Assert.Equal([("2025-09", 0.0), ("2025-10", 0.006)], result.Monthly.Select(p => (p.Label, Math.Round(p.Return, 9))));
        Assert.Equal([("2025", 0.006)], result.Yearly.Select(p => (p.Label, Math.Round(p.Return, 9))));
        Assert.Empty(result.Benchmarks);

        var history = await host.Performance.GetHistoryAsync(userId, userId, null);
        Assert.Equal(10_000m, history.Single(h => h.Date == new DateOnly(2025, 9, 2)).Value);
        Assert.Equal(9_400m, history[^1].CashValue);
    }

    [Fact]
    public async Task Calculate_from_date_uses_previous_day_as_opening_value_and_compares_with_benchmark()
    {
        var (host, userId) = await ScenarioAsync();
        using var disposeHost = host;
        var wig20 = new Instrument
        {
            Symbol = "WIG20", Name = "WIG20", QuoteSymbol = "WIG20.WA", Currency = "PLN", Type = InstrumentType.Index, IsWatched = true,
        };
        await host.Get<IInstrumentRepository>().AddAsync(wig20);
        await host.Get<IPriceHistoryRepository>().UpsertAsync(Prices(wig20.Id, new DateOnly(2025, 9, 1), TestHost.Today,
            d => d < new DateOnly(2025, 10, 10) ? 2000m : 2100m));

        var result = await host.Performance.CalculateAsync(new PerformanceRequest { ViewerId = userId, OwnerId = userId, From = new DateOnly(2025, 10, 1) });

        Assert.Equal(new DateOnly(2025, 9, 30), result.Metrics.From); // stan otwarcia
        Assert.Equal(10_000m, result.Metrics.StartValue);
        Assert.Equal(0m, result.Metrics.NetFlows);
        Assert.Equal(0.006, result.Metrics.Twr, 9);
        var benchmark = Assert.Single(result.Benchmarks);
        Assert.Equal(wig20.Id, benchmark.InstrumentId);
        Assert.Equal(0.05, benchmark.TotalReturn, 9);
        Assert.Equal(result.Metrics.Series.Count, benchmark.Points.Count);
        // Dzień otwarcia (30.09) nie tworzy okresu „2025-09: 0%” spoza wybranego zakresu.
        Assert.Equal([("2025-10", 0.006)], result.Monthly.Select(p => (p.Label, Math.Round(p.Return, 9))));
        Assert.Equal([("2025", 0.006)], result.Yearly.Select(p => (p.Label, Math.Round(p.Return, 9))));
        var realMonths = await host.Performance.GetRealReturnSeriesAsync(
            new PerformanceRequest { ViewerId = userId, OwnerId = userId, From = new DateOnly(2025, 10, 1) }, RealReturnView.Months);
        Assert.Equal(["2025-10"], realMonths.Select(p => p.Label));
    }

    [Fact]
    public async Task Income_for_a_period_does_not_count_the_opening_day_before_it()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id);
        await host.DepositAsync(user.Id, account, 10_000m, new DateTime(2025, 9, 1));
        var pkn = await host.AddInstrumentAsync("PKN.WA", 66m, "PLN", exchange: "WSE");
        await host.TradeAsync(user.Id, account, pkn, TransactionType.Buy, 10, 60m, new DateTime(2025, 9, 2, 10, 0, 0));
        await host.Get<IPriceHistoryRepository>().UpsertAsync(Prices(pkn.Id, new DateOnly(2025, 8, 25), TestHost.Today, _ => 60m));
        await host.CashAsync(user.Id, account, TransactionType.Dividend, 50m, new DateTime(2025, 9, 30), instrumentId: pkn.Id); // dzień otwarcia
        await host.CashAsync(user.Id, account, TransactionType.Dividend, 20m, new DateTime(2025, 10, 10), instrumentId: pkn.Id);

        var income = await host.Get<PortfolioAnalyticsService>().GetIncomeAsync(
            new PerformanceRequest { ViewerId = user.Id, OwnerId = user.Id, From = new DateOnly(2025, 10, 1) });

        Assert.Equal(20m, income.GrossPln);
        Assert.Equal(["2025-10"], income.Monthly.Select(p => p.Label));
        Assert.Equal(1, Assert.Single(income.Sources).Payments);
    }

    [Fact]
    public async Task Analytics_compare_with_an_etf_and_attribute_the_profit_to_positions()
    {
        var (host, userId) = await ScenarioAsync();
        using var disposeHost = host;
        host.Quotes.Set("ETFBW20TR.WA", 11m, "PLN", "ETF", "WSE");
        host.Quotes.ProvideHistory = true; // 10 zł na początku zakresu, 11 zł na końcu
        var request = new PerformanceRequest { ViewerId = userId, OwnerId = userId };
        var analytics = host.Get<PortfolioAnalyticsService>();

        var comparison = await analytics.CompareAsync(request);
        var attribution = await analytics.GetAttributionAsync(request);
        var risk = await analytics.GetRiskAsync(request);
        var exposure = await analytics.GetExposureAsync(request);
        var income = await analytics.GetIncomeAsync(request);

        Assert.Equal(10_060m, comparison.PortfolioEndValue);
        Assert.Equal(10_000m, comparison.InvestedSeries[^1].Value);
        var wig = Assert.Single(comparison.Alternatives, a => a.Name.StartsWith("WIG20TR", StringComparison.Ordinal));
        Assert.True(wig.Available);
        Assert.Equal(11_000m, wig.EndValue); // 1000 jednostek po 10 zł, wycenione po 11 zł
        Assert.Contains(comparison.Alternatives, a => a.Name.StartsWith("S&P 500", StringComparison.Ordinal) && !a.Available); // brak notowań
        var pkn = Assert.Single(attribution.Lines);
        Assert.Equal(60m, pkn.ProfitPln);
        Assert.Equal(60m, attribution.TotalProfitPln);
        Assert.Empty(risk.Rolling); // historia krótsza niż rok
        Assert.Equal(1, exposure.Positions);
        Assert.Equal([("PLN", 10_060m)], exposure.Currencies.Select(c => (c.Label, c.ValuePln)));
        Assert.Empty(income.Sources);
    }

    [Fact]
    public async Task Rolling_risk_for_the_last_year_uses_the_history_before_it_and_shows_points_only_from_the_period()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id);
        await host.DepositAsync(user.Id, account, 1000m, TestHost.Today.AddYears(-2).ToDateTime(TimeOnly.MinValue));
        var from = TestHost.Today.AddYears(-1);

        var risk = await host.Get<PortfolioAnalyticsService>().GetRiskAsync(new PerformanceRequest { ViewerId = user.Id, OwnerId = user.Id, From = from });

        // Okno 12 miesięcy z historii sprzed okresu - punkt co tydzień przez cały ostatni rok (z samego okresu 1R byłby najwyżej jeden, bez wykresu).
        Assert.True(risk.Rolling.Count > 40, $"punktów: {risk.Rolling.Count}");
        Assert.All(risk.Rolling, p => Assert.InRange(p.Date, from, TestHost.Today));
    }

    [Fact]
    public async Task Withdrawal_rule_uses_the_owners_expenses_and_hides_them_from_users_without_access()
    {
        var (host, userId) = await ScenarioAsync();
        using var disposeHost = host;
        var analytics = host.Get<PortfolioAnalyticsService>();
        var request = new PerformanceRequest { ViewerId = userId, OwnerId = userId };

        Assert.Null((await analytics.GetWithdrawalRuleAsync(request)).Report); // wydatki nie podane
        await Assert.ThrowsAsync<DomainException>(() => analytics.SaveExpensePlanAsync(userId, new ExpensePlan(TestHost.Today.Year + 1, 1000)));
        await analytics.SaveExpensePlanAsync(userId, new ExpensePlan(2025, 1000));
        var result = await analytics.GetWithdrawalRuleAsync(request);
        var stranger = await host.RegisterAsync("obcy");

        Assert.Equal(new ExpensePlan(2025, 1000), result.Plan);
        var report = result.Report!;
        Assert.Equal(1000m, report.MonthlyExpenses);
        Assert.Equal(400_000m, report.Rule3.RequiredCapital);
        Assert.Equal(389_940m, report.Rule3.Missing); // 400 000 - 10 060 zł portfela
        Assert.Equal(300_000m, report.Rule4.RequiredCapital);
        Assert.Equal(0m, result.TaxLiabilityPln); // w Core-only bez harmonogramu PIT-38
        await Assert.ThrowsAsync<AccessDeniedException>(() => analytics.GetWithdrawalRuleAsync(new PerformanceRequest { ViewerId = stranger.Id, OwnerId = userId }));
    }

    [Fact]
    public async Task History_cache_keeps_only_the_current_context_for_each_account_scope()
    {
        var (host, userId) = await ScenarioAsync();
        using var disposeHost = host;
        var second = await host.CreateAccountAsync(userId, "Drugie");
        await host.DepositAsync(userId, second, 1_000m, new DateTime(2025, 9, 1));
        var all = new PerformanceRequest { ViewerId = userId, OwnerId = userId };
        var events = host.Get<AppEvents>();

        var first = (await host.Performance.GetSliceAsync(all, default)).Data;
        Assert.Same(first, (await host.Performance.GetSliceAsync(all, default)).Data); // bez zmian w czasie TTL - z pamięci
        await host.Performance.GetSliceAsync(new PerformanceRequest { ViewerId = userId, OwnerId = userId, AccountIds = [second.Id] }, default);

        // Odświeżenia notowań (np. co 15 min przy otwartym pulpicie) i zmiana danych - każda podbija wersję klucza.
        for (var i = 0; i < 3; i++)
        {
            events.RaiseMarketDataUpdated();
            await host.Performance.GetHistoryAsync(userId, userId, null);
        }

        events.RaisePortfolioChanged(userId);
        var latest = (await host.Performance.GetSliceAsync(all, default)).Data;

        Assert.NotSame(first, latest);
        Assert.Equal(2, host.Get<PerformanceHistoryCache>().Count(userId, userId)); // po jednym na zakres kont: wszystkie i "Drugie"
    }

    [Fact]
    public async Task History_cache_drops_expired_contexts_when_storing_a_new_one()
    {
        var (host, userId) = await ScenarioAsync();
        using var disposeHost = host;
        await host.Performance.GetHistoryAsync(userId, userId, null);
        Assert.Equal(1, host.Get<PerformanceHistoryCache>().Count(userId, userId));

        host.Time.Advance(TimeSpan.FromMinutes(6));
        var ewa = await host.RegisterAsync("ewa");
        var account = await host.CreateAccountAsync(ewa.Id);
        await host.DepositAsync(ewa.Id, account, 1_000m, new DateTime(2025, 9, 1));
        await host.Performance.GetHistoryAsync(ewa.Id, ewa.Id, null);

        Assert.Equal(0, host.Get<PerformanceHistoryCache>().Count(userId, userId)); // wygasły kontekst jana usunięty przy zapisie kontekstu ewy
        Assert.Equal(1, host.Get<PerformanceHistoryCache>().Count(ewa.Id, ewa.Id));
    }

    [Fact]
    public async Task Calculate_for_user_without_transactions_returns_empty_result()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        await host.CreateAccountAsync(user.Id);

        var result = await host.Performance.CalculateAsync(new PerformanceRequest { ViewerId = user.Id, OwnerId = user.Id });

        Assert.Empty(result.Metrics.Series);
        Assert.Equal(0, result.Metrics.Twr);
        Assert.Empty(result.Monthly);
    }
}
