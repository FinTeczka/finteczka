namespace FinTeczka.Application.Abstractions;

/// <summary>
/// Sejf kluczy serwera: szyfruje pęk kluczy ASP.NET Data Protection, którymi zaszyfrowane są sekrety w bazie (hasło SMTP, klucze Alpha Vantage i Eulerpool,
/// odpowiedzi bliskich do czerwonej teczki). Klucz sejfu otwiera plik z hosta (zwykły start) albo hasło odzyskiwania (po awarii hosta).
/// </summary>
public interface IServerKeyVault
{
    ServerKeyVaultStatus GetStatus();

    /// <summary>Czy hasło otwiera sejf - nic nie zmienia (sprawdzenie, czy zapisane hasło jest właściwe).</summary>
    bool CheckRecoveryPassword(string password);

    /// <summary>Ustawia albo zmienia hasło odzyskiwania dla wszystkich otwartych kluczy sejfu.</summary>
    void SetRecoveryPassword(string password);

    /// <summary>
    /// Otwiera hasłem odzyskiwania klucze zamknięte po zmianie pliku z hosta i zawija je nowym plikiem - od tej chwili otwierają się same.
    /// Wynik - liczba otwartych kluczy (0 - hasło nie pasuje albo nie było czego otwierać).
    /// </summary>
    int Unlock(string password);

    /// <summary>
    /// Porzuca klucze sejfu, których nie otwiera obecny plik z hosta (hasła odzyskiwania już nie ma) - zaszyfrowane nimi klucze Data Protection
    /// i sekrety przepadają na zawsze. Wynik - liczba porzuconych kluczy sejfu.
    /// </summary>
    int DiscardLocked();
}

/// <param name="Enabled">Sejf włączony (jest plik klucza z hosta); wyłączony - klucze Data Protection leżą jawnie obok bazy.</param>
/// <param name="HostKeyFile">Ścieżka pliku klucza z hosta.</param>
/// <param name="Generations">Liczba kluczy sejfu (każda zmiana pliku z hosta dodaje nowy).</param>
/// <param name="LockedGenerations">Klucze, których nie otwiera obecny plik z hosta - czekają na hasło odzyskiwania.</param>
/// <param name="RecoveryPasswordSetAtUtc">Kiedy ustawiono hasło odzyskiwania dla bieżącego klucza (null - nieustawione).</param>
public sealed record ServerKeyVaultStatus(bool Enabled, string? HostKeyFile, int Generations, int LockedGenerations, DateTime? RecoveryPasswordSetAtUtc)
{
    public static ServerKeyVaultStatus Disabled { get; } = new(false, null, 0, 0, null);

    public bool RecoveryPasswordSet => RecoveryPasswordSetAtUtc is not null;
}

/// <summary>Odświeżenie pęku kluczy Data Protection po otwarciu sejfu - sekrety zaszyfrowane wcześniejszymi kluczami stają się czytelne bez restartu.</summary>
public interface IKeyRingRefresher
{
    void Refresh();

    /// <summary>
    /// Usuwa pliki kluczy Data Protection zaszyfrowane kluczami sejfu, których nie da się już otworzyć - tylko po porzuceniu zamkniętych kluczy sejfu
    /// (przy zamkniętych, ale jeszcze nieporzuconych odmawia). Wynik - liczba usuniętych plików.
    /// </summary>
    int RemoveUnreadableKeys();
}
