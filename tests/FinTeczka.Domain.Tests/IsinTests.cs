using FinTeczka.Domain.Instruments;

namespace FinTeczka.Domain.Tests;

/// <summary>Numery ISIN (cyfra kontrolna ISO 6166) i rozpoznawanie kwitów depozytowych z Londynu.</summary>
public class IsinTests
{
    [Theory]
    [InlineData("US0378331005")] // Apple
    [InlineData("PLPKN0000018")] // Orlen
    [InlineData("IE00BK5BQT80")] // Vanguard FTSE All-World
    [InlineData("US7960508882")] // GDR Samsunga
    [InlineData("KR7005930003")] // akcje zwykłe Samsunga
    public void Real_isins_pass_the_check_digit(string isin) => Assert.True(Isin.IsValid(isin));

    [Theory]
    [InlineData("US0378331006")] // zła cyfra kontrolna
    [InlineData("US037833100")]
    [InlineData("US03783310055")]
    [InlineData("1S0378331005")]
    [InlineData("US037833100X")]
    [InlineData("")]
    [InlineData(null)]
    public void Wrong_check_digit_length_or_characters_are_rejected(string? isin) => Assert.False(Isin.IsValid(isin));

    [Fact]
    public void Isin_is_normalized_and_one_from_a_broker_file_is_checked_only_for_its_format()
    {
        Assert.Equal("US0378331005", Isin.Normalize(" us0378331005 "));
        Assert.Null(Isin.Normalize("US0378331006"));
        Assert.Equal("PL0000000001", Isin.FromFile("pl0000000001"));
        Assert.Null(Isin.FromFile("PL00000001"));
    }

    [Theory]
    [InlineData(InstrumentType.Stock, "IOB", "USD", true)]
    [InlineData(InstrumentType.Stock, "LSE", "USD", true)]
    [InlineData(InstrumentType.Stock, "LSE", "GBX", false)]
    [InlineData(InstrumentType.Stock, "LSE", "GBP", false)]
    [InlineData(InstrumentType.Etf, "LSE", "USD", false)]
    [InlineData(InstrumentType.Stock, "NYQ", "USD", false)]
    public void London_receipts_are_recognized_by_the_segment_or_a_currency_other_than_the_pound(InstrumentType type, string exchange, string currency,
        bool expected) => Assert.Equal(expected, DepositaryReceipts.IsLikelyLondonReceipt(type, exchange, currency));
}
