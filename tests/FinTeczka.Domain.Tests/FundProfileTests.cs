using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;

namespace FinTeczka.Domain.Tests;

public class FundProfileTests
{
    private static readonly DateTime Now = new(2026, 11, 12, 8, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Profile_adds_up_countries_sectors_and_classes_of_the_holdings()
    {
        var profile = FundProfile.FromHoldings("Emitent", new DateOnly(2026, 10, 30),
        [
            new FundPosition("Alfa Inc", 0.30m) { Isin = "US0000000001", Country = "US", Sector = "Technologia" },
            new FundPosition("Beta Corp", 0.20m) { Isin = "US0000000002", Country = "US", Sector = "Finanse" },
            new FundPosition("Gamma SA", 0.10m) { Country = "FR", Sector = "Technologia" },
            new FundPosition("Skarb Państwa 2030", 0.25m) { Country = "DE", Class = FundAssetClass.Bond },
            new FundPosition("Gotówka", 0.05m) { Class = FundAssetClass.Cash },
            new FundPosition("Kontrakt - druga noga", -0.40m) { Class = FundAssetClass.Other }, // ujemny udział nie wchodzi do składu
        ], Now);

        Assert.Equal(("Emitent", new DateOnly(2026, 10, 30), 4), (profile.Source, profile.AsOf, profile.Holdings)); // papiery, bez gotówki
        Assert.Equal([("US", 0.50m), ("DE", 0.25m), ("FR", 0.10m)], profile.Countries.Select(c => (c.Key, c.Value)));
        // Akcje według sektorów, obligacje i gotówka pod własnymi nazwami - razem całe aktywa.
        Assert.Equal(
            [("Technologia", 0.40m), (FundProfile.BondSector, 0.25m), ("Finanse", 0.20m), (FundProfile.CashSector, 0.05m)],
            profile.Sectors.Select(c => (c.Key, c.Value)));
        Assert.Equal(0.60m, profile.Classes[nameof(FundAssetClass.Stock)]);
        Assert.Equal(["Alfa Inc", "Skarb Państwa 2030", "Beta Corp", "Gamma SA"], profile.Top.Select(h => h.Name)); // bez gotówki
        Assert.False(profile.IsEmpty);
        Assert.True(new FundProfile { UpdatedAtUtc = Now }.IsEmpty);
    }

    [Fact]
    public void The_same_company_held_through_several_inner_funds_is_one_position()
    {
        // Fundusz funduszy: ta sama spółka przychodzi z dwóch funduszy składowych (raz z ISIN, raz po samej nazwie).
        var profile = FundProfile.FromHoldings("Emitent", null,
        [
            new FundPosition("Alfa Inc", 0.02m) { Isin = "US0000000001", Country = "US" },
            new FundPosition("Alfa Inc", 0.03m) { Isin = "US0000000001", Country = "US" },
            new FundPosition("Beta Corp", 0.01m) { Country = "US" },
            new FundPosition("Beta Corp", 0.015m) { Country = "US" },
        ], Now);

        Assert.Equal([("Alfa Inc", 0.05m), ("Beta Corp", 0.025m)], profile.Top.Select(h => (h.Name, h.Weight)));
        Assert.Equal(2, profile.Holdings); // cztery wiersze źródła to dwie różne spółki
        Assert.Equal(0.075m, profile.Countries["US"]);
    }

    [Fact]
    public void Only_the_largest_positions_are_kept()
    {
        var profile = FundProfile.FromHoldings("Emitent", null,
            Enumerable.Range(1, 200).Select(i => new FundPosition($"Spółka {i}", i / 100_000m) { Country = "US" }), Now);

        Assert.Equal((200, FundProfile.TopCount), (profile.Holdings, profile.Top.Count));
        Assert.Equal("Spółka 200", profile.Top[0].Name);
    }

    [Theory]
    [InlineData("Equity", FundAssetClass.Stock)]
    [InlineData("EQ.STOCK", FundAssetClass.Stock)]
    [InlineData("EQ.REIT", FundAssetClass.Stock)]
    [InlineData("Equities", FundAssetClass.Stock)]
    [InlineData("Depository Receipts", FundAssetClass.Stock)]
    [InlineData("EQUITY_ORDINARY", FundAssetClass.Stock)]
    [InlineData("EQ.ETF", FundAssetClass.Fund)]
    [InlineData("Fixed Income", FundAssetClass.Bond)]
    [InlineData("FI.NONUS_GOV", FundAssetClass.Bond)]
    [InlineData("FI.MBS", FundAssetClass.Bond)]
    [InlineData("Cash", FundAssetClass.Cash)]
    [InlineData("CRNY", FundAssetClass.Cash)]
    [InlineData("Money Market", FundAssetClass.Cash)]
    [InlineData("Right", FundAssetClass.Other)]
    [InlineData(null, FundAssetClass.Other)]
    public void Kind_of_a_position_is_read_from_the_wording_of_the_source(string? raw, FundAssetClass expected) =>
        Assert.Equal(expected, FundProfile.ParseClass(raw));

    [Theory]
    [InlineData("CT.FOREX", true)]
    [InlineData("CT.SPOT", true)]
    [InlineData("DE.IND", true)]
    [InlineData("FX", true)]
    [InlineData("Futures", true)]
    [InlineData("Future", true)]
    [InlineData("Equity", false)]
    [InlineData("Cash", false)]
    [InlineData(null, false)]
    public void Currency_contracts_and_derivatives_are_not_holdings(string? raw, bool expected) =>
        Assert.Equal(expected, FundProfile.IsDerivative(raw));

    [Theory]
    [InlineData("United States", "US")]
    [InlineData("Korea (South)", "KR")]
    [InlineData("Taiwan", "TW")]
    [InlineData("UK", "GB")]
    [InlineData("United Kingdom", "GB")]
    [InlineData("Niemcy", "DE")]
    [InlineData("stany zjednoczone", "US")]
    [InlineData("de", "DE")]
    [InlineData("Czech Republic", "CZ")]
    [InlineData("Saudi Arabia", "SA")]
    [InlineData("Supranational", null)]
    [InlineData("XE", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Country_is_recognised_by_code_or_by_english_or_polish_name(string? text, string? expected) =>
        Assert.Equal(expected, Countries.ToIso(text));

    [Fact]
    public void Country_names_are_polish_and_an_unknown_code_stays_as_it_is()
    {
        Assert.Equal(("Stany Zjednoczone", "Arabia Saudyjska", "Nieustalony", "ZZ"),
            (Countries.PolishName("US"), Countries.PolishName("SA"), Countries.PolishName(""), Countries.PolishName("ZZ")));
    }

    [Theory]
    [InlineData("Information Technology", "Technologia")] // GICS
    [InlineData("Technology", "Technologia")] // ICB i Yahoo
    [InlineData("Financials", "Finanse")]
    [InlineData("Health Care", "Ochrona zdrowia")]
    [InlineData("Consumer Discretionary", "Dobra konsumpcyjne cykliczne")]
    [InlineData("Consumer Staples", "Dobra konsumpcyjne podstawowe")]
    [InlineData("Telecommunications", "Komunikacja i media")]
    [InlineData("consumer_cyclical", "Dobra konsumpcyjne cykliczne")] // klucz Yahoo w składzie funduszu
    [InlineData("realestate", "Nieruchomości")]
    [InlineData("Własny sektor", "Własny sektor")]
    public void Sector_names_of_different_classifications_meet_under_one_polish_name(string source, string expected) =>
        Assert.Equal(expected, InstrumentSectors.ToPolish(source));
}
