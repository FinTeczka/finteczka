using System.Globalization;
using System.Net;
using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Infrastructure.MarketData;
using FinTeczka.Infrastructure.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinTeczka.Infrastructure.Tests.Providers;

public class YahooFinanceQuoteProviderTests
{
    private static long Unix(int year, int month, int day, int hour = 13, int minute = 30) =>
        new DateTimeOffset(year, month, day, hour, minute, 0, TimeSpan.Zero).ToUnixTimeSeconds();

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    private static string N(decimal value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Meta(string symbol, string currency, decimal price, decimal previous) => $$$"""
        {"currency":"{{{currency}}}","symbol":"{{{symbol}}}","exchangeName":"NMS","instrumentType":"EQUITY",
         "regularMarketTime":{{{Unix(2025, 10, 15, 20, 0)}}},"gmtoffset":-14400,
         "regularMarketPrice":{{{N(price)}}},"chartPreviousClose":{{{N(previous)}}},
         "regularMarketDayHigh":{{{N(price + 1)}}},"regularMarketDayLow":{{{N(price - 1)}}},"regularMarketVolume":51234567,
         "longName":"{{{symbol}}} Inc.","shortName":"{{{symbol}}}"}
        """;

    private static YahooFinanceQuoteProvider Create(FakeHttpMessageHandler handler) =>
        new(handler.CreateClient(), NullLogger<YahooFinanceQuoteProvider>.Instance);

    // ---------------------------------------------------------------- ParseMeta

    [Fact]
    public void ParseMeta_reads_quote_fields()
    {
        var quote = YahooFinanceQuoteProvider.ParseMeta(Json(Meta("AAPL", "USD", 249.34m, 247.66m)));

        Assert.NotNull(quote);
        Assert.Equal("AAPL", quote.Symbol);
        Assert.Equal(249.34m, quote.Price);
        Assert.Equal(247.66m, quote.PreviousClose);
        Assert.Equal(250.34m, quote.DayHigh);
        Assert.Equal(248.34m, quote.DayLow);
        Assert.Equal(51234567L, quote.Volume);
        Assert.Equal("USD", quote.Currency);
        Assert.Equal(new DateTime(2025, 10, 15, 20, 0, 0, DateTimeKind.Utc), quote.MarketTimeUtc);
        Assert.Equal("AAPL Inc.", quote.Name);
        Assert.Equal("NMS", quote.Exchange);
        Assert.Equal("EQUITY", quote.InstrumentType);
    }

    [Fact]
    public void ParseMeta_converts_pence_quotes_to_pounds()
    {
        var quote = YahooFinanceQuoteProvider.ParseMeta(Json("""
            {"currency":"GBp","symbol":"VOD.L","regularMarketPrice":7250,"previousClose":7100,"shortName":"Vodafone"}
            """));

        Assert.NotNull(quote);
        Assert.Equal(72.50m, quote.Price);
        Assert.Equal(71.00m, quote.PreviousClose);
        Assert.Equal("GBP", quote.Currency);
        Assert.Equal("Vodafone", quote.Name);
        Assert.Null(quote.DayHigh);
        Assert.Null(quote.Volume);
        Assert.Null(quote.MarketTimeUtc);
    }

    [Fact]
    public void ParseMeta_returns_null_without_symbol_or_price()
    {
        Assert.Null(YahooFinanceQuoteProvider.ParseMeta(Json("""{"symbol":"X","currency":"USD"}""")));
        Assert.Null(YahooFinanceQuoteProvider.ParseMeta(Json("""{"regularMarketPrice":1.5}""")));
    }

    [Theory]
    [InlineData("GBp", "GBP", 100)]
    [InlineData("GBX", "GBP", 100)]
    [InlineData("ILA", "ILS", 100)]
    [InlineData("ZAc", "ZAR", 100)]
    [InlineData("usd", "USD", 1)]
    [InlineData(null, "PLN", 1)]
    [InlineData("", "PLN", 1)]
    public void Minor_currency_units_become_the_major_currency_with_a_divisor(string? input, string expectedCurrency, int expectedDivisor)
    {
        var (currency, divisor) = Domain.Common.Currencies.ToMajor(input);
        Assert.Equal(expectedCurrency, currency);
        Assert.Equal(expectedDivisor, divisor);
    }

    [Fact]
    public void Pence_are_not_pounds_after_normalization()
    {
        // Opis.txt pkt 84: same wielkie litery robiły z „GBp” funty - kurs i dywidenda w pensach przechodziły porównanie z walutą waloru.
        Assert.Equal("GBX", Domain.Common.Currencies.Normalize("GBp"));
        Assert.Equal("GBX", Domain.Common.Currencies.Normalize("GBX"));
        Assert.Equal("GBP", Domain.Common.Currencies.Normalize(" gbp "));
        Assert.NotEqual(Domain.Common.Currencies.Normalize("GBP"), Domain.Common.Currencies.Normalize("GBp"));
    }

    [Fact]
    public void Dividends_of_a_london_stock_are_converted_from_pence_like_its_prices()
    {
        // Wykres Yahoo spółki z Londynu: waluta GBp, dywidendy w pensach (40,08 p = 0,4008 GBP), jak kursy.
        using var london = System.Text.Json.JsonDocument.Parse("""
            {"chart": {"result": [{"meta": {"currency": "GBp", "regularMarketPrice": 2879.0},
              "events": {"dividends": {"1771488000": {"amount": 40.079998, "date": 1771488000}, "1779346800": {"amount": 41.68, "date": 1779346800}}}}]}}
            """);
        var dividends = YahooCorporateCalendarProvider.ParseDividends(london.RootElement);
        Assert.Equal([0.40079998m, 0.4168m], dividends!.Select(d => d.Amount));

        using var warsaw = System.Text.Json.JsonDocument.Parse("""
            {"chart": {"result": [{"meta": {"currency": "PLN"}, "events": {"dividends": {"1771488000": {"amount": 6.5, "date": 1771488000}}}}]}}
            """);
        Assert.Equal(6.5m, YahooCorporateCalendarProvider.ParseDividends(warsaw.RootElement)!.Single().Amount);
        using var none = System.Text.Json.JsonDocument.Parse("""{"chart": {"result": [{"meta": {"currency": "GBp"}}]}}""");
        Assert.Empty(YahooCorporateCalendarProvider.ParseDividends(none.RootElement)!);
    }

    // ---------------------------------------------------------------- ParseChart

    [Fact]
    public void ParseChart_restores_traded_prices_before_a_split_and_skips_empty_bars()
    {
        var t1 = Unix(2024, 6, 6);
        var t2 = Unix(2024, 6, 7);
        var t3 = Unix(2024, 6, 10);
        var t4 = Unix(2024, 6, 11);
        var json = $$$"""
            {"chart":{"result":[{
              "meta":{"currency":"USD","symbol":"NVDA","gmtoffset":-14400,"regularMarketPrice":121.79},
              "timestamp":[{{{t1}}},{{{t2}}},{{{t3}}},{{{t4}}}],
              "events":{"splits":{"{{{t3}}}":{"date":{{{t3}}},"numerator":10,"denominator":1,"splitRatio":"10:1"} } },
              "indicators":{"quote":[{
                "close":[120.99,121.79,121.79,null],
                "open":[118.00,120.00,120.37,null],
                "high":[121.50,122.00,123.10,null],
                "low":[117.50,119.00,117.01,null],
                "volume":[400000000,350000000,314162700,null]}]}
            }],"error":null}}
            """;

        var bars = YahooFinanceQuoteProvider.ParseChart(Json(json));

        Assert.Equal([new DateOnly(2024, 6, 6), new DateOnly(2024, 6, 7), new DateOnly(2024, 6, 10)], bars.Select(b => b.Date));
        Assert.Equal([1209.90m, 1217.90m, 121.79m], bars.Select(b => b.Close));
        Assert.Equal(1180.00m, bars[0].Open);
        Assert.Equal(1215.00m, bars[0].High);
        Assert.Equal(1175.00m, bars[0].Low);
        Assert.Equal(400000000L, bars[0].Volume); // wolumen bez korekty
        Assert.Equal(120.37m, bars[2].Open);
    }

    [Fact]
    public void ParseChart_divides_pence_and_uses_exchange_local_dates()
    {
        // 23:30 UTC + 1h (BST) => już następny dzień w Londynie.
        var json = $$$"""
            {"chart":{"result":[{
              "meta":{"currency":"GBp","symbol":"VOD.L","gmtoffset":3600},
              "timestamp":[{{{Unix(2025, 6, 2, 8, 0)}}},{{{Unix(2025, 6, 2, 23, 30)}}}],
              "indicators":{"quote":[{"close":[7250,7300]}]}
            }],"error":null}}
            """;

        var bars = YahooFinanceQuoteProvider.ParseChart(Json(json));

        Assert.Equal([(new DateOnly(2025, 6, 2), 72.50m), (new DateOnly(2025, 6, 3), 73.00m)], bars.Select(b => (b.Date, b.Close)));
        Assert.Null(bars[0].Open);
        Assert.Null(bars[0].Volume);
    }

    [Fact]
    public void ParseChart_uses_the_exchange_time_zone_of_each_bar_not_the_current_offset()
    {
        // Pary walutowe mają świece o lokalnej północy. Zapytanie zimą (gmtoffset=0) nie może przesunąć
        // letnich świec (00:00 BST = 23:00 UTC poprzedniego dnia) na niedzielę.
        var json = $$$"""
            {"chart":{"result":[{
              "meta":{"currency":"PLN","symbol":"USDPLN=X","gmtoffset":0,"exchangeTimezoneName":"Europe/London"},
              "timestamp":[{{{Unix(2026, 7, 5, 23, 0)}}},{{{Unix(2026, 11, 2, 0, 0)}}}],
              "events":{"splits":{"x":{"date":{{{Unix(2026, 7, 5, 23, 0)}}},"numerator":2,"denominator":1} } },
              "indicators":{"quote":[{"close":[3.60,3.70]}]}
            }],"error":null}}
            """;

        var bars = YahooFinanceQuoteProvider.ParseChart(Json(json));

        Assert.Equal([(new DateOnly(2026, 7, 6), 3.60m), (new DateOnly(2026, 11, 2), 3.70m)], bars.Select(b => (b.Date, b.Close)));
    }

    // ---------------------------------------------------------------- notowania pozasesyjne

    private static string ExtendedJson(bool hasPrePost, params (long Unix, decimal? Close)[] bars)
    {
        static string Window(long start, long end) => "{\"start\":" + start + ",\"end\":" + end + "}";
        var periods = "{\"pre\":" + Window(Unix(2026, 10, 28, 8, 0), Unix(2026, 10, 28, 13, 30))
                      + ",\"regular\":" + Window(Unix(2026, 10, 28, 13, 30), Unix(2026, 10, 28, 20, 0))
                      + ",\"post\":" + Window(Unix(2026, 10, 28, 20, 0), Unix(2026, 10, 29, 0, 0)) + "}";
        return "{\"chart\":{\"result\":[{\"meta\":{\"currency\":\"USD\",\"symbol\":\"AAPL\",\"hasPrePostMarketData\":"
               + (hasPrePost ? "true" : "false") + ",\"currentTradingPeriod\":" + periods + "},"
               + "\"timestamp\":[" + string.Join(",", bars.Select(b => b.Unix)) + "],"
               + "\"indicators\":{\"quote\":[{\"close\":[" + string.Join(",", bars.Select(b => b.Close is { } c ? N(c) : "null")) + "]}]}"
               + "}],\"error\":null}}";
    }

    [Fact]
    public void ParseExtendedHours_takes_the_last_pre_market_bar_before_the_session()
    {
        var json = ExtendedJson(true, (Unix(2026, 10, 28, 8, 0), 346.06m), (Unix(2026, 10, 28, 12, 55), 347.10m), (Unix(2026, 10, 28, 13, 0), null));

        var q = YahooFinanceQuoteProvider.ParseExtendedHours(Json(json), "AAPL");

        Assert.Equal((Domain.Instruments.ExtendedSession.PreMarket, 347.10m), (q!.Session, q.Price));
        Assert.Equal(new DateTime(2026, 10, 28, 12, 55, 0, DateTimeKind.Utc), q.TimeUtc);
    }

    [Fact]
    public void ParseExtendedHours_prefers_after_hours_over_earlier_bars_and_ignores_the_regular_session()
    {
        var afterHours = ExtendedJson(true, (Unix(2026, 10, 28, 9, 0), 340m), (Unix(2026, 10, 28, 19, 55), 345.52m), (Unix(2026, 10, 28, 21, 15), 344.80m));
        var onlyRegular = ExtendedJson(true, (Unix(2026, 10, 28, 15, 0), 345m));

        var q = YahooFinanceQuoteProvider.ParseExtendedHours(Json(afterHours), "AAPL");

        Assert.Equal((Domain.Instruments.ExtendedSession.AfterHours, 344.80m), (q!.Session, q.Price));
        Assert.Null(YahooFinanceQuoteProvider.ParseExtendedHours(Json(onlyRegular), "AAPL"));
        Assert.Null(YahooFinanceQuoteProvider.ParseExtendedHours(Json(ExtendedJson(false, (Unix(2026, 10, 28, 9, 0), 340m))), "AAPL"));
    }

    [Fact]
    public void ParseExtendedHours_without_meta_or_candles_gives_no_price_instead_of_an_error()
    {
        // Parsowanie wspólne z wykresem „1D” - wcześniej brak meta albo świec kończył się wyjątkiem KeyNotFoundException.
        var withoutMeta = $$$"""
            {"chart":{"result":[{"timestamp":[{{{Unix(2026, 10, 28, 12, 55)}}}],"indicators":{"quote":[{"close":[347.10]}]}}],"error":null}}
            """;
        var withoutCandles = ExtendedJson(true, (Unix(2026, 10, 28, 12, 55), 347.10m)).Replace(",\"indicators\":{\"quote\":[{\"close\":[347.10]}]}", "", StringComparison.Ordinal);

        Assert.Null(YahooFinanceQuoteProvider.ParseExtendedHours(Json(withoutMeta), "AAPL"));
        Assert.Null(YahooFinanceQuoteProvider.ParseExtendedHours(Json(withoutCandles), "AAPL"));
        Assert.Null(YahooFinanceQuoteProvider.ParseExtendedHours(Json("""{"chart":{"result":[],"error":null}}"""), "AAPL"));
    }

    [Fact]
    public void ParseIntraday_marks_pre_and_after_hours_bars_and_keeps_the_previous_close()
    {
        var json = ExtendedJson(true, (Unix(2026, 10, 28, 12, 0), 346.06m), (Unix(2026, 10, 28, 13, 25), null), (Unix(2026, 10, 28, 13, 30), 347.10m),
            (Unix(2026, 10, 28, 19, 55), 349.50m), (Unix(2026, 10, 28, 20, 5), 349.20m)).Replace("\"currency\":\"USD\",", "\"currency\":\"USD\",\"chartPreviousClose\":345.00,");

        var series = YahooFinanceQuoteProvider.ParseIntraday(Json(json))!;

        Assert.Equal([(Domain.Instruments.ExtendedSession?)Domain.Instruments.ExtendedSession.PreMarket, null, null, Domain.Instruments.ExtendedSession.AfterHours],
            series.Points.Select(p => p.Session)); // świeca bez ceny pominięta
        Assert.Equal((new DateTime(2026, 10, 28, 13, 30, 0, DateTimeKind.Utc), 347.10m), (series.Points[1].TimeUtc, series.Points[1].Price));
        Assert.Equal((345.00m, "USD"), (series.PreviousClose!.Value, series.Currency));
        Assert.All(series.Points, p => Assert.Null(p.Open)); // bez otwarcia, maksimum i minimum w odpowiedzi - same zamknięcia
    }

    [Theory]
    [InlineData(IntradayRange.Day, "range=1d&interval=5m&includePrePost=true")]
    [InlineData(IntradayRange.Week, "range=5d&interval=30m")]
    public async Task GetIntraday_asks_for_five_minute_candles_of_the_day_or_half_hour_candles_of_five_sessions(IntradayRange range, string query)
    {
        var json = ExtendedJson(false, (Unix(2026, 10, 28, 13, 30), 347.10m));
        var handler = new FakeHttpMessageHandler(_ => FakeHttpMessageHandler.Json(json));

        var series = await Create(handler).GetIntradayAsync("AAPL", range);

        Assert.Equal(347.10m, Assert.Single(series!.Points).Price);
        Assert.Equal($"?{query}", Assert.Single(handler.Requests).Query);
    }

    [Fact]
    public void ParseIntraday_reads_open_high_and_low_of_each_five_minute_candle()
    {
        var json = ExtendedJson(false, (Unix(2026, 10, 28, 13, 30), 347.10m), (Unix(2026, 10, 28, 13, 35), 346.20m))
            .Replace("\"close\":[", "\"open\":[346.50,347.10],\"high\":[347.40,347.30],\"low\":[346.40,346.00],\"close\":[");

        var series = YahooFinanceQuoteProvider.ParseIntraday(Json(json))!;

        Assert.Equal([(346.50m, 347.40m, 346.40m, 347.10m), (347.10m, 347.30m, 346.00m, 346.20m)],
            series.Points.Select(p => (p.Open!.Value, p.High!.Value, p.Low!.Value, p.Price)));
    }

    [Fact]
    public void ParseIntraday_gives_the_first_session_day_in_the_exchange_time_zone_like_daily_history()
    {
        // ASX: sesja od 10:00 w Sydney, czyli 23:00 UTC dnia poprzedniego - dzień sesji to 29.10, nie dzień UTC.
        var json = ExtendedJson(false, (Unix(2026, 10, 28, 23, 0), 41.20m), (Unix(2026, 10, 29, 4, 30), 41.55m))
            .Replace("\"symbol\":\"AAPL\",", "\"symbol\":\"BHP.AX\",\"exchangeTimezoneName\":\"Australia/Sydney\",");

        var series = YahooFinanceQuoteProvider.ParseIntraday(Json(json))!;

        Assert.Equal(new DateOnly(2026, 10, 29), series.FirstSessionDate);
    }

    [Fact]
    public void ParseIntraday_without_extended_hours_treats_every_bar_as_the_session_and_converts_pence()
    {
        var json = ExtendedJson(false, (Unix(2026, 10, 28, 12, 0), 1250m), (Unix(2026, 10, 28, 14, 0), 1262m))
            .Replace("\"currency\":\"USD\",", "\"currency\":\"GBp\",\"chartPreviousClose\":1240,");

        var series = YahooFinanceQuoteProvider.ParseIntraday(Json(json))!;

        Assert.All(series.Points, p => Assert.Null(p.Session));
        Assert.Equal([12.50m, 12.62m], series.Points.Select(p => p.Price));
        Assert.Equal((12.40m, "GBP"), (series.PreviousClose!.Value, series.Currency));
        Assert.Null(YahooFinanceQuoteProvider.ParseIntraday(Json("""{"chart":{"result":[],"error":null}}""")));
    }

    [Fact]
    public void ParseProfile_takes_sector_of_the_exact_symbol_and_skips_other_hits()
    {
        var json = Json("""
            {"quotes":[
              {"symbol":"AAPU","quoteType":"ETF"},
              {"symbol":"AAPL","quoteType":"EQUITY","sector":"Technology","sectorDisp":"Technology","industry":"Consumer Electronics"}
            ]}
            """);

        Assert.Equal(new InstrumentProfile("Technology", "Consumer Electronics"), YahooFinanceQuoteProvider.ParseProfile(json, "aapl"));
        Assert.Null(YahooFinanceQuoteProvider.ParseProfile(json, "AAPU")); // ETF bez sektora
        Assert.Null(YahooFinanceQuoteProvider.ParseProfile(json, "MSFT"));
    }

    [Fact]
    public void ParseChart_returns_empty_list_for_empty_result()
    {
        Assert.Empty(YahooFinanceQuoteProvider.ParseChart(Json("""{"chart":{"result":[],"error":null}}""")));
        Assert.Empty(YahooFinanceQuoteProvider.ParseChart(Json("""{"chart":{"result":[{"meta":{"currency":"USD"}}],"error":null}}""")));
    }

    // ---------------------------------------------------------------- HTTP

    [Fact]
    public async Task GetQuotes_reads_spark_response_for_many_symbols()
    {
        var spark = $$$"""
            {"spark":{"result":[
              {"symbol":"AAPL","response":[{"meta":{{{Meta("AAPL", "USD", 249.34m, 247.66m)}}}}]},
              {"symbol":"PKN.WA","response":[{"meta":{{{Meta("PKN.WA", "PLN", 64.12m, 63.50m)}}}}]},
              {"symbol":"BROKEN","response":[]}
            ],"error":null}}
            """;
        var handler = new FakeHttpMessageHandler(r => r.RequestUri!.AbsolutePath.Contains("/v7/finance/spark", StringComparison.Ordinal)
            ? FakeHttpMessageHandler.Json(spark)
            : FakeHttpMessageHandler.Status(HttpStatusCode.NotFound));

        var quotes = await Create(handler).GetQuotesAsync(["AAPL", "PKN.WA", "aapl", "BROKEN"]);

        Assert.Equal(["AAPL", "PKN.WA"], quotes.Select(q => q.Symbol));
        Assert.Equal(64.12m, quotes[1].Price);
        Assert.Equal("PLN", quotes[1].Currency);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("query1.finance.yahoo.com", request.Host);
        Assert.Contains("symbols=AAPL%2CPKN.WA%2CBROKEN", request.Query, StringComparison.Ordinal); // duplikaty usunięte
    }

    [Fact]
    public async Task GetQuotes_falls_back_to_chart_endpoint_when_spark_is_blocked()
    {
        var handler = new FakeHttpMessageHandler(r =>
        {
            var path = r.RequestUri!.AbsolutePath;
            if (path.Contains("/spark", StringComparison.Ordinal))
            {
                return FakeHttpMessageHandler.Status(HttpStatusCode.Unauthorized);
            }

            return path.EndsWith("/chart/AAPL", StringComparison.Ordinal)
                ? FakeHttpMessageHandler.Json($$$"""{"chart":{"result":[{"meta":{{{Meta("AAPL", "USD", 250m, 249m)}}}}],"error":null}}""")
                : FakeHttpMessageHandler.Status(HttpStatusCode.NotFound);
        });

        var quotes = await Create(handler).GetQuotesAsync(["AAPL", "MISSING"]);

        var quote = Assert.Single(quotes);
        Assert.Equal("AAPL", quote.Symbol);
        Assert.Equal(250m, quote.Price);
        Assert.Equal(3, handler.Requests.Count); // spark + 2 × chart
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task GetQuotes_stops_on_rate_limit_instead_of_asking_chart_for_every_symbol(HttpStatusCode status)
    {
        var handler = new FakeHttpMessageHandler(_ => FakeHttpMessageHandler.Status(status));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => Create(handler).GetQuotesAsync(["AAPL", "MSFT", "NVDA"]));

        Assert.Equal(status, error.StatusCode);
        Assert.Single(handler.Requests); // sam spark - bez 3 × chart
    }

    [Fact]
    public async Task Chart_fallback_stops_at_the_first_rate_limited_symbol()
    {
        var handler = new FakeHttpMessageHandler(r => r.RequestUri!.AbsolutePath.Contains("/spark", StringComparison.Ordinal)
            ? FakeHttpMessageHandler.Status(HttpStatusCode.Unauthorized)
            : FakeHttpMessageHandler.Status(HttpStatusCode.TooManyRequests));

        await Assert.ThrowsAsync<HttpRequestException>(() => Create(handler).GetQuotesAsync(["AAPL", "MSFT", "NVDA"]));

        Assert.Equal(2, handler.Requests.Count); // spark + pierwszy chart
    }

    [Fact]
    public async Task Chart_timeout_skips_only_that_symbol()
    {
        var handler = new FakeHttpMessageHandler(r =>
        {
            var path = r.RequestUri!.AbsolutePath;
            if (path.Contains("/spark", StringComparison.Ordinal))
            {
                return FakeHttpMessageHandler.Status(HttpStatusCode.Unauthorized);
            }

            var symbol = path[(path.LastIndexOf('/') + 1)..];
            return symbol == "AAPL"
                ? throw new TaskCanceledException("Przekroczony czas HttpClienta", new TimeoutException())
                : FakeHttpMessageHandler.Json($$$"""{"chart":{"result":[{"meta":{{{Meta(symbol, "USD", 100m, 99m)}}}}],"error":null}}""");
        });

        var quotes = await Create(handler).GetQuotesAsync(["AAPL", "MSFT", "NVDA"]);

        Assert.Equal(["MSFT", "NVDA"], quotes.Select(q => q.Symbol));
        Assert.Equal(4, handler.Requests.Count); // spark + 3 × chart
    }

    [Fact]
    public async Task Two_chart_timeouts_in_a_row_leave_the_rest_of_the_batch_to_the_backup_source()
    {
        var handler = new FakeHttpMessageHandler(r => r.RequestUri!.AbsolutePath.Contains("/spark", StringComparison.Ordinal)
            ? FakeHttpMessageHandler.Status(HttpStatusCode.Unauthorized)
            : throw new Polly.Timeout.TimeoutRejectedException());

        Assert.Empty(await Create(handler).GetQuotesAsync(["AAPL", "MSFT", "NVDA", "AMZN"]));
        Assert.Equal(3, handler.Requests.Count); // spark + 2 × chart

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        // Przy anulowaniu (zatrzymanie aplikacji) błąd nie jest traktowany jak przekroczenie czasu i nie znika.
        await Assert.ThrowsAsync<Polly.Timeout.TimeoutRejectedException>(() => Create(handler).GetQuotesAsync(["AAPL"], cts.Token));
    }

    [Fact]
    public async Task Resilience_rejections_become_errors_the_services_treat_as_a_provider_outage()
    {
        // Otwarty obwód po serii błędów i przekroczony czas w obsłudze odporności klienta (Polly): serwisy, które nie znają Polly, rozpoznają
        // chwilową niedostępność dostawcy - wcześniej walor dostawał blokadę historii na 12 h jak przy błędzie samego waloru.
        var broken = new FakeHttpMessageHandler(_ => throw new Polly.CircuitBreaker.BrokenCircuitException("The circuit is now open and is not allowing calls."));
        var outage = await Assert.ThrowsAsync<HttpRequestException>(() => Create(broken).GetHistoryAsync("AAPL", new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 28)));
        Assert.Null(outage.StatusCode);
        Assert.IsType<Polly.CircuitBreaker.BrokenCircuitException>(outage.InnerException);
        await Assert.ThrowsAsync<HttpRequestException>(() => Create(broken).GetQuotesAsync(["AAPL", "MSFT"]));

        var slow = new FakeHttpMessageHandler(_ => throw new Polly.Timeout.TimeoutRejectedException());
        await Assert.ThrowsAsync<TimeoutException>(() => Create(slow).GetProfileAsync("AAPL"));
        await Assert.ThrowsAsync<TimeoutException>(() => Create(slow).GetExtendedHoursQuoteAsync("AAPL"));
    }

