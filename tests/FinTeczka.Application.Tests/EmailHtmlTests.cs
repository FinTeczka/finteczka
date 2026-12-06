using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;

namespace FinTeczka.Application.Tests;

/// <summary>Wersja HTML wiadomości e-mail budowana z treści tekstowej i przełącznik w ustawieniach poczty.</summary>
public class EmailHtmlTests
{
    private const string Body = """
        Anna, dzień dobry.

        Jan wskazuje Cię jako zaufaną osobę w aplikacji FinTeczka, w której prowadzi „czerwoną teczkę” - zestawienie finansów, kont, polis,
        dokumentów i ważnych kontaktów na trudną chwilę.

        Teczka jest pod osobistym linkiem:
        https://finteczka.example.com/teczka/abc_DEF-123

        Pytania:
        1. Imię psa <Burka>
        2. Miasto & ulica
        - pierwsza sprawa
        - druga sprawa

        Więcej na https://finteczka.example.com/pomoc. Krótka linia
        i druga krótka.
        """;

    [Fact]
    public void Html_version_is_laid_out_from_the_text_body_in_the_style_of_the_site()
    {
        var html = EmailHtml.Render("FinTeczka: potwierdź, że wszystko w porządku", Body);

        // Nagłówek z napisem, tytuł z tematu bez przedrostka (nazwa jest w nagłówku), stopka; kolory i czcionka strony.
        Assert.Contains("Fin<span style=\"color:#93C5FD;\">Teczka</span>", html, StringComparison.Ordinal);
        Assert.Contains(">Potwierdź, że wszystko w porządku</h1>", html, StringComparison.Ordinal);
        Assert.Contains(EmailHtml.Footer, html, StringComparison.Ordinal);
        Assert.Contains("background-color:#F0EFEA", html, StringComparison.Ordinal);
        Assert.Contains("font-family:Barlow,'Segoe UI'", html, StringComparison.Ordinal);
        // Akapit zawinięty w tekście jest w HTML jednym akapitem; po krótkiej linii zostaje złamanie wiersza.
        Assert.Contains("kont, polis,\ndokumentów i ważnych kontaktów na trudną chwilę.</p>", html, StringComparison.Ordinal);
        Assert.Contains("Krótka linia<br>\ni druga krótka.</p>", html, StringComparison.Ordinal);
        // Wiersz zakończony zdaniem zostaje osobnym wierszem, choć jest długi (np. wiadomość osobista pisana przez właściciela).
        var note = EmailHtml.Render("Temat", "Aniu, wszystko, co ważne, jest w tej teczce. Zacznij od sekcji „Pierwsze kroki”.\nDbaj o siebie.");
        Assert.Contains("Zacznij od sekcji „Pierwsze kroki”.<br>\nDbaj o siebie.</p>", note, StringComparison.Ordinal);
        // Link w osobnym wierszu: przycisk z nazwą celu i pełny adres pod nim - widoczny i do skopiowania.
        Assert.Contains(">Otwórz czerwoną teczkę</a>", html, StringComparison.Ordinal);
        Assert.Equal(2, html.Split("href=\"https://finteczka.example.com/teczka/abc_DEF-123\"").Length - 1);
        Assert.Contains(">https://finteczka.example.com/teczka/abc_DEF-123</a>", html, StringComparison.Ordinal);
        // Adres w zdaniu staje się linkiem bez kropki kończącej zdanie.
        Assert.Contains("<a href=\"https://finteczka.example.com/pomoc\" style=\"color:#1D3B6E;\">https://finteczka.example.com/pomoc</a>. Krótka linia", html, StringComparison.Ordinal);
        // Wyliczenia: numerowane i punktowane - osobne listy; znaki HTML z treści są unieszkodliwione.
        Assert.Contains("<ol ", html, StringComparison.Ordinal);
        Assert.Contains("<li style=\"margin:0 0 4px;\">Imię psa &lt;Burka&gt;</li>", html, StringComparison.Ordinal);
        Assert.Contains("<li style=\"margin:0 0 4px;\">Miasto &amp; ulica</li>", html, StringComparison.Ordinal);
        Assert.Contains("<ul ", html, StringComparison.Ordinal);
        Assert.Contains("<li style=\"margin:0 0 4px;\">druga sprawa</li>", html, StringComparison.Ordinal);
        // Nic do pobrania z sieci: bez obrazów, arkuszy stylów i skryptów (serwer bywa w sieci prywatnej, a filtry oceniają to źle).
        foreach (var forbidden in new[] { "<img", "<link", "<script", "url(", "@import", "src=" })
        {
            Assert.DoesNotContain(forbidden, html, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("https://finteczka.example.com/teczka/jestem/abc", "Potwierdzam - wszystko w porządku")]
    [InlineData("https://finteczka.example.com/teczka/zablokuj/abc", "Zablokuj dostęp do teczki")]
    [InlineData("https://finteczka.example.com/teczka/abc", "Otwórz czerwoną teczkę")]
    [InlineData("https://finteczka.example.com/instruments/abc", "Otwórz w FinTeczce")]
    public void Button_is_named_after_the_page_the_link_opens(string url, string label) => Assert.Equal(label, EmailHtml.ActionLabel(url));

    [Theory]
    [InlineData("FinTeczka: wiadomość próbna", "Wiadomość próbna")]
    [InlineData("[PRÓBA] Jan - czerwona teczka", "[PRÓBA] Jan - czerwona teczka")]
    [InlineData("finteczka:", "FinTeczka")]
    public void Heading_is_the_subject_without_the_program_name(string subject, string heading) => Assert.Equal(heading, EmailHtml.Heading(subject));

    [Fact]
    public async Task Messages_carry_the_html_version_unless_the_administrator_turns_it_off()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        await host.Users.UpdateProfileAsync(admin.Id, "Administrator", "admin@example.com", "auto");
        var mail = host.Get<MailService>();
        var input = new MailSettingsInput("smtp.example.com", 587, true, null, null, "finteczka@example.com", "FinTeczka", null);

        // Domyślnie: obok niezmienionej treści tekstowej wersja HTML.
        await mail.SaveSettingsAsync(admin.Id, input);
        Assert.True((await mail.GetSettingsAsync()).Html);
        await mail.SendTestAsync(admin.Id);
        var sent = Assert.Single(host.Mail.Sent);
        Assert.StartsWith("Poczta wychodząca FinTeczki działa", sent.Body, StringComparison.Ordinal);
        Assert.Contains(">Wiadomość próbna</h1>", sent.HtmlBody, StringComparison.Ordinal);
        Assert.Contains("Poczta wychodząca FinTeczki działa", sent.HtmlBody, StringComparison.Ordinal);

        // Wyłączone: sam tekst, jak dotąd. Wiadomość z własną wersją HTML nie jest przerabiana.
        await mail.SaveSettingsAsync(admin.Id, input with { Html = false });
        Assert.False((await mail.GetSettingsAsync()).Html);
        await mail.SendTestAsync(admin.Id);
        Assert.Null(host.Mail.Sent[1].HtmlBody);
        await mail.SaveSettingsAsync(admin.Id, input);
        await mail.SendAsync(new EmailMessage("anna@example.com", "Anna", "Temat", "Treść") { HtmlBody = "<p>własna</p>" });
        Assert.Equal("<p>własna</p>", host.Mail.Sent[2].HtmlBody);
    }
}
