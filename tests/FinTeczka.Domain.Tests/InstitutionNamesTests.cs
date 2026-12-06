using FinTeczka.Domain.Accounts;

namespace FinTeczka.Domain.Tests;

/// <summary>Nazwy i strony instytucji (B6): rozpoznawanie tej samej instytucji i domena strony, z której pobiera się ikonę.</summary>
public class InstitutionNamesTests
{
    [Theory]
    [InlineData("mBank S.A.", "mbank")]
    [InlineData("  Bank Pekao (dawniej Pekao SA) ", "bank pekao")]
    [InlineData("Łódzki Bank Spółka Akcyjna", "lodzki bank")]
    public void Key_ignores_case_dots_brackets_and_legal_forms(string name, string key) => Assert.Equal(key, InstitutionNames.Key(name));

    [Theory]
    [InlineData("ing.pl", "ing.pl")]
    [InlineData("https://www.ING.pl/indywidualni?x=1#top", "ing.pl")]
    [InlineData("http://bank.example.com/", "bank.example.com")]
    [InlineData("localhost", null)]
    [InlineData("ing.pl:8080", null)]
    [InlineData("https://user@ing.pl", null)]
    [InlineData("zły adres.pl", null)]
    [InlineData("", null)]
    public void HostOf_takes_the_domain_from_an_address_or_rejects_it(string address, string? host) => Assert.Equal(host, InstitutionNames.HostOf(address));

    [Fact]
    public void Domain_comes_from_the_website_and_without_it_from_a_known_bank_or_broker()
    {
        Assert.Equal("ing.pl", InstitutionNames.Domain(new Institution { Name = "Mój bank", Website = "https://www.ing.pl" }));
        Assert.Equal("mbank.pl", InstitutionNames.Domain(new Institution { Name = "mBank S.A." }));
        Assert.Equal("xtb.com", InstitutionNames.Domain(new Institution { Name = "XTB" }));
        Assert.Equal("mbank.pl", InstitutionNames.Domain(new Institution { Name = "mBank", Website = "nie-adres" })); // błędna strona - znana
        Assert.Null(InstitutionNames.Domain(new Institution { Name = "Kasa pod materacem" }));
    }
}
