using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.DataService;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;

namespace FinTeczka.Application.Tests.DataService;

/// <summary>Własne źródła notowań administratora (Opis.txt pkt 86): ustawienia, harmonogram, dopasowanie walorów i miejsce w kolejności źródeł.</summary>
public class CustomQuoteSourceServiceTests
{
    private const string Url = "https://kursy.example/akcje.json";

    private static CustomQuoteSource Source(CustomQuotePlacement placement = CustomQuotePlacement.BeforePrimary) =>
        new() { Name = "Dom maklerski - akcje", Url = Url, Placement = placement };

    /// <summary>Host z administratorem, zapisanym źródłem i pierwszym pobraniem (po losowym opóźnieniu pierwszego terminu).</summary>
    private static async Task<(TestHost Host, Guid AdminId, CustomQuoteSourceService Service, CustomQuoteSource Source)> FetchedAsync(
        CustomQuotePlacement placement, params CustomQuoteRow[] rows)
    {
        var host = new TestHost(); // środa 15.10.2025, 12:00 czasu polskiego - w trakcie sesji
        var admin = await host.RegisterAsync("admin");
        var service = host.Get<CustomQuoteSourceService>();
        var source = await service.SaveAsync(admin.Id, Source(placement));
        host.CustomQuotes.Responses[Url] = FakeCustomQuoteFeed.Ok(rows);
        // Pierwszy termin: teraz + losowe 0-180 s - przy wylosowanym 0 plik pobiera się od razu; inaczej po minięciu okna opóźnienia.
        // Nie przesuwamy zegara, gdy pobranie już zaszło: po powrocie zegar stoi w chwili LastAttemptUtc, więc kolejny termin to zawsze 15-18 minut naprzód.
        await service.RunDueAsync();
        if (host.CustomQuotes.Requests.Count == 0)
        {
            host.Time.Advance(TimeSpan.FromMinutes(4));
            await service.RunDueAsync();
        }
        Assert.Single(host.CustomQuotes.Requests);
        return (host, admin.Id, service, source);
    }

    [Fact]
    public async Task Only_the_administrator_saves_sources_and_the_settings_protect_the_providers_server()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var user = await host.RegisterAsync("jan");
        var service = host.Get<CustomQuoteSourceService>();

        await Assert.ThrowsAsync<AccessDeniedException>(() => service.SaveAsync(user.Id, Source()));
        var tooOften = await Assert.ThrowsAsync<DomainException>(() => service.SaveAsync(admin.Id, Source() with { IntervalMinutes = 5 }));
        Assert.Contains("15 minut", tooOften.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<DomainException>(() => service.SaveAsync(admin.Id, Source() with { Url = "ftp://kursy.example/plik" }));
        await Assert.ThrowsAsync<DomainException>(() => service.SaveAsync(admin.Id, Source() with { Url = "http://169.254.169.254/latest" }));
        await Assert.ThrowsAsync<DomainException>(() => service.SaveAsync(admin.Id, Source() with { Url = "https://login:haslo@kursy.example/plik" }));
        await Assert.ThrowsAsync<DomainException>(() => service.SaveAsync(admin.Id, Source() with { SessionStart = new TimeOnly(18, 0) }));

        var saved = await service.SaveAsync(admin.Id, Source() with { Name = "  Akcje  ", Currency = "pln", SymbolSuffix = " .WA " });
        Assert.Equal(("Akcje", "PLN", ".WA"), (saved.Name, saved.Currency, saved.SymbolSuffix));
        Assert.Single(await service.GetSourcesAsync());
        await service.DeleteAsync(admin.Id, saved.Id);
        Assert.Empty(await service.GetSourcesAsync());
    }

