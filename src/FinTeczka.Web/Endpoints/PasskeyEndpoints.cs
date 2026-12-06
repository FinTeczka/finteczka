using System.Buffers.Text;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Security;
using FinTeczka.Application.Services;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Users;
using FinTeczka.Web.Services;

namespace FinTeczka.Web.Endpoints;

/// <summary>
/// Passkeys (WebAuthn) - wymiany z przeglądarką (wwwroot/js/passkeys.js): logowanie bez hasła passkeyem z PRF, passkey jako drugi składnik
/// po haśle oraz dodawanie passkeys i włączanie otwierania nimi danych w Ustawieniach. Odpowiedzi to JSON; błąd - { error } z opisem po polsku.
/// </summary>
public static class PasskeyEndpoints
{
    /// <param name="Prf">Wynik rozszerzenia PRF z urządzenia (Base64url) - sekret otwierający dane; nie trafia do dziennika.</param>
    public sealed record AssertionRequest(string? Credential, string? State, string? Prf, string? ReturnUrl, bool Remember = true);
    public sealed record RegistrationRequest(string? Credential, string? State, string? Name, bool PrfEnabled);

    /// <param name="Password">Bieżące hasło - dodanie passkeya i otwieranie nim danych wymagają go mimo zalogowania.</param>
    public sealed record PasswordRequest(string? Password);
    public sealed record PasskeyRequest(Guid Id, string? Password);
    public sealed record PrfRequest(Guid Id, string? Credential, string? State, string? Prf);

    private const int PrfBytes = 32;
    private const string Expired = "Logowanie wygasło - podaj hasło jeszcze raz.";

    public static void MapPasskeyEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/passkeys");

        // Logowanie bez hasła: dowolny passkey zapisany w urządzeniu; zaszyfrowane dane otwiera klucz z wyniku PRF.
        group.MapPost("/login/options", async (HttpContext http, PasskeyCeremonies passkeys) =>
            Results.Json(await passkeys.RequestOptionsAsync(null, http, PasskeyPurpose.SignIn))).AllowAnonymous();

        group.MapPost("/login", async (AssertionRequest body, HttpContext http, PasskeyCeremonies passkeys, UserKeyService keys, UserService users) =>
        {
            if (body.Credential is null || body.State is null || await passkeys.AssertAsync(body.Credential, body.State, http, PasskeyPurpose.SignIn) is not { } result)
            {
                return Error("Nie udało się potwierdzić passkeya - spróbuj jeszcze raz albo zaloguj się hasłem.");
            }

            if (result.Passkey.PrfWrap is not { } wrap || DecodePrf(body.Prf) is not { } prf)
            {
                return Error("Ten passkey nie otwiera Twoich danych - zaloguj się hasłem, a passkey potwierdzi logowanie jako drugi składnik.");
            }

            if (await keys.OpenWithPasskeyAsync(result.User, prf, result.Passkey.CredentialId, wrap) is not { } opened)
            {
                return Error("Passkey nie otworzył Twoich danych - zaloguj się hasłem.");
            }

            await SignInFlow.SignInAsync(http, users, result.User, opened, body.Remember);
            return Results.Json(new { redirect = AuthConstants.AfterSignIn(opened, SignInFlow.SafeReturnUrl(body.ReturnUrl)) });
        }).AllowAnonymous();

        // Drugi składnik po haśle: tylko passkeys użytkownika z oczekującego logowania (ciasteczko z biletem), dopóki od podania hasła nie zmieniło
        // się hasło ani zabezpieczenia konta (znacznik bezpieczeństwa).
        group.MapPost("/second-factor/options", async (HttpContext http, PendingSignIns pending, UserService users, PasskeyCeremonies passkeys) =>
        {
            if (pending.Find(http) is not { } signIn)
            {
                return Error(Expired, StatusCodes.Status401Unauthorized);
            }

            return await SignInFlow.PendingUserAsync(http, signIn, pending, users) is { } user
                ? Results.Json(await passkeys.RequestOptionsAsync(user, http, PasskeyPurpose.SecondFactor))
                : Error(SignInFlow.SignInChanged, StatusCodes.Status401Unauthorized);
        }).AllowAnonymous();

        group.MapPost("/second-factor", async (AssertionRequest body, HttpContext http, PendingSignIns pending, UserService users, UserKeyService keys,
            PasskeyCeremonies passkeys) =>
        {
            if (pending.Find(http) is not { } signIn)
            {
                return Error(Expired, StatusCodes.Status401Unauthorized);
            }

            if (await SignInFlow.PendingUserAsync(http, signIn, pending, users) is null)
            {
                return Error(SignInFlow.SignInChanged, StatusCodes.Status401Unauthorized);
            }

            if (body.Credential is null || body.State is null
                || await passkeys.AssertAsync(body.Credential, body.State, http, PasskeyPurpose.SecondFactor) is not { } result || result.User.Id != signIn.UserId)
            {
                return pending.CountFailure(http, signIn)
                    ? Error("Nie udało się potwierdzić passkeya.")
                    : Error("Za dużo nieudanych prób - zaloguj się ponownie.", StatusCodes.Status401Unauthorized);
            }

            return await SignInFlow.CompleteAsync(http, signIn, pending, users, keys) is { } redirect
                ? Results.Json(new { redirect })
                : Error(SignInFlow.SignInChanged, StatusCodes.Status401Unauthorized);
        }).AllowAnonymous();

