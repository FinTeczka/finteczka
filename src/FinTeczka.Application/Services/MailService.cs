using System.Globalization;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Settings;

namespace FinTeczka.Application.Services;

/// <param name="Html">Wiadomości wychodzą z wersją HTML obok tekstowej; false - sam tekst.</param>
public sealed record MailSettingsView(string? Host, int Port, bool UseTls, string? UserName, bool PasswordSet, string? FromAddress, string? FromName, string? PublicUrl,
    bool Html = true)
{
    public bool IsConfigured => Host is not null && FromAddress is not null;
}

/// <param name="Password">null - bez zmian, pusty - usuń zapisane hasło.</param>
/// <param name="Html">Wiadomości z wersją HTML obok tekstowej; false - sam tekst (gdyby HTML przestał dochodzić).</param>
public sealed record MailSettingsInput(string? Host, int Port, bool UseTls, string? UserName, string? Password, string? FromAddress, string? FromName, string? PublicUrl,
    bool Html = true);

/// <summary>Poczta wychodząca instancji (ustawia administrator) i publiczny adres aplikacji do linków w mailach.</summary>
public sealed class MailService(ISettingsRepository settings, IUserRepository users, ISecretProtector protector, IEmailSender sender)
{
    internal const string PasswordPurpose = "FinTeczka.Mail.SmtpPassword";

    public async Task<MailSettingsView> GetSettingsAsync(CancellationToken ct = default)
    {
        var all = await settings.GetAllAsync(ct);
        string? Get(string key) => all.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;
        return new MailSettingsView(Get(SettingKeys.SmtpHost),
            int.TryParse(Get(SettingKeys.SmtpPort), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) ? port : 587,
            Get(SettingKeys.SmtpTls) != "0", Get(SettingKeys.SmtpUser), Get(SettingKeys.SmtpPassword) is not null,
            Get(SettingKeys.MailFrom), Get(SettingKeys.MailFromName), Get(SettingKeys.PublicUrl), Get(SettingKeys.MailHtml) != "0");
    }

    public async Task SaveSettingsAsync(Guid adminId, MailSettingsInput input, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, adminId, ct);
        var host = input.Host?.Trim() ?? string.Empty;
        var from = input.FromAddress?.Trim() ?? string.Empty;
        if (host.Length > 0 && (host.Length > 200 || host.Any(char.IsWhiteSpace)))
        {
            throw new DomainException("Podaj sam adres serwera SMTP, np. smtp.gmail.com.");
        }

        if (input.Port is < 1 or > 65535)
        {
            throw new DomainException("Port SMTP to liczba od 1 do 65535 (zwykle 587).");
        }

        if (host.Length > 0 && !IsEmail(from))
        {
            throw new DomainException("Podaj poprawny adres nadawcy (np. ten sam co login do poczty).");
        }

        var publicUrl = NormalizePublicUrl(input.PublicUrl);
        await settings.SetAsync(SettingKeys.SmtpHost, host, ct);
        await settings.SetAsync(SettingKeys.SmtpPort, input.Port.ToString(CultureInfo.InvariantCulture), ct);
        await settings.SetAsync(SettingKeys.SmtpTls, input.UseTls ? "1" : "0", ct);
        await settings.SetAsync(SettingKeys.SmtpUser, input.UserName?.Trim() ?? string.Empty, ct);
        await settings.SetAsync(SettingKeys.MailFrom, from, ct);
        await settings.SetAsync(SettingKeys.MailFromName, input.FromName?.Trim() ?? string.Empty, ct);
        await settings.SetAsync(SettingKeys.PublicUrl, publicUrl ?? string.Empty, ct);
        await settings.SetAsync(SettingKeys.MailHtml, input.Html ? "1" : "0", ct);
        if (input.Password is not null)
        {
            await settings.SetAsync(SettingKeys.SmtpPassword, input.Password.Length == 0 ? string.Empty : protector.Protect(PasswordPurpose, input.Password), ct);
        }
    }

    /// <summary>Ustawienia SMTP z odszyfrowanym hasłem (null - poczta nieskonfigurowana).</summary>
    public async Task<SmtpSettings?> GetSmtpAsync(CancellationToken ct = default) => await GetSmtpAsync(await GetSettingsAsync(ct), ct);

    private async Task<SmtpSettings?> GetSmtpAsync(MailSettingsView view, CancellationToken ct)
    {
        if (!view.IsConfigured)
        {
            return null;
        }

        var password = await settings.GetAsync(SettingKeys.SmtpPassword, ct) is { Length: > 0 } stored ? protector.Unprotect(PasswordPurpose, stored) : null;
        return new SmtpSettings(view.Host!, view.Port, view.UseTls, view.UserName, password, view.FromAddress!, view.FromName ?? "FinTeczka");
    }

    /// <summary>Adres aplikacji z internetu bez końcowego ukośnika (null - nie ustawiono).</summary>
    public async Task<string?> GetPublicUrlAsync(CancellationToken ct = default) =>
        (await GetSettingsAsync(ct)).PublicUrl?.TrimEnd('/');

    /// <summary>
    /// Wysyła wiadomość. Przy włączonym HTML (domyślnie) dostaje ona obok treści tekstowej wersję HTML w stylistyce strony
    /// (<see cref="EmailHtml"/>) - o ile sama jej nie niesie.
    /// </summary>
    public async Task SendAsync(EmailMessage message, CancellationToken ct = default)
    {
        var view = await GetSettingsAsync(ct);
        var smtp = await GetSmtpAsync(view, ct) ?? throw new DomainException("Poczta wychodząca nie jest skonfigurowana (Ustawienia → Serwer i poczta).");
        await sender.SendAsync(smtp, view.Html && message.HtmlBody is null ? message with { HtmlBody = EmailHtml.Render(message.Subject, message.Body) } : message, ct);
    }

    /// <summary>Wiadomość próbna na adres e-mail administratora z profilu.</summary>
    public async Task<string> SendTestAsync(Guid adminId, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, adminId, ct);
        var admin = await users.GetByIdAsync(adminId, ct);
        if (admin?.Email is not { Length: > 0 } email)
        {
            throw new DomainException("Wpisz swój adres e-mail w profilu - tam wyślę wiadomość próbną.");
        }

        await SendAsync(new EmailMessage(email, admin.DisplayName, "FinTeczka: wiadomość próbna",
            "Poczta wychodząca FinTeczki działa - ta wiadomość przyszła z ustawień administratora.\n\nPowiadomienia czerwonej teczki będą wysyłane z tego serwera."), ct);
        return email;
    }

    /// <summary>Adres e-mail - to samo sprawdzenie co w profilu i przy wysyłce (<see cref="EmailAddresses.IsValid"/>).</summary>
    public static bool IsEmail(string? address) => EmailAddresses.IsValid(address);

    /// <summary>Adres http(s) bez zapytania i fragmentu, bez końcowego ukośnika; pusty - null.</summary>
    public static string? NormalizePublicUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") || uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            throw new DomainException("Adres aplikacji to pełny adres strony, np. https://finteczka.example.pl.");
        }

        return uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }
}
