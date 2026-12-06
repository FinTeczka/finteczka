using FinTeczka.Domain.RedFolder;

namespace FinTeczka.Application.Abstractions;

public interface IRedFolderAlertRepository
{
    Task<RedFolderAlert?> GetAlertAsync(Guid ownerUserId, CancellationToken ct = default);
    Task<IReadOnlyList<RedFolderAlert>> GetEnabledAlertsAsync(CancellationToken ct = default);
    Task<RedFolderAlert?> FindAlertByCheckInTokenAsync(string tokenHash, CancellationToken ct = default);
    /// <summary>
    /// Dodaje albo zastępuje ustawienia (klucz: Id) - tylko nowy wiersz z formularza właściciela; zmiany istniejącego przez
    /// <see cref="UpdateAlertAsync"/> (zapis całej kopii cofa zmiany zrobione od jej odczytu).
    /// </summary>
    Task UpsertAlertAsync(RedFolderAlert alert, CancellationToken ct = default);
    /// <summary>
    /// Zmiana bieżącego wiersza ustawień w jednej transakcji z blokadą zapisu - zadanie w tle nie cofa zmian właściciela zrobionych
    /// w trakcie przebiegu (potwierdzenie, wyłączenie, unieważnienie linków).
    /// </summary>
    Task UpdateAlertAsync(Guid alertId, Action<RedFolderAlert> change, CancellationToken ct = default);

    Task<IReadOnlyList<RedFolderRecipient>> GetRecipientsAsync(Guid ownerUserId, CancellationToken ct = default);

    /// <summary>
    /// Osoby wszystkich właścicieli z odpowiedziami w dawnym zapisie kluczem serwera (<see cref="RedFolderRecipient.AnswersProtected"/>) - jednym
    /// zapytaniem, w kolejności jak <see cref="GetRecipientsAsync"/> (sprawdzanie i ponowne szyfrowanie sekretów serwera).
    /// </summary>
    Task<IReadOnlyList<RedFolderRecipient>> GetRecipientsWithProtectedAnswersAsync(CancellationToken ct = default);
    Task<RedFolderRecipient?> FindRecipientByAccessTokenAsync(string tokenHash, CancellationToken ct = default);
    Task<RedFolderRecipient?> FindRecipientByBlockTokenAsync(string tokenHash, CancellationToken ct = default);
    /// <summary>
    /// Dodaje albo zastępuje osobę (klucz: Id) - tylko zapis formularza właściciela. Zadania w tle i strony pod linkami zmieniają pola bieżącego
    /// wiersza (<see cref="UpdateRecipientAsync"/>): zapis całej, nieaktualnej kopii dodawał usuniętą osobę i cofał zmiany zrobione od jej odczytu.
    /// </summary>
    Task UpsertRecipientAsync(RedFolderRecipient recipient, CancellationToken ct = default);
    /// <summary>
    /// Zmiana bieżącego wiersza osoby w jednej transakcji z blokadą zapisu (odczyt i zapis razem) - równoległe żądania, np. odpowiedzi
    /// na pytania, nie gubią nawzajem zmian. Wynik - stan po zmianie; null - nie ma takiej osoby.
    /// </summary>
    Task<RedFolderRecipient?> UpdateRecipientAsync(Guid recipientId, Action<RedFolderRecipient> change, CancellationToken ct = default);
    Task DeleteRecipientAsync(Guid ownerUserId, Guid recipientId, CancellationToken ct = default);

