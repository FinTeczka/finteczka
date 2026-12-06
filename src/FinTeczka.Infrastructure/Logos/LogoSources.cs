using System.Collections.Concurrent;
using System.Net;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Instruments;

namespace FinTeczka.Infrastructure.Logos;

/// <summary>Logotypy spółek i ETF-ów z publicznego CDN Financial Modeling Prep (symbole jak w Yahoo, np. PKN.WA).</summary>
public sealed class FmpLogoSource(HttpClient http) : ILogoSource
{
    public const string HttpClientName = "logos";
    private const int MinimumBytes = 200;

    public int Order => 10;
    public string Name => "financialmodelingprep";

    public async Task<LogoResult?> TryFetchAsync(Instrument instrument, CancellationToken ct = default)
    {
        if (instrument.Type is not (InstrumentType.Stock or InstrumentType.Etf or InstrumentType.Fund) || string.IsNullOrWhiteSpace(instrument.QuoteSymbol))
        {
            return null;
        }

        using var response = await http.GetAsync($"https://financialmodelingprep.com/image-stock/{Uri.EscapeDataString(instrument.QuoteSymbol)}.png", ct);
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType?.StartsWith("image/", StringComparison.Ordinal) != true)
        {
            return null;
        }

        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        return bytes.Length < MinimumBytes ? null : new LogoResult(bytes, response.Content.Headers.ContentType!.MediaType!, Name);
    }
}

/// <summary>Favicona strony internetowej spółki (gdy w karcie instrumentu podano adres www).</summary>
public sealed class FaviconLogoSource(HttpClient http) : ILogoSource
{
    public int Order => 20;
    public string Name => "favicon";

    public async Task<LogoResult?> TryFetchAsync(Instrument instrument, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(instrument.Website))
        {
            return null;
        }

        var site = instrument.Website.Contains("://", StringComparison.Ordinal) ? instrument.Website : "https://" + instrument.Website;
        if (!Uri.TryCreate(site, UriKind.Absolute, out var uri))
        {
            return null;
        }

        using var response = await http.GetAsync($"https://www.google.com/s2/favicons?domain={Uri.EscapeDataString(uri.Host)}&sz=128", ct);
        if (!response.IsSuccessStatusCode || !BrokerIconSource.IsRasterImage(response.Content.Headers.ContentType?.MediaType))
        {
            return null;
        }

        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        return bytes.Length < 100 ? null : new LogoResult(bytes, response.Content.Headers.ContentType!.MediaType!, Name);
    }
}

/// <summary>
/// Ikony brokerów i instytucji: favicona ich strony (jak przy logotypach spółek), trzymana w pamięci przez kilka godzin -
/// instytucji jest kilka, a ikona pokazuje się przy każdej nazwie konta.
/// </summary>
public sealed class BrokerIconSource(HttpClient http, TimeProvider? time = null) : IBrokerIconSource
{
    private static readonly TimeSpan CacheTime = TimeSpan.FromHours(12);
    /// <summary>Po błędzie przejściowym (brak sieci, 429/5xx, timeout) kolejna próba wkrótce - nie dopiero po 12 h albo restarcie.</summary>
    private static readonly TimeSpan TransientFailureCacheTime = TimeSpan.FromMinutes(10);
    /// <summary>Najwyżej tyle domen w pamięci - lista instytucji jest krótka, a ikona po domenie nie może zapychać pamięci.</summary>
    private const int MaxCached = 500;
    private static readonly ConcurrentDictionary<string, (LogoResult? Icon, DateTime ExpiresAtUtc)> Cache = new(StringComparer.Ordinal);

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public Task<LogoResult?> GetAsync(BrokerKind broker, CancellationToken ct = default) =>
        broker.Website() is { } site ? GetByDomainAsync(site, ct) : Task.FromResult<LogoResult?>(null);

    public async Task<LogoResult?> GetByDomainAsync(string domain, CancellationToken ct = default)
    {
        var site = domain.Trim().ToLowerInvariant();
        if (!Domain.Accounts.InstitutionNames.IsDomain(site))
        {
            return null;
        }

        var now = _time.GetUtcNow().UtcDateTime;
        if (Cache.TryGetValue(site, out var cached) && now < cached.ExpiresAtUtc)
        {
            return cached.Icon;
        }

        LogoResult? icon = null;
        var transient = false;
        try
        {
            using var response = await http.GetAsync($"https://www.google.com/s2/favicons?domain={Uri.EscapeDataString(site)}&sz=128", ct);
            if (response.IsSuccessStatusCode && IsRasterImage(response.Content.Headers.ContentType?.MediaType))
            {
                var bytes = await response.Content.ReadAsByteArrayAsync(ct);
                icon = bytes.Length < 100 ? null : new LogoResult(bytes, response.Content.Headers.ContentType!.MediaType!, "favicon");
            }

            transient = response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500;
        }
        catch (HttpRequestException)
        {
            transient = true; // brak sieci - znaczek z inicjałami zamiast ikony
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            // Przekroczony czas HttpClienta - jak brak sieci (bez błędu 500 i ponownego czekania przy każdej nazwie konta).
            transient = true;
        }

        if (Cache.Count >= MaxCached)
        {
            foreach (var expired in Cache.Where(c => c.Value.ExpiresAtUtc <= now).Select(c => c.Key).ToList())
            {
                Cache.TryRemove(expired, out _);
            }
        }

        // Pełna pamięć (np. seria zapytań o przypadkowe domeny) - wynik bez zapamiętania: znane ikony instytucji zostają.
        if (Cache.Count < MaxCached)
        {
            Cache[site] = (icon, now + (transient ? TransientFailureCacheTime : CacheTime));
        }

        return icon;
    }

    /// <summary>Obrazek rastrowy - bez SVG, który podany z adresu aplikacji mógłby wykonać skrypt po otwarciu wprost w przeglądarce.</summary>
    internal static bool IsRasterImage(string? mediaType) =>
        mediaType is "image/png" or "image/x-icon" or "image/vnd.microsoft.icon" or "image/jpeg" or "image/gif" or "image/webp";
}
