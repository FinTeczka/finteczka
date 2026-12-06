using FinTeczka.Application.Common;
using FinTeczka.Application.DataService;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Infrastructure.Background;

/// <summary>
/// Pobieranie własnych źródeł notowań (Opis.txt pkt 86) według ich harmonogramu (<see cref="Domain.Market.CustomQuoteSchedule"/>): każde źródło
/// najwyżej co swój odstęp z losowym opóźnieniem, domyślnie tylko w godzinach sesji. Po nowych kursach odświeża notowania - walory dostają je
/// od razu, a nie przy następnym cyklu odświeżania. Zadanie śpi do najbliższego terminu; zmiana źródła w Ustawieniach je budzi.
/// </summary>
public sealed class CustomQuoteSourcesWorker(
    IServiceScopeFactory scopes,
    CustomQuoteCache cache,
    BackgroundSignals signals,
    ILogger<CustomQuoteSourcesWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                var sleep = CustomQuoteSourceService.MaxSleep;
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    (var updated, sleep) = await scope.ServiceProvider.GetRequiredService<CustomQuoteSourceService>().RunDueAsync(stoppingToken);
                    if (updated)
                    {
                        signals.RequestQuoteRefresh();
                    }
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "Błąd pobierania własnych źródeł notowań");
                    sleep = TimeSpan.FromMinutes(5);
                }

                await cache.WaitAsync(sleep, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