    [Fact]
    public async Task A_source_before_yahoo_prices_the_instruments_it_knows_by_isin_or_symbol_and_always_in_the_instruments_currency()
    {
        var (host, adminId, service, source) = await FetchedAsync(CustomQuotePlacement.BeforePrimary,
            FakeCustomQuoteFeed.Row("ALF", null, 10.5m, 10m),
            FakeCustomQuoteFeed.Row("ZMIENIONY", "PLBETA000012", 21m, 20m),
            FakeCustomQuoteFeed.Row("SAP", "DE0007164600", 900m, 905m)); // ta sama spółka na GPW w złotych
        using var disposeHost = host;
        var alfa = await host.AddInstrumentAsync("ALF.WA", 10.2m, "PLN", exchange: "WSE");
        var beta = await host.AddInstrumentAsync("BET.WA", 20.4m, "PLN", exchange: "WSE");
        beta.Isin = "PLBETA000012";
        await host.Get<IInstrumentRepository>().UpdateAsync(beta);
        var sap = await host.AddInstrumentAsync("SAP.DE", 200m, "EUR", exchange: "GER");
        sap.Isin = "DE0007164600";
        await host.Get<IInstrumentRepository>().UpdateAsync(sap);

        var batch = await host.Get<LocalMarketDataSource>().GetQuotesAsync([alfa, beta, sap]);

        Assert.Equal((10.5m, 10m, "Dom maklerski - akcje"), (batch.Quotes[alfa.Id].Quote.Price, batch.Quotes[alfa.Id].Quote.PreviousClose, batch.Quotes[alfa.Id].Origin));
        Assert.Equal(21m, batch.Quotes[beta.Id].Quote.Price);  // po ISIN, choć symbol w pliku inny
        Assert.Equal(200m, batch.Quotes[sap.Id].Quote.Price);  // spółka z Xetry w euro - od dostawcy podstawowego, nie z GPW w złotych
        Assert.Null(batch.Quotes[sap.Id].Origin);
        var view = Assert.Single(await service.GetViewsAsync(adminId));
        Assert.Equal((true, true, 2, "JSON", 3), (view.HasData, view.Fresh, view.Matched, view.State.Format, view.State.Rows));
        Assert.Equal(source.Id, view.Source.Id);
    }

    [Fact]
    public async Task Catalyst_bond_with_a_nominal_value_gets_the_percent_quote_as_the_price_of_one_bond_and_without_it_is_skipped()
    {
        var (host, adminId, service, source) = await FetchedAsync(CustomQuotePlacement.BeforePrimary,
            FakeCustomQuoteFeed.Row("PCR0327", "PLPCR0000027", 101.25m, 101m),
            FakeCustomQuoteFeed.Row("KRU0328", null, 99.5m, 99.8m));
        using var disposeHost = host;
        var repository = host.Get<IInstrumentRepository>();
        var withNominal = new Instrument
        {
            Symbol = "PCR0327", Name = "Obligacje PCR", QuoteSymbol = "PCR0327.WA", Isin = "PLPCR0000027", Currency = "PLN", Type = InstrumentType.Bond,
            NominalValue = 1000m, IsWatched = true,
        };
        var withoutNominal = new Instrument
        {
            Symbol = "KRU0328", Name = "Obligacje KRU", QuoteSymbol = "KRU0328.WA", Currency = "PLN", Type = InstrumentType.Bond, IsWatched = true,
        };
        await repository.AddAsync(withNominal);
        await repository.AddAsync(withoutNominal);

        await host.Get<MarketDataService>().RefreshQuotesAsync();

        var priced = (await repository.GetByIdAsync(withNominal.Id))!;
        Assert.Equal((1012.5m, 1010m, "Dom maklerski - akcje"), (priced.LastPrice, priced.PreviousClose, priced.QuoteSource));
        Assert.Null((await repository.GetByIdAsync(withoutNominal.Id))!.LastPrice); // procent nominału nie jest ceną sztuki

        // Wykres z dnia z adresu świec - też w cenie sztuki.
        await service.SaveAsync(adminId, source with { IntradayUrl = "https://kursy.example/wykres?symbol={symbol}&resolution={interwal}&from={od}&to={do}" });
        host.CustomQuotes.Intraday[("PCR0327", IntradaySpan.Day)] = new CustomIntradayResponse(
            [new CustomCandle(new DateTime(2025, 10, 15, 8, 0, 0, DateTimeKind.Utc), 101.1m, 101.4m, 101m, 101.3m, 10)], null);
        var point = (await host.Get<LocalMarketDataSource>().GetIntradayAsync(priced, IntradaySpan.Day))!.Response.Points.Single();
        Assert.Equal((1013m, 1011m, 1014m), (point.Price, point.Open!.Value, point.High!.Value));

        // Poprawiony nominał (100 zamiast 1000): kurs i historia przeliczone na nowy nominał.
        var input = InstrumentService.ToInput(priced);
        Assert.Equal(1000m, input.NominalValue);
        input.NominalValue = 100m;
        await host.Get<InstrumentService>().UpdateAsync(adminId, priced.Id, input);
        var corrected = (await repository.GetByIdAsync(priced.Id))!;
        Assert.Equal((101.25m, 101m), (corrected.LastPrice, corrected.PreviousClose));
        Assert.Equal(101.25m, Assert.Single(await host.Get<IPriceHistoryRepository>().GetAsync(priced.Id)).Close);

        // Nominał tylko przy obligacjach - po zmianie rodzaju znika.
        input.Type = InstrumentType.Stock;
        await host.Get<InstrumentService>().UpdateAsync(adminId, priced.Id, input);
        Assert.Null((await repository.GetByIdAsync(priced.Id))!.NominalValue);
    }

