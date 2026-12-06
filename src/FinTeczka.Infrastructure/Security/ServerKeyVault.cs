using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Security;

namespace FinTeczka.Infrastructure.Security;

/// <summary>
/// Sejf kluczy serwera (docs/szyfrowanie-danych.md, załącznik A): losowy klucz sejfu szyfruje pęk kluczy ASP.NET Data Protection, a sam leży
/// w pliku <see cref="FileName"/> obok nich tylko w dwóch zawinięciach - kluczem z pliku na hoście (zwykły start bez pytań) i hasłem
/// odzyskiwania (odtworzenie po awarii hosta). Kopia kontenera, katalogu danych czy bazy nie wystarcza do odczytu sekretów: brakuje w niej
/// pliku z hosta i hasła. Po zmianie pliku z hosta (np. nowy Proxmox) wcześniejsze klucze sejfu są zamknięte, nowe klucze Data Protection
/// szyfruje kolejny klucz sejfu (generacja), a stare otwiera hasło odzyskiwania - wtedy dostają zawinięcie nowym plikiem z hosta.
/// Algorytmy wbudowane w .NET: AES-256-GCM, HKDF-SHA256 (klucz z pliku), PBKDF2-HMAC-SHA256 600 000 iteracji (hasło, zalecenie OWASP).
/// </summary>
public sealed class ServerKeyVault : IServerKeyVault
{
    public const string FileName = "vault.json";

    /// <summary>Przestrzeń nazw elementu z kluczem Data Protection zaszyfrowanym kluczem sejfu (<c>value</c> - szyfrogram z <see cref="Encrypt"/>).</summary>
    public const string KeyXmlNamespace = "https://finteczka.local/key-vault";

    /// <summary>Najmniejszy plik klucza z hosta - 32 losowe bajty (openssl rand -out … 32).</summary>
    public const int MinHostKeyBytes = 32;

    public const int RecoveryIterations = 600_000;

    private const int KeyBytes = Aead.KeyBytes, SaltBytes = 16;
    private const byte BlobVersion = 1;
    private const int BlobHeader = 1 + 16; // wersja + identyfikator klucza sejfu

    private static readonly byte[] HostInfo = "FinTeczka key vault host wrap v1"u8.ToArray();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string? _path;
    private readonly string? _hostKeyFile;
    private readonly byte[]? _hostKey;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, byte[]> _open = [];
    private VaultFile _file = new();

    private ServerKeyVault(string? path, string? hostKeyFile, byte[]? hostKey, TimeProvider time) =>
        (_path, _hostKeyFile, _hostKey, _time) = (path, hostKeyFile, hostKey, time);

    /// <summary>Sejf wyłączony (bez pliku klucza z hosta) - klucze Data Protection jak dotąd, jawnie w katalogu kluczy.</summary>
    public static ServerKeyVault Disabled { get; } = new(null, null, null, TimeProvider.System);

    public bool Enabled => _hostKey is not null;

    /// <summary>
    /// Otwiera sejf w katalogu kluczy: pierwszy start tworzy klucz sejfu, kolejne odwijają go kluczem z hosta. Brak albo nieczytelny plik z hosta
    /// i uszkodzony plik sejfu zatrzymują start (<see cref="InvalidOperationException"/>) - aplikacja nie rusza z niejasnym stanem kluczy
    /// ani nie nadpisuje zawinięć, które mogą być jeszcze potrzebne.
    /// </summary>
    public static ServerKeyVault Open(string keysDirectory, string hostKeyFile, TimeProvider time)
    {
        byte[] hostKey;
        try
        {
            hostKey = File.ReadAllBytes(hostKeyFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"Sejf kluczy: nie można odczytać pliku klucza z hosta {hostKeyFile} ({ex.Message}). Sprawdź punkt "
                                                + "montowania w kontenerze i właściciela pliku na hoście - instrukcja w README.", ex);
        }

        if (hostKey.Length < MinHostKeyBytes)
        {
            throw new InvalidOperationException($"Sejf kluczy: plik klucza z hosta {hostKeyFile} ma {hostKey.Length} B, a potrzeba co najmniej "
                                                + $"{MinHostKeyBytes} losowych bajtów (np. openssl rand -out {hostKeyFile} 32).");
        }

        Directory.CreateDirectory(keysDirectory);
        var vault = new ServerKeyVault(Path.Combine(keysDirectory, FileName), hostKeyFile, hostKey, time);
        vault.Load();
        return vault;
    }

