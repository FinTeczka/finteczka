using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Domain.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Infrastructure.Background;

/// <summary>
/// Zadania codzienne: tabela NBP, wskaźniki CPI z GUS (obligacje indeksowane inflacją), oferta obligacji,
/// uzupełnienie historii notowań i kursów, brakujące logotypy. Uruchamiane po starcie, gdy minęło ponad
/// 12 godzin od ostatniego przebiegu, a następnie raz dziennie po publikacji tabeli NBP (ok. 12:15).
/// </summary>
public sealed class DailyMaintenanceWorker(
    IServiceScopeFactory scopes,
    BackgroundSignals signals,
    IAppClock clock,
    ILogger<DailyMaintenanceWorker> logger) : BackgroundService
{
    private static readonly TimeOnly DailyRunAfter = new(12, 30);

    /// <summary>Godziny, w których dane konta demonstracyjnego są zakładane od nowa - podmiana konta kończy otwarte sesje demo.</summary>
    private static readonly (TimeOnly From, TimeOnly To) DemoRefreshHours = (new(2, 0), new(5, 0));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (signals.ConsumeForcedDailyRefresh() || await IsDueAsync(stoppingToken))
                    {
                        await RunAsync(stoppingToken);
                    }
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    // Np. zablokowana baza przy odczycie lub zapisie znacznika - kolejna próba w następnym cyklu.
                    // Wyjście z ExecuteAsync zatrzymałoby host (BackgroundServiceExceptionBehavior.StopHost).
                    logger.LogError(ex, "Błąd zadań dziennych");
                }

                try
                {
                    await RefreshDemoDataAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "Nie udało się odświeżyć danych konta demonstracyjnego - dotychczasowe zostają, kolejna próba w następnym cyklu");
                }

                await signals.WaitForDailyRefreshAsync(TimeSpan.FromMinutes(30), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// Dane konta demonstracyjnego liczą się od dnia założenia, więc nieaktualne są zakładane od nowa (<see cref="DemoAccountService.RefreshStaleDataAsync"/>):
    /// w nocy, a gdy serwer nocą nie pracuje - przy pierwszej okazji po dwóch okresach.
    /// </summary>
    private async Task RefreshDemoDataAsync(CancellationToken ct)
    {
        var now = TimeOnly.FromDateTime(clock.LocalNow);
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<DemoAccountService>()
            .RefreshStaleDataAsync(quietHours: now >= DemoRefreshHours.From && now < DemoRefreshHours.To, ct);
    }

    private async Task<bool> IsDueAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var last = await scope.ServiceProvider.GetRequiredService<SettingsService>().GetTimestampAsync(SettingKeys.LastDailyRefreshUtc, ct);
        if (last is null || clock.UtcNow - last.Value > TimeSpan.FromHours(24))
        {
            return true;
        }

        var lastLocal = TimeZoneInfo.ConvertTimeFromUtc(last.Value, AppClock.ResolveZone());
        var now = clock.LocalNow;
        var todayRun = now.Date + DailyRunAfter.ToTimeSpan();
        return now >= todayRun && lastLocal < todayRun;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        signals.IsDailyRefreshRunning = true;
        var status = new List<string>();
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var sp = scope.ServiceProvider;
            await Step("Kursy NBP", () => sp.GetRequiredService<FxService>().RefreshCurrentTableAsync(ct));
            await Step("Historia kursów", async () =>
            {
                var accounts = await sp.GetRequiredService<IBrokerAccountRepository>().GetAllAsync(ct);
                var instruments = await sp.GetRequiredService<IInstrumentRepository>().GetAllAsync(ct);
                var currencies = accounts.SelectMany(a => a.CashAccounts).Select(c => c.Currency)
                    .Concat(instruments.Select(i => i.Currency)).Distinct().ToList();
                await sp.GetRequiredService<FxService>().EnsureRatesAsync(currencies, clock.Today.AddYears(-1), clock.Today, ct);
            });
            await Step("CPI (GUS)", async () => status.Add("CPI: " + await sp.GetRequiredService<BondService>().RefreshCpiAsync(ct)));
            await Step("Oferta obligacji", async () => status.Add($"Nowe lub uzupełnione serie obligacji: {await sp.GetRequiredService<BondService>().RefreshOfferAsync(ct)}"));
            await Step("Klucze FinTeczka Plus", async () =>
            {
                if (await sp.GetRequiredService<IFeatureGate>().ValidateDueAsync(ct) is { } msg)
                {
                    status.Add(msg);
                }
            });
            await Step("Historia notowań", async () => status.Add($"Notowania historyczne: {await sp.GetRequiredService<MarketDataService>().EnsureHistoryAsync(false, ct)}"));
            await Step("Dni bez notowań", async () => status.Add($"Uzupełnione dni bez notowań (zapychacze Yahoo): {await sp.GetRequiredService<MarketDataService>().RepairFillersAsync(ct)}"));
            await Step("Sektory", async () => status.Add($"Nowe sektory: {await sp.GetRequiredService<MarketDataService>().FillMissingSectorsAsync(ct)}"));
            await Step("ISIN", async () =>
            {
                var filled = await sp.GetRequiredService<IsinService>().FillMissingAsync(ct);
                status.Add($"Nowe ISIN: {filled.Isins}, poprawione kraje emitentów: {filled.Countries}");
            });
            await Step("Kalendarz spółek", async () =>
                status.Add($"Wyniki i dywidendy spółek: {await sp.GetRequiredService<CorporateCalendarService>().RefreshAsync(ct)}"));
            await Step("Składy funduszy", async () =>
                status.Add($"Składy funduszy i ETF-ów: {await sp.GetRequiredService<FundProfileService>().RefreshAsync(ct)}"));
            await Step("Dane spółek i sentyment (Eulerpool)", async () =>
            {
                var (companies, pulse) = await sp.GetRequiredService<EulerpoolInsightsService>().RefreshDueAsync(ct);
                if (companies > 0 || pulse)
                {
                    status.Add($"Eulerpool: {companies} spółek{(pulse ? ", puls rynku" : "")}");
                }
            });
            await Step("Logotypy", async () => status.Add($"Nowe logotypy: {await sp.GetRequiredService<LogoService>().EnsureMissingLogosAsync(100, false, ct)}"));
            await sp.GetRequiredService<SettingsService>().SetTimestampAsync(SettingKeys.LastDailyRefreshUtc, clock.UtcNow, ct);
            sp.GetRequiredService<AppEvents>().RaiseMarketDataUpdated();
        }
        finally
        {
            signals.IsDailyRefreshRunning = false;
            signals.LastDailyStatus = string.Join(" · ", status);
            logger.LogInformation("Zadania dzienne zakończone: {Status}", signals.LastDailyStatus);
        }

        async Task Step(string name, Func<Task> action)
        {
            try
            {
                await action();
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Także przekroczony czas HttpClienta (TaskCanceledException) - kolejne kroki wykonują się dalej.
                logger.LogWarning(ex, "Zadanie dzienne {Name} nie powiodło się", name);
                status.Add($"{name}: błąd");
            }
        }
    }
}
