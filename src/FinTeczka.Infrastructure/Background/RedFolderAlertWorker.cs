using FinTeczka.Application.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Infrastructure.Background;

/// <summary>
/// Powiadomienia czerwonej teczki: co godzinę ostrzeżenia dla właścicieli, wysyłka do bliskich i koniec karencji, a co 5 minut teczki próbne
/// zaplanowane na konkretną godzinę.
/// </summary>
public sealed class RedFolderAlertWorker(IServiceScopeFactory scopes, ILogger<RedFolderAlertWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ChecksInterval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            var lastChecks = DateTimeOffset.MinValue;
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var alerts = scope.ServiceProvider.GetRequiredService<RedFolderAlertService>();
                    if (DateTimeOffset.UtcNow - lastChecks >= ChecksInterval)
                    {
                        lastChecks = DateTimeOffset.UtcNow; // błąd sprawdzania - kolejna próba za godzinę, nie co 5 minut
                        await alerts.RunChecksAsync(stoppingToken);
                    }

                    await alerts.SendScheduledTestsAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    // Wyjście z ExecuteAsync zatrzymałoby zadanie na dobre - kolejna próba przy następnym przebiegu.
                    logger.LogError(ex, "Błąd sprawdzania powiadomień czerwonej teczki");
                }

                await Task.Delay(Interval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
