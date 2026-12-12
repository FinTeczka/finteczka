using FinTeczka.Application.Services;
using FinTeczka.Domain.Instruments;
using FinTeczka.Web.Services;

namespace FinTeczka.Web.Tests;

public sealed class DayChangeLabelTests
{
    private static readonly Func<DateTime, DateOnly> WarsawDate = utc =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), FinTeczka.Application.Common.AppClock.ResolveZone()));

    private static HoldingView Holding(Instrument instrument, bool live = true) => new()
    {
        Instrument = instrument,
        HasLivePrice = live,
        Quantity = 10,
        ValuePln = 1000m,
    };

    [Fact]
    public void Weekend_with_stocks_shows_last_session_date_and_explains_all_present_asset_classes()
    {
        var saturday = new DateOnly(2026, 12, 12);
        var stock = new Instrument
        {
            Symbol = "PKN", Type = InstrumentType.Stock, Currency = "PLN",
            LastPrice = 60m, PreviousClose = 59m, LastPriceTimeUtc = new DateTime(2026, 12, 11, 16, 0, 0, DateTimeKind.Utc),
        };
        var bond = new Instrument { Symbol = "EDO1236", Type = InstrumentType.TreasuryBond, Currency = "PLN" };
        var btc = new Instrument
        {
            Symbol = "BTC", Type = InstrumentType.Crypto, Currency = "USD",
            LastPrice = 95000m, PreviousClose = 94000m, LastPriceTimeUtc = new DateTime(2026, 12, 12, 8, 0, 0, DateTimeKind.Utc),
        };

        var info = DayChangeLabel.ForHoldings([Holding(stock), Holding(bond), Holding(btc)], saturday, WarsawDate);

        Assert.Equal("ostatnia sesja (11.12)", info.Label);
        Assert.Equal("Ostatnia sesja", info.MoversTitle);
        Assert.Equal("największe zmiany (11.12)", info.MoversSubtitle);
        Assert.Contains("11.12.2026", info.Tooltip, StringComparison.Ordinal);
        Assert.Contains("obligacji skarbowych", info.Tooltip, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("kryptowalut", info.Tooltip, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Trading_day_with_today_quote_shows_today_even_if_another_market_has_not_opened_yet()
    {
        var monday = new DateOnly(2026, 12, 14);
        var gpw = new Instrument
        {
            Symbol = "PKN", Type = InstrumentType.Stock, Currency = "PLN",
            LastPrice = 61m, PreviousClose = 60m, LastPriceTimeUtc = new DateTime(2026, 12, 14, 8, 15, 0, DateTimeKind.Utc),
        };
        var us = new Instrument
        {
            Symbol = "AAPL", Type = InstrumentType.Stock, Currency = "USD",
            LastPrice = 220m, PreviousClose = 219m, LastPriceTimeUtc = new DateTime(2026, 12, 11, 21, 0, 0, DateTimeKind.Utc),
        };

        var info = DayChangeLabel.ForHoldings([Holding(gpw), Holding(us)], monday, WarsawDate);

        Assert.Equal("dziś", info.Label);
        Assert.Equal("Dziś w portfelu", info.MoversTitle);
        Assert.Contains("poprzedniej sesji", info.Tooltip, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Bonds_only_and_crypto_only_portfolios_keep_today_label_on_weekend()
    {
        var saturday = new DateOnly(2026, 12, 12);
        var bond = new Instrument { Symbol = "EDO1236", Type = InstrumentType.TreasuryBond, Currency = "PLN" };
        var btc = new Instrument
        {
            Symbol = "BTC", Type = InstrumentType.Crypto, Currency = "USD",
            LastPrice = 95000m, PreviousClose = 94000m, LastPriceTimeUtc = new DateTime(2026, 12, 12, 8, 0, 0, DateTimeKind.Utc),
        };

        var bondsOnly = DayChangeLabel.ForHoldings([Holding(bond)], saturday, WarsawDate);
        Assert.Equal("dziś", bondsOnly.Label);
        Assert.Contains("weekend", bondsOnly.Tooltip, StringComparison.OrdinalIgnoreCase);

        var cryptoOnly = DayChangeLabel.ForHoldings([Holding(btc)], saturday, WarsawDate);
        Assert.Equal("dziś", cryptoOnly.Label);
        Assert.Contains("24/7", cryptoOnly.Tooltip, StringComparison.Ordinal);
    }

    [Fact]
    public void Single_instrument_label_shows_session_date_when_quote_is_from_previous_day()
    {
        var saturday = new DateOnly(2026, 12, 12);
        var fridayStock = new Instrument
        {
            Symbol = "MSFT", Type = InstrumentType.Stock, Currency = "USD",
            LastPrice = 430m, PreviousClose = 425m, LastPriceTimeUtc = new DateTime(2026, 12, 11, 21, 0, 0, DateTimeKind.Utc),
        };
        var (label, tooltip) = DayChangeLabel.ForInstrument(fridayStock, saturday, WarsawDate);
        Assert.Equal("sesja 11.12", label);
        Assert.Contains("11.12.2026", tooltip, StringComparison.Ordinal);

        var (fridayLabel, _) = DayChangeLabel.ForInstrument(fridayStock, new DateOnly(2026, 12, 11), WarsawDate);
        Assert.Equal("dziś", fridayLabel);

        var (bondLabel, bondTooltip) = DayChangeLabel.ForInstrument(new Instrument { Symbol = "EDO1236", Type = InstrumentType.TreasuryBond }, saturday, WarsawDate);
        Assert.Equal("dziś", bondLabel);
        Assert.Contains("odsetki", bondTooltip, StringComparison.OrdinalIgnoreCase);

        // Fundusz bez kursu zamknięcia (np. PPE Generali z datą wyceny z poprzedniego roku) - brak mylącej daty sesji.
        var ppeFund = new Instrument
        {
            Symbol = "GEN-AKC-C", Type = InstrumentType.Fund, Currency = "PLN",
            LastPrice = 200m, PreviousClose = null, LastPriceTimeUtc = new DateTime(2025, 2, 27, 0, 0, 0, DateTimeKind.Utc),
        };
        var (ppeLabel, ppeTooltip) = DayChangeLabel.ForInstrument(ppeFund, saturday, WarsawDate);
        Assert.Equal("dziś", ppeLabel);
        Assert.Contains("Brak dziennego odniesienia", ppeTooltip, StringComparison.Ordinal);
    }

    [Fact]
    public void Expired_option_is_ignored_when_determining_last_session_label()
    {
        var saturday = new DateOnly(2026, 12, 12);
        var expiredOption = new Instrument
        {
            Symbol = "AAPL 20NOV26 200 C", Type = InstrumentType.Option, Currency = "USD",
            UnderlyingSymbol = "AAPL", OptionRight = OptionRight.Call, StrikePrice = 200m, ExpiryDate = new DateOnly(2026, 11, 20), ContractMultiplier = 100m,
            LastPrice = 5m, PreviousClose = 4m, LastPriceTimeUtc = new DateTime(2026, 11, 20, 21, 0, 0, DateTimeKind.Utc),
        };
        var bond = new Instrument { Symbol = "EDO1236", Type = InstrumentType.TreasuryBond, Currency = "PLN" };

        var info = DayChangeLabel.ForHoldings([Holding(expiredOption), Holding(bond)], saturday, WarsawDate);
        Assert.Equal("dziś", info.Label);
        Assert.Equal("Dziś", info.ShortHeader);
        Assert.Contains("obligacji skarbowych", info.Tooltip, StringComparison.OrdinalIgnoreCase);
    }
}
