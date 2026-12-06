using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Tests;

public class MarketDataHistoryTests
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(TestHost.DefaultNow.UtcDateTime);

    [Fact]
    public async Task History_reaches_ten_years_back_or_to_older_first_trade_and_is_backfilled_only_once()
    {
        using var host = new TestHost();
        host.Quotes.ProvideHistory = true;
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id);
        await host.DepositAsync(user.Id, account, 100_000m, new DateTime(2010, 1, 4));
        var pkn = await host.AddInstrumentAsync("PKN.WA", 60m, "PLN", exchange: "WSE");
        var kgh = await host.AddInstrumentAsync("KGH.WA", 150m, "PLN", exchange: "WSE");
        await host.TradeAsync(user.Id, account, pkn, TransactionType.Buy, 10, 50m, new DateTime(2025, 1, 2)); // niedawny zakup
        await host.TradeAsync(user.Id, account, kgh, TransactionType.Buy, 5, 80m, new DateTime(2012, 3, 1)); // starszy niż 10 lat
        var market = host.Get<MarketDataService>();

        await market.EnsureHistoryAsync(onlyMissing: true);

        var requests = host.Quotes.HistoryRequests.ToDictionary(r => r.Symbol, r => r.From);
        Assert.Equal(Today.AddYears(-MarketDataService.HistoryYears), requests["PKN.WA"]); // nie od pierwszej transakcji
        Assert.Equal(new DateOnly(2012, 2, 23), requests["KGH.WA"]); // 7 dni przed pierwszą transakcją
        var saved = await host.Get<IInstrumentRepository>().GetByIdAsync(pkn.Id);
        Assert.Equal((Today.AddYears(-MarketDataService.HistoryYears), Today), (saved!.HistoryLoadedFrom!.Value, saved.HistoryLoadedUntil!.Value));

        // Kolejne odświeżenie - nic nie brakuje, bez zapytań.
        host.Quotes.HistoryRequests.Clear();
        await market.EnsureHistoryAsync(onlyMissing: true);
        Assert.DoesNotContain(host.Quotes.HistoryRequests, r => r.Symbol is "PKN.WA" or "KGH.WA");

        // Instrument z bazy sprzed zmiany (historia od pierwszej transakcji, bez zapisanego początku) - jednorazowe pobranie wstecz.
        await host.Get<IInstrumentRepository>().PatchAsync(new Dictionary<Guid, Action<Domain.Instruments.Instrument>>
        {
            [pkn.Id] = i => i.HistoryLoadedFrom = null,
        });
        await market.EnsureHistoryAsync(onlyMissing: true);
        Assert.Equal([("PKN.WA", Today.AddYears(-MarketDataService.HistoryYears))],
            host.Quotes.HistoryRequests.Where(r => r.Symbol is "PKN.WA" or "KGH.WA").Select(r => (r.Symbol, r.From)));
    }

    [Fact]
    public async Task History_after_a_break_starts_from_the_loaded_marker_not_from_todays_refreshed_quote()
    {
        using var host = new TestHost();
        host.Quotes.ProvideHistory = true;
        var pkn = await host.AddInstrumentAsync("PKN.WA", 60m, "PLN", exchange: "WSE");
        var repository = host.Get<IInstrumentRepository>();
        // Historia pobrana do 1.10, potem przerwa; po starcie odświeżanie notowań zapisało dzisiejszą cenę.
        async Task<Domain.Instruments.Instrument> AfterBreakAsync()
        {
            await repository.PatchAsync(new Dictionary<Guid, Action<Domain.Instruments.Instrument>>
            {
                [pkn.Id] = i => (i.HistoryLoadedFrom, i.HistoryLoadedUntil) = (Today.AddYears(-1), new DateOnly(2025, 10, 1)),
            });
            return (await repository.GetByIdAsync(pkn.Id))!;
        }

        await host.Get<IPriceHistoryRepository>().UpsertAsync([new Domain.Instruments.PricePoint { InstrumentId = pkn.Id, Date = Today, Close = 60m }]);
        var market = host.Get<MarketDataService>();

        await market.LoadHistoryAsync(await AfterBreakAsync());
        await market.LoadHistoryAsync(await AfterBreakAsync(), new DateOnly(2025, 10, 5)); // jawne „od” późniejsze niż znacznik

        // Od 5 dni przed znacznikiem (26.09), nie od 5 dni przed dzisiejszym notowaniem - bez luki 2-9.10.
        Assert.All(host.Quotes.HistoryRequests.Where(r => r.Symbol == "PKN.WA"), r => Assert.Equal(new DateOnly(2025, 9, 26), r.From));
    }

    [Fact]
    public async Task Missing_quotes_come_from_backup_sheet_only_when_configured_and_are_marked_until_primary_returns()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id);
        await host.DepositAsync(user.Id, account, 10_000m, new DateTime(2025, 1, 2));
        var pkn = await host.AddInstrumentAsync("PKN.WA", 60m, "PLN", exchange: "WSE");
        await host.TradeAsync(user.Id, account, pkn, TransactionType.Buy, 10, 60m, new DateTime(2025, 1, 3));
        var market = host.Get<MarketDataService>();
        var repo = host.Get<IInstrumentRepository>();
        host.Quotes.Remove("PKN.WA"); // Yahoo nie zwraca notowania
        host.Backup.Set("PKN.WA", 61.50m);

        var withoutSheet = await market.RefreshQuotesAsync();
        Assert.Equal(0, withoutSheet.FromBackup);
        Assert.Empty(host.Backup.Reads); // bez linku do arkusza źródło zapasowe nie jest używane

        await Assert.ThrowsAsync<Domain.Common.DomainException>(() => host.Settings.SetBackupQuoteSheetUrlAsync(user.Id, "http://niebezpieczny"));
        await host.Settings.SetBackupQuoteSheetUrlAsync(user.Id, " https://docs.google.com/spreadsheets/d/e/x/pub?output=csv ");
        var fromSheet = await market.RefreshQuotesAsync();

        Assert.Equal(1, fromSheet.FromBackup);
        Assert.Equal(["https://docs.google.com/spreadsheets/d/e/x/pub?output=csv"], host.Backup.Reads);
        var saved = await repo.GetByIdAsync(pkn.Id);
        Assert.Equal((61.50m, "Arkusz Google"), (saved!.LastPrice!.Value, saved.QuoteSource));
        Assert.Equal(1, await host.Settings.GetLastBackupQuoteCountAsync());

        host.Quotes.Set("PKN.WA", 62m, "PLN", exchange: "WSE"); // Yahoo wraca
        await market.RefreshQuotesAsync();
        saved = await repo.GetByIdAsync(pkn.Id);
        Assert.Equal((62m, (string?)null), (saved!.LastPrice!.Value, saved.QuoteSource));

        await host.Settings.SetBackupQuoteSheetUrlAsync(user.Id, "");
        Assert.Null(await host.Settings.GetBackupQuoteSheetUrlAsync());
    }

    [Fact]
    public async Task Provider_outage_stops_the_history_pass_and_holds_back_the_instrument_only_briefly()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id);
        await host.DepositAsync(user.Id, account, 10_000m, new DateTime(2025, 1, 2));
        foreach (var symbol in new[] { "PKN.WA", "CDR.WA", "KGH.WA" })
        {
            var instrument = await host.AddInstrumentAsync(symbol, 100m, "PLN", exchange: "WSE");
            await host.TradeAsync(user.Id, account, instrument, TransactionType.Buy, 1, 100m, new DateTime(2025, 1, 3));
        }

        var market = host.Get<MarketDataService>();
        host.Quotes.ProvideHistory = true;
        host.Quotes.Failure = new HttpRequestException("Too Many Requests", null, System.Net.HttpStatusCode.TooManyRequests);

        // Ograniczenie ruchu - przebieg kończy się na pierwszym walorze zamiast pytać (i blokować na pół dnia) wszystkie po kolei.
        Assert.Equal(0, await market.EnsureHistoryAsync());
        Assert.Single(host.Quotes.HistoryRequests);

        // Dostawca znów działa - po krótkiej przerwie historia wszystkich walorów, także tego z błędem.
        host.Quotes.Failure = null;
        host.Time.Advance(Application.DataService.LocalMarketDataSource.FailedHistoryRetry);
        Assert.True(await market.EnsureHistoryAsync() > 0);
        Assert.Superset(new HashSet<string> { "PKN.WA", "CDR.WA", "KGH.WA" }, host.Quotes.HistoryRequests.Skip(1).Select(r => r.Symbol).ToHashSet());
    }

    [Fact]
    public async Task Provider_outage_stops_the_quote_refresh_at_the_first_batch_and_a_broken_response_does_not()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var watchlist = host.Get<WatchlistService>();
        for (var i = 1; i <= 25; i++) // dwie paczki zapytań o notowania
        {
            await watchlist.SetAsync(user.Id, (await host.AddInstrumentAsync($"SPOLKA{i}.WA", 10m, "PLN", exchange: "WSE")).Id, true);
        }

        var market = host.Get<MarketDataService>();
        // Przekroczony czas, brak połączenia, ograniczenie ruchu - kolejna paczka też by nie przeszła, od razu źródło zapasowe
        // (wcześniej przerywały tylko 429 i błędy serwera, a przy przekroczonym czasie każda paczka czekała na swój).
        foreach (var outage in new Exception[]
                 {
                     NetworkFailures.HttpTimeout(), new HttpRequestException("Connection refused (query1.finance.yahoo.com:443)"), new TimeoutException(),
                     new HttpRequestException("Too Many Requests", null, System.Net.HttpStatusCode.TooManyRequests),
                 })
        {
            host.Quotes.Failure = outage;
            Assert.Single((await market.RefreshQuotesAsync()).Errors);
        }

        // Błąd samej odpowiedzi (np. uszkodzony JSON) - kolejna paczka jest pytana.
        host.Quotes.Failure = new System.Text.Json.JsonException("'<' is an invalid start of a value.");
        Assert.Equal(2, (await market.RefreshQuotesAsync()).Errors.Count);
    }

    [Fact]
    public async Task Intraday_prices_come_from_the_provider_on_demand_and_are_kept_for_a_minute()
    {
        using var host = new TestHost();
        var aapl = await host.AddInstrumentAsync("AAPL", 230m, "USD", exchange: "NMS");
        var bond = new Instrument { Symbol = "EDO0135", Name = "EDO0135", QuoteSymbol = "EDO0135", Currency = "PLN", Type = InstrumentType.TreasuryBond };
        var market = host.Get<MarketDataService>();
        var session = new IntradaySeries([new IntradayPoint(new DateTime(2025, 10, 15, 13, 30, 0, DateTimeKind.Utc), 231.20m)], 229.50m, "USD");
        var week = new IntradaySeries([new IntradayPoint(new DateTime(2025, 10, 9, 13, 30, 0, DateTimeKind.Utc), 225.10m)], 224.00m, "USD");
        host.Quotes.Intraday[("AAPL", IntradayRange.Day)] = session;
        host.Quotes.Intraday[("AAPL", IntradayRange.Week)] = week;

        // Dane przechodzą przez strukturę kontraktu źródła danych - ta sama treść, a z pamięci ten sam obiekt.
        var day = await market.GetIntradayAsync(aapl, IntradayRange.Day);
        AssertSameSeries(session, day);
        Assert.Same(day, await market.GetIntradayAsync(aapl, IntradayRange.Day)); // kolejne odświeżenie wykresu w ciągu minuty - bez pytania dostawcy
        Assert.Single(host.Quotes.IntradayRequests);

        // Tydzień („1T”) to osobne zapytanie (świece 30-minutowe z 5 sesji) i osobna pozycja w pamięci.
        var fiveDays = await market.GetIntradayAsync(aapl, IntradayRange.Week);
        AssertSameSeries(week, fiveDays);
        Assert.Same(fiveDays, await market.GetIntradayAsync(aapl, IntradayRange.Week));
        Assert.Equal([("AAPL", IntradayRange.Day), ("AAPL", IntradayRange.Week)], host.Quotes.IntradayRequests);

        // Po minucie - nowe dane; awaria dostawcy nie wywraca strony, a „brak” też jest pamiętany przez minutę (bez serii zapytań).
        host.Time.Advance(IntradayQuoteCache.Lifetime);
        host.Quotes.DetailsFailure = new HttpRequestException("Bad Gateway", null, System.Net.HttpStatusCode.BadGateway);
        Assert.Null(await market.GetIntradayAsync(aapl, IntradayRange.Day));
        Assert.Null(await market.GetIntradayAsync(aapl, IntradayRange.Day));
        Assert.Equal(3, host.Quotes.IntradayRequests.Count);

        // Obligacje skarbowe nie są notowane - bez zapytania.
        Assert.Null(await market.GetIntradayAsync(bond, IntradayRange.Day));
        Assert.Equal(3, host.Quotes.IntradayRequests.Count);
    }

    [Fact]
    public async Task Week_chart_change_is_measured_from_the_close_before_its_first_session_taken_from_daily_history()
    {
        using var host = new TestHost();
        var pkn = await host.AddInstrumentAsync("PKN.WA", 62m, "PLN", exchange: "WSE");
        var cdr = await host.AddInstrumentAsync("CDR.WA", 255m, "PLN", exchange: "WSE");
        var market = host.Get<MarketDataService>();
        var firstDay = new DateOnly(2025, 10, 9);

        // Yahoo w zakresie 5 dni podaje dla GPW jako „poprzednie zamknięcie” zamknięcie pierwszej sesji wykresu (62,50 z 9.10), a nie 8.10.
        IntradaySeries Series(decimal providerClose) =>
            new([new IntradayPoint(new DateTime(2025, 10, 9, 7, 0, 0, DateTimeKind.Utc), 61.40m)], providerClose, "PLN", firstDay);
        host.Quotes.Intraday[("PKN.WA", IntradayRange.Week)] = Series(62.50m);
        host.Quotes.Intraday[("PKN.WA", IntradayRange.Day)] = Series(62.50m);
        host.Quotes.Intraday[("CDR.WA", IntradayRange.Week)] = Series(250m);
        await host.Get<IPriceHistoryRepository>().UpsertAsync(
        [
            new PricePoint { InstrumentId = pkn.Id, Date = new DateOnly(2025, 10, 7), Close = 60.20m },
            new PricePoint { InstrumentId = pkn.Id, Date = new DateOnly(2025, 10, 8), Close = 61.00m },
            new PricePoint { InstrumentId = pkn.Id, Date = firstDay, Close = 62.50m },
            // CDR: historia nie sięga pierwszej sesji (zaległe pobieranie) - jej ostatnie zamknięcie byłoby starsze niż tydzień.
            new PricePoint { InstrumentId = cdr.Id, Date = new DateOnly(2025, 10, 1), Close = 240m },
        ]);

        Assert.Equal(61.00m, (await market.GetIntradayAsync(pkn, IntradayRange.Week))!.PreviousClose);
        Assert.Equal(250m, (await market.GetIntradayAsync(cdr, IntradayRange.Week))!.PreviousClose); // wartość dostawcy
        Assert.Equal(62.50m, (await market.GetIntradayAsync(pkn, IntradayRange.Day))!.PreviousClose); // „1D” - poprzednie zamknięcie od dostawcy jest poprawne
    }

    [Fact]
    public async Task Same_quote_symbol_on_two_instruments_breaks_neither_the_primary_nor_the_backup_source()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id);
        await host.DepositAsync(user.Id, account, 10_000m, new DateTime(2025, 1, 2));
        var pkn = await host.AddInstrumentAsync("PKN.WA", 60m, "PLN", exchange: "WSE");
        var cdr = await host.AddInstrumentAsync("CDR.WA", 300m, "PLN", exchange: "WSE");
        await host.TradeAsync(user.Id, account, pkn, TransactionType.Buy, 10, 60m, new DateTime(2025, 1, 3));
        await host.TradeAsync(user.Id, account, cdr, TransactionType.Buy, 1, 300m, new DateTime(2025, 1, 3));
        // Sama formuła zapasowa w wersji waloru - kopia z tym samym symbolem notowań co walor z bazy.
        var input = InstrumentService.ToInput(pkn);
        input.BackupQuoteFormula = "WSE:PKN";
        await host.Instruments.SaveUserVersionAsync(user.Id, pkn.Id, input);
        var copyId = (await host.Instruments.GetUserVersionAsync(user.Id, pkn.Id))!.QuoteInstrumentId!.Value;
        var market = host.Get<MarketDataService>();
        var repo = host.Get<IInstrumentRepository>();

        host.Quotes.Set("PKN.WA", 62m, "PLN", exchange: "WSE");
        await market.RefreshQuotesAsync();
        Assert.Equal((62m, 62m), ((await repo.GetByIdAsync(pkn.Id))!.LastPrice!.Value, (await repo.GetByIdAsync(copyId))!.LastPrice!.Value));

        // Yahoo nie zwraca notowań - arkusz podaje ceny wszystkich brakujących, także obu walorów z tym samym symbolem.
        host.Quotes.Remove("PKN.WA");
        host.Quotes.Remove("CDR.WA");
        host.Backup.Set("PKN.WA", 61.50m);
        host.Backup.Set("CDR.WA", 310m);
        await host.Settings.SetBackupQuoteSheetUrlAsync(user.Id, "https://docs.google.com/spreadsheets/d/e/x/pub?output=csv");
        var fromSheet = await market.RefreshQuotesAsync();
        Assert.Equal(3, fromSheet.FromBackup);
        Assert.Equal((61.50m, 310m), ((await repo.GetByIdAsync(copyId))!.LastPrice!.Value, (await repo.GetByIdAsync(cdr.Id))!.LastPrice!.Value));
    }

    [Fact]
    public async Task Backup_sheet_price_without_session_time_goes_to_history_only_after_the_session()
    {
        using var host = new TestHost(); // środa 12:00 w Warszawie - przed zamknięciem sesji
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id);
        await host.DepositAsync(user.Id, account, 10_000m, new DateTime(2025, 1, 2));
        var pkn = await host.AddInstrumentAsync("PKN.WA", 60m, "PLN", exchange: "WSE");
        await host.TradeAsync(user.Id, account, pkn, TransactionType.Buy, 10, 60m, new DateTime(2025, 1, 3));
        await host.Settings.SetBackupQuoteSheetUrlAsync(user.Id, "https://docs.google.com/spreadsheets/d/e/x/pub?output=csv");
        host.Quotes.Remove("PKN.WA");
        host.Backup.Set("PKN.WA", 61.50m); // arkusz bez czasu notowania - rano to wczorajsze zamknięcie
        var market = host.Get<MarketDataService>();
        var prices = host.Get<IPriceHistoryRepository>();

        await market.RefreshQuotesAsync();
        Assert.Equal(61.50m, (await host.Get<IInstrumentRepository>().GetByIdAsync(pkn.Id))!.LastPrice); // kurs bieżący tak
        Assert.Empty(await prices.GetAsync(pkn.Id, Today, Today)); // punkt historii nie

        host.Time.Advance(TimeSpan.FromHours(7)); // 19:00 - po sesji GPW
        await market.RefreshQuotesAsync();
        Assert.Equal([61.50m], (await prices.GetAsync(pkn.Id, Today, Today)).Select(p => p.Close));
    }

    [Fact]
    public async Task Extended_hours_prices_are_fetched_for_us_stocks_only_outside_the_regular_session()
    {
        using var host = new TestHost(); // środa 10:00 UTC = 6:00 w Nowym Jorku - przed sesją
        var user = await host.RegisterAsync("jan");
        var aapl = await host.AddInstrumentAsync("AAPL", 230m, "USD", exchange: "NMS");
        var pkn = await host.AddInstrumentAsync("PKN.WA", 60m, "PLN", exchange: "WSE");
        var watchlist = host.Get<WatchlistService>();
        await watchlist.SetAsync(user.Id, aapl.Id, true);
        await watchlist.SetAsync(user.Id, pkn.Id, true);
        host.Quotes.Extended["AAPL"] = new ExtendedQuote("AAPL", ExtendedSession.PreMarket, 234.60m, new DateTime(2025, 10, 15, 9, 55, 0, DateTimeKind.Utc));
        var market = host.Get<MarketDataService>();
        var repo = host.Get<IInstrumentRepository>();

        Assert.Equal(1, await market.RefreshExtendedHoursAsync());

        var saved = (await repo.GetByIdAsync(aapl.Id))!;
        Assert.Equal(["AAPL"], host.Quotes.ExtendedRequests); // GPW nie ma notowań pozasesyjnych
        Assert.Equal((234.60m, ExtendedSession.PreMarket), (saved.ExtendedPrice, saved.ExtendedSession));
        Assert.True(saved.HasCurrentExtendedPrice);
        Assert.Equal(2m, saved.ExtendedChangePercent); // 234,60 wobec 230 z sesji regularnej
        Assert.Equal(230m, saved.LastPrice); // wycena bez zmian

        host.Time.Advance(TimeSpan.FromHours(5)); // 11:00 w Nowym Jorku - sesja regularna
        Assert.Equal(0, await market.RefreshExtendedHoursAsync());
        Assert.Single(host.Quotes.ExtendedRequests);
    }

    [Fact]
    public async Task Missing_sectors_of_held_stocks_come_from_the_provider_in_polish_and_manual_ones_stay()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var aapl = await host.AddInstrumentAsync("AAPL", 230m, "USD", exchange: "NMS");
        var pkn = await host.AddInstrumentAsync("PKN.WA", 60m, "PLN", exchange: "WSE");
        var nosector = await host.AddInstrumentAsync("XYZ", 10m, "USD", exchange: "NMS");
        var etf = await host.AddInstrumentAsync("SPY", 500m, "USD", "ETF", "PCX");
        var repo = host.Get<IInstrumentRepository>();
        await repo.PatchAsync(new Dictionary<Guid, Action<Instrument>> { [pkn.Id] = i => i.Sector = "Paliwa" }); // wpisany ręcznie
        var watchlist = host.Get<WatchlistService>();
        foreach (var i in new[] { aapl, pkn, nosector, etf })
        {
            await watchlist.SetAsync(user.Id, i.Id, true);
        }

        host.Quotes.Profiles["AAPL"] = new InstrumentProfile("Technology", "Consumer Electronics");
        host.Quotes.Profiles["PKN.WA"] = new InstrumentProfile("Energy", "Oil & Gas Refining & Marketing");
        var market = host.Get<MarketDataService>();

        Assert.Equal(1, await market.FillMissingSectorsAsync());
        Assert.Equal("Technologia", (await repo.GetByIdAsync(aapl.Id))!.Sector);
        Assert.Equal("Paliwa", (await repo.GetByIdAsync(pkn.Id))!.Sector); // ręczny sektor bez zmian
        Assert.Equal(["AAPL", "XYZ"], host.Quotes.ProfileRequests.Order()); // ETF i spółka z sektorem - bez pytania

        Assert.Equal(0, await market.FillMissingSectorsAsync()); // XYZ bez profilu - kolejna próba dopiero po dobie
        Assert.Equal(2, host.Quotes.ProfileRequests.Count);
    }

    [Fact]
    public async Task Server_errors_and_timeouts_stop_the_extended_hours_and_sector_passes_without_holding_back_the_stocks()
    {
        using var host = new TestHost(); // środa 10:00 UTC = 6:00 w Nowym Jorku - przed sesją
        var user = await host.RegisterAsync("jan");
        var watchlist = host.Get<WatchlistService>();
        foreach (var symbol in new[] { "AAPL", "MSFT" })
        {
            await watchlist.SetAsync(user.Id, (await host.AddInstrumentAsync(symbol, 100m, "USD", exchange: "NMS")).Id, true);
        }

        var market = host.Get<MarketDataService>();
        host.Quotes.DetailsFailure = new HttpRequestException("Bad Gateway", null, System.Net.HttpStatusCode.BadGateway);
        Assert.Equal(0, await market.RefreshExtendedHoursAsync());
        Assert.Single(host.Quotes.ExtendedRequests); // awaria dostawcy - bez pytania o kolejne walory
        host.Quotes.DetailsFailure = new TaskCanceledException("Przekroczony czas HttpClienta");
        Assert.Equal(0, await market.FillMissingSectorsAsync());
        Assert.Single(host.Quotes.ProfileRequests);

        // Dostawca znów działa - sektory obu spółek od razu, a nie dopiero po dobie dla tej z błędem.
        host.Quotes.DetailsFailure = null;
        host.Quotes.Profiles["AAPL"] = new InstrumentProfile("Technology", "Consumer Electronics");
        host.Quotes.Profiles["MSFT"] = new InstrumentProfile("Technology", "Software - Infrastructure");
        Assert.Equal(2, await market.FillMissingSectorsAsync());
    }

    [Theory]
    [InlineData("2025-10-15T09:00:00Z", true)]  // 5:00 w Nowym Jorku - przed sesją
    [InlineData("2025-10-15T14:00:00Z", false)] // 10:00 - sesja regularna
    [InlineData("2025-10-15T21:30:00Z", true)]  // 17:30 - po sesji
    [InlineData("2025-10-16T01:00:00Z", false)] // 21:00 - po notowaniach pozasesyjnych
    [InlineData("2025-10-18T14:00:00Z", false)] // sobota
    public void Us_extended_hours_window_follows_new_york_time(string utc, bool expected) =>
        Assert.Equal(expected, MarketDataService.IsUsExtendedHours(DateTime.Parse(utc, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal)));

    [Fact]
    public void Extended_price_gives_an_informative_change_of_the_position_value_in_pln()
    {
        var aapl = new Instrument
        {
            Symbol = "AAPL", Currency = "USD", LastPrice = 230m, LastPriceTimeUtc = new DateTime(2025, 10, 14, 20, 0, 0, DateTimeKind.Utc),
            ExtendedPrice = 234.60m, ExtendedPriceTimeUtc = new DateTime(2025, 10, 15, 9, 55, 0, DateTimeKind.Utc), ExtendedSession = ExtendedSession.PreMarket,
        };
        var pkn = new Instrument { Symbol = "PKN", Currency = "PLN", LastPrice = 60m };
        var holding = new HoldingView { Instrument = aapl, Quantity = 10, Price = 230m, ValueInCurrency = 2300m, ValuePln = 9200m }; // USD/PLN 4,00
        var snapshot = new PortfolioSnapshot
        {
            Accounts =
            [
                new AccountView
                {
                    Account = Domain.Accounts.BrokerAccount.Create(Guid.NewGuid(), "IBKR", Domain.Accounts.BrokerKind.InteractiveBrokers,
                        Domain.Accounts.AccountWrapper.Standard, "PLN", []),
                    Holdings = [holding, new HoldingView { Instrument = pkn, Quantity = 5, Price = 60m, ValueInCurrency = 300m, ValuePln = 300m }],
                },
            ],
        };

        Assert.Equal(184m, holding.ExtendedChangePln); // 10 szt. × 4,60 USD × 4,00
        Assert.Equal(184m, snapshot.ExtendedChangePln); // PKN bez notowań pozasesyjnych
        Assert.Null(new PortfolioSnapshot().ExtendedChangePln);
    }

    [Fact]
    public void Extended_price_older_than_the_regular_quote_is_not_current()
    {
        var instrument = new Instrument
        {
            LastPrice = 100m, LastPriceTimeUtc = new DateTime(2025, 10, 15, 14, 0, 0, DateTimeKind.Utc),
            ExtendedPrice = 98m, ExtendedPriceTimeUtc = new DateTime(2025, 10, 15, 13, 25, 0, DateTimeKind.Utc), ExtendedSession = ExtendedSession.PreMarket,
        };

        Assert.False(instrument.HasCurrentExtendedPrice); // sesja regularna już trwa
        Assert.Null(instrument.ExtendedChangePercent);
    }

    [Fact]
    public async Task Provider_timeout_is_a_download_error_not_a_cancellation_and_backup_sheet_is_still_asked()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id);
        await host.DepositAsync(user.Id, account, 10_000m, new DateTime(2025, 1, 2));
        var pkn = await host.AddInstrumentAsync("PKN.WA", 60m, "PLN", exchange: "WSE");
        await host.TradeAsync(user.Id, account, pkn, TransactionType.Buy, 10, 60m, new DateTime(2025, 1, 3));
        await host.Settings.SetBackupQuoteSheetUrlAsync(user.Id, "https://docs.google.com/spreadsheets/d/e/x/pub?output=csv");
        host.Backup.Set("PKN.WA", 61.50m);
        var market = host.Get<MarketDataService>();
        host.Quotes.Failure = NetworkFailures.HttpTimeout(); // Yahoo nie odpowiada - HttpClient przerywa żądanie

        var refresh = await market.RefreshQuotesAsync();

        Assert.Single(refresh.Errors);
        Assert.Equal(1, refresh.FromBackup); // arkusz zapasowy odpytany mimo awarii dostawcy podstawowego
        Assert.Equal(61.50m, (await host.Get<IInstrumentRepository>().GetByIdAsync(pkn.Id))!.LastPrice);
        Assert.Equal(0, await market.LoadHistoryAsync(pkn)); // historia - pominięta do następnej próby
        Assert.Equal(0, await market.EnsureHistoryAsync(onlyMissing: false));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("  ", null)]
    [InlineData("lon:ntsx", "=GOOGLEFINANCE(\"LON:NTSX\")")]
    [InlineData(" =GOOGLEFINANCE(\"KRX:005930\")*25 ", "=GOOGLEFINANCE(\"KRX:005930\")*25")]
    public void Backup_formula_accepts_formula_or_bare_google_symbol(string? input, string? expected) =>
        Assert.Equal(expected, InstrumentService.NormalizeBackupFormula(input));

    [Fact]
    public async Task Backup_formula_is_saved_with_instrument_and_rejected_when_not_a_formula()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin"); // pierwszy użytkownik jest administratorem
        var wtef = await host.AddInstrumentAsync("WTEF.DE", 38.8m, "EUR", exchange: "GER");
        var input = InstrumentService.ToInput(wtef);

        input.BackupQuoteFormula = "NTSX";
        await Assert.ThrowsAsync<Domain.Common.DomainException>(() => host.Instruments.UpdateAsync(admin.Id, wtef.Id, input));

        input.BackupQuoteFormula = "=GOOGLEFINANCE(\"LON:NTSX\")*GOOGLEFINANCE(\"CURRENCY:USDEUR\")";
        await host.Instruments.UpdateAsync(admin.Id, wtef.Id, input);
        var saved = await host.Get<IInstrumentRepository>().GetByIdAsync(wtef.Id);
        Assert.Equal(input.BackupQuoteFormula, saved!.BackupQuoteFormula);
        Assert.Equal(input.BackupQuoteFormula, InstrumentService.ToInput(saved).BackupQuoteFormula);
    }

    [Fact]
    public async Task Instrument_without_history_at_the_source_is_not_asked_for_ten_years_every_cycle()
    {
        using var host = new TestHost(); // atrapa bez historii (jak indeksy GPW w Yahoo)
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id);
        await host.DepositAsync(user.Id, account, 10_000m, new DateTime(2025, 1, 2));
        var wig = await host.AddInstrumentAsync("WIG20.WA", 2500m, "PLN", exchange: "WSE");
        await host.TradeAsync(user.Id, account, wig, TransactionType.Buy, 1, 2400m, new DateTime(2025, 2, 3));
        var market = host.Get<MarketDataService>();

        await market.EnsureHistoryAsync(onlyMissing: true);
        await market.EnsureHistoryAsync(onlyMissing: true);
        await market.GetHistoryAsync(wig.Id); // podgląd wykresu
        Assert.Single(host.Quotes.HistoryRequests, r => r.Symbol == "WIG20.WA");

        host.Time.Advance(Application.DataService.LocalMarketDataSource.EmptyHistoryRetry + TimeSpan.FromMinutes(1));
        await market.EnsureHistoryAsync(onlyMissing: true);
        Assert.Equal(2, host.Quotes.HistoryRequests.Count(r => r.Symbol == "WIG20.WA"));
    }

    [Fact]
    public async Task Changing_quote_symbol_reloads_full_history_from_the_new_symbol()
    {
        using var host = new TestHost();
        host.Quotes.ProvideHistory = true;
        var user = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(user.Id);
        await host.DepositAsync(user.Id, account, 10_000m, new DateTime(2025, 1, 2));
        var samsung = await host.AddInstrumentAsync("SMSN.L", 1179.5m, "USD", exchange: "LSE");
        await host.TradeAsync(user.Id, account, samsung, TransactionType.Buy, 1, 900m, new DateTime(2025, 2, 3));
        samsung = (await host.Get<IInstrumentRepository>().GetByIdAsync(samsung.Id))!;
        var market = host.Get<MarketDataService>();
        await market.EnsureHistoryAsync(onlyMissing: true);

        // Punkt starego symbolu z dnia, którego nowy symbol nie notował - nie może zostać w historii.
        var stalePoint = new DateOnly(2025, 12, 24);
        await host.Get<IPriceHistoryRepository>().UpsertAsync([new Domain.Instruments.PricePoint { InstrumentId = samsung.Id, Date = stalePoint, Close = 1179.5m }]);
        var input = InstrumentService.ToInput(samsung);
        input.QuoteSymbol = "smsn.il ";
        await host.Instruments.UpdateAsync(user.Id, samsung.Id, input);
        var changed = await host.Get<IInstrumentRepository>().GetByIdAsync(samsung.Id);
        Assert.Equal("SMSN.IL", changed!.QuoteSymbol);
        Assert.Null(changed.HistoryLoadedUntil);
        Assert.Empty(await host.Get<IPriceHistoryRepository>().GetAsync(samsung.Id));

        host.Quotes.HistoryRequests.Clear();
        await market.EnsureHistoryAsync(onlyMissing: true);
        Assert.Contains(("SMSN.IL", Today.AddYears(-MarketDataService.HistoryYears)), host.Quotes.HistoryRequests.Select(r => (r.Symbol, r.From)));

        // Zapis bez zmiany symbolu nie kasuje znaczników historii.
        await host.Instruments.UpdateAsync(user.Id, samsung.Id, InstrumentService.ToInput((await host.Get<IInstrumentRepository>().GetByIdAsync(samsung.Id))!));
        Assert.NotNull((await host.Get<IInstrumentRepository>().GetByIdAsync(samsung.Id))!.HistoryLoadedUntil);
    }

    private static void AssertSameSeries(IntradaySeries expected, IntradaySeries? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected.Points, actual.Points);
        Assert.Equal((expected.PreviousClose, expected.Currency, expected.FirstSessionDate), (actual.PreviousClose, actual.Currency, actual.FirstSessionDate));
    }
}