        // Ustawienia: dodanie passkeya i włączenie otwierania nim danych (zawinięcie klucza głównego wynikiem PRF) - opcje tylko z bieżącym hasłem,
        // bo samo ciasteczko sesji (np. przejęte) dałoby trwały dostęp do danych bez hasła; bez stanu z tych opcji /register i /prf nic nie zapiszą.
        group.MapPost("/register/options", async (PasswordRequest body, HttpContext http, UserService users, TwoFactorService twoFactor, PasskeyCeremonies passkeys) =>
        {
            if (await CurrentUserAsync(http, users) is not { } user)
            {
                return Error("Brak dostępu.", StatusCodes.Status403Forbidden);
            }

            return await WrongPasswordAsync(twoFactor, user, body.Password) ?? Results.Json(await passkeys.CreationOptionsAsync(user, http));
        }).RequireAuthorization();

        group.MapPost("/register", async (RegistrationRequest body, HttpContext http, UserService users, PasskeyCeremonies passkeys, TwoFactorService twoFactor) =>
        {
            if (await CurrentUserAsync(http, users) is not { } user)
            {
                return Error("Brak dostępu.", StatusCodes.Status403Forbidden);
            }

            if (body.Credential is null || body.State is null
                || await passkeys.RegisterAsync(user, body.Credential, body.State, body.Name, body.PrfEnabled, http) is not { } passkey)
            {
                return Error("Nie udało się dodać passkeya - spróbuj jeszcze raz.");
            }

            return Results.Json(new { id = passkey.Id, prfCapable = passkey.PrfCapable, backupCodes = await twoFactor.BackupCodesForNewPasskeyAsync(user.Id) });
        }).RequireAuthorization();

        group.MapPost("/prf/options", async (PasskeyRequest body, HttpContext http, UserService users, TwoFactorService twoFactor, IPasskeyRepository repository,
            PasskeyCeremonies passkeys) =>
        {
            if (await CurrentUserAsync(http, users) is not { } user)
            {
                return Error("Brak dostępu.", StatusCodes.Status403Forbidden);
            }

            if (await WrongPasswordAsync(twoFactor, user, body.Password) is { } wrongPassword)
            {
                return wrongPassword;
            }

            return (await repository.GetByUserAsync(user.Id)).FirstOrDefault(p => p.Id == body.Id) is { } passkey
                ? Results.Json(await passkeys.RequestOptionsAsync(user, http, PasskeyPurpose.OpenData, passkey.CredentialId))
                : Error("Nie ma takiego passkeya.", StatusCodes.Status404NotFound);
        }).RequireAuthorization();

        group.MapPost("/prf", async (PrfRequest body, HttpContext http, UserService users, UserKeyService keys, IPasskeyRepository repository,
            PasskeyCeremonies passkeys) =>
        {
            if (await CurrentUserAsync(http, users) is not { } user)
            {
                return Error("Brak dostępu.", StatusCodes.Status403Forbidden);
            }

            if (body.Credential is null || body.State is null || await passkeys.AssertAsync(body.Credential, body.State, http, PasskeyPurpose.OpenData) is not { } result
                || result.User.Id != user.Id || result.Passkey.Id != body.Id)
            {
                return Error("Nie udało się potwierdzić passkeya.");
            }

            if (DecodePrf(body.Prf) is not { } prf)
            {
                return Error("To urządzenie nie podało klucza PRF - passkey zostaje drugim składnikiem.");
            }

            if (keys.WrapForPasskey(user.Id, prf, result.Passkey.CredentialId) is not { } wrap)
            {
                return Error("Twoje dane są teraz zamknięte - zaloguj się ponownie hasłem i spróbuj jeszcze raz.");
            }

            await repository.UpdateAsync(result.Passkey.Id, p => (p.PrfWrap, p.PrfCapable) = (wrap, true));
            return Results.Json(new { opensData = true });
        }).RequireAuthorization();
    }

    private static IResult Error(string message, int status = StatusCodes.Status400BadRequest) => Results.Json(new { error = message }, statusCode: status);

    private static async Task<User?> CurrentUserAsync(HttpContext http, UserService users) =>
        http.User.GetUserId() is { } id && await users.GetAsync(id) is { IsActive: true, IsDemo: false } user ? user : null;

    /// <summary>Bieżące hasło przed zmianą passkeys; null - pasuje, inaczej odpowiedź z błędem.</summary>
    private static async Task<IResult?> WrongPasswordAsync(TwoFactorService twoFactor, User user, string? password)
    {
        try
        {
            await twoFactor.EnsurePasswordAsync(user.Id, password);
            return null;
        }
        catch (DomainException ex)
        {
            return Error(ex.Message);
        }
    }

    private static byte[]? DecodePrf(string? prf)
    {
        try
        {
            return string.IsNullOrEmpty(prf) ? null : Base64Url.DecodeFromChars(prf) is { Length: PrfBytes } bytes ? bytes : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
