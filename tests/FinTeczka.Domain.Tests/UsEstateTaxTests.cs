using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Tax;

namespace FinTeczka.Domain.Tests;

/// <summary>Podatek od spadków USA dla nierezydenta: kwota wolna 60 000 USD (kredyt 13 000 USD) i skala z § 2001(c).</summary>
public class UsEstateTaxTests
{
    [Fact]
    public void Credit_of_13000_offsets_exactly_the_tax_on_the_first_60000_and_the_rest_follows_the_2001c_scale()
    {
        Assert.Equal(13_000m, UsEstateTax.TentativeTax(60_000m));
        Assert.Equal(0m, UsEstateTax.Tax(60_000m));
        Assert.Equal(0m, UsEstateTax.Tax(0m));
        Assert.Equal(10_800m, UsEstateTax.Tax(100_000m));        // 23 800 - 13 000
        Assert.Equal(332_800m, UsEstateTax.Tax(1_000_000m));     // 345 800 - 13 000
        Assert.Equal(532_800m, UsEstateTax.Tax(1_500_000m));     // 345 800 + 40% × 500 000 - 13 000
    }

    [Fact]
    public void Us_brokers_release_inherited_shares_after_the_irs_certificate_and_others_under_polish_documents()
    {
        Assert.True(UsEstateTax.ReleasedAfterIrsCertificate(Accounts.BrokerKind.Schwab));
        Assert.True(UsEstateTax.ReleasedAfterIrsCertificate(Accounts.BrokerKind.InteractiveBrokers));
        Assert.False(UsEstateTax.ReleasedAfterIrsCertificate(Accounts.BrokerKind.Xtb));
        Assert.False(UsEstateTax.ReleasedAfterIrsCertificate(Accounts.BrokerKind.Degiro));
    }

    [Fact]
    public void Us_situs_are_shares_and_funds_of_us_issuers_wherever_held_and_adrs_of_foreign_issuers_are_uncertain()
    {
        Instrument Of(InstrumentType type, string? isin, string? country, string name = "Foo Corporation") =>
            new() { Symbol = "X", Name = name, Type = type, Isin = isin, Country = country };

        Assert.Equal(UsSitus.Yes, UsEstateTax.Situs(Of(InstrumentType.Stock, "US0000000002", "US")));
        Assert.Equal(UsSitus.Yes, UsEstateTax.Situs(Of(InstrumentType.Etf, "US0000000010", null)));      // ETF z USA (np. na S&P 500)
        Assert.Equal(UsSitus.Yes, UsEstateTax.Situs(Of(InstrumentType.Stock, null, "US")));
        Assert.Equal(UsSitus.No, UsEstateTax.Situs(Of(InstrumentType.Etf, "IE0000000001", "IE")));       // irlandzki UCITS, choć kupuje akcje z USA
        Assert.Equal(UsSitus.Uncertain, UsEstateTax.Situs(Of(InstrumentType.Stock, "US0000000003", "TW"))); // ADR spółki z Tajwanu
        Assert.Equal(UsSitus.No, UsEstateTax.Situs(Of(InstrumentType.Bond, "US0000000004", "US")));      // obligacje - odsetki zwolnione
        Assert.Equal(UsSitus.No, UsEstateTax.Situs(Of(InstrumentType.Crypto, null, null)));
        // Kraj uzupełniony z prefiksu ISIN-u („US”), ale forma prawna spółki zagranicznej w nazwie - kwit depozytowy.
        Assert.Equal(UsSitus.Uncertain, UsEstateTax.Situs(Of(InstrumentType.Stock, "US0000000005", "US", "Przykładowy Tytoń p.l.c.")));
        Assert.Equal(UsSitus.Uncertain, UsEstateTax.Situs(Of(InstrumentType.Stock, "US0000000006", "US", "Przykład N.V. ADR")));
        Assert.Equal(UsSitus.Yes, UsEstateTax.Situs(Of(InstrumentType.Stock, "US0000000007", "US", "Sample Holdings Inc.")));
        // Bez ISIN-u, kraj „US” zgadnięty z giełdy w Nowym Jorku - zagraniczna forma prawna w nazwie to też kwit depozytowy.
        Assert.Equal(UsSitus.Uncertain, UsEstateTax.Situs(Of(InstrumentType.Stock, null, "US", "Przykładowa Grupa Holding Limited")));
    }
}