    [Fact]
    public async Task A_backup_source_only_fills_instruments_without_a_price_and_an_implausible_price_is_rejected()
    {
        var (host, _, _, _) = await FetchedAsync(CustomQuotePlacement.Backup,
            FakeCustomQuoteFeed.Row("ALF", null, 99m),
            FakeCustomQuoteFeed.Row("BET", null, 33m),
            FakeCustomQuoteFeed.Row("GAM", null, 4_000m, 4_100m)); // inna jednostka niż walor (40 zł)
        using var disposeHost = host;
        var alfa = await host.AddInstrumentAsync("ALF.WA", 10.2m, "PLN", exchange: "WSE");
        var beta = await host.AddInstrumentAsync("BET.WA", 30m, "PLN", exchange: "WSE");
        var gamma = await host.AddInstrumentAsync("GAM.WA", 40m, "PLN", exchange: "WSE");
        var market = host.Get<MarketDataService>();
        await market.RefreshQuotesAsync(); // ostatnie kursy od dostawcy podstawowego
        host.Quotes.Remove("BET.WA");
        host.Quotes.Remove("GAM.WA");

        var batch = await host.Get<LocalMarketDataSource>().GetQuotesAsync(
            [(await host.Get<IInstrumentRepository>().GetByIdAsync(alfa.Id))!, (await host.Get<IInstrumentRepository>().GetByIdAsync(beta.Id))!,
                (await host.Get<IInstrumentRepository>().GetByIdAsync(gamma.Id))!]);

        Assert.Equal((10.2m, (string?)null), (batch.Quotes[alfa.Id].Quote.Price, batch.Quotes[alfa.Id].Origin)); // zapas nie zastępuje Yahoo
        Assert.Equal(33m, batch.Quotes[beta.Id].Quote.Price);
        Assert.False(batch.Quotes.ContainsKey(gamma.Id));
    }