    /// <summary>Jak SMSN.L w 10.2026: meta zatrzymana w 07.2022, świece dzienne bieżące.</summary>
    private static string StaleResponse(params (long Time, decimal Close)[] bars) => $$$"""
        {"meta":{"currency":"USD","symbol":"SMSN.L","exchangeName":"LSE","instrumentType":"EQUITY",
                 "regularMarketTime":{{{Unix(2022, 7, 21, 15, 7)}}},"regularMarketPrice":1179.5,"chartPreviousClose":1179.5,
                 "regularMarketVolume":160,"longName":"Samsung Electronics Co., Ltd."},
         "timestamp":[{{{string.Join(',', bars.Select(b => b.Time))}}}],
         "indicators":{"quote":[{"close":[{{{string.Join(',', bars.Select(b => N(b.Close)))}}}]}]}}
        """;

    [Fact]
    public void ParseResponse_uses_last_bar_when_meta_is_stale()
    {
        var (quote, stale) = YahooFinanceQuoteProvider.ParseResponse(Json(StaleResponse((Unix(2026, 10, 22, 7, 0), 3990m), (Unix(2026, 10, 23, 7, 0), 4058m))));

        Assert.True(stale);
        Assert.NotNull(quote);
        Assert.Equal((4058m, 3990m), (quote.Price, quote.PreviousClose));
        Assert.Equal(new DateTime(2026, 10, 23, 7, 0, 0, DateTimeKind.Utc), quote.MarketTimeUtc);
        Assert.Null(quote.Volume); // wolumen z meta też jest z 2022 r.
        Assert.Equal("Samsung Electronics Co., Ltd.", quote.Name);
    }

