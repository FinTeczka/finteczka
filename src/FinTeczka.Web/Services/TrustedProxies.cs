using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace FinTeczka.Web.Services;

/// <summary>
/// Od kogo aplikacja przyjmuje nagłówki X-Forwarded-* (adres klienta, schemat, host) - tylko od reverse proxy, inaczej każdy podałby dowolny
/// adres (np. w dzienniku czerwonej teczki). Domyślnie adresy lokalne i sieci prywatne (proxy w sieci domowej, np. Caddy w LXC), więc klient
/// łączący się z adresu publicznego - aplikacja wystawiona bez proxy - nie podmieni swojego adresu. Ustawienie <c>Hosting:TrustedProxies</c>
/// (adresy albo sieci po przecinku, np. „192.168.1.10” albo „10.0.0.0/8”) zastępuje te domyślne, np. żeby ufać tylko jednemu proxy.
/// </summary>
public sealed record TrustedProxies(IReadOnlyList<IPAddress> Addresses, IReadOnlyList<System.Net.IPNetwork> Networks)
{
    /// <summary>Pętla zwrotna, sieci prywatne IPv4 (RFC 1918) i adresy unikalne lokalnie IPv6.</summary>
    public const string Default = "127.0.0.0/8, ::1, 10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16, fc00::/7";

    /// <exception cref="InvalidOperationException">
    /// Wpis nie jest adresem IP ani siecią albo ustawienie nie ma żadnego wpisu (same separatory, np. „,”) - aplikacja nie startuje z niejasnym
    /// zaufaniem. Puste listy znaczyłyby dla middleware zaufanie do nagłówków od każdego.
    /// </exception>
    public static TrustedProxies Parse(string? setting)
    {
        var (addresses, networks) = (new List<IPAddress>(), new List<System.Net.IPNetwork>());
        var text = string.IsNullOrWhiteSpace(setting) ? Default : setting;
        foreach (var entry in text.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (entry.Contains('/') && System.Net.IPNetwork.TryParse(entry, out var network))
            {
                networks.Add(network);
            }
            else if (!entry.Contains('/') && IPAddress.TryParse(entry, out var address))
            {
                addresses.Add(address);
            }
            else
            {
                throw new InvalidOperationException($"Hosting:TrustedProxies: „{entry}” to nie adres IP ani sieć (np. 192.168.1.10 albo 10.0.0.0/8).");
            }
        }

        if (addresses.Count == 0 && networks.Count == 0)
        {
            throw new InvalidOperationException($"Hosting:TrustedProxies: „{setting}” nie zawiera żadnego adresu IP ani sieci - wpisz np. 192.168.1.10 "
                + "albo 10.0.0.0/8, a dla adresów lokalnych i sieci prywatnych zostaw ustawienie puste.");
        }

        return new TrustedProxies(addresses, networks);
    }

    public void ApplyTo(ForwardedHeadersOptions options)
    {
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        foreach (var address in Addresses)
        {
            options.KnownProxies.Add(address);
        }

        foreach (var network in Networks)
        {
            options.KnownIPNetworks.Add(network);
        }
    }
}
