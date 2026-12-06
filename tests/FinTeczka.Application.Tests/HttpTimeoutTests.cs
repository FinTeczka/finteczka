using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Settings;
using FinTeczka.Infrastructure.Background;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace FinTeczka.Application.Tests;

/// <summary>
/// Przekroczony czas HttpClienta (TaskCanceledException przy nieanulowanym tokenie) to błąd sieci, a nie zatrzymanie
/// aplikacji: usługi i zadania w tle logują go i działają dalej. Anulowanie przerywa pracę tylko przy anulowanym tokenie.
/// </summary>
public class HttpTimeoutTests
{
    private static readonly DateOnly Today = TestHost.Today;

    [Fact]
    public async Task Quote_refresh_worker_logs_failure_and_keeps_running_until_stopped()
    {
        var settings = new FailingSettingsRepository(NetworkFailures.HttpTimeout());
        var services = new ServiceCollection();
        services.AddSingleton<AppEvents>();
        services.AddSingleton<BackgroundSignals>();
        services.AddSingleton<ISettingsRepository>(settings);
        services.AddSingleton(NSubstitute.Substitute.For<IUserRepository>());
        services.AddSingleton(NSubstitute.Substitute.For<ITransactionRepository>()); // aliasy scalonych walorów w ustawieniach
        services.AddSingleton<ISecretProtector, FakeSecretProtector>();
        services.AddScoped<SettingsService>();
        await using var provider = services.BuildServiceProvider();
        var signals = provider.GetRequiredService<BackgroundSignals>();
        using var worker = new MarketDataRefreshWorker(provider.GetRequiredService<IServiceScopeFactory>(), signals,
            provider.GetRequiredService<AppEvents>(), NullLogger<MarketDataRefreshWorker>.Instance);

        await worker.StartAsync(CancellationToken.None);
        // Pierwszy przebieg (po 2 s) kończy się wyjątkiem; kolejny - na żądanie z interfejsu, bez czekania 15 minut.
        var secondRun = await WaitUntilAsync(() => settings.Reads >= 2, signals.RequestQuoteRefresh);

        Assert.True(secondRun, "Worker nie wykonał kolejnego przebiegu po błędzie.");
        Assert.False(worker.ExecuteTask!.IsCompleted); // wyjątek nie zakończył ExecuteAsync (domyślnie host by się wtedy zatrzymał)
        await worker.StopAsync(CancellationToken.None);
        Assert.True(worker.ExecuteTask.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Manual_refresh_runs_even_when_automatic_quote_refresh_is_disabled()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var pkn = await host.AddInstrumentAsync("PKN.WA", 60m, "PLN", exchange: "WSE");
        await host.Get<WatchlistService>().SetAsync(admin.Id, pkn.Id, true);
        await host.Settings.SetQuoteRefreshEnabledAsync(admin.Id, false);
        host.Quotes.Set("PKN.WA", 65m, "PLN", exchange: "WSE");
        var signals = host.Get<BackgroundSignals>();
        var repo = host.Get<IInstrumentRepository>();
        decimal? Price() => repo.GetByIdAsync(pkn.Id).GetAwaiter().GetResult()!.LastPrice;
        using var worker = new MarketDataRefreshWorker(host.Provider.GetRequiredService<IServiceScopeFactory>(), signals,
            host.Get<AppEvents>(), NullLogger<MarketDataRefreshWorker>.Instance);

        await worker.StartAsync(CancellationToken.None);
        // Pierwszy przebieg po 2 s i żądanie automatyczne (np. po imporcie) - przy wyłączonym odświeżaniu bez pobierania.
        signals.RequestQuoteRefresh();
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        Assert.Equal(60m, Price());

        var refreshed = await WaitUntilAsync(() => Price() == 65m, signals.RequestManualQuoteRefresh); // „Notowania teraz”

        await worker.StopAsync(CancellationToken.None);
        Assert.True(refreshed, "Ręczne odświeżenie nie pobrało notowań przy wyłączonym odświeżaniu automatycznym.");
    }

    [Fact]
    public async Task Daily_jobs_log_timeout_of_one_step_and_finish_the_others()
    {
        using var host = new TestHost();
        host.Inflation.Failure = NetworkFailures.HttpTimeout(); // GUS nie odpowiada
        var signals = host.Get<BackgroundSignals>();
        var worker = new DailyMaintenanceWorker(host.Provider.GetRequiredService<IServiceScopeFactory>(), signals, host.Get<IAppClock>(),
            NullLogger<DailyMaintenanceWorker>.Instance);

        await worker.RunAsync(CancellationToken.None);

        Assert.Contains("CPI (GUS): błąd", signals.LastDailyStatus, StringComparison.Ordinal);
        Assert.Contains("Nowe logotypy", signals.LastDailyStatus, StringComparison.Ordinal); // kolejne kroki wykonane
        Assert.NotNull(await host.Settings.GetTimestampAsync(SettingKeys.LastDailyRefreshUtc));
    }

    [Fact]
    public async Task Nbp_timeout_leaves_rates_missing_but_real_cancellation_still_stops_download()
    {
        using var host = new TestHost();
        var fx = host.Get<FxService>();
        host.Nbp.Failure = NetworkFailures.HttpTimeout();

        await fx.RefreshCurrentTableAsync(); // zadania dzienne
        var table = await fx.GetTableAsync(["USD"], Today.AddDays(-30), Today); // wczytanie portfela i podatków

        Assert.Null(table.GetRateOnOrBefore("USD", Today));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        host.Nbp.Failure = new OperationCanceledException(cts.Token); // zatrzymanie aplikacji w trakcie pobierania
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fx.RefreshCurrentTableAsync(cts.Token));
    }

