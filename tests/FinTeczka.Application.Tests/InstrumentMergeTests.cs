using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Tests;

public class InstrumentMergeTests
{
    [Fact]
    public async Task Manual_entry_of_a_regular_user_is_private_until_the_administrator_moves_it_to_the_main_catalog()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var jan = await host.RegisterAsync("jan");
        var ola = await host.RegisterAsync("ola");

        var manual = await host.Instruments.CreateManualAsync(jan.Id, new InstrumentInput { Symbol = "CDR", Name = "CD Projekt", Currency = "PLN" });
        var byAdmin = await host.Instruments.CreateManualAsync(admin.Id, new InstrumentInput { Symbol = "FUND1", Name = "Fundusz", Currency = "PLN", Type = InstrumentType.Fund });
        var fromSearch = await host.AddInstrumentAsync("PKN.WA", 60m, "PLN", exchange: "WSE");

        Assert.Equal((jan.Id, jan.Id, false), (manual.CreatedByUserId, manual.OwnerUserId, manual.NeedsReview));
        Assert.Equal((admin.Id, (Guid?)null), (byAdmin.CreatedByUserId, byAdmin.OwnerUserId));
        Assert.Equal(((Guid?)null, (Guid?)null), (fromSearch.CreatedByUserId, fromSearch.OwnerUserId));

