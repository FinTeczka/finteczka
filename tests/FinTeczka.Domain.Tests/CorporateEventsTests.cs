using FinTeczka.Domain.Market;

namespace FinTeczka.Domain.Tests;

/// <summary>Wydarzenia spółek: dywidenda roczna i prognoza wypłat (Opis.txt pkt 61).</summary>
public class CorporateEventsTests
{
    private static readonly DateOnly Today = new(2025, 10, 15);

    private static AnalystTargetHistoryPoint Point(int month, int day, decimal price, decimal? low = null, decimal? high = null) =>
        new(new DateOnly(2025, month, day), price, low, high);

    [Fact]
    public void Target_history_keeps_points_the_source_no_longer_gives_and_adds_a_change_of_today()
    {
        // Eulerpool podaje kilka ostatnich migawek - okno przesunęło się, a zapisany 1.08 zostaje.
        var previous = new CorporateEvents { AnalystTargetMean = 340.72m, AnalystTargetSource = "Eulerpool", AnalystTargetHistory = [Point(8, 1, 340.53m), Point(8, 19, 340.72m)] };
        var fetched = new CorporateEvents
        {
            AnalystTargetMean = 341.03m, AnalystTargetLow = 245m, AnalystTargetHigh = 400m, AnalystTargetSource = "Eulerpool",
            AnalystTargetHistory = [Point(8, 19, 340.72m), Point(10, 1, 341.03m, 245m, 400m)],
        };

        var merged = fetched.WithTargetHistory(previous, Today);

        // Ostatni punkt ze źródła ma te same ceny co dziś - bez dzisiejszego punktu.
        Assert.Equal([Point(8, 1, 340.53m), Point(8, 19, 340.72m), Point(10, 1, 341.03m, 245m, 400m)], merged.AnalystTargetHistory);
    }

    [Fact]
    public void Target_history_of_a_source_without_history_grows_with_changes_and_today_point_is_corrected_the_same_day()
    {
        var day1 = new CorporateEvents { AnalystTargetMean = 100m }.WithTargetHistory(null, Today);
        Assert.Equal([new AnalystTargetHistoryPoint(Today, 100m)], day1.AnalystTargetHistory);

        var same = new CorporateEvents { AnalystTargetMean = 100m }.WithTargetHistory(day1, Today.AddDays(1));
        Assert.Single(same.AnalystTargetHistory); // bez zmiany - bez punktu

        var changed = new CorporateEvents { AnalystTargetMean = 110m, AnalystTargetHigh = 130m }.WithTargetHistory(same, Today.AddDays(2));
        var corrected = new CorporateEvents { AnalystTargetMean = 112m, AnalystTargetHigh = 130m }.WithTargetHistory(changed, Today.AddDays(2));
        Assert.Equal([new AnalystTargetHistoryPoint(Today, 100m), new AnalystTargetHistoryPoint(Today.AddDays(2), 112m, null, 130m)], corrected.AnalystTargetHistory);

        var reverted = new CorporateEvents { AnalystTargetMean = 100m }.WithTargetHistory(corrected, Today.AddDays(2));
        Assert.Equal([new AnalystTargetHistoryPoint(Today, 100m)], reverted.AnalystTargetHistory);
    }

    [Fact]
    public void Target_history_of_another_source_waits_in_the_archive_while_a_fallback_source_gives_the_targets()
    {
        var eulerpool = new CorporateEvents { AnalystTargetMean = 341m, AnalystTargetSource = "Eulerpool", AnalystTargetHistory = [Point(8, 1, 340m), Point(10, 1, 341m)] };

        // Dzień awarii Eulerpool - ceny docelowe z Yahoo: jego historia od dziś, historia Eulerpool w archiwum.
        var fallback = new CorporateEvents { AnalystTargetMean = 350m }.WithTargetHistory(eulerpool, Today);
        Assert.Equal([new AnalystTargetHistoryPoint(Today, 350m)], fallback.AnalystTargetHistory);
        Assert.Equal([Point(8, 1, 340m), Point(10, 1, 341m)], fallback.AnalystTargetHistoryArchive["Eulerpool"]);

        // Eulerpool znowu działa - jego historia wraca w całości, a Yahoo czeka w archiwum.
        var back = new CorporateEvents { AnalystTargetMean = 341m, AnalystTargetSource = "Eulerpool", AnalystTargetHistory = [Point(10, 1, 341m)] }
            .WithTargetHistory(fallback, Today.AddDays(1));
        Assert.Equal([Point(8, 1, 340m), Point(10, 1, 341m)], back.AnalystTargetHistory);
        Assert.Equal([new AnalystTargetHistoryPoint(Today, 350m)], back.AnalystTargetHistoryArchive[""]);
        Assert.False(back.AnalystTargetHistoryArchive.ContainsKey("Eulerpool"));
    }

