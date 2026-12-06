using System.Net;
using System.Net.Http.Headers;
using FinTeczka.Application.Common;
using FinTeczka.Infrastructure.MarketData.Custom;

namespace FinTeczka.Infrastructure.Tests.Providers;

/// <summary>
/// Pobieranie strony do wykrywania własnych źródeł notowań (<see cref="CustomQuoteFeed.FetchPageAsync"/>): błąd sieci to odpowiedź z opisem,
/// a nie wyjątek - wykrywanie przegląda kilkanaście podstron i jedna zerwana nie może go przerwać.
/// </summary>
public class CustomQuoteFeedTests
{
    [Fact]
    public async Task A_connection_broken_in_the_middle_of_the_page_is_a_failed_response_not_an_exception()
    {
        using var http = new HttpClient(new BrokenBodyHandler());
        var feed = new CustomQuoteFeed(http, new AppClock(TimeProvider.System));

        var page = await feed.FetchPageAsync("https://notowania.example/");

        Assert.False(page.Ok);
        Assert.Contains("połączenie ze źródłem przerwane", page.Error, StringComparison.Ordinal);
    }

    /// <summary>Serwer wysyła nagłówki i zrywa połączenie w trakcie treści.</summary>
    private sealed class BrokenBodyHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = new StreamContent(new BrokenStream());
            content.Headers.ContentType = new MediaTypeHeaderValue("text/html");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content, RequestMessage = request });
        }
    }

    private sealed class BrokenStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("The response ended prematurely.");

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
