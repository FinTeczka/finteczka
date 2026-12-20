using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Infrastructure.MarketData.Eulerpool;

/// <summary>
/// Zapytania do Eulerpool (oficjalne API, darmowy klucz administratora z Ustawień), wspólne dla składów funduszy i zapasowych danych rynkowych:
/// klucz w nagłówku Authorization (nie w adresie - adresy zapytań trafiają do logów), odstęp między zapytaniami, licznik zapytań w miesiącu
/// (ustawienie globalne) i zapas limitu - po <see cref="MonthlyBudget"/> zapytaniach w miesiącu klient przestaje pytać
/// (<see cref="ApiQuotaExhaustedException"/>), zanim darmowy klucz zostanie zablokowany do końca miesiąca. Odrzucony klucz -
/// <see cref="ApiKeyRejectedException"/>, fundusz albo walor nieznany źródłu (404) - null.
/// </summary>
public sealed partial class EulerpoolClient(HttpClient http, SettingsService settings, IAppClock clock, ILogger<EulerpoolClient>? logger = null)
{
    public const string HttpClientName = "Eulerpool";
    public const string Provider = "Eulerpool";
    /// <summary>Domyślny miesięczny limit darmowego klucza (odnawia się 1. dnia miesiąca, UTC; można go zmienić w Ustawieniach).</summary>
    public const int MonthlyLimit = SettingsService.DefaultEulerpoolMonthlyLimit;
    /// <summary>Domyślny bezpieczny zapas dla darmowego klucza - przy tylu zapytaniach w miesiącu klient przestaje pytać.</summary>
    public const int MonthlyBudget = 950;
    private const string Api = "https://api.eulerpool.com/api/1/";

    /// <summary>Bezpieczny próg zatrzymania dla danego limitu miesięcznego (5% zapasu, min. 5 zapytań dla limitów &gt; 20).</summary>
    public static int BudgetFor(int limit) =>
        limit <= 20 ? limit : limit - Math.Max(5, limit / 20);

    private string? _key;
    private long _networkCalls;

    /// <summary>Liczba odpowiedzi sieciowych (2xx / 404) odebranych od serwera Eulerpool przez tę instancję klienta.</summary>
    public long NetworkCalls => Interlocked.Read(ref _networkCalls);

