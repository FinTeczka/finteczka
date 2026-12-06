using System.Text;
using System.Text.RegularExpressions;

namespace FinTeczka.Application.Common;

/// <summary>
/// Wersja HTML wiadomości e-mail w stylistyce strony (jasny motyw: złamana biel, kobaltowy nagłówek z napisem FinTeczka, granatowe akcenty),
/// budowana z treści tekstowej - ta sama treść idzie w wiadomości także jako zwykły tekst, więc nic nie trzeba pisać dwa razy. Bez obrazów
/// i zasobów z sieci (serwer bywa w sieci prywatnej, a filtry antyspamowe gorzej oceniają pobierane treści), układ na tabelach i style
/// w atrybutach - tak czytają to programy pocztowe. Czcionka strony (Barlow) jest pierwsza na liście, ale większość programów pocztowych
/// nie wczytuje własnych czcionek i użyje kolejnej, systemowej.
/// </summary>
public static partial class EmailHtml
{
    private const string Font = "Barlow,'Segoe UI',Roboto,'Helvetica Neue',Arial,sans-serif";
    private const string Background = "#F0EFEA";
    private const string Card = "#FAF9F6";
    private const string Border = "#CFCBC2";
    private const string Text = "#1C1E21";
    private const string Muted = "#5E6368";
    private const string Accent = "#1D3B6E";

    /// <summary>
    /// Wiersz tekstu co najmniej tej długości, urwany w środku zdania, jest częścią akapitu zawiniętego w treści tekstowej - następny wiersz jest
    /// jego dalszym ciągiem. Po krótszym wierszu (pozdrowienie, linia z dwukropkiem) i po wierszu zakończonym zdaniem złamanie wiersza zostaje -
    /// także w wiadomości osobistej dla bliskich, pisanej przez właściciela.
    /// </summary>
    internal const int WrappedLineLength = 70;

    /// <summary>Czy następny wiersz akapitu jest dalszym ciągiem tego (zawinięte zdanie), a nie nowym wierszem.</summary>
    internal static bool ContinuesOnNextLine(string line) => line.Length >= WrappedLineLength && line[^1] is not ('.' or '!' or '?' or '…' or ':');

    /// <summary>Stopka każdej wiadomości.</summary>
    public const string Footer = "Wiadomość wysłana automatycznie przez program FinTeczka.";

    /// <summary>Wiadomość HTML: nagłówek z napisem FinTeczka, tytuł z tematu i treść ułożona z wersji tekstowej.</summary>
    public static string Render(string subject, string body)
    {
        var html = new StringBuilder(4096);
        var p = $"margin:0 0 14px;font-family:{Font};font-size:15px;line-height:1.6;color:{Text};";
        html.Append("<!DOCTYPE html>\n<html lang=\"pl\">\n<head>\n<meta charset=\"utf-8\">\n<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n")
            .Append("<meta name=\"color-scheme\" content=\"light\">\n<meta name=\"supported-color-schemes\" content=\"light\">\n")
            .Append("<title>").Append(Encode(subject)).Append("</title>\n</head>\n")
            .Append($"<body style=\"margin:0;padding:0;background-color:{Background};\">\n")
            .Append($"<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\" style=\"background-color:{Background};\">\n")
            .Append("<tr><td align=\"center\" style=\"padding:24px 12px;\">\n")
            .Append("<table role=\"presentation\" width=\"600\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\" ")
            .Append($"style=\"width:100%;max-width:600px;background-color:{Card};border:1px solid {Border};border-radius:12px;\">\n")
            // Nagłówek: kobalt strony - jednolity dla programów bez gradientów, z gradientem logo tam, gdzie działa.
            .Append($"<tr><td bgcolor=\"{Accent}\" style=\"background-color:{Accent};background-image:linear-gradient(135deg,#3A6CC0,#132A52);")
            .Append($"border-radius:11px 11px 0 0;padding:18px 28px;font-family:{Font};font-size:20px;font-weight:600;letter-spacing:.3px;color:#FAF9F6;\">")
            .Append("Fin<span style=\"color:#93C5FD;\">Teczka</span></td></tr>\n")
            .Append("<tr><td style=\"padding:26px 28px 10px;\">\n")
            .Append($"<h1 style=\"margin:0 0 18px;font-family:{Font};font-size:20px;line-height:1.3;font-weight:600;color:{Text};\">")
            .Append(Encode(Heading(subject))).Append("</h1>\n");

        var paragraph = new List<string>();
        var items = new List<string>();
        var ordered = false;
        void FlushParagraph()
        {
            if (paragraph.Count == 0)
            {
                return;
            }

            html.Append($"<p style=\"{p}\">");
            for (var i = 0; i < paragraph.Count; i++)
            {
                if (i > 0)
                {
                    html.Append(ContinuesOnNextLine(paragraph[i - 1]) ? "\n" : "<br>\n");
                }

                html.Append(Inline(paragraph[i]));
            }

            html.Append("</p>\n");
            paragraph.Clear();
        }

        void FlushList()
        {
            if (items.Count == 0)
            {
                return;
            }

            var tag = ordered ? "ol" : "ul";
            html.Append($"<{tag} style=\"margin:0 0 14px;padding:0 0 0 22px;font-family:{Font};font-size:15px;line-height:1.6;color:{Text};\">\n");
            foreach (var item in items)
            {
                html.Append("<li style=\"margin:0 0 4px;\">").Append(Inline(item)).Append("</li>\n");
            }

            html.Append($"</{tag}>\n");
            items.Clear();
        }

        foreach (var raw in body.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                FlushParagraph();
                FlushList();
            }
            else if (IsLink(line))
            {
                FlushParagraph();
                FlushList();
                AppendAction(html, line);
            }
            else if (ListItem().Match(line) is { Success: true } match)
            {
                FlushParagraph();
                var numbered = match.Groups["number"].Success;
                if (items.Count > 0 && ordered != numbered)
                {
                    FlushList();
                }

                ordered = numbered;
                items.Add(line[match.Length..]);
            }
            else
            {
                FlushList();
                paragraph.Add(line);
            }
        }

