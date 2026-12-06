using FinTeczka.Domain.Common;

namespace FinTeczka.Domain.Users;

public class User : Entity, ISealedEntity
{
    public string UserName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string? Email { get; set; }
    public string PasswordHash { get; set; } = string.Empty;
    public bool IsAdmin { get; set; }
    public bool IsActive { get; set; } = true;

    /// <summary>
    /// Konto demonstracyjne (login demo, hasło demo) z fikcyjnymi danymi - tylko do podglądu: usługi odmawiają zapisu, nigdy nie jest
    /// administratorem, a zalogować się można tylko wtedy, gdy administrator włączył je w Ustawieniach.
    /// </summary>
    public bool IsDemo { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? LastLoginAtUtc { get; set; }

    /// <summary>
    /// Ostatnie użycie aplikacji (zapisywane najwyżej co godzinę) - sesja trwa do 14 dni bez ponownego logowania, więc samo logowanie
    /// nie mówi, czy użytkownik jest aktywny (powiadomienie czerwonej teczki).
    /// </summary>
    public DateTime? LastSeenAtUtc { get; set; }

    /// <summary>"light", "dark" albo "auto" (zgodnie z ustawieniem systemu).</summary>
    public string Theme { get; set; } = "auto";

    /// <summary>Waluta prezentacji wyników (domyślnie PLN).</summary>
    public string BaseCurrency { get; set; } = Currencies.Pln;

    /// <summary>Lista obserwowanych już utworzona (z listy domyślnej) - lista wyczyszczona przez użytkownika zostaje pusta.</summary>
    public bool WatchlistInitialized { get; set; }

    /// <summary>Zmieniany przy zmianie hasła - unieważnia aktywne sesje.</summary>
    public string SecurityStamp { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>Sekret kodów z aplikacji uwierzytelniającej (TOTP, Base32) - kluczem serwera; null - kody wyłączone.</summary>
    public string? TotpSecret { get; set; }

    /// <summary>Kiedy włączono kody z aplikacji uwierzytelniającej (null - wyłączone).</summary>
    public DateTime? TotpEnabledAtUtc { get; set; }

    /// <summary>Ostatni przyjęty krok czasu TOTP - ten sam kod nie przejdzie drugi raz.</summary>
    public long TotpLastStep { get; set; }

    /// <summary>Niewykorzystane kody zapasowe drugiego składnika - sól i skróty (JSON), kluczem serwera; null - brak.</summary>
    public string? BackupCodes { get; set; }

    /// <summary>
    /// Zaszyfrowane kluczem serwera <see cref="DisplayName"/>, <see cref="Email"/>, <see cref="TotpSecret"/> i <see cref="BackupCodes"/>
    /// (<see cref="ISealedEntity"/>) - serwer czyta je przy logowaniu, zanim klucze użytkownika są otwarte.
    /// </summary>
    public string? Sealed { get; set; }

    public static string NormalizeUserName(string userName) => userName.Trim().ToLowerInvariant();
}
