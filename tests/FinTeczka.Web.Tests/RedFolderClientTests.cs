using System.Collections.Concurrent;
using FinTeczka.Web.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Web.Tests;

/// <summary>Nagłówki stron pod linkami czerwonej teczki (pytania, „wszystko w porządku”, blokada dostępu) - wszystkie mają formularze.</summary>
public sealed class RedFolderClientTests
{
    [Fact]
    public void Token_pages_forbid_caching_the_way_form_protection_expects_so_it_does_not_override_the_headers_with_a_warning()
    {
        var log = new WarningLog();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(log));
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddAntiforgery();
        using var provider = services.BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = provider };

        RedFolderClient.ProtectTokenPage(http);
        // Formularz strony wydaje token ochrony formularzy (jak <AntiforgeryToken /> przy renderowaniu) - ten sprawdza nagłówki pamięci podręcznej.
        provider.GetRequiredService<IAntiforgery>().GetAndStoreTokens(http);

        // Wcześniej samo „no-store”: ochrona formularzy nadpisywała nagłówek i logowała przy każdym otwarciu „The 'Cache-Control' and 'Pragma'
        // headers have been overridden…”.
        Assert.Empty(log.Warnings);
        Assert.Equal("no-cache, no-store", http.Response.Headers.CacheControl.ToString());
        Assert.Equal("no-cache", http.Response.Headers.Pragma.ToString());
        Assert.Equal("no-referrer", http.Response.Headers["Referrer-Policy"].ToString());
        Assert.Equal("noindex, nofollow", http.Response.Headers["X-Robots-Tag"].ToString());
    }

    /// <summary>Ostrzeżenia z logu (wszystkie kategorie, także ASP.NET Core).</summary>
    private sealed class WarningLog : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _warnings = new();

        public IReadOnlyCollection<string> Warnings => _warnings;

        public ILogger CreateLogger(string categoryName) => new Logger(_warnings);

        public void Dispose()
        {
        }

        private sealed class Logger(ConcurrentQueue<string> warnings) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                {
                    warnings.Enqueue(formatter(state, exception));
                }
            }
        }
    }
}
