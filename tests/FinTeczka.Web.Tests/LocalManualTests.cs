using FinTeczka.Web.Services;

namespace FinTeczka.Web.Tests;

/// <summary>
/// Lokalna instrukcja użytkownika w aplikacji (/instrukcja/...): wszystkie linki pomocy (HelpHref, HelpTip) prowadzą do istniejących plików
/// i kotwic w website/instrukcja/, <see cref="LocalManualService"/> wyciąga dla każdego z nich konkretny fragment do okna podpowiedzi,
/// a kluczowe pliki instrukcji trafiają do katalogu wyjściowego aplikacji (działają bez sieci).
/// </summary>
public sealed class LocalManualTests
{
    [Fact]
    public void Every_help_link_in_components_resolves_to_a_valid_manual_snippet()
    {
        var manual = HelpLinkCheck.AssertAllResolve(Path.Combine(RepoPaths.Root(), "src", "FinTeczka.Web", "Components"));

        // Słownik, przepisywanie linków względnych i blokada wyjścia poza katalog.
        var realXirr = manual.GetSnippet("wskazniki.html#realny-xirr");
        Assert.NotNull(realXirr);
        Assert.Contains("Realny XIRR", realXirr.Title, StringComparison.Ordinal);

        var twr = manual.GetSnippet("wskazniki.html#twr");
        Assert.NotNull(twr);
        Assert.Contains("href=\"instrukcja/slownik.html#twr\"", twr.BodyHtml, StringComparison.Ordinal);

        var glossary = manual.GetSnippet("slownik.html#twr");
        Assert.NotNull(glossary);
        Assert.Contains("TWR", glossary.Title, StringComparison.Ordinal);
        Assert.Null(manual.GetSnippet("../index.html"));

        // Rozdział „Co nowego” i odczyt najnowszego wydania do pigułki po aktualizacji.
        var latest = manual.GetLatestRelease();
        Assert.NotNull(latest);
        Assert.StartsWith("v20", latest.Id, StringComparison.Ordinal);
        Assert.Equal($"nowosci.html#{latest.Id}", latest.Href);
        var releaseSnippet = manual.GetSnippet(latest.Href);
        Assert.NotNull(releaseSnippet);
        Assert.False(string.IsNullOrWhiteSpace(releaseSnippet.BodyHtml));
        Assert.Contains("ZIP", manual.GetSnippet("nowosci.html#v2026-12-09")!.BodyHtml, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(manual.GetSnippet("nowosci.html"));
    }

    [Fact]
    public void Embedded_manual_assets_are_copied_to_web_output_for_local_serving()
    {
#if DEBUG
        const string configuration = "Debug";
#else
        const string configuration = "Release";
#endif
        var webBin = Path.Combine(RepoPaths.Root(), "src", "FinTeczka.Web", "bin", configuration, "net10.0");
        if (!Directory.Exists(webBin))
        {
            webBin = Path.Combine(RepoPaths.Root(), "src", "FinTeczka.Web", "bin", configuration == "Debug" ? "Release" : "Debug", "net10.0");
        }

        var manualRoot = Path.Combine(webBin, "manual");
        foreach (var rel in new[] { "instrukcja/index.html", "instrukcja/nowosci.html", "instrukcja/slownik.html", "regulamin.html", "prywatnosc.html", "css/manual.css", "js/manual.js", "js/manual-index.js", "img/logo.svg" })
        {
            var full = Path.Combine(manualRoot, rel);
            Assert.True(File.Exists(full), $"Brak pliku lokalnej instrukcji w wyjściu: manual/{rel}");
            Assert.True(new FileInfo(full).Length > 0, $"Pusty plik lokalnej instrukcji: manual/{rel}");
        }

        Assert.NotEmpty(Directory.GetFiles(Path.Combine(manualRoot, "img", "instrukcja"), "*.webp"));
    }
}
