using FinTeczka.Domain.Budget;

namespace FinTeczka.Domain.Tests;

public class BankAmountFilterTests
{
    private static BankTransaction Tx(decimal amount, decimal? pln = null, string currency = "PLN") =>
        new() { Amount = amount, Currency = currency, AmountPln = pln ?? amount };

    [Theory]
    [InlineData("588,38", -588.38, true)]
    [InlineData("588.38", 588.38, true)] // wpływ też, kropka dziesiętna
    [InlineData("588,3", -588.38, false)]
    [InlineData("588", -588.38, true)] // cała złotówka
    [InlineData("588", -589.00, false)]
    [InlineData("2 560,85", -2560.85, true)] // spacja jako separator tysięcy
    [InlineData("-120", -120.50, true)] // znak wpisany przez pomyłkę nie przeszkadza
    [InlineData("100-200", -150, true)]
    [InlineData("200 - 100", -99.99, false)]
    [InlineData(">500", -500, true)]
    [InlineData("<50", -49.99, true)]
    [InlineData(">=1000", -999, false)]
    public void Amount_is_matched_without_sign(string text, decimal amount, bool expected) =>
        Assert.Equal(expected, BankAmountFilter.Parse(text)!.Matches(Tx(amount)));

    [Fact]
    public void Foreign_operation_matches_its_own_amount_or_the_amount_in_zloty()
    {
        var amazon = Tx(-588.38m, -2530.03m, "EUR");

        Assert.True(BankAmountFilter.Parse("588,38")!.Matches(amazon));
        Assert.True(BankAmountFilter.Parse("2530")!.Matches(amazon));
        Assert.False(BankAmountFilter.Parse("1000")!.Matches(amazon));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    [InlineData("10-")]
    [InlineData(">")]
    public void Empty_or_unreadable_text_gives_no_filter(string text) => Assert.Null(BankAmountFilter.Parse(text));
}
