using FinTeczka.Application.Abstractions;
using FinTeczka.Application.DataService;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;

namespace FinTeczka.Application.Tests;

/// <summary>
/// Testy ogólnego wykrywania własnych źródeł notowań ze strony WWW (<see cref="CustomQuoteSourceService.DiscoverAsync"/>):
/// wykrywanie końcówek JSON + TradingView UDF + daty historii, linków eksportu XLS z wariantami numerowanymi (=1/=2/=3),
/// powiązanych domen bez opuszczania domeny startowej, tabeli HTML jako zapasu, limitów oraz ochrony przed niedozwolonymi adresami.
/// </summary>
public sealed class CustomQuoteDiscoveryTests
{
    [Fact]
    public async Task Discovers_json_groups_tradingview_intraday_and_history_date_from_site_html()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var sources = host.Get<CustomQuoteSourceService>();
        await host.Get<IInstrumentRepository>().AddAsync(new Instrument
        {
            Symbol = "ABC",
            QuoteSymbol = "ABC.WA",
            Name = "Spółka ABC",
            Currency = "PLN",
            Type = InstrumentType.Stock,
        });

        // Strona główna z menu podstron i podstroną wykresów (zupełnie fikcyjna domena).
        host.CustomQuotes.Pages["https://broker.example/"] = new CustomPageResponse(true, """
            <html><body>
            <a href="/notowania/akcje">Akcje</a>
            <a href="/notowania/etf">ETF</a>
            <a href="/notowania/wykresy">Wykresy</a>
            <a href="/kontakt">Kontakt</a>
            </body></html>
            """, "https://broker.example/", null);

        host.CustomQuotes.Pages["https://broker.example/notowania/akcje"] = new CustomPageResponse(true, """
            <html><script type="application/json">
            {"exchange":{"mount":{"path":"\/api\/market\/group\/akcje"},"index_path":"\/api\/market\/group\/indeksy"}}
            </script></html>
            """, "https://broker.example/notowania/akcje", null);

        host.CustomQuotes.Pages["https://broker.example/notowania/etf"] = new CustomPageResponse(true, """
            <html><script type="application/json">
            {"exchange":{"mount":{"path":"\/api\/market\/group\/ETF"}}}
            </script></html>
            """, "https://broker.example/notowania/etf", null);

        host.CustomQuotes.Pages["https://broker.example/notowania/wykresy"] = new CustomPageResponse(true, """
            <html><script type="application/json">
            {"tv":{"datafeed_url":"\/api\/charts\/v1"}}
            </script></html>
            """, "https://broker.example/notowania/wykresy", null);

        var okTime = new DateTime(2025, 10, 15, 9, 55, 0, DateTimeKind.Utc);
        var prevDayTime = new DateTime(2025, 10, 14, 15, 0, 0, DateTimeKind.Utc);
        host.CustomQuotes.Responses["https://broker.example/api/market/group/akcje"] = FakeCustomQuoteFeed.Day(
            FakeCustomQuoteFeed.Row("ABC", null, 123.45m, 120m, "PLN", okTime));
        host.CustomQuotes.Responses["https://broker.example/api/market/group/ETF"] = FakeCustomQuoteFeed.Day(
            FakeCustomQuoteFeed.Row("ETF1", null, 55.10m, 55m, "PLN", okTime));
        host.CustomQuotes.Responses["https://broker.example/api/market/group/indeksy"] = FakeCustomQuoteFeed.Day(
            FakeCustomQuoteFeed.Row("IDX1", null, 2500m, 2490m, "PLN", okTime));

        // Obsługa ?date={data} potwierdzona na poprzedni dzień sesji (2025-10-14).
        host.CustomQuotes.Responses["https://broker.example/api/market/group/akcje?date=2025-10-14"] = FakeCustomQuoteFeed.Day(
            FakeCustomQuoteFeed.Row("ABC", null, 120.00m, 119m, "PLN", prevDayTime));

        host.CustomQuotes.Intraday[("ABC", IntradaySpan.Day)] = new CustomIntradayResponse(
            [new CustomCandle(okTime, 120m, 124m, 119m, 123.45m, 1000)], null);

        // Wpisanie bez schematu https:// też działa.
        var result = await sources.DiscoverAsync(admin.Id, "broker.example", "PLN", ".WA");

        Assert.Null(result.Error);
        Assert.Equal(4, result.PagesChecked);
        Assert.Equal(3, result.Sources.Count);