    private static DividendPayment Div(string exDate, decimal amount) => new(DateOnly.Parse(exDate), amount);

    [Fact]
    public void Annual_dividend_is_the_rate_from_the_source_or_the_sum_of_the_last_twelve_months()
    {
        var quarterly = new CorporateEvents { Dividends = [Div("2024-08-12", 0.24m), Div("2024-11-11", 0.25m), Div("2025-02-10", 0.25m), Div("2025-05-12", 0.26m), Div("2025-08-11", 0.26m)] };
        Assert.Equal(1.02m, quarterly.AnnualDividend(Today)); // cztery wypłaty po 15.10.2024
        Assert.Equal(0.26m, quarterly.LastDividend);

        Assert.Equal(1.04m, (quarterly with { DividendRate = 1.04m }).AnnualDividend(Today)); // stawka roczna ze źródła ma pierwszeństwo
        Assert.Equal(3.5m, new CorporateEvents { DividendRate = 3.5m }.AnnualDividend(Today));
        Assert.Null(new CorporateEvents().AnnualDividend(Today));
    }

    [Fact]
    public void Expected_dividends_repeat_last_years_payouts_and_use_the_announced_one()
    {
        var events = new CorporateEvents
        {
            Dividends = [Div("2024-11-11", 0.25m), Div("2025-02-10", 0.25m), Div("2025-05-12", 0.26m), Div("2025-08-11", 0.26m)],
            ExDividendDate = new DateOnly(2025, 11, 10), // ogłoszona kolejna wypłata
        };

        var expected = events.ExpectedDividends(Today);

        // Ogłoszona (ostatnia kwota na akcję) zastępuje powtórzenie wypłaty z 11.11.2024; reszta - rok po zeszłorocznych.
        Assert.Equal([Div("2025-11-10", 0.26m), Div("2026-02-10", 0.25m), Div("2026-05-12", 0.26m), Div("2026-08-11", 0.26m)], expected);
    }

    [Fact]
    public void Past_announcement_and_payers_without_history_give_no_forecast()
    {
        var old = new CorporateEvents { Dividends = [Div("2023-06-01", 2m)], ExDividendDate = new DateOnly(2023, 6, 1) };
        Assert.Empty(old.ExpectedDividends(Today)); // ostatnia wypłata ponad rok temu - spółka przestała płacić

        var annual = new CorporateEvents { Dividends = [Div("2025-06-02", 4m)], ExDividendDate = new DateOnly(2025, 6, 2) };
        Assert.Equal([Div("2026-06-02", 4m)], annual.ExpectedDividends(Today));
        Assert.True(new CorporateEvents { EarningsDate = Today }.HasEarnings(Today));
        Assert.False(new CorporateEvents { EarningsDate = Today.AddDays(-1) }.HasEarnings(Today));
    }

    [Fact]
    public void Analyst_targets_compare_major_currencies_and_unknown_currency_does_not_match()
    {
        var pounds = new CorporateEvents { AnalystTargetMean = 12m, AnalystTargetCurrency = "GBP", AnalystTargetHistory = [new(new DateOnly(2025, 1, 2), 11m)] };

        Assert.True(pounds.AnalystTargetsIn("GBp"));
        Assert.True(pounds.AnalystTargetsIn("gbp"));
        Assert.False(pounds.AnalystTargetsIn("USD"));
        Assert.False(new CorporateEvents { AnalystTargetMean = 12m }.AnalystTargetsIn("GBP"));

        var stripped = pounds.WithoutAnalystTargets();
        Assert.Equal((false, null, 0), (stripped.HasAnalystTarget, stripped.AnalystTargetCurrency, stripped.AnalystTargetHistory.Count));
    }
}

