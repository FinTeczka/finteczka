using FinTeczka.Application.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Infrastructure.Background;

/// <summary>
/// Powiadomienia (Opis.txt pkt 55) co 5 minut: plany terminów użytkowników z otwartymi kluczami przygotowane na później, potem wysyłka alertów
/// cenowych i zaplanowanych powiadomień, których dzień nadszedł, i powiadomień administratorów o awariach źródeł danych (pkt 71).
/// </summary>
public sealed class NotificationWorker(IServiceScopeFactory scopes, ILogger<NotificationWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    var notifications = scope.ServiceProvider.GetRequiredService<NotificationService>();
                    await notifications.RefreshActivePlansAsync(stoppingToken);
                    await notifications.DispatchAsync(stoppingToken);
                    await notifications.SendDataSourceNoticesAsync(stoppingToken); // awarie źródeł danych - do administratorów
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    // Wyjście z ExecuteAsync zatrzymałoby zadanie na dobre - kolejna próba przy następnym przebiegu.
                    logger.LogError(ex, "Błąd wysyłki powiadomień");
                }

                await Task.Delay(Interval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
