namespace FinTeczka.Application.Ai;

/// <summary>Fragment tekstu odpowiedzi: zwykły albo wyróżniony (w odpowiedzi modelu - między podwójnymi gwiazdkami).</summary>
public readonly record struct AiTextRun(string Text, bool Bold);

public enum AiBlockKind
{
    Heading,
    Paragraph,
    Bullets,
    Numbered,
}

/// <summary>Blok zwykłego tekstu odpowiedzi: nagłówek, akapit albo lista (pozycje w <see cref="Items"/>).</summary>
public sealed record AiTextBlock(AiBlockKind Kind, IReadOnlyList<string> Items);

/// <summary>
/// Własne formatowanie tekstów od modelu - bez interpretowania HTML i bez pakietu Markdown: w ustalonym formacie tylko wyróżnienia
/// **podwójnymi gwiazdkami**, a odpowiedź spoza formatu (np. serwer, który go nie dotrzymał) dzielona na nagłówki, akapity i listy.
/// Tekst trafia na stronę zawsze jako tekst, nigdy jako znaczniki.
/// </summary>
public static class AiText
{
    /// <summary>Fragmenty zwykłe i wyróżnione; gwiazdki bez pary zostają w tekście.</summary>
    public static IReadOnlyList<AiTextRun> Runs(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        var runs = new List<AiTextRun>();
        var position = 0;
        while (position < text.Length)
        {
            var open = text.IndexOf("**", position, StringComparison.Ordinal);
            var close = open < 0 ? -1 : text.IndexOf("**", open + 2, StringComparison.Ordinal);
            if (open < 0 || close < 0 || close == open + 2)
            {
                runs.Add(new AiTextRun(text[position..], false));
                break;
            }

            if (open > position)
            {
                runs.Add(new AiTextRun(text[position..open], false));
            }

            runs.Add(new AiTextRun(text[(open + 2)..close], true));
            position = close + 2;
        }

        return runs;
    }

    /// <summary>Zwykły tekst w blokach: „# ” - nagłówek, „- ”, „* ”, „• ” - punkt, „1. ” - lista numerowana, pusta linia - nowy akapit.</summary>
    public static IReadOnlyList<AiTextBlock> Blocks(string? text)
    {
        var blocks = new List<AiTextBlock>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return blocks;
        }

        var paragraph = new List<string>();
        List<string>? list = null;
        var listKind = AiBlockKind.Bullets;

        void Flush()
        {
            if (paragraph.Count > 0)
            {
                blocks.Add(new AiTextBlock(AiBlockKind.Paragraph, [string.Join(" ", paragraph)]));
                paragraph.Clear();
            }

            if (list is { Count: > 0 })
            {
                blocks.Add(new AiTextBlock(listKind, list));
            }

            list = null;
        }

        foreach (var raw in text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("```", StringComparison.Ordinal))
            {
                Flush();
                continue;
            }

            if (line.StartsWith('#'))
            {
                Flush();
                blocks.Add(new AiTextBlock(AiBlockKind.Heading, [line.TrimStart('#').Trim()]));
                continue;
            }

            if (line.Length > 2 && line[0] is '-' or '*' or '•' && line[1] == ' ')
            {
                StartList(AiBlockKind.Bullets);
                list!.Add(line[2..].Trim());
                continue;
            }

            var dot = line.IndexOf(". ", StringComparison.Ordinal);
            if (dot is > 0 and <= 3 && line[..dot].All(char.IsAsciiDigit))
            {
                StartList(AiBlockKind.Numbered);
                list!.Add(line[(dot + 2)..].Trim());
                continue;
            }

            if (list is not null)
            {
                Flush();
            }

            paragraph.Add(line);
        }

        Flush();
        return blocks;

        void StartList(AiBlockKind kind)
        {
            if (paragraph.Count > 0 || (list is not null && listKind != kind))
            {
                Flush();
            }

            if (list is null)
            {
                list = [];
                listKind = kind;
            }
        }
    }
}
