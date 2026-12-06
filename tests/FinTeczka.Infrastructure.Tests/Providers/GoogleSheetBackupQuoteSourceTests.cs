using System.Net;
using System.Text;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Infrastructure.MarketData;
using FinTeczka.Infrastructure.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinTeczka.Infrastructure.Tests.Providers;

public class GoogleSheetBackupQuoteSourceTests
{
    private static Instrument I(string quoteSymbol, string currency = "PLN", string? exchange = null, InstrumentType type = InstrumentType.Stock) =>
        new() { Symbol = quoteSymbol, Name = quoteSymbol, QuoteSymbol = quoteSymbol, Currency = currency, Exchange = exchange, Type = type };

    [Theory]
    [InlineData("PKN.WA", null, "WSE:PKN")]
    [InlineData("WIG20.WA", null, "WSE:WIG20")]
    [InlineData("V80A.DE", null, "ETR:V80A,AMS:V80A,FRA:V80A")]
    [InlineData("IMB.L", null, "LON:IMB")]
    [InlineData("GOOG", "NMS", "NASDAQ:GOOG,NYSE:GOOG,NYSEARCA:GOOG")]
    [InlineData("BRK-B", "NYQ", "NYSE:BRK.B,NASDAQ:BRK.B,NYSEARCA:BRK.B")]
    [InlineData("^GSPC", null, "INDEXSP:.INX")]
    [InlineData("USDPLN=X", null, "CURRENCY:USDPLN")]
    [InlineData("BTC-USD", null, "CURRENCY:BTCUSD")]
    [InlineData("GC=F", null, "")]
    [InlineData("XYZ.KS", null, "")]
    public void Yahoo_symbols_map_to_google_finance_with_fallback_exchanges(string quoteSymbol, string? exchange, string expected) =>
        Assert.Equal(expected, string.Join(",", GoogleFinanceSymbols.For(I(quoteSymbol, exchange: exchange))));

    [Fact]
    public void Template_has_formulas_trying_listings_in_order_with_locale_separator()
    {
        var source = new GoogleSheetBackupQuoteSource(new HttpClient(), NullLogger<GoogleSheetBackupQuoteSource>.Instance);
        var instruments = new[] { I("V80A.DE", "EUR"), I("PKN.WA"), I("GC=F", "USD") };

        var polish = source.BuildTemplate(instruments, ';').Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('\t')).ToList();
        var english = source.BuildTemplate(instruments, ',');

