using System.Net;
using System.Text.Json;
using FinTeczka.Application.Common;
using FinTeczka.Application.Notifications;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Users;

namespace FinTeczka.Application.Tests;

/// <summary>Awarie zewnętrznych źródeł danych: dziennik, powiadomienie administratorów po progu i po powrocie źródła (Opis.txt pkt 71).</summary>
public class DataSourceMonitorTests
{
    private static readonly string Token = new('t', 30);
    private static readonly string UserKey = new('u', 30);

    /// <summary>Administrator (pierwszy zarejestrowany) z powiadomieniami Pushover; odświeżany jest jeden walor.</summary>
    private static async Task<(TestHost Host, User Admin)> SetUpAsync()
    {
        var host = new TestHost(new DateTimeOffset(2025, 10, 15, 8, 0, 0, TimeSpan.Zero)); // 10:00 czasu polskiego
        var admin = await host.RegisterAsync("jan");
        await host.Notifications.SaveSettingsAsync(admin.Id, new NotificationSettings { Pushover = true, PushoverToken = Token, PushoverUser = UserKey });
        var aapl = await host.AddInstrumentAsync("AAPL", 230m, "USD", exchange: "NMS");
        await host.Get<WatchlistService>().SetAsync(admin.Id, aapl.Id, true);
        return (host, admin);
    }

    private static MarketDataService Market(TestHost host) => host.Get<MarketDataService>();

    private static DataSourceMonitor Monitor(TestHost host) => host.Get<DataSourceMonitor>();