        FlushParagraph();
        FlushList();
        html.Append("</td></tr>\n")
            .Append($"<tr><td style=\"padding:14px 28px 20px;border-top:1px solid {Border};font-family:{Font};font-size:12px;line-height:1.5;color:{Muted};\">")
            .Append(Footer).Append("</td></tr>\n</table>\n</td></tr>\n</table>\n</body>\n</html>\n");
        return html.ToString();
    }

    private const string SubjectPrefix = "FinTeczka:";

    /// <summary>Tytuł w treści: temat bez przedrostka „FinTeczka:” (nazwa jest już w nagłówku), od wielkiej litery.</summary>
    internal static string Heading(string subject)
    {
        var text = subject.Trim();
        if (text.StartsWith(SubjectPrefix, StringComparison.OrdinalIgnoreCase))
        {
            text = text[SubjectPrefix.Length..].TrimStart();
        }

        return text.Length == 0 ? "FinTeczka" : char.ToUpper(text[0], System.Globalization.CultureInfo.GetCultureInfo("pl-PL")) + text[1..];
    }

    /// <summary>
    /// Link w osobnym wierszu: przycisk z nazwą tego, co otwiera, a pod nim pełny adres - widoczny i do skopiowania (link ukryty pod samym
    /// przyciskiem filtry antyspamowe traktują jak maskowanie, a odbiorca nie widzi, dokąd prowadzi).
    /// </summary>
    private static void AppendAction(StringBuilder html, string url)
    {
        var href = Encode(url);
        html.Append("<table role=\"presentation\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\" style=\"margin:2px 0 8px;\"><tr>")
            .Append($"<td bgcolor=\"{Accent}\" style=\"background-color:{Accent};border-radius:8px;\">\n")
            .Append($"<a href=\"{href}\" style=\"display:inline-block;padding:12px 22px;font-family:{Font};font-size:15px;font-weight:600;color:#FAF9F6;text-decoration:none;\">")
            .Append(Encode(ActionLabel(url))).Append("</a></td></tr></table>\n")
            .Append($"<p style=\"margin:0 0 14px;font-family:{Font};font-size:12px;line-height:1.5;color:{Muted};word-break:break-all;\">")
            .Append("Jeśli przycisk nie działa, skopiuj adres do przeglądarki:<br>\n")
            .Append($"<a href=\"{href}\" style=\"color:{Accent};\">{href}</a></p>\n");
    }

    /// <summary>Nazwa przycisku według strony, do której prowadzi link z wiadomości.</summary>
    internal static string ActionLabel(string url) =>
        url.Contains("/teczka/jestem/", StringComparison.Ordinal) ? "Potwierdzam - wszystko w porządku"
        : url.Contains("/teczka/zablokuj/", StringComparison.Ordinal) ? "Zablokuj dostęp do teczki"
        : url.Contains("/teczka/", StringComparison.Ordinal) ? "Otwórz czerwoną teczkę"
        : "Otwórz w FinTeczce";

    private static bool IsLink(string line) =>
        !line.Contains(' ') && Uri.TryCreate(line, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http";

    /// <summary>Tekst wiersza ze znakami bezpiecznymi dla HTML; adresy http(s) w tekście stają się linkami z widocznym adresem.</summary>
    private static string Inline(string text)
    {
        var result = new StringBuilder(text.Length + 32);
        var position = 0;
        foreach (Match match in Link().Matches(text))
        {
            var url = match.Value.TrimEnd('.', ',', ';', ':', '!', '?', ')', '”', '"');
            result.Append(Encode(text[position..match.Index]))
                .Append($"<a href=\"{Encode(url)}\" style=\"color:{Accent};\">{Encode(url)}</a>");
            position = match.Index + url.Length;
        }

        return result.Append(Encode(text[position..])).ToString();
    }

    /// <summary>Znaki o znaczeniu w HTML jako encje; reszta (także polskie litery) bez zmian - wiadomość jest w UTF-8.</summary>
    private static string Encode(string text) =>
        text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal);

    [GeneratedRegex(@"^(?:[-•]\s+|(?<number>\d{1,2})\.\s+)", RegexOptions.CultureInvariant)]
    private static partial Regex ListItem();

    [GeneratedRegex(@"https?://[^\s<>""]+", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex Link();
}
