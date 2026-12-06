using System.Net;
using System.Net.Http.Headers;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Services;
using FinTeczka.Domain.Market;

namespace FinTeczka.Infrastructure.MarketData.Custom;

/// <summary>
/// Pobranie pliku własnego źródła notowań (Opis.txt pkt 86): jedno zapytanie GET, warunkowe (If-None-Match / If-Modified-Since - serwer bez zmian
/// odpowiada 304 bez przesyłania pliku), z limitem czasu i rozmiaru odpowiedzi, a odmowa z powodu częstotliwości (429, 503) niesie czas
/// z nagłówka Retry-After do harmonogramu. Odczyt pliku - <see cref="QuoteTableParser"/>. Bez ponawiania: kolejną próbę wyznacza harmonogram.
/// </summary>
public sealed class CustomQuoteFeed(HttpClient http, IAppClock clock) : ICustomQuoteFeed
{
    public const string HttpClientName = "custom-quotes";
    /// <summary>Największy plik - kursy całego rynku to kilka megabajtów.</summary>
    public const long MaxBytes = 20L * 1024 * 1024;
    /// <summary>Największa strona HTML pobierana podczas jednorazowego wykrywania źródeł.</summary>
    public const long MaxPageBytes = 6L * 1024 * 1024;
    /// <summary>
    /// Limit całego pobrania - z treścią: limit HttpClienta przy odczycie po samych nagłówkach (ResponseHeadersRead) obejmuje tylko nagłówki,
    /// a serwer, który przestał przesyłać plik, trzymałby blokadę źródeł bez końca.
    /// </summary>
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PageTimeout = TimeSpan.FromSeconds(15);

    public Task<CustomFeedResponse> FetchAsync(CustomQuoteSource source, string? etag, string? lastModified, CancellationToken ct = default) =>
        FetchUrlAsync(source, source.Url, etag, lastModified, clock.LocalNow, ct);

    public Task<CustomFeedResponse> FetchDayAsync(CustomQuoteSource source, DateOnly day, CancellationToken ct = default) =>
        source.HistoryUrl is { Length: > 0 } template
            ? FetchUrlAsync(source, CustomQuoteSchedule.HistoryUrlFor(template, day), null, null, day.ToDateTime(new TimeOnly(23, 59)), ct)
            : Task.FromResult(new CustomFeedResponse(CustomFeedStatus.Failed, null, null, null, null, "źródło nie ma adresu z datą"));

    /// <param name="localNow">Chwila, do której odnosi się czas bez daty w pliku (dziś albo koniec dnia z przeszłości).</param>
    private async Task<CustomFeedResponse> FetchUrlAsync(CustomQuoteSource source, string url, string? etag, string? lastModified, DateTime localNow,
        CancellationToken ct)
    {
        // HTTP/1.1: część serwerów giełdowych zrywa połączenia HTTP/2 (Connection reset by peer), a pojedynczy plik pobiera się tak samo szybko.
        using var request = new HttpRequestMessage(HttpMethod.Get, url)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        if (etag is { Length: > 0 } && EntityTagHeaderValue.TryParse(etag, out var tag))
        {
            request.Headers.IfNoneMatch.Add(tag);
        }

        if (lastModified is { Length: > 0 } && DateTimeOffset.TryParse(lastModified, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var modified))
        {
            request.Headers.IfModifiedSince = modified;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                return new CustomFeedResponse(CustomFeedStatus.NotModified, null, etag, lastModified, null, null);
            }

            if (!response.IsSuccessStatusCode)
            {
                var retryAfter = response.Headers.RetryAfter is { } retry
                    ? retry.Delta ?? (retry.Date is { } date ? date - new DateTimeOffset(DateTime.SpecifyKind(clock.UtcNow, DateTimeKind.Utc)) : null)
                    : null;
                var reason = response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
                    ? "serwer prosi o rzadsze zapytania" : "odmowa serwera";
                return new CustomFeedResponse(CustomFeedStatus.Failed, null, null, null, retryAfter is { Ticks: > 0 } wait ? wait : null,
                    $"{reason} (HTTP {(int)response.StatusCode})");
            }

            if (response.Content.Headers.ContentLength is > MaxBytes)
            {
                return Failed($"plik za duży ({response.Content.Headers.ContentLength / 1024 / 1024} MB, najwyżej {MaxBytes / 1024 / 1024} MB)");
            }

            var content = await ReadLimitedAsync(response.Content, MaxBytes, timeout.Token);
            if (content is null)
            {
                return Failed($"plik za duży (ponad {MaxBytes / 1024 / 1024} MB)");
            }

            var table = QuoteTableParser.Parse(content, source, localNow, clock.ToUtc);
            var newEtag = response.Headers.ETag?.ToString();
            var newModified = response.Content.Headers.LastModified?.ToString("R");
            return table.Rows.Count > 0
                ? new CustomFeedResponse(CustomFeedStatus.Ok, table, newEtag, newModified, null, null)
                : new CustomFeedResponse(CustomFeedStatus.Failed, table, null, null, null,
                    $"nie odczytano kursów ({table.Format}): {string.Join(" ", table.Problems)}");
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return Failed(TimedOut);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException or System.Text.Json.JsonException or InvalidDataException
                                   or System.Text.RegularExpressions.RegexMatchTimeoutException or ExcelDataReader.Exceptions.ExcelReaderException
                                   && !ct.IsCancellationRequested)
        {
            return Failed(DataSourceMonitor.Describe(ex));
        }

