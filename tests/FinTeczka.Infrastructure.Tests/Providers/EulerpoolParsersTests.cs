using System.Text;
using System.Text.Json;
using FinTeczka.Infrastructure.MarketData.Eulerpool;

namespace FinTeczka.Infrastructure.Tests.Providers;

/// <summary>Odczyt odpowiedzi Eulerpool jako zapasowego źródła po Yahoo - na zmyślonych próbkach w układzie odpowiedzi API.</summary>
public class EulerpoolParsersTests
{
    [Fact]
    public void Service_wide_failures_stop_the_pass_and_a_failure_of_one_instrument_does_not()
    {
        Assert.True(EulerpoolMarketData.IsServiceDown(new HttpRequestException("brak połączenia")));
        Assert.True(EulerpoolMarketData.IsServiceDown(new TaskCanceledException("przekroczony czas")));
        Assert.True(EulerpoolMarketData.IsServiceDown(new HttpRequestException("429", null, System.Net.HttpStatusCode.TooManyRequests)));
        Assert.True(EulerpoolMarketData.IsServiceDown(new HttpRequestException("503", null, System.Net.HttpStatusCode.ServiceUnavailable)));
        Assert.False(EulerpoolMarketData.IsServiceDown(new HttpRequestException("500", null, System.Net.HttpStatusCode.InternalServerError))); // jeden ISIN
        Assert.False(EulerpoolMarketData.IsServiceDown(new System.Text.Json.JsonException()));
    }

    private static byte[] Utf8(string json) => Encoding.UTF8.GetBytes(json);

    /// <summary>Spółka notowana w Warszawie (PLN), we Frankfurcie i na XETRA (EUR); czasy w sekundach od 1970.</summary>
    private static readonly byte[] Listings = Utf8("""
        {"primary": "Warsaw", "exchanges": [
          {"exchange": "Frankfurt", "currency": "EUR", "bid": 20.10, "ask": 20.30, "timestamp": 1794585000},
          {"exchange": "XETRA", "currency": "EUR", "bid": 20.40, "ask": null, "timestamp": 1794584000},
          {"exchange": "Warsaw", "currency": "PLN", "bid": 86.4, "ask": 86.4, "timestamp": 1794585789}
        ]}
        """);

