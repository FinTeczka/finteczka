using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Security;
using FinTeczka.Domain.Settings;

namespace FinTeczka.Application.Services;

/// <summary>Ustawienie zapisane w bazie zaszyfrowane kluczami Data Protection: cel ochrony, nazwa w Ustawieniach i ostrzeżenie przy kopii zapasowej.</summary>
internal sealed record ProtectedSetting(string Key, string Purpose, string Name, string UnreadableInBackup);

/// <summary>
/// Sekrety serwera zaszyfrowane kluczami Data Protection: ustawienia (hasło SMTP, klucze Alpha Vantage i Eulerpool, sekret do kluczy użytkowników) - odpowiedzi bliskich do czerwonej teczki
/// mają swój cel w <see cref="RedFolderAlertService"/>. Wspólne dla kopii zapasowej (eksport odszyfrowanych, import zaszyfrowanych kluczami nowej
/// instalacji) i sejfu kluczy (sprawdzanie czytelności, ponowne szyfrowanie po wymianie kluczy).
/// </summary>
internal static class ProtectedSecrets
{
    public static IReadOnlyList<ProtectedSetting> Settings { get; } =
    [
        new(SettingKeys.SmtpPassword, MailService.PasswordPurpose, "Hasło poczty wychodzącej (SMTP)",
            "Hasła do poczty wychodzącej nie da się odczytać - po przywróceniu w innej instalacji trzeba je wpisać ponownie."),
        new(SettingKeys.AlphaVantageApiKey, SettingsService.AlphaVantagePurpose, "Klucz Alpha Vantage",
            "Klucza Alpha Vantage nie da się odczytać - po przywróceniu w innej instalacji trzeba go wpisać ponownie."),
        new(SettingKeys.EulerpoolApiKey, SettingsService.EulerpoolPurpose, "Klucz Eulerpool",
            "Klucza Eulerpool nie da się odczytać - po przywróceniu w innej instalacji trzeba go wpisać ponownie."),
        new(SettingKeys.UserKeyPepper, UserKeyPepper.Purpose, "Sekret do kluczy użytkowników",
            "Sekretu do kluczy użytkowników nie da się odczytać - po przywróceniu zaszyfrowane dane otworzą się tylko kodami odzyskiwania użytkowników."),
        new(SettingKeys.ServerDataKey, ServerDataKey.Purpose, "Klucz serwera do adresów e-mail i nazw",
            "Klucza serwera do adresów e-mail i nazw nie da się odczytać - po przywróceniu trzeba je będzie wpisać ponownie w profilach."),
    ];

    public static ProtectedSetting? Find(string key) => Settings.FirstOrDefault(s => s.Key == key);

    /// <summary>Odszyfrowane ustawienie; null - nieczytelne (np. utracone klucze). Klucz Alpha Vantage z wersji sprzed szyfrowania bywa jeszcze jawny.</summary>
    public static string? Read(ISecretProtector protector, ProtectedSetting setting, string stored) =>
        setting.Key == SettingKeys.AlphaVantageApiKey ? SettingsService.ReadAlphaVantageKey(protector, stored) : protector.Unprotect(setting.Purpose, stored);
}