    [Fact]
    public async Task Logo_source_timeout_falls_through_to_next_source()
    {
        using var host = new TestHost();
        var pkn = await host.AddInstrumentAsync("PKN.WA", 60m, "PLN", exchange: "WSE");
        var repository = host.Get<IInstrumentRepository>();
        // Źródło danych z własną listą źródeł logo (pierwsze nie odpowiada w czasie); pozostałe zależności z kontenera.
        var source = ActivatorUtilities.CreateInstance<Application.DataService.LocalMarketDataSource>(host.Get<IServiceProvider>(),
            (IEnumerable<ILogoSource>)[new TimingOutLogoSource(), new GeneratedLogoSource()]);
        var logos = new LogoService(source, host.Get<ILogoRepository>(), repository, host.Get<IAppClock>());

        Assert.True(await logos.EnsureLogoAsync(pkn, force: true));
        Assert.Equal(GeneratedLogoSource.SourceName, await host.Get<ILogoRepository>().GetSourceAsync(pkn.Id));
    }

    /// <summary>Czeka (maks. 10 s) na spełnienie warunku, powtarzając co chwilę <paramref name="poke"/>.</summary>
    private static async Task<bool> WaitUntilAsync(Func<bool> condition, Action poke)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                return false;
            }

            poke();
            await Task.Delay(50);
        }

        return true;
    }

    /// <summary>Ustawienia niedostępne - każdy odczyt kończy się wyjątkiem.</summary>
    private sealed class FailingSettingsRepository(Exception failure) : ISettingsRepository
    {
        private int _reads;

        public int Reads => Volatile.Read(ref _reads);

        public Task<string?> GetAsync(string key, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _reads);
            return Task.FromException<string?>(failure);
        }

        public Task<IReadOnlyDictionary<string, string>> GetAllAsync(CancellationToken ct = default) =>
            Task.FromException<IReadOnlyDictionary<string, string>>(failure);

        public Task SetAsync(string key, string value, CancellationToken ct = default) => Task.FromException(failure);

        public Task<string?> GetForUserAsync(Guid userId, string key, CancellationToken ct = default) => Task.FromException<string?>(failure);

        public Task SetForUserAsync(Guid userId, string key, string value, CancellationToken ct = default) => Task.FromException(failure);
    }

    /// <summary>CDN logotypów nie odpowiada w czasie HttpClienta.</summary>
    private sealed class TimingOutLogoSource : ILogoSource
    {
        public int Order => 10;
        public string Name => "cdn";

        public Task<LogoResult?> TryFetchAsync(Instrument instrument, CancellationToken ct = default) =>
            Task.FromException<LogoResult?>(NetworkFailures.HttpTimeout());
    }
}
