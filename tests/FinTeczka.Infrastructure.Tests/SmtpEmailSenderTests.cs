using System.Net.Mail;
using System.Text;
using FinTeczka.Application.Abstractions;
using FinTeczka.Infrastructure.Mail;

namespace FinTeczka.Infrastructure.Tests;

/// <summary>Wiadomość zapisana do katalogu (bez serwera poczty) - nagłówki i treść, które oceniają filtry antyspamowe.</summary>
public sealed class SmtpEmailSenderTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"finteczka-mail-{Guid.NewGuid():N}");

    public SmtpEmailSenderTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private string Render(EmailMessage message)
    {
        using var mail = SmtpEmailSender.Build(new SmtpSettings("smtp.example.com", 587, true, null, null, "finteczka@example.com", "FinTeczka"), message);
        using var client = new SmtpClient { DeliveryMethod = SmtpDeliveryMethod.SpecifiedPickupDirectory, PickupDirectoryLocation = _directory };
        client.Send(mail);
        return File.ReadAllText(Assert.Single(Directory.GetFiles(_directory)), Encoding.UTF8);
    }

    [Theory]
    [InlineData(SmtpStatusCode.MailboxUnavailable, "5.1.1 <jan@example.com>: Recipient address rejected: User unknown", true)]
    [InlineData(SmtpStatusCode.MailboxUnavailable, "5.2.1 The email account that you tried to reach is disabled.", true)]
    [InlineData(SmtpStatusCode.ExceededStorageAllocation, "5.2.2 Mailbox full", true)]
    [InlineData(SmtpStatusCode.MailboxUnavailable, "No such user here", true)]
    [InlineData(SmtpStatusCode.MailboxUnavailable, "Access denied for 10.5.1.2", true)]
    [InlineData(SmtpStatusCode.MailboxUnavailable, "5.7.1 Relaying denied", false)]
    [InlineData(SmtpStatusCode.MailboxNameNotAllowed, "5.7.0 Authentication required", false)]
    [InlineData(SmtpStatusCode.MailboxBusy, "4.2.0 Try again later", false)]
    public void Only_rejections_of_the_address_itself_count_as_permanent_and_policy_refusals_are_retried(SmtpStatusCode status, string response, bool permanent) =>
        Assert.Equal(permanent, SmtpEmailSender.IsPermanentAddressFailure(status, $"Mailbox unavailable. The server response was: {response}"));

    [Theory]
    [InlineData("", "brak adresu")]
    [InlineData("   ", "brak adresu")]
    [InlineData("Jan <jan@example.com>", "niepoprawny adres")] // sam MailAddress.TryCreate przyjmuje nazwę wyświetlaną
    [InlineData("jan@localhost", "niepoprawny adres")] // domena bez kropki - jak przy zapisie adresu
    public async Task Address_refused_by_the_common_check_is_rejected_before_connecting_to_the_server(string address, string reason)
    {
        // Serwer pod adresem lokalnym bez nasłuchu - gdyby sprawdzenie przepuściło adres, wysyłka skończyłaby się innym błędem (odmowa połączenia).
        var smtp = new SmtpSettings("127.0.0.1", 1, false, null, null, "finteczka@example.com", "FinTeczka");
        var rejected = await Assert.ThrowsAsync<EmailAddressRejectedException>(() =>
            new SmtpEmailSender().SendAsync(smtp, new EmailMessage(address, "Jan", "Temat", "Treść")));
        Assert.Equal((address, reason), (rejected.Address, rejected.Reason));
    }

    [Fact]
    public void Message_has_its_own_id_and_a_readable_plain_text_body_with_the_link_on_one_line()
    {
        var raw = Render(new EmailMessage("anna@example.com", "Anna", "[PRÓBA] Jan - czerwona teczka",
            "Teczka jest pod osobistym linkiem:\nhttps://finteczka.example.com/teczka/abc_DEF-123\n\nŻółta gęś."));

        Assert.Matches(@"Message-ID: <[0-9a-f]{32}@example\.com>", raw);
        Assert.Contains("Auto-Submitted: auto-generated", raw, StringComparison.Ordinal);
        Assert.Contains("Content-Transfer-Encoding: 8bit", raw, StringComparison.Ordinal);
        Assert.Contains("\r\nhttps://finteczka.example.com/teczka/abc_DEF-123\r\n", raw, StringComparison.Ordinal);
        Assert.Contains("Żółta gęś.", raw, StringComparison.Ordinal);
    }

    [Fact]
    public void Message_with_an_html_version_carries_both_versions_readable_and_within_the_line_limit()
    {
        var longParagraph = string.Join(' ', Enumerable.Repeat("Zażółć gęślą jaźń i jeszcze jedno zdanie.", 60)); // ok. 2600 bajtów w jednej linii
        var raw = Render(new EmailMessage("anna@example.com", "Anna", "Jan - czerwona teczka",
            "Teczka jest pod osobistym linkiem:\nhttps://finteczka.example.com/teczka/abc_DEF-123")
        {
            HtmlBody = $"<html><body><p>{longParagraph}</p>\n<a href=\"https://finteczka.example.com/teczka/abc_DEF-123\">Otwórz czerwoną teczkę</a></body></html>",
        });

        // Jedna wiadomość z dwiema wersjami: najpierw tekst, potem HTML - obie w UTF-8 bez kodowania ukrywającego treść przed filtrami.
        Assert.Contains("multipart/alternative", raw, StringComparison.OrdinalIgnoreCase);
        var plain = raw.IndexOf("text/plain", StringComparison.OrdinalIgnoreCase);
        var html = raw.IndexOf("text/html", StringComparison.OrdinalIgnoreCase);
        Assert.True(plain > 0 && html > plain);
        Assert.Equal(2, raw.Split("Content-Transfer-Encoding: 8bit").Length - 1);
        Assert.DoesNotContain("base64", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("quoted-printable", raw, StringComparison.OrdinalIgnoreCase);
        Assert.Matches(@"Message-ID: <[0-9a-f]{32}@example\.com>", raw);
        // Link czytelny w obu wersjach, polskie znaki wprost, a długi akapit HTML połamany poniżej limitu linii.
        Assert.Contains("\r\nhttps://finteczka.example.com/teczka/abc_DEF-123", raw, StringComparison.Ordinal);
        Assert.Contains("<a href=\"https://finteczka.example.com/teczka/abc_DEF-123\">Otwórz czerwoną teczkę</a>", raw, StringComparison.Ordinal);
        Assert.All(raw.Split("\r\n"), line => Assert.True(Encoding.UTF8.GetByteCount(line) <= 998, $"linia ma {Encoding.UTF8.GetByteCount(line)} bajtów"));
        Assert.Contains("Zażółć gęślą jaźń", raw, StringComparison.Ordinal);
    }

    [Fact]
    public void Message_with_an_html_version_and_an_attachment_keeps_both_versions_and_the_file()
    {
        var raw = Render(new EmailMessage("anna@example.com", "Anna", "Jan - czerwona teczka", "Teczka jest w załączonym pliku PDF.")
        {
            HtmlBody = "<html><body><p>Teczka jest w załączonym pliku PDF.</p></body></html>",
            Attachments = [new EmailAttachment("czerwona-teczka-2025-10-15.pdf", "application/pdf", [0x25, 0x50, 0x44, 0x46])],
        });

        Assert.Contains("multipart/mixed", raw, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("multipart/alternative", raw, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("czerwona-teczka-2025-10-15.pdf", raw, StringComparison.Ordinal);
        Assert.Contains("<p>Teczka jest w załączonym pliku PDF.</p>", raw, StringComparison.Ordinal);
    }

    [Fact]
    public void Long_paragraph_is_broken_after_sentences_so_no_line_exceeds_the_smtp_limit()
    {
        // Osobista wiadomość do bliskich bywa jednym akapitem (do 2000 znaków) - w trybie 8bit nic nie łamie linii, a SMTP dopuszcza 998 bajtów.
        const string sentence = "Klucz do sejfu jest u notariusza, a hasła są w zielonym zeszycie na półce w gabinecie 🙂. ";
        var paragraph = string.Concat(Enumerable.Repeat(sentence, 23)).TrimEnd();
        var token = new string('x', 1500); // słowo bez spacji dłuższe niż limit
        var raw = Render(new EmailMessage("anna@example.com", "Anna", "Czerwona teczka",
            $"Wiadomość od Jana:\n{paragraph}\n\nhttps://finteczka.example.com/teczka/abc_DEF-123\n{token}"));

        Assert.All(raw.Split("\r\n"), line => Assert.True(Encoding.UTF8.GetByteCount(line) <= 998, $"linia ma {Encoding.UTF8.GetByteCount(line)} bajtów"));
        var lines = raw[(raw.IndexOf("Wiadomość od Jana:", StringComparison.Ordinal) + "Wiadomość od Jana:".Length + 2)..].Split("\r\n");
        var wrapped = lines.TakeWhile(l => l.Length > 0).ToList();
        Assert.True(wrapped.Count > 1);
        Assert.All(wrapped.SkipLast(1), l => Assert.EndsWith(".", l, StringComparison.Ordinal)); // podział po zdaniu, nie w środku
        Assert.Equal(paragraph, string.Join(' ', wrapped));
        Assert.Contains("\r\nhttps://finteczka.example.com/teczka/abc_DEF-123\r\n", raw, StringComparison.Ordinal); // krótkie linie bez zmian
        Assert.Equal(token, string.Concat(lines.SkipWhile(l => !l.StartsWith('x')).TakeWhile(l => l.StartsWith('x'))));
    }

    [Fact]
    public void Attachment_keeps_its_file_name()
    {
        var raw = Render(new EmailMessage("anna@example.com", "Anna", "Czerwona teczka", "Teczka w załączniku.")
        {
            Attachments = [new EmailAttachment("czerwona-teczka.pdf", "application/pdf", [37, 80, 68, 70])],
        });

        Assert.Contains("Content-Disposition: attachment; filename=czerwona-teczka.pdf", raw, StringComparison.Ordinal);
        Assert.Contains("Content-Transfer-Encoding: 8bit", raw, StringComparison.Ordinal);
    }
}
