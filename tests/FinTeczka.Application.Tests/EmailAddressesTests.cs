using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Domain.Common;

namespace FinTeczka.Application.Tests;

/// <summary>
/// Jedno sprawdzenie adresu e-mail dla profilu, osób czerwonej teczki, nadawcy poczty i wysyłki: sam adres (bez nazwy wyświetlanej) z kropką
/// w domenie - wcześniej profil przyjmował „jan@localhost”, osoba z teczki „jan.kowalski@localhost” (kropka przed @), a wysyłka adres z nazwą wyświetlaną.
/// </summary>
public sealed class EmailAddressesTests
{
    [Theory]
    [InlineData("jan@example.com", true)]
    [InlineData("  jan.kowalski@poczta.example.pl ", true)]
    [InlineData("JAN@EXAMPLE.COM", true)]
    [InlineData("jan@żółw.pl", true)]
    [InlineData("jan@localhost", false)] // sieć lokalna - domena bez kropki
    [InlineData("jan.kowalski@localhost", false)] // kropka tylko przed @
    [InlineData("jan@pl.", false)] // kropka tylko na końcu domeny
    [InlineData("jan@example.com.", false)]
    [InlineData("Jan <jan@example.com>", false)] // z nazwą wyświetlaną
    [InlineData("<jan@example.com>", false)]
    [InlineData("jan@example.com (Jan)", false)]
    [InlineData("jan@example.com, anna@example.com", false)]
    [InlineData("jan", false)]
    [InlineData("@example.com", false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(null, false)]
    public void Profile_trusted_person_and_mail_sender_check_the_address_the_same_way(string? address, bool valid)
    {
        Assert.Equal(valid, EmailAddresses.IsValid(address));
        Assert.Equal(valid, MailService.IsEmail(address));
    }

    [Fact]
    public void Address_with_a_domain_without_a_dot_is_refused_with_a_readable_reason()
    {
        Assert.Null(EmailAddresses.Normalize("  "));
        Assert.Equal("jan@example.com", EmailAddresses.Normalize(" jan@example.com "));
        var local = Assert.Throws<DomainException>(() => EmailAddresses.Normalize("jan@localhost"));
        Assert.Contains("domenę bez kropki", local.Message, StringComparison.Ordinal);
        var invalid = Assert.Throws<DomainException>(() => EmailAddresses.Normalize("Jan <jan@example.com>"));
        Assert.Contains("jest niepoprawny", invalid.Message, StringComparison.Ordinal);
    }
}
