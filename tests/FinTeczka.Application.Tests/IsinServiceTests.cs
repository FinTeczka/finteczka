using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Import;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Tests;

/// <summary>ISIN i kraj emitenta z rejestru spółek (atrapa Wikidata) potwierdzane wyszukiwarką notowań; ISIN z plików brokerów a kraj kwitów.</summary>
public class IsinServiceTests
{
    public IsinServiceTests() => IsinService.RequestPause = TimeSpan.Zero;

    [Fact]
    public async Task Isin_comes_from_the_registry_only_when_the_quote_search_confirms_it_and_the_issuer_country_replaces_a_guessed_one()
    {
        using var host = new TestHost();
        var user = await host.RegisterAsync("jan");
        var pkn = await host.AddInstrumentAsync("PKN.WA", 60m, "PLN", exchange: "WSE", name: "Orlen SA");
        var smsn = await host.AddInstrumentAsync("SMSN.IL", 1500m, "USD", exchange: "IOB", name: "Samsung Electronics Co., Ltd.");
        var tsm = await host.AddInstrumentAsync("TSM", 200m, "USD", exchange: "NYQ", name: "Taiwan Semiconductor Manufacturing Company Limited");
        var xom = await host.AddInstrumentAsync("XOM", 110m, "USD", exchange: "NYQ", name: "Exxon Mobil Corporation");
        var aapl = await host.AddInstrumentAsync("AAPL", 230m, "USD", exchange: "NMS", name: "Apple Inc.");
        var repo = host.Get<IInstrumentRepository>();
        await repo.PatchAsync(new Dictionary<Guid, Action<Instrument>>
        {
            [smsn.Id] = i => i.Country = "GB", // dawne zgadywanie z giełdy (IOB → GB)
            [xom.Id] = i => i.Country = "NL", // wpisany ręcznie - zostaje
        });
        foreach (var instrument in new[] { pkn, smsn, tsm, xom, aapl })
        {
            await host.Get<WatchlistService>().SetAsync(user.Id, instrument.Id, true);
        }

        host.Issuers.ByTicker[("WSE", "PKN")] = [new IssuerInfo("Orlen", ["PLPKN0000018"], ["PL"])];
        host.Issuers.ByTicker[("IOB", "SMSN")] = [new IssuerInfo("Samsung Electronics", ["KR7005930003"], ["KR"])];
        host.Issuers.ByTicker[("NYQ", "TSM")] = [new IssuerInfo("TSMC", ["US8740391003", "TW0002330008"], ["TW"])];
        host.Issuers.ByTicker[("NYQ", "XOM")] = [new IssuerInfo("ExxonMobil", ["US30231G1022"], ["US"])];
        host.Issuers.ByName["Apple"] = [new IssuerInfo("Apple Inc.", ["US0378331005"], ["US"])]; // bez symbolu w rejestrze - po nazwie
        // Wyszukiwarka notowań: ISIN akcji zwykłych Samsunga i TSMC prowadzi do Seulu i Tajpej, ISIN kwitu TSM - donikąd (jak w Yahoo).
        host.Quotes.Set("005930.KS", 70000m, "KRW", exchange: "KSC");
        host.Quotes.Set("2330.TW", 1000m, "TWD", exchange: "TAI");
        host.Quotes.SearchAliases["PLPKN0000018"] = "PKN.WA";
        host.Quotes.SearchAliases["KR7005930003"] = "005930.KS";
        host.Quotes.SearchAliases["TW0002330008"] = "2330.TW";
        host.Quotes.SearchAliases["US30231G1022"] = "XOM";
        host.Quotes.SearchAliases["US0378331005"] = "AAPL";

        var result = await host.Get<IsinService>().FillMissingAsync();

        async Task<(string?, string?)> IsinAndCountry(Instrument instrument) =>
            ((await repo.GetByIdAsync(instrument.Id))!.Isin, (await repo.GetByIdAsync(instrument.Id))!.Country);
        Assert.Equal(("PLPKN0000018", "PL"), await IsinAndCountry(pkn));
        Assert.Equal((null, "KR"), await IsinAndCountry(smsn)); // kwit z Londynu: ISIN akcji zwykłych prowadzi gdzie indziej, kraj spółki - Korea
        Assert.Equal((null, "TW"), await IsinAndCountry(tsm)); // kwit z Nowego Jorku
        Assert.Equal(("US30231G1022", "NL"), await IsinAndCountry(xom)); // kraj wpisany ręcznie zostaje
        Assert.Equal(("US0378331005", "US"), await IsinAndCountry(aapl)); // spółka po nazwie, ISIN potwierdzony w wyszukiwarce
        Assert.Equal(new IsinFillResult(3, 2), result);

        var requests = host.Issuers.Requests;
        Assert.Equal(new IsinFillResult(0, 0), await host.Get<IsinService>().FillMissingAsync()); // sprawdzone - ponownie najwcześniej za 30 dni
        Assert.Equal(requests, host.Issuers.Requests);
    }

