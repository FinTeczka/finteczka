using System.Security.Claims;
using FinTeczka.Application.Security;
using FinTeczka.Domain.Users;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace FinTeczka.Web.Services;

public static class AuthConstants
{
    public const string Scheme = CookieAuthenticationDefaults.AuthenticationScheme;
    public const string SecurityStampClaim = "finteczka:stamp";
    public const string ThemeCookie = "finteczka.theme";

    /// <summary>Czy w tej przeglądarce motyw (w tym „auto”) daje ciemny wygląd („1” / „0”) - żeby wykresy startowały od razu w dobrych kolorach.</summary>
    public const string DarkCookie = "finteczka.dark";

    /// <summary>Szerokość strony w tej przeglądarce („wide” - pełna), ustawiana przez JS (finteczka.setWidth).</summary>
    public const string WidthCookie = "finteczka.width";
    public const string AdminRole = "Admin";

    /// <summary>
    /// Sesja kluczy danych w (zaszyfrowanym) ciasteczku logowania: „identyfikator.klucz” albo stan bez otwartych kluczy - „recovery” (dane otworzy
    /// kod odzyskiwania) lub „unavailable” (zamknięty sejf kluczy serwera). Brak - ciasteczko sprzed szyfrowania danych albo konto demonstracyjne.
    /// </summary>
    public const string KeySessionClaim = "finteczka:keys";
    public const string KeysNeedRecovery = "recovery";
    public const string KeysUnavailable = "unavailable";

    public static ClaimsPrincipal CreatePrincipal(User user, KeyOpenResult? keys = null)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Name, user.UserName),
            new(ClaimTypes.GivenName, string.IsNullOrWhiteSpace(user.DisplayName) ? user.UserName : user.DisplayName),
            new(SecurityStampClaim, user.SecurityStamp),
        };
        if (user.IsAdmin)
        {
            claims.Add(new Claim(ClaimTypes.Role, AdminRole));
        }

        var keyClaim = keys switch
        {
            { Session: { } session } => $"{session.SessionId:N}.{session.SessionKey}",
            { Status: KeyOpenStatus.NeedsRecoveryCode } => KeysNeedRecovery,
            { Status: KeyOpenStatus.Unavailable } => KeysUnavailable,
            _ => null,
        };
        if (keyClaim is not null)
        {
            claims.Add(new Claim(KeySessionClaim, keyClaim));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme));
    }

    public static Guid? GetUserId(this ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    /// <summary>Sesja kluczy z ciasteczka; null - bez otwartych kluczy (zob. <see cref="KeySessionClaim"/>).</summary>
    public static (Guid SessionId, string Key)? GetKeySession(this ClaimsPrincipal principal) =>
        principal.FindFirstValue(KeySessionClaim) is { } value && value.Split('.', 2) is [var id, var key] && Guid.TryParseExact(id, "N", out var sessionId)
            ? (sessionId, key)
            : null;

    public static bool HasKeyClaim(this ClaimsPrincipal principal) => principal.HasClaim(c => c.Type == KeySessionClaim);

    /// <summary>Strona po zalogowaniu: kod odzyskiwania do zapisania, otwarcie danych kodem albo strona docelowa.</summary>
    public static string AfterSignIn(KeyOpenResult keys, string returnUrl) => keys.Status switch
    {
        KeyOpenStatus.Enabled or KeyOpenStatus.Recovered => $"/szyfrowanie/kod?returnUrl={Uri.EscapeDataString(returnUrl)}",
        KeyOpenStatus.NeedsRecoveryCode => $"/szyfrowanie/odblokuj?returnUrl={Uri.EscapeDataString(returnUrl)}",
        _ => returnUrl,
    };
}
