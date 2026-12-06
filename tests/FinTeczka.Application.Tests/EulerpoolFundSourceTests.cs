using System.Net;
using System.Text;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Settings;
using FinTeczka.Infrastructure.MarketData.Eulerpool;
using FinTeczka.Infrastructure.MarketData.Funds;

namespace FinTeczka.Application.Tests;

/// <summary>Eulerpool jako źródło składów funduszy (Opis.txt pkt 72): klucz administratora, zapytania z kluczem w nagłówku, wynik w dzienniku źródeł.</summary>
public class EulerpoolFundSourceTests
{
    private const string Key = "eulerpool-test-key-1234";
    private const string Isin = "IE00BBBBBBB2";

    /// <summary>Zmyślony serwer Eulerpool: zapamiętuje ścieżkę, zapytanie i nagłówek każdego żądania.</summary>
    private sealed class Site(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(string Path, string Query, string? Authorization)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!.AbsolutePath, request.RequestUri.Query, request.Headers.Authorization?.ToString()));
            return Task.FromResult(respond(request.RequestUri.AbsolutePath));
        }
    }

    /// <summary>Klient Eulerpool na zmyślonym serwerze, bez odstępów między zapytaniami.</summary>
    internal static EulerpoolClient Client(TestHost host, HttpMessageHandler site) =>
        new(new HttpClient(site), host.Settings, host.Get<IAppClock>()) { Pause = TimeSpan.Zero };

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Fund(string path) => path switch
    {
        _ when path.Contains("/countries/", StringComparison.Ordinal) => Json("""[{"symbol":"BBB.DE","country":"United States","exposure":70},{"symbol":"BBB.DE","country":"France","exposure":30}]"""),
        _ when path.Contains("/sectors/", StringComparison.Ordinal) => Json("""[{"symbol":"BBB.DE","industry":"Industrials","exposure":100}]"""),
        _ when path.Contains("/profile/", StringComparison.Ordinal) => Json("""{"isin":"IE00BBBBBBB2","expenseRatio":0.22,"aum":1500000000,"currency":"USD","etfCompany":"Alfa"}"""),
        _ => Json("""[{"etf_symbol":"BBB.DE","symbol":"ALF","name":"Alfa Defence","isin":"US0000000001","percent":100,"assetType":null}]"""),
    };

    [Fact]
    public async Task Only_an_admin_sets_the_key_which_is_kept_encrypted_and_a_malformed_one_is_refused()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("jan");
        var ewa = await host.RegisterAsync("ewa");

        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Settings.SetEulerpoolKeyAsync(ewa.Id, Key));
        await Assert.ThrowsAsync<DomainException>(() => host.Settings.SetEulerpoolKeyAsync(admin.Id, "krótki"));
        await Assert.ThrowsAsync<DomainException>(() => host.Settings.SetEulerpoolKeyAsync(admin.Id, "klucz ze spacją 1234567890"));
        await host.Settings.SetEulerpoolKeyAsync(admin.Id, $"  {Key} ");

        Assert.DoesNotContain(Key, await host.Get<ISettingsRepository>().GetAsync(SettingKeys.EulerpoolApiKey), StringComparison.Ordinal);
        Assert.Equal(Key, await host.Settings.GetEulerpoolKeyAsync());
        Assert.Contains(("Klucz Eulerpool", SecretState.Readable), (await host.Get<ServerSecretsService>().CheckAsync()).Settings);

        await host.Settings.SetEulerpoolKeyAsync(admin.Id, " ");
        Assert.Null(await host.Settings.GetEulerpoolKeyAsync());
    }

    [Fact]
    public async Task Without_a_key_nothing_is_asked_and_with_one_it_goes_in_the_header_and_each_fetch_is_recorded_for_the_admins()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("jan");
        var status = HttpStatusCode.OK;
        var site = new Site(path => status != HttpStatusCode.OK ? Json("""{"error":"x"}""", status) : Fund(path));
        var source = new EulerpoolFundSource(Client(host, site), host.Get<DataSourceMonitor>());
        var monitor = host.Get<DataSourceMonitor>();

        Assert.Null(await source.GetAsync(Isin));
        Assert.Empty(site.Requests);
        Assert.Empty((await monitor.GetAsync()).Sources); // źródło wyłączone - nie ma czego śledzić

        // Klucz wpisany w Ustawieniach działa od razu - brak klucza nie jest zapamiętywany.
        await host.Settings.SetEulerpoolKeyAsync(admin.Id, Key);
        var profile = await source.GetAsync(Isin);

        Assert.Equal(("Eulerpool", 0.7m, 1m, 1, 0.22m), (profile!.Source, profile.Countries["US"], profile.Sectors["Przemysł"], profile.Holdings, profile.ExpenseRatioPercent));
        Assert.Equal(["/api/1/etf/countries/" + Isin, "/api/1/etf/sectors/" + Isin, "/api/1/etf/holdings/" + Isin, "/api/1/etf/profile/" + Isin], site.Requests.Select(r => r.Path));
        // Klucz w nagłówku, nigdy w adresie (adresy zapytań trafiają do logów).
        Assert.All(site.Requests, r => Assert.Equal(("", "Bearer " + Key), (r.Query, r.Authorization)));
        var (source1, state) = Assert.Single((await monitor.GetAsync()).Sources);
        Assert.Equal((DataSource.FundProfiles, "Eulerpool", false), (source1, state.Provider, state.IsFailing));

        // Fundusz nieznany (404 na kraje) - bez pytania o resztę; źródło działa.
        status = HttpStatusCode.NotFound;
        Assert.Null(await source.GetAsync("IE00ZZZZZZZ9"));
        Assert.Equal(5, site.Requests.Count);
        Assert.False((await monitor.GetAsync()).Sources.Single().State.IsFailing);

        // Odrzucony klucz - wyjątek (zostaje ostatni skład) i awaria z podpowiedzią dla administratora.
        status = HttpStatusCode.Unauthorized;
        await Assert.ThrowsAsync<ApiKeyRejectedException>(() => source.GetAsync(Isin));
        state = (await monitor.GetAsync()).Sources.Single().State;
        Assert.True(state.IsFailing);
        Assert.Equal("Eulerpool: klucz odrzucony (odpowiedź 401) - sprawdź klucz Eulerpool w Ustawieniach", state.LastError);
        Assert.Equal("składy funduszy (kraje, sektory)", DataSourceMonitor.Name(DataSource.FundProfiles));

        status = HttpStatusCode.OK;
        Assert.NotNull(await source.GetAsync(Isin));
        Assert.Equal(DataSourceEventKind.Recovered, (await monitor.GetAsync()).Log[0].Kind);
    }
}