    public ServerKeyVaultStatus GetStatus()
    {
        if (!Enabled)
        {
            return ServerKeyVaultStatus.Disabled;
        }

        lock (_gate)
        {
            return new ServerKeyVaultStatus(true, _hostKeyFile, _file.Generations.Count, _file.Generations.Count(g => !_open.ContainsKey(g.Id)),
                Current.Recovery?.SetUtc);
        }
    }

    /// <summary>Szyfruje bieżącym kluczem sejfu: wersja | identyfikator klucza | nonce | tag | szyfrogram (nagłówek uwierzytelniony).</summary>
    public byte[] Encrypt(ReadOnlySpan<byte> plaintext)
    {
        EnsureEnabled();
        lock (_gate)
        {
            var generation = Current;
            var blob = new byte[BlobHeader + Aead.Overhead + plaintext.Length];
            blob[0] = BlobVersion;
            generation.Id.TryWriteBytes(blob.AsSpan(1, 16));
            Seal(_open[generation.Id], plaintext, blob.AsSpan(0, BlobHeader), blob.AsSpan(BlobHeader));
            return blob;
        }
    }

    /// <summary>Czy dane z <see cref="Encrypt"/> da się teraz odszyfrować - klucz sejfu, którym je zaszyfrowano, jest otwarty (bez odszyfrowywania).</summary>
    public bool CanDecrypt(ReadOnlySpan<byte> blob)
    {
        if (!Enabled || blob.Length < BlobHeader || blob[0] != BlobVersion)
        {
            return false;
        }

        var id = new Guid(blob.Slice(1, 16));
        lock (_gate)
        {
            return _open.ContainsKey(id);
        }
    }

    /// <summary>Odszyfrowuje dane z <see cref="Encrypt"/>; zamknięty klucz sejfu albo zmienione dane - <see cref="CryptographicException"/>.</summary>
    public byte[] Decrypt(ReadOnlySpan<byte> blob)
    {
        EnsureEnabled();
        if (blob.Length < BlobHeader + Aead.Overhead || blob[0] != BlobVersion)
        {
            throw new CryptographicException("Sejf kluczy: nieznany format zaszyfrowanego klucza.");
        }

        var id = new Guid(blob.Slice(1, 16));
        byte[]? key;
        lock (_gate)
        {
            _open.TryGetValue(id, out key);
        }

        if (key is null)
        {
            throw new CryptographicException($"Sejf kluczy: klucz {id} jest zamknięty (zmienił się plik klucza z hosta) - otwórz go hasłem odzyskiwania w Ustawieniach.");
        }

        return TryOpen(key, blob[BlobHeader..], blob[..BlobHeader], out var plaintext)
            ? plaintext
            : throw new CryptographicException("Sejf kluczy: zaszyfrowany klucz jest uszkodzony.");
    }

    public bool CheckRecoveryPassword(string password)
    {
        EnsureEnabled();
        List<Generation> withRecovery;
        lock (_gate)
        {
            withRecovery = _file.Generations.Where(g => g.Recovery is not null).ToList();
        }

        var derived = new Dictionary<string, byte[]>();
        return withRecovery.Any(g => TryUnwrapRecovery(g, password, derived, out _));
    }

    public void SetRecoveryPassword(string password)
    {
        EnsureEnabled();
        lock (_gate)
        {
            // Klucze zamknięte zostają ze starym zawinięciem - otworzy je dotychczasowe hasło.
            foreach (var generation in _file.Generations.Where(g => _open.ContainsKey(g.Id)))
            {
                generation.Recovery = WrapRecovery(generation.Id, _open[generation.Id], password);
            }

            Save();
        }
    }