        // Swój walor prywatny autor zmienia sam; inny użytkownik go nie widzi ani nie zmieni, administrator - tak.
        await host.Instruments.UpdateAsync(jan.Id, manual.Id, new InstrumentInput { Symbol = "CDR", Name = "CD Projekt SA", Currency = "PLN", Country = "PL" });
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Instruments.UpdateAsync(ola.Id, manual.Id, new InstrumentInput { Symbol = "CDR", Name = "X", Currency = "PLN" }));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Instruments.UpdateAsync(jan.Id, fromSearch.Id, new InstrumentInput { Symbol = "PKN", Name = "X", Currency = "PLN" }));
        Assert.Null(await host.Instruments.GetForUserAsync(ola.Id, manual.Id));
        var ownAccount = await host.CreateAccountAsync(ola.Id, "XTB");
        await host.DepositAsync(ola.Id, ownAccount, 1000m, new DateTime(2025, 9, 1));
        await Assert.ThrowsAsync<DomainException>(() => host.TradeAsync(ola.Id, ownAccount, manual, TransactionType.Buy, 1, 100m, new DateTime(2025, 9, 2)));

        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Instruments.PromoteAsync(jan.Id, manual.Id));
        await host.Instruments.PromoteAsync(admin.Id, manual.Id);
        var promoted = (await host.Instruments.GetAsync(manual.Id))!;
        Assert.Equal(((Guid?)null, "CD Projekt SA", jan.Id), (promoted.OwnerUserId, promoted.Name, promoted.CreatedByUserId));
        Assert.NotNull(await host.Instruments.GetForUserAsync(ola.Id, manual.Id));
    }

    [Fact]
    public async Task Merging_moves_operations_of_all_users_watchlist_and_missing_history_then_removes_the_duplicate()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var jan = await host.RegisterAsync("jan");
        var ola = await host.RegisterAsync("ola");
        var target = await host.AddInstrumentAsync("CDR.WA", 300m, "PLN", exchange: "WSE", name: "CD Projekt");
        var duplicate = await host.Instruments.CreateManualAsync(admin.Id, new InstrumentInput
        {
            Symbol = "CDR", Name = "CD Projekt (ręcznie)", Currency = "PLN", Country = "PL", Sector = "Komunikacja i media",
        });

        // Jan i Ola operują na ręcznym wpisie z bazy głównej.
        var janAccount = await host.CreateAccountAsync(jan.Id, "XTB");
        var olaAccount = await host.CreateAccountAsync(ola.Id, "mBank");
        await host.DepositAsync(jan.Id, janAccount, 5000m, new DateTime(2025, 9, 1));
        await host.DepositAsync(ola.Id, olaAccount, 5000m, new DateTime(2025, 9, 1));
        await host.TradeAsync(jan.Id, janAccount, duplicate, TransactionType.Buy, 10, 250m, new DateTime(2025, 9, 2, 10, 0, 0));
        await host.TradeAsync(ola.Id, olaAccount, duplicate, TransactionType.Buy, 5, 260m, new DateTime(2025, 9, 2, 11, 0, 0));
        var watchlist = host.Get<WatchlistService>();
        await watchlist.SetAsync(jan.Id, duplicate.Id, true);
        await watchlist.SetAsync(ola.Id, duplicate.Id, true);
        await watchlist.SetAsync(ola.Id, target.Id, true);
        var prices = host.Get<IPriceHistoryRepository>();
        await prices.UpsertAsync(
        [
            new PricePoint { InstrumentId = target.Id, Date = new DateOnly(2025, 9, 2), Close = 255m },
            new PricePoint { InstrumentId = duplicate.Id, Date = new DateOnly(2025, 9, 1), Close = 248m }, // tylko w duplikacie
            new PricePoint { InstrumentId = duplicate.Id, Date = new DateOnly(2025, 9, 2), Close = 999m }, // walor docelowy ma ten dzień
        ]);

        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Instruments.MergeAsync(jan.Id, duplicate.Id, target.Id));
        await Assert.ThrowsAsync<DomainException>(() => host.Instruments.MergeAsync(admin.Id, duplicate.Id, duplicate.Id));
        var version = host.Get<AppEvents>().MarketVersion;

        var result = await host.Instruments.MergeAsync(admin.Id, duplicate.Id, target.Id);

        Assert.Equal(2, result.Transactions);
        Assert.Equal(1, result.PricePoints);
        Assert.Contains("sektor", result.FilledFields);
        Assert.Null(await host.Instruments.GetAsync(duplicate.Id));
        Assert.Empty(await prices.GetAsync(duplicate.Id));
        Assert.Equal([248m, 255m], (await prices.GetAsync(target.Id)).Select(p => p.Close));
        var merged = (await host.Instruments.GetAsync(target.Id))!;
        Assert.Equal("Komunikacja i media", merged.Sector);
        Assert.Equal("CDR.WA", merged.QuoteSymbol);
        Assert.True(host.Get<AppEvents>().MarketVersion > version);

        // Pozycje obu użytkowników są teraz na walorze docelowym (wycena po jego kursie), obserwowanie przeszło bez dubli.
        var janHolding = Assert.Single((await host.Portfolio.GetSnapshotAsync(jan.Id, jan.Id)).Holdings);
        Assert.Equal((target.Id, 10m, 3000m), (janHolding.Instrument.Id, janHolding.Quantity, janHolding.ValuePln));
        Assert.Equal(target.Id, Assert.Single((await host.Portfolio.GetSnapshotAsync(ola.Id, ola.Id)).Holdings).Instrument.Id);
        Assert.Equal([target.Id], await watchlist.GetIdsAsync(jan.Id));
        Assert.Equal([target.Id], await watchlist.GetIdsAsync(ola.Id));
    }

    [Fact]
    public async Task Instruments_in_different_currencies_or_bonds_are_not_merged()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var usd = await host.AddInstrumentAsync("AAPL", 230m, "USD");
        var pln = await host.Instruments.CreateManualAsync(admin.Id, new InstrumentInput { Symbol = "AAPL", Name = "Apple", Currency = "PLN" });
        var bond = await host.Instruments.CreateManualAsync(admin.Id, new InstrumentInput { Symbol = "EDO0435", Name = "EDO", Currency = "PLN", Type = InstrumentType.TreasuryBond });

        var currency = await Assert.ThrowsAsync<DomainException>(() => host.Instruments.MergeAsync(admin.Id, pln.Id, usd.Id));
        Assert.Contains("walucie", currency.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<DomainException>(() => host.Instruments.MergeAsync(admin.Id, bond.Id, pln.Id));
        Assert.NotNull(await host.Instruments.GetAsync(pln.Id));
    }

    [Fact]
    public async Task Main_catalog_entry_is_not_merged_into_a_private_instrument_of_one_user()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var jan = await host.RegisterAsync("jan");
        var ola = await host.RegisterAsync("ola");
        var shared = await host.AddInstrumentAsync("CDR.WA", 300m, "PLN", exchange: "WSE");
        var olaAccount = await host.CreateAccountAsync(ola.Id, "XTB");
        await host.DepositAsync(ola.Id, olaAccount, 1000m, new DateTime(2025, 9, 1));
        await host.TradeAsync(ola.Id, olaAccount, shared, TransactionType.Buy, 2, 300m, new DateTime(2025, 9, 2));
        var janPrivate = await host.Instruments.CreateManualAsync(jan.Id, new InstrumentInput { Symbol = "CDR", Name = "CD Projekt", Currency = "PLN" });

        // Operacje Oli trafiłyby na walor widoczny tylko dla Jana - scalenie odrzucone, oba walory zostają.
        var refused = await Assert.ThrowsAsync<DomainException>(() => host.Instruments.MergeAsync(admin.Id, shared.Id, janPrivate.Id));
        Assert.Contains("prywatny", refused.Message, StringComparison.Ordinal);
        Assert.NotNull(await host.Instruments.GetAsync(shared.Id));
        Assert.Single(await host.Transactions.GetAsync(ola.Id, ola.Id, new TransactionFilter { Type = TransactionType.Buy }), t => t.Transaction.InstrumentId == shared.Id);

        // W drugą stronę (prywatny duplikat do bazy głównej) - jak dotąd.
        await host.Instruments.MergeAsync(admin.Id, janPrivate.Id, shared.Id);
        Assert.Null(await host.Instruments.GetAsync(janPrivate.Id));
    }
}
