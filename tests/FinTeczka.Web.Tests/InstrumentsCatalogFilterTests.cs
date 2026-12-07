using FinTeczka.Domain.Instruments;
using FinTeczka.Web.Services;

namespace FinTeczka.Web.Tests;

public sealed class InstrumentsCatalogFilterTests
{
    private static readonly DateOnly Today = new(2026, 6, 15);

    private static Instrument Make(string symbol, InstrumentType type, DateOnly? expiry = null, bool needsReview = false, string? name = null, string? isin = null) => new()
    {
        Id = Guid.NewGuid(),
        Symbol = symbol,
        Name = name ?? symbol,
        Isin = isin,
        Type = type,
        Currency = "USD",
        NeedsReview = needsReview,
        UnderlyingSymbol = expiry is not null ? "NVDA" : null,
        OptionRight = expiry is not null ? OptionRight.Call : null,
        StrikePrice = expiry is not null ? 150m : null,
        ExpiryDate = expiry,
        ContractMultiplier = expiry is not null ? 100m : null,
    };

    [Fact]
    public void Expired_options_are_hidden_by_default_and_button_filters_strictly_to_expired_options_even_when_type_filter_is_active()
    {
        var stock = Make("AAPL", InstrumentType.Stock);
        var activeOption = Make("NVDA 260717C150", InstrumentType.Option, Today.AddDays(30));
        var expiredOption = Make("NVDA 260515C150", InstrumentType.Option, Today.AddDays(-30));
        var all = new[] { stock, activeOption, expiredOption };

        var defaultOptions = new InstrumentsCatalogFilter.Options(
            Today, new HashSet<Guid>(), new HashSet<Guid>(), new HashSet<InstrumentType> { InstrumentType.Stock },
            HeldOnly: false, ShowUnheldBonds: false, ExpiredOptionsOnly: false, ReviewOnly: false, Text: null);

        Assert.Equal([stock.Id], InstrumentsCatalogFilter.Apply(all, defaultOptions).Select(i => i.Id));
        Assert.Equal(1, InstrumentsCatalogFilter.CountExpiredOptions(all, new HashSet<Guid>(), heldOnly: false, Today));

        var expiredOnly = defaultOptions with { ExpiredOptionsOnly = true };
        Assert.Equal([expiredOption.Id], InstrumentsCatalogFilter.Apply(all, expiredOnly).Select(i => i.Id));
    }

    [Fact]
    public void Held_only_filters_to_currently_held_instruments_and_recomputes_type_and_expired_counts()
    {
        var heldStock = Make("AAPL", InstrumentType.Stock);
        var unheldStock = Make("MSFT", InstrumentType.Stock);
        var heldEtf = Make("VWCE", InstrumentType.Etf);
        var heldBond = Make("EDO0636", InstrumentType.TreasuryBond);
        var unheldBond = Make("EDO0536", InstrumentType.TreasuryBond);
        var closedExpiredOption = Make("NVDA 260515C150", InstrumentType.Option, Today.AddDays(-30));
        var unclosedExpiredOption = Make("AMD 260515C120", InstrumentType.Option, Today.AddDays(-30));
        var all = new[] { heldStock, unheldStock, heldEtf, heldBond, unheldBond, closedExpiredOption, unclosedExpiredOption };
        var heldIds = new HashSet<Guid> { heldStock.Id, heldEtf.Id, heldBond.Id, unclosedExpiredOption.Id };
        var heldBondIds = new HashSet<Guid> { heldBond.Id };

        Assert.Equal(3, InstrumentsCatalogFilter.CountHeld(all, heldIds, Today));

        var heldOptions = new InstrumentsCatalogFilter.Options(
            Today, heldIds, heldBondIds, new HashSet<InstrumentType>(),
            HeldOnly: true, ShowUnheldBonds: true, ExpiredOptionsOnly: false, ReviewOnly: false, Text: null);

        // Nawet przy ShowUnheldBonds = true tryb „Posiadane” pokazuje wyłącznie posiadane aktywne walory.
        Assert.Equal([heldStock.Id, heldEtf.Id, heldBond.Id], InstrumentsCatalogFilter.Apply(all, heldOptions).Select(i => i.Id));
        Assert.Equal(
            [(InstrumentType.Stock, 1), (InstrumentType.Etf, 1), (InstrumentType.TreasuryBond, 1)],
            InstrumentsCatalogFilter.CountTypes(all, heldOptions));

        // Połączenie „Posiadane” z rodzajem zawęża do posiadanych danego rodzaju.
        var heldStocks = heldOptions with { TypeFilter = new HashSet<InstrumentType> { InstrumentType.Stock } };
        Assert.Equal([heldStock.Id], InstrumentsCatalogFilter.Apply(all, heldStocks).Select(i => i.Id));

        // W trybie „Posiadane” licznik i filtr wygasłych opcji obejmują tylko nadal otwarte wygasłe opcje.
        Assert.Equal(1, InstrumentsCatalogFilter.CountExpiredOptions(all, heldIds, heldOnly: true, Today));
        var heldExpired = heldOptions with { ExpiredOptionsOnly = true };
        Assert.Equal([unclosedExpiredOption.Id], InstrumentsCatalogFilter.Apply(all, heldExpired).Select(i => i.Id));
    }

