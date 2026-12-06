using FinTeczka.Application.Import;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Infrastructure.Background;

/// <summary>
/// Samoczynne pobieranie raportów Interactive Brokers (Opis.txt pkt 63): co kilka minut sprawdza, komu przypada pobranie (raz dziennie),
/// u użytkowników, których dane da się teraz odczytać - przy szyfrowaniu to czas ich sesji, stąd krótki odstęp.
/// </summary>
public sealed class IbkrFlexWorker(IServiceScopeFactory scopes, ILogger<IbkrFlexWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(3), stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<IbkrFlexService>().RunDueAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    // Wyjście z ExecuteAsync zatrzymałoby zadanie na dobre - kolejna próba przy następnym przebiegu.
                    logger.LogError(ex, "Błąd samoczynnego pobierania raportów IBKR");
                }

                await Task.Delay(Interval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
