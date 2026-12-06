using System.Security.Claims;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Security;
using FinTeczka.Application.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace FinTeczka.Web.Services;

/// <summary>
/// Unieważnia sesję po zmianie hasła lub zablokowaniu konta (porównanie znacznika bezpieczeństwa) i po zakończeniu sesji kluczy danych - przy
/// każdym żądaniu z ciasteczkiem (<see cref="ValidateAsync"/>) i okresowo w otwartym oknie aplikacji (<see cref="RevalidatingAuthStateProvider"/>),
/// jednym sprawdzeniem (<see cref="IsSessionValidAsync"/>).
/// </summary>
public static class CookieValidation
{
    public static async Task ValidateAsync(CookieValidatePrincipalContext context)
    {
        var http = context.HttpContext;
        if (context.Principal is not { } principal || await SessionUserAsync(principal, http.RequestServices, http.RequestAborted) is not { } user)
        {
            context.RejectPrincipal();
            await http.SignOutAsync(AuthConstants.Scheme);
            return;
        }

        // Aktywność do czerwonej teczki: tylko przejście wywołane przez człowieka (kliknięcie, adres wpisany ręcznie) - nie samo otwarte okno,
        // jego połączenie, obrazki ani przeładowanie przez skrypt. Kliknięcia w otwartym oknie zgłasza finteczka.activity (/api/activity).
        if (http.Request.Headers["Sec-Fetch-User"] == "?1")
        {
            await http.RequestServices.GetRequiredService<UserService>().MarkSeenAsync(user, http.RequestAborted);
        }
    }

    /// <summary>
    /// Czy sesja logowania jest nadal ważna: aktywny użytkownik, ten sam znacznik bezpieczeństwa co przy logowaniu i ważna sesja kluczy danych
    /// (<see cref="KeysValidAsync"/>). Samo sprawdzenie nie jest aktywnością użytkownika - otwarte okno bez ruchu nie wstrzymuje powiadomienia
    /// bliskich (czerwona teczka).
    /// </summary>
    public static async Task<bool> IsSessionValidAsync(ClaimsPrincipal principal, IServiceProvider services, CancellationToken ct) =>
        await SessionUserAsync(principal, services, ct) is not null;

    private static async Task<Domain.Users.User?> SessionUserAsync(ClaimsPrincipal principal, IServiceProvider services, CancellationToken ct)
    {
        if (principal.GetUserId() is not { } userId)
        {
            return null;
        }

        var user = await services.GetRequiredService<IUserRepository>().GetByIdAsync(userId, ct);
        return user is { IsActive: true } && user.SecurityStamp == principal.FindFirst(AuthConstants.SecurityStampClaim)?.Value
               && await KeysValidAsync(principal, user, services, ct)
            ? user
            : null;
    }

    /// <summary>
    /// Sesja kluczy danych z ciasteczka: otwiera klucze w pamięci (po restarcie serwera) i przedłuża ich ważność; zakończona (wylogowanie w innej
    /// karcie, zmiana hasła) kończy też sesję logowania. Ciasteczko bez informacji o kluczach (sprzed szyfrowania danych) wymaga ponownego
    /// logowania - przy nim szyfrowanie zostaje włączone; konto demonstracyjne go nie używa.
    /// </summary>
    private static async Task<bool> KeysValidAsync(ClaimsPrincipal principal, Domain.Users.User user, IServiceProvider services, CancellationToken ct)
    {
        if (principal.GetKeySession() is { } session)
        {
            return await services.GetRequiredService<UserKeyService>().ResumeSessionAsync(user.Id, session.SessionId, session.Key, ct);
        }

        return user.IsDemo || principal.HasKeyClaim();
    }
}
