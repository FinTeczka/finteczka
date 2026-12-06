using FinTeczka.Application.Services;
using FinTeczka.Domain.Instruments;

namespace FinTeczka.Application.Tests;

public class InstrumentQuickSearchTests
{
    private static readonly Instrument[] Catalog =
    [
        new() { Symbol = "AAPL", Name = "Apple Inc.", QuoteSymbol = "AAPL", Isin = "US0378331005" },
        new() { Symbol = "PKN", Name = "Orlen", QuoteSymbol = "PKN.WA" },
        new() { Symbol = "GOOGL", Name = "Alphabet Inc. Class A", QuoteSymbol = "GOOGL" },
        new() { Symbol = "ALE", Name = "Allegro.eu", QuoteSymbol = "ALE.WA" },
        new() { Symbol = "ETFBW20TR", Name = "Beta ETF WIG20TR", QuoteSymbol = "ETFBW20TR.WA" },
        new() { Symbol = "FROG", Name = "Żabka Group", QuoteSymbol = "FROG.WA" },
        new() { Symbol = "LDZ", Name = "Łódzka Spółka Testowa", QuoteSymbol = null },
    ];

    private static string[] Symbols(string text) => InstrumentQuickSearch.Find(Catalog, text).Select(i => i.Symbol).ToArray();

    [Fact]
    public void First_letter_lists_every_instrument_whose_symbol_or_name_starts_with_it_symbols_first()
    {
        // „a”: AAPL i ALE po symbolu, potem Alphabet (GOOGL) po nazwie; „Apple Inc.” nie trafia drugi raz, a „Beta ETF…” mimo „A” w środku - wcale.
        Assert.Equal(["AAPL", "ALE", "GOOGL"], Symbols("a"));
        Assert.Equal(["PKN"], Symbols("O")); // Orlen - po nazwie
        Assert.Equal(["PKN"], Symbols("pkn.w")); // symbol notowań
        Assert.Empty(Symbols("i")); // jedna litera - bez słów w środku nazwy („Inc.”)
        Assert.Empty(Symbols("   "));
    }

    [Fact]
    public void Longer_text_also_matches_words_inside_the_name_and_then_any_fragment()
    {
        Assert.Equal(["ETFBW20TR"], Symbols("wig")); // słowo w nazwie
        Assert.Equal(["AAPL", "GOOGL"], Symbols("in")); // „Inc.” od dwóch liter
        Assert.Equal(["ALE"], Symbols("legro")); // fragment od trzech liter
        Assert.Equal(["AAPL"], Symbols("0378331")); // fragment ISIN-u
    }

    [Fact]
    public void Polish_letters_match_their_plain_counterparts()
    {
        Assert.Equal(["FROG"], Symbols("z")); // „Żabka” od „z”
        Assert.Equal(["FROG"], Symbols("żab"));
        Assert.Equal(["LDZ"], Symbols("lodz")); // „ł” i „ó”
        Assert.Equal(["LDZ"], Symbols("ŁÓDZ"));
        Assert.Equal(["LDZ"], Symbols("spol")); // słowo „Spółka”
    }
}
