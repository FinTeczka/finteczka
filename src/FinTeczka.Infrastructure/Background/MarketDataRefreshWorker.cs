using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Infrastructure.Background;

/// <summary>
/// Odświeżanie notowań: natychmiast po uruchomieniu (aktualna wartość papierów po przerwie), potem co
/// N minut (ustawienie "MarketData.RefreshMinutes", domyślnie 15) lub na żądanie z interfejsu.
/// </summary>
public sealed class MarketDataRefreshWorker(
    IServiceScopeFactory scopes,
    BackgroundSignals signals,
    AppEvents events,
    ILogger<MarketDataRefreshWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        events.SettingsChanged += signals.RequestQuoteRefresh;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                var minutes = SettingsService.DefaultQuoteRefreshMinutes;
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var settings = scope.ServiceProvider.GetRequiredService<SettingsService>();
                    minutes = await settings.GetQuoteRefreshMinutesAsync(stoppingToken);
                    // Ręczne żądanie z interfejsu działa także przy wyłączonym odświeżaniu automatycznym.
                    if (signals.ConsumeManualQuoteRefresh() | await settings.IsQuoteRefreshEnabledAsync(stoppingToken))
                    {
                        signals.IsQuoteRefreshRunning = true;
                        var market = scope.ServiceProvider.GetRequiredService<MarketDataService>();
                        await market.RefreshQuotesAsync(stoppingToken);
                        await market.RefreshExtendedHoursAsync(stoppingToken); // przed sesją i po sesji w USA - informacyjnie
                        // Nowe instrumenty (import, pierwsza transakcja) - historia i ikona od razu, bez czekania na zadania dzienne.
                        await market.EnsureHistoryAsync(onlyMissing: true, stoppingToken);
                        await market.FillMissingSectorsAsync(stoppingToken); // sektory nowych spółek (Struktura) - raz na walor
                        await scope.ServiceProvider.GetRequiredService<LogoService>().EnsureMissingLogosAsync(25, onlyUnchecked: true, stoppingToken);
                    }
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    // Anulowanie kończy pętlę tylko przy zatrzymaniu aplikacji. TaskCanceledException z przekroczenia czasu
                    // HttpClienta to zwykły błąd - wyjście z ExecuteAsync zatrzymałoby host (BackgroundServiceExceptionBehavior.StopHost).
                    logger.LogError(ex, "Błąd odświeżania notowań");
                }
                finally
                {
                    signals.IsQuoteRefreshRunning = false;
                }

                await signals.WaitForQuoteRefreshAsync(TimeSpan.FromMinutes(minutes), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            events.SettingsChanged -= signals.RequestQuoteRefresh;
        }
    }
}