    [Fact]
    public async Task Schedule_keeps_the_interval_backs_off_after_failures_asks_conditionally_and_waits_for_the_session()
    {
        var (host, adminId, service, _) = await FetchedAsync(CustomQuotePlacement.BeforePrimary, FakeCustomQuoteFeed.Row("ALF", null, 10m));
        using var disposeHost = host;
        Assert.Single(host.CustomQuotes.Requests);

        // Przed upływem odstępu - bez zapytania; zadanie śpi do terminu (15 minut + losowe opóźnienie).
        host.Time.Advance(TimeSpan.FromMinutes(14));
        var (_, sleep) = await service.RunDueAsync();
        Assert.Single(host.CustomQuotes.Requests);
        Assert.InRange(sleep, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(4));

        // Po odstępie - zapytanie warunkowe ze znacznikiem poprzedniej odpowiedzi; „bez zmian” zostawia kursy.
        host.CustomQuotes.Responses[Url] = new CustomFeedResponse(CustomFeedStatus.NotModified, null, "\"v1\"", null, null, null);
        host.Time.Advance(TimeSpan.FromMinutes(4));
        Assert.False((await service.RunDueAsync()).Updated);
        Assert.Equal((Url, "\"v1\""), host.CustomQuotes.Requests[^1]);
        Assert.True(Assert.Single(await service.GetViewsAsync(adminId)).Fresh);

        // Błąd: przerwa dłuższa niż odstęp (Retry-After 50 minut), wpis w dzienniku źródeł.
        host.CustomQuotes.Responses[Url] = new CustomFeedResponse(CustomFeedStatus.Failed, null, null, null, TimeSpan.FromMinutes(50),
            "serwer prosi o rzadsze zapytania (HTTP 429)");
        host.Time.Advance(TimeSpan.FromMinutes(18));
        await service.RunDueAsync();
        var state = Assert.Single(await service.GetViewsAsync(adminId)).State;
        Assert.Equal(1, state.Failures);
        Assert.InRange(state.NextAttemptUtc!.Value - state.LastAttemptUtc!.Value, TimeSpan.FromMinutes(50), TimeSpan.FromMinutes(53));
        var health = (await host.Get<DataSourceMonitor>().GetAsync()).Sources.Single(s => s.Source == DataSource.CustomQuotes).State;
        Assert.True(health.IsFailing);
        Assert.Contains("HTTP 429", health.LastError, StringComparison.Ordinal);

        // Po sesji (piątek 17:40 → poniedziałek 9:00) - bez zapytań do początku następnej sesji.
        host.Time.SetUtcNow(new DateTimeOffset(2025, 10, 17, 15, 40, 0, TimeSpan.Zero));
        var count = host.CustomQuotes.Requests.Count;
        await service.RunDueAsync();
        Assert.Equal(count, host.CustomQuotes.Requests.Count);
        var next = host.Get<IAppClock>().ToLocal(Assert.Single(await service.GetViewsAsync(adminId)).State.NextAttemptUtc!.Value);
        Assert.InRange(next, new DateTime(2025, 10, 20, 9, 0, 0), new DateTime(2025, 10, 20, 9, 3, 0));

        // Źródło z błędem usunięte - awaria w dzienniku źródeł gaśnie (bez powiadomień o awarii bez końca).
        await service.DeleteAsync(adminId, Assert.Single(await service.GetViewsAsync(adminId)).Source.Id);
        await service.RunDueAsync();
        Assert.False((await host.Get<DataSourceMonitor>().GetAsync()).Sources.Single(s => s.Source == DataSource.CustomQuotes).State.IsFailing);
    }

