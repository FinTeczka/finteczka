using FinTeczka.Domain.Accounts;
using FinTeczka.Infrastructure.Logos;
using FinTeczka.Infrastructure.Tests.TestSupport;

namespace FinTeczka.Infrastructure.Tests.Providers;

public class LogoSourcesTests
{
    [Fact]
    public async Task Broker_icon_timeout_gives_initials_badge_instead_of_error()
    {
        // Prawdziwy timeout HttpClienta: TaskCanceledException, choć token wywołującego nie jest anulowany.
        using var http = new HttpClient(new HangingHandler()) { Timeout = TimeSpan.FromMilliseconds(100) };

        Assert.Null(await new BrokerIconSource(http).GetAsync(BrokerKind.Exante));
    }

    [Fact]
    public async Task Transient_network_failure_is_remembered_briefly_and_a_missing_icon_for_long()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        var online = false;
        using var handler = new FakeHttpMessageHandler(request =>
        {
            if (!online)
            {
                throw new HttpRequestException("Brak sieci");
            }

            return request.RequestUri!.Query.Contains("revolut", StringComparison.Ordinal)
                ? new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)
                : new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(new byte[200]) { Headers = { ContentType = new("image/png") } },
                };
        });
        using var http = handler.CreateClient();
        var source = new BrokerIconSource(http, time);

        // Aplikacja wystartowała przed Wi-Fi: brak ikony, ale bez zapamiętania na 12 h.
        Assert.Null(await source.GetAsync(BrokerKind.Degiro));
        online = true;
        Assert.Null(await source.GetAsync(BrokerKind.Degiro)); // krótka przerwa - bez nowego zapytania
        time.Advance(TimeSpan.FromMinutes(11));
        Assert.NotNull(await source.GetAsync(BrokerKind.Degiro));

        // Jednoznaczny brak ikony (404) - zapamiętany na długo.
        Assert.Null(await source.GetAsync(BrokerKind.Revolut));
        var requests = handler.Requests.Count;
        time.Advance(TimeSpan.FromMinutes(11));
        Assert.Null(await source.GetAsync(BrokerKind.Revolut));
        Assert.Equal(requests, handler.Requests.Count);
    }

    [Fact]
    public async Task Institution_icons_are_raster_images_only()
    {
        // SVG podany z adresu aplikacji i otwarty wprost mógłby wykonać skrypt - ikona instytucji tylko jako obrazek rastrowy.
        using var handler = new FakeHttpMessageHandler(request => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(new byte[200])
            {
                Headers = { ContentType = new(request.RequestUri!.Query.Contains("svg-bank", StringComparison.Ordinal) ? "image/svg+xml" : "image/x-icon") },
            },
        });
        using var http = handler.CreateClient();
        var source = new BrokerIconSource(http);

        Assert.Null(await source.GetByDomainAsync("svg-bank.example.pl"));
        Assert.Equal("image/x-icon", (await source.GetByDomainAsync("ico-bank.example.pl"))!.ContentType);
    }

    /// <summary>Serwer przyjmuje połączenie i nie odpowiada.</summary>
    private sealed class HangingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("Nieosiągalne.");
        }
    }
}
