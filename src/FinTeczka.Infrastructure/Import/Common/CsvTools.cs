using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace FinTeczka.Infrastructure.Import.Common;

/// <summary>Pomocnicze funkcje parserów plików brokerów.</summary>
public static class CsvTools
{
    /// <summary>Dzieli wiersz CSV z obsługą pól w cudzysłowach (także z separatorem w środku).</summary>
    public static string[] Split(string line, char separator = ',')
    {
        var fields = new List<string>();
        var sb = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"')
                {
                    sb.Append('"');
                    i++;
                }
                else if (c == '"')
                {
                    quoted = false;
                }
                else
                {
                    sb.Append(c);
                }
            }
            else if (c == '"')
            {
                quoted = true;
            }
            else if (c == separator)
            {
                fields.Add(sb.ToString());
                sb.Clear();
            }
            else
            {
                sb.Append(c);
            }
        }

        fields.Add(sb.ToString());
        return fields.ToArray();
    }

    public static IEnumerable<string> Lines(string text) =>
        text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimStart('﻿'));

    /// <summary>Liczba w zapisie polskim lub angielskim: "12 345,67", "-0,69", "1,234.56", "1234.5".</summary>
    public static decimal? Number(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var s = value.Trim().Replace(" ", string.Empty).Replace(" ", string.Empty).Replace(" ", string.Empty);
        if (s is "--" or "-" or "n/a")
        {
            return null;
        }

        if (s.Contains(',') && s.Contains('.'))
        {
            s = s.LastIndexOf(',') > s.LastIndexOf('.') ? s.Replace(".", string.Empty).Replace(',', '.') : s.Replace(",", string.Empty);
        }
        else if (s.Contains(','))
        {
            s = s.Replace(',', '.');
        }

        return decimal.TryParse(s, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var d) ? d : null;
    }

    public static decimal Num(string? value) => Number(value) ?? 0m;

    /// <summary>Stabilny identyfikator operacji bez numeru u brokera (wykrywanie duplikatów przy ponownym imporcie).</summary>
    public static string Hash(params object?[] parts)
    {
        var text = string.Join('|', parts.Select(p => Convert.ToString(p, CultureInfo.InvariantCulture)));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16].ToLowerInvariant();
    }

    /// <summary>Data i czas w formatach polskich eksportów (dd.MM.yyyy[ HH:mm[:ss]]) lub ISO.</summary>
    public static bool TryDate(string? value, out DateTime date) =>
        DateTime.TryParseExact((value ?? string.Empty).Trim(), ["dd.MM.yyyy HH:mm:ss", "dd.MM.yyyy HH:mm", "dd.MM.yyyy", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    /// <summary>Dekoduje tekst: UTF-8 (z BOM lub poprawny), w przeciwnym razie Windows-1250 (polskie eksporty bankowe).</summary>
    public static string Decode(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }

        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Windows1250.GetString(bytes);
        }
    }

    /// <summary>Windows-1250 bez zależności od CodePagesEncodingProvider (tablica dla zakresu 0x80-0xFF).</summary>
    private static readonly Encoding Windows1250 = new Cp1250Encoding();

    private sealed class Cp1250Encoding : Encoding
    {
        private static readonly char[] High =
        [
            '€', '�', '‚', '�', '„', '…', '†', '‡', '�', '‰', 'Š', '‹', 'Ś', 'Ť', 'Ž', 'Ź',
            '�', '‘', '’', '“', '”', '•', '–', '—', '�', '™', 'š', '›', 'ś', 'ť', 'ž', 'ź',
            ' ', 'ˇ', '˘', 'Ł', '¤', 'Ą', '¦', '§', '¨', '©', 'Ş', '«', '¬', '­', '®', 'Ż',
            '°', '±', '˛', 'ł', '´', 'µ', '¶', '·', '¸', 'ą', 'ş', '»', 'Ľ', '˝', 'ľ', 'ż',
            'Ŕ', 'Á', 'Â', 'Ă', 'Ä', 'Ĺ', 'Ć', 'Ç', 'Č', 'É', 'Ę', 'Ë', 'Ě', 'Í', 'Î', 'Ď',
            'Đ', 'Ń', 'Ň', 'Ó', 'Ô', 'Ő', 'Ö', '×', 'Ř', 'Ů', 'Ú', 'Ű', 'Ü', 'Ý', 'Ţ', 'ß',
            'ŕ', 'á', 'â', 'ă', 'ä', 'ĺ', 'ć', 'ç', 'č', 'é', 'ę', 'ë', 'ě', 'í', 'î', 'ď',
            'đ', 'ń', 'ň', 'ó', 'ô', 'ő', 'ö', '÷', 'ř', 'ů', 'ú', 'ű', 'ü', 'ý', 'ţ', '˙',
        ];

        public override int GetByteCount(char[] chars, int index, int count) => count;
        public override int GetBytes(char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex) => throw new NotSupportedException();
        public override int GetCharCount(byte[] bytes, int index, int count) => count;

        public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex)
        {
            for (var i = 0; i < byteCount; i++)
            {
                var b = bytes[byteIndex + i];
                chars[charIndex + i] = b < 0x80 ? (char)b : High[b - 0x80];
            }

            return byteCount;
        }

        public override int GetMaxByteCount(int charCount) => charCount;
        public override int GetMaxCharCount(int byteCount) => byteCount;
    }
}

/// <summary>
/// Identyfikatory operacji bez numeru u brokera (skrót danych wiersza). Identyczne wiersze w jednym pliku (np. dwie
/// jednakowe realizacje zlecenia) dostają kolejne sufiksy "#2", "#3" - stabilne przy ponownym imporcie tego samego pliku.
/// </summary>
public sealed class RowIds
{
    private readonly Dictionary<string, int> _seen = new(StringComparer.Ordinal);

    public string Next(string id)
    {
        var n = _seen.TryGetValue(id, out var count) ? count + 1 : 1;
        _seen[id] = n;
        return n == 1 ? id : $"{id}#{n}";
    }
}
