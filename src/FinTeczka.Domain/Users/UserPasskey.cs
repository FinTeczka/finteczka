using FinTeczka.Domain.Common;

namespace FinTeczka.Domain.Users;

/// <summary>
/// Passkey użytkownika (WebAuthn): klucz publiczny do sprawdzania logowań i - gdy urządzenie obsługuje rozszerzenie PRF - klucz główny danych
/// zawinięty kluczem z wyniku PRF, więc passkey loguje i otwiera zaszyfrowane dane bez hasła. Bez PRF passkey jest drugim składnikiem po haśle.
/// </summary>
public class UserPasskey : Entity, ISealedEntity
{
    public Guid UserId { get; set; }

    /// <summary>Identyfikator poświadczenia (Base64url) - po nim serwer znajduje passkey przy logowaniu.</summary>
    public string CredentialId { get; set; } = string.Empty;

    /// <summary>Klucz publiczny (COSE, Base64).</summary>
    public string PublicKey { get; set; } = string.Empty;

    public long SignCount { get; set; }

    /// <summary>Sposoby połączenia z urządzeniem (internal, hybrid, usb…), rozdzielone przecinkami.</summary>
    public string? Transports { get; set; }

    public bool IsUserVerified { get; set; }
    public bool IsBackupEligible { get; set; }
    public bool IsBackedUp { get; set; }

    /// <summary>Nazwa nadana przez użytkownika (np. „Telefon”) - kluczem serwera.</summary>
    public string Name { get; set; } = string.Empty;

    public DateTime CreatedAtUtc { get; set; }
    public DateTime? LastUsedAtUtc { get; set; }

    /// <summary>Urządzenie obsługuje rozszerzenie PRF (stwierdzone przy dodaniu).</summary>
    public bool PrfCapable { get; set; }

    /// <summary>Klucz główny danych zawinięty kluczem z wyniku PRF tego passkeya (null - passkey tylko jako drugi składnik).</summary>
    public string? PrfWrap { get; set; }

    /// <summary>Zaszyfrowana kluczem serwera <see cref="Name"/> (<see cref="ISealedEntity"/>).</summary>
    public string? Sealed { get; set; }
}