        static CustomFeedResponse Failed(string error) => new(CustomFeedStatus.Failed, null, null, null, null, error);
    }

    public async Task<CustomIntradayResponse> FetchIntradayAsync(CustomQuoteSource source, string symbol, IntradaySpan span, CancellationToken ct = default)
    {
        if (source.IntradayUrl is not { Length: > 0 } template)
        {
            return new CustomIntradayResponse([], "źródło nie ma adresu wykresu z dnia");
        }

        // Zakres z zapasem na weekend i święta: „1D” - ostatnia sesja z kilku dni, „1T” - 5 sesji z dwóch tygodni.
        var week = span == IntradaySpan.Week;
        var to = clock.UtcNow;
        var url = CustomQuoteSchedule.IntradayUrlFor(template, symbol, week ? CustomQuoteSchedule.WeekCandleMinutes : CustomQuoteSchedule.DayCandleMinutes,
            to.AddDays(week ? -14 : -6), to);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            };
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                return new CustomIntradayResponse([], $"odmowa serwera (HTTP {(int)response.StatusCode})");
            }

            return await ReadLimitedAsync(response.Content, MaxBytes, timeout.Token) is { } content
                ? new CustomIntradayResponse(CandleParser.Parse(content, clock.ToUtc), null)
                : new CustomIntradayResponse([], $"odpowiedź za duża (ponad {MaxBytes / 1024 / 1024} MB)");
        }
        catch (FormatException ex)
        {
            return new CustomIntradayResponse([], ex.Message);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return new CustomIntradayResponse([], TimedOut);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return new CustomIntradayResponse([], DataSourceMonitor.Describe(ex));
        }
    }

    public async Task<CustomPageResponse> FetchPageAsync(string url, CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(PageTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            };
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                return new CustomPageResponse(false, null, null, $"odmowa serwera (HTTP {(int)response.StatusCode})");
            }

            if (response.Content.Headers.ContentType?.MediaType is { Length: > 0 } mediaType && !IsTextMediaType(mediaType))
            {
                return new CustomPageResponse(false, null, null, $"odpowiedź nie jest stroną tekstową ({mediaType})");
            }

            if (response.Content.Headers.ContentLength is > MaxPageBytes)
            {
                return new CustomPageResponse(false, null, null, $"strona za duża (ponad {MaxPageBytes / 1024 / 1024} MB)");
            }

            var bytes = await ReadLimitedAsync(response.Content, MaxPageBytes, timeout.Token);
            if (bytes is null)
            {
                return new CustomPageResponse(false, null, null, $"strona za duża (ponad {MaxPageBytes / 1024 / 1024} MB)");
            }

            var text = Import.Common.CsvTools.Decode(bytes);
            var finalUrl = response.RequestMessage?.RequestUri?.AbsoluteUri ?? url;
            return new CustomPageResponse(true, text, finalUrl, null);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return new CustomPageResponse(false, null, null, $"serwer nie odpowiedział w {PageTimeout.TotalSeconds:0} s");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return new CustomPageResponse(false, null, null, DataSourceMonitor.Describe(ex));
        }
    }

    private static bool IsTextMediaType(string mediaType) =>
        mediaType.StartsWith("text/", StringComparison.OrdinalIgnoreCase)
        || mediaType.Equals("application/xhtml+xml", StringComparison.OrdinalIgnoreCase)
        || mediaType.Equals("application/xml", StringComparison.OrdinalIgnoreCase)
        || mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
        || mediaType.EndsWith("+xml", StringComparison.OrdinalIgnoreCase)
        || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase);

    private static readonly string TimedOut = $"serwer nie przesłał odpowiedzi w {RequestTimeout.TotalSeconds:0} s";

    /// <summary>Treść odpowiedzi najwyżej <paramref name="limit"/> (serwer bez długości w nagłówku też nie przyśle więcej); więcej - null.</summary>
    private static async Task<byte[]?> ReadLimitedAsync(HttpContent content, long limit, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > limit)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
