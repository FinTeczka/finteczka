using System.Globalization;
using System.Text.Json;

namespace FinTeczka.Application.Ai;

/// <summary>Ogólny wydźwięk analizy albo sygnału.</summary>
public enum AiTone
{
    Neutral,
    Positive,
    Negative,
    Mixed,
}

/// <summary>Rodzaj poziomu cenowego wskazanego przez model.</summary>
public enum AiLevelKind
{
    Support,
    Resistance,
    Target,
    /// <summary>Poziom, którego przebicie unieważnia scenariusz.</summary>
    Invalidation,
}

public sealed record AiAnswerSection(string Title, IReadOnlyList<string> Paragraphs, IReadOnlyList<string> Points);

public sealed record AiSignal(string Name, string Value, AiTone Tone, string Comment);

public sealed record AiLevel(AiLevelKind Kind, decimal Price, string Comment);

public sealed record AiScenarioCase(string Name, string Probability, string Description);

/// <summary>
/// Odpowiedź modelu w ustalonym formacie (JSON z polskimi nazwami pól, schemat w <see cref="AiPrompts.Schema"/>): podsumowanie, wydźwięk,
/// sekcje analizy, sygnały, poziomy cenowe, scenariusze, ryzyka i rzeczy do obserwacji. Aplikacja formatuje ją sama - bez Markdown i HTML od modelu.
/// </summary>
public sealed record AiAnswer(
    string Summary,
    AiTone Tone,
    IReadOnlyList<AiAnswerSection> Sections,
    IReadOnlyList<AiSignal> Signals,
    IReadOnlyList<AiLevel> Levels,
    IReadOnlyList<AiScenarioCase> Scenarios,
    IReadOnlyList<string> Risks,
    IReadOnlyList<string> Watch)
{
    /// <summary>Najdłuższy tekst jednego pola i najwięcej pozycji listy - odpowiedź nie rozsadzi strony.</summary>
    private const int MaxText = 6000;
    private const int MaxItems = 40;

    private static readonly JsonDocumentOptions Lenient = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    public static string ToneLabel(AiTone tone) => tone switch
    {
        AiTone.Positive => "pozytywny",
        AiTone.Negative => "negatywny",
        AiTone.Mixed => "mieszany",
        _ => "neutralny",
    };

    public static string LevelLabel(AiLevelKind kind) => kind switch
    {
        AiLevelKind.Support => "Wsparcie",
        AiLevelKind.Resistance => "Opór",
        AiLevelKind.Target => "Cel",
        _ => "Unieważnienie",
    };

    /// <summary>
    /// Odpowiedź z tekstu modelu: sam JSON, JSON w bloku kodu albo otoczony zdaniami (modele bez wymuszonego formatu bywają gadatliwe),
    /// pola także pod nazwami angielskimi. Null - to nie jest odpowiedź w ustalonym formacie (aplikacja pokaże wtedy zwykły tekst).
    /// </summary>
    public static AiAnswer? TryParse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var start = text.IndexOf('{', StringComparison.Ordinal);
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(text.AsMemory(start, end - start + 1), Lenient);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var answer = new AiAnswer(
                Text(root, "podsumowanie", "summary"),
                ToneOf(Text(root, "wydzwiek", "wydźwięk", "ton", "sentiment", "tone")),
                Items(root, ["sekcje", "sections"], Section).Where(s => s.Title.Length > 0 || s.Paragraphs.Count > 0 || s.Points.Count > 0).ToList(),
                Items(root, ["sygnaly", "sygnały", "signals"], Signal).Where(s => s.Name.Length > 0).ToList(),
                Items(root, ["poziomy", "levels"], Level).OfType<AiLevel>().ToList(),
                Items(root, ["scenariusze", "scenarios"], Scenario).Where(s => s.Name.Length > 0 || s.Description.Length > 0).ToList(),
                Strings(root, "ryzyka", "risks"),
                Strings(root, "do_obserwacji", "obserwuj", "watch"));
            return answer.Summary.Length > 0 || answer.Sections.Count > 0 ? answer : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static AiAnswerSection Section(JsonElement e) =>
        new(Text(e, "tytul", "tytuł", "title"), Strings(e, "akapity", "paragraphs", "tekst", "text"), Strings(e, "punkty", "points", "bullets"));

    private static AiSignal Signal(JsonElement e) =>
        new(Text(e, "nazwa", "name"), Text(e, "wartosc", "wartość", "value"), ToneOf(Text(e, "wydzwiek", "wydźwięk", "ton", "tone")),
            Text(e, "komentarz", "comment"));

    private static AiLevel? Level(JsonElement e)
    {
        var price = Number(e, "cena", "price");
        if (price is not > 0)
        {
            return null;
        }

        var kind = Text(e, "rodzaj", "kind", "type").ToLowerInvariant() switch
        {
            "wsparcie" or "support" => AiLevelKind.Support,
            "opor" or "opór" or "resistance" => AiLevelKind.Resistance,
            "cel" or "target" => AiLevelKind.Target,
            _ => AiLevelKind.Invalidation,
        };
        return new AiLevel(kind, price.Value, Text(e, "komentarz", "comment"));
    }

    private static AiScenarioCase Scenario(JsonElement e) =>
        new(Text(e, "nazwa", "name"), Text(e, "prawdopodobienstwo", "prawdopodobieństwo", "probability"), Text(e, "opis", "description"));

    private static AiTone ToneOf(string value) => value.ToLowerInvariant() switch
    {
        "pozytywny" or "positive" or "byczy" or "bullish" => AiTone.Positive,
        "negatywny" or "negative" or "niedźwiedzi" or "bearish" => AiTone.Negative,
        "mieszany" or "mixed" => AiTone.Mixed,
        _ => AiTone.Neutral,
    };

    private static bool TryGet(JsonElement e, string[] names, out JsonElement value)
    {
        foreach (var property in e.EnumerateObject())
        {
            if (names.Any(n => string.Equals(n, property.Name, StringComparison.OrdinalIgnoreCase)))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string Text(JsonElement e, params string[] names)
    {
        if (e.ValueKind != JsonValueKind.Object || !TryGet(e, names, out var value))
        {
            return string.Empty;
        }

        var text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.Array => string.Join(" ", value.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString())),
            _ => string.Empty,
        };
        text = text.Trim();
        return text.Length > MaxText ? text[..MaxText] + "…" : text;
    }

    private static decimal? Number(JsonElement e, params string[] names)
    {
        if (e.ValueKind != JsonValueKind.Object || !TryGet(e, names, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number))
        {
            return number;
        }

        // Liczba podana tekstem („123,45”, „123.45 USD”) - pierwszy ciąg cyfr z separatorem dziesiętnym.
        if (value.ValueKind == JsonValueKind.String && value.GetString() is { } text)
        {
            var digits = new string(text.SkipWhile(c => !char.IsAsciiDigit(c)).TakeWhile(c => char.IsAsciiDigit(c) || c is ',' or '.' or ' ' or ' ').ToArray())
                .Replace(" ", string.Empty, StringComparison.Ordinal).Replace(" ", string.Empty, StringComparison.Ordinal).Replace(',', '.');
            return decimal.TryParse(digits, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
        }

        return null;
    }

    private static List<string> Strings(JsonElement e, params string[] names)
    {
        if (e.ValueKind != JsonValueKind.Object || !TryGet(e, names, out var value))
        {
            return [];
        }

        IEnumerable<string?> items = value.ValueKind switch
        {
            JsonValueKind.Array => value.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() : x.ValueKind == JsonValueKind.Number ? x.GetRawText() : null),
            JsonValueKind.String => [value.GetString()],
            _ => [],
        };
        return items.Select(s => s?.Trim() ?? string.Empty).Where(s => s.Length > 0)
            .Select(s => s.Length > MaxText ? s[..MaxText] + "…" : s).Take(MaxItems).ToList();
    }

    private static List<T> Items<T>(JsonElement e, string[] names, Func<JsonElement, T> read)
    {
        if (e.ValueKind != JsonValueKind.Object || !TryGet(e, names, out var value) || value.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return value.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object).Take(MaxItems).Select(read).ToList();
    }
}