    public int Unlock(string password)
    {
        EnsureEnabled();
        List<Generation> locked;
        lock (_gate)
        {
            locked = _file.Generations.Where(g => !_open.ContainsKey(g.Id) && g.Recovery is not null).ToList();
        }

        // Wyprowadzenie klucza z hasła trwa (600 tys. iteracji) - poza blokadą; ta sama sól tylko raz.
        var derived = new Dictionary<string, byte[]>();
        var opened = new List<(Generation Generation, byte[] Key)>();
        foreach (var generation in locked)
        {
            if (TryUnwrapRecovery(generation, password, derived, out var key))
            {
                opened.Add((generation, key));
            }
        }

        if (opened.Count == 0)
        {
            return 0;
        }

        lock (_gate)
        {
            foreach (var (generation, key) in opened)
            {
                _open[generation.Id] = key;
                generation.Host = WrapHost(generation.Id, key);
            }

            // Hasło jest sprawdzone - obejmuje też klucze bez zawinięcia hasłem (np. ten utworzony po zmianie pliku z hosta).
            foreach (var generation in _file.Generations.Where(g => g.Recovery is null && _open.ContainsKey(g.Id)))
            {
                generation.Recovery = WrapRecovery(generation.Id, _open[generation.Id], password);
            }

            Save();
        }

        return opened.Count;
    }

    public int DiscardLocked()
    {
        EnsureEnabled();
        lock (_gate)
        {
            // Bieżący klucz sejfu zawsze jest otwarty (Load tworzy nowy, gdy plik z hosta nie otwiera ostatniego) - zostaje.
            var discarded = _file.Generations.RemoveAll(g => !_open.ContainsKey(g.Id));
            if (discarded > 0)
            {
                Save();
            }

            return discarded;
        }
    }

