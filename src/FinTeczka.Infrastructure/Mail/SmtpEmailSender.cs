using System.Net;
using System.Net.Mail;
using System.Net.Mime;
using System.Text;
using System.Text.RegularExpressions;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;

namespace FinTeczka.Infrastructure.Mail;

/// <summary>Wysyłka przez SMTP (System.Net.Mail): STARTTLS na porcie 587 albo bez szyfrowania (np. przekaźnik w sieci domowej).</summary>
public sealed partial class SmtpEmailSender : IEmailSender
{
    public async Task SendAsync(SmtpSettings smtp, EmailMessage message, CancellationToken ct = default)
    {
        // To samo sprawdzenie co przy zapisie adresu (sam MailAddress.TryCreate przyjmuje też np. „Jan <jan@example.com>” albo „jan@localhost”).
        if (!EmailAddresses.IsValid(message.ToAddress))
        {
            throw new EmailAddressRejectedException(message.ToAddress, string.IsNullOrWhiteSpace(message.ToAddress) ? "brak adresu" : "niepoprawny adres");
        }

        using var mail = Build(smtp, message);
        using var client = new SmtpClient(smtp.Host, smtp.Port)
        {
            EnableSsl = smtp.UseTls,
            DeliveryMethod = SmtpDeliveryMethod.Network,
            Timeout = 30_000,
        };
        if (!string.IsNullOrEmpty(smtp.UserName))
        {
            client.Credentials = new NetworkCredential(smtp.UserName, smtp.Password);
        }

        try
        {
            await client.SendMailAsync(mail, ct);
        }
        catch (SmtpFailedRecipientException ex) when (IsPermanentAddressFailure(ex.StatusCode, ex.Message))
        {
            // Adres odrzucony na stałe (np. 550 5.1.1 - skrzynka nie istnieje); pozostałe odmowy - jak chwilowe problemy, warto ponowić.
            throw new EmailAddressRejectedException(message.ToAddress, ex.Message, ex);
        }
    }

    /// <summary>
    /// Czy odmowa przy RCPT dotyczy samego adresu i jest trwała: kod rozszerzony 5.1.x (adres - brak skrzynki, zła domena) albo 5.2.x
    /// (skrzynka - wyłączona, pełna), a bez kodu rozszerzonego 550-553. Odmowy z powodu polityki serwera (5.7.x, np. „550 5.7.1 Relaying
    /// denied” przy złych ustawieniach poczty) i pozostałe nie świadczą o złym adresie - powiadomienie czerwonej teczki nie może ich liczyć
    /// jak ostrzeżenia, którego skrzynka nie przyjmie (teczka wyszłaby po naprawie poczty bez żadnego ostrzeżenia).
    /// </summary>
    internal static bool IsPermanentAddressFailure(SmtpStatusCode status, string response)
    {
        if ((int)status < 500)
        {
            return false; // 4xx - chwilowe
        }

        var enhanced = EnhancedStatusCode().Match(response);
        return enhanced.Success ? enhanced.Groups[1].Value is "1" or "2" : (int)status is >= 550 and <= 553;
    }

    /// <summary>Kod rozszerzony (RFC 3463) z odpowiedzi serwera, np. „5.7.1” - bez fragmentów adresów IP („10.5.1.2”).</summary>
    [GeneratedRegex(@"(?<![\d.])5\.(\d{1,3})\.\d{1,3}(?![\d.])", RegexOptions.CultureInvariant)]
    private static partial Regex EnhancedStatusCode();

    /// <summary>
    /// Najdłuższa linia treści w bajtach UTF-8. SMTP i format wiadomości (RFC 5321, 5322) dopuszczają 998 bajtów bez CRLF, a w trybie 8bit
    /// nic linii nie łamie - dłuższą serwery odrzucają (np. Exim) albo łamią same w przypadkowym miejscu (np. Postfix, psując podpis DKIM).
    /// </summary>
    internal const int MaxLineBytes = 900;

