using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Domain.Tests;

public class OptionContractTests
{
    [Theory]
    [InlineData("AAPL 17JAN25 200 C", "AAPL", OptionRight.Call, "200", 2025, 1, 17)]
    [InlineData("AMAT 18AUG17 37.0 P", "AMAT", OptionRight.Put, "37", 2017, 8, 18)]
    [InlineData("BRK B 19JAN18 105.0 C", "BRK B", OptionRight.Call, "105", 2018, 1, 19)]
    [InlineData("ENGI 15SEP17 14.5 C", "ENGI", OptionRight.Call, "14.5", 2017, 9, 15)]
    public void Reads_the_description_from_interactive_brokers_reports(string text, string underlying, OptionRight right, string strike, int y, int m, int d)
    {
        Assert.True(OptionContract.TryParseIb(text, 100m, out var contract));
        Assert.Equal((underlying, right, decimal.Parse(strike, System.Globalization.CultureInfo.InvariantCulture), new DateOnly(y, m, d), 100m),
            (contract.Underlying, contract.Right, contract.Strike, contract.Expiry, contract.Multiplier));
    }

    [Theory]
    [InlineData("AFSI  170915P00010000", "AFSI", OptionRight.Put, "10", 2017, 9, 15)]
    [InlineData("AAPL250117C00200000", "AAPL", OptionRight.Call, "200", 2025, 1, 17)]
    [InlineData("BRK-B250117C00402500", "BRK-B", OptionRight.Call, "402.5", 2025, 1, 17)]
    [InlineData("BRK B 180119C00105000", "BRK B", OptionRight.Call, "105", 2018, 1, 19)]
    public void Reads_occ_symbols_with_and_without_padding(string text, string underlying, OptionRight right, string strike, int y, int m, int d)
    {
        Assert.True(OptionContract.TryParseOcc(text, 0m, out var contract));
        Assert.Equal((underlying, right, decimal.Parse(strike, System.Globalization.CultureInfo.InvariantCulture), new DateOnly(y, m, d), 100m),
            (contract.Underlying, contract.Right, contract.Strike, contract.Expiry, contract.Multiplier));
    }

    [Theory]
    [InlineData("AAPL")]
    [InlineData("AAPL 17JAN25 200")]
    [InlineData("AAPL 17XYZ25 200 C")]
    [InlineData("AAPL 17JAN25 0 C")]
    [InlineData("")]
    [InlineData(null)]
    public void Rejects_texts_that_are_not_option_descriptions(string? text)
    {
        Assert.False(OptionContract.TryParseIb(text, 100m, out _));
        Assert.False(OptionContract.TryParseOcc(text, 100m, out _));
    }

    [Fact]
    public void Builds_symbols_for_the_program_yahoo_and_the_user()
    {
        var contract = new OptionContract("BRK B", OptionRight.Put, 402.5m, new DateOnly(2025, 1, 17), 100m);

        Assert.Equal("BRK B 17JAN25 402.5 P", contract.IbSymbol);
        Assert.Equal("BRK-B250117P00402500", contract.OccSymbol);
        Assert.Equal("Opcja sprzedaży (put) BRK B, cena wykonania 402,5, termin 17.01.2025", contract.DisplayName);
        Assert.True(OptionContract.TryParseIb(contract.IbSymbol, 100m, out var again));
        Assert.Equal(contract, again);
    }

    [Fact]
    public void Instrument_has_option_terms_only_when_they_are_complete_and_expires_the_day_after_the_term()
    {
        var instrument = new Instrument
        {
            Type = InstrumentType.Option, UnderlyingSymbol = "AAPL", OptionRight = OptionRight.Call, StrikePrice = 200m, ExpiryDate = new DateOnly(2025, 1, 17),
        };

        Assert.Equal(100m, instrument.Option!.Multiplier);
        Assert.False(instrument.IsExpiredOption(new DateOnly(2025, 1, 17)));
        Assert.True(instrument.IsExpiredOption(new DateOnly(2025, 1, 18)));

        instrument.StrikePrice = null;
        Assert.Null(instrument.Option);
        Assert.Null(new Instrument { Type = InstrumentType.Stock, UnderlyingSymbol = "AAPL", OptionRight = OptionRight.Call, StrikePrice = 1, ExpiryDate = new DateOnly(2025, 1, 17) }.Option);
        Assert.True(InstrumentType.Option.AllowsShort());
        Assert.False(InstrumentType.Stock.AllowsShort());
    }

    [Fact]
    public void Position_effect_is_only_for_purchases_sales_and_deliveries()
    {
        var dividend = new Transaction
        {
            Type = TransactionType.Dividend, InstrumentId = Guid.NewGuid(), CashAccountId = Guid.NewGuid(), GrossAmount = 10m, PositionEffect = PositionEffect.Open,
        };
        Assert.Throws<DomainException>(dividend.Validate);

        var delivery = new Transaction
        {
            Type = TransactionType.DeliveryIn, InstrumentId = Guid.NewGuid(), SecuritiesAccountId = Guid.NewGuid(), Quantity = 100m, Price = 1m,
            PositionEffect = PositionEffect.Expiry,
        };
        Assert.Throws<DomainException>(delivery.Validate);

        delivery.PositionEffect = PositionEffect.Open;
        delivery.Validate();
        Assert.True(PositionEffect.Assignment.IsClosing());
        Assert.False(PositionEffect.Open.IsClosing());
    }
}