    [Fact]
    public async Task History_fills_missing_session_days_of_used_instruments_one_day_per_interval_only_with_rows_from_that_day()
    {
        using var host = new TestHost(); // środa 15.10.2025, 12:00
        var admin = await host.RegisterAsync("admin");
        var service = host.Get<CustomQuoteSourceService>();
        var alfa = await host.AddInstrumentAsync("ALF.WA", 10.2m, "PLN", exchange: "WSE");
        await host.AddInstrumentAsync("BET.WA", 20m, "PLN", exchange: "WSE"); // nieużywany - jego luk program nie uzupełnia
        await host.Get<WatchlistService>().SetAsync(admin.Id, alfa.Id, true);
        // Historia od 8.10 (7 dni wstecz): brakuje 13.10 i 9.10.
        await host.Get<IPriceHistoryRepository>().UpsertAsync([.. new[] { 14, 10, 8 }.Select(d => new PricePoint { InstrumentId = alfa.Id, Date = new DateOnly(2025, 10, d), Close = 10m })]);
        const string Dated = "https://kursy.example/akcje.json?date={data}";
        string DayUrl(int day) => CustomQuoteSchedule.HistoryUrlFor(Dated, new DateOnly(2025, 10, day));
        DateTime At(int day) => new(2025, 10, day, 15, 5, 0, DateTimeKind.Utc);
        host.CustomQuotes.Responses[Url] = FakeCustomQuoteFeed.Ok(FakeCustomQuoteFeed.Row("ALF", null, 10.5m), FakeCustomQuoteFeed.Row("BET", null, 21m));
        // Serwer pomija datę i oddaje dzisiejsze kursy - nic nie trafia pod 13.10.
        host.CustomQuotes.Responses[DayUrl(13)] = FakeCustomQuoteFeed.Day(FakeCustomQuoteFeed.Row("ALF", null, 10.5m, timeUtc: At(15)));
        await service.SaveAsync(admin.Id, Source() with { HistoryUrl = Dated, HistoryDays = 7 });
        var prices = host.Get<IPriceHistoryRepository>();
        async Task<IReadOnlyList<(DateOnly, decimal)>> Bars() => (await prices.GetAsync(alfa.Id)).Select(p => (p.Date, p.Close)).ToList();
        int DayRequests() => host.CustomQuotes.Requests.Count(r => r.Url.Contains("?date=", StringComparison.Ordinal));

        await service.RunDueAsync();
        host.Time.Advance(TimeSpan.FromMinutes(4));
        await service.RunDueAsync(); // kursy bieżące i pierwszy dzień historii (po losowym opóźnieniu)
        Assert.Equal(1, DayRequests());
        Assert.Equal(3, (await Bars()).Count);
        var state = Assert.Single(await service.GetViewsAsync(admin.Id)).State;
        Assert.Equal(1, state.HistoryFailures);
        Assert.Contains("nie ma kursów z tego dnia", state.HistoryLastError, StringComparison.Ordinal);

        // Po przerwie - ten sam dzień od nowa, już z kursem z 13.10.
        host.CustomQuotes.Responses[DayUrl(13)] = FakeCustomQuoteFeed.Day(FakeCustomQuoteFeed.Row("ALF", null, 10.4m, timeUtc: At(13)),
            FakeCustomQuoteFeed.Row("BET", null, 19m, timeUtc: At(13)));
        host.CustomQuotes.Responses[DayUrl(9)] = FakeCustomQuoteFeed.Day(FakeCustomQuoteFeed.Row("ALF", null, 1_000m, timeUtc: At(9))); // inna jednostka
        host.Time.Advance(TimeSpan.FromMinutes(18));
        await service.RunDueAsync();
        Assert.Contains((new DateOnly(2025, 10, 13), 10.4m), await Bars());
        Assert.Empty(await prices.GetAsync((await host.Get<IInstrumentRepository>().GetByQuoteSymbolAsync("BET.WA"))!.Id));

        // Następny brakujący dzień - kurs w innej jednostce pominięty, ale dzień pobrany; potem luk do pobrania już nie ma - bez zapytań.
        host.Time.Advance(TimeSpan.FromMinutes(18));
        await service.RunDueAsync();
        host.Time.Advance(TimeSpan.FromMinutes(18));
        await service.RunDueAsync();
        Assert.Equal(3, DayRequests());
        Assert.Equal(4, (await Bars()).Count);
        state = Assert.Single(await service.GetViewsAsync(admin.Id)).State;
        Assert.Equal((0, 1), (state.HistoryFailures, state.HistoryPoints));
        Assert.Equal([new DateOnly(2025, 10, 13), new DateOnly(2025, 10, 9)], state.HistoryDone);

        // Inny adres z datą - pobrane dni dotyczyły poprzedniego.
        await service.SaveAsync(admin.Id, Assert.Single(await service.GetSourcesAsync()) with { HistoryUrl = "https://kursy.example/{data:yyyyMMdd}.json" });
        Assert.Empty(Assert.Single(await service.GetViewsAsync(admin.Id)).State.HistoryDone);
        await Assert.ThrowsAsync<DomainException>(() => service.SaveAsync(admin.Id, Source() with { HistoryUrl = "https://kursy.example/akcje.json?date=2025-10-13" }));
    }

