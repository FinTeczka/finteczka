using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Users;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;

namespace FinTeczka.Web.Services;

/// <summary>
/// Magazyn użytkowników dla wbudowanej obsługi passkeys z .NET 10 (<see cref="PasskeyHandler{TUser}"/> potrzebuje <see cref="UserManager{TUser}"/>):
/// tylko odczyt użytkowników i passkeys z repozytoriów aplikacji - logowanie, hasła i role zostają w aplikacji (bez ASP.NET Core Identity).
/// </summary>
public sealed class PasskeyUserStore(IUserRepository users, IPasskeyRepository passkeys) : IUserPasskeyStore<User>
{
    public Task<string> GetUserIdAsync(User user, CancellationToken cancellationToken) => Task.FromResult(user.Id.ToString());
    public Task<string?> GetUserNameAsync(User user, CancellationToken cancellationToken) => Task.FromResult<string?>(user.UserName);
    public Task<string?> GetNormalizedUserNameAsync(User user, CancellationToken cancellationToken) => Task.FromResult<string?>(user.UserName);

    public async Task<User?> FindByIdAsync(string userId, CancellationToken cancellationToken) =>
        Guid.TryParse(userId, out var id) && await users.GetByIdAsync(id, cancellationToken) is { IsActive: true, IsDemo: false } user ? user : null;

    public async Task<User?> FindByNameAsync(string normalizedUserName, CancellationToken cancellationToken) =>
        await users.GetByUserNameAsync(User.NormalizeUserName(normalizedUserName), cancellationToken) is { IsActive: true, IsDemo: false } user ? user : null;

    public async Task<IList<UserPasskeyInfo>> GetPasskeysAsync(User user, CancellationToken cancellationToken) =>
        (await passkeys.GetByUserAsync(user.Id, cancellationToken)).Select(ToInfo).ToList();

    public async Task<User?> FindByPasskeyIdAsync(byte[] credentialId, CancellationToken cancellationToken) =>
        await passkeys.FindByCredentialIdAsync(Base64Url.EncodeToString(credentialId), cancellationToken) is { } passkey
            ? await FindByIdAsync(passkey.UserId.ToString(), cancellationToken)
            : null;

    public async Task<UserPasskeyInfo?> FindPasskeyAsync(User user, byte[] credentialId, CancellationToken cancellationToken) =>
        await passkeys.FindByCredentialIdAsync(Base64Url.EncodeToString(credentialId), cancellationToken) is { } passkey && passkey.UserId == user.Id
            ? ToInfo(passkey)
            : null;

