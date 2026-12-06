using System.Text.RegularExpressions;
using FinTeczka.Web.Services;

namespace FinTeczka.Web.Tests;

/// <summary>
/// Odnośniki pomocy (HelpHref, HelpTip) w komponentach Razor: każdy prowadzi do istniejącej kotwicy w website/instrukcja/, a
/// <see cref="LocalManualService"/> wyciąga z niej fragment do okna podpowiedzi. Wspólne dla testów Core i testów modułu Plus
/// (plik jest dołączany do projektu testów modułu, który ma własne komponenty).
/// </summary>
internal static partial class HelpLinkCheck
{
    [GeneratedRegex(@"(?:HelpHref|<HelpTip[^>]*\bHref)=""([^""]+)""", RegexOptions.Compiled)]
    private static partial Regex HelpLinkPattern();

    /// <summary>Sprawdza wszystkie odnośniki pomocy w plikach .razor katalogu (z podkatalogami); zwraca usługę instrukcji do dalszych sprawdzeń.</summary>
    public static LocalManualService AssertAllResolve(string componentsDir)
    {
        var root = RepoPaths.Root();
        var manual = new LocalManualService(Path.Combine(root, "website", "instrukcja"));

        var links = new List<(string File, string Href)>();
        foreach (var razor in Directory.EnumerateFiles(componentsDir, "*.razor", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(razor);
            foreach (Match match in HelpLinkPattern().Matches(text))
            {
                var href = match.Groups[1].Value;
                if (href.StartsWith('@'))
                {
                    continue;
                }

                links.Add((Path.GetRelativePath(root, razor), href));
            }
        }

        Assert.NotEmpty(links);
        foreach (var (file, rawHref) in links)
        {
            var snippet = manual.GetSnippet(rawHref);
            Assert.True(snippet is not null, $"{file}: LocalManualService nie znalazł fragmentu dla „{rawHref}”.");
            Assert.False(string.IsNullOrWhiteSpace(snippet.Title), $"{file}: pusty tytuł dla „{rawHref}”.");
            var plain = Regex.Replace(snippet.BodyHtml, "<[^>]+>", " ").Trim();
            Assert.True(plain.Length >= 50, $"{file}: zbyt krótka treść ({plain.Length} zn.) dla „{rawHref}”: {plain}");
            Assert.StartsWith("instrukcja/", snippet.FullUrl, StringComparison.Ordinal);
        }

        return manual;
    }
}
