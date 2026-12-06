using System.Text.Json;
using FinTeczka.Application.Notifications;

namespace FinTeczka.Infrastructure.Notifications;

/// <summary>
/// Wysyłka powiadomień przez Pushover (https://pushover.net/api): POST formularza z tokenem aplikacji i kluczem użytkownika. Odmowa serwisu
/// (4xx - np. zły token) to <see cref="PushoverRejectedException"/> z powodem z odpowiedzi; przeciążenie i błędy serwera - wyjątek HTTP,
/// po którym wysyłka ponawia się przy następnym przebiegu.
/// </summary>
public sealed class PushoverClient(HttpClient http) : IPushoverClient
{
    public const string HttpClientName = "pushover";
    public static readonly Uri BaseAddress = new("https://api.pushover.net/");

    public async Task SendAsync(PushoverMessage message, CancellationToken ct = default)
    {
        var form = new Dictionary<string, string>
        {
            ["token"] = message.Token, ["user"] = message.User, ["title"] = message.Title, ["message"] = message.Message,
        };
        if (message.Url is { } url)
        {
            form["url"] = url;
            if (message.UrlTitle is { } urlTitle)
            {
                form["url_title"] = urlTitle;
            }
        }

        using var content = new FormUrlEncodedContent(form);
        using var response = await http.PostAsync("1/messages.json", content, ct);
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var status = (int)response.StatusCode;
        if (status is < 400 or >= 500 or 429)
        {
            throw new HttpRequestException($"Pushover odpowiedział kodem {status}.", null, response.StatusCode);
        }

        // {"errors":["application token is invalid"],"status":0,"request":"…"} - powód bez tokenu i klucza.
        var reason = $"kod {status}";
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("errors", out var errors)
                && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
            {
                reason = string.Join("; ", errors.EnumerateArray().Select(e => e.ToString()));
            }
        }
        catch (JsonException)
        {
            // Odpowiedź nie jest JSON-em - zostaje sam kod.
        }

        throw new PushoverRejectedException(reason);
    }
}
