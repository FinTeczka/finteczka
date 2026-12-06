using System.Net;
using System.Text;
using FinTeczka.Application.Notifications;
using FinTeczka.Infrastructure.Notifications;
using FinTeczka.Infrastructure.Tests.TestSupport;

namespace FinTeczka.Infrastructure.Tests.Providers;

/// <summary>Wysyłka powiadomień przez Pushover (Opis.txt pkt 55) - bez sieci, odpowiedzi podstawione.</summary>
public class PushoverClientTests
{
    private static readonly PushoverMessage Message = new(new string('t', 30), new string('u', 30), "FinTeczka - termin", "Przegląd: Kominiarski (Dom) - do 05.11.2026",
        "https://finteczka.example.com/estates/1", "Otwórz FinTeczkę");

    private static PushoverClient Client(Func<HttpRequestMessage, HttpResponseMessage> respond) =>
        new(new HttpClient(new FakeHttpMessageHandler(respond)) { BaseAddress = PushoverClient.BaseAddress });

    [Fact]
    public async Task Message_is_posted_as_a_form_with_the_token_and_the_user_key()
    {
        string? url = null, form = null;
        var client = Client(request =>
        {
            (url, form) = (request.RequestUri!.ToString(), request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"status":1,"request":"abc"}""", Encoding.UTF8, "application/json") };
        });

        await client.SendAsync(Message);

        Assert.Equal("https://api.pushover.net/1/messages.json", url);
        var fields = form!.Split('&').Select(f => f.Split('=')).ToDictionary(f => f[0], f => Uri.UnescapeDataString(f[1].Replace('+', ' ')));
        Assert.Equal((Message.Token, Message.User, Message.Title, Message.Message, Message.Url, Message.UrlTitle),
            (fields["token"], fields["user"], fields["title"], fields["message"], fields["url"], fields["url_title"]));
    }

    [Fact]
    public async Task Rejection_carries_the_reason_from_the_service_and_overload_can_be_retried()
    {
        var rejected = Client(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("""{"token":"invalid","errors":["application token is invalid, see https://pushover.net/api"],"status":0}""", Encoding.UTF8, "application/json"),
        });
        var error = await Assert.ThrowsAsync<PushoverRejectedException>(() => rejected.SendAsync(Message));
        Assert.Equal("application token is invalid, see https://pushover.net/api", error.Message);
        Assert.DoesNotContain(Message.Token, error.Message, StringComparison.Ordinal);

        // Odpowiedź bez JSON-a - sam kod; przeciążenie (429) i błąd serwera to nie odmowa - wysyłka ponowi się później.
        var plain = Client(_ => new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("Forbidden") });
        Assert.Equal("kod 403", (await Assert.ThrowsAsync<PushoverRejectedException>(() => plain.SendAsync(Message))).Message);
        foreach (var status in new[] { HttpStatusCode.TooManyRequests, HttpStatusCode.BadGateway })
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => Client(_ => new HttpResponseMessage(status)).SendAsync(Message));
        }
    }
}
