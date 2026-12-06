using FinTeczka.Domain.Budget;

namespace FinTeczka.Domain.Tests;

public class BankAccountNumbersTests
{
    [Theory]
    [InlineData("61109010140000071219812874", "61 1090 1014 0000 0712 1981 2874")]
    [InlineData("61 1090 1014 0000 0712 1981 2874", "61 1090 1014 0000 0712 1981 2874")]
    [InlineData("pl61109010140000071219812874", "PL61 1090 1014 0000 0712 1981 2874")]
    [InlineData("DE89 3704 0044 0532 0130 00", "DE89 3704 0044 0532 0130 00")]
    [InlineData(" ...2874 ", "...2874")]
    [InlineData("eKonto 1234", "eKonto 1234")]
    public void Format_groups_nrb_and_iban_and_keeps_other_notations(string input, string expected) =>
        Assert.Equal(expected, BankAccountNumbers.Format(input));

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public void Format_of_missing_number_is_null(string? input) => Assert.Null(BankAccountNumbers.Format(input));
}
