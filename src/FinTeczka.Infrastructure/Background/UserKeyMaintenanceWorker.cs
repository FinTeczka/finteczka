using FinTeczka.Application.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Infrastructure.Background;

/// <summary>
/// Co 5 minut: PDF teczek aktywnych właścicieli przygotowane zawczasu, zamknięcie kluczy danych nieużywanych od pół godziny (bez otwartego okna
/// aplikacji) i usunięcie wygasłych sesji kluczy.
/// </summary>
public sealed class UserKeyMaintenanceWorker(IServiceScopeFactory scopes, ILogger<UserKeyMaintenanceWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    // Najpierw PDF teczek aktywnych właścicieli (dopóki ich klucze są otwarte), potem zamknięcie nieużywanych kluczy.
                    await scope.ServiceProvider.GetRequiredService<Application.Services.RedFolderAlertService>().PrepareActiveOwnersAsync(stoppingToken);
                    await scope.ServiceProvider.GetRequiredService<UserKeyMaintenance>().CleanupAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "Błąd sprzątania kluczy danych użytkowników");
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