    /// <summary>
    /// Wiadomość tak, żeby filtry antyspamowe jej nie odrzucały: własny Message-ID (System.Net.Mail go nie dodaje, a nie każdy serwer dopisuje),
    /// treść jako zwykły tekst UTF-8 (8bit) z końcami wierszy CRLF - domyślne base64 ukrywa link (filtry traktują to jak maskowanie treści),
    /// a wbudowane quoted-printable koduje końce wierszy i łamie linki - oraz znacznik wiadomości automatycznej. Zbyt długie linie (np. osobista
    /// wiadomość do bliskich wpisana jednym akapitem) są łamane przed wysłaniem (<see cref="WrapLongLines"/>). Wiadomość z wersją HTML niesie
    /// obie wersje (multipart/alternative: najpierw tekst, potem HTML - program pocztowy wybiera ostatnią, którą umie pokazać), obie tak samo
    /// w UTF-8 (8bit) i z łamaniem długich linii.
    /// </summary>
    internal static MailMessage Build(SmtpSettings smtp, EmailMessage message)
    {
        var mail = new MailMessage
        {
            From = new MailAddress(smtp.FromAddress, smtp.FromName, Encoding.UTF8),
            Subject = message.Subject,
            SubjectEncoding = Encoding.UTF8,
        };
        var text = WrapLongLines(message.Body.ReplaceLineEndings("\r\n"));
        if (message.HtmlBody is { Length: > 0 } html)
        {
            mail.AlternateViews.Add(View(text, MediaTypeNames.Text.Plain));
            mail.AlternateViews.Add(View(WrapLongLines(html.ReplaceLineEndings("\r\n")), MediaTypeNames.Text.Html));
        }
        else
        {
            (mail.Body, mail.BodyEncoding, mail.BodyTransferEncoding, mail.IsBodyHtml) = (text, Encoding.UTF8, TransferEncoding.EightBit, false);
        }

        mail.To.Add(new MailAddress(message.ToAddress, message.ToName, Encoding.UTF8));
        var domain = smtp.FromAddress[(smtp.FromAddress.LastIndexOf('@') + 1)..];
        mail.Headers.Add("Message-ID", $"<{Guid.NewGuid():N}@{domain}>");
        mail.Headers.Add("Auto-Submitted", "auto-generated");
        foreach (var attachment in message.Attachments)
        {
            var item = new Attachment(new MemoryStream(attachment.Content), attachment.FileName, attachment.ContentType);
            if (item.ContentDisposition is { } disposition)
            {
                disposition.FileName = attachment.FileName;
                disposition.DispositionType = DispositionTypeNames.Attachment;
            }

            mail.Attachments.Add(item);
        }

        return mail;
    }

    private static AlternateView View(string content, string mediaType)
    {
        var view = AlternateView.CreateAlternateViewFromString(content, Encoding.UTF8, mediaType);
        view.TransferEncoding = TransferEncoding.EightBit;
        return view;
    }

    /// <summary>
    /// Linie dłuższe niż <see cref="MaxLineBytes"/> dzielone przed wysłaniem: po końcu zdania, a bez niego na ostatniej spacji (w drugiej
    /// połowie limitu, żeby kawałki nie były drobne); słowo dłuższe niż limit - na granicy znaku. Krótsze linie, w tym linki, bez zmian.
    /// </summary>
    internal static string WrapLongLines(string text)
    {
        if (Encoding.UTF8.GetByteCount(text) <= MaxLineBytes)
        {
            return text;
        }

        var result = new StringBuilder(text.Length + 16);
        var lines = text.Split("\r\n");
        for (var n = 0; n < lines.Length; n++)
        {
            var rest = lines[n];
            while (Encoding.UTF8.GetByteCount(rest) > MaxLineBytes)
            {
                var fit = FittingLength(rest);
                var cut = BreakBefore(rest, fit);
                result.Append(rest.AsSpan(0, cut).TrimEnd(' ')).Append("\r\n");
                rest = rest[cut..].TrimStart(' ');
            }

            result.Append(rest);
            if (n < lines.Length - 1)
            {
                result.Append("\r\n");
            }
        }

        return result.ToString();
    }

    /// <summary>Najwięcej znaków od początku, które mieszczą się w limicie bajtów (bez rozdzielania pary zastępczej, np. emoji).</summary>
    private static int FittingLength(string line)
    {
        var bytes = 0;
        for (var i = 0; i < line.Length; i++)
        {
            var pair = char.IsHighSurrogate(line[i]) && i + 1 < line.Length && char.IsLowSurrogate(line[i + 1]);
            bytes += pair ? 4 : line[i] < 0x80 ? 1 : line[i] < 0x800 ? 2 : 3;
            if (bytes > MaxLineBytes)
            {
                return i;
            }

            i += pair ? 1 : 0;
        }

        return line.Length;
    }

    /// <summary>Miejsce podziału w obrębie <paramref name="fit"/> znaków: spacja po końcu zdania, inna spacja, a bez spacji - sam limit.</summary>
    private static int BreakBefore(string line, int fit)
    {
        int? space = null;
        for (var i = Math.Min(fit, line.Length - 1); i >= fit / 2; i--)
        {
            if (line[i] != ' ')
            {
                continue;
            }

            if (i > 0 && line[i - 1] is '.' or '!' or '?' or '…')
            {
                return i;
            }

            space ??= i;
        }

        return space ?? fit;
    }
}
