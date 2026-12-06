using FinTeczka.Application.Abstractions;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Application.Security;

/// <summary>Klucze danych przy starcie aplikacji, po otwarciu sejfu kluczy i okresowe sprzątanie (klucze w pamięci, wygasłe sesje kluczy).</summary>
public sealed class UserKeyMaintenance(
    IUserKeyRepository repository,
    UserKeyStore store,
    ServerDataKey serverKey,
    ISealedDataMigrator migrator,
    TimeProvider time,
    ILogger<UserKeyMaintenance> logger)
{
    /// <summary>
    /// Wczytuje listę użytkowników z szyfrowaniem i klucz serwera, a jawne jeszcze adresy e-mail i nazwy szyfruje kluczem serwera.
    /// Przy zamkniętym sejfie kluczy (nieczytelny klucz serwera) tylko ostrzega - wywołanie po otwarciu sejfu dokończy szyfrowanie.
    /// </summary>
    public async Task LoadAsync(CancellationToken ct = default)
    {
        store.SetEnabledUsers(await repository.GetEnabledUserIdsAsync(ct));
        if (!await serverKey.LoadAsync(ct))
        {
            logger.LogWarning("Klucz serwera do adresów e-mail i nazw jest nieczytelny (zamknięty sejf kluczy) - te pola są puste do czasu otwarcia sejfu");
            return;
        }

        try
        {
            if (await migrator.SealServerAreaAsync(ct) is > 0 and var count)
            {
                logger.LogInformation("Zaszyfrowano kluczem serwera adresy e-mail i nazwy w {Count} wierszach", count);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Start aplikacji nie może się zatrzymać z tego powodu - wiersze zostają jawne do następnego uruchomienia.
            logger.LogError(ex, "Nie udało się zaszyfrować kluczem serwera adresów e-mail i nazw - zostają jawne do następnego uruchomienia");
        }
    }

    /// <summary>Po przywróceniu kopii: klucze w pamięci należały do zastąpionych danych - zamyka wszystkie i wczytuje stan z kopii.</summary>
    public async Task ReloadAfterRestoreAsync(CancellationToken ct = default)
    {
        store.LockAll();
        await LoadAsync(ct);
    }

    /// <summary>Zamyka klucze nieużywane od <see cref="UserKeyStore.IdleTimeout"/> i usuwa wygasłe sesje kluczy z bazy.</summary>
    public async Task CleanupAsync(CancellationToken ct = default)
    {
        store.Sweep();
        await repository.DeleteExpiredSessionsAsync(time.GetUtcNow().UtcDateTime, ct);
    }
}
