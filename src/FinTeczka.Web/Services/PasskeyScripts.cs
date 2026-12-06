using FinTeczka.Application.Security;
using Microsoft.JSInterop;

namespace FinTeczka.Web.Services;

/// <summary>Wynik z passkeys.js (dodanie passkeya, włączenie otwierania danych); <see cref="TimedOut"/> - przeglądarka nie oddała wyniku na czas.</summary>
public sealed record PasskeyJsResult(Guid? Id, bool PrfCapable, bool OpensData, string? PrfError, IReadOnlyList<string>? BackupCodes, string? Error,
    bool TimedOut = false);

/// <summary>
/// Wywołania passkeys.js z Ustawień z długim limitem czasu: dodanie telefonu kodem QR to dwie ceremonie WebAuthn (dodanie i od razu włączenie
/// otwierania danych), często dłuższe niż domyślna minuta wywołań JS z Blazora - wtedy wyjątek kończył się ekranem błędu, a kody zapasowe
/// zwrócone przez serwer przy pierwszym passkeyu przepadały. Przekroczenie czasu albo błąd skryptu dają wynik z opisem zamiast wyjątku.
/// </summary>
public static class PasskeyScripts
{
    /// <summary>Dwie ceremonie po najwyżej 5 minut (domyślny czas na urządzenie w WebAuthn, tyle samo ważny jest stan wymiany) z zapasem.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(15);

    public static Task<PasskeyJsResult> RegisterAsync(IJSRuntime js, TimeProvider time, string name, string password) =>
        InvokeAsync(js, time, "finteczkaPasskeys.register", name, password);

    public static Task<PasskeyJsResult> EnablePrfAsync(IJSRuntime js, TimeProvider time, Guid passkeyId, string password) =>
        InvokeAsync(js, time, "finteczkaPasskeys.enablePrf", passkeyId, password);

    /// <summary>
    /// Kody zapasowe mogły nie zostać pokazane: serwer wydaje nowe przy passkeyu, który włącza logowanie dwuskładnikowe (także ponownie -
    /// wcześniejsze kody przestają wtedy działać) albo trafia na konto bez kodów, a wynik z przeglądarki nie dotarł - przekroczony czas
    /// (ceremonia mogła się jeszcze skończyć) albo błąd po zapisaniu passkeya (przybył passkey, kody są już na serwerze). Stan sprzed dodania
    /// i po nim - z <see cref="TwoFactorService.GetStatusAsync"/>.
    /// </summary>
    public static bool BackupCodesMayBeLost(TwoFactorStatus? before, PasskeyJsResult result, TwoFactorStatus? after) =>
        result.BackupCodes is null && before is not { Enabled: true, BackupCodesLeft: > 0 }
        && (result.TimedOut || (after?.Passkeys.Count ?? 0) > (before?.Passkeys.Count ?? 0));

    private static async Task<PasskeyJsResult> InvokeAsync(IJSRuntime js, TimeProvider time, string identifier, params object?[] args)
    {
        using var timeout = new CancellationTokenSource(Timeout, time);
        try
        {
            return await js.InvokeAsync<PasskeyJsResult>(identifier, timeout.Token, args);
        }
        catch (OperationCanceledException)
        {
            return new PasskeyJsResult(null, false, false, null, null,
                $"Przeglądarka nie oddała wyniku w ciągu {Timeout.TotalMinutes:0} minut - odśwież stronę i sprawdź listę passkeys.", TimedOut: true);
        }
        catch (JSException)
        {
            return new PasskeyJsResult(null, false, false, null, null, "Nie udało się uruchomić passkeys w przeglądarce - odśwież stronę i spróbuj jeszcze raz.");
        }
    }
}
