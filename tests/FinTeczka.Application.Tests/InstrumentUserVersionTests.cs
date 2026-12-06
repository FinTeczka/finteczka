using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Tests;

/// <summary>Opis.txt pkt 32: baza główna walorów i własne wersje użytkowników, które jej nie naruszają.</summary>
public class InstrumentUserVersionTests
{
    private static InstrumentInput With(Instrument instrument, Action<InstrumentInput> change)
    {
        var input = InstrumentService.ToInput(instrument);
        change(input);
        return input;
    }

    [Fact]
    public async Task User_version_changes_descriptive_data_only_for_that_user()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var ola = await host.RegisterAsync("ola");
        var pkn = await host.AddInstrumentAsync("PKN.WA", 60m, "PLN", exchange: "WSE", name: "Orlen");
        foreach (var user in new[] { jan, ola })
        {
            var account = await host.CreateAccountAsync(user.Id, "XTB");
            await host.DepositAsync(user.Id, account, 1000m, new DateTime(2025, 9, 1));
            await host.TradeAsync(user.Id, account, pkn, TransactionType.Buy, 10, 50m, new DateTime(2025, 9, 2));
        }

        await host.Instruments.SaveUserVersionAsync(jan.Id, pkn.Id, With(pkn, i => (i.Name, i.Sector, i.Country) = ("Orlen - moje", "Energia", "CZ")));

        var janHolding = Assert.Single((await host.Portfolio.GetSnapshotAsync(jan.Id, jan.Id)).Holdings);
        Assert.Equal(("Orlen - moje", "Energia", "CZ", 600m), (janHolding.Instrument.Name, janHolding.Instrument.Sector, janHolding.Instrument.Country, janHolding.ValuePln));
        Assert.Equal("Orlen", Assert.Single((await host.Portfolio.GetSnapshotAsync(ola.Id, ola.Id)).Holdings).Instrument.Name);
        var master = (await host.Instruments.GetAsync(pkn.Id))!;
        Assert.Equal(("Orlen", (string?)null), (master.Name, master.Sector)); // baza główna bez zmian
        var version = (await host.Instruments.GetUserVersionAsync(jan.Id, pkn.Id))!;
        Assert.Equal(((string?)null, "Orlen - moje", (Guid?)null), (version.Symbol, version.Name, version.QuoteInstrumentId)); // niezmienione pola idą za bazą