        Assert.Equal(["Symbol", "Cena", "Waluta", "Zamknięcie poprz.", "Symbole Google"], polish[0]);
        Assert.Equal(["GC=F", "", "", "", "brak odpowiednika w Google Finance"], polish[1]); // posortowane po symbolu
        Assert.Equal("PKN.WA", polish[2][0]);
        Assert.Equal("=IFERROR(GOOGLEFINANCE(\"WSE:PKN\");\"\")", polish[2][1]);
        Assert.Equal("=IFERROR(GOOGLEFINANCE(\"WSE:PKN\";\"currency\");\"\")", polish[2][2]);
        Assert.Equal("=IFERROR(GOOGLEFINANCE(\"ETR:V80A\");IFERROR(GOOGLEFINANCE(\"AMS:V80A\");IFERROR(GOOGLEFINANCE(\"FRA:V80A\");\"\")))", polish[3][1]);
        Assert.Contains("=IFERROR(GOOGLEFINANCE(\"WSE:PKN\",\"closeyest\"),\"\")", english, StringComparison.Ordinal);
    }

    [Theory]
    // Polska → angielska: separator argumentów i ułamki, tekst w cudzysłowach bez zmian.
    [InlineData("=GOOGLEFINANCE(\"KRX:005930\";\"closeyest\")*25,5", ',', "=GOOGLEFINANCE(\"KRX:005930\",\"closeyest\")*25.5")]
    [InlineData("=GOOGLEFINANCE(\"LON:NTSX\",\"price\")*0.89", ';', "=GOOGLEFINANCE(\"LON:NTSX\";\"price\")*0,89")]
    [InlineData("=GOOGLEFINANCE(\"A;B,C\";\"price\")", ',', "=GOOGLEFINANCE(\"A;B,C\",\"price\")")]
    // Ten sam styl - bez zmian.
    [InlineData("=GOOGLEFINANCE(\"X\";\"price\")*1,5", ';', "=GOOGLEFINANCE(\"X\";\"price\")*1,5")]
    [InlineData("=GOOGLEFINANCE(\"X\",\"price\")*1.5", ',', "=GOOGLEFINANCE(\"X\",\"price\")*1.5")]
    // Bez „;”: przecinek tylko między cyframi = ułamek polski.
    [InlineData("=GOOGLEFINANCE(\"X\")*0,04", ',', "=GOOGLEFINANCE(\"X\")*0.04")]
    [InlineData("=GOOGLEFINANCE(\"X\")*25", ';', "=GOOGLEFINANCE(\"X\")*25")]
    public void User_formulas_follow_sheet_locale(string formula, char separator, string expected) =>
        Assert.Equal(expected, GoogleSheetFormulas.Localize(formula, separator));

    [Theory]
    [InlineData("=GOOGLEFINANCE(\"KRX:005930\")*25*GOOGLEFINANCE(\"CURRENCY:KRWUSD\")",
                "=GOOGLEFINANCE(\"KRX:005930\";\"closeyest\")*25*GOOGLEFINANCE(\"CURRENCY:KRWUSD\")")]
    [InlineData("=GOOGLEFINANCE(\"LON:NTSX\"; \"price\")", "=GOOGLEFINANCE(\"LON:NTSX\";\"closeyest\")")]
    [InlineData("=GOOGLEFINANCE(\"CURRENCY:XAUUSD\")", "")] // kurs waluty - bez zamknięcia poprzedniej sesji
    [InlineData("=GOOGLEFINANCE(\"LON:NTSX\";\"priceopen\")", "")]
    public void Previous_close_formula_replaces_security_price_calls_only(string formula, string expected) =>
        Assert.Equal(expected, GoogleSheetFormulas.PreviousClose(formula, ';'));

    [Fact]
    public void Template_uses_instrument_formula_with_instrument_currency_instead_of_automatic_symbols()
    {
        var source = new GoogleSheetBackupQuoteSource(new HttpClient(), NullLogger<GoogleSheetBackupQuoteSource>.Instance);
        var wtef = I("WTEF.DE", "EUR");
        wtef.BackupQuoteFormula = "=GOOGLEFINANCE(\"LON:NTSX\")*GOOGLEFINANCE(\"CURRENCY:USDEUR\")";

        var row = source.BuildTemplate([wtef], ',').Split('\n')[1].Split('\t');

        Assert.Equal(["WTEF.DE", "=GOOGLEFINANCE(\"LON:NTSX\")*GOOGLEFINANCE(\"CURRENCY:USDEUR\")", "EUR",
            "=GOOGLEFINANCE(\"LON:NTSX\",\"closeyest\")*GOOGLEFINANCE(\"CURRENCY:USDEUR\")", "formuła z FinTeczki"], row);
        Assert.Equal("ETR:WTEF, AMS:WTEF, FRA:WTEF", source.AutomaticMapping(wtef));
        Assert.Null(source.AutomaticMapping(I("SMSN.IL", "USD")));
    }

    [Fact]
    public async Task London_formula_takes_currency_from_google_so_pence_are_converted_and_far_off_prices_are_rejected()
    {
        var source = new GoogleSheetBackupQuoteSource(new HttpClient(), NullLogger<GoogleSheetBackupQuoteSource>.Instance);
        var bt = I("BT-A.L", "GBP");
        bt.BackupQuoteFormula = "=GOOGLEFINANCE(\"LON:BT.A\")";

        var row = source.BuildTemplate([bt], ';').Split('\n')[1].Split('\t');

        Assert.Equal("=GOOGLEFINANCE(\"LON:BT.A\";\"currency\")", row[2]); // arkusz zwróci GBX - przy odczycie pensy na funty

        // Kurs w pensach opisany jako GBP (stary szablon ze stałą walutą) - 100 razy za wysoki wobec ostatniego kursu.
        bt.LastPrice = 1.85m;
        var sheet = Source(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("Symbol,Cena,Waluta,Zamknięcie poprz.\nBT-A.L,\"185,40\",GBP,\"184,90\"", Encoding.UTF8, "text/csv"),
        });
        var readout = await sheet.ReadAsync("https://docs.google.com/spreadsheets/d/e/x/pub?output=csv", [bt]);
        Assert.Empty(readout.Quotes);
        Assert.Contains(readout.Problems, p => p.StartsWith("BT-A.L: cena w arkuszu 185.4 odbiega", StringComparison.Ordinal));
    }

    private const string PublishedCsv = """
        Symbol,Cena,Waluta,Zamknięcie poprz.,Symbole Google
        PKN.WA,"156,34",PLN,"152,48",WSE:PKN
        IMB.L,"2 860,00",GBX,"2 850,00",LON:IMB
        V80A.DE,"44,23",EUR,"44,10","ETR:V80A, AMS:V80A, FRA:V80A"
        SMSN.L,#N/A,,,LON:SMSN
        AAPL,"230,10",USD,,"NASDAQ:AAPL, NYSE:AAPL"
        """;

    private static GoogleSheetBackupQuoteSource Source(Func<HttpRequestMessage, HttpResponseMessage> responder) =>
        new(new FakeHttpMessageHandler(responder).CreateClient(), NullLogger<GoogleSheetBackupQuoteSource>.Instance);

    [Fact]
    public async Task Published_csv_gives_prices_in_instrument_currency_and_lists_what_is_missing()
    {
        var source = Source(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(PublishedCsv, Encoding.UTF8, "text/csv") });
        Instrument[] instruments = [I("PKN.WA"), I("IMB.L", "GBP"), I("V80A.DE", "EUR"), I("SMSN.L", "USD"), I("AAPL", "EUR"), I("MSFT", "USD")];

        var readout = await source.ReadAsync("https://docs.google.com/spreadsheets/d/e/x/pub?output=csv", instruments);

        var quotes = readout.Quotes.ToDictionary(q => q.Symbol);
        Assert.Equal((156.34m, 152.48m, "PLN"), (quotes["PKN.WA"].Price, quotes["PKN.WA"].PreviousClose, quotes["PKN.WA"].Currency));
        Assert.Equal((28.60m, 28.50m, "GBP"), (quotes["IMB.L"].Price, quotes["IMB.L"].PreviousClose, quotes["IMB.L"].Currency)); // pensy → funty
        Assert.Equal(44.23m, quotes["V80A.DE"].Price);
        Assert.Equal(3, quotes.Count);
        Assert.Contains(readout.Problems, p => p.StartsWith("SMSN.L: brak ceny", StringComparison.Ordinal));
        Assert.Contains(readout.Problems, p => p.StartsWith("AAPL: waluta w arkuszu USD", StringComparison.Ordinal));
        Assert.Contains(readout.Problems, p => p.StartsWith("MSFT: brak w arkuszu", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Unpublished_or_wrong_links_give_readable_errors()
    {
        var html = Source(_ => FakeHttpMessageHandler.Html("<!DOCTYPE html><html><body>Zaloguj się</body></html>"));
        var notFound = Source(_ => FakeHttpMessageHandler.Status(HttpStatusCode.NotFound));
        var noHeader = Source(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("a,b\n1,2") });

        Assert.Contains("CSV", (await Assert.ThrowsAsync<DomainException>(() => html.ReadAsync("https://x", [I("PKN.WA")]))).Message, StringComparison.Ordinal);
        Assert.Contains("404", (await Assert.ThrowsAsync<DomainException>(() => notFound.ReadAsync("https://x", [I("PKN.WA")]))).Message, StringComparison.Ordinal);
        Assert.Contains("Symbol", (await Assert.ThrowsAsync<DomainException>(() => noHeader.ReadAsync("https://x", [I("PKN.WA")]))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Timeout_and_connection_failure_become_readable_errors_instead_of_cancelling_refresh()
    {
        var timeout = Source(_ => throw new TaskCanceledException("timeout"));
        var offline = Source(_ => throw new HttpRequestException("Connection refused"));

        Assert.Contains("czasie", (await Assert.ThrowsAsync<DomainException>(() => timeout.ReadAsync("https://x", [I("PKN.WA")]))).Message, StringComparison.Ordinal);
        Assert.Contains("połączyć", (await Assert.ThrowsAsync<DomainException>(() => offline.ReadAsync("https://x", [I("PKN.WA")]))).Message, StringComparison.Ordinal);
    }
}