    // Zapis passkeys i użytkowników robi aplikacja (PasskeyCeremonies, UserService) - obsługa passkeys tylko sprawdza podpisy.
    public Task AddOrUpdatePasskeyAsync(User user, UserPasskeyInfo passkey, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task RemovePasskeyAsync(User user, byte[] credentialId, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task SetUserNameAsync(User user, string? userName, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task SetNormalizedUserNameAsync(User user, string? normalizedName, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task<IdentityResult> CreateAsync(User user, CancellationToken cancellationToken) => Task.FromResult(IdentityResult.Success);
    public Task<IdentityResult> UpdateAsync(User user, CancellationToken cancellationToken) => Task.FromResult(IdentityResult.Success);
    public Task<IdentityResult> DeleteAsync(User user, CancellationToken cancellationToken) => Task.FromResult(IdentityResult.Success);

    public void Dispose()
    {
    }

    internal static UserPasskeyInfo ToInfo(UserPasskey passkey) =>
        new(Base64Url.DecodeFromChars(passkey.CredentialId), Convert.FromBase64String(passkey.PublicKey), new DateTimeOffset(passkey.CreatedAtUtc, TimeSpan.Zero),
            (uint)passkey.SignCount, passkey.Transports?.Split(',', StringSplitOptions.RemoveEmptyEntries), passkey.IsUserVerified, passkey.IsBackupEligible,
            passkey.IsBackedUp, [], [])
        {
            Name = passkey.Name,
        };
}

/// <summary>Opcje dla przeglądarki (navigator.credentials.create/get) i chroniony stan wymiany - wraca do serwera z odpowiedzią urządzenia.</summary>
public sealed record PasskeyOptions(string Options, string State);

/// <summary>
/// Cel wymiany passkeya - stan wymiany jest chroniony osobno dla każdego celu, więc wyzwanie z jednej ścieżki nie przejdzie w innej (np. stan
/// logowania bez hasła nie włączy otwierania danych passkeyem, które wymaga hasła).
/// </summary>
public enum PasskeyPurpose
{
    SignIn,
    SecondFactor,
    OpenData,
}

/// <summary>
/// Wymiany WebAuthn z przeglądarką na wbudowanej obsłudze passkeys z .NET 10: dodanie passkeya i logowanie nim. Do opcji dokłada rozszerzenie
/// PRF (sekret urządzenia zależny od passkeya) - z niego powstaje klucz zawinięcia klucza głównego danych, więc passkey z PRF loguje i otwiera
/// dane bez hasła. Stan wymiany (wyzwanie) wraca do przeglądarki zaszyfrowany kluczami Data Protection i ważny 5 minut.
/// </summary>
public sealed class PasskeyCeremonies(IPasskeyHandler<User> handler, IPasskeyRepository passkeys, IDataProtectionProvider protection, TimeProvider time)
{
    /// <summary>Wejście PRF wspólne dla wszystkich passkeys (przy logowaniu nie wiadomo jeszcze, który passkey się zgłosi) - wynik i tak zależy od passkeya.</summary>
    public static readonly string PrfSalt = Base64Url.EncodeToString(SHA256.HashData("FinTeczka passkey PRF v1"u8));

    private static readonly TimeSpan StateLifetime = TimeSpan.FromMinutes(5);
    private const int MaxNameLength = 60;

    private ITimeLimitedDataProtector Protector(string purpose) =>
        protection.CreateProtector("FinTeczka.Passkeys.State", purpose).ToTimeLimitedDataProtector();

    private const string CreationPurpose = "Create";

    /// <summary>Opcje dodania passkeya (z prośbą o PRF) - passkey użytkownika z wcześniejszych już nie dodaje się drugi raz.</summary>
    public async Task<PasskeyOptions> CreationOptionsAsync(User user, HttpContext http)
    {
        var result = await handler.MakeCreationOptionsAsync(new PasskeyUserEntity
        {
            Id = user.Id.ToString(),
            Name = user.UserName,
            DisplayName = string.IsNullOrWhiteSpace(user.DisplayName) ? user.UserName : user.DisplayName,
        }, http);
        var options = JsonNode.Parse(result.CreationOptionsJson)!.AsObject();
        Extensions(options)["prf"] = new JsonObject();
        return new PasskeyOptions(options.ToJsonString(), Protect(CreationPurpose, result.AttestationState));
    }

    /// <summary>Zapis passkeya po sprawdzeniu odpowiedzi urządzenia; null - odpowiedź nie przeszła sprawdzenia albo należy do innego konta.</summary>
    public async Task<UserPasskey?> RegisterAsync(User user, string credentialJson, string state, string? name, bool prfCapable, HttpContext http)
    {
        if (Unprotect(CreationPurpose, state) is not { } attestationState)
        {
            return null;
        }

        var result = await handler.PerformAttestationAsync(new PasskeyAttestationContext { HttpContext = http, CredentialJson = credentialJson, AttestationState = attestationState });
        if (!result.Succeeded || result.UserEntity.Id != user.Id.ToString())
        {
            return null;
        }

        var info = result.Passkey;
        var passkey = new UserPasskey
        {
            UserId = user.Id,
            CredentialId = Base64Url.EncodeToString(info.CredentialId),
            PublicKey = Convert.ToBase64String(info.PublicKey),
            SignCount = info.SignCount,
            Transports = info.Transports is { Length: > 0 } transports ? string.Join(',', transports) : null,
            IsUserVerified = info.IsUserVerified,
            IsBackupEligible = info.IsBackupEligible,
            IsBackedUp = info.IsBackedUp,
            Name = CleanName(name),
            CreatedAtUtc = time.GetUtcNow().UtcDateTime,
            PrfCapable = prfCapable,
        };
        await passkeys.AddAsync(passkey);
        return passkey;
    }

    /// <summary>
    /// Opcje logowania z PRF: bez użytkownika - dowolny passkey zapisany w urządzeniu (logowanie bez hasła), z użytkownikiem - tylko jego
    /// passkeys (drugi składnik), z <paramref name="onlyCredentialId"/> - jeden passkey (włączenie otwierania danych).
    /// </summary>
    public async Task<PasskeyOptions> RequestOptionsAsync(User? user, HttpContext http, PasskeyPurpose purpose, string? onlyCredentialId = null)
    {
        var result = await handler.MakeRequestOptionsAsync(user, http);
        var options = JsonNode.Parse(result.RequestOptionsJson)!.AsObject();
        Extensions(options)["prf"] = new JsonObject { ["eval"] = new JsonObject { ["first"] = PrfSalt } };
        if (onlyCredentialId is not null && options["allowCredentials"] is JsonArray allowed)
        {
            foreach (var credential in allowed.Where(c => c?["id"]?.GetValue<string>() != onlyCredentialId).ToList())
            {
                allowed.Remove(credential);
            }
        }

        return new PasskeyOptions(options.ToJsonString(), Protect(purpose.ToString(), result.AssertionState));
    }

    /// <summary>Sprawdza podpis urządzenia; po sukcesie zapisuje licznik podpisów i czas użycia. Null - logowanie passkeyem się nie udało.</summary>
    public async Task<(User User, UserPasskey Passkey)?> AssertAsync(string credentialJson, string state, HttpContext http, PasskeyPurpose purpose)
    {
        if (Unprotect(purpose.ToString(), state) is not { } assertionState)
        {
            return null;
        }

        var result = await handler.PerformAssertionAsync(new PasskeyAssertionContext { HttpContext = http, CredentialJson = credentialJson, AssertionState = assertionState });
        if (!result.Succeeded || result.User is not { } user)
        {
            return null;
        }

        var credentialId = Base64Url.EncodeToString(result.Passkey.CredentialId);
        if (await passkeys.FindByCredentialIdAsync(credentialId) is not { } stored || stored.UserId != user.Id)
        {
            return null;
        }

        var updated = await passkeys.UpdateAsync(stored.Id, p =>
        {
            p.SignCount = result.Passkey.SignCount;
            p.IsBackedUp = result.Passkey.IsBackedUp;
            p.LastUsedAtUtc = time.GetUtcNow().UtcDateTime;
        });
        return updated is null ? null : (user, updated);
    }

    /// <summary>
    /// Pochodzenie odpowiedzi urządzenia (sprawdzanie WebAuthn): ta sama strona - schemat, host i port - co żądanie do aplikacji (za proxy po
    /// nagłówkach X-Forwarded-*), bez osadzania w cudzej stronie. Strona podszywająca się pod aplikację nie użyje passkeya.
    /// </summary>
    public static bool IsSameOrigin(PasskeyOriginValidationContext context)
    {
        var request = context.HttpContext.Request;
        return !context.CrossOrigin && context.TopOrigin is null && Uri.TryCreate(context.Origin, UriKind.Absolute, out var origin)
               && string.Equals(origin.Scheme, request.Scheme, StringComparison.OrdinalIgnoreCase)
               && string.Equals(origin.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Opcje passkeys aplikacji: wymagana weryfikacja użytkownika (biometria albo PIN), passkey zapisany w urządzeniu, bez atestacji.</summary>
    public static void Configure(IdentityPasskeyOptions options)
    {
        options.UserVerificationRequirement = "required";
        options.ResidentKeyRequirement = "required";
        options.AttestationConveyancePreference = "none";
        options.ValidateOrigin = context => ValueTask.FromResult(IsSameOrigin(context));
    }

    public static string CleanName(string? name) =>
        string.IsNullOrWhiteSpace(name) ? "Passkey" : name.Trim().Length > MaxNameLength ? name.Trim()[..MaxNameLength] : name.Trim();

    private static JsonObject Extensions(JsonObject options) =>
        options["extensions"] as JsonObject ?? (JsonObject)(options["extensions"] = new JsonObject());

    private string Protect(string purpose, string? state) => Protector(purpose).Protect(state ?? string.Empty, StateLifetime);

    private string? Unprotect(string purpose, string? state)
    {
        try
        {
            return string.IsNullOrEmpty(state) ? null : Protector(purpose).Unprotect(state);
        }
        catch (CryptographicException)
        {
            return null; // wygasły albo podrobiony stan
        }
    }
}