        // Te same dane co w bazie głównej - wersja znika.
        await host.Instruments.SaveUserVersionAsync(jan.Id, pkn.Id, InstrumentService.ToInput(master));
        Assert.Null(await host.Instruments.GetUserVersionAsync(jan.Id, pkn.Id));
        Assert.Equal("Orlen", (await host.Instruments.GetForUserAsync(jan.Id, pkn.Id))!.Name);
    }

    [Fact]
    public async Task Another_listing_from_yahoo_prices_the_users_positions_converted_to_the_instrument_currency()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var ola = await host.RegisterAsync("ola");
        var london = await host.AddInstrumentAsync("XYZ.L", 10m, "GBP", exchange: "LSE");
        await host.Get<FxService>().EnsureRatesAsync(["EUR", "GBP"], TestHost.Today.AddDays(-20), TestHost.Today);
        var account = await host.CreateAccountAsync(jan.Id, "IBKR", BrokerKind.InteractiveBrokers, AccountWrapper.Standard, "GBP");
        await host.DepositAsync(jan.Id, account, 1000m, new DateTime(2025, 9, 1), "GBP");
        await host.TradeAsync(jan.Id, account, london, TransactionType.Buy, 10, 9m, new DateTime(2025, 9, 2), cashCurrency: "GBP");
        host.Quotes.Set("XYZ.DE", 12m, "EUR", exchange: "GER");

        await host.Instruments.SaveUserVersionAsync(jan.Id, london.Id, With(london, i => i.QuoteSymbol = "XYZ.DE"));

        var source = (await host.Get<IInstrumentRepository>().GetByQuoteSymbolAsync("XYZ.DE"))!;
        Assert.Equal(("EUR", (Guid?)null), (source.Currency, source.OwnerUserId)); // walor z Yahoo trafia do bazy głównej
        Assert.Equal(source.Id, (await host.Instruments.GetUserVersionAsync(jan.Id, london.Id))!.QuoteInstrumentId);
        // Kurs z Frankfurtu w funtach: 12 EUR × 4,30 / 5,00 = 10,32 GBP; waluta waloru i koszt zakupu bez zmian.
        var view = (await host.Instruments.GetForUserAsync(jan.Id, london.Id))!;
        Assert.Equal(("XYZ.DE", "GBP", 10.32m), (view.QuoteSymbol, view.Currency, view.LastPrice));
        var holding = Assert.Single((await host.Portfolio.GetSnapshotAsync(jan.Id, jan.Id)).Holdings);
        Assert.Equal((10.32m, 516.00m), (holding.Price, holding.ValuePln));
        Assert.Equal(10m, (await host.Instruments.GetForUserAsync(ola.Id, london.Id))!.LastPrice); // u innych - Londyn

        await host.Get<IPriceHistoryRepository>().UpsertAsync([new PricePoint { InstrumentId = source.Id, Date = new DateOnly(2025, 10, 1), Close = 11m }]);
        var history = await host.Get<InstrumentCatalog>().GetHistoryAsync(jan.Id, london.Id);
        Assert.Equal([(new DateOnly(2025, 10, 1), 9.46m)], history.Select(p => (p.Date, p.Close)));
        Assert.Contains(await host.Get<MarketDataService>().GetRefreshSetAsync(), i => i.Id == source.Id); // notowania źródła są odświeżane

        await host.Instruments.ResetUserVersionAsync(jan.Id, london.Id);
        Assert.Equal(10m, (await host.Instruments.GetForUserAsync(jan.Id, london.Id))!.LastPrice);
        Assert.NotNull(await host.Instruments.GetAsync(source.Id)); // walor z bazy głównej zostaje
    }

    [Fact]
    public async Task Symbol_unknown_to_yahoo_creates_a_private_copy_with_own_quotes_removed_on_reset()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var ola = await host.RegisterAsync("ola");
        var pkn = await host.AddInstrumentAsync("PKN.WA", 60m, "PLN", exchange: "WSE");

        await host.Instruments.SaveUserVersionAsync(jan.Id, pkn.Id, With(pkn, i => (i.QuoteSymbol, i.BackupQuoteFormula) = ("ORLEN-WLASNY", "WSE:PKN")));

        var copyId = (await host.Instruments.GetUserVersionAsync(jan.Id, pkn.Id))!.QuoteInstrumentId!.Value;
        var copy = (await host.Instruments.GetAsync(copyId))!;
        Assert.Equal((jan.Id, "ORLEN-WLASNY", """=GOOGLEFINANCE("WSE:PKN")"""), (copy.OwnerUserId!.Value, copy.QuoteSymbol, copy.BackupQuoteFormula));
        Assert.Null(await host.Instruments.GetForUserAsync(ola.Id, copyId));
        var view = (await host.Instruments.GetForUserAsync(jan.Id, pkn.Id))!;
        Assert.Equal(("ORLEN-WLASNY", (decimal?)null), (view.QuoteSymbol, view.LastPrice)); // własne notowania - jeszcze żadnych
        Assert.DoesNotContain(await host.Instruments.GetVisibleAsync(jan.Id), i => i.Id == copyId); // kopia nie jest osobną pozycją katalogu
        var form = await host.Instruments.GetUserVersionInputAsync(jan.Id, pkn.Id);
        Assert.Equal(("ORLEN-WLASNY", """=GOOGLEFINANCE("WSE:PKN")"""), (form.QuoteSymbol, form.BackupQuoteFormula)); // ponowna edycja nie gubi formuły

        await host.Instruments.ResetUserVersionAsync(jan.Id, pkn.Id);
        Assert.Null(await host.Instruments.GetAsync(copyId));
        Assert.Equal(60m, (await host.Instruments.GetForUserAsync(jan.Id, pkn.Id))!.LastPrice);

        // Sama formuła zapasowa też jest „własnymi notowaniami” - kopia z tym samym symbolem Yahoo.
        await host.Instruments.SaveUserVersionAsync(jan.Id, pkn.Id, With(pkn, i => i.BackupQuoteFormula = "WSE:PKN"));
        var formulaCopy = (await host.Instruments.GetAsync((await host.Instruments.GetUserVersionAsync(jan.Id, pkn.Id))!.QuoteInstrumentId!.Value))!;
        Assert.Equal((jan.Id, "PKN.WA"), (formulaCopy.OwnerUserId!.Value, formulaCopy.QuoteSymbol));
    }

    [Fact]
    public async Task Versions_follow_merge_disappear_with_the_instrument_and_demo_cannot_create_them()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var jan = await host.RegisterAsync("jan");
        var target = await host.AddInstrumentAsync("CDR.WA", 300m, "PLN", exchange: "WSE", name: "CD Projekt");
        var duplicate = await host.Instruments.CreateManualAsync(admin.Id, new InstrumentInput { Symbol = "CDR", Name = "CD Projekt (ręcznie)", Currency = "PLN" });
        await host.Instruments.SaveUserVersionAsync(jan.Id, duplicate.Id, With(duplicate, i => i.Sector = "Gry"));

        await host.Instruments.MergeAsync(admin.Id, duplicate.Id, target.Id);
        Assert.Equal("Gry", (await host.Instruments.GetUserVersionAsync(jan.Id, target.Id))!.Sector);
        Assert.Equal("Gry", (await host.Instruments.GetForUserAsync(jan.Id, target.Id))!.Sector);

        var other = await host.AddInstrumentAsync("ABC", 10m, "USD");
        await host.Instruments.SaveUserVersionAsync(jan.Id, other.Id, With(other, i => i.Name = "Moje ABC"));
        await host.Instruments.DeleteAsync(admin.Id, other.Id);
        Assert.Null(await host.Instruments.GetUserVersionAsync(jan.Id, other.Id));

        await host.Get<DemoAccountService>().SetEnabledAsync(admin.Id, true);
        var demo = (await host.Users.GetAllAsync()).Single(u => u.IsDemo);
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Instruments.SaveUserVersionAsync(demo.Id, target.Id, With(target, i => i.Name = "X")));
        var bond = await host.Instruments.CreateManualAsync(admin.Id, new InstrumentInput { Symbol = "EDO0435", Name = "EDO", Currency = "PLN", Type = InstrumentType.TreasuryBond });
        await Assert.ThrowsAsync<DomainException>(() => host.Instruments.SaveUserVersionAsync(jan.Id, bond.Id, With(bond, i => i.Name = "Moje EDO")));
    }
}
