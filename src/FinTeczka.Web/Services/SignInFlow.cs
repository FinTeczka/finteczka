using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using FinTeczka.Application.Security;
using FinTeczka.Application.Services;
using FinTeczka.Domain.Users;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;

namespace FinTeczka.Web.Services;

/// <summary>Logowanie hasłem czekające na drugi składnik - hasło jest potrzebne dopiero do otwarcia kluczy danych po drugim składniku.</summary>
/// <param name="SecurityStamp">Znacznik bezpieczeństwa konta z chwili podania hasła.</param>
public sealed record PendingSignIn(Guid Id, Guid UserId, string SecurityStamp, string Password, bool RememberMe, string ReturnUrl)
{
    /// <summary>
    /// Od podania hasła nic się nie zmieniło: konto jest aktywne i ma ten sam znacznik bezpieczeństwa (zmieniają go zmiana i reset hasła,
    /// blokada konta, zmiana uprawnień, porzucenie kluczy sejfu) - inaczej drugi składnik nie kończy logowania, trzeba zalogować się ponownie.
    /// </summary>
    public bool IsCurrent(User user) => user.Id == UserId && user.IsActive && user.SecurityStamp == SecurityStamp;
}

/// <summary>
/// Logowania czekające na drugi składnik (najwyżej 5 minut): hasło leży w pamięci serwera zaszyfrowane kluczem, który jest tylko w ciasteczku
/// przeglądarki - ani pamięć serwera, ani samo ciasteczko go nie zdradza. Po 5 błędnych kodach logowanie trzeba zacząć od nowa.
/// </summary>
public sealed class PendingSignIns(TimeProvider time, IDataProtectionProvider protection)
{
    public const string CookieName = "finteczka.2fa";
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private const int MaxAttempts = 5;

    private readonly ConcurrentDictionary<Guid, Entry> _entries = new();

    private sealed class Entry(Guid userId, string securityStamp, byte[] sealedPassword, bool rememberMe, string returnUrl, DateTimeOffset expiresAt)
    {
        public Guid UserId { get; } = userId;
        public string SecurityStamp { get; } = securityStamp;
        public byte[] SealedPassword { get; } = sealedPassword;
        public bool RememberMe { get; } = rememberMe;
        public string ReturnUrl { get; } = returnUrl;
        public DateTimeOffset ExpiresAt { get; } = expiresAt;
        public int Attempts;
    }

    private IDataProtector CookieProtector => protection.CreateProtector("FinTeczka.SignIn.Pending");

    /// <summary>
    /// Zapamiętuje logowanie (ze znacznikiem bezpieczeństwa konta z chwili sprawdzenia hasła) i zapisuje jego bilet w ciasteczku (HttpOnly,
    /// SameSite=Strict, 5 minut).
    /// </summary>
    public void Start(HttpContext http, User user, string password, bool rememberMe, string returnUrl)
    {
        Prune();
        var id = Guid.NewGuid();
        var key = RandomNumberGenerator.GetBytes(Aead.KeyBytes);
        _entries[id] = new Entry(user.Id, user.SecurityStamp, Aead.Seal(key, Encoding.UTF8.GetBytes(password), id.ToByteArray()), rememberMe, returnUrl,
            time.GetUtcNow() + Lifetime);
        http.Response.Cookies.Append(CookieName, CookieProtector.Protect($"{id:N}.{Base64Url.EncodeToString(key)}"), new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = http.Request.IsHttps,
            MaxAge = Lifetime,
            IsEssential = true,
        });
    }

    /// <summary>Logowanie z biletu w ciasteczku; null - brak, wygasło albo ciasteczko jest nieprawidłowe.</summary>
    public PendingSignIn? Find(HttpContext http)
    {
        if (http.Request.Cookies[CookieName] is not { Length: > 0 } cookie)
        {
            return null;
        }

        try
        {
            if (CookieProtector.Unprotect(cookie).Split('.', 2) is [var idText, var keyText] && Guid.TryParseExact(idText, "N", out var id)
                && _entries.TryGetValue(id, out var entry) && entry.ExpiresAt > time.GetUtcNow()
                && Aead.TryOpen(Base64Url.DecodeFromChars(keyText), entry.SealedPassword, id.ToByteArray(), out var password))
            {
                return new PendingSignIn(id, entry.UserId, entry.SecurityStamp, Encoding.UTF8.GetString(password), entry.RememberMe, entry.ReturnUrl);
            }
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
        }

        return null;
    }

    /// <summary>Błędny kod; false - wyczerpane próby (logowanie usunięte, trzeba podać hasło jeszcze raz).</summary>
    public bool CountFailure(HttpContext http, PendingSignIn pending)
    {
        if (_entries.TryGetValue(pending.Id, out var entry) && Interlocked.Increment(ref entry.Attempts) < MaxAttempts)
        {
            return true;
        }

        Finish(http, pending);
        return false;
    }

    public void Finish(HttpContext http, PendingSignIn pending)
    {
        _entries.TryRemove(pending.Id, out _);
        http.Response.Cookies.Delete(CookieName);
    }

    private void Prune()
    {
        var now = time.GetUtcNow();
        foreach (var (id, entry) in _entries)
        {
            if (entry.ExpiresAt <= now)
            {
                _entries.TryRemove(id, out _);
            }
        }
    }
}