    [Fact]
    public void ParseResponse_keeps_fresh_meta_even_with_bars()
    {
        var json = $$$"""
            {"meta":{{{Meta("AAPL", "USD", 249.34m, 247.66m)}}},
             "timestamp":[{{{Unix(2025, 10, 15, 13, 30)}}}],"indicators":{"quote":[{"close":[249.10]}]}}
            """;

        var (quote, stale) = YahooFinanceQuoteProvider.ParseResponse(Json(json));

        Assert.False(stale);
        Assert.Equal((249.34m, 247.66m), (quote!.Price, quote.PreviousClose));
    }

    [Fact]
    public async Task GetQuotes_replaces_stale_spark_meta_with_bars_and_takes_previous_close_from_five_days()
    {
        var spark = $$$"""
            {"spark":{"result":[
              {"symbol":"AAPL","response":[{"meta":{{{Meta("AAPL", "USD", 249.34m, 247.66m)}}}}]},
              {"symbol":"SMSN.L","response":[{{{StaleResponse((Unix(2026, 10, 23, 7, 0), 4058m))}}}]}
            ],"error":null}}
            """;
        var handler = new FakeHttpMessageHandler(r =>
        {
            var uri = r.RequestUri!;
            if (uri.AbsolutePath.Contains("/spark", StringComparison.Ordinal))
            {
                return FakeHttpMessageHandler.Json(spark);
            }

            return uri.AbsolutePath.EndsWith("/chart/SMSN.L", StringComparison.Ordinal) && uri.Query.Contains("range=5d", StringComparison.Ordinal)
                ? FakeHttpMessageHandler.Json($$$"""{"chart":{"result":[{{{StaleResponse((Unix(2026, 10, 22, 7, 0), 3990m), (Unix(2026, 10, 23, 7, 0), 4058m))}}}],"error":null}}""")
                : FakeHttpMessageHandler.Status(HttpStatusCode.NotFound);
        });

        var quotes = (await Create(handler).GetQuotesAsync(["AAPL", "SMSN.L"])).ToDictionary(q => q.Symbol);

        Assert.Equal(249.34m, quotes["AAPL"].Price);
        Assert.Equal((4058m, 3990m), (quotes["SMSN.L"].Price, quotes["SMSN.L"].PreviousClose));
        Assert.Equal(2, handler.Requests.Count); // spark + jedno dociągnięcie dla nieaktualnego symbolu
    }

