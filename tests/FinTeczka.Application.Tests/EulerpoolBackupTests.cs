using System.Net;
using System.Text;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;
using FinTeczka.Infrastructure.MarketData.Eulerpool;
using FinTeczka.Infrastructure.MarketData.Funds;

namespace FinTeczka.Application.Tests;

/// <summary>
/// Eulerpool jako zapasowe źródło zaraz po Yahoo: notowania walorów, których Yahoo nie zwróciło (akcje po ISIN, ETF-y z głównego notowania),
/// sektor, wydarzenia spółki i podziały; licznik i zapas limitu darmowego klucza; awarie w dzienniku źródeł danych.
/// </summary>
public class EulerpoolBackupTests
{
    private const string Key = "eulerpool-test-key-1234";

    /// <summary>Zmyślony serwer Eulerpool: odpowiedź po ścieżce (bez zapytania), lista ścieżek żądań.</summary>
    private sealed class Site(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        /// <summary>Zapytania z parametrami (np. symbole paczki).</summary>
        public List<string> Queries { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.AbsolutePath.Replace("/api/1/", string.Empty, StringComparison.Ordinal));
            Queries.Add(Uri.UnescapeDataString(request.RequestUri.Query));
            return Task.FromResult(respond(request.RequestUri.AbsolutePath.Replace("/api/1/", string.Empty, StringComparison.Ordinal)));
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Server(string path) => path switch
    {
        "market/quotes/exchanges/PLALFA000001" => Json("""
            {"primary": "Warsaw", "exchanges": [{"exchange": "Frankfurt", "currency": "EUR", "bid": 20.1, "ask": 20.1, "timestamp": 1760518000},
              {"exchange": "Warsaw", "currency": "PLN", "bid": 86.4, "ask": 86.4, "timestamp": 1760518800}]}
            """),
        "market/quotes/latest" => Json("""{"ALF.WA": {"price": 86.5, "timestamp": 1760519000000, "source": "warsaw"}}"""),
        "etf/profile/IE00MAIN0001" => Json("""{"isin": "IE00MAIN0001", "symbol": "MAIN.DE", "name": "Główny UCITS ETF"}"""),
        "etf/quotes/IE00MAIN0001" => Json("[[1760342400000, 44.5], [1760428800000, 44.8]]"),
        "etf/profile/IE00OTHR0002" => Json("""{"isin": "IE00OTHR0002", "symbol": "OTHR.L", "name": "Inny UCITS ETF"}"""),
        _ => Json("""{"error": "Security not found"}""", HttpStatusCode.NotFound),
    };

    private static Instrument Stock(string symbol, string isin, string currency, decimal? last = null) =>
        new() { Id = Guid.NewGuid(), Symbol = symbol, QuoteSymbol = symbol, Name = symbol, Isin = isin, Currency = currency, Type = InstrumentType.Stock, LastPrice = last };

    private static async Task<TestHost> HostWithKeyAsync()
    {
        var host = new TestHost();
        var admin = await host.RegisterAsync("jan");
        await host.Settings.SetEulerpoolKeyAsync(admin.Id, Key);
        return host;
    }

    private static EulerpoolMarketData Source(TestHost host, Site site) =>
        new(EulerpoolFundSourceTests.Client(host, site), new FundSourceCache(host.Time), host.Get<IAppClock>());

    [Fact]
    public async Task Stock_comes_from_its_exchange_in_its_currency_and_an_etf_only_from_its_main_listing_with_each_request_counted()
    {
        using var host = await HostWithKeyAsync();
        var site = new Site(Server);
        var source = Source(host, site);
        var alfa = Stock("ALF.WA", "PLALFA000001", "PLN");
        var main = Stock("MAIN.DE", "IE00MAIN0001", "EUR");
        main.Type = InstrumentType.Etf;
        var other = Stock("OTHR.DE", "IE00OTHR0002", "EUR");
        other.Type = InstrumentType.Etf;
        var index = new Instrument { Id = Guid.NewGuid(), Symbol = "WIG20", QuoteSymbol = "WIG20.WA", Name = "WIG20", Currency = "PLN", Type = InstrumentType.Index };

        var quotes = await source.GetQuotesAsync([alfa, main, other, index]);

        Assert.Equal((86.5m, "PLN", "Warsaw"), (quotes[alfa.Id].Price, quotes[alfa.Id].Currency, quotes[alfa.Id].Exchange)); // z paczki
        Assert.Equal((44.8m, 44.5m), (quotes[main.Id].Price, quotes[main.Id].PreviousClose));
        // ETF, którego główne notowanie u Eulerpool to inna giełda (inna waluta), i indeks bez ISIN - bez kursu.
        Assert.Equal(2, quotes.Count);
        Assert.Equal(["market/quotes/latest", "etf/profile/IE00MAIN0001", "etf/quotes/IE00MAIN0001", "etf/profile/IE00OTHR0002"], site.Requests);
        Assert.Equal(4, await host.Settings.GetEulerpoolUsageAsync(TestHost.Today));

        // Walor pytany niedawno nie jest pytany ponownie (darmowy klucz ma limit miesięczny).
        Assert.Empty(await source.GetQuotesAsync([alfa, main, other]));
        Assert.Equal(4, site.Requests.Count);
    }

    private static Instrument Option(string underlying, OptionRight right, decimal strike, DateOnly expiry, string currency = "USD") => new()
    {
        Id = Guid.NewGuid(), Type = InstrumentType.Option, Currency = currency, Symbol = $"{underlying} opcja", Name = "opcja",
        QuoteSymbol = new OptionContract(underlying, right, strike, expiry).OccSymbol, UnderlyingSymbol = underlying, OptionRight = right, StrikePrice = strike,
        ExpiryDate = expiry,
    };

    /// <summary>Łańcuch opcji na jeden termin w układzie Eulerpool (market/options/{ticker}?expiration=…) - kwoty zmyślone.</summary>
    private const string Chain = """
        {"ticker": "XYZ", "asOf": "2025-10-14", "totalExpirations": 12, "returnedExpirations": 1, "expirations": [{"expiration_date": "2025-11-21",
          "calls": [
            {"option_symbol": "XYZ251121C00040000", "type": "call", "strike": 40, "bid": 2.10, "ask": 2.30, "last_price": 2.05, "volume": 12, "prev_close": 1.95,
             "high": 2.4, "low": 2.0, "last_trade_time": "2025-10-14T19:55:00.000Z"},
            {"option_symbol": "XYZ251121C00045000", "type": "call", "strike": 45, "bid": 0, "ask": 0, "last_price": 0.4, "volume": 0, "prev_close": 0.45}],
          "puts": [
            {"option_symbol": "XYZ251121P00040000", "type": "put", "strike": 40, "bid": 1.00, "ask": 1.10, "last_price": 1.2, "volume": 3, "prev_close": 1.3,
             "last_trade_time": "2025-10-09T15:00:00.000Z"}]}]}
        """;

    [Fact]
    public void Option_chain_gives_the_contract_by_its_terms_at_the_middle_of_bid_and_ask_or_the_last_trade()
    {
        var expiry = new DateOnly(2025, 11, 21);
        var call = Option("XYZ", OptionRight.Call, 40m, expiry);
        var thin = Option("XYZ", OptionRight.Call, 45m, expiry);
        var put = Option("XYZ", OptionRight.Put, 40m, expiry);
        var missing = Option("XYZ", OptionRight.Put, 35m, expiry);

        var quotes = EulerpoolMarketData.ParseOptionChain(Encoding.UTF8.GetBytes(Chain), [call, thin, put, missing]);

        Assert.Equal((2.20m, (decimal?)1.95m, (long?)12L, "USD"), (quotes[call.Id].Price, quotes[call.Id].PreviousClose, quotes[call.Id].Volume, quotes[call.Id].Currency));
        Assert.Equal(new DateTime(2025, 10, 14, 19, 55, 0, DateTimeKind.Utc), quotes[call.Id].MarketTimeUtc);
        Assert.Equal(0.4m, quotes[thin.Id].Price); // bez ofert kupna i sprzedaży - ostatnia transakcja
        Assert.Equal(1.05m, quotes[put.Id].Price);
        // Środek kupna i sprzedaży jest z dnia łańcucha, a nie z dnia ostatniej transakcji sprzed kilku dni (starszy czas przegrałby z zapisanym kursem).
        Assert.Equal(new DateTime(2025, 10, 14, 0, 0, 0, DateTimeKind.Utc), quotes[put.Id].MarketTimeUtc);
        Assert.False(quotes.ContainsKey(missing.Id));
    }

    [Fact]
    public async Task Options_of_one_underlying_and_term_take_one_request_and_expired_or_non_us_options_none()
    {
        using var host = await HostWithKeyAsync();
        var site = new Site(path => path == "market/options/XYZ" ? Json(Chain) : Server(path));
        var source = Source(host, site);
        var expiry = new DateOnly(2025, 11, 21);
        var call = Option("XYZ", OptionRight.Call, 40m, expiry);
        var put = Option("XYZ", OptionRight.Put, 40m, expiry);
        var expired = Option("XYZ", OptionRight.Put, 40m, new DateOnly(2025, 9, 19));
        var euro = Option("ABC", OptionRight.Call, 10m, expiry, "EUR");

        var quotes = await source.GetQuotesAsync([call, put, expired, euro]);

        Assert.Equal(new[] { call.Id, put.Id }.Order(), quotes.Keys.Order());
        Assert.Equal(["market/options/XYZ"], site.Requests);
        Assert.Equal(["?expiration=2025-11-21"], site.Queries);
    }

    [Fact]
    public async Task Stocks_outside_the_us_come_in_batches_of_ten_and_the_rest_one_by_one_by_isin()
    {
        using var host = await HostWithKeyAsync();
        var batched = Enumerable.Range(1, 12).Select(n => Stock($"S{n:00}.WA", $"PLS{n:000000000}", "PLN")).ToList();
        var us = Stock("AAPL", "US0378331005", "USD");             // USA - paczka daje tam nieprawdziwe ceny
        var london = Stock("VOD.L", "GB00BH4HKS39", "GBP");        // pensy albo funty - tylko po ISIN, z rozstrzyganiem jednostki
        var rows = string.Join(", ", batched.Take(11).Select((i, n) => $"\"{i.QuoteSymbol}\": {{\"price\": {10 + n}, \"timestamp\": 1760519000000}}"));
        var site = new Site(path => path == "market/quotes/latest" ? Json("{" + rows + "}") : Server(path));

        var quotes = await Source(host, site).GetQuotesAsync([.. batched, us, london]);

        Assert.Equal(11, quotes.Count); // S12.WA nie ma w paczce, AAPL i VOD.L nie zna zmyślony serwer
        Assert.Equal((10m, "Warsaw"), (quotes[batched[0].Id].Price, quotes[batched[0].Id].Exchange));
        Assert.Equal(["market/quotes/latest", "market/quotes/latest", "market/quotes/exchanges/PLS000000012", "market/quotes/exchanges/US0378331005",
            "market/quotes/exchanges/GB00BH4HKS39"], site.Requests);
        Assert.Equal("?stocks=" + string.Join(',', batched.Take(10).Select(i => i.QuoteSymbol)), site.Queries[0]);
        Assert.Equal("?stocks=S11.WA,S12.WA", site.Queries[1]);
        Assert.Equal(2, await host.Settings.GetEulerpoolUsageAsync(TestHost.Today)); // 2 paczki 200 OK (3 odpowiedzi 404 nie obciążają licznika)
    }

    [Fact]
    public async Task Exhausted_monthly_reserve_and_a_rejected_key_stop_the_requests_with_a_hint_for_the_admin()
    {
        using var host = await HostWithKeyAsync();
        var alfa = Stock("ALF.WA", "PLALFA000001", "PLN");

        await host.Settings.AddEulerpoolUsageAsync(TestHost.Today, EulerpoolClient.MonthlyBudget);
        var site = new Site(Server);
        var exhausted = await Assert.ThrowsAsync<ApiQuotaExhaustedException>(() => Source(host, site).GetQuotesAsync([alfa]));
        Assert.Empty(site.Requests); // zapas wyczerpany - bez zapytania
        Assert.Equal(HttpStatusCode.TooManyRequests, exhausted.StatusCode);
        Assert.Contains("wyczerpany zapas zapytań w tym miesiącu (950 z 1\u00A0000", DataSourceMonitor.Describe(exhausted), StringComparison.Ordinal);

        // Podniesienie limitu w Ustawieniach (np. wyższy plan) odblokowuje zapytania do nowego progu.
        var admin = (await host.Get<IUserRepository>().GetAllAsync()).Single();
        await host.Settings.SetEulerpoolMonthlyLimitAsync(admin.Id, 2_000);
        Assert.Equal(2_000, await host.Settings.GetEulerpoolMonthlyLimitAsync());
        Assert.Equal(1_900, EulerpoolClient.BudgetFor(2_000));

        // Odpowiedź serwera monthly_quota_exceeded natychmiast blokuje dalsze zapytania i synchronizuje licznik z liczbą z serwera.
        var quotaSite = new Site(_ => Json("""{"error": "Monthly request limit exceeded", "code": "monthly_quota_exceeded", "message": "You used 2,150 of 2,000 requests on the plan this month."}""", HttpStatusCode.TooManyRequests));
        await Assert.ThrowsAsync<ApiQuotaExhaustedException>(() => Source(host, quotaSite).GetQuotesAsync([alfa]));
        Assert.Single(quotaSite.Requests);
        Assert.Equal(2_150, await host.Settings.GetEulerpoolUsageAsync(TestHost.Today));
        await Assert.ThrowsAsync<ApiQuotaExhaustedException>(() => Source(host, quotaSite).GetQuotesAsync([alfa]));
        Assert.Single(quotaSite.Requests); // drugie wywołanie nie wysyła już żądania HTTP

        // Nowy miesiąc - licznik od zera; odpowiedzi 404 i 429 (chwilowy limit) nie obciążają licznika; odrzucony klucz 401 to osobna podpowiedź.
        host.Time.Advance(TimeSpan.FromDays(20));
        var nextDay = TestHost.Today.AddDays(20);
        var notFoundSite = new Site(_ => Json("""{"error": "No price target consensus found"}""", HttpStatusCode.NotFound));
        Assert.Null(await EulerpoolFundSourceTests.Client(host, notFoundSite).GetAsync("equity/price-target-consensus/PLNONE000016"));
        Assert.Equal(0, await host.Settings.GetEulerpoolUsageAsync(nextDay));

        var rateLimitedSite = new Site(_ => Json("""{"error": "Too many requests, slow down"}""", HttpStatusCode.TooManyRequests));
        await Assert.ThrowsAsync<HttpRequestException>(() => EulerpoolFundSourceTests.Client(host, rateLimitedSite).GetAsync("market/market-status"));
        Assert.Equal(0, await host.Settings.GetEulerpoolUsageAsync(nextDay));

        var serverErrorSite = new Site(_ => Json("""{"error": "Service unavailable"}""", HttpStatusCode.ServiceUnavailable));
        await Assert.ThrowsAsync<HttpRequestException>(() => EulerpoolFundSourceTests.Client(host, serverErrorSite).GetAsync("market/market-status"));
        Assert.Equal(0, await host.Settings.GetEulerpoolUsageAsync(nextDay));

        var refusing = new Site(_ => Json("""{"error": "Token not valid"}""", HttpStatusCode.Unauthorized));
        var source = Source(host, refusing);
        var rejected = await Assert.ThrowsAsync<ApiKeyRejectedException>(() => source.GetQuotesAsync([alfa]));
        Assert.Equal("klucz odrzucony (odpowiedź 401) - sprawdź klucz Eulerpool w Ustawieniach", DataSourceMonitor.Describe(rejected));
        await Assert.ThrowsAsync<ApiKeyRejectedException>(() => source.GetQuotesAsync([alfa]));
        Assert.Equal(2, refusing.Requests.Count);
        Assert.Equal(2, await host.Settings.GetEulerpoolUsageAsync(nextDay));
    }

    [Fact]
    public async Task Company_logo_is_fetched_by_isin_only_for_stocks()
    {
        using var host = await HostWithKeyAsync();
        var image = new byte[300];
        var site = new Site(path => path == "logo/isin/PLALFA000001"
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(image) { Headers = { ContentType = new("image/webp") } } }
            : Json("""{"error": "Not found"}""", HttpStatusCode.NotFound));
        var source = new EulerpoolLogoSource(EulerpoolFundSourceTests.Client(host, site));
        var etf = Stock("MAIN.DE", "IE00MAIN0001", "EUR");
        etf.Type = InstrumentType.Etf;

        var logo = await source.TryFetchAsync(Stock("ALF.WA", "PLALFA000001", "PLN"));

        Assert.Equal(("image/webp", "eulerpool", 300), (logo!.ContentType, logo.Source, logo.Data.Length));
        Assert.Null(await source.TryFetchAsync(etf));
        Assert.Null(await source.TryFetchAsync(Stock("BET.WA", "PLBETA000002", "PLN")));
        Assert.Equal(["logo/isin/PLALFA000001", "logo/isin/PLBETA000002"], site.Requests);
    }

