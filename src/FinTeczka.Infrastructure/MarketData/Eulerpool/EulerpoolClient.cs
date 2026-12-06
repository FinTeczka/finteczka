using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;

namespace FinTeczka.Infrastructure.MarketData.Eulerpool;

/// <summary>
/// Zapytania do Eulerpool (oficjalne API, darmowy klucz administratora z Ustawień), wspólne dla składów funduszy i zapasowych danych rynkowych:
/// klucz w nagłówku Authorization (nie w adresie - adresy zapytań trafiają do logów), odstęp między zapytaniami, licznik zapytań w miesiącu
/// (ustawienie globalne) i zapas limitu - po <see cref="MonthlyBudget"/> zapytaniach w miesiącu klient przestaje pytać
/// (<see cref="ApiQuotaExhaustedException"/>), zanim darmowy klucz zostanie zablokowany do końca miesiąca. Odrzucony klucz -
/// <see cref="ApiKeyRejectedException"/>, fundusz albo walor nieznany źródłu (404) - null.
/// </summary>
public sealed class EulerpoolClient(HttpClient http, SettingsService settings, IAppClock clock)
{
    public const string HttpClientName = "Eulerpool";
    public const string Provider = "Eulerpool";
    /// <summary>Miesięczny limit darmowego klucza (odnawia się 1. dnia miesiąca, UTC).</summary>
    public const int MonthlyLimit = 100_000;
    /// <summary>Po tylu zapytaniach w miesiącu program przestaje pytać - zapas na niedokładność licznika i zapytania spoza programu.</summary>
    public const int MonthlyBudget = 95_000;
    private const string Api = "https://api.eulerpool.com/api/1/";

    private string? _key;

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
        (await GetResponseAsync(pathAndQuery, ct))?.Body;

    /// <summary>Jak <see cref="GetAsync"/>, z typem treści odpowiedzi (np. obrazek logo).</summary>
    public async Task<(byte[] Body, string? MediaType)?> GetResponseAsync(string pathAndQuery, CancellationToken ct = default)
    {
        var key = await KeyAsync(ct) ?? throw new InvalidOperationException("Eulerpool: brak klucza - sprawdź IsEnabledAsync przed zapytaniem.");
        var day = DateOnly.FromDateTime(clock.UtcNow);
        if (await settings.GetEulerpoolUsageAsync(day, ct) >= MonthlyBudget)
        {
            throw new ApiQuotaExhaustedException(string.Create(Fmt, $"wyczerpany zapas zapytań w tym miesiącu ({MonthlyBudget:N0} z {MonthlyLimit:N0} darmowego klucza) - pobieranie wróci 1. dnia kolejnego miesiąca"));
        }

        await Task.Delay(Pause, ct);
        await settings.AddEulerpoolUsageAsync(day, 1, ct);
        using var request = new HttpRequestMessage(HttpMethod.Get, Api + pathAndQuery);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new ApiKeyRejectedException(Provider, response.StatusCode);
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"{Provider}: odpowiedź {(int)response.StatusCode}.", null, response.StatusCode);
        }

        return (await response.Content.ReadAsByteArrayAsync(ct), response.Content.Headers.ContentType?.MediaType);
    }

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