    /// <summary>PDF przygotowany zawczasu dla osoby (null - brak).</summary>
    Task<RedFolderPreparedPdf?> GetDeliveryAsync(Guid recipientId, CancellationToken ct = default);
    /// <summary>Skróty danych przygotowanych PDF właściciela - bez samych plików (sprawdzanie, czy trzeba przygotować od nowa).</summary>
    Task<IReadOnlyList<(Guid RecipientId, string SourceStamp, DateTime PreparedAtUtc)>> GetDeliveryStampsAsync(Guid ownerUserId, CancellationToken ct = default);
    Task UpsertDeliveryAsync(RedFolderPreparedPdf delivery, CancellationToken ct = default);
    /// <summary>Pusta teczka próbna osoby (null - brak).</summary>
    Task<RedFolderTestPdf?> GetTestPdfAsync(Guid recipientId, CancellationToken ct = default);
    Task UpsertTestPdfAsync(RedFolderTestPdf testPdf, CancellationToken ct = default);

    /// <summary>Osoby wszystkich właścicieli z teczką próbną zaplanowaną najpóźniej na <paramref name="nowUtc"/>.</summary>
    Task<IReadOnlyList<RedFolderRecipient>> GetDueTestsAsync(DateTime nowUtc, CancellationToken ct = default);

    /// <summary>Usuwa przygotowane PDF osób spoza listy (usunięte osoby).</summary>
    Task DeleteDeliveriesAsync(Guid ownerUserId, IReadOnlyCollection<Guid> keepRecipientIds, CancellationToken ct = default);

    Task AddEventAsync(RedFolderAlertEvent alertEvent, CancellationToken ct = default);
    /// <summary>Ostatnie wpisy dziennika (od najnowszego).</summary>
    Task<IReadOnlyList<RedFolderAlertEvent>> GetEventsAsync(Guid ownerUserId, int take, CancellationToken ct = default);
}

/// <summary>Serwer poczty wychodzącej (SMTP z STARTTLS, np. Gmail z hasłem aplikacji, port 587).</summary>
public sealed record SmtpSettings(string Host, int Port, bool UseTls, string? UserName, string? Password, string FromAddress, string FromName);

public sealed record EmailAttachment(string FileName, string ContentType, byte[] Content);

/// <summary>
/// Wiadomość e-mail: treść tekstowa (czytelna w każdym programie pocztowym) i - opcjonalnie - ta sama treść w HTML. Z obiema wersjami
/// wiadomość wychodzi jako multipart/alternative: program pocztowy pokazuje HTML, a prosty czytnik albo filtr bierze tekst.
/// </summary>
public sealed record EmailMessage(string ToAddress, string ToName, string Subject, string Body)
{
    public IReadOnlyList<EmailAttachment> Attachments { get; init; } = [];

    /// <summary>Wersja HTML treści; null - wiadomość tylko tekstowa. Dodaje ją <c>MailService</c> według ustawień poczty.</summary>
    public string? HtmlBody { get; init; }
}

public interface IEmailSender
{
    /// <exception cref="EmailAddressRejectedException">Adres odbiorcy niepoprawny albo odrzucony przez serwer na stałe.</exception>
    Task SendAsync(SmtpSettings smtp, EmailMessage message, CancellationToken ct = default);
}

/// <summary>
/// Adres odbiorcy jest niepoprawny albo serwer poczty odrzucił go na stałe (np. skrzynka nie istnieje) - ponowienie nic nie da. Komunikat bez
/// adresu (wyjątek może trafić do logu aplikacji, a adresy są w bazie zaszyfrowane) - adres w <see cref="Address"/>.
/// </summary>
public sealed class EmailAddressRejectedException(string address, string reason, Exception? inner = null)
    : Exception($"Adres odbiorcy odrzucony: {reason}", inner)
{
    public string Address { get; } = address;
    public string Reason { get; } = reason;
}

/// <summary>Szyfrowanie sekretów zapisywanych w bazie (hasło SMTP, odpowiedzi zaufanych osób) - klucze poza bazą danych.</summary>
public interface ISecretProtector
{
    string Protect(string purpose, string plaintext);

    /// <summary>Odszyfrowany tekst albo null, gdy nie da się go odczytać (np. utracone klucze).</summary>
    string? Unprotect(string purpose, string protectedText);
}
