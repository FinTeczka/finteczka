using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace FinTeczka.Infrastructure.Reports.Pdf;

/// <summary>
/// Szyfrowanie PDF hasłem: standardowy mechanizm w wersji 5, rewizji 6 - AES-256 (ISO 32000-2:2020, 7.6.4.3.3 i 7.6.4.4.7-11, w Acrobacie
/// od wersji X jako rozszerzenie ADBE poziomu 8). Losowy 32-bajtowy klucz pliku szyfruje napisy i strumienie (AES-256-CBC, losowy wektor IV
/// na początku danych, dopełnienie PKCS#7); pola /U, /UE, /O, /OE i /Perms pozwalają odtworzyć klucz z hasła użytkownika albo właściciela.
/// </summary>
internal sealed class PdfAes256Encryption
{
    /// <summary>Wszystkie uprawnienia (drukowanie, kopiowanie, zmiany) - bity 1-2 zerowe, reszta jak wymaga rewizja 6 (Tabela 22).</summary>
    private const int AllPermissions = -4;

    private readonly byte[] fileKey;
    private readonly byte[] user, userKey, owner, ownerKey, perms;

    private PdfAes256Encryption(string userPassword, string ownerPassword)
    {
        fileKey = RandomNumberGenerator.GetBytes(32);
        var userBytes = PreparePassword(userPassword);
        var ownerBytes = PreparePassword(ownerPassword);

        // Algorytm 8: /U = skrót(hasło, sól weryfikacji) + sól weryfikacji + sól klucza; /UE = klucz pliku zaszyfrowany skrótem z solą klucza.
        var (userValidation, userKeySalt) = (RandomNumberGenerator.GetBytes(8), RandomNumberGenerator.GetBytes(8));
        user = [.. Hash(userBytes, userValidation, []), .. userValidation, .. userKeySalt];
        userKey = EncryptKey(Hash(userBytes, userKeySalt, []));

        // Algorytm 9: to samo dla właściciela, z 48 bajtami /U dołączanymi do skrótu.
        var (ownerValidation, ownerKeySalt) = (RandomNumberGenerator.GetBytes(8), RandomNumberGenerator.GetBytes(8));
        owner = [.. Hash(ownerBytes, ownerValidation, user), .. ownerValidation, .. ownerKeySalt];
        ownerKey = EncryptKey(Hash(ownerBytes, ownerKeySalt, user));

        // Algorytm 10: /Perms - uprawnienia zaszyfrowane kluczem pliku (AES-256 w trybie ECB, jeden blok), czytnik sprawdza nimi /P.
        var block = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(block, AllPermissions);
        block.AsSpan(4, 4).Fill(0xFF);
        "Tadb"u8.CopyTo(block.AsSpan(8));
        RandomNumberGenerator.Fill(block.AsSpan(12));
        using var aes = Aes.Create();
        aes.Key = fileKey;
        perms = aes.EncryptCbc(block, new byte[16], PaddingMode.None); // jeden blok z zerowym IV = ECB
    }

    /// <summary>Szyfrowanie z hasłem otwarcia; właściciel ma to samo hasło (jak dotąd w Syncfusion - bez osobnych ograniczeń uprawnień).</summary>
    public static PdfAes256Encryption Create(string password) => new(password, password);

    /// <summary>Słownik /Encrypt - jego napisy (i /ID w stopce) nie są szyfrowane.</summary>
    public string Dictionary() => string.Create(CultureInfo.InvariantCulture,
        $"<< /Filter /Standard /V 5 /R 6 /Length 256 /CF << /StdCF << /Type /CryptFilter /CFM /AESV3 /AuthEvent /DocOpen /Length 32 >> >> " +
        $"/StmF /StdCF /StrF /StdCF /P {AllPermissions} /U {Hex(user)} /UE {Hex(userKey)} /O {Hex(owner)} /OE {Hex(ownerKey)} " +
        $"/Perms {Hex(perms)} /EncryptMetadata true >>");

    /// <summary>Napis albo strumień: losowy IV i AES-256-CBC z dopełnieniem PKCS#7 (filtr AESV3 - ten sam klucz dla wszystkich obiektów).</summary>
    public byte[] Encrypt(ReadOnlySpan<byte> plain)
    {
        using var aes = Aes.Create();
        aes.Key = fileKey;
        var iv = RandomNumberGenerator.GetBytes(16);
        return [.. iv, .. aes.EncryptCbc(plain, iv, PaddingMode.PKCS7)];
    }

    /// <summary>
    /// Algorytm 2.B (ISO 32000-2, 7.6.4.3.4): SHA-256 z hasła, soli i danych, potem co najmniej 64 rundy - w każdej 64 powtórzenia
    /// (hasło + skrót + dane) szyfrowane AES-128-CBC (klucz i IV z bieżącego skrótu), a reszta z dzielenia przez 3 sumy pierwszych 16 bajtów
    /// wyniku wybiera SHA-256, SHA-384 albo SHA-512; koniec, gdy ostatni bajt wyniku nie przekracza numeru rundy minus 32.
    /// </summary>
    internal static byte[] Hash(byte[] password, byte[] salt, byte[] userData)
    {
        var k = SHA256.HashData([.. password, .. salt, .. userData]);
        using var aes = Aes.Create();
        byte[] e = [];
        for (var round = 0; round < 64 || e[^1] > round - 32; round++)
        {
            var unit = (byte[])[.. password, .. k, .. userData];
            var k1 = new byte[unit.Length * 64];
            for (var i = 0; i < 64; i++)
            {
                unit.CopyTo(k1, i * unit.Length);
            }

            aes.Key = k[..16];
            e = aes.EncryptCbc(k1, k.AsSpan(16, 16), PaddingMode.None);
            var remainder = 0;
            for (var i = 0; i < 16; i++)
            {
                remainder += e[i];
            }

            k = (remainder % 3) switch
            {
                0 => SHA256.HashData(e),
                1 => SHA384.HashData(e),
                _ => SHA512.HashData(e),
            };
        }

        return k[..32];
    }

    /// <summary>Hasło jak w rewizji 6: znormalizowane (SASLprep - tu NFKC), w UTF-8, najwyżej 127 bajtów.</summary>
    internal static byte[] PreparePassword(string password)
    {
        var bytes = Encoding.UTF8.GetBytes(password.Normalize(NormalizationForm.FormKC));
        return bytes.Length > 127 ? bytes[..127] : bytes;
    }

    private byte[] EncryptKey(byte[] key)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.EncryptCbc(fileKey, new byte[16], PaddingMode.None);
    }

    private static string Hex(byte[] bytes) => $"<{Convert.ToHexString(bytes)}>";
}