    [Fact]
    public async Task Failed_and_recovered_quotes_are_logged_with_repeated_errors_collapsed_into_one_entry()
    {
        var (host, _) = await SetUpAsync();
        using var dispose = host;

        await Market(host).RefreshQuotesAsync();
        var report = await Monitor(host).GetAsync();
        var (source, state) = Assert.Single(report.Sources);
        Assert.Equal((DataSource.Quotes, "Fake", false), (source, state.Provider, state.IsFailing));
        Assert.Empty(report.Log); // bez awarii dziennik pusty

        // Źródło odrzuca zapytania - trzy odświeżenia z tym samym błędem to jeden wpis z licznikiem.
        host.Quotes.Failure = new HttpRequestException("Unauthorized", null, HttpStatusCode.Unauthorized);
        for (var i = 0; i < 3; i++)
        {
            host.Time.Advance(TimeSpan.FromMinutes(15));
            await Market(host).RefreshQuotesAsync();
        }

        report = await Monitor(host).GetAsync();
        state = report.Sources.Single().State;
        Assert.Equal((true, 3, new DateTime(2025, 10, 15, 8, 15, 0)), (state.IsFailing, state.Failures, state.FailingSinceUtc));
        Assert.Contains("odpowiedź 401", state.LastError, StringComparison.Ordinal);
        Assert.Contains("możliwa zmiana interfejsu", state.LastError, StringComparison.Ordinal);
        var failure = Assert.Single(report.Log);
        Assert.Equal((DataSourceEventKind.Failure, 3, new DateTime(2025, 10, 15, 8, 45, 0)), (failure.Kind, failure.Count, failure.LastAtUtc));

        // Inny błąd to nowy wpis; powrót źródła - wpis „działa ponownie”, stan bez awarii.
        host.Quotes.Failure = new HttpRequestException("Service Unavailable", null, HttpStatusCode.ServiceUnavailable);
        host.Time.Advance(TimeSpan.FromMinutes(15));
        await Market(host).RefreshQuotesAsync();
        host.Quotes.Failure = null;
        host.Time.Advance(TimeSpan.FromMinutes(15));
        await Market(host).RefreshQuotesAsync();

        report = await Monitor(host).GetAsync();
        Assert.False(report.Sources.Single().State.IsFailing);
        Assert.Equal([DataSourceEventKind.Recovered, DataSourceEventKind.Failure, DataSourceEventKind.Failure], report.Log.Select(e => e.Kind)); // od najnowszego
        Assert.Contains("działa ponownie po 60 min (4 nieudane próby)", report.Log[0].Message, StringComparison.Ordinal);
        Assert.Contains("błąd serwera źródła (odpowiedź 503)", report.Log[1].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Source_returning_no_quotes_at_all_is_a_failure_and_a_missing_single_symbol_is_not()
    {
        var (host, admin) = await SetUpAsync();
        using var dispose = host;
        var msft = await host.AddInstrumentAsync("MSFT", 400m, "USD", exchange: "NMS");
        await host.Get<WatchlistService>().SetAsync(admin.Id, msft.Id, true);

        // Jeden symbol bez notowania (np. wycofany) - źródło działa.
        host.Quotes.Remove("MSFT");
        await Market(host).RefreshQuotesAsync();
        Assert.False((await Monitor(host).GetAsync()).Sources.Single().State.IsFailing);

        // Żadnego notowania, choć zapytanie przeszło (np. pusta odpowiedź po zmianie interfejsu) - awaria.
        host.Quotes.Remove("AAPL");
        await Market(host).RefreshQuotesAsync();
        var state = (await Monitor(host).GetAsync()).Sources.Single().State;
        Assert.True(state.IsFailing);
        Assert.Equal("Fake: nie zwrócił żadnego notowania (2 walorów)", state.LastError);
    }

    [Fact]
    public async Task Admins_are_notified_once_after_the_threshold_and_again_when_the_source_works_again()
    {
        var (host, admin) = await SetUpAsync();
        using var dispose = host;
        var ewa = await host.RegisterAsync("ewa"); // zwykły użytkownik z Pushover - powiadomień o źródłach nie dostaje
        await host.Notifications.SaveSettingsAsync(ewa.Id, new NotificationSettings { Pushover = true, PushoverToken = Token, PushoverUser = new string('e', 30) });
        await Assert.ThrowsAsync<AccessDeniedException>(() => Monitor(host).SetAlertHoursAsync(ewa.Id, 2));
        await Assert.ThrowsAsync<DomainException>(() => Monitor(host).SetAlertHoursAsync(admin.Id, 0));
        await Monitor(host).SetAlertHoursAsync(admin.Id, 2);

        host.Quotes.Failure = new HttpRequestException("Forbidden", null, HttpStatusCode.Forbidden);
        await Market(host).RefreshQuotesAsync(); // awaria od 8:00 UTC (10:00)
        host.Time.Advance(TimeSpan.FromHours(1));
        await Market(host).RefreshQuotesAsync();
        Assert.Equal(0, await host.Notifications.SendDataSourceNoticesAsync()); // godzina - przed progiem

        host.Time.Advance(TimeSpan.FromHours(1));
        await Market(host).RefreshQuotesAsync();
        Assert.Equal(1, await host.Notifications.SendDataSourceNoticesAsync());
        var alert = Assert.Single(host.Pushover.Sent);
        Assert.Equal((UserKey, "FinTeczka - nie działa źródło danych: Fake"), (alert.User, alert.Title));
        Assert.Contains("brak udanego pobrania od 15.10.2025 10:00 (3 nieudane próby)", alert.Message, StringComparison.Ordinal);
        Assert.Contains("odpowiedź 403", alert.Message, StringComparison.Ordinal);
        Assert.Equal(0, await host.Notifications.SendDataSourceNoticesAsync()); // o tej awarii już powiadomiono

        // W nocy powiadomienia czekają do rana; powrót źródła - jedno powiadomienie, potem cisza.
        host.Quotes.Failure = null;
        host.Time.SetUtcNow(new DateTimeOffset(2025, 10, 15, 21, 0, 0, TimeSpan.Zero)); // 23:00
        await Market(host).RefreshQuotesAsync();
        Assert.Equal(0, await host.Notifications.SendDataSourceNoticesAsync());
        host.Time.SetUtcNow(new DateTimeOffset(2025, 10, 16, 6, 30, 0, TimeSpan.Zero)); // 8:30
        Assert.Equal(1, await host.Notifications.SendDataSourceNoticesAsync());
        Assert.Equal("FinTeczka - źródło danych działa ponownie: Fake", host.Pushover.Sent[^1].Title);
        Assert.Equal(0, await host.Notifications.SendDataSourceNoticesAsync());
        Assert.Equal(2, host.Pushover.Sent.Count);

        var log = (await Monitor(host).GetAsync()).Log;
        Assert.Equal([DataSourceEventKind.RecoveryNotified, DataSourceEventKind.Recovered, DataSourceEventKind.AlertSent, DataSourceEventKind.Failure],
            log.Select(e => e.Kind));
        Assert.Contains("administratorów: 1", log[2].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_new_failure_before_the_recovery_notice_is_notified_again()
    {
        var (host, admin) = await SetUpAsync();
        using var dispose = host;
        await Monitor(host).SetAlertHoursAsync(admin.Id, 2);
        host.Quotes.Failure = new HttpRequestException("Forbidden", null, HttpStatusCode.Forbidden);
        await Market(host).RefreshQuotesAsync();
        host.Time.Advance(TimeSpan.FromHours(2));
        await Market(host).RefreshQuotesAsync();
        Assert.Equal(1, await host.Notifications.SendDataSourceNoticesAsync());

        // W nocy źródło wraca, ale zanim wyjdzie powiadomienie o powrocie - znowu awaria: rano powiadomienie o niej, po progu.
        host.Quotes.Failure = null;
        host.Time.SetUtcNow(new DateTimeOffset(2025, 10, 15, 21, 0, 0, TimeSpan.Zero));
        await Market(host).RefreshQuotesAsync();
        host.Quotes.Failure = new HttpRequestException("Forbidden", null, HttpStatusCode.Forbidden);
        host.Time.SetUtcNow(new DateTimeOffset(2025, 10, 15, 22, 0, 0, TimeSpan.Zero));
        await Market(host).RefreshQuotesAsync();
        host.Time.SetUtcNow(new DateTimeOffset(2025, 10, 16, 6, 30, 0, TimeSpan.Zero));
        await Market(host).RefreshQuotesAsync();
        Assert.Equal(1, await host.Notifications.SendDataSourceNoticesAsync());
        Assert.Equal("FinTeczka - nie działa źródło danych: Fake", host.Pushover.Sent[^1].Title);
    }

    [Fact]
    public async Task A_short_failure_before_the_recovery_notice_keeps_the_recovery_notice()
    {
        var (host, admin) = await SetUpAsync();
        using var dispose = host;
        await Monitor(host).SetAlertHoursAsync(admin.Id, 2);
        host.Quotes.Failure = new HttpRequestException("Forbidden", null, HttpStatusCode.Forbidden);
        await Market(host).RefreshQuotesAsync();
        host.Time.Advance(TimeSpan.FromHours(2));
        await Market(host).RefreshQuotesAsync();
        Assert.Equal(1, await host.Notifications.SendDataSourceNoticesAsync());

        // Powrót w nocy (powiadomienie czeka do rana), potem krótka awaria krótsza niż próg i znowu powrót: rano wychodzi zaległe powiadomienie o powrocie.
        host.Quotes.Failure = null;
        host.Time.SetUtcNow(new DateTimeOffset(2025, 10, 15, 21, 0, 0, TimeSpan.Zero));
        await Market(host).RefreshQuotesAsync();
        host.Quotes.Failure = new HttpRequestException("Forbidden", null, HttpStatusCode.Forbidden);
        host.Time.SetUtcNow(new DateTimeOffset(2025, 10, 16, 0, 0, 0, TimeSpan.Zero));
        await Market(host).RefreshQuotesAsync();
        host.Quotes.Failure = null;
        host.Time.SetUtcNow(new DateTimeOffset(2025, 10, 16, 0, 15, 0, TimeSpan.Zero));
        await Market(host).RefreshQuotesAsync();
        host.Time.SetUtcNow(new DateTimeOffset(2025, 10, 16, 6, 30, 0, TimeSpan.Zero));
        Assert.Equal(1, await host.Notifications.SendDataSourceNoticesAsync());
        Assert.Equal("FinTeczka - źródło danych działa ponownie: Fake", host.Pushover.Sent[^1].Title);
    }

    [Fact]
    public async Task Admin_without_a_channel_or_with_source_alerts_off_gets_nothing_and_the_notice_waits()
    {
        var (host, admin) = await SetUpAsync();
        using var dispose = host;
        await host.Notifications.SaveSettingsAsync(admin.Id, new NotificationSettings { Pushover = true, PushoverToken = Token, PushoverUser = UserKey, SourceAlerts = false });
        await Monitor(host).SetAlertHoursAsync(admin.Id, 1);
        host.Quotes.Failure = new TaskCanceledException();
        await Market(host).RefreshQuotesAsync();
        host.Time.Advance(TimeSpan.FromHours(2));
        await Market(host).RefreshQuotesAsync();

        Assert.Equal(0, await host.Notifications.SendDataSourceNoticesAsync());
        Assert.Empty(host.Pushover.Sent);
        Assert.Contains("nie odpowiedziało na czas", (await Monitor(host).GetAsync()).Sources.Single().State.LastError, StringComparison.Ordinal);

        // Administrator włącza rodzaj powiadomień - zaległe powiadomienie wychodzi.
        await host.Notifications.SaveSettingsAsync(admin.Id, new NotificationSettings { Pushover = true, PushoverToken = Token, PushoverUser = UserKey });
        Assert.Equal(1, await host.Notifications.SendDataSourceNoticesAsync());
    }

    [Fact]
    public async Task History_fails_only_on_errors_not_on_empty_answers()
    {
        var (host, _) = await SetUpAsync();
        using var dispose = host;

        // Pusta historia bez błędu (np. indeks GPW) niczego nie mówi o źródle.
        await Market(host).EnsureHistoryAsync(onlyMissing: true);
        Assert.DoesNotContain((await Monitor(host).GetAsync()).Sources, s => s.Source == DataSource.History);

        host.Time.Advance(TimeSpan.FromDays(1)); // po przerwie od pustej odpowiedzi walor jest pytany znowu
        host.Quotes.Failure = new JsonException("Unexpected token");
        await Market(host).EnsureHistoryAsync(onlyMissing: true);
        var history = (await Monitor(host).GetAsync()).Sources.Single(s => s.Source == DataSource.History).State;
        Assert.True(history.IsFailing);
        Assert.Contains("nieznanym formacie - możliwa zmiana interfejsu", history.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public void Errors_are_described_so_an_interface_change_is_told_apart_from_a_short_outage()
    {
        Assert.Contains("429", DataSourceMonitor.Describe(new HttpRequestException("x", null, HttpStatusCode.TooManyRequests)), StringComparison.Ordinal);
        Assert.Contains("możliwa zmiana interfejsu", DataSourceMonitor.Describe(new HttpRequestException("x", null, HttpStatusCode.NotFound)), StringComparison.Ordinal);
        Assert.Contains("brak połączenia", DataSourceMonitor.Describe(new HttpRequestException("Name or service not known")), StringComparison.Ordinal);
        Assert.Contains("błąd serwera", DataSourceMonitor.Describe(new HttpRequestException("x", null, HttpStatusCode.BadGateway)), StringComparison.Ordinal);
        Assert.Equal("coś innego", DataSourceMonitor.Describe(new ArgumentException("coś innego")));
    }
}