    [Fact]
    public async Task A_day_without_its_rows_twice_is_set_aside_and_a_new_instrument_with_gaps_walks_the_days_again()
    {
        using var host = new TestHost(); // środa 15.10.2025, 12:00
        var admin = await host.RegisterAsync("admin");
        var service = host.Get<CustomQuoteSourceService>();
        var alfa = await host.AddInstrumentAsync("ALF.WA", 10.2m, "PLN", exchange: "WSE");
        var gamma = await host.AddInstrumentAsync("GAM.WA", 5m, "PLN", exchange: "WSE");
        var watchlist = host.Get<WatchlistService>();
        await watchlist.SetAsync(admin.Id, alfa.Id, true);
        var prices = host.Get<IPriceHistoryRepository>();
        await prices.UpsertAsync([.. new[] { 14, 10, 8 }.Select(d => new PricePoint { InstrumentId = alfa.Id, Date = new DateOnly(2025, 10, d), Close = 10m })]);
        const string Dated = "https://kursy.example/akcje.json?date={data}";
        string DayUrl(int day) => CustomQuoteSchedule.HistoryUrlFor(Dated, new DateOnly(2025, 10, day));
        DateTime At(int day) => new(2025, 10, day, 15, 5, 0, DateTimeKind.Utc);
        host.CustomQuotes.Responses[Url] = FakeCustomQuoteFeed.Ok(FakeCustomQuoteFeed.Row("ALF", null, 10.5m), FakeCustomQuoteFeed.Row("GAM", null, 5.1m));
        // 13.10: plik z innego dnia za każdym razem - po drugiej próbie dzień odłożony, kolejna próba to 9.10.
        host.CustomQuotes.Responses[DayUrl(13)] = FakeCustomQuoteFeed.Day(FakeCustomQuoteFeed.Row("ALF", null, 10.5m, timeUtc: At(15)));
        host.CustomQuotes.Responses[DayUrl(9)] = FakeCustomQuoteFeed.Day(FakeCustomQuoteFeed.Row("ALF", null, 10.1m, timeUtc: At(9)),
            FakeCustomQuoteFeed.Row("GAM", null, 4.9m, timeUtc: At(9)));
        await service.SaveAsync(admin.Id, Source() with { HistoryUrl = Dated, HistoryDays = 7 });
        int DayRequests(int day) => host.CustomQuotes.Requests.Count(r => r.Url == DayUrl(day));

        await service.RunDueAsync();
        host.Time.Advance(TimeSpan.FromMinutes(4));
        await service.RunDueAsync();
        host.Time.Advance(TimeSpan.FromMinutes(18));
        await service.RunDueAsync();
        Assert.Equal(2, DayRequests(13));
        Assert.Contains(new DateOnly(2025, 10, 13), Assert.Single(await service.GetViewsAsync(admin.Id)).State.HistoryDone);
        for (var i = 0; i < 9; i++)
        {
            host.Time.Advance(TimeSpan.FromMinutes(4)); // po dwóch błędach przerwa 30 minut (z losowym opóźnieniem)
            await service.RunDueAsync();
        }

        Assert.Equal((1, 2), (DayRequests(9), DayRequests(13)));
        Assert.Contains((await prices.GetAsync(alfa.Id)), p => p.Date == new DateOnly(2025, 10, 9) && p.Close == 10.1m);

        // Nowy obserwowany walor bez historii: dni pobierane bez niego przegląda się od nowa - 9.10 drugi raz, już z jego kursem.
        await watchlist.SetAsync(admin.Id, gamma.Id, true);
        foreach (var day in new[] { 14, 10, 8 })
        {
            host.CustomQuotes.Responses[DayUrl(day)] = FakeCustomQuoteFeed.Day(FakeCustomQuoteFeed.Row("GAM", null, 5m, timeUtc: At(day)));
        }

        // Co 4 minuty do końca sesji (termin spóźniony o więcej niż odstęp przesuwa się od nowa - krok musi być krótki).
        for (var i = 0; i < 60; i++)
        {
            host.Time.Advance(TimeSpan.FromMinutes(4));
            await service.RunDueAsync();
        }

        Assert.Equal(2, DayRequests(9));
        Assert.Contains((await prices.GetAsync(gamma.Id)), p => p.Date == new DateOnly(2025, 10, 9) && p.Close == 4.9m);
        Assert.Contains((await prices.GetAsync(gamma.Id)), p => p.Date == new DateOnly(2025, 10, 14));
    }

