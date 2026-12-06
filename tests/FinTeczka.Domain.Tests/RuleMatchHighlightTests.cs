using FinTeczka.Domain.Budget;

namespace FinTeczka.Domain.Tests;

/// <summary>Zaznaczenie fragmentu, do którego pasuje wzorzec reguły - w oryginalnym tekście, mimo porównania bez wielkości liter i polskich znaków.</summary>
public class RuleMatchHighlightTests
{
    private static string? Marked(string text, string pattern, bool wholeWord) =>
        BankTransactionClassifier.FindMatch(text, pattern, wholeWord) is { } m ? text.Substring(m.Start, m.Length) : null;

    [Theory]
    [InlineData("CARD PAYMENT Allegro Poznan", "allegro", "Allegro")]
    [InlineData("Płatność kartą ŻABKA Z1234 Łódź", "zabka", "ŻABKA")]
    [InlineData("Przelew do  LODZ  WODOCIĄGI", "lodz wodociagi", "LODZ  WODOCIĄGI")]
    [InlineData("ebok.myorlen.pl faktura", "myorlen", "myorlen")]
    [InlineData("BLIK Anna Kowalska Za pizzę 🍕 i 🎉", "anna kowalska", "Anna Kowalska")] // emoji (para zastępcza) wcześniej wywracało stronę
    [InlineData("Prezent 🎁 dla Ani", "dla ani", "dla Ani")]
    [InlineData("🍕pizza🍕", "pizza", "pizza")]
    public void Marks_the_original_fragment_ignoring_case_polish_letters_and_spacing(string text, string pattern, string expected) =>
        Assert.Equal(expected, Marked(text, pattern, wholeWord: true));

    [Fact]
    public void Whole_word_rules_skip_fragments_of_longer_words_and_mark_the_first_whole_occurrence()
    {
        Assert.Null(Marked("ALLEGROLOKALNIE zakup", "allegro", wholeWord: true));
        Assert.Equal("allegro", Marked("allegrolokalnie oraz allegro.pl", "Allegro", wholeWord: true));
        Assert.Equal("ALLEGRO", Marked("ALLEGROLOKALNIE zakup", "allegro", wholeWord: false)); // reguły rodzaju - fragment tekstu
        Assert.Null(Marked("Biedronka", "lidl", wholeWord: false));
        Assert.Null(BankTransactionClassifier.FindMatch(null, "lidl", wholeWord: false));
    }

    [Theory]
    [InlineData("SPOTIFYAB STOCKHOLM", "spotify%", true, "SPOTIFYAB")] // % na końcu - słowo zaczynające się od wzorca, zaznaczone całe
    [InlineData("Płatność Spotify P1234", "Spotify%", true, "Spotify")]
    [InlineData("NETFLIX.COM", "%flix", true, "NETFLIX")] // % na początku - słowo kończące się wzorcem
    [InlineData("Przelew od Anna Kowalska za obiad", "przelew%kowalska", true, "Przelew od Anna Kowalska")] // % w środku - cokolwiek pomiędzy
    [InlineData("ALLEGROLOKALNIE zakup", "%lokal%", true, "ALLEGROLOKALNIE")]
    public void Percent_matches_any_sequence_like_in_sql(string text, string pattern, bool wholeWord, string expected) =>
        Assert.Equal(expected, Marked(text, pattern, wholeWord));

    [Fact]
    public void Percent_keeps_the_word_boundary_on_the_side_without_it()
    {
        Assert.Null(Marked("MYSPOTIFY abonament", "spotify%", wholeWord: true)); // początek słowa obowiązuje
        Assert.Null(Marked("netflixpl", "%flix", wholeWord: true)); // koniec słowa obowiązuje
        Assert.Equal("SPOTIFY", Marked("MYSPOTIFY abonament", "spotify%", wholeWord: false)); // reguły rodzaju - fragment
        Assert.Equal(7, BankTransactionClassifier.PatternLength(" Spotify% "));
        Assert.Equal(0, BankTransactionClassifier.PatternLength("%%"));
        Assert.False(BankTransactionClassifier.MatchesText("cokolwiek", "%", wholeWord: false)); // sam % niczego nie łapie

        var rule = new BankCategoryRule { Match = BankRuleMatch.Text, Pattern = "Spotify%", CategoryKey = "leisure.streaming" };
        Assert.True(rule.Matches(new BankTransaction { Description = "CARD PAYMENT SPOTIFYAB" }));
        Assert.False(rule.Matches(new BankTransaction { Description = "CARD PAYMENT MYSPOTIFY" }));
        Assert.False(new BankCategoryRule { Match = BankRuleMatch.Text, Pattern = "sp%", CategoryKey = "x" }.Matches(new BankTransaction { Description = "spar" })); // za krótki
        Assert.True(new BankRule { Match = BankRuleMatch.Text, Pattern = "przelew%oszczednosc", Action = BankRuleAction.Transfer }
            .Matches(new BankTransaction { Description = "Przelew na konto oszczędnościowe" }));
    }
}
