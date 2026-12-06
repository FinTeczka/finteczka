using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Users;

namespace FinTeczka.Application.Services;

public sealed class UserService(IUserRepository users, IPasswordHasher hasher, SettingsService settings, Security.UserKeyService keys,
    Security.PasswordAttempts attempts, Security.AdminConfirmation adminConfirmation, IAppClock clock)
{
    public const int MinPasswordLength = 8;

    /// <summary>
    /// Nieudane logowania z rzędu, po których konto jest czasowo blokowane (kolejne podwajają blokadę, najwyżej 30 min) - liczą się do tego
    /// także błędne hasła przy potwierdzaniu zmian w Ustawieniach (<see cref="Security.PasswordAttempts"/>).
    /// </summary>
    public const int FailedLoginsBeforeLockout = Security.PasswordAttempts.FailuresBeforeLockout;

    private const int MaxUserNameLength = 64;
    private static string? _dummyHash;

    public Task<User?> GetAsync(Guid id, CancellationToken ct = default) => users.GetByIdAsync(id, ct);

    public Task<IReadOnlyList<User>> GetAllAsync(CancellationToken ct = default) => users.GetAllAsync(ct);

    public async Task<bool> IsFirstRunAsync(CancellationToken ct = default) => await users.CountAsync(ct) == 0;

    /// <summary>Brak aktywnego administratora (konto demonstracyjne się nie liczy) - kolejne zarejestrowane konto nim zostanie.</summary>
    public async Task<bool> NeedsAdminAsync(CancellationToken ct = default) =>
        !(await users.GetAllAsync(ct)).Any(u => u is { IsAdmin: true, IsActive: true, IsDemo: false });

    public async Task<bool> CanRegisterAsync(CancellationToken ct = default) =>
        await NeedsAdminAsync(ct) || await settings.IsRegistrationEnabledAsync(ct);

    /// <summary>Rejestracja. Pierwsze konto (poza demonstracyjnym), gdy nie ma żadnego administratora, zostaje administratorem.</summary>
    public async Task<User> RegisterAsync(string userName, string displayName, string password, string? email = null,
        bool bypassRegistrationSetting = false, CancellationToken ct = default)
    {
        var first = await NeedsAdminAsync(ct);
        if (!first && !bypassRegistrationSetting && !await settings.IsRegistrationEnabledAsync(ct))
        {
            throw new DomainException("Rejestracja nowych użytkowników jest wyłączona. Poproś administratora o konto.");
        }

        var normalized = ValidateUserName(userName);
        ValidatePassword(password);
        var address = Common.EmailAddresses.Normalize(email);
        if (await users.GetByUserNameAsync(normalized, ct) is not null)
        {
            throw new DomainException("Użytkownik o tej nazwie już istnieje.");
        }

        var user = new User
        {
            UserName = normalized,
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? NameFromLogin(userName) : ValidateDisplayName(displayName),
            Email = address,
            PasswordHash = hasher.Hash(password),
            IsAdmin = first,
            CreatedAtUtc = clock.UtcNow,
        };
        await users.AddAsync(user, ct);
        return user;
    }

    /// <summary>Weryfikacja loginu i hasła; zwraca null przy błędzie (bez ujawniania przyczyny).</summary>
    public async Task<User?> ValidateCredentialsAsync(string userName, string password, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userName) || string.IsNullOrEmpty(password))
        {
            return null;
        }

        if (userName.Length > MaxUserNameLength * 4)
        {
            return null; // takiego loginu nie ma (najwyżej 64 znaki) - bez zapytania do bazy i bez śladu w pamięci
        }

        var normalized = User.NormalizeUserName(userName);
        var user = normalized.Length <= MaxUserNameLength ? await users.GetByUserNameAsync(normalized, ct) : null;
        // Nieistniejący login - skrót zamiast pełnej nazwy (stała wielkość wpisu).
        var key = user is not null ? Security.PasswordAttempts.AccountKey(user.Id)
            : "login:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(normalized)))[..32];

        // Nieznany lub zablokowany login też liczy hash - czas odpowiedzi nie zdradza, czy konto istnieje. Konto demonstracyjne
        // działa tylko wtedy, gdy administrator je włączył.
        if (user is { IsDemo: true } && !await settings.IsDemoEnabledAsync(ct))
        {
            user = null;
        }

        // Istniejące konto: blokada, sprawdzenie i licznik po kolei z potwierdzeniami hasła w Ustawieniach - równoległe żądania logowania
        // nie sprawdzą więcej haseł, niż pozwala limit.
        var account = user;
        var (verified, rehash) = account is null
            ? Check(null)
            : await attempts.ExclusiveAsync(account.Id, () => Task.FromResult(Check(account)), ct);
        if (!verified || user is null)
        {
            return null;
        }

        (bool Verified, bool Rehash) Check(User? candidate)
        {
            if (attempts.IsLocked(key))
            {
                return (false, false); // blokada po serii błędnych haseł (także z Ustawień) - bez sprawdzania hasła (także poprawnego)
            }

            var ok = candidate is { IsActive: true }
                ? hasher.Verify(candidate.PasswordHash, password, out var needsRehash)
                : hasher.Verify(_dummyHash ??= hasher.Hash(Guid.NewGuid().ToString("N")), password, out needsRehash) && false;
            if (!ok || candidate is null)
            {
                attempts.CountFailure(key, existingAccount: candidate is not null);
                return (false, false);
            }

            attempts.Reset(key);
            return (true, needsRehash);
        }

        // Tylko zmienione pola bieżącego rekordu: zapis całej kopii odczytanej przed weryfikacją hasła (ok. 100 ms) cofnąłby
        // równoległą blokadę konta albo zmianę hasła. Gdy w tym czasie je zmieniono - logowanie się nie udaje.
        var stamp = user.SecurityStamp;
        var newHash = rehash ? hasher.Hash(password) : null;
        var stillValid = false;
        await users.PatchAsync(user.Id, u =>
        {
            stillValid = u.IsActive && u.SecurityStamp == stamp;
            if (newHash is not null && stillValid)
            {
                u.PasswordHash = newHash;
            }
        }, ct);
        return stillValid ? user : null;
    }

    /// <summary>
    /// Zalogowanie zakończone (hasło i drugi składnik albo passkey) - dopiero ono liczy się jako logowanie: samo poprawne hasło bez drugiego
    /// składnika (np. ktoś z rodziny zna hasło, ale nie ma telefonu z kodem) nie może zerować odliczania czerwonej teczki.
    /// </summary>
    public async Task RecordLoginAsync(User user, CancellationToken ct = default)
    {
        var now = clock.UtcNow;
        await users.PatchAsync(user.Id, u => u.LastLoginAtUtc = now, ct);
        user.LastLoginAtUtc = now;
    }

    /// <summary>Zapisuje użycie aplikacji, gdy od ostatniego zapisu minęła ponad godzina (wywoływane przy żądaniach i w obwodzie Blazor).</summary>
    public async Task MarkSeenAsync(User user, CancellationToken ct = default)
    {
        var now = clock.UtcNow;
        if (user.LastSeenAtUtc is { } seen && now - seen < TimeSpan.FromHours(1))
        {
            return;
        }

        user.LastSeenAtUtc = now;
        await users.PatchAsync(user.Id, u => u.LastSeenAtUtc = now, ct);
    }

    public async Task ChangePasswordAsync(Guid userId, string currentPassword, string newPassword, CancellationToken ct = default)
    {
        var user = await users.GetByIdAsync(userId, ct) ?? throw new DomainException("Użytkownik nie istnieje.");
        if (user.IsDemo)
        {
            throw new Common.AccessDeniedException(Common.DemoGuard.Message);
        }

        await attempts.ConfirmAsync(user.Id, currentPassword, p => hasher.Verify(user.PasswordHash, p, out _) ? user : null,
            "Aktualne hasło jest nieprawidłowe.", ct);
        ValidatePassword(newPassword);
        await keys.ChangePasswordAsync(user.Id, currentPassword, newPassword, ct); // nowe zawinięcie kluczy danych - przed zmianą hasła
        await SetPasswordAsync(user.Id, newPassword, ct);
        await keys.EndAllSessionsAsync(user.Id, ct);
    }

    /// <summary>
    /// Otwarcie zaszyfrowanych danych kodem odzyskiwania z ustawieniem nowego hasła: po resecie przez administratora bieżące hasło zna administrator,
    /// więc to nim nie mogą być zawinięte klucze danych. Bieżące hasło potwierdza konto (limit prób wspólny z logowaniem), nowe spełnia te same zasady
    /// co przy zmianie hasła i musi być inne niż bieżące. Zmiana hasła kończy pozostałe sesje (nowy znacznik bezpieczeństwa). Wynik - konto
    /// z nowym znacznikiem i sesja kluczy do ponownego zalogowania bieżącej przeglądarki; null - kod odzyskiwania nie pasuje (hasło bez zmian).
    /// </summary>
    public async Task<(User User, Security.KeyOpenResult Keys)?> RecoverDataAsync(Guid userId, string recoveryCode, string currentPassword, string newPassword,
        CancellationToken ct = default)
    {
        var user = await users.GetByIdAsync(userId, ct) ?? throw new DomainException("Użytkownik nie istnieje.");
        if (user.IsDemo)
        {
            throw new Common.AccessDeniedException(Common.DemoGuard.Message);
        }

        await attempts.ConfirmAsync(user.Id, currentPassword, p => hasher.Verify(user.PasswordHash, p, out _) ? user : null,
            "Obecne hasło jest nieprawidłowe.", ct);
        ValidatePassword(newPassword);
        if (newPassword == currentPassword)
        {
            throw new DomainException("Nowe hasło musi być inne niż obecne - obecne mógł ustawić administrator, więc nie może otwierać Twoich danych.");
        }

        if (await keys.RecoverAsync(user, recoveryCode, newPassword, token => SetPasswordAsync(user.Id, newPassword, token), ct) is not { } opened)
        {
            return null;
        }

        return (await users.GetByIdAsync(user.Id, ct) ?? user, opened);
    }

    private async Task SetPasswordAsync(Guid userId, string password, CancellationToken ct)
    {
        var hash = hasher.Hash(password);
        var stamp = Guid.NewGuid().ToString("N");
        await users.PatchAsync(userId, u => (u.PasswordHash, u.SecurityStamp) = (hash, stamp), ct);
    }

    public async Task UpdateProfileAsync(Guid userId, string displayName, string? email, string theme, CancellationToken ct = default)
    {
        var user = await users.GetByIdAsync(userId, ct) ?? throw new DomainException("Użytkownik nie istnieje.");
        if (user.IsDemo)
        {
            throw new Common.AccessDeniedException(Common.DemoGuard.Message);
        }

        var name = string.IsNullOrWhiteSpace(displayName) ? NameFromLogin(user.UserName) : ValidateDisplayName(displayName);
        var mail = Common.EmailAddresses.Normalize(email);
        await users.PatchAsync(userId, u => (u.DisplayName, u.Email, u.Theme) = (name, mail, NormalizeTheme(theme)), ct);
    }

    public async Task SetThemeAsync(Guid userId, string theme, CancellationToken ct = default)
    {
        _ = await users.GetByIdAsync(userId, ct) ?? throw new DomainException("Użytkownik nie istnieje.");
        await users.PatchAsync(userId, u => u.Theme = NormalizeTheme(theme), ct);
    }

    /// <summary>
    /// Motywy: jasny, ciemny (zdesaturowane kolory, wysoki kontrast) i systemowy ("auto"). Dawny „ciemny czytelny” ("dark-clear")
    /// to dziś po prostu ciemny.
    /// </summary>
    public static string NormalizeTheme(string? theme) => theme switch
    {
        "light" => "light",
        "dark" or "dark-clear" => "dark",
        _ => "auto",
    };

    // --- Administracja ---

    public async Task AdminSetActiveAsync(Guid adminId, Guid userId, bool active, CancellationToken ct = default)
    {
        await EnsureAdminAsync(adminId, ct);
        if (adminId == userId && !active)
        {
            throw new DomainException("Nie możesz zablokować własnego konta.");
        }

        await EnsureNotDemoTargetAsync(userId, ct);
        var stamp = Guid.NewGuid().ToString("N");
        await users.PatchAsync(userId, u => (u.IsActive, u.SecurityStamp) = (active, stamp), ct);
        await keys.EndAllSessionsAsync(userId, ct);
    }

    /// <summary>Nadanie albo odebranie uprawnień administratora - z hasłem administratora (<see cref="Security.AdminConfirmation"/>).</summary>
    public async Task AdminSetAdminAsync(Guid adminId, string? adminPassword, Guid userId, bool isAdmin, CancellationToken ct = default)
    {
        await adminConfirmation.EnsureAsync(adminId, adminPassword, ct);
        if (adminId == userId && !isAdmin)
        {
            throw new DomainException("Nie możesz odebrać sobie uprawnień administratora.");
        }

        await EnsureNotDemoTargetAsync(userId, ct);
        // Nowy znacznik - otwarte sesje tego użytkownika przechodzą ponowne logowanie z aktualną rolą.
        var stamp = Guid.NewGuid().ToString("N");
        await users.PatchAsync(userId, u => (u.IsAdmin, u.SecurityStamp) = (isAdmin, stamp), ct);
        await keys.EndAllSessionsAsync(userId, ct);
    }

    /// <summary>
    /// Nowe hasło od administratora (z jego hasłem). Wynik - czy użytkownik zachował dostęp do zaszyfrowanych danych: bez klucza awaryjnego otworzy
    /// je dopiero swoim kodem odzyskiwania (administrator nie zna starego hasła, więc nie może przenieść kluczy).
    /// </summary>
    public async Task<bool> AdminResetPasswordAsync(Guid adminId, string? adminPassword, Guid userId, string newPassword, CancellationToken ct = default)
    {
        await adminConfirmation.EnsureAsync(adminId, adminPassword, ct);
        ValidatePassword(newPassword);
        await EnsureNotDemoTargetAsync(userId, ct);
        await SetPasswordAsync(userId, newPassword, ct);
        return await keys.ResetPasswordAsync(userId, newPassword, ct);
    }

    /// <summary>Nowe konto zakładane przez administratora (z jego hasłem) - także przy wyłączonej rejestracji.</summary>
    public async Task<User> AdminCreateUserAsync(Guid adminId, string? adminPassword, string userName, string displayName, string password,
        CancellationToken ct = default)
    {
        await adminConfirmation.EnsureAsync(adminId, adminPassword, ct);
        return await RegisterAsync(userName, displayName, password, null, bypassRegistrationSetting: true, ct);
    }

    /// <summary>Konto demonstracyjne ma stałe hasło i rolę - włącza się je i wyłącza w Ustawieniach, a nie na liście użytkowników.</summary>
    private async Task EnsureNotDemoTargetAsync(Guid userId, CancellationToken ct)
    {
        var user = await users.GetByIdAsync(userId, ct) ?? throw new DomainException("Użytkownik nie istnieje.");
        if (user.IsDemo)
        {
            throw new DomainException("Konto demonstracyjne włącza się i wyłącza w Ustawieniach (ma stałe hasło i nie może być administratorem).");
        }
    }

    // Zablokowany administrator traci uprawnienia od razu - także w otwartym obwodzie Blazor, który ciasteczka nie sprawdza.
    private Task EnsureAdminAsync(Guid adminId, CancellationToken ct) => Common.AdminGuard.EnsureAsync(users, adminId, ct);

    /// <summary>Najdłuższa nazwa wyświetlana.</summary>
    public const int MaxDisplayNameLength = 80;

    /// <summary>Nazwa wyświetlana trafia do wiadomości do bliskich i innych użytkowników - bez adresów stron (<see cref="Common.DisplayNames"/>).</summary>
    private static string ValidateDisplayName(string displayName)
    {
        var name = displayName.Trim();
        if (name.Length > MaxDisplayNameLength)
        {
            throw new DomainException($"Nazwa może mieć najwyżej {MaxDisplayNameLength} znaków.");
        }

        if (Common.DisplayNames.LooksLikeAddress(name))
        {
            throw new DomainException("Nazwa nie może zawierać adresu strony - trafia do wiadomości do bliskich.");
        }

        return name;
    }

    /// <summary>
    /// Nazwa wyświetlana bez podanej nazwy: login (przy loginie-adresie e-mail - część przed „@”), ten sam warunek co nazwa wpisana - login
    /// wyglądający jak adres strony wymaga podania nazwy.
    /// </summary>
    private static string NameFromLogin(string userName)
    {
        var login = userName.Trim();
        var name = login.IndexOf('@') is > 0 and var at ? login[..at] : login;
        return Common.DisplayNames.LooksLikeAddress(name) || name.Length > MaxDisplayNameLength
            ? throw new DomainException("Login wygląda jak adres strony - podaj nazwę wyświetlaną (trafia do wiadomości do bliskich).")
            : name;
    }

    private static string ValidateUserName(string userName)
    {
        var normalized = User.NormalizeUserName(userName ?? string.Empty);
        if (normalized.Length is < 3 or > 64 || !normalized.All(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-' or '@'))
        {
            throw new DomainException("Login musi mieć 3-64 znaki: litery, cyfry oraz . _ - @");
        }

        return normalized;
    }

    private static void ValidatePassword(string password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < MinPasswordLength)
        {
            throw new DomainException($"Hasło musi mieć co najmniej {MinPasswordLength} znaków.");
        }
    }
}