    /// <summary>Odstęp przed każdym zapytaniem (w testach zero).</summary>
    public TimeSpan Pause { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Czy administrator podał klucz. Odczytany klucz jest pamiętany na czas instancji (przebieg zadania, obwód strony), a jego brak nie -
    /// klucz wpisany w Ustawieniach działa od razu także w otwartych stronach.
    /// </summary>
    public async Task<bool> IsEnabledAsync(CancellationToken ct = default) => await KeyAsync(ct) is not null;

    private async Task<string?> KeyAsync(CancellationToken ct) => _key ??= await settings.GetEulerpoolKeyAsync(ct);

    /// <summary>Treść odpowiedzi na <paramref name="pathAndQuery"/> (względem /api/1/); null - źródło nie zna waloru (404).</summary>
    public async Task<byte[]?> GetAsync(string pathAndQuery, CancellationToken ct = default) =>
        (await GetResponseAsync(pathAndQuery, ignoreLocalQuota: false, ct))?.Body;

    /// <summary>Jak <see cref="GetAsync(string, CancellationToken)"/>, z opcjonalnym ominięciem lokalnej blokady limitu (do ręcznego sprawdzenia klucza).</summary>
    public async Task<byte[]?> GetAsync(string pathAndQuery, bool ignoreLocalQuota, CancellationToken ct = default) =>
        (await GetResponseAsync(pathAndQuery, ignoreLocalQuota, ct))?.Body;

    /// <summary>Jak <see cref="GetAsync(string, CancellationToken)"/>, z typem treści odpowiedzi (np. obrazek logo).</summary>
    public Task<(byte[] Body, string? MediaType)?> GetResponseAsync(string pathAndQuery, CancellationToken ct = default) =>
        GetResponseAsync(pathAndQuery, ignoreLocalQuota: false, ct);

    private async Task<(byte[] Body, string? MediaType)?> GetResponseAsync(string pathAndQuery, bool ignoreLocalQuota, CancellationToken ct)
    {
        var key = await KeyAsync(ct) ?? throw new InvalidOperationException("Eulerpool: brak klucza - sprawdź IsEnabledAsync przed zapytaniem.");
        var day = DateOnly.FromDateTime(clock.UtcNow);
        var limit = await settings.GetEulerpoolMonthlyLimitAsync(ct);
        var budget = BudgetFor(limit);
        if (ignoreLocalQuota)
        {
            await settings.AddEulerpoolUsageAsync(day, 1, ct);
        }
        else if (!await settings.TryReserveEulerpoolUsageAsync(day, budget, ct))
        {
            throw new ApiQuotaExhaustedException(string.Create(Fmt, $"wyczerpany zapas zapytań w tym miesiącu ({budget:N0} z {limit:N0} w limicie) - pobieranie wróci 1. dnia kolejnego miesiąca"));
        }

        HttpResponseMessage response;
        try
        {
            await Task.Delay(Pause, ct);
            using var request = new HttpRequestMessage(HttpMethod.Get, Api + pathAndQuery);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            response = await http.SendAsync(request, ct);
        }
        catch
        {
            // Błąd połączenia, przekroczony czas albo przerwanie przed odpowiedzią - zwracamy zarezerwowane zapytanie.
            await settings.ReleaseEulerpoolUsageAsync(day, CancellationToken.None);
            throw;
        }

        using (response)
        {
            if (pathAndQuery == "market/market-status")
            {
                LogQuotaHeaders(response.Headers, "Check");
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                // Odpowiedzi 404 (np. brak konsensusu dla spółki) Eulerpool nie nalicza do miesięcznego limitu, ale serwer odpowiedział.
                Interlocked.Increment(ref _networkCalls);
                if (TryParseMonthlyUsageFromHeaders(response.Headers, limit) is { } headerUsedOn404)
                {
                    await settings.SyncEulerpoolUsageAsync(day, headerUsedOn404, ct);
                }
                else
                {
                    await settings.ReleaseEulerpoolUsageAsync(day, ct);
                }

                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                if (IsMonthlyQuotaExceeded(body))
                {
                    if (pathAndQuery != "market/market-status")
                    {
                        LogQuotaHeaders(response.Headers, "QuotaExceeded");
                    }

                    if (TryParseServerUsed(body) is { } serverUsed)
                    {
                        await settings.SyncEulerpoolUsageAsync(day, Math.Max(budget, serverUsed), ct);
                    }
                    else
                    {
                        await settings.MarkEulerpoolQuotaExhaustedAsync(day, budget, ct);
                    }

                    throw new ApiQuotaExhaustedException(string.Create(Fmt, $"Eulerpool zgłosił wyczerpany limit zapytań w tym miesiącu ({limit:N0}) - pobieranie wróci 1. dnia kolejnego miesiąca"));
                }

                if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
                {
                    // Odrzucone 429 oraz chwilowe błędy serwera 5xx nie są naliczane do miesięcznego limitu.
                    await settings.ReleaseEulerpoolUsageAsync(day, ct);
                    throw new HttpRequestException($"{Provider}: odpowiedź {(int)response.StatusCode}.", null, response.StatusCode);
                }

                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    throw new ApiKeyRejectedException(Provider, response.StatusCode);
                }

                throw new HttpRequestException($"{Provider}: odpowiedź {(int)response.StatusCode}.", null, response.StatusCode);
            }

            Interlocked.Increment(ref _networkCalls);
            if (TryParseMonthlyUsageFromHeaders(response.Headers, limit) is { } headerUsed)
            {
                await settings.SyncEulerpoolUsageAsync(day, headerUsed, ct);
            }

            return (await response.Content.ReadAsByteArrayAsync(ct), response.Content.Headers.ContentType?.MediaType);
        }
    }

    private static readonly string[] MonthlyUsedHeaders =
    [
        "X-Monthly-Quota-Used",
        "X-Quota-Used",
        "X-RateLimit-Monthly-Used",
        "X-Eulerpool-Monthly-Used",
    ];

    private static readonly (string Limit, string Remaining)[] MonthlyLimitRemainingPairs =
    [
        ("X-Monthly-Quota-Limit", "X-Monthly-Quota-Remaining"),
        ("X-Quota-Limit", "X-Quota-Remaining"),
        ("X-RateLimit-Monthly-Limit", "X-RateLimit-Monthly-Remaining"),
        ("X-Eulerpool-Monthly-Limit", "X-Eulerpool-Monthly-Remaining"),
    ];

    /// <summary>
    /// Odczytuje miesięczne zużycie zapytań z nagłówków odpowiedzi HTTP (0 dodatkowych zapytań).
    /// Pomija krótkie limity minutowe/sekundowe (np. 60/min), żeby nie nadpisać licznika miesięcznego.
    /// </summary>
    internal static int? TryParseMonthlyUsageFromHeaders(HttpResponseHeaders headers, int configuredLimit)
    {
        foreach (var name in MonthlyUsedHeaders)
        {
            if (TryReadHeaderInt(headers, name) is >= 0 and var used)
            {
                return used;
            }
        }

        foreach (var (limitName, remainingName) in MonthlyLimitRemainingPairs)
        {
            if (TryReadHeaderInt(headers, limitName) is > 0 and var limit
                && TryReadHeaderInt(headers, remainingName) is >= 0 and var remaining)
            {
                return Math.Max(0, limit - remaining);
            }
        }

        foreach (var (limitName, remainingName) in GenericRateLimitPairs)
        {
            if (TryReadHeaderInt(headers, limitName) is >= 100 and var rateLimit
                && TryReadHeaderInt(headers, remainingName) is >= 0 and var rateRemaining
                && rateLimit == configuredLimit)
            {
                return Math.Max(0, rateLimit - rateRemaining);
            }
        }

        return null;
    }