    [Fact]
    public async Task Crypto_price_comes_from_intraday_ticks_in_usd_converted_with_btc_rates_and_history_only_for_usd_pairs()
    {
        using var host = await HostWithKeyAsync();
        var site = new Site(path => path switch
        {
            "crypto-extended/intraday/BTC" => Json("""[{"timestamp": 1760518000000, "price": 69000}, {"timestamp": 1760518800000, "price": 70000}]"""),
            "crypto-extended/intraday/ETH" => Json("""[{"timestamp": 1760518800000, "price": 2000.5}]"""),
            "crypto-extended/btc-exchange-rates" => Json("""[{"currency": "usd", "rate": 66000}, {"currency": "eur", "rate": 59400}]"""),
            "crypto/quotes/ETH" => Json("""[{"timestamp": 1760299740000, "price": 1950}, {"timestamp": 1760386140000, "price": 1980}]"""),
            "logo/crypto/BTC" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[400]) { Headers = { ContentType = new("image/webp") } } },
            _ => Json("""{"error": "Not found"}""", HttpStatusCode.NotFound),
        });
        var source = Source(host, site);
        Instrument Coin(string symbol, string currency) =>
            new() { Id = Guid.NewGuid(), Symbol = symbol, QuoteSymbol = symbol, Name = symbol, Currency = currency, Type = InstrumentType.Crypto };
        var btcEur = Coin("BTC-EUR", "EUR");
        var ethUsd = Coin("ETH-USD", "USD");

        var quotes = await source.GetQuotesAsync([btcEur, ethUsd]);

        Assert.Equal((63000m, "EUR"), (quotes[btcEur.Id].Price, quotes[btcEur.Id].Currency)); // 70 000 USD × 59 400 / 66 000
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1760518800000).UtcDateTime, quotes[btcEur.Id].MarketTimeUtc);
        Assert.Equal(2000.5m, quotes[ethUsd.Id].Price);
        Assert.Equal(["crypto-extended/intraday/BTC", "crypto-extended/btc-exchange-rates", "crypto-extended/intraday/ETH"], site.Requests);

        Assert.Equal([1950m, 1980m], (await source.GetHistoryAsync(ethUsd, TestHost.Today.AddDays(-5), TestHost.Today)).Select(b => b.Close));
        Assert.Empty(await source.GetHistoryAsync(btcEur, TestHost.Today.AddDays(-5), TestHost.Today)); // bez historycznych kursów walut
        Assert.Equal(4, site.Requests.Count);

        var logo = await new EulerpoolLogoSource(EulerpoolFundSourceTests.Client(host, site)).TryFetchAsync(btcEur);
        Assert.Equal(("image/webp", 400), (logo!.ContentType, logo.Data.Length));
    }

    [Fact]
    public async Task Company_fundamentals_come_from_quarterly_figures_the_consensus_and_the_profile_currency()
    {
        using var host = await HostWithKeyAsync();
        var site = new Site(path => path switch
        {
            "equity/fundamentals-quarterly/PLALFA000001" => Json("""[{"period": "2026-06-30", "revenue": 240.5, "earnings_ps": 1.41, "shares": 99.8}]"""),
            "equity/estimates/PLALFA000001" => Json("""[{"period": "2026-12-31", "revenueEstimate": 895395600, "epsEstimate": 4.53, "epsAnalysts": 8, "quarter": null}]"""),
            "equity/profile/PLALFA000001" => Json("""{"isin": "PLALFA000001", "currency": "PLN", "sector": "Communication Services"}"""),
            _ => Json("""{"error": "Not found"}""", HttpStatusCode.NotFound),
        });
        var source = Source(host, site);

        var data = await source.GetFundamentalsAsync(Stock("ALF.WA", "PLALFA000001", "PLN"));

        Assert.NotNull(data);
        Assert.Equal(("PLN", 1, 1, 240_500_000m), (data.Currency, data.Quarters.Count, data.Estimates.Count, data.Quarters[0].Revenue!.Value));
        Assert.Equal(["equity/fundamentals-quarterly/PLALFA000001", "equity/estimates/PLALFA000001", "equity/profile/PLALFA000001"], site.Requests);
        // Spółka nieznana Eulerpool i ETF - bez danych (ETF bez zapytania).
        Assert.Null(await source.GetFundamentalsAsync(Stock("BET.WA", "PLBETA000002", "PLN")));
        var etf = Stock("ETF.WA", "PLETF0000003", "PLN");
        etf.Type = InstrumentType.Etf;
        Assert.Null(await source.GetFundamentalsAsync(etf));
        Assert.Equal(4, site.Requests.Count);
    }

    // --- Serwisy z atrapą źródła zapasowego ---

    private static QuoteResult Quote(string symbol, decimal price, string currency) =>
        new(symbol, price, null, null, null, null, currency, new DateTime(2025, 10, 15, 9, 30, 0, DateTimeKind.Utc), null, "Warsaw", null);

    [Fact]
    public async Task A_price_in_the_wrong_unit_accepted_once_does_not_block_correct_backup_prices()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        // Kurs w pensach przyjęty kiedyś jako funty (Opis.txt pkt 84), a historia z ostatnich tygodni w funtach.
        var gamma = await host.AddInstrumentAsync("GAM.L", 2865m, "GBP", exchange: "LSE");
        await host.Get<WatchlistService>().SetAsync(user.Id, gamma.Id, true);
        var market = host.Get<MarketDataService>();
        await market.RefreshQuotesAsync();
        host.Quotes.Remove("GAM.L");
        var today = DateOnly.FromDateTime(host.Time.GetUtcNow().UtcDateTime);
        await host.Get<IPriceHistoryRepository>().UpsertAsync(Enumerable.Range(1, 10)
            .Select(d => new PricePoint { InstrumentId = gamma.Id, Date = today.AddDays(-d), Close = 28.5m + d * 0.02m }).ToList());
        host.BackupData.Quotes["GAM.L"] = Quote("GAM.L", 28.70m, "GBP");
        host.BackupData.Enabled = true;
        host.Time.Advance(TimeSpan.FromMinutes(15));

        await market.RefreshQuotesAsync();

        // Odniesieniem jest mediana zamknięć (także dzisiejszego, zapisanego ze złego kursu: 2865), nie zły ostatni kurs - poprawny kurs
        // z zapasu przechodzi.
        Assert.Equal(28.62m, host.BackupData.References![gamma.Id]);
        Assert.Equal(28.70m, (await host.Get<IInstrumentRepository>().GetByIdAsync(gamma.Id))!.LastPrice);
        // Zwykły ruch ceny (nawet o kilkadziesiąt procent) nie zmienia odniesienia - zostaje ostatni kurs.
        Assert.Equal(60m, Application.DataService.LocalMarketDataSource.ReferencePrice(60m, [100m, 98m, 95m], "GBP"));
        Assert.Equal(28.6m, Application.DataService.LocalMarketDataSource.ReferencePrice(2865m, [28.6m, 28.5m, 28.7m], "GBP"));
        Assert.Equal(28.6m, Application.DataService.LocalMarketDataSource.ReferencePrice(null, [28.6m, 28.5m, 28.7m], "GBP"));
        Assert.Null(Application.DataService.LocalMarketDataSource.ReferencePrice(null, [], "GBP"));
        // Podział akcji 10:1 albo krach w walucie bez jednostki podrzędnej to ruch ceny - odniesieniem zostaje nowy kurs.
        Assert.Equal(13m, Application.DataService.LocalMarketDataSource.ReferencePrice(13m, [130m, 131m, 129m], "PLN"));
        Assert.Equal(1.5m, Application.DataService.LocalMarketDataSource.ReferencePrice(1.5m, [10m, 10.2m, 9.8m], "USD"));
        // Funt: różnica bliska stu (pensy) to błąd jednostek, ale spadek o 80% (pięciokrotny) - ruch ceny.
        Assert.Equal(2m, Application.DataService.LocalMarketDataSource.ReferencePrice(2m, [10m, 10.1m, 9.9m], "GBP"));
    }

    [Fact]
    public async Task Instruments_missing_from_the_primary_source_get_backup_prices_unless_implausible_and_failures_reach_the_source_log()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var alfa = await host.AddInstrumentAsync("ALF.WA", 86m, "PLN", exchange: "WSE");
        var beta = await host.AddInstrumentAsync("BET.WA", 50m, "PLN", exchange: "WSE");
        foreach (var instrument in new[] { alfa, beta })
        {
            await host.Get<WatchlistService>().SetAsync(user.Id, instrument.Id, true);
        }

        var market = host.Get<MarketDataService>();
        var monitor = host.Get<DataSourceMonitor>();
        await market.RefreshQuotesAsync();
        host.Quotes.Remove("ALF.WA"); // Yahoo przestało zwracać oba walory
        host.Quotes.Remove("BET.WA");
        host.BackupData.Quotes["ALF.WA"] = Quote("ALF.WA", 88m, "PLN");
        host.BackupData.Quotes["BET.WA"] = Quote("BET.WA", 5000m, "PLN"); // np. pensy zamiast funtów - sto razy za dużo

        await market.RefreshQuotesAsync();
        Assert.Empty(host.BackupData.Asked); // bez klucza źródło zapasowe jest wyłączone

        host.BackupData.Enabled = true;
        host.Time.Advance(TimeSpan.FromMinutes(15));
        await market.RefreshQuotesAsync();

        var refreshed = await host.Get<IInstrumentRepository>().GetByIdAsync(alfa.Id);
        Assert.Equal((88m, "Eulerpool"), (refreshed!.LastPrice, refreshed.QuoteSource));
        var kept = await host.Get<IInstrumentRepository>().GetByIdAsync(beta.Id);
        Assert.Equal(50m, kept!.LastPrice); // kurs niewiarygodny - zostaje ostatni
        Assert.False(Application.DataService.LocalMarketDataSource.IsPlausibleBackupPrice(kept.LastPrice, 5000m));
        Assert.True(Application.DataService.LocalMarketDataSource.IsPlausibleBackupPrice(kept.LastPrice, 60m));
        var state = (await monitor.GetAsync()).Sources.Single(s => s.Source == DataSource.BackupQuotes).State;
        Assert.Equal(("Eulerpool", false), (state.Provider, state.IsFailing));

        // Kolejna sesja z zapasu (bez poprzedniego zamknięcia) - poprzednim zamknięciem jest ostatni kurs, a nie zamknięcie sprzed dni.
        var before = refreshed.PreviousClose;
        host.BackupData.Quotes["ALF.WA"] = Quote("ALF.WA", 90m, "PLN") with { MarketTimeUtc = new DateTime(2025, 10, 16, 9, 30, 0, DateTimeKind.Utc) };
        host.Time.Advance(TimeSpan.FromDays(1));
        await market.RefreshQuotesAsync();
        var nextDay = await host.Get<IInstrumentRepository>().GetByIdAsync(alfa.Id);
        Assert.Equal((90m, 88m), (nextDay!.LastPrice, nextDay.PreviousClose));
        host.BackupData.Quotes["ALF.WA"] = Quote("ALF.WA", 91m, "PLN") with { MarketTimeUtc = new DateTime(2025, 10, 16, 11, 0, 0, DateTimeKind.Utc) };
        host.Time.Advance(TimeSpan.FromHours(2));
        await market.RefreshQuotesAsync();
        nextDay = await host.Get<IInstrumentRepository>().GetByIdAsync(alfa.Id);
        Assert.Equal((91m, 88m), (nextDay!.LastPrice, nextDay.PreviousClose)); // ta sama sesja - poprzednie zamknięcie bez zmian
        Assert.NotEqual(before, nextDay.PreviousClose);

        // Źródło zapasowe odrzuca klucz - awaria w dzienniku (administratorzy dostaną powiadomienie po progu), błąd w wyniku odświeżenia.
        host.BackupData.Failure = new ApiKeyRejectedException("Eulerpool", HttpStatusCode.Unauthorized);
        host.Time.Advance(TimeSpan.FromMinutes(15));
        var result = await market.RefreshQuotesAsync();
        Assert.Contains(result.Errors, e => e.StartsWith("Eulerpool:", StringComparison.Ordinal));
        state = (await monitor.GetAsync()).Sources.Single(s => s.Source == DataSource.BackupQuotes).State;
        Assert.True(state.IsFailing);
        Assert.Equal("Eulerpool: klucz odrzucony (odpowiedź 401) - sprawdź klucz Eulerpool w Ustawieniach", state.LastError);
        Assert.Equal("notowania zapasowe", DataSourceMonitor.Name(DataSource.BackupQuotes));
    }

    [Fact]
    public async Task History_failing_at_the_primary_source_gets_daily_closes_from_the_backup_without_marking_it_loaded()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var alfa = await host.AddInstrumentAsync("ALF.WA", 86m, "PLN", exchange: "WSE");
        var beta = await host.AddInstrumentAsync("BET.WA", 50m, "PLN", exchange: "WSE");
        var gamma = await host.AddInstrumentAsync("GAM.WA", 28.6m, "PLN", exchange: "WSE");
        foreach (var instrument in new[] { alfa, beta, gamma })
        {
            await host.Get<WatchlistService>().SetAsync(user.Id, instrument.Id, true);
        }

        var repository = host.Get<IInstrumentRepository>();
        await repository.PatchAsync(new Dictionary<Guid, Action<Instrument>>
        {
            [alfa.Id] = i => i.Isin = "PLALFA000001",
            [beta.Id] = i => i.Isin = "PLBETA000002",
            [gamma.Id] = i => i.Isin = "PLGAMA000003",
        });
        host.BackupData.Enabled = true;
        host.BackupData.History["ALF.WA"] = [new(TestHost.Today.AddDays(-2), 85m), new(TestHost.Today.AddDays(-1), 86m)];
        host.BackupData.History["BET.WA"] = [new(TestHost.Today.AddDays(-1), 50m)];
        host.BackupData.History["GAM.WA"] = [new(TestHost.Today.AddDays(-1), 2862m)]; // inna jednostka (jak pensy jako funty) - odrzucona
        host.Quotes.Failure = new HttpRequestException("Service Unavailable", null, HttpStatusCode.ServiceUnavailable);
        var market = host.Get<MarketDataService>();

        Assert.Equal(3, await market.EnsureHistoryAsync());

        // Yahoo zapytane raz (potem uznane za niedziałające), oba walory z zapasu - same zamknięcia.
        Assert.Single(host.Quotes.HistoryRequests);
        Assert.Equal(["historia: ALF.WA", "historia: BET.WA", "historia: GAM.WA"], host.BackupData.Asked.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(await host.Get<IPriceHistoryRepository>().GetAsync(gamma.Id), p => p.Close > 100m);
        var points = await host.Get<IPriceHistoryRepository>().GetAsync(alfa.Id, TestHost.Today.AddDays(-5), null);
        Assert.Equal([(TestHost.Today.AddDays(-2), 85m, (decimal?)null), (TestHost.Today.AddDays(-1), 86m, null)], points.Select(p => (p.Date, p.Close, p.High)));
        // Historia nie jest oznaczona jako pobrana - Yahoo uzupełni ją później pełnymi świecami.
        Assert.Null((await repository.GetByIdAsync(alfa.Id))!.HistoryLoadedUntil);
        var sources = (await host.Get<DataSourceMonitor>().GetAsync()).Sources.ToDictionary(s => s.Source, s => s.State);
        Assert.Equal((true, false), (sources[DataSource.History].IsFailing, sources[DataSource.BackupHistory].IsFailing));
        Assert.Equal("historia notowań - zapas", DataSourceMonitor.Name(DataSource.BackupHistory));

        // Zapas pytany o walor najwyżej raz na 12 godzin.
        host.Time.Advance(TimeSpan.FromHours(1));
        await market.EnsureHistoryAsync();
        Assert.Equal(3, host.BackupData.Asked.Count);
    }

    [Fact]
    public async Task Sector_unknown_to_the_primary_source_comes_from_the_backup()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var alfa = await host.AddInstrumentAsync("ALF.WA", 86m, "PLN", exchange: "WSE");
        await host.Get<WatchlistService>().SetAsync(user.Id, alfa.Id, true);
        host.BackupData.Enabled = true;
        host.BackupData.Profiles["ALF.WA"] = new InstrumentProfile("Communication Services", "Entertainment");

        Assert.Equal(1, await host.Get<MarketDataService>().FillMissingSectorsAsync());

        Assert.Equal("Komunikacja i media", (await host.Get<IInstrumentRepository>().GetByIdAsync(alfa.Id))!.Sector);
        Assert.Equal(["profil: ALF.WA"], host.BackupData.Asked);
        Assert.False((await host.Get<DataSourceMonitor>().GetAsync()).Sources.Single(s => s.Source == DataSource.BackupCompanyData).State.IsFailing);
    }

    [Fact]
    public async Task Backup_fills_missing_earnings_and_companies_unknown_to_the_primary_source_and_takes_over_when_it_fails()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var alfa = await host.AddInstrumentAsync("ALF.WA", 86m, "PLN", exchange: "WSE");
        var beta = await host.AddInstrumentAsync("BET.WA", 50m, "PLN", exchange: "WSE");
        var etf = await host.AddInstrumentAsync("ETF.WA", 40m, "PLN", type: "ETF", exchange: "WSE");
        foreach (var instrument in new[] { alfa, beta, etf })
        {
            await host.Get<WatchlistService>().SetAsync(user.Id, instrument.Id, true);
        }

        // Yahoo zna dywidendy Alfy, ale nie jej najbliższych wyników; Bety nie zna wcale.
        host.Calendar.Set("ALF.WA", new CorporateEvents { Dividends = [new(new DateOnly(2025, 6, 17), 6m)], ExDividendDate = new DateOnly(2025, 6, 17) });
        host.BackupData.Enabled = true;
        host.BackupData.Events["ALF.WA"] = new CorporateEvents
        {
            EarningsDate = new DateOnly(2025, 11, 24), EpsEstimate = 1m, Dividends = [new(new DateOnly(2025, 6, 17), 5.9m)],
        };
        host.BackupData.Events["BET.WA"] = new CorporateEvents { EarningsDate = new DateOnly(2025, 11, 5), RevenueEstimate = 2_000_000m };
        var service = host.Get<CorporateCalendarService>();

        Assert.Equal(2, await service.RefreshAsync());

        var stored = await service.GetAsync(alfa.Id);
        Assert.Equal((new DateOnly(2025, 11, 24), 1m, 6m), (stored!.EarningsDate, stored.EpsEstimate, stored.Dividends.Single().Amount)); // dywidendy z Yahoo zostają
        Assert.Equal(new DateOnly(2025, 11, 5), (await service.GetAsync(beta.Id))!.EarningsDate);
        // ETF nie idzie do źródła zapasowego; akcje - po brakujące wydarzenia i po ceny docelowe analityków (jak z karty waloru).
        Assert.Equal(["wydarzenia: ALF.WA", "cel analityków: ALF.WA", "wydarzenia: BET.WA", "cel analityków: BET.WA"], host.BackupData.Asked);

        // Następnego dnia Yahoo nie odpowiada - źródło zapasowe przejmuje wszystkie akcje, przebieg się nie przerywa.
        host.Time.Advance(TimeSpan.FromDays(1));
        host.Calendar.Failure = new HttpRequestException("Unauthorized", null, HttpStatusCode.Unauthorized);
        Assert.Equal(2, await service.RefreshAsync());
        Assert.Equal(new DateOnly(2025, 11, 24), (await service.GetAsync(alfa.Id))!.EarningsDate);
        Assert.False((await host.Get<DataSourceMonitor>().GetAsync()).Sources.Single(s => s.Source == DataSource.BackupCompanyData).State.IsFailing);

        // Źródło zapasowe też zawodzi - awaria w dzienniku źródeł.
        host.Time.Advance(TimeSpan.FromDays(1));
        host.BackupData.Failure = new HttpRequestException("Service Unavailable", null, HttpStatusCode.ServiceUnavailable);
        Assert.Equal(0, await service.RefreshAsync());
        var state = (await host.Get<DataSourceMonitor>().GetAsync()).Sources.Single(s => s.Source == DataSource.BackupCompanyData).State;
        Assert.True(state.IsFailing);
        Assert.Contains("błąd serwera źródła (odpowiedź 503)", state.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Analyst_targets_come_from_yahoo_first_and_from_eulerpool_only_when_yahoo_has_none_or_fails()
    {
        using var host = new TestHost();
        var alfa = await host.AddInstrumentAsync("ALF.WA", 86m, "PLN", exchange: "WSE");
        var beta = await host.AddInstrumentAsync("BET.US", 100m, "USD", exchange: "NASDAQ");
        var gamma = await host.AddInstrumentAsync("GAM.US", 50m, "USD", exchange: "NASDAQ");

        host.BackupData.Enabled = true;
        host.BackupData.Targets["ALF.WA"] = new AnalystTargetConsensus(112m, new DateOnly(2025, 10, 14), Low: 95m, High: 130m,
            History: [new(new DateOnly(2025, 9, 1), 105m, 90m, 120m), new(new DateOnly(2025, 10, 1), 110m)]);
        host.BackupData.Targets["BET.US"] = new AnalystTargetConsensus(140m, new DateOnly(2025, 10, 14), Low: 110m, High: 165m);

        // ALF.WA: Yahoo nie podało celów analityków - z Eulerpool (wraz z historią konsensusu).
        host.Calendar.Set("ALF.WA", new CorporateEvents { EarningsDate = new DateOnly(2025, 11, 20) });
        // BET.US: Yahoo podało własne cele - pierwszeństwo Yahoo, Eulerpool nie jest w ogóle pytany.
        host.Calendar.Set("BET.US", new CorporateEvents { EarningsDate = new DateOnly(2025, 11, 20), AnalystTargetMean = 125m, AnalystTargetLow = 105m, AnalystTargetHigh = 150m, AnalystCount = 12 });
        // GAM.US: Yahoo podało cel, Eulerpool nie zna spółki - zostają cele z Yahoo.
        host.Calendar.Set("GAM.US", new CorporateEvents { EarningsDate = new DateOnly(2025, 11, 20), AnalystTargetMean = 60m, AnalystCount = 7 });

        var service = host.Get<CorporateCalendarService>();
        var alfaEvents = await service.EnsureAsync(alfa);
        Assert.Equal((95m, 112m, 130m, "Eulerpool"), (alfaEvents!.AnalystTargetLow, alfaEvents.AnalystTargetMean, alfaEvents.AnalystTargetHigh, alfaEvents.AnalystTargetSource));
        Assert.Equal([(105m, (decimal?)90m, (decimal?)120m), (110m, null, null), (112m, 95m, 130m)], alfaEvents.AnalystTargetHistory.Select(p => (p.Price, p.Low, p.High)));

        var betaEvents = await service.EnsureAsync(beta);
        Assert.Equal((105m, 125m, 150m, (string?)null, (int?)12), (betaEvents!.AnalystTargetLow, betaEvents.AnalystTargetMean, betaEvents.AnalystTargetHigh,
            betaEvents.AnalystTargetSource, betaEvents.AnalystCount));
        Assert.Equal(new DateOnly(2025, 11, 20), betaEvents.EarningsDate);

        var gammaEvents = await service.EnsureAsync(gamma);
        Assert.Equal((60m, (string?)null, (int?)7), (gammaEvents!.AnalystTargetMean, gammaEvents.AnalystTargetSource, gammaEvents.AnalystCount));

        // Awaria Yahoo - Eulerpool dostarcza cele analityków jako zapas.
        host.Time.Advance(TimeSpan.FromDays(2));
        host.Calendar.Failure = new HttpRequestException("Down", null, HttpStatusCode.ServiceUnavailable);
        var betaAfterOutage = await service.EnsureAsync(beta);
        Assert.Equal((110m, 140m, 165m, "Eulerpool"), (betaAfterOutage!.AnalystTargetLow, betaAfterOutage.AnalystTargetMean, betaAfterOutage.AnalystTargetHigh, betaAfterOutage.AnalystTargetSource));
    }

    [Fact]
    public async Task Daily_refresh_keeps_yahoo_analyst_targets_and_uses_eulerpool_only_as_backup()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("anna");
        var alfa = await host.AddInstrumentAsync("ALF.WA", 86m, "PLN", exchange: "WSE");
        var beta = await host.AddInstrumentAsync("BET.US", 100m, "USD", exchange: "NASDAQ");
        var watchlist = host.Get<WatchlistService>();
        await watchlist.SetAsync(user.Id, alfa.Id, true);
        await watchlist.SetAsync(user.Id, beta.Id, true);
        host.BackupData.Enabled = true;
        host.BackupData.Targets["ALF.WA"] = new AnalystTargetConsensus(112m, new DateOnly(2025, 10, 14), Low: 95m, High: 130m,
            History: [new(new DateOnly(2025, 9, 1), 105m), new(new DateOnly(2025, 10, 1), 110m)]);
        host.BackupData.Targets["BET.US"] = new AnalystTargetConsensus(140m, new DateOnly(2025, 10, 14), Low: 110m, High: 165m);
        // Yahoo podaje własne cele BET.US, a dla ALF.WA - cele przekierowanego symbolu w USD przy walorze w PLN (odrzucane -> zapas z Eulerpool).
        host.Calendar.Set("BET.US", new CorporateEvents { EarningsDate = new DateOnly(2025, 11, 20), AnalystTargetMean = 125m, AnalystCount = 12 });
        host.Calendar.Set("ALF.WA", new CorporateEvents { EarningsDate = new DateOnly(2025, 11, 20), AnalystTargetMean = 30m, AnalystTargetCurrency = "USD" });
        var service = host.Get<CorporateCalendarService>();

        Assert.Equal(2, await service.RefreshAsync());

        // BET.US zostaje na Yahoo (oszczędzanie limitu Eulerpool), a ALF.WA (po odrzuceniu obcej waluty) bierze zapas z Eulerpool.
        var betaEvents = await service.GetAsync(beta.Id);
        Assert.Equal((125m, (string?)null, new DateOnly(2025, 11, 20)),
            (betaEvents!.AnalystTargetMean, betaEvents.AnalystTargetSource, betaEvents.EarningsDate));
        var alfaEvents = await service.GetAsync(alfa.Id);
        Assert.Equal((112m, "Eulerpool", 3, new DateOnly(2025, 11, 20)),
            (alfaEvents!.AnalystTargetMean, alfaEvents.AnalystTargetSource, alfaEvents.AnalystTargetHistory.Count, alfaEvents.EarningsDate));
    }

    [Fact]
    public async Task Consensus_history_grows_in_the_program_when_eulerpool_gives_only_its_last_points()
    {
        using var host = new TestHost();
        var beta = await host.AddInstrumentAsync("BET.US", 100m, "USD", exchange: "NASDAQ");
        host.Calendar.Set("BET.US", new CorporateEvents { EarningsDate = new DateOnly(2025, 11, 20) });
        host.BackupData.Enabled = true;
        host.BackupData.Targets["BET.US"] = new AnalystTargetConsensus(140m, new DateOnly(2025, 10, 1),
            History: [new(new DateOnly(2025, 8, 1), 130m), new(new DateOnly(2025, 10, 1), 140m)]);
        var service = host.Get<CorporateCalendarService>();
        await service.EnsureAsync(beta);

        // Po dobie Eulerpool podaje już tylko ostatnie punkty - zapisany 1.08 zostaje.
        host.Time.Advance(TimeSpan.FromHours(21));
        host.BackupData.Targets["BET.US"] = new AnalystTargetConsensus(150m, new DateOnly(2025, 10, 16),
            History: [new(new DateOnly(2025, 10, 1), 140m), new(new DateOnly(2025, 10, 16), 150m)]);
        var events = await service.EnsureAsync(beta);

        Assert.Equal([(new DateOnly(2025, 8, 1), 130m), (new DateOnly(2025, 10, 1), 140m), (new DateOnly(2025, 10, 16), 150m)],
            events!.AnalystTargetHistory.Select(p => (p.Date, p.Price)));
    }

    [Fact]
    public async Task An_entry_saved_by_an_older_version_is_fetched_again_at_once_with_yahoo_priority()
    {
        using var host = new TestHost();
        var alfa = await host.AddInstrumentAsync("ALF.WA", 86m, "PLN", exchange: "WSE");
        host.Calendar.Set("ALF.WA", new CorporateEvents { EarningsDate = new DateOnly(2025, 11, 20) });
        var service = host.Get<CorporateCalendarService>();
        await service.EnsureAsync(alfa);

        // Wpis zapisany przez wersję sprzed zapisywania symbolu notowań - nie czeka doby na kolejne pobranie; brak celu na Yahoo uzupełnia Eulerpool.
        await host.Get<ISettingsRepository>().SetAsync(Domain.Settings.SettingKeys.CorporateCalendar,
            System.Text.Json.JsonSerializer.Serialize(new Dictionary<Guid, CorporateEvents> { [alfa.Id] = new() { UpdatedAtUtc = host.Time.GetUtcNow().UtcDateTime } }));
        host.BackupData.Enabled = true;
        host.BackupData.Targets["ALF.WA"] = new AnalystTargetConsensus(140m, new DateOnly(2025, 10, 14), History: [new(new DateOnly(2025, 9, 1), 130m), new(new DateOnly(2025, 10, 1), 138m)]);

        var events = await service.EnsureAsync(alfa);

        Assert.Equal((140m, 3, "ALF.WA"), (events!.AnalystTargetMean, events.AnalystTargetHistory.Count, events.QuoteSymbol)); // 2 punkty źródła i dzisiejszy
    }

    [Fact]
    public async Task Events_and_analyst_targets_refresh_daily_when_present_cache_404_for_a_week_and_skip_dividends_when_yahoo_already_gave_them()
    {
        using var host = await HostWithKeyAsync();
        var alfa = Stock("ALF.WA", "PLALFA000001", "PLN");
        var beta = Stock("BET.WA", "PLBETA000002", "PLN");
        var site = new Site(path => path switch
        {
            "calendar/earnings-by-symbol/ALF.WA" => Json("""[{"date":"2025-11-24","epsEstimate":1.5,"revenueEstimate":2000000}]"""),
            "equity/profile/PLALFA000001" => Json("""{"sector":"Technology","industry":"Software","currency":"PLN"}"""),
            "equity/profile/PLBETA000002" => Json("""{"sector":"Technology","industry":"Software","currency":"PLN"}"""),
            "equity/dividends/PLALFA000001" => Json("""[{"period":"2025-06-17","payDate":"2025-06-25","dividend":6.0}]"""),
            "equity/price-target-consensus/PLALFA000001" => Json("""{"latest":{"date":"2025-10-14","target_consensus":112.0,"target_low":95.0,"target_high":130.0}}"""),
            _ => Json("""{"error":"Not found"}""", HttpStatusCode.NotFound),
        });
        var source = Source(host, site);

        // Gdy Yahoo podało już dywidendy (needDividends: false), Eulerpool pyta wyłącznie o wyniki (1 zapytanie).
        var earningsOnly = await source.GetEventsAsync(alfa, needDividends: false);
        Assert.Equal(new DateOnly(2025, 11, 24), earningsOnly!.EarningsDate);
        Assert.Empty(earningsOnly.Dividends);
        Assert.Equal(["calendar/earnings-by-symbol/ALF.WA"], site.Requests);

        // W ciągu 24 h wynik idzie z pamięci podręcznej; przy needDividends: true dopytuje tylko o profil i dywidendy.
        host.Time.Advance(TimeSpan.FromHours(6));
        _ = await source.GetEventsAsync(alfa, needDividends: false);
        Assert.Single(site.Requests);

        var withDividends = await source.GetEventsAsync(alfa, needDividends: true);
        Assert.Single(withDividends!.Dividends);
        Assert.Equal(["calendar/earnings-by-symbol/ALF.WA", "equity/profile/PLALFA000001", "equity/dividends/PLALFA000001"], site.Requests);

        // Konsensus istniejący (ALF.WA): pamiętany 24 h, a po dobie odświeża się ponownie.
        var target1 = await source.GetAnalystTargetAsync(alfa);
        Assert.Equal(112m, target1!.Price);
        var countAfterTarget = site.Requests.Count;
        host.Time.Advance(TimeSpan.FromHours(12));
        Assert.Equal(112m, (await source.GetAnalystTargetAsync(alfa))!.Price);
        Assert.Equal(countAfterTarget, site.Requests.Count);

        host.Time.Advance(TimeSpan.FromHours(13)); // łącznie 25 h
        _ = await source.GetAnalystTargetAsync(alfa);
        Assert.Equal(countAfterTarget + 1, site.Requests.Count);

        // Konsensus 404 (BET.WA): pamiętany 7 dni i odpowiedź 404 nie obciąża licznika.
        var usageBefore404 = await host.Settings.GetEulerpoolUsageAsync(host.Get<IAppClock>().Today);
        Assert.Null(await source.GetAnalystTargetAsync(beta));
        var requestsAfter404 = site.Requests.Count;
        // Profil BET.WA był 200 (+1), sam price-target-consensus był 404 (+0).
        Assert.Equal(usageBefore404 + 1, await host.Settings.GetEulerpoolUsageAsync(host.Get<IAppClock>().Today));

        host.Time.Advance(TimeSpan.FromDays(3));
        Assert.Null(await source.GetAnalystTargetAsync(beta));
        Assert.Equal(requestsAfter404, site.Requests.Count); // nadal z cache 404 (7 dni)
    }

    [Fact]
    public async Task Delisted_instrument_with_stale_last_price_is_skipped_by_eulerpool_for_quotes_history_and_events()
    {
        using var host = await HostWithKeyAsync();
        var site = new Site(Server);
        var source = Source(host, site);
        var delisted = Stock("OLD.WA", "PLOLD0000001", "PLN", last: 72m);
        delisted.LastPriceTimeUtc = host.Time.GetUtcNow().UtcDateTime.AddDays(-120);

        Assert.Empty(await source.GetQuotesAsync([delisted]));
        Assert.Empty(await source.GetHistoryAsync(delisted, TestHost.Today.AddYears(-5), TestHost.Today));
        Assert.Null(await source.GetEventsAsync(delisted));
        Assert.Null(await source.GetAnalystTargetAsync(delisted));
        Assert.Empty(site.Requests);
    }

    [Fact]
    public async Task Empty_200_events_array_is_cached_for_a_week_like_404()
    {
        using var host = await HostWithKeyAsync();
        var alfa = Stock("ALF.WA", "PLALFA000001", "PLN");
        var site = new Site(path => path switch
        {
            "calendar/earnings-by-symbol/ALF.WA" => Json("[]"),
            _ => Json("""{"error":"Not found"}""", HttpStatusCode.NotFound),
        });
        var source = Source(host, site);

        Assert.Null(await source.GetEventsAsync(alfa, needDividends: false));
        Assert.Single(site.Requests);

        // Pusta tablica [] traktowana jest jak brak danych (7 dni, nie 24 h).
        host.Time.Advance(TimeSpan.FromDays(3));
        Assert.Null(await source.GetEventsAsync(alfa, needDividends: false));
        Assert.Single(site.Requests);
    }

    [Fact]
    public async Task Inactive_instrument_is_excluded_from_refresh_calendar_and_fund_profiles_and_stale_backup_history_sets_last_price_date()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("jan");
        var delisted = await host.AddInstrumentAsync("OLD.WA", 72m, "PLN", exchange: "WSE");
        var etf = await host.AddInstrumentAsync("DEL.DE", 50m, "EUR", type: "ETF", exchange: "GER");
        await host.Get<IInstrumentRepository>().PatchAsync(new Dictionary<Guid, Action<Instrument>>
        {
            [delisted.Id] = i => { i.Isin = "PLOLD0000001"; i.LastPriceTimeUtc = null; i.LastPrice = null; },
        });
        var account = await host.CreateAccountAsync(admin.Id);
        await host.DepositAsync(admin.Id, account, 1_000m, new DateTime(2022, 1, 10));
        await host.TradeAsync(admin.Id, account, delisted, Domain.Transactions.TransactionType.Buy, 1, 70m, new DateTime(2022, 1, 11));

        // Stara historia z zapasu (> 60 dni) przy braku danych z Yahoo zapisuje HistoryLoadedUntil i LastPriceTimeUtc -> odtąd IsLikelyDelisted.
        host.BackupData.Enabled = true;
        host.BackupData.History["OLD.WA"] = [new PriceBar(new DateOnly(2022, 7, 29), 72m, 72m, 72m, 72m, 0)];
        var reloaded = (await host.Get<IInstrumentRepository>().GetByIdAsync(delisted.Id))!;
        Assert.Equal(1, await host.Get<MarketDataService>().LoadHistoryAsync(reloaded));
        var afterHistory = (await host.Get<IInstrumentRepository>().GetByIdAsync(delisted.Id))!;
        Assert.Equal(TestHost.Today, afterHistory.HistoryLoadedUntil);
        Assert.Equal(new DateTime(2022, 7, 29, 16, 0, 0, DateTimeKind.Utc), afterHistory.LastPriceTimeUtc);
        Assert.True(afterHistory.IsLikelyDelisted(host.Time.GetUtcNow().UtcDateTime));

        // Oznaczenie waloru jako wycofany z giełdy (IsActive = false) wyklucza go z odświeżania, kalendarza i składów funduszy.
        var input = InstrumentService.ToInput(afterHistory);
        input.IsActive = false;
        await host.Get<InstrumentService>().UpdateAsync(admin.Id, delisted.Id, input);
        var etfInput = InstrumentService.ToInput(etf);
        etfInput.IsActive = false;
        await host.Get<InstrumentService>().UpdateAsync(admin.Id, etf.Id, etfInput);

        var inactiveStock = (await host.Get<IInstrumentRepository>().GetByIdAsync(delisted.Id))!;
        var inactiveEtf = (await host.Get<IInstrumentRepository>().GetByIdAsync(etf.Id))!;
        Assert.DoesNotContain(await host.Get<MarketDataService>().GetRefreshSetAsync(), i => i.Id == delisted.Id);
        Assert.False(CorporateCalendarService.Supports(inactiveStock));
        Assert.False(FundProfileService.Supports(inactiveEtf));
    }

    [Fact]
    public async Task Cached_backup_responses_do_not_clear_failure_state_in_data_source_monitor()
    {
        using var host = await HostWithKeyAsync();
        var alfa = Stock("ALF.WA", "PLALFA000001", "PLN");
        var site = new Site(path => path switch
        {
            "equity/profile/PLALFA000001" => Json("""{"sector":"Technology","industry":"Software","currency":"PLN"}"""),
            _ => Json("""{"error":"Not found"}""", HttpStatusCode.NotFound),
        });
        var backup = Source(host, site);

        // Rozgrzewamy pamięć podręczną (profil 30 dni, brak notowań 7 dni, brak wydarzeń/celów 7 dni).
        Assert.Equal("Technology", (await backup.GetProfileAsync(alfa))!.Sector);
        Assert.Empty(await backup.GetQuotesAsync([alfa]));
        Assert.Null(await backup.GetEventsAsync(alfa));
        Assert.Null(await backup.GetAnalystTargetAsync(alfa));
        var callsAfterWarmup = backup.NetworkCalls;

        // Zapisujemy awarię (np. wyczerpany limit miesięczny) i symulujemy wyczerpany licznik.
        await host.Settings.AddEulerpoolUsageAsync(TestHost.Today, EulerpoolClient.MonthlyBudget);
        var monitor = host.Get<DataSourceMonitor>();
        await monitor.RecordFailureAsync(DataSource.BackupCompanyData, backup.Name, "wyczerpany limit");
        await monitor.RecordFailureAsync(DataSource.BackupQuotes, backup.Name, "wyczerpany limit");

        // Lokalny odczyt z cache nie wysyła zapytań HTTP -> nie może zdjąć awarii ani wysłać fałszywego „działa ponownie”.
        var localSource = new FinTeczka.Application.DataService.LocalMarketDataSource(
            host.Quotes, backup, host.Get<IBackupQuoteSource>(), host.Get<IPriceHistoryRepository>(),
            host.Calendar, host.FundProfiles, [], host.Get<IIssuerRegistry>(),
            host.Get<IEulerpoolInsightsProvider>(), host.Settings, host.Get<FinTeczka.Application.DataService.CustomQuoteSourceService>(),
            monitor, host.Get<IAppClock>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<FinTeczka.Application.DataService.LocalMarketDataSource>.Instance);

        await localSource.GetQuotesAsync([alfa]);
        await localSource.GetSectorsAsync([alfa]);
        await localSource.GetCorporateEventsAsync([alfa]);

        Assert.Equal(callsAfterWarmup, backup.NetworkCalls);
        var states = (await monitor.GetAsync()).Sources.ToDictionary(s => s.Source, s => s.State);
        Assert.True(states[DataSource.BackupQuotes].IsFailing);
        Assert.True(states[DataSource.BackupCompanyData].IsFailing);
    }

    [Fact]
    public async Task Monthly_quota_headers_sync_usage_while_short_rate_limit_headers_are_ignored()
    {
        using var host = await HostWithKeyAsync();
        HttpResponseMessage WithHeaders(params (string Name, string Value)[] headers)
        {
            var msg = Json("""{"status":"open"}""");
            foreach (var (name, value) in headers)
            {
                msg.Headers.TryAddWithoutValidation(name, value);
            }

            return msg;
        }

        // 1. Jednoznaczna para miesięczna: 1000 - 820 = 180.
        var client1 = EulerpoolFundSourceTests.Client(host, new Site(_ => WithHeaders(("X-Monthly-Quota-Limit", "1000"), ("X-Monthly-Quota-Remaining", "820"))));
        Assert.NotNull(await client1.GetAsync("market/market-status"));
        Assert.Equal(180, await host.Settings.GetEulerpoolUsageAsync(TestHost.Today));

        // 2. Jednoznaczny nagłówek zużycia: 215.
        var client2 = EulerpoolFundSourceTests.Client(host, new Site(_ => WithHeaders(("X-Quota-Used", "215"))));
        Assert.NotNull(await client2.GetAsync("market/market-status"));
        Assert.Equal(215, await host.Settings.GetEulerpoolUsageAsync(TestHost.Today));

        // 3. Ogólny X-RateLimit zgodny z miesięcznym limitem (1000 - 750 = 250).
        var client3 = EulerpoolFundSourceTests.Client(host, new Site(_ => WithHeaders(("X-RateLimit-Limit", "1000"), ("X-RateLimit-Remaining", "750"))));
        Assert.NotNull(await client3.GetAsync("market/market-status"));
        Assert.Equal(250, await host.Settings.GetEulerpoolUsageAsync(TestHost.Today));

        // 4. Krótki limit minutowy (60/min) ani godzinowy (500/h) nie zgadzają się z miesięcznym 1 000 - są ignorowane.
        var client4 = EulerpoolFundSourceTests.Client(host, new Site(_ => WithHeaders(("X-RateLimit-Limit", "60"), ("X-RateLimit-Remaining", "59"))));
        Assert.NotNull(await client4.GetAsync("market/market-status"));
        Assert.Equal(251, await host.Settings.GetEulerpoolUsageAsync(TestHost.Today));

        var client5 = EulerpoolFundSourceTests.Client(host, new Site(_ => WithHeaders(("X-RateLimit-Limit", "500"), ("X-RateLimit-Remaining", "499"))));
        Assert.NotNull(await client5.GetAsync("market/market-status"));
        Assert.Equal(252, await host.Settings.GetEulerpoolUsageAsync(TestHost.Today));

        // 5. Standardowy IETF RateLimit bez prefiksu X- zgodny z limitem miesięcznym (1000 - 700 = 300).
        var client6 = EulerpoolFundSourceTests.Client(host, new Site(_ => WithHeaders(("RateLimit-Limit", "1000"), ("RateLimit-Remaining", "700"))));
        Assert.NotNull(await client6.GetAsync("market/market-status"));
        Assert.Equal(300, await host.Settings.GetEulerpoolUsageAsync(TestHost.Today));
    }

    [Fact]
    public async Task Check_bypasses_local_quota_lock_to_sync_usage_with_server_response()
    {
        using var host = await HostWithKeyAsync();
        await host.Settings.SyncEulerpoolUsageAsync(TestHost.Today, 3_121);
        var site = new Site(_ => Json("""{"error": "Monthly request limit exceeded", "code": "monthly_quota_exceeded", "message": "You used 1,577 of 1,000 requests on the Free plan this month."}""", HttpStatusCode.TooManyRequests));
        var backup = Source(host, site);

        await Assert.ThrowsAsync<ApiQuotaExhaustedException>(() => backup.CheckAsync());
        Assert.Equal(["market/market-status"], site.Requests);
        Assert.Equal(1_577, await host.Settings.GetEulerpoolUsageAsync(TestHost.Today));
    }

    [Fact]
    public async Task Quota_exhaustion_across_multiple_eulerpool_sources_sends_only_one_notice_and_one_recovery()
    {
        using var host = new TestHost();
        var monitor = host.Get<DataSourceMonitor>();
        const string quotaError = "wyczerpany zapas zapytań w tym miesiącu (950 z 1 000 w limicie) - pobieranie wróci 1. dnia kolejnego miesiąca";

        await monitor.RecordFailureAsync(DataSource.BackupQuotes, "Eulerpool", quotaError);
        await monitor.RecordFailureAsync(DataSource.BackupCompanyData, "Eulerpool", quotaError);
        await monitor.RecordFailureAsync(DataSource.CompanyInsights, "Eulerpool", quotaError);
        host.Time.Advance(TimeSpan.FromHours(DataSourceMonitor.DefaultAlertHours + 1));

        // Jedno powiadomienie dla całego Eulerpool zamiast 3 osobnych.
        var notices = await monitor.DueNoticesAsync();
        var first = Assert.Single(notices);
        Assert.False(first.Recovered);
        await monitor.MarkNoticeSentAsync(first, 1);

        // Kolejne sprawdzenie nie wysyła już alertu dla pozostałych podźródeł Eulerpool.
        Assert.Empty(await monitor.DueNoticesAsync());

        // Po powrocie choćby jednego podźródła (np. BackupQuotes 1 stycznia o 00:15, zanim zadania dzienne odświeżą pozostałe)
        // wychodzi dokładnie jedno powiadomienie „działa ponownie” i zero spóźnionych alertów dla pozostałych podźródeł.
        await monitor.RecordSuccessAsync(DataSource.BackupQuotes, "Eulerpool");
        var recovery = Assert.Single(await monitor.DueNoticesAsync());
        Assert.True(recovery.Recovered);
        await monitor.MarkNoticeSentAsync(recovery, 1);
        Assert.Empty(await monitor.DueNoticesAsync());
    }

    [Fact]
    public async Task Atomic_usage_reservation_never_exceeds_budget_under_parallel_calls()
    {
        using var host = await HostWithKeyAsync();
        const int budget = 15;
        Assert.Equal(15, EulerpoolClient.BudgetFor(budget));

        var results = await Task.WhenAll(Enumerable.Range(0, 30).Select(_ => host.Settings.TryReserveEulerpoolUsageAsync(TestHost.Today, budget)));

        Assert.Equal(budget, results.Count(ok => ok));
        Assert.Equal(budget, await host.Settings.GetEulerpoolUsageAsync(TestHost.Today));
    }
}
