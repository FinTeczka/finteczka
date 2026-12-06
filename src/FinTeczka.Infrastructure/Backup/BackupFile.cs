using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Serialization;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Common;

namespace FinTeczka.Infrastructure.Backup;

/// <summary>
/// Plik kopii: archiwum ZIP z plikami XML (manifest.xml + plik na tabelę) zaszyfrowane AES-256-GCM w porcjach po 1 MiB.
/// Klucz z hasła: PBKDF2-HMAC-SHA256 (600 000 iteracji, sól 16 B), z niego HKDF wyprowadza klucz szyfrowania i weryfikator hasła.
/// <para>
/// Nagłówek: „FTKOPIA” | wersja (1 B) | iteracje (4 B) | sól (16 B) | przedrostek nonce (7 B) | rozmiar porcji (4 B) | weryfikator (32 B).
/// Porcja: szyfrogram + znacznik (16 B); nonce = przedrostek | numer porcji (4 B) | znacznik ostatniej porcji (1 B); nagłówek jako dane
/// uwierzytelniane. Zmiana nagłówka, kolejności porcji albo ucięcie pliku kończy się błędem odczytu.
/// </para>
/// </summary>
public sealed class BackupFile : IBackupFile
{
    private const int Version = 1;
    private const int Iterations = 600_000;
    private const int ChunkSize = 1024 * 1024;
    private const int TagSize = 16;
    private const string ManifestEntry = "manifest.xml";
    private static readonly byte[] Magic = "FTKOPIA"u8.ToArray();
    private static readonly int HeaderSize = Magic.Length + 1 + 4 + 16 + 7 + 4 + 32;
    private static readonly XmlSerializer ManifestSerializer = new(typeof(BackupManifest));

    public int FormatVersion => Version;

    public async Task WriteAsync(BackupSnapshot snapshot, BackupManifest manifest, string password, Stream output, CancellationToken ct = default)
    {
        manifest.Counts = BackupCollections.Stored.Select(c => new BackupCount { Name = c.Name, Count = c.Count(snapshot) }).ToList();

        using var plain = new MemoryStream();
        using (var zip = new ZipArchive(plain, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(zip, ManifestEntry, s => ManifestSerializer.Serialize(s, manifest));
            foreach (var collection in BackupCollections.All)
            {
                ct.ThrowIfCancellationRequested();
                WriteEntry(zip, collection.Name + ".xml", s => collection.Serialize(snapshot, s));
            }
        }

        await EncryptAsync(plain.GetBuffer().AsMemory(0, (int)plain.Length), password, output, ct);
    }

    public async Task<BackupManifest> ReadManifestAsync(Stream input, string password, CancellationToken ct = default)
    {
        using var plain = await DecryptAsync(input, password, ct);
        using var zip = OpenZip(plain);
        return ReadManifest(zip);
    }

    public async Task<(BackupManifest Manifest, BackupSnapshot Snapshot)> ReadAsync(Stream input, string password, CancellationToken ct = default)
    {
        using var plain = await DecryptAsync(input, password, ct);
        using var zip = OpenZip(plain);
        var manifest = ReadManifest(zip);
        var snapshot = new BackupSnapshot();
        foreach (var collection in BackupCollections.All)
        {
            ct.ThrowIfCancellationRequested();
            // Brak pliku tabeli (kopia ze starszej wersji, w której tej tabeli jeszcze nie było) - tabela zostaje pusta.
            if (zip.GetEntry(collection.Name + ".xml") is { } entry)
            {
                using var stream = entry.Open();
                try
                {
                    collection.Deserialize(snapshot, stream);
                }
                catch (InvalidOperationException ex)
                {
                    throw new DomainException($"Plik kopii jest uszkodzony (tabela {collection.Name}): {ex.InnerException?.Message ?? ex.Message}");
                }
            }
        }

        return (manifest, snapshot);
    }

    private static void WriteEntry(ZipArchive zip, string name, Action<Stream> write)
    {
        using var stream = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
        write(stream);
    }

    private static ZipArchive OpenZip(Stream plain)
    {
        try
        {
            return new ZipArchive(plain, ZipArchiveMode.Read);
        }
        catch (InvalidDataException)
        {
            throw new DomainException("Plik kopii jest uszkodzony.");
        }
    }

    private static BackupManifest ReadManifest(ZipArchive zip)
    {
        var entry = zip.GetEntry(ManifestEntry) ?? throw new DomainException("Plik kopii jest uszkodzony - brak opisu kopii.");
        using var stream = entry.Open();
        using var reader = BackupCollections.SafeReader(stream);
        BackupManifest? manifest;
        try
        {
            manifest = (BackupManifest?)ManifestSerializer.Deserialize(reader);
        }
        catch (InvalidOperationException)
        {
            manifest = null;
        }

        if (manifest is null)
        {
            throw new DomainException("Plik kopii jest uszkodzony - brak opisu kopii.");
        }

        if (manifest.FormatVersion > Version)
        {
            throw new DomainException("Kopia jest w nowszym formacie niż obsługuje ta wersja aplikacji - zaktualizuj aplikację.");
        }

        return manifest;
    }

    // ------------------------------------------------------------------ szyfrowanie

    private static async Task EncryptAsync(ReadOnlyMemory<byte> plain, string password, Stream output, CancellationToken ct)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var noncePrefix = RandomNumberGenerator.GetBytes(7);
        var (key, verifier) = DeriveKeys(password, salt, Iterations);

        var header = new byte[HeaderSize];
        var span = header.AsSpan();
        Magic.CopyTo(span);
        var offset = Magic.Length;
        span[offset++] = Version;
        BinaryPrimitives.WriteInt32LittleEndian(span[offset..], Iterations);
        offset += 4;
        salt.CopyTo(span[offset..]);
        offset += salt.Length;
        noncePrefix.CopyTo(span[offset..]);
        offset += noncePrefix.Length;
        BinaryPrimitives.WriteInt32LittleEndian(span[offset..], ChunkSize);
        offset += 4;
        verifier.CopyTo(span[offset..]);
        await output.WriteAsync(header, ct);

        using var aes = new AesGcm(key, TagSize);
        var buffer = new byte[ChunkSize + TagSize];
        var index = 0;
        var position = 0;
        do
        {
            var length = Math.Min(ChunkSize, plain.Length - position);
            var last = position + length >= plain.Length;
            aes.Encrypt(Nonce(noncePrefix, index, last), plain.Span.Slice(position, length), buffer.AsSpan(0, length),
                buffer.AsSpan(length, TagSize), header);
            await output.WriteAsync(buffer.AsMemory(0, length + TagSize), ct);
            position += length;
            index++;
        }
        while (position < plain.Length);

        CryptographicOperations.ZeroMemory(key);
    }