    [Fact]
    public async Task Isin_from_a_broker_file_keeps_a_manual_country_a_london_receipt_never_takes_its_isin_country_and_the_listing_follows_the_exchange()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin"); // pierwszy użytkownik - administrator, uzupełnia też walory wspólne
        var vwra = await host.AddInstrumentAsync("VWRA.L", 120m, "USD", "ETF", "LSE");
        var vwce = await host.AddInstrumentAsync("VWCE.DE", 110m, "EUR", "ETF", "GER");
        var smsn = await host.AddInstrumentAsync("SMSN.IL", 1500m, "USD", exchange: "IOB");
        var xom = await host.AddInstrumentAsync("XOM", 110m, "USD", exchange: "NYQ");
        var repo = host.Get<IInstrumentRepository>();
        await repo.PatchAsync(new Dictionary<Guid, Action<Instrument>>
        {
            [vwra.Id] = i => i.Isin = "IE00BK5BQT80",
            [vwce.Id] = i => i.Isin = "IE00BK5BQT80", // ten sam fundusz na dwóch giełdach
            [smsn.Id] = i => i.Country = "KR", // wpisany ręcznie
            [xom.Id] = i => i.Country = "NL", // wpisany ręcznie
        });
        var parsed = new ImportParseResult { Source = "test" };
        parsed.Accounts.Add(new ImportedBrokerAccount("a", "Konto", BrokerKind.Other, "EUR", [new ImportedCashAccount("a-cash", "EUR", "EUR")],
            [new ImportedSecuritiesAccount("a-sec", "Papiery", "a-cash")]));
        parsed.Instruments.Add(new ImportedInstrument("vwce", "VWCE", "Vanguard FTSE All-World", "EUR", InstrumentType.Etf, "IE00BK5BQT80", Exchange: "GER"));
        parsed.Instruments.Add(new ImportedInstrument("smsn", "SMSN", "Samsung Electronics GDR", "USD", InstrumentType.Stock, "US7960508882", "SMSN.IL", "IOB", "US"));
        parsed.Instruments.Add(new ImportedInstrument("xom", "XOM", "Exxon Mobil", "USD", InstrumentType.Stock, "US30231G1022", "XOM", "NYQ", "US"));
        parsed.Instruments.Add(new ImportedInstrument("lkoh", "LKOD", "Lukoil GDR", "USD", InstrumentType.Stock, "US69343P1057", Exchange: "IOB", Country: "US"));
        parsed.Transactions.Add(new ImportedTransaction
        {
            ExternalId = "x1", Type = TransactionType.Buy, Date = new DateTime(2026, 3, 3), CashKey = "a-cash", SecuritiesKey = "a-sec", InstrumentKey = "vwce",
            Quantity = 1, Price = 110, PriceCurrency = "EUR", GrossAmount = 110, Currency = "EUR",
        });

        await host.Import.CommitAsync(new ImportCommitRequest { OwnerUserId = admin.Id, FileName = "x", Parsed = parsed, ResolveInstrumentsOnline = false });

        var account = Assert.Single(await host.Access.GetOwnAccountsAsync(admin.Id));
        Assert.Equal(vwce.Id, Assert.Single(await host.Get<ITransactionRepository>().GetByBrokerAccountsAsync([account.Id])).InstrumentId);
        Assert.Equal(("US7960508882", "KR"), ((await repo.GetByIdAsync(smsn.Id))!.Isin, (await repo.GetByIdAsync(smsn.Id))!.Country));
        Assert.Equal(("US30231G1022", "NL"), ((await repo.GetByIdAsync(xom.Id))!.Isin, (await repo.GetByIdAsync(xom.Id))!.Country));
        var lukoil = await repo.GetByIsinAsync("US69343P1057", admin.Id);
        Assert.Null(lukoil!.Country); // kwit z Londynu: US to kraj depozytariusza - kraj spółki ustali rejestr spółek
    }

    [Fact]
    public async Task Manually_entered_isin_with_a_wrong_check_digit_is_rejected()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var aapl = await host.AddInstrumentAsync("AAPL", 230m, "USD", exchange: "NMS", name: "Apple Inc.");
        var input = new InstrumentInput { Symbol = "AAPL", Name = "Apple Inc.", Currency = "USD", QuoteSymbol = "AAPL", Exchange = "NMS", Isin = "US0378331006" };

        var error = await Assert.ThrowsAsync<DomainException>(() => host.Instruments.UpdateAsync(admin.Id, aapl.Id, input));

        Assert.Contains("nieprawidłowy", error.Message, StringComparison.Ordinal);
        input.Isin = "US0378331005";
        Assert.Equal(("US0378331005", "US"), ((await host.Instruments.UpdateAsync(admin.Id, aapl.Id, input)).Isin,
            (await host.Get<IInstrumentRepository>().GetByIdAsync(aapl.Id))!.Country));
    }
}
