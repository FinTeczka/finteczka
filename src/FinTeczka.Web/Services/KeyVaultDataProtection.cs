using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Services;
using FinTeczka.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;

namespace FinTeczka.Web.Services;

/// <summary>
/// Szyfrowanie pęku kluczy ASP.NET Data Protection kluczem sejfu (<see cref="ServerKeyVault"/>): plik klucza zawiera zamiast jawnego klucza
/// szyfrogram, który odczyta tylko instalacja z plikiem klucza z hosta albo po otwarciu sejfu hasłem odzyskiwania.
/// </summary>
public sealed class VaultXmlEncryptor(ServerKeyVault vault) : IXmlEncryptor
{
    internal static readonly XNamespace Ns = ServerKeyVault.KeyXmlNamespace;

    public EncryptedXmlInfo Encrypt(XElement plaintextElement)
    {
        var plaintext = Encoding.UTF8.GetBytes(plaintextElement.ToString(SaveOptions.DisableFormatting));
        var element = new XElement(Ns + "encryptedKey",
            new XComment(" Klucz zaszyfrowany kluczem sejfu FinTeczka - otwiera go plik klucza z hosta albo hasło odzyskiwania. "),
            new XElement(Ns + "value", Convert.ToBase64String(vault.Encrypt(plaintext))));
        return new EncryptedXmlInfo(element, typeof(VaultXmlDecryptor));
    }
}

/// <summary>Odszyfrowanie klucza zapisanego przez <see cref="VaultXmlEncryptor"/> - Data Protection tworzy je z kontenera usług.</summary>
public sealed class VaultXmlDecryptor(IServiceProvider services) : IXmlDecryptor
{
    public XElement Decrypt(XElement encryptedElement)
    {
        var value = encryptedElement.Element(VaultXmlEncryptor.Ns + "value")?.Value
                    ?? throw new CryptographicException("Sejf kluczy: w pliku klucza brakuje zaszyfrowanej wartości.");
        return XElement.Parse(Encoding.UTF8.GetString(services.GetRequiredService<ServerKeyVault>().Decrypt(Convert.FromBase64String(value))));
    }
}

/// <summary>
/// Pęk kluczy w katalogu danych bez kluczy zaszyfrowanych zamkniętym kluczem sejfu (po zmianie pliku z hosta, do czasu otwarcia hasłem
/// odzyskiwania): Data Protection ich nie widzi, więc nie próbuje ich raz po raz odszyfrować (dziennik bez serii błędów) i używa nowych kluczy.
/// Po otwarciu sejfu odświeżony pęk zawiera je znowu.
/// </summary>
public sealed class VaultKeyRepository(IXmlRepository inner, ServerKeyVault vault) : IXmlRepository
{
    public IReadOnlyCollection<XElement> GetAllElements() => inner.GetAllElements().Where(e => !IsLocked(e)).ToList();

    public void StoreElement(XElement element, string friendlyName) => inner.StoreElement(element, friendlyName);

    private bool IsLocked(XElement element)
    {
        if (element.Descendants(VaultXmlEncryptor.Ns + "value").FirstOrDefault()?.Value is not { } value)
        {
            return false; // klucz jawny sprzed sejfu albo wpis unieważnienia - bez zmian
        }

        try
        {
            return !vault.CanDecrypt(Convert.FromBase64String(value));
        }
        catch (FormatException)
        {
            return false; // uszkodzony wpis - niech Data Protection zgłosi go jak dotąd
        }
    }
}

/// <summary>
/// Po otwarciu sejfu hasłem odzyskiwania: nowy klucz Data Protection unieważnia zapamiętany pęk kluczy - przy kolejnym użyciu wczytuje się
/// od nowa, już z odszyfrowanymi wcześniejszymi kluczami (sekrety zapisane przed zmianą pliku z hosta znów są czytelne, bez restartu).
/// </summary>
public sealed class DataProtectionKeyRingRefresher(IKeyManager keys, TimeProvider time, ServerKeyVault vault) : IKeyRingRefresher
{
    public void Refresh()
    {
        var now = time.GetUtcNow();
        keys.CreateNewKey(now, now.AddDays(90));
    }

