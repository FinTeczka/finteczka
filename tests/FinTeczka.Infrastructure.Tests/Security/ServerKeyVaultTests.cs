using System.Security.Cryptography;
using System.Text;
using FinTeczka.Infrastructure.Security;

namespace FinTeczka.Infrastructure.Tests.Security;

/// <summary>Sejf kluczy serwera na prawdziwych plikach w katalogu tymczasowym (plik klucza z hosta, vault.json).</summary>
public sealed class ServerKeyVaultTests : IDisposable
{
    private const string RecoveryPassword = "dwa słowa i jeszcze trzy";
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "finteczka-sejf-" + Guid.NewGuid().ToString("N"));

    public ServerKeyVaultTests() => Directory.CreateDirectory(_directory);

    private string Keys => Path.Combine(_directory, "keys");

    private string VaultFile => Path.Combine(Keys, ServerKeyVault.FileName);

    /// <summary>Nowy plik klucza z hosta - jak openssl rand -out … 32.</summary>
    private string HostKey(string name)
    {
        var path = Path.Combine(_directory, name);
        File.WriteAllBytes(path, RandomNumberGenerator.GetBytes(32));
        return path;
    }

    private ServerKeyVault Open(string hostKey) => ServerKeyVault.Open(Keys, hostKey, TimeProvider.System);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void Host_key_file_opens_the_vault_again_after_restart_and_the_vault_file_holds_only_wrapped_keys()
    {
        var host = HostKey("host.key");
        var blob = Open(host).Encrypt("<key>tajny klucz</key>"u8);

        var restarted = Open(host);

        Assert.Equal("<key>tajny klucz</key>", Encoding.UTF8.GetString(restarted.Decrypt(blob)));
        Assert.Equal((true, 1, 0, false), (restarted.GetStatus().Enabled, restarted.GetStatus().Generations, restarted.GetStatus().LockedGenerations,
            restarted.GetStatus().RecoveryPasswordSet));
        Assert.DoesNotContain("tajny", File.ReadAllText(VaultFile));
        blob[^1] ^= 1; // zmieniony szyfrogram nie przechodzi weryfikacji
        Assert.Throws<CryptographicException>(() => restarted.Decrypt(blob));
        Assert.False(ServerKeyVault.Disabled.GetStatus().Enabled);
        Assert.Throws<InvalidOperationException>(() => ServerKeyVault.Disabled.Encrypt("x"u8));
    }

    [Fact]
    public void New_host_key_file_locks_earlier_keys_until_the_recovery_password_opens_them_for_good()
    {
        var vault = Open(HostKey("stary.key"));
        var before = vault.Encrypt("przed awarią"u8);
        vault.SetRecoveryPassword(RecoveryPassword);

        // Awaria Proxmoxa: kontener odtworzony z kopii (vault.json w niej jest), ale plik z hosta przepadł - na nowym hoście jest nowy.
        var newHost = HostKey("nowy.key");
        var restored = Open(newHost);
        Assert.Equal((2, 1), (restored.GetStatus().Generations, restored.GetStatus().LockedGenerations));
        Assert.Throws<CryptographicException>(() => restored.Decrypt(before));
        Assert.False(restored.CanDecrypt(before)); // Data Protection nie widzi takich kluczy do czasu otwarcia sejfu
        var after = restored.Encrypt("po awarii"u8); // aplikacja działa od razu - nowe klucze szyfruje nowy klucz sejfu
        Assert.True(restored.CanDecrypt(after));
        Assert.Equal("po awarii", Encoding.UTF8.GetString(restored.Decrypt(after)));

        Assert.Equal(0, restored.Unlock("złe hasło"));
        Assert.Equal(1, restored.Unlock(RecoveryPassword));
        Assert.True(restored.CanDecrypt(before));
        Assert.Equal("przed awarią", Encoding.UTF8.GetString(restored.Decrypt(before)));

        // Kolejny start z nowym plikiem otwiera wszystko sam, a hasło odzyskiwania obejmuje już także klucz utworzony po awarii.
        var next = Open(newHost);
        Assert.Equal((0, true), (next.GetStatus().LockedGenerations, next.GetStatus().RecoveryPasswordSet));
        Assert.Equal("przed awarią", Encoding.UTF8.GetString(next.Decrypt(before)));
        Assert.Equal("po awarii", Encoding.UTF8.GetString(next.Decrypt(after)));
        Assert.Equal(2, Open(HostKey("trzeci.key")).Unlock(RecoveryPassword));
    }

    [Fact]
    public void Recovery_password_can_be_checked_and_changed_without_locking_out_keys_still_waiting_for_the_old_one()
    {
        var vault = Open(HostKey("a.key"));
        Assert.False(vault.CheckRecoveryPassword(RecoveryPassword)); // jeszcze nieustawione
        vault.SetRecoveryPassword(RecoveryPassword);
        Assert.True(vault.CheckRecoveryPassword(RecoveryPassword));
        Assert.False(vault.CheckRecoveryPassword("inne hasło odzyskiwania"));

        // Po zmianie pliku z hosta administrator ustawia nowe hasło, zanim otworzy sejf - zamknięty klucz nadal otwiera dotychczasowe.
        var restored = Open(HostKey("b.key"));
        restored.SetRecoveryPassword("nowe hasło odzyskiwania");
        Assert.Equal(1, restored.Unlock(RecoveryPassword));
        Assert.Equal(0, restored.GetStatus().LockedGenerations);
    }

    /// <summary>Plik klucza Data Protection z kluczem zaszyfrowanym kluczem sejfu - jak zapisuje go VaultXmlEncryptor.</summary>
    private string KeyFile(ServerKeyVault vault, string name)
    {
        var path = Path.Combine(Keys, $"key-{name}.xml");
        File.WriteAllText(path, $"<key id=\"{name}\"><descriptor><encryptedSecret><encryptedKey xmlns=\"{ServerKeyVault.KeyXmlNamespace}\">"
                                + $"<value>{Convert.ToBase64String(vault.Encrypt("<masterKey>sekret</masterKey>"u8))}</value></encryptedKey></encryptedSecret></descriptor></key>");
        return path;
    }

    [Fact]
    public void Discarding_locked_keys_removes_them_with_their_key_files_and_keeps_everything_the_current_host_key_opens()
    {
        var oldVault = Open(HostKey("stary.key"));
        var lost = KeyFile(oldVault, "stary");
        var plain = Path.Combine(Keys, "key-jawny.xml");
        File.WriteAllText(plain, "<key id=\"jawny\"><descriptor><masterKey>jawny</masterKey></descriptor></key>");

        // Nowy Proxmox z nowym plikiem klucza, bez hasła odzyskiwania: wcześniejszy klucz sejfu jest zamknięty, nowe klucze szyfruje nowy.
        var vault = Open(HostKey("nowy.key"));
        var current = KeyFile(vault, "nowy");
        Assert.Equal((2, 1), (vault.GetStatus().Generations, vault.GetStatus().LockedGenerations));
        Assert.Throws<InvalidOperationException>(() => vault.RemoveUnreadableKeyFiles()); // zamknięte, ale jeszcze nieporzucone - nic nie znika
        Assert.True(File.Exists(lost));

        Assert.Equal(1, vault.DiscardLocked());
        Assert.Equal(1, vault.RemoveUnreadableKeyFiles());

        Assert.Equal((false, true, true), (File.Exists(lost), File.Exists(current), File.Exists(plain)));
        Assert.Equal((1, 0), (vault.GetStatus().Generations, vault.GetStatus().LockedGenerations));
        Assert.Equal(0, vault.DiscardLocked());
        var restarted = Open(Path.Combine(_directory, "nowy.key")); // porzucenie zapisane w vault.json - po restarcie nic nie wraca
        Assert.Equal((1, 0), (restarted.GetStatus().Generations, restarted.GetStatus().LockedGenerations));
    }

    [Fact]
    public void Missing_or_too_short_host_key_and_a_damaged_vault_file_stop_the_start_without_overwriting_anything()
    {
        var missing = Assert.Throws<InvalidOperationException>(() => Open(Path.Combine(_directory, "brak.key")));
        Assert.Contains("nie można odczytać pliku klucza z hosta", missing.Message);
        var tooShort = Path.Combine(_directory, "krotki.key");
        File.WriteAllBytes(tooShort, new byte[16]);
        Assert.Contains("co najmniej 32", Assert.Throws<InvalidOperationException>(() => Open(tooShort)).Message);

        var host = HostKey("host.key");
        Open(host);
        File.WriteAllText(VaultFile, "{ uszkodzony");
        Assert.Contains("uszkodzony", Assert.Throws<InvalidOperationException>(() => Open(host)).Message);
        Assert.Equal("{ uszkodzony", File.ReadAllText(VaultFile)); // zawinięcia mogą być jeszcze potrzebne - bez nadpisania
    }
}
