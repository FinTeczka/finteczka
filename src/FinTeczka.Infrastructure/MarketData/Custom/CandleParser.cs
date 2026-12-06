using System.Globalization;
using System.Text.Json;
using FinTeczka.Application.Abstractions;

namespace FinTeczka.Infrastructure.MarketData.Custom;

/// <summary>
/// Świece z ciągu dnia z adresu wykresu (Opis.txt pkt 86) - bez wiedzy o dostawcy: format TradingView („UDF”: <c>{"s":"ok","t":[…],"o":[…],"h":[…],
/// "l":[…],"c":[…],"v":[…]}</c>, <c>"s":"no_data"</c> - brak świec) albo największa lista tablic <c>[czas, otwarcie, maksimum, minimum, zamknięcie,
/// wolumen]</c> (np. pod polem „r”) albo lista obiektów z polami czasu i kursów. Czas w sekundach albo milisekundach od 1970, albo tekst daty
/// (ze strefą albo bez - wtedy czas polski, jak w plikach kursów <see cref="QuoteTableParser"/>).
/// </summary>
public static class CandleParser
{
    /// <summary>Najwięcej świec z jednej odpowiedzi.</summary>
    public const int MaxCandles = 20_000;

    private static readonly string[] TimeNames = ["t", "time", "timestamp", "date", "datetime", "czas", "data"];
    private static readonly string[] OpenNames = ["o", "open", "otwarcie"];
    private static readonly string[] HighNames = ["h", "high", "max", "maks"];
    private static readonly string[] LowNames = ["l", "low", "min"];
    private static readonly string[] CloseNames = ["c", "close", "price", "kurs", "zamkniecie"];
    private static readonly string[] VolumeNames = ["v", "volume", "wolumen"];

    /// <summary>Świece od najstarszej; nierozpoznana odpowiedź - <see cref="FormatException"/> z opisem.</summary>
    /// <param name="localToUtc">Czas polski jako UTC - dla dat tekstem bez strefy.</param>
    public static IReadOnlyList<CustomCandle> Parse(byte[] content, Func<DateTime, DateTime> localToUtc)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 32 });
        }
        catch (JsonException)
        {
            throw new FormatException("odpowiedź nie jest JSON-em ze świecami");
        }

        using (document)
        {
            var root = document.RootElement;
            // Stan odpowiedzi TradingView: „no_data” - brak świec w zakresie, „error” - komunikat serwera.
            var status = root.ValueKind == JsonValueKind.Object ? Text(root, "s") : null;
            if (status is "no_data")
            {
                return [];
            }

            if (status is "error")
            {
                throw new FormatException($"serwer odpowiedział „{Text(root, "errmsg") ?? status}”");
            }

            var candles = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("t", out var t) && t.ValueKind == JsonValueKind.Array
                ? Udf(root)
                : Largest(root) ?? throw new FormatException("w odpowiedzi nie ma świec (lista czasów i kursów)");
            return candles.Where(c => c.Close > 0)
                .Select(c => c.TimeUtc.Kind == DateTimeKind.Utc ? c : c with { TimeUtc = DateTime.SpecifyKind(localToUtc(c.TimeUtc), DateTimeKind.Utc) })
                .OrderBy(c => c.TimeUtc).DistinctBy(c => c.TimeUtc).Take(MaxCandles).ToList();
        }
    }

    /// <summary>Format TradingView: tablice równej długości (brakujące otwarcia, maksima, minima i wolumeny - puste).</summary>
    private static List<CustomCandle> Udf(JsonElement root)
    {
        decimal?[] Column(string name) => root.TryGetProperty(name, out var values) && values.ValueKind == JsonValueKind.Array
            ? values.EnumerateArray().Select(Number).ToArray()
            : [];
        var times = root.GetProperty("t").EnumerateArray().Select(Time).ToArray();
        var (open, high, low, close, volume) = (Column("o"), Column("h"), Column("l"), Column("c"), Column("v"));
        decimal? At(decimal?[] column, int i) => i < column.Length ? column[i] : null;
        return Enumerable.Range(0, times.Length)
            .Where(i => times[i] is not null && At(close, i) is > 0)
            .Select(i => new CustomCandle(times[i]!.Value, At(open, i), At(high, i), At(low, i), At(close, i)!.Value, At(volume, i)))
            .ToList();
    }

    /// <summary>Największa lista świec w dokumencie: tablice <c>[czas, O, H, L, C, (V)]</c> albo obiekty z polami czasu i kursów.</summary>
    private static List<CustomCandle>? Largest(JsonElement element, int depth = 0)
    {
        List<CustomCandle>? best = null;
        void Consider(List<CustomCandle>? candidate)
        {
            if (candidate is { Count: > 0 } && candidate.Count > (best?.Count ?? 0))
            {
                best = candidate;
            }
        }

        if (depth > 8)
        {
            return null;
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            Consider(element.EnumerateArray().Select(Row).OfType<CustomCandle>().ToList());
            foreach (var item in element.EnumerateArray().Take(3).Where(i => i.ValueKind == JsonValueKind.Object))
            {
                Consider(Largest(item, depth + 1));
            }
        }
        else if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                Consider(Largest(property.Value, depth + 1));
            }
        }

        return best;
    }

    /// <summary>Jedna świeca: tablica <c>[czas, O, H, L, C, (V)]</c> albo obiekt z polami; null - to nie świeca.</summary>
    private static CustomCandle? Row(JsonElement row)
    {
        if (row.ValueKind == JsonValueKind.Array && row.GetArrayLength() >= 5)
        {
            var values = row.EnumerateArray().ToArray();
            return Time(values[0]) is { } time && Number(values[4]) is > 0 and var close
                ? new CustomCandle(time, Number(values[1]), Number(values[2]), Number(values[3]), close, values.Length > 5 ? Number(values[5]) : null)
                : null;
        }

        if (row.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        JsonElement? Field(string[] names) => row.EnumerateObject()
            .FirstOrDefault(p => names.Contains(p.Name.ToLowerInvariant())) is { Value.ValueKind: not JsonValueKind.Undefined } p ? p.Value : null;
        return Field(TimeNames) is { } at && Time(at) is { } moment && Field(CloseNames) is { } c && Number(c) is > 0 and var price
            ? new CustomCandle(moment, Field(OpenNames) is { } o ? Number(o) : null, Field(HighNames) is { } h ? Number(h) : null,
                Field(LowNames) is { } l ? Number(l) : null, price, Field(VolumeNames) is { } v ? Number(v) : null)
            : null;
    }

    private static string? Text(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static decimal? Number(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number) ? number
        : value.ValueKind == JsonValueKind.String && decimal.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed
        : null;

    /// <summary>
    /// Czas: liczba sekund albo milisekund od 1970 albo tekst daty ze strefą - UTC (<see cref="DateTimeKind.Utc"/>); tekst bez strefy - czas polski
    /// (<see cref="DateTimeKind.Unspecified"/>, przeliczany w <see cref="Parse"/>).
    /// </summary>
    private static DateTime? Time(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number) && number > 0)
        {
            var ms = number > 100_000_000_000m ? (long)number : (long)(number * 1000);
            return DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
        }

        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } text)
        {
            return null;
        }

        var zoned = text.EndsWith('Z') || text.Contains('+', StringComparison.Ordinal) || text.LastIndexOf('-') > 9;
        return zoned && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at.UtcDateTime
            : !zoned && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local) ? DateTime.SpecifyKind(local, DateTimeKind.Unspecified)
            : null;
    }
}
