using FinTeczka.Domain.Common;

namespace FinTeczka.Domain.Users;

/// <summary>
/// Obszar danych z własnym kluczem (docs/szyfrowanie-danych.md, punkt 5.1). Osobne klucze pozwalają udostępnić jeden obszar bez pozostałych
/// i wymienić klucz jednego obszaru bez ruszania reszty. <see cref="Server"/> to dane, które serwer musi czytać bez właściciela
/// (adresy e-mail do powiadomień, nazwy) - chroni je klucz serwera z sejfu, więc sama baza ich nie zdradza.
/// </summary>
public enum KeyArea
{
    Server = 0,
    Media = 1,
    RedFolder = 2,
    Expenses = 3,
    Portfolio = 4,
    Profile = 5,
}

/// <summary>
/// Encja, której wrażliwe pola są zapisywane w bazie jako jeden zaszyfrowany pakiet (<see cref="Sealed"/>); kolumny tych pól mają wtedy
/// wartości neutralne (puste teksty, zera). Pakiet szyfruje i odszyfrowuje warstwa danych - reszta aplikacji widzi zwykłe właściwości.
/// </summary>
public interface ISealedEntity
{
    /// <summary>Zaszyfrowane wrażliwe pola wiersza (null - wiersz jawny: konto demonstracyjne albo dane sprzed włączenia szyfrowania).</summary>
    string? Sealed { get; set; }
}

/// <summary>
/// Klucze danych użytkownika: losowy klucz główny zapisany tylko w zawinięciach - hasłem (z sekretem serwera), kodem odzyskiwania i opcjonalnie
/// kluczem awaryjnym serwera (za zgodą użytkownika). Zmiana hasła to tylko nowe zawinięcie - dane się nie zmieniają.
/// </summary>
public class UserKeySet
{
    public Guid UserId { get; set; }
    public string PasswordSalt { get; set; } = string.Empty;
    public int PasswordIterations { get; set; }

    /// <summary>Sekret serwera, z którym powstało zawinięcie hasłem (po przywróceniu kopii z innym sekretem otwiera tylko kod odzyskiwania).</summary>
    public string PepperId { get; set; } = string.Empty;

    /// <summary>Klucz główny zawinięty hasłem; null - administrator ustawił nowe hasło, a dostęp przywróci kod odzyskiwania.</summary>
    public string? PasswordWrap { get; set; }

    public string RecoverySalt { get; set; } = string.Empty;
    public string RecoveryWrap { get; set; } = string.Empty;
    public DateTime RecoveryCreatedAtUtc { get; set; }

    /// <summary>Klucz awaryjny: klucz główny zaszyfrowany kluczami serwera - reset hasła przez administratora nie odbiera wtedy dostępu do danych.</summary>
    public string? EmergencyWrap { get; set; }

    /// <summary>Klucz publiczny ECDH P-256 (SubjectPublicKeyInfo, Base64) - inni użytkownicy zawijają nim klucze udostępnianych obszarów.</summary>
    public string? PublicKey { get; set; }

    /// <summary>Klucz prywatny ECDH (PKCS#8) zawinięty kluczem głównym.</summary>
    public string? PrivateKeyWrap { get; set; }

    public DateTime CreatedAtUtc { get; set; }
}

/// <summary>Losowy klucz obszaru danych użytkownika zawinięty jego kluczem głównym; identyfikator jest zapisany w każdym zaszyfrowanym pakiecie.</summary>
public class UserAreaKey : Entity
{
    public Guid UserId { get; set; }
    public KeyArea Area { get; set; }
    public string Wrapped { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
}

/// <summary>
/// Sesja kluczy: klucz główny zawinięty losowym kluczem, który jest tylko w zaszyfrowanym ciasteczku logowania. Po restarcie serwera albo
/// powrocie do aplikacji klucze otwiera ciasteczko - bez ponownego wpisywania hasła; sama baza bez ciasteczka (ani ciasteczko bez bazy) nic nie daje.
/// Wylogowanie i zmiana hasła usuwają sesje.
/// </summary>
public class UserKeySession : Entity
{
    public Guid UserId { get; set; }
    public string Wrapped { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
    public DateTime ExpiresAtUtc { get; set; }
}

/// <summary>
/// Klucz obszaru właściciela (portfel, teczka) zawinięty dla odbiorcy udostępnienia: kluczem z uzgodnienia ECDH (prywatny klucz właściciela
/// i publiczny odbiorcy). Odbiorca otwiera go swoim kluczem prywatnym po zalogowaniu - widzi udostępnione dane także pod nieobecność właściciela.
/// Powstaje, gdy właściciel jest zalogowany (udostępnienie, kolejne logowanie); cofnięcie udostępnienia go usuwa.
/// </summary>
public class ShareKey : Entity
{
    public Guid OwnerUserId { get; set; }
    public Guid GranteeUserId { get; set; }
    public KeyArea Area { get; set; }
    public Guid AreaKeyId { get; set; }
    public string Wrapped { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
}