    [Fact]
    public async Task Intraday_chart_comes_from_the_source_address_before_yahoo_is_kept_for_minutes_and_a_backup_source_only_fills_what_yahoo_lacks()
    {
        using var host = new TestHost(); // środa 15.10.2025, 12:00 (10:00 UTC)
        var admin = await host.RegisterAsync("admin");
        var service = host.Get<CustomQuoteSourceService>();
        var source = await service.SaveAsync(admin.Id, Source() with
        {
            IntradayUrl = "https://kursy.example/wykres?symbol={symbol}&resolution={interwal}&from={od}&to={do}",
        });
        var alfa = await host.AddInstrumentAsync("ALF.WA", 10.2m, "PLN", exchange: "WSE");
        host.Quotes.Intraday[("ALF.WA", IntradayRange.Day)] = new IntradaySeries([new IntradayPoint(new DateTime(2025, 10, 15, 9, 0, 0, DateTimeKind.Utc), 9m)], 8m, "PLN");
        static CustomCandle Candle(int day, int hour, int minute, decimal close) =>
            new(new DateTime(2025, 10, day, hour, minute, 0, DateTimeKind.Utc), close - 0.1m, close + 0.2m, close - 0.2m, close, 100);
        // Ostatnie świece wtorku (zamknięcie 10,1) i środowa sesja - na „1D” tylko środa.
        host.CustomQuotes.Intraday[("ALF", IntradaySpan.Day)] = new CustomIntradayResponse(
            [Candle(14, 14, 55, 10.0m), Candle(14, 15, 0, 10.1m), Candle(15, 7, 0, 10.3m), Candle(15, 7, 5, 10.4m)], null);
        var local = host.Get<LocalMarketDataSource>();

        var sourced = (await local.GetIntradayAsync(alfa, IntradaySpan.Day))!;
        Assert.Equal(("Dom maklerski - akcje", 5), (sourced.Origin, sourced.RefreshMinutes));
        var day = sourced.Response;

        Assert.Equal([10.3m, 10.4m], day.Points.Select(p => p.Price));
        Assert.Equal((10.1m, new DateOnly(2025, 10, 15), "PLN"), (day.PreviousClose, day.FirstSessionDate, day.Currency));
        Assert.Equal((10.2m, 10.5m), (day.Points[0].Open, day.Points[0].High));
        Assert.Empty(host.Quotes.IntradayRequests); // „przed Yahoo” - Yahoo nie pytane
        await local.GetIntradayAsync(alfa, IntradaySpan.Day);
        Assert.Single(host.CustomQuotes.IntradayRequests); // pamiętany 5 minut w trakcie sesji
        host.Time.Advance(TimeSpan.FromMinutes(5));
        await local.GetIntradayAsync(alfa, IntradaySpan.Day);
        Assert.Equal(2, host.CustomQuotes.IntradayRequests.Count);

        // „1T”: 5 ostatnich sesji, poprzednie zamknięcie - świeca sprzed pierwszej z nich.
        host.CustomQuotes.Intraday[("ALF", IntradaySpan.Week)] = new CustomIntradayResponse(
            [.. new[] { 8, 9, 10, 13, 14, 15 }.Select((d, i) => Candle(d, 14, 30, 10m + i))], null);
        var week = (await local.GetIntradayAsync(alfa, IntradaySpan.Week))!.Response;
        Assert.Equal((5, 10m, new DateOnly(2025, 10, 9)), (week.Points.Count, week.PreviousClose!.Value, week.FirstSessionDate!.Value));

        // Źródło jako zapas: Yahoo ma wykres ALF.WA - z Yahoo; BET.WA bez wykresu w Yahoo - ze źródła.
        await service.SaveAsync(admin.Id, source with { Placement = CustomQuotePlacement.Backup });
        var beta = await host.AddInstrumentAsync("BET.WA", 20m, "PLN", exchange: "WSE");
        host.CustomQuotes.Intraday[("BET", IntradaySpan.Day)] = new CustomIntradayResponse([Candle(15, 7, 0, 20.5m)], null);
        var fromYahoo = (await local.GetIntradayAsync(alfa, IntradaySpan.Day))!;
        Assert.Equal((9m, (string?)null), (fromYahoo.Response.Points.Single().Price, fromYahoo.Origin));
        Assert.Equal(20.5m, (await local.GetIntradayAsync(beta, IntradaySpan.Day))!.Response.Points.Single().Price);
        // Walor w innej walucie niż źródło (bez pliku w pamięci) - źródło go nie zna.
        var foreign = await host.AddInstrumentAsync("FOR.WA", 5m, "EUR", exchange: "WSE");
        Assert.Null(await local.GetIntradayAsync(foreign, IntradaySpan.Day));
        Assert.DoesNotContain(host.CustomQuotes.IntradayRequests, r => r.Symbol == "FOR");
    }