/// <summary>Zalogowanie (ciasteczko z sesją kluczy danych) - wspólne dla hasła, drugiego składnika i passkeya.</summary>
public static class SignInFlow
{
    /// <summary>Drugi składnik po zmianie hasła albo zabezpieczeń konta od podania hasła (<see cref="PendingSignIn.IsCurrent"/>).</summary>
    public const string SignInChanged = "Hasło albo zabezpieczenia konta zmieniły się w trakcie logowania - zaloguj się ponownie.";

    public static async Task SignInAsync(HttpContext http, UserService users, User user, KeyOpenResult keys, bool rememberMe)
    {
        await http.SignInAsync(AuthConstants.Scheme, AuthConstants.CreatePrincipal(user, keys), new AuthenticationProperties
        {
            IsPersistent = rememberMe,
            ExpiresUtc = rememberMe ? DateTimeOffset.UtcNow.AddDays(14) : null,
        });
        http.Response.Cookies.Append(AuthConstants.ThemeCookie, UserService.NormalizeTheme(user.Theme), new CookieOptions { MaxAge = TimeSpan.FromDays(365), SameSite = SameSiteMode.Lax });
        await users.RecordLoginAsync(user);
    }

    /// <summary>
    /// Ponowne zalogowanie zalogowanego użytkownika z nowymi kluczami danych (otwarcie danych kodem odzyskiwania, zaczęcie od nowa) - z wyborem
    /// „Zapamiętaj mnie” z bieżącego logowania, a nie zawsze na 14 dni.
    /// </summary>
    public static async Task SignInAgainAsync(HttpContext http, UserService users, User user, KeyOpenResult keys) =>
        await SignInAsync(http, users, user, keys, await IsRememberedAsync(http));

    /// <summary>Czy bieżące logowanie ma zaznaczone „Zapamiętaj mnie” (trwałe ciasteczko).</summary>
    public static async Task<bool> IsRememberedAsync(HttpContext http) =>
        (await http.AuthenticateAsync(AuthConstants.Scheme)).Properties?.IsPersistent == true;

    /// <summary>
    /// Użytkownik oczekującego logowania, gdy od podania hasła nic się nie zmieniło (<see cref="PendingSignIn.IsCurrent"/>) - przed zużyciem
    /// kodu drugiego składnika. Null - logowanie jest usuwane i trzeba zalogować się ponownie (<see cref="SignInChanged"/>).
    /// </summary>
    public static async Task<User?> PendingUserAsync(HttpContext http, PendingSignIn pending, PendingSignIns store, UserService users)
    {
        if (await users.GetAsync(pending.UserId) is { } user && pending.IsCurrent(user))
        {
            return user;
        }

        store.Finish(http, pending);
        return null;
    }

    /// <summary>
    /// Po drugim składniku: klucze danych otwiera hasło z oczekującego logowania. Wynik - strona docelowa; null - od podania hasła zmieniło się
    /// hasło albo zabezpieczenia konta (reset hasła, blokada, porzucenie kluczy sejfu) - trzeba zalogować się ponownie (<see cref="SignInChanged"/>).
    /// </summary>
    public static async Task<string?> CompleteAsync(HttpContext http, PendingSignIn pending, PendingSignIns store, UserService users, UserKeyService keys)
    {
        store.Finish(http, pending);
        if (await users.GetAsync(pending.UserId) is not { } user || !pending.IsCurrent(user))
        {
            return null;
        }

        var opened = await keys.OpenAsync(user, pending.Password);
        await SignInAsync(http, users, user, opened, pending.RememberMe);
        return AuthConstants.AfterSignIn(opened, pending.ReturnUrl);
    }

    /// <summary>
    /// Adres powrotu tylko w obrębie aplikacji (jak IsLocalUrl w ASP.NET Core) - wspólny dla logowania, drugiego składnika, passkeys, otwarcia
    /// danych i kodu odzyskiwania: ścieżka od jednego „/”, bez „//” i „/\” (adres innego serwera) i bez znaków sterujących ani białych - przeglądarka
    /// usuwa np. tabulator, więc „/\t/evil.com” stałoby się „//evil.com”. Każdy inny adres (także ze schematem) - strona główna.
    /// </summary>
    public static string SafeReturnUrl(string? url) =>
        url is ['/', ..] and not ['/', '/' or '\\', ..] && !url.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ? url : "/";
}
