using System.Security.Cryptography;
using System.Text;

namespace FinTeczka.Application.Security;

/// <summary>
/// Kody z aplikacji uwierzytelniającej (RFC 6238 - TOTP): HMAC-SHA1, 6 cyfr co 30 sekund, sekret 20 bajtów w Base32. Przyjmuje kod z bieżącego
/// kroku i po jednym sąsiednim (zegar telefonu może się spieszyć lub spóźniać), ale tylko późniejszy niż ostatnio przyjęty - podsłuchany kod
/// nie zadziała drugi raz.
/// </summary>
public static class Totp
{
    public const int Digits = 6;
    public const int StepSeconds = 30;
    public const int SecretBytes = 20;
    public const string Issuer = "FinTeczka";

    public static string NewSecret() => Base32.Encode(RandomNumberGenerator.GetBytes(SecretBytes));

    /// <summary>Sekret do przepisania ręcznie - grupy po 4 znaki.</summary>
    public static string Format(string secret) =>
        string.Join(' ', Enumerable.Range(0, (secret.Length + 3) / 4).Select(i => secret.Substring(i * 4, Math.Min(4, secret.Length - i * 4))));

    /// <summary>Adres do kodu QR (Google Authenticator, Microsoft Authenticator, Aegis, 1Password…).</summary>
    public static string Uri(string account, string secret) =>
        $"otpauth://totp/{System.Uri.EscapeDataString(Issuer)}:{System.Uri.EscapeDataString(account)}?secret={secret}&issuer={System.Uri.EscapeDataString(Issuer)}"
        + $"&algorithm=SHA1&digits={Digits}&period={StepSeconds}";

    public static long Step(DateTimeOffset time) => time.ToUnixTimeSeconds() / StepSeconds;

    public static string Code(byte[] key, long step)
    {
        Span<byte> counter = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(counter, step);
        Span<byte> hash = stackalloc byte[20];
#pragma warning disable CA5350 // RFC 6238: aplikacje uwierzytelniające liczą kody HMAC-SHA1; kolizje SHA-1 nie osłabiają HMAC.
        HMACSHA1.HashData(key, counter, hash);
#pragma warning restore CA5350
        var offset = hash[^1] & 0x0F;
        var binary = (hash[offset] & 0x7F) << 24 | hash[offset + 1] << 16 | hash[offset + 2] << 8 | hash[offset + 3];
        return (binary % 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Krok czasu, z którego pochodzi kod (bieżący ±1), późniejszy niż <paramref name="lastStep"/>; null - kod nie pasuje.</summary>
    public static long? Match(string secret, string? code, DateTimeOffset now, long lastStep)
    {
        var digits = new string((code ?? string.Empty).Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray());
        if (digits.Length != Digits || !digits.All(char.IsAsciiDigit) || Base32.Decode(secret) is not { } key)
        {
            return null;
        }

        var current = Step(now);
        long? matched = null;
        for (var step = current - 1; step <= current + 1; step++)
        {
            // Bez wczesnego wyjścia - czas sprawdzania nie zależy od tego, który krok pasuje.
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Code(key, step)), Encoding.ASCII.GetBytes(digits)) && step > lastStep)
            {
                matched = step;
            }
        }

        return matched;
    }
}

/// <summary>Base32 (RFC 4648, bez dopełnienia) - zapis sekretu TOTP, który rozumieją aplikacje uwierzytelniające.</summary>
public static class Base32
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static string Encode(ReadOnlySpan<byte> data)
    {
        var result = new StringBuilder((data.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = buffer << 8 | b;
            bits += 8;
            while (bits >= 5)
            {
                result.Append(Alphabet[buffer >> (bits - 5) & 31]);
                bits -= 5;
            }
        }

        if (bits > 0)
        {
            result.Append(Alphabet[buffer << (5 - bits) & 31]);
        }

        return result.ToString();
    }

    /// <summary>Odczyt z tolerancją na małe litery, spacje i dopełnienie; null - niedozwolony znak.</summary>
    public static byte[]? Decode(string? text)
    {
        var bytes = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var c in (text ?? string.Empty).ToUpperInvariant())
        {
            if (c is ' ' or '-' or '=')
            {
                continue;
            }

            var value = Alphabet.IndexOf(c);
            if (value < 0)
            {
                return null;
            }

            buffer = buffer << 5 | value;
            bits += 5;
            if (bits >= 8)
            {
                bytes.Add((byte)(buffer >> (bits - 8)));
                bits -= 8;
            }
        }

        return bytes.Count == 0 ? null : bytes.ToArray();
    }
}