    [Fact]
    public async Task Check_shows_matching_instruments_and_is_limited_to_once_a_minute_per_address()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var service = host.Get<CustomQuoteSourceService>();
        await host.AddInstrumentAsync("ALF.WA", 10.2m, "PLN", exchange: "WSE");
        host.CustomQuotes.Responses[Url] = FakeCustomQuoteFeed.Ok(FakeCustomQuoteFeed.Row("ALF", null, 10.5m), FakeCustomQuoteFeed.Row("XYZ", null, 1m));

        var check = await service.CheckAsync(admin.Id, Source() with { Name = "" });

        Assert.Equal((CustomFeedStatus.Ok, 1), (check.Response.Status, check.Matched));
        Assert.Equal(("ALF.WA", 10.5m), (Assert.Single(check.Samples).Symbol, check.Samples[0].Price));
        var again = await Assert.ThrowsAsync<DomainException>(() => service.CheckAsync(admin.Id, Source()));
        Assert.Contains("przed chwilą", again.Message, StringComparison.Ordinal);
        host.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(CustomFeedStatus.Ok, (await service.CheckAsync(admin.Id, Source())).Response.Status);
        Assert.Equal(2, host.CustomQuotes.Requests.Count);

        // Adres z datą sprawdzany na ostatni dzień sesji przed dziś (wtorek 14.10).
        const string Dated = "https://kursy.example/akcje.json?date={data}";
        host.CustomQuotes.Responses["https://kursy.example/akcje.json?date=2025-10-14"] =
            FakeCustomQuoteFeed.Day(FakeCustomQuoteFeed.Row("ALF", null, 10.1m, timeUtc: new DateTime(2025, 10, 14, 15, 5, 0, DateTimeKind.Utc)));
        host.Time.Advance(TimeSpan.FromMinutes(1));
        var history = (await service.CheckAsync(admin.Id, Source() with { HistoryUrl = Dated })).History!;
        Assert.Equal((new DateOnly(2025, 10, 14), 1, 1), (history.Day, history.DayRows, history.Matched));

        // Adres wykresu z dnia sprawdzany na walorze programu z pliku (ALF).
        host.CustomQuotes.Intraday[("ALF", IntradaySpan.Day)] = new CustomIntradayResponse(
            [new CustomCandle(new DateTime(2025, 10, 15, 7, 0, 0, DateTimeKind.Utc), null, null, null, 10.3m, null)], null);
        host.Time.Advance(TimeSpan.FromMinutes(1));
        var chart = (await service.CheckAsync(admin.Id, Source() with { IntradayUrl = "https://kursy.example/wykres/{symbol}" })).Intraday!;
        Assert.Equal(("ALF", 1, (DateOnly?)new DateOnly(2025, 10, 15), (string?)null), (chart.Symbol, chart.Candles, chart.Session, chart.Error));
        await Assert.ThrowsAsync<DomainException>(() => service.SaveAsync(admin.Id, Source() with { IntradayUrl = "https://kursy.example/wykres/CDR" }));
    }
}