    /// <summary>
    /// Usuwa z katalogu kluczy pliki kluczy Data Protection zaszyfrowane kluczem sejfu, którego już nie ma (po <see cref="DiscardLocked"/>).
    /// Klucze jawne sprzed sejfu i zaszyfrowane otwartymi kluczami zostają; przy zamkniętych, nieporzuconych kluczach odmawia - te otworzy
    /// jeszcze hasło odzyskiwania. Wynik - liczba usuniętych plików.
    /// </summary>
    public int RemoveUnreadableKeyFiles()
    {
        EnsureEnabled();
        if (GetStatus().LockedGenerations > 0)
        {
            throw new InvalidOperationException("Sejf ma zamknięte klucze, które może jeszcze otworzyć hasło odzyskiwania - najpierw trzeba je porzucić.");
        }

        var removed = 0;
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(_path)!, "key-*.xml"))
        {
            byte[] blob;
            try
            {
                blob = XDocument.Load(file).Descendants(XName.Get("value", KeyXmlNamespace)).FirstOrDefault()?.Value is { } value
                    ? Convert.FromBase64String(value)
                    : [];
            }
            catch (Exception ex) when (ex is XmlException or FormatException)
            {
                continue; // uszkodzony plik - niech Data Protection zgłosi go jak dotąd
            }

            if (blob.Length > 0 && !CanDecrypt(blob))
            {
                File.Delete(file);
                removed++;
            }
        }

        return removed;
    }

    private Generation Current => _file.Generations[^1];

    private void EnsureEnabled()
    {
        if (!Enabled)
        {
            throw new InvalidOperationException("Sejf kluczy jest wyłączony - brak pliku klucza z hosta.");
        }
    }

    private void Load()
    {
        if (File.Exists(_path))
        {
            try
            {
                _file = JsonSerializer.Deserialize<VaultFile>(File.ReadAllText(_path!), Json) ?? throw new JsonException("pusty plik");
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException($"Sejf kluczy: plik {_path} jest uszkodzony ({ex.Message}) - przywróć go z kopii kontenera; "
                                                    + "aplikacja go nie nadpisze, bo zawiera zawinięcia kluczy.", ex);
            }
        }

        foreach (var generation in _file.Generations)
        {
            if (TryOpen(HostWrapKey(generation.Id), Convert.FromBase64String(generation.Host), Aad("host", generation.Id), out var key))
            {
                _open[generation.Id] = key;
            }
        }

        if (_file.Generations.Count == 0 || !_open.ContainsKey(Current.Id))
        {
            // Pierwszy start albo zmieniony plik z hosta: nowy klucz sejfu dla nowych kluczy Data Protection; wcześniejsze czekają na hasło odzyskiwania.
            var id = Guid.NewGuid();
            var key = RandomNumberGenerator.GetBytes(KeyBytes);
            _file.Generations.Add(new Generation { Id = id, CreatedUtc = _time.GetUtcNow().UtcDateTime, Host = WrapHost(id, key) });
            _open[id] = key;
            Save();
        }
    }

    private void Save()
    {
        // Zapis przez plik tymczasowy - przerwany zapis nie zostawia uszkodzonego sejfu.
        var temporary = _path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(_file, Json));
        File.Move(temporary, _path!, overwrite: true);
    }

    private byte[] HostWrapKey(Guid id) => HKDF.DeriveKey(HashAlgorithmName.SHA256, _hostKey!, KeyBytes, id.ToByteArray(), HostInfo);

    private string WrapHost(Guid id, byte[] key)
    {
        var wrapped = new byte[Aead.Overhead + key.Length];
        Seal(HostWrapKey(id), key, Aad("host", id), wrapped);
        return Convert.ToBase64String(wrapped);
    }

    private RecoveryWrap WrapRecovery(Guid id, byte[] key, string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var wrapped = new byte[Aead.Overhead + key.Length];
        Seal(RecoveryKey(password, salt, RecoveryIterations), key, Aad("recovery", id), wrapped);
        return new RecoveryWrap
        {
            Salt = Convert.ToBase64String(salt), Iterations = RecoveryIterations, Wrapped = Convert.ToBase64String(wrapped), SetUtc = _time.GetUtcNow().UtcDateTime,
        };
    }

    private static bool TryUnwrapRecovery(Generation generation, string password, Dictionary<string, byte[]> derived, out byte[] key)
    {
        var recovery = generation.Recovery!;
        var cacheKey = $"{recovery.Salt}:{recovery.Iterations}";
        if (!derived.TryGetValue(cacheKey, out var wrapKey))
        {
            derived[cacheKey] = wrapKey = RecoveryKey(password, Convert.FromBase64String(recovery.Salt), recovery.Iterations);
        }

        return TryOpen(wrapKey, Convert.FromBase64String(recovery.Wrapped), Aad("recovery", generation.Id), out key);
    }

    private static byte[] RecoveryKey(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, KeyBytes);

    private static byte[] Aad(string purpose, Guid id) => [.. Encoding.ASCII.GetBytes(purpose), .. id.ToByteArray()];

    /// <summary>AES-256-GCM (<see cref="Aead"/>): w <paramref name="output"/> nonce | tag | szyfrogram.</summary>
    private static void Seal(byte[] key, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> aad, Span<byte> output) => Aead.Seal(key, plaintext, aad, output);

    private static bool TryOpen(byte[] key, ReadOnlySpan<byte> sealedData, ReadOnlySpan<byte> aad, out byte[] plaintext)
    {
        var opened = Aead.TryOpen(key, sealedData, aad, out var result);
        plaintext = result ?? [];
        return opened;
    }

    private sealed class VaultFile
    {
        public int Version { get; set; } = 1;
        public List<Generation> Generations { get; set; } = [];
    }

    private sealed class Generation
    {
        public Guid Id { get; set; }
        public DateTime CreatedUtc { get; set; }
        /// <summary>Klucz sejfu zawinięty kluczem z pliku na hoście (Base64: nonce | tag | szyfrogram).</summary>
        public string Host { get; set; } = string.Empty;
        public RecoveryWrap? Recovery { get; set; }
    }

    private sealed class RecoveryWrap
    {
        public string Salt { get; set; } = string.Empty;
        public int Iterations { get; set; }
        public string Wrapped { get; set; } = string.Empty;
        public DateTime SetUtc { get; set; }
    }
}
