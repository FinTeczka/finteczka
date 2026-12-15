using System.Net;
using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Market;
using FinTeczka.Infrastructure.MarketData;
using FinTeczka.Infrastructure.MarketData.Funds;
using FinTeczka.Infrastructure.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinTeczka.Infrastructure.Tests.Providers;

/// <summary>Źródła składu funduszy na zmyślonych odpowiedziach w układzie publicznych danych emitentów - bez połączeń sieciowych.</summary>
public class FundSourcesTests
{
    private static string Body(HttpRequestMessage request) => request.Content is null ? string.Empty : request.Content.ReadAsStringAsync().GetAwaiter().GetResult();

    private static HttpResponseMessage File(byte[] content) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };

    // --- Vanguard ---

    private static string VanguardHoldings(string? lastItemKey, params object[] items) => JsonSerializer.Serialize(new
    {
        data = new { borHoldings = new[] { new { holdings = new { items, totalHoldings = items.Length, lastItemKey } } } },
    });

    private static object VanguardItem(string? issuer, string description, string type, decimal percent, string? country = null, string? gics = null, string? icb = null,
        string? ticker = null) => new
    {
        issuerName = issuer, securityLongDescription = description, gicsSectorDescription = gics, icbSectorDescription = icb, marketValuePercentage = percent,
        ticker, securityType = type, effectiveDate = "2026-09-30", bloombergIsoCountry = country,
    };

    private static FakeHttpMessageHandler VanguardSite() => new(request =>
    {
        if (request.Method == HttpMethod.Get)
        {
            return FakeHttpMessageHandler.Html("<html><script id=\"serverApp-state\">{\"site-config\":{\"x\":\"y\",\"portIds\":\"11,22,E33\"}}</script></html>");
        }

        var body = Body(request);
        if (body.Contains("\"FundsQuery\"", StringComparison.Ordinal))
        {
            return FakeHttpMessageHandler.Json(JsonSerializer.Serialize(new
            {
                data = new
                {
                    funds = new object[]
                    {
                        new { portId = "11", profile = new { fundFullName = "Vanguard Mieszany UCITS ETF (EUR) Accumulating", identifiers = new[] { new { altIdValue = "IE00AAAAAAA1" } } } },
                        new { portId = "22", profile = new { fundFullName = "Vanguard Akcje Świata UCITS ETF (USD) Accumulating", identifiers = new[] { new { altIdValue = "IE00BBBBBBB2" } } } },
                        new { portId = "E33", profile = new { fundFullName = "Vanguard Obligacje UCITS ETF (EUR) Hedged Accumulating", identifiers = new[] { new { altIdValue = "IE00CCCCCCC3" } } } },
                    },
                },
            }));
        }

        if (body.Contains("[\"11\"]", StringComparison.Ordinal))
        {
            return FakeHttpMessageHandler.Json(VanguardHoldings(null,
                VanguardItem("Vanguard Akcje Świata UCITS ETF", "Vanguard Akcje Świata", "EQ.ETF", 60m, "GB"),
                VanguardItem("Vanguard Obligacje UCITS ETF", "Vanguard Obligacje", "EQ.ETF", 39m, "DE"),
                VanguardItem(null, "Euro", "CRNY", 1m),
                VanguardItem(null, "KONTRAKT1", "CT.SPOT", 0.5m),
                VanguardItem(null, "KONTRAKT1", "CT.SPOT", -0.5m)));
        }

        if (body.Contains("[\"22\"]", StringComparison.Ordinal))
        {
            // Druga strona tylko wtedy, gdy klucz pierwszej wrócił w niezmienionej postaci.
            return body.Contains("\"lastItemKey\":\"{\\u0022k\\u0022:1}\"", StringComparison.Ordinal) || body.Contains("\"lastItemKey\":\"{\\\"k\\\":1}\"", StringComparison.Ordinal)
                ? FakeHttpMessageHandler.Json(VanguardHoldings(null, VanguardItem("Beta AG", "Beta", "EQ.STOCK", 30m, "DE", icb: "Financials", ticker: "BET")))
                : FakeHttpMessageHandler.Json(VanguardHoldings("{\"k\":1}", VanguardItem("Alfa Inc", "Alfa", "EQ.STOCK", 70m, "US", gics: "Information Technology", ticker: "ALF")));
        }

        return FakeHttpMessageHandler.Json(VanguardHoldings(null,
            VanguardItem("Republika Francuska", "OAT 2030", "FI.NONUS_GOV", 100m, "FR"),
            VanguardItem(null, "USD/EUR FWD", "CT.FOREX", 50m)));
    });

    [Fact]
    public async Task Vanguard_fund_of_funds_is_unfolded_into_the_holdings_of_its_inner_funds()
    {
        var site = VanguardSite();
        var source = new VanguardFundSource(site.CreateClient(), new FundSourceCache());

        var holdings = await source.GetAsync("IE00AAAAAAA1");

        Assert.NotNull(holdings);
        Assert.Equal(("Vanguard", new DateOnly(2026, 9, 30)), (holdings.Source, holdings.AsOf));
        // 60% × (70% Alfa, 30% Beta - z drugiej strony pozycji), 39% × obligacja, 1% gotówki; kontrakty walutowe nie są pozycjami.
        Assert.Equal(
            [("Alfa Inc", 0.42m, "US", "Technologia", FundAssetClass.Stock), ("Beta AG", 0.18m, "DE", "Finanse", FundAssetClass.Stock),
                ("Republika Francuska", 0.39m, "FR", null, FundAssetClass.Bond), ("Euro", 0.01m, null, null, FundAssetClass.Cash)],
            holdings.Items.Select(h => (h.Name, h.Weight, h.Country, h.Sector, h.Class)));
        Assert.Equal("ALF", holdings.Items[0].Ticker);

        // Spis funduszy i pozycje funduszy składowych zostają w pamięci - inny fundusz z tym samym składnikiem pyta tylko o resztę.
        var before = site.Requests.Count;
        Assert.Equal(["Alfa Inc", "Beta AG"], (await source.GetAsync("IE00BBBBBBB2"))!.Items.Select(h => h.Name));
        Assert.Equal(before, site.Requests.Count);
        Assert.Null(await source.GetAsync("IE00ZZZZZZZ9")); // funduszu o takim ISIN emitent nie ma
        Assert.Equal(before, site.Requests.Count);

        // Walor bez ISIN: fundusz o tej nazwie, bez względu na klasę udziałów w nazwie.
        Assert.Equal(["Alfa Inc", "Beta AG"], (await source.GetByNameAsync("Vanguard Akcje Świata UCITS ETF (Acc)"))!.Items.Select(h => h.Name));
        Assert.Equal(4, (await source.GetByNameAsync("VANGUARD MIESZANY UCITS ETF EUR Dist"))!.Items.Count);
        Assert.Null(await source.GetByNameAsync("Vanguard Akcje Świata Małe Spółki UCITS ETF"));
    }

    [Theory]
    [InlineData("iShares Core S&P 500 UCITS ETF USD (Acc)", "ISHARES CORE S P 500 UCITS ETF")]
    [InlineData("iShares Core S&P 500 UCITS ETF", "ISHARES CORE S P 500 UCITS ETF")]
    [InlineData("State Street® SPDR® S&P® 500 UCITS ETF (Dist)", "SPDR S P 500 UCITS ETF")]
    [InlineData("SPDR S&P 500 UCITS ETF", "SPDR S P 500 UCITS ETF")]
    [InlineData("Vanguard LifeStrategy 80% Equity UCITS ETF (EUR) Accumulating", "VANGUARD LIFESTRATEGY 80% EQUITY UCITS ETF")]
    [InlineData("Vanguard LifeStrategy 60% Equity UCITS ETF (EUR) A", "VANGUARD LIFESTRATEGY 60% EQUITY UCITS ETF")]
    [InlineData("Fundusz indeksowy bez skrótu", "FUNDUSZ INDEKSOWY BEZ SKRÓTU")]
    public void Fund_name_is_compared_without_the_share_class_and_trade_marks(string name, string expected) =>
        Assert.Equal(expected, FundNames.Base(name));

    [Fact]
    public void Vanguard_page_without_the_fund_list_and_an_answer_with_errors_are_reported()
    {
        Assert.Throws<InvalidDataException>(() => VanguardFundSource.ParsePortIds("<html>przebudowana strona</html>"));
        Assert.Equal(["9104", "E001"], VanguardFundSource.ParsePortIds("x &q;portIds&q;:&q;9104,E001&q; y"));
        using var empty = JsonDocument.Parse("{\"data\":{\"funds\":[]}}");
        Assert.Throws<InvalidDataException>(() => VanguardFundSource.ParseFunds(empty.RootElement));
        using var broken = JsonDocument.Parse("{\"data\":{}}");
        Assert.Throws<InvalidDataException>(() => VanguardFundSource.ParseHoldings(broken.RootElement));
    }

    // --- iShares ---

    [Fact]
    public async Task IShares_holdings_come_from_columns_of_the_product_page_data()
    {
        var site = new FakeHttpMessageHandler(request => request.RequestUri!.AbsolutePath.Contains("product-screener", StringComparison.Ordinal)
            ? FakeHttpMessageHandler.Json("""
                {"251": {"isin": "IE00AAAAAAA1", "fundName": "iShares Świat UCITS ETF", "portfolioId": 251},
                 "777": {"r": {"isin": "IE00BBBBBBB2", "fundName": "iShares Obligacje"}, "d": {}}}
                """)
            : request.RequestUri.Query.Contains("portfolioId=251", StringComparison.Ordinal)
                ? FakeHttpMessageHandler.Json("""
                    {"componentsByNameMap": {"holdings": {"containersByNameMap": {"all": {"dataPointsByNameMap": {
                      "asOfDate": {"value": 20261111},
                      "issueName": {"value": ["ALFA", "BETA", "USD CASH", "EUR/USD", "INDEKS GRU26"]},
                      "isin": {"value": ["US0000000001", "DE0000000002", "-", "-", "-"]},
                      "ticker": {"value": ["ALF", "BET", "USD", "EUR", "IDX"]},
                      "holdingPercent": {"value": [60.5, 38.5, 1.0, 12.0, 0.4]},
                      "countryOfRisk": {"value": ["United States", "Germany", "United States", "-", "-"]},
                      "sectorName": {"value": ["Information Technology", "Health Care", "Cash and/or Derivatives", "Cash and/or Derivatives", "Cash and/or Derivatives"]},
                      "assetClass": {"value": ["Equity", "Equity", "Cash", "FX", "Futures"]}
                    }}}}}}
                    """)
                : FakeHttpMessageHandler.Status(HttpStatusCode.NotFound));
        var source = new ISharesFundSource(site.CreateClient(), new FundSourceCache());

        var holdings = await source.GetAsync("IE00AAAAAAA1");

        Assert.NotNull(holdings);
        Assert.Equal(("iShares", new DateOnly(2026, 11, 11)), (holdings.Source, holdings.AsOf));
        Assert.Equal(
            [("ALFA", 0.605m, "US0000000001", "US", "Technologia", FundAssetClass.Stock), ("BETA", 0.385m, "DE0000000002", "DE", "Ochrona zdrowia", FundAssetClass.Stock),
                ("USD CASH", 0.01m, null, "US", null, FundAssetClass.Cash)],
            holdings.Items.Select(h => (h.Name, h.Weight, h.Isin, h.Country, h.Sector, h.Class)));
        Assert.Null(await source.GetAsync("IE00BBBBBBB2")); // jest w spisie (identyfikator z klucza wpisu), ale strona produktu nie odpowiada
        Assert.Null(await source.GetAsync("IE00ZZZZZZZ9"));
        Assert.Equal(3, (await source.GetByNameAsync("iShares Świat UCITS ETF USD (Acc)"))!.Items.Count); // walor bez ISIN - po nazwie
        Assert.Null(await source.GetByNameAsync("iShares Księżyc"));
        Assert.Equal(1, site.Requests.Count(r => r.AbsolutePath.Contains("product-screener", StringComparison.Ordinal))); // spis pobrany raz
    }

    // --- Amundi ---

    [Fact]
    public async Task Amundi_holdings_are_asked_by_isin_and_an_unknown_fund_gives_nothing()
    {
        var site = new FakeHttpMessageHandler(request => Body(request).Contains("LU0000000001", StringComparison.Ordinal)
            ? FakeHttpMessageHandler.Json("""
                {"products": [{"productId": "LU0000000001", "composition": {"totalNumberOfInstruments": 3, "compositionData": [
                  {"compositionCharacteristics": {"date": "2026-11-10", "name": "ALFA SA", "weight": 0.7, "type": "EQUITY_ORDINARY", "sector": "Industrials", "isin": "FR0000000001", "countryOfRisk": "France"}},
                  {"compositionCharacteristics": {"date": "2026-11-09", "name": "OBLIGACJA", "weight": 0.25, "type": "BOND", "isin": "IT0000000002", "countryOfRisk": "Italy"}},
                  {"compositionCharacteristics": {"date": "2026-11-10", "name": "KONTRAKT", "weight": 0.05, "type": "FUTURE"}}
                ]}}]}
                """)
            : FakeHttpMessageHandler.Json("{\"products\": []}"));
        var source = new AmundiFundSource(site.CreateClient());

        var holdings = await source.GetAsync("LU0000000001");

        Assert.NotNull(holdings);
        Assert.Equal(new DateOnly(2026, 11, 10), holdings.AsOf); // najpóźniejszy dzień z wierszy
        Assert.Equal(
            [("ALFA SA", 0.7m, "FR", "Przemysł", FundAssetClass.Stock), ("OBLIGACJA", 0.25m, "IT", null, FundAssetClass.Bond)],
            holdings.Items.Select(h => (h.Name, h.Weight, h.Country, h.Sector, h.Class)));
        Assert.Null(await source.GetAsync("LU0000000009"));
    }

    // --- Xtrackers ---

    [Fact]
    public async Task Xtrackers_sheet_is_read_by_column_names_and_the_sheet_name_is_the_day_of_the_holdings()
    {
        // Jak w arkuszu emitenta: zastrzeżenie, nagłówki od drugiej kolumny, numer pozycji w pierwszej.
        var workbook = XlsxBuilder.Build(("2026-11-12", [
            ["Informacje w tym dokumencie pochodzą ze źródeł uznanych za wiarygodne…"],
            [null, "Name", "ISIN", "Country", "Currency", "Exchange", "Type of Security", "Rating", "Primary Listing", "Industry Classification", "Weighting"],
            [1, "ALFA", "US0000000001", "United States", "USD", "NASDAQ", "Equities", "Aa1", "-", "Information Technology", 0.6m],
            [2, "BETA ADR", "US0000000002", "Taiwan", "USD", "NYSE", "Depository Receipts", "-", "-", "Financials", 0.3m],
            [3, "USD", "___CASH", "United States", "USD", "-", "Cash", "-", "-", "unknown", 0.09m],
            [4, "INDEKS GRU26", "___FUT", "Germany", "USD", "-", "Future", "-", "-", "unknown", 0.01m],
            [5, "SPÓŁKA BEZ WYCENY", "GB0000000003", "United Kingdom", "GBP", "-", "Equities", "-", "-", "Health Care", "N/A"],
        ]));
        var site = new FakeHttpMessageHandler(request => request.RequestUri!.AbsolutePath.Contains("IE00AAAAAAA1", StringComparison.Ordinal)
            ? File(workbook)
            : FakeHttpMessageHandler.Html("<html>Product not found</html>"));
        var source = new XtrackersFundSource(site.CreateClient());

        var holdings = await source.GetAsync("IE00AAAAAAA1");

        Assert.NotNull(holdings);
        Assert.Equal(("Xtrackers", new DateOnly(2026, 11, 12)), (holdings.Source, holdings.AsOf));
        Assert.Equal(
            [("ALFA", 0.6m, "US0000000001", "US", "Technologia", FundAssetClass.Stock), ("BETA ADR", 0.3m, "US0000000002", "TW", "Finanse", FundAssetClass.Stock),
                ("USD", 0.09m, null, "US", null, FundAssetClass.Cash)],
            holdings.Items.Select(h => (h.Name, h.Weight, h.Isin, h.Country, h.Sector, h.Class)));
        Assert.Null(await source.GetAsync("IE00ZZZZZZZ9")); // zamiast arkusza strona z komunikatem
    }

    // --- SPDR ---

    [Fact]
    public async Task Spdr_fund_is_found_by_the_isin_in_its_document_links_and_the_daily_sheet_gives_the_holdings()
    {
        var workbook = XlsxBuilder.Build(("holdings", [
            ["Fund Name:", "SPDR Akcje UCITS ETF"],
            ["ISIN:", "IE00AAAAAAA1"],
            ["Holdings As Of:", "11-Nov-2026"],
            [],
            ["ISIN", "SEDOL", "Security Name", "Currency", "Number of Shares", "Percent of Fund", "Trade Country Name", "Local Price", "Sector Classification"],
            ["US0000000001", "1", "Alfa Inc.", "USD", 10m, 62.5m, "United States", 100m, "Information Technology"],
            ["JP0000000002", "2", "Beta KK", "JPY", 10m, 37m, "Japan", 100m, "Consumer Staples"],
            ["-", "-", "US Dollar", "USD", 1m, 0.5m, "-", 1m, "-"],
            ["Dane mają charakter informacyjny."],
        ]));
        var site = new FakeHttpMessageHandler(request => request.RequestUri!.AbsolutePath.Contains("fundfinder", StringComparison.Ordinal)
            ? FakeHttpMessageHandler.Json("""
                {"data": {"funds": {"etfs": {"datas": [
                  {"fundName": "SPDR Akcje UCITS ETF", "fundTicker": "ABC5 GY", "documentPdf": [{"docs": [{"path": "/library/kid?isin=IE00AAAAAAA1&lang=de"}]}]},
                  {"fundName": "Bez dokumentów", "fundTicker": "NIC GY", "documentPdf": []}
                ]}}}}
                """)
            : request.RequestUri.AbsolutePath.EndsWith("holdings-daily-emea-en-abc5-gy.xlsx", StringComparison.Ordinal)
                ? File(workbook)
                : FakeHttpMessageHandler.Status(HttpStatusCode.NotFound));
        var source = new SpdrFundSource(site.CreateClient(), new FundSourceCache());

        var holdings = await source.GetAsync("IE00AAAAAAA1");

        Assert.NotNull(holdings);
        Assert.Equal(("SPDR", new DateOnly(2026, 11, 11)), (holdings.Source, holdings.AsOf));
        Assert.Equal(
            [("Alfa Inc.", 0.625m, "US0000000001", "US", "Technologia", FundAssetClass.Stock),
                ("Beta KK", 0.37m, "JP0000000002", "JP", "Dobra konsumpcyjne podstawowe", FundAssetClass.Stock),
                ("US Dollar", 0.005m, null, null, null, FundAssetClass.Cash)],
            holdings.Items.Select(h => (h.Name, h.Weight, h.Isin, h.Country, h.Sector, h.Class)));
        Assert.Null(await source.GetAsync("IE00ZZZZZZZ9"));
        Assert.Equal(3, (await source.GetByNameAsync("State Street® SPDR® Akcje UCITS ETF (Dist)"))!.Items.Count); // walor bez ISIN - po nazwie
        Assert.Null(await source.GetByNameAsync("SPDR Obligacje UCITS ETF"));
        Assert.Equal("spy5-gy", SpdrFundSource.Slug(" SPY5 GY^ "));
    }

    // --- Dostawca nadrzędny ---

    private sealed class StubIssuer(string name, Dictionary<string, IssuerHoldings> funds) : IFundIssuerSource
    {
        public List<string> Asked { get; } = [];
        public string Name => name;
        public bool Matches(string fundName) => fundName.Contains(name, StringComparison.OrdinalIgnoreCase);

        public Task<IssuerHoldings?> GetAsync(string isin, CancellationToken ct = default)
        {
            Asked.Add(isin);
            return Task.FromResult(funds.GetValueOrDefault(isin));
        }

        /// <summary>Nazwa funduszu w spisie emitenta → jego ISIN.</summary>
        public Dictionary<string, string> Names { get; } = [];

        public Task<IssuerHoldings?> GetByNameAsync(string fundName, CancellationToken ct = default)
        {
            Asked.Add("nazwa: " + fundName);
            return Task.FromResult(Names.TryGetValue(FundNames.Base(fundName), out var isin) ? funds.GetValueOrDefault(isin) : null);
        }
    }

    private sealed class StubQuotes(FundProfile? breakdown) : ICorporateCalendarProvider
    {
        public List<string> Asked { get; } = [];
        public Task<CorporateEvents?> GetAsync(string quoteSymbol, CancellationToken ct = default) => Task.FromResult<CorporateEvents?>(null);

        public Task<FundProfile?> GetFundBreakdownAsync(string quoteSymbol, CancellationToken ct = default)
        {
            Asked.Add(quoteSymbol);
            return Task.FromResult(breakdown);
        }
    }

    private static readonly FundProfile QuoteBreakdown = new()
    {
        Source = "Yahoo", Sectors = new Dictionary<string, decimal> { ["Technologia"] = 0.6m, ["Finanse"] = 0.4m }, Top = [new FundPosition("Alfa", 0.1m)],
    };

    [Fact]
    public async Task Issuer_named_in_the_fund_name_is_asked_alone_and_an_unnamed_fund_goes_round_all_issuers()
    {
        var alfa = new StubIssuer("Alfa", new() { ["IE00AAAAAAA1"] = new("Alfa", new DateOnly(2026, 11, 10), [new FundPosition("Spółka", 1m) { Country = "US", Sector = "Finanse" }]) });
        var beta = new StubIssuer("Beta", new() { ["IE00BBBBBBB2"] = new("Beta", null, [new FundPosition("Inna", 1m) { Country = "JP", Sector = "Przemysł" }]) });
        var quotes = new StubQuotes(QuoteBreakdown);
        var provider = new FundProfileProvider([alfa, beta], quotes, NullLogger<FundProfileProvider>.Instance);

        var named = await provider.GetAsync(new FundQuery("IE00AAAAAAA1", "ALF.DE", "Alfa Świat UCITS ETF"));
        var unnamed = await provider.GetAsync(new FundQuery("IE00BBBBBBB2", "XYZ.DE", "Świat UCITS ETF"));

        Assert.Equal(("Alfa", new DateOnly(2026, 11, 10), 1m), (named!.Source, named.AsOf, named.Countries["US"]));
        Assert.Equal("Beta", unnamed!.Source);
        Assert.Equal(["IE00AAAAAAA1", "IE00BBBBBBB2"], alfa.Asked);
        Assert.Equal(["IE00BBBBBBB2"], beta.Asked);
        Assert.Empty(quotes.Asked); // skład od emitenta ma sektory - źródło notowań niepotrzebne
    }

    [Fact]
    public async Task Fund_unknown_to_issuers_synthetic_or_without_isin_gets_sectors_from_the_quote_source()
    {
        var alfa = new StubIssuer("Alfa", new() { ["IE00AAAAAAA1"] = new("Alfa", null, [new FundPosition("Koszyk zastępczy", 1m) { Country = "FR", Sector = "Przemysł" }]) });
        var provider = new FundProfileProvider([alfa], new StubQuotes(QuoteBreakdown), NullLogger<FundProfileProvider>.Instance);

        // Fundusz syntetyczny: lista pozycji emitenta to koszyk zastępczy, a nie to, w co fundusz inwestuje - emitent nie jest pytany.
        var synthetic = await provider.GetAsync(new FundQuery("IE00AAAAAAA1", "SWP.DE", "Alfa Świat Swap UCITS ETF"));
        var unknown = await provider.GetAsync(new FundQuery("PL0000000009", "ETF.WA", "Fundusz krajowy"));
        var noIsin = await provider.GetAsync(new FundQuery(null, "ETF2.WA", "Alfa bez ISIN"));

        Assert.All(new[] { synthetic, unknown, noIsin }, p => Assert.Equal(("Yahoo", false, 0.6m), (p!.Source, p.HasCountries, p.Sectors["Technologia"])));
        // Fundusz spoza emitentów pytany raz, po ISIN (nazwa nie wskazuje emitenta); walor bez ISIN - po nazwie u emitenta z nazwy.
        Assert.Equal(["PL0000000009", "nazwa: Alfa bez ISIN"], alfa.Asked);
        Assert.Null(await new FundProfileProvider([alfa], new StubQuotes(null), NullLogger<FundProfileProvider>.Instance)
            .GetAsync(new FundQuery("PL0000000009", "ETF.WA", "Fundusz krajowy")));
        Assert.True(FundProfileProvider.IsSynthetic("Xtrackers MSCI World Swap UCITS ETF 1C"));
        Assert.False(FundProfileProvider.IsSynthetic("Vanguard FTSE All-World UCITS ETF"));
    }

    [Fact]
    public async Task Fund_without_isin_or_with_an_isin_unknown_to_the_issuer_is_found_by_its_name()
    {
        var alfa = new StubIssuer("Alfa", new() { ["IE00AAAAAAA1"] = new("Alfa", null, [new FundPosition("Spółka", 1m) { Country = "US", Sector = "Finanse" }]) });
        alfa.Names["ALFA ŚWIAT UCITS ETF"] = "IE00AAAAAAA1";
        var beta = new StubIssuer("Beta", []);
        var provider = new FundProfileProvider([beta, alfa], new StubQuotes(null), NullLogger<FundProfileProvider>.Instance);

        var noIsin = await provider.GetAsync(new FundQuery(null, "ALF.DE", "Alfa Świat UCITS ETF USD (Acc)"));
        var otherClass = await provider.GetAsync(new FundQuery("IE00CCCCCCC3", "ALFD.DE", "Alfa Świat UCITS ETF EUR Hedged (Dist)"));
        var unnamed = await provider.GetAsync(new FundQuery(null, "XYZ.DE", "Świat UCITS ETF")); // nazwa nie wskazuje emitenta - nikt nie jest pytany

        Assert.Equal(("Alfa", 1m), (noIsin!.Source, noIsin.Countries["US"]));
        Assert.Equal("Alfa", otherClass!.Source);
        Assert.Null(unnamed);
        Assert.Equal(["nazwa: Alfa Świat UCITS ETF USD (Acc)", "IE00CCCCCCC3", "nazwa: Alfa Świat UCITS ETF EUR Hedged (Dist)"], alfa.Asked);
        Assert.Empty(beta.Asked);
    }

    [Fact]
    public async Task Fund_held_by_a_fund_is_unfolded_by_isin_and_sectors_missing_at_the_issuer_come_from_the_quote_source()
    {
        var issuer = new StubIssuer("Alfa", new()
        {
            ["IE00AAAAAAA1"] = new("Alfa", new DateOnly(2026, 11, 10),
            [
                new FundPosition("Alfa Akcje UCITS ETF", 0.8m) { Isin = "IE00BBBBBBB2", Class = FundAssetClass.Fund },
                new FundPosition("Fundusz obcy", 0.1m) { Isin = "LU0000000009", Class = FundAssetClass.Fund },
                new FundPosition("Gotówka", 0.1m) { Class = FundAssetClass.Cash },
            ]),
            ["IE00BBBBBBB2"] = new("Alfa", null, [new FundPosition("Spółka A", 0.5m) { Country = "US" }, new FundPosition("Spółka B", 0.5m) { Country = "JP" }]),
        });
        var provider = new FundProfileProvider([issuer], new StubQuotes(QuoteBreakdown), NullLogger<FundProfileProvider>.Instance);

        var profile = await provider.GetAsync(new FundQuery("IE00AAAAAAA1", "MIX.DE", "Alfa Mieszany UCITS ETF"));

        Assert.NotNull(profile);
        Assert.Equal([("US", 0.4m), ("JP", 0.4m)], profile.Countries.Select(c => (c.Key, c.Value)));
        Assert.Equal(["Spółka A", "Spółka B"], profile.Top.Select(h => h.Name)); // fundusz obcy (nieznany emitentowi) i gotówka nie są pozycjami
        Assert.Equal(0.2m, profile.Classes[nameof(FundAssetClass.Other)] + profile.Classes[nameof(FundAssetClass.Cash)]);
        // Emitent nie podał sektorów spółek (80% funduszu) - ich podział jest ze źródła notowań, co widać w nazwie źródła.
        Assert.Equal("Alfa + Yahoo", profile.Source);
        Assert.Equal([("Technologia", 0.48m), ("Finanse", 0.32m), (FundProfile.CashSector, 0.2m)], profile.Sectors.Select(s => (s.Key, s.Value)));
    }

    // --- Eulerpool (gotowe podziały po ISIN) ---

    private static byte[] Utf8(string json) => System.Text.Encoding.UTF8.GetBytes(json);

    [Fact]
    public void Eulerpool_countries_and_equity_sectors_are_spread_over_the_classes_of_the_full_list_of_positions()
    {
        var countries = Utf8("""
            [{"symbol":"ABC.DE","country":"United States","exposure":60.5},{"symbol":"ABC.DE","country":"Korea","exposure":20},
             {"symbol":"ABC.DE","country":"United Kingdom of Great Britain and Northern Ireland","exposure":10},
             {"symbol":"ABC.DE","country":"Czechia","exposure":"5.5"},{"symbol":"ABC.DE","country":"Other","exposure":4}]
            """);
        var sectors = Utf8("""[{"symbol":"ABC.DE","industry":"Technology","exposure":75},{"symbol":"ABC.DE","industry":"Industrials","exposure":25}]""");
        var holdings = Utf8("""
            [{"etf_symbol":"ABC.DE","symbol":"ALF","name":"Alfa Corp","isin":"US0000000001","percent":50,"assetType":null,"updated_at":"2026-11-14T07:26:00.000Z"},
             {"etf_symbol":"ABC.DE","symbol":"OPT","name":"Beta Option Care","isin":"US0000000002","percent":30,"assetType":null,"updated_at":"2026-11-14T07:26:00.000Z"},
             {"etf_symbol":"ABC.DE","symbol":"","name":"US Treasury Bill (X1)","isin":null,"percent":10,"assetType":null,"updated_at":"2026-11-13T07:00:00.000Z"},
             {"etf_symbol":"ABC.DE","symbol":"","name":"Skarb 4,5% 2030","isin":"XS0000000003","percent":5,"assetType":null},
             {"etf_symbol":"ABC.DE","symbol":"","name":"Cash USD","isin":null,"percent":3,"assetType":null},
             {"etf_symbol":"ABC.DE","symbol":"TUZ6","name":"US 10yr Note Fut Dec26","isin":null,"percent":2,"assetType":null},
             {"etf_symbol":"ABC.DE","symbol":"TYZ6","name":"US 2yr Note Fut Dec26","isin":null,"percent":-1,"assetType":null}]
            """);

        var profile = EulerpoolFundSource.Parse(countries, sectors, holdings, DateTime.UtcNow);

        Assert.NotNull(profile);
        Assert.Equal(("Eulerpool", new DateOnly(2026, 11, 14), 4), (profile.Source, profile.AsOf, profile.Holdings));
        // Nazwy urzędowe rozpoznane, nieznany „Other” poza podziałem (w Strukturze - „Nieustalony”).
        Assert.Equal([("US", 0.605m), ("KR", 0.2m), ("GB", 0.1m), ("CZ", 0.055m)], profile.Countries.Select(c => (c.Key, c.Value)));
        // Sektory akcji (80% funduszu) w ich proporcjach, obok obligacji (bon skarbowy bez ISIN, obligacja z kuponem w nazwie) i gotówki;
        // kontrakty terminowe pominięte, spółka z „Option” w nazwie i ISIN-em zostaje akcją.
        Assert.Equal([("Technologia", 0.6m), ("Przemysł", 0.2m), (FundProfile.BondSector, 0.15m), (FundProfile.CashSector, 0.03m)],
            profile.Sectors.Select(s => (s.Key, s.Value)));
        Assert.Equal((0.8m, 0.15m, 0.03m), (profile.Classes[nameof(FundAssetClass.Stock)], profile.Classes[nameof(FundAssetClass.Bond)], profile.Classes[nameof(FundAssetClass.Cash)]));
        Assert.Equal([("Alfa Corp", 0.5m, "US0000000001"), ("Beta Option Care", 0.3m, "US0000000002"), ("US Treasury Bill (X1)", 0.1m, null), ("Skarb 4,5% 2030", 0.05m, "XS0000000003")],
            profile.Top.Select(h => (h.Name, h.Weight, h.Isin)));

        // Bez listy pozycji sektory zostają jak podane; same puste odpowiedzi - brak danych; inny kształt odpowiedzi to błąd (zmiana interfejsu).
        var bare = EulerpoolFundSource.Parse(countries, sectors, null, DateTime.UtcNow);
        Assert.Equal([("Technologia", 0.75m), ("Przemysł", 0.25m)], bare!.Sectors.Select(s => (s.Key, s.Value)));
        Assert.Equal(0, bare.Holdings);
        Assert.Null(EulerpoolFundSource.Parse(Utf8("[]"), Utf8("[]"), Utf8("[]"), DateTime.UtcNow));
        Assert.Throws<JsonException>(() => EulerpoolFundSource.Parse(Utf8("""{"error":"x"}"""), null, null, DateTime.UtcNow));
    }

    private sealed class StubBreakdowns(Dictionary<string, FundProfile> funds, Dictionary<string, FundProfile>? metadata = null) : IFundBreakdownSource
    {
        public List<string> Asked { get; } = [];
        public List<string> MetadataAsked { get; } = [];
        public string Name => "Eulerpool";

        public Task<FundProfile?> GetAsync(string isin, CancellationToken ct = default)
        {
            Asked.Add(isin);
            return Task.FromResult(funds.GetValueOrDefault(isin));
        }

        public Task<FundProfile?> GetMetadataAsync(string isin, CancellationToken ct = default)
        {
            MetadataAsked.Add(isin);
            return Task.FromResult(metadata?.GetValueOrDefault(isin));
        }
    }

    [Fact]
    public async Task Ready_breakdowns_are_asked_only_when_neither_issuers_nor_yahoo_have_the_fund()
    {
        var alfa = new StubIssuer("Alfa", new() { ["IE00AAAAAAA1"] = new("Alfa", null, [new FundPosition("Spółka", 1m) { Country = "US", Sector = "Finanse" }]) });
        var breakdowns = new StubBreakdowns(new()
        {
            ["IE00BBBBBBB2"] = new() { Source = "Eulerpool", Countries = new Dictionary<string, decimal> { ["US"] = 1m }, Sectors = new Dictionary<string, decimal> { ["Przemysł"] = 1m } },
        });
        var quotes = new StubQuotes(QuoteBreakdown);
        var noQuotes = new StubQuotes(null);
        var withYahoo = new FundProfileProvider([alfa], quotes, NullLogger<FundProfileProvider>.Instance, breakdowns);
        var withoutYahoo = new FundProfileProvider([alfa], noQuotes, NullLogger<FundProfileProvider>.Instance, breakdowns);

        var issuer = await withYahoo.GetAsync(new FundQuery("IE00AAAAAAA1", "AAA.DE", "Alfa Świat UCITS ETF"));
        var fromYahoo = await withYahoo.GetAsync(new FundQuery("IE00BBBBBBB2", "BBB.DE", "Obronność UCITS ETF"));
        var fromEulerpool = await withoutYahoo.GetAsync(new FundQuery("IE00BBBBBBB2", "BBB.DE", "Obronność UCITS ETF"));
        var synthetic = await withoutYahoo.GetAsync(new FundQuery("IE00BBBBBBB2", "SWP.DE", "Obronność Swap UCITS ETF"));
        var noIsin = await withoutYahoo.GetAsync(new FundQuery(null, "EEE.DE", "Bez ISIN UCITS ETF"));

        Assert.Equal("Alfa", issuer!.Source);
        // Pierwszeństwo Yahoo przed Eulerpool - fundusz znany Yahoo nie zużywa limitu Eulerpool.
        Assert.Equal(("Yahoo", false), (fromYahoo!.Source, fromYahoo.HasCountries));
        // Dopiero gdy ani emitent, ani Yahoo nic nie podały, wchodzi Eulerpool (po ISIN, z pominięciem syntetycznych i bez ISIN).
        Assert.Equal(("Eulerpool", 1m, 1m), (fromEulerpool!.Source, fromEulerpool.Countries["US"], fromEulerpool.Sectors["Przemysł"]));
        Assert.Null(synthetic);
        Assert.Null(noIsin);
        Assert.Equal(["IE00BBBBBBB2"], breakdowns.Asked);
        Assert.Equal(["BBB.DE"], quotes.Asked);
    }

    [Fact]
    public async Task Etf_metadata_from_eulerpool_is_fetched_only_on_manual_request()
    {
        var alfa = new StubIssuer("Alfa", new() { ["IE00AAAAAAA1"] = new("Alfa", null, [new FundPosition("Spółka", 1m) { Country = "US", Sector = "Finanse" }]) });
        var breakdowns = new StubBreakdowns([], new()
        {
            ["IE00AAAAAAA1"] = new() { Source = "Eulerpool", ExpenseRatioPercent = 0.22m, Aum = 15_000_000_000m, AumCurrency = "USD" },
            ["IE00BBBBBBB2"] = new() { Source = "Eulerpool", ExpenseRatioPercent = 0.15m, Issuer = "Beta" },
        });
        var provider = new FundProfileProvider([alfa], new StubQuotes(QuoteBreakdown), NullLogger<FundProfileProvider>.Instance, breakdowns);

        // Automatyczne odświeżanie (IncludeMetadata = false): brak zapytań o metadane dla funduszu emitenta i Yahoo.
        var autoIssuer = await provider.GetAsync(new FundQuery("IE00AAAAAAA1", "AAA.DE", "Alfa Świat UCITS ETF"));
        var autoYahoo = await provider.GetAsync(new FundQuery("IE00BBBBBBB2", "BBB.DE", "Inny UCITS ETF"));
        Assert.False(autoIssuer!.HasMetadata);
        Assert.False(autoYahoo!.HasMetadata);
        Assert.Empty(breakdowns.MetadataAsked);

        // Ręczne kliknięcie „Odśwież” (IncludeMetadata = true): dokleja TER/AUM 1 zapytaniem z Eulerpool.
        var manualIssuer = await provider.GetAsync(new FundQuery("IE00AAAAAAA1", "AAA.DE", "Alfa Świat UCITS ETF", IncludeMetadata: true));
        var manualYahoo = await provider.GetAsync(new FundQuery("IE00BBBBBBB2", "BBB.DE", "Inny UCITS ETF", IncludeMetadata: true));
        Assert.Equal(("Alfa", 0.22m, 15_000_000_000m), (manualIssuer!.Source, manualIssuer.ExpenseRatioPercent, manualIssuer.Aum));
        Assert.Equal(("Yahoo", 0.15m, "Beta"), (manualYahoo!.Source, manualYahoo.ExpenseRatioPercent, manualYahoo.Issuer));
        Assert.Equal(["IE00AAAAAAA1", "IE00BBBBBBB2"], breakdowns.MetadataAsked);
    }

    /// <summary>Emitent, który na każdy ISIN odpowiada błędem serwera (jak Xtrackers na ISIN spoza swojej oferty).</summary>
    private sealed class FailingIssuer(string name) : IFundIssuerSource
    {
        public List<string> Asked { get; } = [];
        public string Name => name;
        public bool Matches(string fundName) => fundName.Contains(name, StringComparison.OrdinalIgnoreCase);

        public Task<IssuerHoldings?> GetAsync(string isin, CancellationToken ct = default)
        {
            Asked.Add(isin);
            throw new HttpRequestException("etf.example: odpowiedź 500.", null, HttpStatusCode.InternalServerError);
        }
    }

    [Fact]
    public async Task Error_of_an_issuer_not_named_in_the_fund_name_does_not_stop_the_search_and_a_named_issuer_error_keeps_the_last_composition()
    {
        var xtrackers = new FailingIssuer("Xtrackers");
        var alfa = new StubIssuer("Alfa", []);
        var breakdowns = new StubBreakdowns(new()
        {
            ["IE00DFNS0001"] = new() { Source = "Eulerpool", Countries = new Dictionary<string, decimal> { ["US"] = 1m }, Sectors = new Dictionary<string, decimal> { ["Przemysł"] = 1m } },
        });
        var provider = new FundProfileProvider([xtrackers, alfa], new StubQuotes(null), NullLogger<FundProfileProvider>.Instance, breakdowns);

        // Fundusz innego emitenta: błąd Xtrackers to „nie wiem” - szukanie trwa u pozostałych i kończy się w Eulerpool, gdy Yahoo też nic nie ma.
        var profile = await provider.GetAsync(new FundQuery("IE00DFNS0001", "DFNS.DE", "Obronność UCITS ETF"));
        Assert.Equal(("Eulerpool", 1m), (profile!.Source, profile.Countries["US"]));
        Assert.Equal(["IE00DFNS0001"], alfa.Asked);
        Assert.Equal(["IE00DFNS0001"], breakdowns.Asked);

        // Fundusz Xtrackers (z nazwy): błąd jego emitenta przerywa pobranie - zostaje ostatni skład, bez zastępowania go gorszym.
        await Assert.ThrowsAsync<HttpRequestException>(() => provider.GetAsync(new FundQuery("IE00XTRK0002", "XWLD.DE", "Xtrackers MSCI World UCITS ETF")));
        Assert.Single(breakdowns.Asked);
    }

    // --- Źródło notowań ---

    [Fact]
    public async Task Quote_source_gives_sectors_of_the_equity_part_classes_and_the_largest_positions()
    {
        var site = new FakeHttpMessageHandler(request =>
        {
            if (request.RequestUri!.Host == "fc.yahoo.com")
            {
                var cookie = FakeHttpMessageHandler.Status(HttpStatusCode.NotFound);
                cookie.Headers.TryAddWithoutValidation("Set-Cookie", "A1=test; Path=/");
                return cookie;
            }

            return request.RequestUri.AbsolutePath.EndsWith("getcrumb", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("zeton") }
                : FakeHttpMessageHandler.Json("""
                    {"quoteSummary": {"result": [{"topHoldings": {
                      "stockPosition": {"raw": 0.6}, "bondPosition": {"raw": 0.39}, "cashPosition": {"raw": 0.01},
                      "holdings": [{"symbol": "ALF", "holdingName": "Alfa Inc", "holdingPercent": {"raw": 0.05}}, {"symbol": "BET", "holdingPercent": {"raw": 0.03}}],
                      "sectorWeightings": [{"technology": {"raw": 0.5}}, {"financial_services": {"raw": 0.3}}, {"realestate": {"raw": 0.2}}, {"energy": {"raw": 0}}]
                    }}]}}
                    """);
        });
        var provider = new YahooCorporateCalendarProvider(site.CreateClient(), NullLogger<YahooCorporateCalendarProvider>.Instance);

        var profile = await provider.GetFundBreakdownAsync("MIX.DE");

        Assert.NotNull(profile);
        Assert.Equal(("Yahoo", false, 0), (profile.Source, profile.HasCountries, profile.Holdings));
        // Sektory źródła dotyczą części akcyjnej (60%); obligacje i gotówka dochodzą jako osobne pozycje - razem całość.
        Assert.Equal(
            [(FundProfile.BondSector, 0.39m), ("Technologia", 0.3m), ("Finanse", 0.18m), ("Nieruchomości", 0.12m), (FundProfile.CashSector, 0.01m)],
            profile.Sectors.Select(s => (s.Key, s.Value)));
        Assert.Equal([("Alfa Inc", 0.05m, "ALF"), ("BET", 0.03m, "BET")], profile.Top.Select(h => (h.Name, h.Weight, h.Ticker)));
        Assert.Equal(0.6m, profile.Classes[nameof(FundAssetClass.Stock)]);
    }
}
