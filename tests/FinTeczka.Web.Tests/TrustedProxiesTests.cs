using System.Net;
using FinTeczka.Web.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace FinTeczka.Web.Tests;

/// <summary>Od kogo aplikacja przyjmuje nagłówki X-Forwarded-* (ustawienie Hosting:TrustedProxies).</summary>
public sealed class TrustedProxiesTests
{
    [Theory]
    [InlineData(",")]
    [InlineData(" ; , ")]
    [InlineData(";;")]
    public void Setting_made_only_of_separators_stops_the_start_instead_of_trusting_everyone(string setting)
    {
        // Wcześniej: zero wpisów, obie listy wyczyszczone - a z pustymi listami middleware przyjmuje nagłówki od każdego.
        var error = Assert.Throws<InvalidOperationException>(() => TrustedProxies.Parse(setting));
        Assert.Contains("nie zawiera żadnego adresu IP ani sieci", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Empty_setting_trusts_local_addresses_and_private_networks_and_a_listed_proxy_replaces_them()
    {
        var defaults = new ForwardedHeadersOptions();
        TrustedProxies.Parse(" ").ApplyTo(defaults);
        Assert.Equal([IPAddress.IPv6Loopback], defaults.KnownProxies);
        Assert.Equal(["127.0.0.0/8", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "fc00::/7"], defaults.KnownIPNetworks.Select(n => n.ToString()));

        var caddy = new ForwardedHeadersOptions();
        TrustedProxies.Parse("192.168.1.20").ApplyTo(caddy);
        Assert.Equal([IPAddress.Parse("192.168.1.20")], caddy.KnownProxies);
        Assert.Empty(caddy.KnownIPNetworks);
    }

    /// <summary>Zalecane za Caddy (README, instrukcja Proxmoxa 1.10): zaufany tylko adres Caddy, a nie cała sieć domowa.</summary>
    [Theory]
    [InlineData("", "192.168.1.50", "203.0.113.7")] // domyślnie: komputer z sieci domowej z pominięciem Caddy podaje dowolny adres
    [InlineData("192.168.1.20", "192.168.1.50", "192.168.1.50")] // zaufany tylko Caddy - nagłówki od innego komputera pominięte
    [InlineData("192.168.1.20", "192.168.1.20", "203.0.113.7")] // od Caddy - adres klienta i https z nagłówków
    public async Task With_the_caddy_address_set_only_caddy_passes_the_client_address_and_scheme(string setting, string connectedFrom, string seenAs)
    {
        var options = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto };
        TrustedProxies.Parse(setting).ApplyTo(options);
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Parse(connectedFrom);
        http.Request.Scheme = "http"; // port 8080 bez TLS
        http.Request.Headers["X-Forwarded-For"] = "203.0.113.7";
        http.Request.Headers["X-Forwarded-Proto"] = "https";

        await new ForwardedHeadersMiddleware(_ => Task.CompletedTask, NullLoggerFactory.Instance, Options.Create(options)).Invoke(http);

        Assert.Equal((seenAs, seenAs == connectedFrom ? "http" : "https"), (http.Connection.RemoteIpAddress!.ToString(), http.Request.Scheme));
    }
}