    private static readonly (string Limit, string Remaining)[] GenericRateLimitPairs =
    [
        ("X-RateLimit-Limit", "X-RateLimit-Remaining"),
        ("RateLimit-Limit", "RateLimit-Remaining"),
    ];

    private static int? TryReadHeaderInt(HttpResponseHeaders headers, string name)
    {
        if (!headers.TryGetValues(name, out var values))
        {
            return null;
        }

        foreach (var value in values)
        {
            if (int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    private void LogQuotaHeaders(HttpResponseHeaders headers, string context)
    {
        if (logger is null)
        {
            return;
        }

        var interesting = headers
            .Where(h => h.Key.Contains("rate", StringComparison.OrdinalIgnoreCase)
                        || h.Key.Contains("limit", StringComparison.OrdinalIgnoreCase)
                        || h.Key.Contains("quota", StringComparison.OrdinalIgnoreCase)
                        || h.Key.Contains("credit", StringComparison.OrdinalIgnoreCase)
                        || h.Key.Contains("usage", StringComparison.OrdinalIgnoreCase)
                        || h.Key.Contains("remaining", StringComparison.OrdinalIgnoreCase))
            .Select(h => $"{h.Key}={string.Join(",", h.Value)}")
            .ToList();
        if (interesting.Count > 0 || context == "Check")
        {
            logger.LogInformation("Eulerpool ({Context}): nagłówki limitu: {Headers}", context, interesting.Count > 0 ? string.Join("; ", interesting) : "brak");
        }
    }

    /// <summary>Rozpoznaje odpowiedź API o przekroczeniu miesięcznego limitu (<c>monthly_quota_exceeded</c> / <c>request limit exceeded</c>).</summary>
    internal static bool IsMonthlyQuotaExceeded(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return false;
        }

        return body.Contains("monthly_quota_exceeded", StringComparison.OrdinalIgnoreCase)
            || body.Contains("monthly request limit exceeded", StringComparison.OrdinalIgnoreCase)
            || body.Contains("request limit exceeded", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Odczytuje liczbę zużytych zapytań z komunikatu serwera (np. „You used 1,577 of 1,000” → 1577).</summary>
    internal static int? TryParseServerUsed(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        var match = ServerUsedPattern().Match(body);
        if (!match.Success)
        {
            return null;
        }

        var digits = match.Groups[1].Value.Replace(",", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .Replace("\u00A0", string.Empty, StringComparison.Ordinal);
        return int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var used) && used >= 0 ? used : null;
    }

    [GeneratedRegex(@"\bused\s+([0-9][0-9,\s\u00A0]*)\s+of\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ServerUsedPattern();

    private static readonly CultureInfo Fmt = CultureInfo.GetCultureInfo("pl-PL");

    // --- Wspólne odczyty odpowiedzi ---

    /// <summary>Wiersze odpowiedzi - tablica obiektów; inny kształt to zmiana interfejsu (wyjątek trafia do dziennika źródeł).</summary>
    internal static List<JsonElement> Rows(byte[]? json)
    {
        if (json is null)
        {
            return [];
        }

        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException($"oczekiwano tablicy, a jest {document.RootElement.ValueKind}");
        }

        return document.RootElement.EnumerateArray().Select(e => e.Clone()).ToList();
    }

    internal static string? Text(JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
        && value.GetString()?.Trim() is { Length: > 0 } text ? text : null;

    internal static decimal? Number(JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out var value) ? Number(value) : null;

    internal static decimal? Number(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number) ? number
        : value.ValueKind == JsonValueKind.String && decimal.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed
        : null;

    /// <summary>Chwila z odpowiedzi: liczba (sekundy albo milisekundy od 1970) albo tekst daty (ISO, „rrrr-mm-dd gg:mm”) w UTC.</summary>
    internal static DateTime? Time(JsonElement value)
    {
        if (Number(value) is { } number && value.ValueKind == JsonValueKind.Number)
        {
            var ms = number > 100_000_000_000m ? (long)number : (long)(number * 1000);
            return DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
        }

        return value.ValueKind == JsonValueKind.String
               && DateTime.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)
            ? at
            : null;
    }

    internal static DateTime? Time(JsonElement row, string name) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out var value) ? Time(value) : null;

    internal static DateOnly? Date(JsonElement row, string name) =>
        Text(row, name) is { } text && DateOnly.TryParse(text.Length >= 10 ? text[..10] : text, CultureInfo.InvariantCulture, out var date) ? date : null;
}