    public int RemoveUnreadableKeys() => vault.Enabled ? vault.RemoveUnreadableKeyFiles() : 0;
}

/// <summary>
/// Krok startu aplikacji (po migracji bazy). Z włączonym sejfem klucze Data Protection zapisane wcześniej jawnie zastępuje nowy, zaszyfrowany klucz:
/// sekrety są nim szyfrowane ponownie, a jawne pliki kasowane - jednorazowo wszyscy zostają wylogowani. Zawsze sprawdza, czy sekrety dają się
/// odczytać: nieczytelne (utracone klucze, sejf zamknięty po zmianie pliku z hosta) trafiają do dziennika, a w Ustawieniach widać ostrzeżenie.
/// </summary>
public static class KeyVaultStartup
{
    public static async Task RunAsync(IServiceProvider services, string keysDirectory, ILogger logger)
    {
        using var scope = services.CreateScope();
        var secrets = scope.ServiceProvider.GetRequiredService<ServerSecretsService>();
        if (await secrets.ProtectPlainAlphaVantageKeyAsync())
        {
            logger.LogInformation("Zaszyfrowano klucz Alpha Vantage zapisany jawnie przez poprzednią wersję");
        }

        var status = secrets.GetStatus();
        if (status.Enabled && PlainKeyFiles(keysDirectory) is { Count: > 0 } plain)
        {
            var now = DateTimeOffset.UtcNow;
            services.GetRequiredService<IKeyManager>().CreateNewKey(now, now.AddDays(90)); // już zaszyfrowany i od razu domyślny
            var reprotected = await secrets.ReprotectAllAsync();
            foreach (var file in plain)
            {
                File.Delete(file);
            }

            // Pęk kluczy wczytany do ponownego szyfrowania ma jawne klucze w pamięci - bez odświeżenia ciasteczka logowania podpisane nimi
            // działałyby dalej do restartu albo dobowego odświeżenia pęku (a jawny klucz bywa jeszcze w starych kopiach danych).
            services.GetRequiredService<IKeyRingRefresher>().Refresh();

            logger.LogWarning("Sejf kluczy: {Keys} jawnych kluczy Data Protection zastąpił nowy, zaszyfrowany klucz, a {Secrets} sekretów zaszyfrowano nim "
                              + "ponownie - wszyscy zostali jednorazowo wylogowani", plain.Count, reprotected);
        }

        var health = await secrets.CheckAsync();
        if (!health.AllReadable)
        {
            logger.LogWarning("Część sekretów jest nieczytelna: {Settings}{Answers}{EmergencyKeys} - szczegóły i co zrobić w Ustawieniach",
                string.Join(", ", health.Settings.Where(s => s.State == SecretState.Unreadable).Select(s => s.Name)),
                health.UnreadableAnswers.Count > 0 ? $" odpowiedzi bliskich: {string.Join(", ", health.UnreadableAnswers)}" : string.Empty,
                health.UnreadableEmergencyKeys > 0 ? $" klucze awaryjne użytkowników: {health.UnreadableEmergencyKeys}" : string.Empty);
        }

        if (status.LockedGenerations > 0)
        {
            logger.LogWarning("Sejf kluczy: {Locked} kluczy jest zamkniętych - zmienił się plik klucza z hosta; otwórz je hasłem odzyskiwania w Ustawieniach",
                status.LockedGenerations);
        }
        else if (status.Enabled && !status.RecoveryPasswordSet)
        {
            logger.LogWarning("Sejf kluczy: brak hasła odzyskiwania - po awarii hosta sekrety przepadną; ustaw je w Ustawieniach");
        }
    }

    /// <summary>Pliki kluczy z jawnym kluczem (element masterKey) - zapisane przed włączeniem sejfu.</summary>
    internal static List<string> PlainKeyFiles(string keysDirectory) =>
        Directory.Exists(keysDirectory) ? Directory.GetFiles(keysDirectory, "key-*.xml").Where(IsPlain).ToList() : [];

    private static bool IsPlain(string file)
    {
        try
        {
            return XDocument.Load(file).Descendants().Any(e => e.Name.LocalName == "masterKey");
        }
        catch (XmlException)
        {
            return false;
        }
    }
}
