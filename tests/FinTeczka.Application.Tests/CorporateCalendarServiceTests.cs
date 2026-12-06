using Microsoft.Extensions.DependencyInjection;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Tests;

/// <summary>Kalendarz spółek: terminy wyników i dywidendy (Opis.txt pkt 61 i 68). Dziś 15.10.2025.</summary>
public class CorporateCalendarServiceTests
{
    private static CorporateCalendarService Service(TestHost host) => host.Get<CorporateCalendarService>();

    private static CorporateEvents Apple => new()
    {
        EarningsDate = new DateOnly(2025, 10, 30),
        EarningsEstimated = true,
        EpsEstimate = 1.76m,
        ExDividendDate = new DateOnly(2025, 11, 10),
        DividendPayDate = new DateOnly(2025, 11, 13),
        DividendRate = 1.04m,
        Dividends = [new(new DateOnly(2024, 11, 11), 0.25m), new(new DateOnly(2025, 2, 10), 0.25m), new(new DateOnly(2025, 5, 12), 0.26m), new(new DateOnly(2025, 8, 11), 0.26m)],
    };

    /// <summary>Konto w USD z 10 akcjami AAPL kupionymi po 100 USD (kurs 230 USD); kurs USD w testach - z atrapy NBP.</summary>
    private static async Task<(TestHost Host, Guid UserId, Domain.Instruments.Instrument Aapl)> PortfolioAsync()
    {
        var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id, "IBKR", BrokerKind.InteractiveBrokers, additionalCurrencies: "USD");
        await host.DepositAsync(user.Id, account, 2000m, new DateTime(2025, 3, 3), "USD");
        var aapl = await host.AddInstrumentAsync("AAPL", 230m, "USD", exchange: "NMS");
        await host.TradeAsync(user.Id, account, aapl, TransactionType.Buy, 10, 100m, new DateTime(2025, 3, 4, 16, 0, 0), cashCurrency: "USD");
        host.Calendar.Set("AAPL", Apple);
        return (host, user.Id, aapl);
    }

    [Fact]
    public async Task Daily_refresh_fetches_instruments_in_use_once_a_day_and_stops_on_the_rate_limit()
    {
        var (host, _, aapl) = await PortfolioAsync();
        using var disposeHost = host;
        await host.AddInstrumentAsync("MSFT", 410m, "USD", exchange: "NMS"); // w katalogu, ale nikt go nie ma ani nie obserwuje
        var service = Service(host);

        Assert.Equal(1, await service.RefreshAsync());
        Assert.Equal(["AAPL"], host.Calendar.Requests);
        var stored = await service.GetAsync(aapl.Id);
        Assert.Equal((new DateOnly(2025, 10, 30), 1.76m, 4), (stored!.EarningsDate, stored.EpsEstimate, stored.Dividends.Count));

        Assert.Equal(0, await service.RefreshAsync()); // świeży wpis - bez kolejnego zapytania
        Assert.Single(host.Calendar.Requests);

        host.Time.Advance(TimeSpan.FromHours(21));
        host.Calendar.RateLimited = true;
        Assert.Equal(0, await service.RefreshAsync()); // limit źródła nie jest błędem zadania dziennego
        Assert.NotNull(await service.GetAsync(aapl.Id)); // dotychczasowe dane zostają
    }

    [Fact]
    public async Task Upcoming_events_cover_held_and_watched_instruments_with_the_expected_dividend()
    {
        var (host, userId, aapl) = await PortfolioAsync();
        using var disposeHost = host;
        var msft = await host.AddInstrumentAsync("MSFT", 410m, "USD", exchange: "NMS");
        await host.Get<WatchlistService>().SetAsync(userId, msft.Id, true);
        host.Calendar.Set("MSFT", new CorporateEvents { EarningsDate = new DateOnly(2025, 10, 28), EpsEstimate = 3.1m });
        var service = Service(host);
        await service.RefreshAsync();
        var snapshot = await host.Portfolio.GetSnapshotAsync(userId, userId);
        var rate = snapshot.Holdings.Single().ValuePln / snapshot.Holdings.Single().ValueInCurrency;

        var events = await service.GetUpcomingAsync(userId, userId, days: 30);

        Assert.Equal([(new DateOnly(2025, 10, 28), CalendarEventKind.Earnings, "MSFT", false), (new DateOnly(2025, 10, 30), CalendarEventKind.Earnings, "AAPL", true),
                (new DateOnly(2025, 11, 10), CalendarEventKind.ExDividend, "AAPL", true), (new DateOnly(2025, 11, 13), CalendarEventKind.DividendPay, "AAPL", true)],
            events.Select(e => (e.Date, e.Kind, e.Instrument.Symbol, e.Held)));
        Assert.Equal(Math.Round(10 * 0.26m * rate, 2), events.Single(e => e.Kind == CalendarEventKind.ExDividend).ExpectedGrossPln); // 10 akcji × ostatnia dywidenda
        Assert.Equal(2, (await service.GetUpcomingAsync(userId, userId, days: 20)).Count); // tylko wyniki z końca października
        Assert.Equal(aapl.Id, events[1].Instrument.Id);
    }

    [Fact]
    public async Task Dividend_calendar_forecasts_twelve_months_and_gives_the_yield_on_cost()
    {
        var (host, userId, _) = await PortfolioAsync();
        using var disposeHost = host;
        var service = Service(host);
        await service.RefreshAsync();
        var snapshot = await host.Portfolio.GetSnapshotAsync(userId, userId);
        var rate = snapshot.Holdings.Single().ValuePln / snapshot.Holdings.Single().ValueInCurrency;

        var calendar = await service.GetDividendCalendarAsync(userId, userId);

        var row = Assert.Single(calendar.Rows);
        Assert.Equal(("AAPL", 10m, 1.04m), (row.Instrument.Symbol, row.Quantity, row.AnnualPerShare)); // stawka roczna ze źródła
        Assert.Equal(0.0104m, row.YieldOnCost); // 1,04 USD od średniej ceny zakupu 100 USD
        Assert.Equal(1.04m / 230m, row.CurrentYield);
        Assert.Equal((new DateOnly(2025, 11, 10), new DateOnly(2025, 11, 13), 0.26m, true), (row.NextExDate, row.NextPayDate, row.NextPerShare, row.NextAnnounced));
        Assert.Equal(Math.Round(10 * 1.03m * rate, 2), row.ExpectedYearPln); // 0,26 + 0,25 + 0,26 + 0,26 na akcję

        Assert.Equal(12, calendar.Months.Count);
        Assert.Equal((2025, 10), (calendar.Months[0].Year, calendar.Months[0].Month));
        Assert.Equal([(2025, 11), (2026, 2), (2026, 5), (2026, 8)], calendar.Months.Where(m => m.GrossPln > 0).Select(m => (m.Year, m.Month)));
        Assert.Equal(row.ExpectedYearPln, calendar.YearGrossPln, 1);
        Assert.NotNull(calendar.UpdatedAtUtc);

        Assert.Empty((await service.GetDividendCalendarAsync(userId, userId, [Guid.NewGuid()])).Rows); // inne konto - bez pozycji
    }

    [Fact]
    public async Task Events_of_one_instrument_are_fetched_on_demand_and_a_failing_source_keeps_the_page_working()
    {
        var (host, _, aapl) = await PortfolioAsync();
        using var disposeHost = host;
        var service = Service(host);

        Assert.Null(await service.GetAsync(aapl.Id));
        Assert.Equal(new DateOnly(2025, 10, 30), (await service.EnsureAsync(aapl))!.EarningsDate);
        await service.EnsureAsync(aapl);
        Assert.Single(host.Calendar.Requests); // drugi raz z zapisanych danych

        var bond = await host.AddInstrumentAsync("BTC-USD", 60000m, "USD", type: "CRYPTOCURRENCY", exchange: "CCC");
        Assert.Null(await service.EnsureAsync(bond)); // tylko akcje i ETF-y
        host.Time.Advance(TimeSpan.FromHours(30));
        host.Calendar.RateLimited = true;
        Assert.NotNull(await service.EnsureAsync(aapl)); // błąd źródła - zostają dane sprzed
    }

    [Fact]
    public async Task After_a_corrected_quote_symbol_the_previous_entry_does_not_fill_in_dividends_of_the_other_company()
    {
        using var host = new TestHost();
        var abc = await host.AddInstrumentAsync("ABC.WA", 50m, "PLN", exchange: "WSE");
        var service = Service(host);
        // Zły symbol: spółka z dywidendami.
        host.Calendar.Set("ABC.WA", new CorporateEvents { Dividends = [new(new DateOnly(2025, 6, 1), 2m)], ExDividendDate = new DateOnly(2025, 6, 1) });
        Assert.Single((await service.EnsureAsync(abc))!.Dividends);

        // Poprawiony symbol - spółka bez dywidend: pusta lista z nowego symbolu nie jest uzupełniana dywidendami poprzedniej spółki.
        abc.QuoteSymbol = "ABD.WA";
        host.Calendar.Set("ABD.WA", new CorporateEvents { EarningsDate = new DateOnly(2025, 11, 5) });
        host.Time.Advance(TimeSpan.FromHours(21));
        var events = await service.EnsureAsync(abc);
        Assert.Equal((new DateOnly(2025, 11, 5), 0, "ABD.WA"), (events!.EarningsDate, events.Dividends.Count, events.QuoteSymbol));

        // Ten sam symbol - częściowa odpowiedź dalej uzupełniana poprzednim wpisem.
        host.Calendar.Set("ABD.WA", new CorporateEvents { Dividends = [new(new DateOnly(2025, 9, 1), 1m)] });
        host.Time.Advance(TimeSpan.FromHours(21));
        Assert.Equal(new DateOnly(2025, 11, 5), (await service.EnsureAsync(abc))!.EarningsDate);
    }

    [Fact]
    public async Task Analyst_targets_in_another_currency_are_dropped_and_old_ones_without_currency_are_not_restored()
    {
        var host = new TestHost();
        var abc = await host.AddInstrumentAsync("ABC.WA", 50m, "PLN", exchange: "WSE");
        var service = Service(host);

        // Wpis zapisany przed zapisywaniem waluty cen docelowych: ceny bez waluty (tu w dolarach przekierowanego symbolu).
        host.Calendar.Set("ABC.WA", new CorporateEvents { EarningsDate = new DateOnly(2025, 11, 5), AnalystTargetMean = 15m, AnalystTargetHigh = 18m });
        Assert.Equal(15m, (await service.EnsureAsync(abc))!.AnalystTargetMean);

        // Po dobie źródło podaje ceny z walutą inną niż walor - odrzucone, a stare ceny bez waluty nie wracają z poprzedniego wpisu.
        host.Time.Advance(TimeSpan.FromHours(21));
        host.Calendar.Set("ABC.WA", new CorporateEvents
        {
            EarningsDate = new DateOnly(2025, 11, 5), AnalystTargetMean = 16m, AnalystTargetHigh = 19m, AnalystTargetCurrency = "USD",
        });
        var events = await service.EnsureAsync(abc);
        Assert.Equal((new DateOnly(2025, 11, 5), false), (events!.EarningsDate, events.HasAnalystTarget));

        // Ceny w walucie waloru przechodzą i zostają przy kolejnej odpowiedzi bez cen.
        host.Time.Advance(TimeSpan.FromHours(21));
        host.Calendar.Set("ABC.WA", new CorporateEvents { EarningsDate = new DateOnly(2025, 11, 5), AnalystTargetMean = 60m, AnalystTargetCurrency = "PLN" });
        Assert.Equal(60m, (await service.EnsureAsync(abc))!.AnalystTargetMean);
        host.Time.Advance(TimeSpan.FromHours(21));
        host.Calendar.Set("ABC.WA", new CorporateEvents { EarningsDate = new DateOnly(2025, 11, 5) });
        Assert.Equal(60m, (await service.EnsureAsync(abc))!.AnalystTargetMean);
    }

    [Fact]
    public async Task A_stock_without_any_events_is_not_asked_again_for_six_hours_also_from_a_new_session()
    {
        var host = new TestHost();
        var abc = await host.AddInstrumentAsync("ABC", 50m, "USD");

        Assert.Null(await Service(host).EnsureAsync(abc));
        Assert.Single(host.Calendar.Requests);

        // Nowy obwód (odświeżenie strony) - nowa instancja serwisu, ta sama pamięć procesu.
        using (var scope = host.CreateScope())
        {
            Assert.Null(await scope.ServiceProvider.GetRequiredService<CorporateCalendarService>().EnsureAsync(abc));
        }

        Assert.Single(host.Calendar.Requests);
        host.Time.Advance(CorporateEventsMisses.Cooldown);
        Assert.Null(await Service(host).EnsureAsync(abc));
        Assert.Equal(2, host.Calendar.Requests.Count);
    }

    [Fact]
    public async Task A_stale_entry_is_not_asked_again_at_every_visit_when_the_sources_return_nothing()
    {
        using var host = new TestHost();
        var abc = await host.AddInstrumentAsync("ABC", 50m, "USD");
        host.Calendar.Set("ABC", new CorporateEvents { EarningsDate = new DateOnly(2025, 11, 5) });
        Assert.NotNull(await Service(host).EnsureAsync(abc));

        // Po dobie źródło nie odpowiada: stary wpis zostaje, a kolejne otwarcia karty waloru nie pytają źródła przed końcem przerwy.
        host.Time.Advance(TimeSpan.FromHours(21));
        host.Calendar.Failure = new HttpRequestException("Brak", null, System.Net.HttpStatusCode.NotFound);
        Assert.Equal(new DateOnly(2025, 11, 5), (await Service(host).EnsureAsync(abc))!.EarningsDate);
        Assert.Equal(new DateOnly(2025, 11, 5), (await Service(host).EnsureAsync(abc))!.EarningsDate);
        Assert.Equal(2, host.Calendar.Requests.Count);

        host.Time.Advance(CorporateEventsMisses.Cooldown);
        Assert.NotNull(await Service(host).EnsureAsync(abc));
        Assert.Equal(3, host.Calendar.Requests.Count);
    }
}