    [Fact]
    public async Task GetQuotes_with_no_symbols_does_not_call_the_api()
    {
        var handler = new FakeHttpMessageHandler(_ => throw new InvalidOperationException("Nie powinno być żądania."));
        Assert.Empty(await Create(handler).GetQuotesAsync([]));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Search_maps_quotes_and_skips_entries_without_symbol()
    {
        const string json = """
            {"quotes":[
              {"symbol":"PKN.WA","shortname":"ORLEN","longname":"Orlen S.A.","exchange":"WSE","quoteType":"EQUITY","exchDisp":"Warsaw"},
              {"symbol":"PKO.WA","shortname":"PKO BP","exchange":"WSE","quoteType":"EQUITY"},
              {"shortname":"bez symbolu"}
            ],"news":[]}
            """;
        var handler = new FakeHttpMessageHandler(_ => FakeHttpMessageHandler.Json(json));

        var results = await Create(handler).SearchAsync("orlen polska");

        Assert.Equal(2, results.Count);
        Assert.Equal("PKN.WA", results[0].Symbol);
        Assert.Equal("Orlen S.A.", results[0].Name);
        Assert.Equal("WSE", results[0].Exchange);
        Assert.Equal("EQUITY", results[0].Type);
        Assert.Equal("Warsaw", results[0].ExchangeDisplay);
        Assert.Equal("PKO BP", results[1].Name);
        Assert.Null(results[1].ExchangeDisplay);
        Assert.Contains("q=orlen%20polska", Assert.Single(handler.Requests).Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetHistory_returns_empty_list_for_unknown_symbol_and_parses_chart_otherwise()
    {
        var chart = $$$"""
            {"chart":{"result":[{"meta":{"currency":"PLN","symbol":"PKN.WA","gmtoffset":7200},
              "timestamp":[{{{Unix(2025, 10, 13, 7, 0)}}},{{{Unix(2025, 10, 14, 7, 0)}}}],
              "indicators":{"quote":[{"close":[63.5,64.12]}]}}],"error":null}}
            """;
        var handler = new FakeHttpMessageHandler(r => r.RequestUri!.AbsolutePath.EndsWith("/PKN.WA", StringComparison.Ordinal)
            ? FakeHttpMessageHandler.Json(chart)
            : FakeHttpMessageHandler.Status(HttpStatusCode.NotFound));
        var provider = Create(handler);

        Assert.Empty(await provider.GetHistoryAsync("NOPE.WA", new DateOnly(2025, 10, 1), new DateOnly(2025, 10, 14)));
        var bars = await provider.GetHistoryAsync("PKN.WA", new DateOnly(2025, 10, 13), new DateOnly(2025, 10, 14));
        Assert.Equal([63.5m, 64.12m], bars.Select(b => b.Close));
        Assert.Contains("events=split", handler.Requests[^1].Query, StringComparison.Ordinal);
        Assert.Contains($"period1={Unix(2025, 10, 13, 0, 0)}", handler.Requests[^1].Query, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseCalendar_extracts_analyst_targets_and_converts_pence_to_major_currency()
    {
        var usd = Json("""
            {
              "summaryDetail": { "currency": "USD", "dividendRate": { "raw": 1.0 } },
              "financialData": {
                "targetLowPrice": { "raw": 190.5 },
                "targetMeanPrice": { "raw": 245.25 },
                "targetHighPrice": { "raw": 290.0 },
                "numberOfAnalystOpinions": { "raw": 32 }
              }
            }
            """);
        var evUsd = YahooCorporateCalendarProvider.ParseCalendar(usd);
        Assert.True(evUsd.HasAnalystTarget);
        Assert.Equal((190.5m, 245.25m, 290.0m, 32, 1.0m),
            (evUsd.AnalystTargetLow, evUsd.AnalystTargetMean, evUsd.AnalystTargetHigh, evUsd.AnalystCount, evUsd.DividendRate));

        // Spółka z Londynu w pensach (GBp) - cele analityków i dywidenda przeliczane na GBP (÷ 100).
        var gbp = Json("""
            {
              "summaryDetail": { "currency": "GBp", "dividendRate": { "raw": 153.4 } },
              "financialData": {
                "targetLowPrice": { "raw": 2500.0 },
                "targetMeanPrice": { "raw": 3100.0 },
                "targetHighPrice": { "raw": 3600.0 },
                "numberOfAnalystOpinions": { "raw": 11 }
              }
            }
            """);
        var evGbp = YahooCorporateCalendarProvider.ParseCalendar(gbp);
        Assert.Equal((25m, 31m, 36m, 11, 1.534m),
            (evGbp.AnalystTargetLow, evGbp.AnalystTargetMean, evGbp.AnalystTargetHigh, evGbp.AnalystCount, evGbp.DividendRate));
    }
}
