using System.Net;
using System.Text;
using FinTeczka.Application.Abstractions;
using FinTeczka.Infrastructure.Import.Brokers;
using FinTeczka.Infrastructure.Tests.Import;
using FinTeczka.Infrastructure.Tests.TestSupport;

namespace FinTeczka.Infrastructure.Tests.Providers;

/// <summary>Flex Web Service Interactive Brokers (Opis.txt pkt 63) - bez sieci, odpowiedzi podstawione; token i numery zmyślone.</summary>
public class IbkrFlexClientTests
{
    private const string Token = "123456789012345678901234";
    private const string Accepted = "<FlexStatementResponse timestamp='01 April, 2025 10:15 AM EDT'><Status>Success</Status><ReferenceCode>7729029235</ReferenceCode>"
                                    + "<Url>https://gdcdyn.interactivebrokers.com/Universal/servlet/FlexStatementService.GetStatement</Url></FlexStatementResponse>";

    private static string Refusal(int code, string message, string status = "Fail") =>
        $"<FlexStatementResponse timestamp='01 April, 2025 10:15 AM EDT'><Status>{status}</Status><ErrorCode>{code}</ErrorCode><ErrorMessage>{message}</ErrorMessage></FlexStatementResponse>";

    private static HttpResponseMessage Text(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "text/plain") };

    private static (IbkrFlexClient Client, FakeHttpMessageHandler Handler, List<TimeSpan> Waits) Client(Func<HttpRequestMessage, int, HttpResponseMessage> respond)
    {
        var (count, waits) = (0, new List<TimeSpan>());
        var handler = new FakeHttpMessageHandler(request => respond(request, ++count));
        var client = new IbkrFlexClient(new HttpClient(handler) { BaseAddress = IbkrFlexClient.BaseAddress })
        {
            Delay = (wait, _) =>
            {
                waits.Add(wait);
                return Task.CompletedTask;
            },
        };
        return (client, handler, waits);
    }

    [Fact]
    public async Task Report_is_requested_and_collected_when_ready()
    {
        // Zlecenie przyjęte, pierwszy odbiór za wcześnie (raport w przygotowaniu), drugi wydaje plik.
        var (client, handler, waits) = Client((_, n) => Text(n switch
        {
            1 => Accepted,
            2 => Refusal(1019, "Statement generation in progress. Please try again shortly.", "Warn"),
            _ => IbkrFlexSamples.Statement,
        }));

        var report = await client.DownloadAsync(Token, "800969");

        Assert.StartsWith("<FlexQueryResponse", Encoding.UTF8.GetString(report), StringComparison.Ordinal);
        Assert.Equal(
        [
            $"https://ndcdyn.interactivebrokers.com/AccountManagement/FlexWebService/SendRequest?t={Token}&q=800969&v=3",
            $"https://ndcdyn.interactivebrokers.com/AccountManagement/FlexWebService/GetStatement?t={Token}&q=7729029235&v=3",
            $"https://ndcdyn.interactivebrokers.com/AccountManagement/FlexWebService/GetStatement?t={Token}&q=7729029235&v=3",
        ], handler.Requests.Select(r => r.ToString()));
        // Odstępy między żądaniami - usługa przyjmuje jedno na sekundę.
        Assert.Equal(2, waits.Count);
        Assert.All(waits, w => Assert.True(w >= TimeSpan.FromSeconds(3)));
    }

    [Theory]
    [InlineData(1012, "Token has expired.", true, "Token Flex Web Service wygasł")]
    [InlineData(1015, "Token is invalid.", true, "jest nieprawidłowy")]
    [InlineData(1014, "Query is invalid.", true, "Numer zapytania (Query ID) jest nieprawidłowy")]
    [InlineData(1013, "IP restriction.", true, "ograniczenie adresów IP")]
    [InlineData(1003, "Statement is not available.", false, "nie jest teraz dostępny")]
    [InlineData(1999, "Something new.", false, "IBKR: Something new. (kod 1999)")]
    public async Task Refused_request_says_why_and_whether_retrying_makes_sense(int code, string message, bool permanent, string expected)
    {
        var (client, handler, _) = Client((_, _) => Text(Refusal(code, message)));

        var ex = await Assert.ThrowsAsync<IbkrFlexException>(() => client.DownloadAsync(Token, "800969"));

        Assert.Equal((code, permanent), (ex.Code, ex.IsPermanent));
        Assert.Contains(expected, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Token, ex.Message, StringComparison.Ordinal);
        Assert.Single(handler.Requests); // odmowa zlecenia - bez prób odbioru
    }

    [Fact]
    public async Task Period_goes_into_the_request_and_replaces_the_one_saved_in_the_query()
    {
        var (client, handler, _) = Client((_, n) => Text(n == 1 ? Accepted : IbkrFlexSamples.Statement));

        await client.DownloadAsync(Token, "800969", new FlexPeriod(new DateOnly(2024, 1, 1), new DateOnly(2024, 12, 30)));

        Assert.Equal($"https://ndcdyn.interactivebrokers.com/AccountManagement/FlexWebService/SendRequest?t={Token}&q=800969&v=3&fd=20240101&td=20241230",
            handler.Requests[0].ToString());
        Assert.DoesNotContain("fd=", handler.Requests[1].ToString(), StringComparison.Ordinal); // odbiór tylko z kodem raportu
    }

    [Fact]
    public async Task Request_refused_for_too_many_requests_is_repeated_after_a_pause()
    {
        // Kilka raportów pod rząd wyczerpuje limit żądań na minutę: zlecenie ponawia się po przerwie i przechodzi.
        var (client, handler, waits) = Client((_, n) => Text(n switch
        {
            1 => Refusal(1018, "Too many requests have been made from this token. Please try again shortly."),
            2 => Accepted,
            _ => IbkrFlexSamples.Statement,
        }));

        await client.DownloadAsync(Token, "800969");

        Assert.Equal(3, handler.Requests.Count);
        Assert.True(waits[0] >= TimeSpan.FromSeconds(30));

        // Limit trzyma dalej - po trzech próbach komunikat zamiast pętli bez końca.
        var (busy, busyHandler, _) = Client((_, _) => Text(Refusal(1018, "Too many requests have been made from this token. Please try again shortly.")));
        var ex = await Assert.ThrowsAsync<IbkrFlexException>(() => busy.DownloadAsync(Token, "800969"));
        Assert.Equal((1018, false), (ex.Code, ex.IsPermanent));
        Assert.Contains("Za dużo żądań", ex.Message, StringComparison.Ordinal);
        Assert.Equal(3, busyHandler.Requests.Count);
    }

    [Fact]
    public async Task Report_that_never_gets_ready_gives_up_within_the_request_limit()
    {
        var (client, handler, waits) = Client((_, n) => Text(n == 1 ? Accepted : Refusal(1019, "Statement generation in progress. Please try again shortly.", "Warn")));

        var ex = await Assert.ThrowsAsync<IbkrFlexException>(() => client.DownloadAsync(Token, "800969"));

        Assert.Contains("nie przygotował raportu na czas", ex.Message, StringComparison.Ordinal);
        Assert.False(ex.IsPermanent);
        Assert.True(handler.Requests.Count <= 10, "usługa przyjmuje dziesięć żądań na minutę");
        Assert.True(waits.Sum(w => w.TotalSeconds) >= 60);
    }

    [Fact]
    public async Task Refusal_while_collecting_stops_at_once_and_other_formats_are_explained()
    {
        var (expired, handler, _) = Client((_, n) => Text(n == 1 ? Accepted : Refusal(1012, "Token has expired.")));
        Assert.True((await Assert.ThrowsAsync<IbkrFlexException>(() => expired.DownloadAsync(Token, "800969"))).IsPermanent);
        Assert.Equal(2, handler.Requests.Count);

        // Zapytanie ustawione na CSV zamiast XML.
        var (csv, _, _) = Client((_, n) => Text(n == 1 ? Accepted : "\"ClientAccountID\",\"Symbol\"\n\"U1234567\",\"AAPL\""));
        var ex = await Assert.ThrowsAsync<IbkrFlexException>(() => csv.DownloadAsync(Token, "800969"));
        Assert.Contains("wybierz Format: XML", ex.Message, StringComparison.Ordinal);

        var (down, _, _) = Client((_, _) => Text("Service Unavailable", HttpStatusCode.ServiceUnavailable));
        ex = await Assert.ThrowsAsync<IbkrFlexException>(() => down.DownloadAsync(Token, "800969"));
        Assert.Equal(("IBKR odpowiedział kodem HTTP 503 - spróbuj później.", false), (ex.Message, ex.IsPermanent));

        var (offline, _, _) = Client((request, _) => throw new HttpRequestException($"Connection refused ({request.RequestUri})"));
        ex = await Assert.ThrowsAsync<IbkrFlexException>(() => offline.DownloadAsync(Token, "800969"));
        Assert.Equal("Nie udało się połączyć z IBKR - spróbuj później.", ex.Message); // bez adresu żądania - jest w nim token
    }
}
