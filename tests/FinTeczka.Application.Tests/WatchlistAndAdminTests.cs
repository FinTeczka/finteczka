using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Instruments;

namespace FinTeczka.Application.Tests;

public class WatchlistAndAdminTests
{
    [Fact]
    public async Task Each_user_has_own_watchlist_started_from_the_default_one()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var ola = await host.RegisterAsync("ola");
        var wig = await host.AddInstrumentAsync("WIG20.WA", 2400m, "PLN", "INDEX", "WSE");
        var jnj = await host.AddInstrumentAsync("JNJ", 150m, "USD");
        wig.IsWatched = true; // lista domyślna (wcześniej: wspólna)
        await host.Get<IInstrumentRepository>().UpdateAsync(wig);
        var watchlist = host.Get<WatchlistService>();

        // Pierwsze użycie - kopia listy domyślnej; dalej każdy zmienia tylko swoją.
        Assert.Equal(["WIG20"], (await watchlist.GetAsync(jan.Id)).Select(i => i.Symbol));
        await watchlist.SetAsync(jan.Id, jnj.Id, true);
        await watchlist.SetAsync(ola.Id, wig.Id, false);

        Assert.Equal(["WIG20", "JNJ"], (await watchlist.GetAsync(jan.Id)).Select(i => i.Symbol));
        Assert.Empty(await watchlist.GetAsync(ola.Id)); // wyczyszczona lista nie wraca do domyślnej
        Assert.Equal([jnj.Id], (await watchlist.GetIdsAsync(jan.Id)).Where(id => id == jnj.Id));
    }

    [Fact]
    public async Task Default_watchlist_is_seeded_once_and_deleted_items_do_not_come_back()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var market = host.Get<MarketDataService>();
        var repo = host.Get<IInstrumentRepository>();

        await market.EnsureDefaultWatchlistAsync();
        Assert.Equal(MarketDataService.DefaultWatchlist.Count, (await repo.GetAllAsync()).Count(i => i.IsWatched));
        var nikkei = await repo.GetByQuoteSymbolAsync("^N225");
        await host.Instruments.DeleteAsync(admin.Id, nikkei!.Id);

        await market.EnsureDefaultWatchlistAsync(); // kolejny start aplikacji

        Assert.Null(await repo.GetByQuoteSymbolAsync("^N225"));
    }

    [Fact]
    public async Task Database_seeded_before_the_marker_keeps_its_watchlist_without_recreating_deleted_items()
    {
        using var host = new TestHost();
        await host.AddInstrumentAsync("WIG20.WA", 2400m, "PLN", "INDEX", "WSE");

        await host.Get<MarketDataService>().EnsureDefaultWatchlistAsync();

        Assert.Null(await host.Get<IInstrumentRepository>().GetByQuoteSymbolAsync("^N225"));
    }

    [Fact]
    public async Task Quotes_are_refreshed_once_for_instruments_watched_by_anyone()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var ola = await host.RegisterAsync("ola");
        var jnj = await host.AddInstrumentAsync("JNJ", 150m, "USD");
        var watchlist = host.Get<WatchlistService>();
        var market = host.Get<MarketDataService>();

        await watchlist.SetAsync(jan.Id, jnj.Id, true);
        await watchlist.SetAsync(ola.Id, jnj.Id, true);
        Assert.Single(await market.GetRefreshSetAsync(), i => i.Id == jnj.Id);

        await watchlist.SetAsync(jan.Id, jnj.Id, false);
        Assert.Contains(await market.GetRefreshSetAsync(), i => i.Id == jnj.Id); // nadal na liście Oli
        await watchlist.SetAsync(ola.Id, jnj.Id, false);
        Assert.DoesNotContain(await market.GetRefreshSetAsync(), i => i.Id == jnj.Id);
    }

    [Fact]
    public async Task New_quote_symbol_drops_the_old_price_and_requests_a_quote_refresh_at_once()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var etf = await host.AddInstrumentAsync("V80A", 30m, "EUR", type: "ETF", exchange: "GER");
        var input = InstrumentService.ToInput(etf);
        input.QuoteSymbol = "V80A.DE";
        var refresh = host.Get<BackgroundSignals>().WaitForQuoteRefreshAsync(TimeSpan.FromSeconds(30), CancellationToken.None);

        await host.Instruments.UpdateAsync(admin.Id, etf.Id, input);

        Assert.Same(refresh, await Task.WhenAny(refresh, Task.Delay(TimeSpan.FromSeconds(5)))); // bez czekania na kolejny cykl odświeżania
        var saved = (await host.Get<IInstrumentRepository>().GetByIdAsync(etf.Id))!;
        Assert.Equal(("V80A.DE", null, null), (saved.QuoteSymbol, saved.LastPrice, saved.HistoryLoadedFrom));
    }

    [Fact]
    public async Task Only_admin_changes_or_deletes_shared_instruments_everyone_may_add()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin"); // pierwszy użytkownik jest administratorem
        var user = await host.RegisterAsync("jan");
        var jnj = await host.AddInstrumentAsync("JNJ", 150m, "USD");
        var input = InstrumentService.ToInput(jnj);
        input.QuoteSymbol = "JNJ.DE";

        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Instruments.UpdateAsync(user.Id, jnj.Id, input));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Instruments.DeleteAsync(user.Id, jnj.Id));
        Assert.Equal("JNJ", (await host.Get<IInstrumentRepository>().GetByIdAsync(jnj.Id))!.QuoteSymbol);

        await host.Instruments.UpdateAsync(admin.Id, jnj.Id, input);
        Assert.Equal("JNJ.DE", (await host.Get<IInstrumentRepository>().GetByIdAsync(jnj.Id))!.QuoteSymbol);

        // Własny instrument doda każdy, ale nie na listę domyślną innych użytkowników.
        var fund = await host.Instruments.CreateManualAsync(user.Id, new InstrumentInput { Symbol = "FUND1", Name = "Fundusz", Currency = "PLN", Type = InstrumentType.Fund, IsWatched = true });
        Assert.False(fund.IsWatched);
        await host.Instruments.DeleteAsync(admin.Id, fund.Id);
        Assert.Null(await host.Get<IInstrumentRepository>().GetByIdAsync(fund.Id));
    }

    [Fact]
    public async Task Manual_entry_of_a_regular_user_is_private_so_imports_of_others_do_not_bind_to_it()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var user = await host.RegisterAsync("jan");
        var ola = await host.RegisterAsync("ola");
        var repository = host.Get<IInstrumentRepository>();

        var fake = await host.Instruments.CreateManualAsync(user.Id, new InstrumentInput
        {
            Symbol = "AAPL", Name = "Apple", Isin = "US0378331005", Country = "PL", Currency = "PLN", Type = InstrumentType.Stock,
        });
        var byAdmin = await host.Instruments.CreateManualAsync(admin.Id, new InstrumentInput
        {
            Symbol = "FUND2", Name = "Fundusz", Isin = "PLFUND000001", Currency = "PLN", Type = InstrumentType.Fund,
        });

        // Wpis użytkownika zostaje z jego ISIN-em, ale jest prywatny - wyszukiwanie w bazie głównej i u innych go nie znajduje.
        Assert.Equal((user.Id, "US0378331005", false), (fake.OwnerUserId, fake.Isin, fake.NeedsReview));
        Assert.Null(await repository.GetByIsinAsync("US0378331005"));
        Assert.Null(await repository.GetByIsinAsync("US0378331005", ola.Id));
        Assert.Equal(fake.Id, (await repository.GetByIsinAsync("US0378331005", user.Id))!.Id);
        Assert.Null(await host.Instruments.GetForUserAsync(ola.Id, fake.Id));
        Assert.DoesNotContain(await host.Instruments.GetVisibleAsync(ola.Id), i => i.Id == fake.Id);
        Assert.Contains(await host.Instruments.GetVisibleAsync(admin.Id), i => i.Id == fake.Id); // administrator widzi, żeby porządkować
        Assert.Equal(("PLFUND000001", (Guid?)null), (byAdmin.Isin, byAdmin.OwnerUserId));
    }
}