    private static async Task<MemoryStream> DecryptAsync(Stream input, string password, CancellationToken ct)
    {
        var header = new byte[HeaderSize];
        if (await ReadFullAsync(input, header, ct) < HeaderSize || !header.AsSpan(0, Magic.Length).SequenceEqual(Magic))
        {
            throw new DomainException("To nie jest plik kopii FinTeczki.");
        }

        var offset = Magic.Length;
        if (header[offset++] > Version)
        {
            throw new DomainException("Kopia jest w nowszym formacie niż obsługuje ta wersja aplikacji - zaktualizuj aplikację.");
        }

        var iterations = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(offset));
        offset += 4;
        var salt = header.AsSpan(offset, 16).ToArray();
        offset += 16;
        var noncePrefix = header.AsSpan(offset, 7).ToArray();
        offset += 7;
        var chunkSize = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(offset));
        offset += 4;
        var expectedVerifier = header.AsSpan(offset, 32).ToArray();
        if (iterations is < 100_000 or > 10_000_000 || chunkSize is < 1024 or > 64 * 1024 * 1024)
        {
            throw new DomainException("Plik kopii jest uszkodzony.");
        }

        var (key, verifier) = DeriveKeys(password ?? string.Empty, salt, iterations);
        if (!CryptographicOperations.FixedTimeEquals(verifier, expectedVerifier))
        {
            throw new DomainException("Nieprawidłowe hasło do kopii.");
        }

        var plain = new MemoryStream();
        try
        {
            using var aes = new AesGcm(key, TagSize);
            var current = new byte[chunkSize + TagSize];
            var next = new byte[chunkSize + TagSize];
            var currentLength = await ReadFullAsync(input, current, ct);
            var output = new byte[chunkSize];
            for (var index = 0; ; index++)
            {
                var nextLength = currentLength == current.Length ? await ReadFullAsync(input, next, ct) : 0;
                var last = nextLength == 0;
                if (currentLength < TagSize || (!last && currentLength != current.Length))
                {
                    throw new DomainException("Plik kopii jest uszkodzony albo niekompletny.");
                }

                var length = currentLength - TagSize;
                try
                {
                    aes.Decrypt(Nonce(noncePrefix, index, last), current.AsSpan(0, length), current.AsSpan(length, TagSize), output.AsSpan(0, length), header);
                }
                catch (AuthenticationTagMismatchException)
                {
                    throw new DomainException("Plik kopii jest uszkodzony albo niekompletny.");
                }

                await plain.WriteAsync(output.AsMemory(0, length), ct);
                if (last)
                {
                    break;
                }

                (current, next) = (next, current);
                currentLength = nextLength;
            }
        }
        catch
        {
            await plain.DisposeAsync();
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }

        plain.Position = 0;
        return plain;
    }

    private static (byte[] Key, byte[] Verifier) DeriveKeys(string password, byte[] salt, int iterations)
    {
        var master = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password.Normalize(NormalizationForm.FormC)), salt, iterations, HashAlgorithmName.SHA256, 32);
        var key = HKDF.Expand(HashAlgorithmName.SHA256, master, 32, "finteczka-kopia-szyfrowanie"u8.ToArray());
        var verifier = HKDF.Expand(HashAlgorithmName.SHA256, master, 32, "finteczka-kopia-weryfikator"u8.ToArray());
        CryptographicOperations.ZeroMemory(master);
        return (key, verifier);
    }

    private static byte[] Nonce(byte[] prefix, int index, bool last)
    {
        var nonce = new byte[12];
        prefix.CopyTo(nonce, 0);
        BinaryPrimitives.WriteInt32BigEndian(nonce.AsSpan(7), index);
        nonce[11] = last ? (byte)1 : (byte)0;
        return nonce;
    }

    private static async Task<int> ReadFullAsync(Stream input, byte[] buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await input.ReadAsync(buffer.AsMemory(total), ct);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }
}