    [Fact]
    public void Unheld_treasury_bonds_are_hidden_unless_explicitly_enabled_outside_held_only_mode()
    {
        var heldBond = Make("EDO0636", InstrumentType.TreasuryBond);
        var unheldBond = Make("EDO0536", InstrumentType.TreasuryBond);
        var stock = Make("AAPL", InstrumentType.Stock);
        var all = new[] { heldBond, unheldBond, stock };
        var heldBondIds = new HashSet<Guid> { heldBond.Id };

        var hidden = new InstrumentsCatalogFilter.Options(
            Today, new HashSet<Guid> { heldBond.Id }, heldBondIds, new HashSet<InstrumentType>(),
            HeldOnly: false, ShowUnheldBonds: false, ExpiredOptionsOnly: false, ReviewOnly: false, Text: null);
        Assert.Equal([heldBond.Id, stock.Id], InstrumentsCatalogFilter.Apply(all, hidden).Select(i => i.Id));

        var shown = hidden with { ShowUnheldBonds = true };
        Assert.Equal([heldBond.Id, unheldBond.Id, stock.Id], InstrumentsCatalogFilter.Apply(all, shown).Select(i => i.Id));
    }

    [Fact]
    public void Text_filter_matches_symbol_name_and_isin_also_in_expired_options_mode()
    {
        var nvda = Make("NVDA 260515C150", InstrumentType.Option, Today.AddDays(-30), name: "Opcja Nvidia", isin: "US67066G1040");
        var amd = Make("AMD 260515C120", InstrumentType.Option, Today.AddDays(-30), name: "Opcja AMD", isin: "US0079031078");
        var all = new[] { nvda, amd };

        var baseOptions = new InstrumentsCatalogFilter.Options(
            Today, new HashSet<Guid>(), new HashSet<Guid>(), new HashSet<InstrumentType>(),
            HeldOnly: false, ShowUnheldBonds: false, ExpiredOptionsOnly: true, ReviewOnly: false, Text: null);

        Assert.Equal([nvda.Id], InstrumentsCatalogFilter.Apply(all, baseOptions with { Text = "nvda" }).Select(i => i.Id));
        Assert.Equal([nvda.Id], InstrumentsCatalogFilter.Apply(all, baseOptions with { Text = "Nvidia" }).Select(i => i.Id));
        Assert.Equal([amd.Id], InstrumentsCatalogFilter.Apply(all, baseOptions with { Text = "US007903" }).Select(i => i.Id));
    }

    [Fact]
    public void Review_only_shows_all_manual_items_needing_review_regardless_of_held_type_and_expired_filters()
    {
        var heldStock = Make("AAPL", InstrumentType.Stock);
        var unheldManualStock = Make("PRIV1", InstrumentType.Stock, needsReview: true, name: "Prywatna spółka");
        var unheldManualExpired = Make("OLDOPT", InstrumentType.Option, Today.AddDays(-10), needsReview: true, name: "Stara opcja");
        var all = new[] { heldStock, unheldManualStock, unheldManualExpired };

        var review = new InstrumentsCatalogFilter.Options(
            Today, new HashSet<Guid> { heldStock.Id }, new HashSet<Guid>(), new HashSet<InstrumentType> { InstrumentType.Etf },
            HeldOnly: true, ShowUnheldBonds: false, ExpiredOptionsOnly: true, ReviewOnly: true, Text: null);

        Assert.Equal([unheldManualStock.Id, unheldManualExpired.Id], InstrumentsCatalogFilter.Apply(all, review).Select(i => i.Id));
        Assert.Equal([unheldManualStock.Id], InstrumentsCatalogFilter.Apply(all, review with { Text = "Prywatna" }).Select(i => i.Id));
    }
}