        var akcje = Assert.Single(result.Sources, s => s.Url == "https://broker.example/api/market/group/akcje");
        Assert.Equal(1, akcje.Matched);
        Assert.Equal("https://broker.example/api/market/group/akcje?date={data}", akcje.HistoryUrl);
        Assert.Equal("https://broker.example/api/charts/v1/history?symbol={symbol}&resolution={interwal}&from={od}&to={do}", akcje.IntradayUrl);
        Assert.False(akcje.AlreadySaved);

        var etf = Assert.Single(result.Sources, s => s.Url == "https://broker.example/api/market/group/ETF");
        Assert.Equal("https://broker.example/api/market/group/ETF?date={data}", etf.HistoryUrl);
        Assert.Equal(akcje.IntradayUrl, etf.IntradayUrl);
    }

    [Fact]
    public async Task Discovers_export_links_expands_numbered_variants_and_reports_related_sites_without_leaving_host()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var sources = host.Get<CustomQuoteSourceService>();

        // Jedno źródło już zapisane - wykrywanie powinno oznaczyć je jako AlreadySaved.
        await sources.SaveAsync(admin.Id, new CustomQuoteSource
        {
            Name = "Już dodane",
            Url = "https://www.exchange.example/etfy?download_xls=1",
        });

        host.CustomQuotes.Pages["https://www.exchange.example/"] = new CustomPageResponse(true, """
            <html><body>
            <a href="akcje">Akcje</a>
            <a href="etfy">ETF-y</a>
            <a href="https://altmarket.example/notowania">Rynek alternatywny</a>
            </body></html>
            """, "https://www.exchange.example/", null);

        host.CustomQuotes.Pages["https://www.exchange.example/akcje"] = new CustomPageResponse(true, """
            <html><body>
            <a href="ajaxindex.php?action=Quotations&amp;start=showTable&amp;tab=all&amp;lang=PL&amp;download_xls=1">Pobierz XLS</a>
            </body></html>
            """, "https://www.exchange.example/akcje", null);

        host.CustomQuotes.Pages["https://www.exchange.example/etfy"] = new CustomPageResponse(true, """
            <html><body>
            <a href="etfy?download_xls=1">Pobierz ETF</a>
            </body></html>
            """, "https://www.exchange.example/etfy", null);

        host.CustomQuotes.Responses["https://www.exchange.example/ajaxindex.php?action=Quotations&start=showTable&tab=all&lang=PL&download_xls=1"] =
            FakeCustomQuoteFeed.Ok(FakeCustomQuoteFeed.Row("SP1", null, 10m));
        // W trakcie sesji kurs dla download_xls=2 może drgnąć o grosz, mimo że to ta sama tabela akcji - nie powinien tworzyć fałszywego duplikatu.
        host.CustomQuotes.Responses["https://www.exchange.example/ajaxindex.php?action=Quotations&start=showTable&tab=all&lang=PL&download_xls=2"] =
            FakeCustomQuoteFeed.Ok(FakeCustomQuoteFeed.Row("SP1", null, 10.05m));
        host.CustomQuotes.Responses["https://www.exchange.example/etfy?download_xls=1"] =
            FakeCustomQuoteFeed.Ok(FakeCustomQuoteFeed.Row("ETF1", null, 100m));
        host.CustomQuotes.Responses["https://www.exchange.example/etfy?download_xls=2"] =
            FakeCustomQuoteFeed.Ok(FakeCustomQuoteFeed.Row("ETC1", null, 200m));
        host.CustomQuotes.Responses["https://www.exchange.example/etfy?download_xls=3"] =
            FakeCustomQuoteFeed.Ok(FakeCustomQuoteFeed.Row("ETN1", null, 300m));

        var result = await sources.DiscoverAsync(admin.Id, "https://www.exchange.example/");

        Assert.Null(result.Error);
        Assert.Equal(4, result.Sources.Count);
        Assert.DoesNotContain(result.Sources, s => s.Url.Contains("action=Quotations", StringComparison.Ordinal) && s.Url.Contains("download_xls=2", StringComparison.Ordinal));
        Assert.Contains(result.Sources, s => s.Url == "https://www.exchange.example/etfy?download_xls=1" && s.AlreadySaved);
        Assert.Contains(result.Sources, s => s.Url == "https://www.exchange.example/etfy?download_xls=2" && !s.AlreadySaved);
        Assert.Contains(result.Sources, s => s.Url == "https://www.exchange.example/etfy?download_xls=3" && !s.AlreadySaved);
        Assert.Contains(result.Sources, s => s.Url.Contains("action=Quotations", StringComparison.Ordinal));
        // Już dodane źródła trafiają na koniec listy.
        Assert.True(result.Sources[^1].AlreadySaved);
        Assert.Single(result.RelatedSites, "https://altmarket.example/notowania");
        // Nie odwiedził automatycznie innej domeny.
        Assert.DoesNotContain(host.CustomQuotes.Requests, r => r.Url.Contains("altmarket.example", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Related_sites_skip_social_services_by_host_name_not_by_a_fragment_of_the_address()
    {
        var page = CustomQuoteDiscovery.ExtractFromPage("""
            <html><body>
            <a href="https://zmyslony-rynek-fx.com/notowania">Rynek walut</a>
            <a href="https://pineapple.example/kursy">Kursy</a>
            <a href="https://x.com/gielda/notowania">Profil giełdy</a>
            <a href="https://www.facebook.com/gielda/notowania">Profil giełdy</a>
            </body></html>
            """, new Uri("https://www.exchange.example/"));

        // Domena zakończona na „x.com” i domena z „apple.” w nazwie to nie serwisy społecznościowe ani sklep z aplikacjami.
        Assert.Equal(["https://zmyslony-rynek-fx.com/notowania", "https://pineapple.example/kursy"], page.RelatedSites);
    }

    [Fact]
    public async Task Discovers_symbol_page_intraday_template_and_html_table_fallback()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var sources = host.Get<CustomQuoteSourceService>();

        host.CustomQuotes.Pages["https://tables.example/"] = new CustomPageResponse(true, """
            <html><body>
            <a href="/notowania/akcje">Akcje</a>
            <script type="application/json">{"stock_page":"\/notowania\/instrumenty\/--symbol--"}</script>
            </body></html>
            """, "https://tables.example/", null);

        host.CustomQuotes.Pages["https://tables.example/notowania/akcje"] = new CustomPageResponse(true, """
            <html><body>
            <link rel="manifest" href="/assets/manifest.json">
            <table>
              <tr><th>Profil</th><th>Kurs</th></tr>
              <tr><td><a href="/notowania/STALEXPORT-AUTOSTRADY">STX (STALEXP)</a></td><td>3,50</td></tr>
              <tr><td><a href="/notowania/XYZ">XYZ (XYZSA)</a></td><td>42,50</td></tr>
            </table>
            </body></html>
            """, "https://tables.example/notowania/akcje", null);

        host.CustomQuotes.Pages["https://tables.example/notowania/instrumenty/XYZ"] = new CustomPageResponse(true, """
            <html><script type="application/json">{"endpoint":"\/api\/v2\/Charts\/{symbol}\/15T"}</script></html>
            """, "https://tables.example/notowania/instrumenty/XYZ", null);

        var okTime = new DateTime(2025, 10, 15, 9, 55, 0, DateTimeKind.Utc);
        host.CustomQuotes.Responses["https://tables.example/notowania/akcje"] = FakeCustomQuoteFeed.Ok(
            FakeCustomQuoteFeed.Row("XYZ", null, 42.50m, 42m, "PLN", okTime));
        host.CustomQuotes.Intraday[("XYZ", IntradaySpan.Day)] = new CustomIntradayResponse(
            [new CustomCandle(okTime, 42m, 43m, 41.5m, 42.50m, 500)], null);

        var result = await sources.DiscoverAsync(admin.Id, "https://tables.example/");

        Assert.Null(result.Error);
        var found = Assert.Single(result.Sources);
        Assert.Equal("https://tables.example/notowania/akcje", found.Url);
        Assert.Equal("https://tables.example/api/v2/Charts/{symbol}/15T", found.IntradayUrl);
    }

    [Fact]
    public async Task Rejects_non_admin_link_local_url_and_rapid_rescan_of_same_host()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var user = await host.RegisterAsync("user");
        var sources = host.Get<CustomQuoteSourceService>();

        await Assert.ThrowsAsync<FinTeczka.Application.Common.AccessDeniedException>(() => sources.DiscoverAsync(user.Id, "https://broker.example/"));
        await Assert.ThrowsAsync<DomainException>(() => sources.DiscoverAsync(admin.Id, "http://169.254.169.254/latest"));

        host.CustomQuotes.Pages["https://once.example/"] = new CustomPageResponse(true, "<html><body>Brak linków</body></html>", "https://once.example/", null);
        var first = await sources.DiscoverAsync(admin.Id, "https://once.example/");
        Assert.NotNull(first.Error);

        await Assert.ThrowsAsync<DomainException>(() => sources.DiscoverAsync(admin.Id, "https://once.example/"));
    }
}