    [Fact]
    public void Listing_is_picked_in_the_instrument_currency_preferably_from_the_exchange_of_its_symbol()
    {
        var warsaw = EulerpoolMarketData.PickListing(Listings, "ALF.WA", "PLN");
        Assert.Equal(("ALF.WA", 86.4m, "PLN", "Warsaw"), (warsaw!.Symbol, warsaw.Price, warsaw.Currency, warsaw.Exchange));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1794585789).UtcDateTime, warsaw.MarketTimeUtc);

        // W EUR dwie giełdy: symbol .DE wskazuje XETRA (tylko cena kupna), .F - Frankfurt (środek między kupnem a sprzedażą).
        Assert.Equal((20.40m, "XETRA"), (EulerpoolMarketData.PickListing(Listings, "ALF.DE", "EUR")!.Price, EulerpoolMarketData.PickListing(Listings, "ALF.DE", "EUR")!.Exchange));
        Assert.Equal((20.20m, "Frankfurt"), (EulerpoolMarketData.PickListing(Listings, "ALF.F", "EUR")!.Price, EulerpoolMarketData.PickListing(Listings, "ALF.F", "EUR")!.Exchange));
        // Symbol bez giełdy w tej walucie - najświeższe notowanie; waluta, w której nikt nie notuje - brak (bez przeliczania).
        Assert.Equal("Frankfurt", EulerpoolMarketData.PickListing(Listings, "ALF.MI", "EUR")!.Exchange);
        Assert.Null(EulerpoolMarketData.PickListing(Listings, "ALF", "USD"));
        Assert.Throws<JsonException>(() => EulerpoolMarketData.PickListing(Utf8("""{"error": "x"}"""), "ALF.WA", "PLN"));
    }

    [Fact]
    public void London_listing_marked_as_pence_gets_its_unit_from_the_last_price_and_amounts_of_a_pound_profile_are_taken_as_they_are()
    {
        // Opis.txt pkt 84, pomiary 18.11.2026 (kształt odpowiedzi Eulerpool): Londyn oznaczony „GBX”, a cena w funtach (28,62), w innych
        // końcówkach pensy przy „GBP” - jednostkę rozstrzyga ostatni znany kurs; bez niego walor w funtach nie dostaje kursu z tej listy.
        var imb = Utf8("""
            {"primary": "London", "exchanges": [
              {"exchange": "Frankfurt", "currency": "EUR", "bid": 35.31, "ask": 35.31, "timestamp": 1795016000},
              {"exchange": "London", "currency": "GBX", "bid": 28.62, "ask": 28.62, "timestamp": 1795016400},
              {"exchange": "NASDAQ", "currency": "USD", "bid": 39.2, "ask": 39.2, "timestamp": 1794930000}
            ]}
            """);
        Assert.Null(EulerpoolMarketData.PickListing(imb, "IMB.L", "GBP"));
        var london = EulerpoolMarketData.PickListing(imb, "IMB.L", "GBP", 28.79m);
        Assert.Equal((28.62m, "GBP", "London"), (london!.Price, london.Currency, london.Exchange));
        Assert.Equal(35.31m, EulerpoolMarketData.PickListing(imb, "IMB.F", "EUR")!.Price);
        var pence = Utf8("""
            {"exchanges": [{"exchange": "London", "currency": "GBp", "bid": 2862, "ask": 2862, "timestamp": 1795016400}]}
            """);
        Assert.Equal(28.62m, EulerpoolMarketData.PickListing(pence, "IMB.L", "GBP", 28.79m)!.Price);
        Assert.Null(EulerpoolMarketData.PickListing(pence, "IMB.L", "GBP"));
        Assert.Null(EulerpoolMarketData.PickListing(pence, "IMB.L", "GBP", 15m)); // ani kwota, ani kwota / 100 nie pasuje
        // Rano 18.11 ta sama lista podała pensy oznaczone „GBP” - też przez kurs odniesienia, bez niego brak kursu.
        var poundsLabelled = Utf8("""
            {"exchanges": [{"exchange": "London", "currency": "GBP", "bid": 2865, "ask": 2865, "timestamp": 1794996691}]}
            """);
        Assert.Equal(28.65m, EulerpoolMarketData.PickListing(poundsLabelled, "IMB.L", "GBP", 28.71m)!.Price);
        Assert.Null(EulerpoolMarketData.PickListing(poundsLabelled, "IMB.L", "GBP"));

        Assert.Equal(1.1415m, EulerpoolMarketData.MinorUnitPrice(1.1415m, 100m, 1.14m));
        Assert.Equal(1.1415m, EulerpoolMarketData.MinorUnitPrice(114.15m, 100m, 1.14m));
        Assert.Null(EulerpoolMarketData.MinorUnitPrice(114.15m, 100m, null));

        // Kwoty po ISIN (zamknięcia, dywidendy) bez waluty: profil „GBP” - w funtach jak walor; profil w pensach albo w walucie raportów
        // (Vodafone: „EUR”) - nie dla waloru w funtach.
        static Domain.Instruments.Instrument Stock(string currency) => new() { QuoteSymbol = "IMB.L", Currency = currency, Type = Domain.Instruments.InstrumentType.Stock };
        Assert.True(EulerpoolMarketData.ProfileMatches(new EulerpoolMarketData.CompanyProfile(null, null, "GBP"), Stock("GBP")));
        Assert.False(EulerpoolMarketData.ProfileMatches(new EulerpoolMarketData.CompanyProfile(null, null, "GBp"), Stock("GBP")));
        Assert.False(EulerpoolMarketData.ProfileMatches(new EulerpoolMarketData.CompanyProfile(null, null, "EUR"), Stock("GBP")));
        Assert.False(EulerpoolMarketData.ProfileMatches(null, Stock("GBP")));
        var events = EulerpoolMarketData.ParseEvents(null, Utf8("""[{"payDate": "2025-12-31", "period": "2025-11-27", "dividend": 0.4008}]"""),
            new DateOnly(2026, 11, 18));
        Assert.Equal(0.4008m, events!.Dividends.Single().Amount);
    }

    [Fact]
    public void Stock_and_etf_histories_give_one_close_per_day()
    {
        // Akcja: na początku zakresu kilka punktów z jednego dnia - zamknięciem jest ostatni.
        var stock = EulerpoolMarketData.ParseStockHistory(Utf8("""
            [{"timestamp": 1762549200000, "price": 100.5}, {"timestamp": 1762552800000, "price": 101.0},
             {"timestamp": 1762785000000, "price": 102.25}, {"timestamp": 1762871400000, "price": null}]
            """));
        Assert.Equal([(new DateOnly(2025, 11, 7), 101.0m), (new DateOnly(2025, 11, 10), 102.25m)], stock.Select(b => (b.Date, b.Close)));
        Assert.All(stock, b => Assert.Null(b.Open)); // same zamknięcia

        var etf = EulerpoolMarketData.ParseEtfHistory(Utf8("[[1793865600000, 44.5], [1793952000000, 44.8], [1794038400000]]"));
        Assert.Equal([(new DateOnly(2026, 11, 5), 44.5m), (new DateOnly(2026, 11, 6), 44.8m)], etf.Select(b => (b.Date, b.Close)));
        Assert.Throws<JsonException>(() => EulerpoolMarketData.ParseEtfHistory(Utf8("""{"error": "x"}""")));
    }

    [Fact]
    public void Etf_main_symbol_company_profile_and_splits_are_read()
    {
        Assert.Equal("ALFA.DE", EulerpoolMarketData.EtfSymbol(Utf8("""{"isin": "IE0000000001", "symbol": "ALFA.DE", "name": "Alfa Świat UCITS ETF"}""")));
        Assert.Null(EulerpoolMarketData.EtfSymbol(Utf8("""{"isin": "IE0000000001"}""")));

        Assert.Equal(new EulerpoolMarketData.CompanyProfile("Communication Services", "Entertainment", "PLN"),
            EulerpoolMarketData.ParseProfile(Utf8("""{"isin": "PL0000000001", "name": "Alfa SA", "currency": "PLN", "sector": "Communication Services", "industry": "Entertainment"}""")));
        Assert.Null(EulerpoolMarketData.ParseProfile(Utf8("""{"isin": "PL0000000001"}""")));

        var splits = EulerpoolMarketData.ParseSplits(Utf8("""
            [{"symbol": "ALF", "date": "2020-08-31", "fromFactor": 1, "toFactor": 4}, {"symbol": "ALF", "date": "2005-02-28", "fromFactor": 1, "toFactor": 2},
             {"symbol": "ALF", "date": "2010-01-04", "fromFactor": 10, "toFactor": 1}, {"symbol": "ALF", "date": "2011-01-03", "fromFactor": 1, "toFactor": 1}]
            """));
        Assert.Equal([(new DateOnly(2005, 2, 28), 2m), (new DateOnly(2010, 1, 4), 0.1m), (new DateOnly(2020, 8, 31), 4m)], splits.Select(s => (s.Date, s.Ratio)));
    }

    [Fact]
    public void Crypto_symbol_gives_the_coin_and_the_currency_and_btc_rates_and_the_last_tick_are_read()
    {
        static Domain.Instruments.Instrument Coin(string symbol, string currency, Domain.Instruments.InstrumentType type = Domain.Instruments.InstrumentType.Crypto) =>
            new() { QuoteSymbol = symbol, Currency = currency, Type = type };

        Assert.Equal(("BTC", "EUR"), EulerpoolMarketData.CryptoPair(Coin("btc-eur", "EUR")));
        Assert.Equal(("ETH", "USD"), EulerpoolMarketData.CryptoPair(Coin("ETH-USDT", "USD")));
        Assert.Null(EulerpoolMarketData.CryptoPair(Coin("BTC-USD", "EUR"))); // waluta symbolu inna niż waloru
        Assert.Null(EulerpoolMarketData.CryptoPair(Coin("BTCUSD", "USD")));
        Assert.Null(EulerpoolMarketData.CryptoPair(Coin("ALF-USD", "USD", Domain.Instruments.InstrumentType.Stock)));

        var rates = EulerpoolMarketData.ParseBtcRates(Utf8("""
            [{"currency": "eur", "name": "Euro", "unit": "€", "type": "fiat", "rate": 59400}, {"currency": "usd", "rate": 66000},
             {"currency": "eth", "rate": 34.5, "type": "crypto"}, {"currency": "xx", "rate": 1}]
            """));
        Assert.Equal([("EUR", 59400m), ("USD", 66000m), ("ETH", 34.5m)], rates.Select(r => (r.Key, r.Value)));
        Assert.Equal(66000m, EulerpoolMarketData.ParseBtcRates(Utf8("""{"rates": [{"currency": "usd", "rate": 66000}]}"""))["USD"]);
        Assert.Throws<JsonException>(() => EulerpoolMarketData.ParseBtcRates(Utf8("""{"error": "x"}""")));

        var tick = EulerpoolMarketData.LastTick(Utf8("""
            [{"timestamp": 1794664140000, "price": 66756.9, "volume": 3.1e10}, {"timestamp": 1794660600000, "price": 67200.8}, {"timestamp": 1794664200000, "price": null}]
            """));
        Assert.Equal((DateTimeOffset.FromUnixTimeMilliseconds(1794664140000).UtcDateTime, 66756.9m), tick);
        Assert.Null(EulerpoolMarketData.LastTick(Utf8("[]")));
    }

    [Fact]
    public void Fundamentals_give_reported_quarters_in_full_units_shares_and_the_consensus_without_estimated_rows()
    {
        var quarterly = Utf8("""
            [{"ticker": "ALF.WA", "period": "2026-06-30", "revenue": 240.5, "earnings_ps": 1.41, "shares": 99.8, "quarter_period": "Q2"},
             {"ticker": "ALF.WA", "period": "2026-03-31", "revenue": 191, "earnings_ps": 1.05, "shares": 99.8},
             {"ticker": "ALF.WA", "period": "2026-09-30", "revenue": null, "earnings_ps": null, "shares": 0},
             {"ticker": "ALF.WA", "period": "2026-12-31e", "revenue": 267.65, "earnings_ps": 1.06, "shares": 99.8},
             {"ticker": "ALF.WA", "period": "2027-12-31e", "revenue": 2222, "earnings_ps": 8.36, "shares": 99.8}]
            """);
        var estimates = Utf8("""
            [{"period": "2026-12-31", "revenueEstimate": 895395600, "epsEstimate": 4.5333, "epsAnalysts": 8, "ebitAnalysts": "12", "quarter": null, "year": 2026},
             {"period": "2027-12-31", "revenueEstimate": 1454453900, "epsEstimate": 8.0708, "epsAnalysts": 7, "quarter": null, "year": 2027},
             {"period": "2026-12-31", "revenueEstimate": 217528400, "epsEstimate": 1, "epsAnalysts": 5, "quarter": 4, "year": 2026}]
            """);

        var data = EulerpoolMarketData.ParseFundamentals(quarterly, estimates, "pln");

        Assert.NotNull(data);
        Assert.Equal("PLN", data.Currency);
        // Kwartały od najstarszego, przychód z milionów; wiersze prognoz („e”) i kwartał bez danych pominięte.
        Assert.Equal([(new DateOnly(2026, 3, 31), 1.05m, 191_000_000m), (new DateOnly(2026, 6, 30), 1.41m, 240_500_000m)],
            data.Quarters.Select(q => (q.FiscalEnd, q.Eps!.Value, q.Revenue!.Value)));
        Assert.Equal([99_800_000m, 99_800_000m], data.Shares.Select(s => s.Diluted));
        Assert.Equal([(new DateOnly(2026, 12, 31), true, 4.5333m, 8), (new DateOnly(2026, 12, 31), false, 1m, 5), (new DateOnly(2027, 12, 31), true, 8.0708m, 7)],
            data.Estimates.Select(e => (e.FiscalEnd, e.FiscalYear, e.Eps!.Value, e.EpsAnalysts!.Value)).OrderBy(e => e.FiscalEnd).ThenBy(e => !e.FiscalYear));
        Assert.Null(EulerpoolMarketData.ParseFundamentals(Utf8("""[{"period": "2026-12-31e", "earnings_ps": 1}]"""), null, "PLN"));
    }

    [Fact]
    public void Analyst_target_consensus_is_the_mean_or_else_the_median_with_its_date()
    {
        var target = EulerpoolMarketData.ParseAnalystTarget(Utf8("""
            {"latest": {"date": "2026-08-19", "target_high": 400, "target_low": 245, "target_consensus": 340.72, "target_median": 360},
             "history": [{"date": "2026-08-01", "target_consensus": 340.53},
                         {"date": "2026-08-08", "target_consensus": 341, "target_low": 250, "target_high": 395}]}
            """));
        Assert.NotNull(target);
        Assert.Equal((340.72m, new DateOnly(2026, 8, 19), 245m, 400m), (target.Price, target.AsOf, target.Low, target.High));
        // W historii także najniższa i najwyższa cena docelowa, gdy wpis je ma (do linii min i maks konsensusu na wykresie waloru).
        Assert.Equal([new Domain.Market.AnalystTargetHistoryPoint(new DateOnly(2026, 8, 1), 340.53m),
            new Domain.Market.AnalystTargetHistoryPoint(new DateOnly(2026, 8, 8), 341m, 250m, 395m)], target.History);
        Assert.Equal(360m, EulerpoolMarketData.ParseAnalystTarget(Utf8("""{"latest": {"date": "2026-08-19", "target_median": 360}}"""))!.Price);
        Assert.Null(EulerpoolMarketData.ParseAnalystTarget(Utf8("""{"error": "No price target consensus found"}""")));
    }

    [Fact]
    public void Events_give_the_next_earnings_with_estimates_and_dividends_of_recent_years()
    {
        var today = new DateOnly(2026, 11, 14);
        var earnings = Utf8("""
            [{"symbol": "ALF.WA", "date": "2026-09-02", "epsEstimate": 1.05, "epsActual": 1.41, "revenueEstimate": 198000000, "revenueActual": 240000000},
             {"symbol": "ALF.WA", "date": "2027-03-20", "epsEstimate": 1.2, "epsActual": null, "revenueEstimate": 230000000, "revenueActual": null},
             {"symbol": "ALF.WA", "date": "2026-11-24", "epsEstimate": 1, "epsActual": null, "revenueEstimate": 217000000, "revenueActual": null}]
            """);
        var dividends = Utf8("""
            [{"payDate": "2015-06-15", "period": "2015-05-29", "dividend": 0.05}, {"payDate": "2025-09-01", "period": "2025-08-13", "dividend": 6},
             {"payDate": null, "period": "2026-06-17", "dividend": 8}, {"payDate": "2024-08-30", "period": "2024-08-12", "dividend": 0}]
            """);

        var events = EulerpoolMarketData.ParseEvents(earnings, dividends, today);

        Assert.NotNull(events);
        Assert.Equal((new DateOnly(2026, 11, 24), 1m, 217000000m), (events.EarningsDate, events.EpsEstimate, events.RevenueEstimate));
        // Dywidendy z ostatnich 6 lat, od najstarszej; najnowsza (zapowiedziana, bez dnia wypłaty) jako najbliższa.
        Assert.Equal([(new DateOnly(2025, 8, 13), 6m), (new DateOnly(2026, 6, 17), 8m)], events.Dividends.Select(d => (d.ExDate, d.Amount)));
        Assert.Equal((new DateOnly(2026, 6, 17), (DateOnly?)null), (events.ExDividendDate, events.DividendPayDate));

        Assert.Null(EulerpoolMarketData.ParseEvents(null, null, today));
        Assert.Null(EulerpoolMarketData.ParseEvents(Utf8("""[{"date": "2026-09-02", "epsEstimate": 1}]"""), Utf8("[]"), today)); // same minione wyniki
    }
}
