using System.Globalization;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.RedFolder;
using FinTeczka.Domain.Users;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Application.Services;

public sealed record RedFolderRecipientView(
    Guid Id,
    string Name,
    string Email,
    string Question1,
    string Question2,
    string Question3,
    DateTime? WelcomeSentAtUtc,
    DateTime? NotifiedAtUtc,
    bool HasLink,
    bool LinkIsTest,
    int FailedAttempts,
    DateTime? LockedUntilUtc,
    bool PermanentlyLocked,
    DateTime? AccessRequestedAtUtc,
    DateTime? LastOpenedAtUtc,
    bool AnswersNeeded = false,
    DateTime? TestScheduledAtUtc = null,
    DateTime? TestSentAtUtc = null);

public sealed record RedFolderAlertView(
    bool Enabled,
    int InactivityDays,
    RedFolderDelivery Delivery,
    int GraceHours,
    string? Message,
    DateTime? TriggeredAtUtc,
    DateTime LastActivityUtc,
    DateTime? DeadlineUtc,
    DateTime? LastWarningAtUtc,
    string? OwnerEmail,
    bool MailConfigured,
    bool PublicUrlSet,
    IReadOnlyList<RedFolderRecipientView> Recipients,
    IReadOnlyList<RedFolderAlertEvent> Events,
    bool Encrypted = false,
    DateTime? PreparedAtUtc = null);

public sealed record RedFolderAlertInput(bool Enabled, int InactivityDays, RedFolderDelivery Delivery, int GraceHours, string? Message);

/// <param name="Answer1">Przy edycji puste odpowiedzi - bez zmian (wszystkie trzy albo żadna).</param>
public sealed record RedFolderRecipientInput(string Name, string Email, string Question1, string Question2, string Question3, string? Answer1, string? Answer2, string? Answer3);

public enum RedFolderAccessState
{
    Invalid = 0,
    Questions = 1,
    Locked = 2,
    Waiting = 3,
}

/// <summary>Stan strony pod osobistym linkiem (bez danych teczki - tylko pytania).</summary>
/// <param name="IsTest">Link próbny - z „Próby do mnie” wysłanej właścicielowi (ważny 24 godziny) albo z teczki próbnej wysłanej osobie.</param>
/// <param name="IsEmptyTest">Link z teczki próbnej wysłanej samej osobie (ważny 7 dni, pusta teczka) - nie z wiadomości do właściciela.</param>
public sealed record RedFolderAccessPage(RedFolderAccessState State, string OwnerName, string RecipientName, IReadOnlyList<string> Questions, int AttemptsLeft, DateTime? Until, bool IsTest,
    bool IsEmptyTest)
{
    public static readonly RedFolderAccessPage Invalid = new(RedFolderAccessState.Invalid, "", "", [], 0, null, false, false);
}

public enum RedFolderAnswerResult
{
    Invalid = 0,
    Wrong = 1,
    Locked = 2,
    Waiting = 3,
    Granted = 4,
    /// <summary>Odpowiedzi nie da się teraz sprawdzić (nieczytelny sekret serwera albo odpowiedzi) - próba się nie liczy.</summary>
    Unavailable = 5,
}

/// <param name="Ticket">Bilet pobrania PDF (ważny 30 minut) po poprawnych odpowiedziach.</param>
/// <param name="Password">Hasło do pliku PDF - te same odpowiedzi, pokazywane osobie, która je właśnie podała.</param>
public sealed record RedFolderAnswerOutcome(RedFolderAnswerResult Result, int AttemptsLeft = 0, DateTime? Until = null, string? Ticket = null, string? Password = null);

public sealed record RedFolderPdfFile(byte[] Content, string FileName);

/// <summary>
/// Powiadomienie bliskich o czerwonej teczce: po <see cref="RedFolderAlert.InactivityDays"/> dniach bez aktywności właściciela (użycie aplikacji,
/// potwierdzenie z maila) i po ostrzeżeniach 14, 7 i 1 dzień przed terminem zaufane osoby dostają osobisty link (pytania → PDF) albo PDF
/// zaszyfrowany odpowiedziami w załączniku. Strony pod linkami niczego nie zmieniają przy samym otwarciu (skanery poczty otwierają linki same) -
/// zmiany tylko po wysłaniu formularza.
/// </summary>
public sealed class RedFolderAlertService(
    IRedFolderAlertRepository repository,
    IUserRepository users,
    MailService mail,
    ISecretProtector protector,
    RedFolderService redFolder,
    Security.UserKeyStore keyStore,
    Security.UserSecretSealer sealer,
    Security.UserKeyPepper pepper,
    Security.UserKeyOptions keyOptions,
    ISealedDataMigrator sealedData,
    IAppClock clock,
    ILogger<RedFolderAlertService> logger)
{
    internal const string AnswersPurpose = "FinTeczka.RedFolder.Answers";
    private const int MaxRecipients = 10;
    private static readonly TimeSpan LinkLifetime = TimeSpan.FromDays(365);
    private static readonly TimeSpan TestLinkLifetime = TimeSpan.FromHours(24);
    /// <summary>Link z teczki próbnej dla bliskiej osoby - dłużej niż próba do właściciela, bo ta osoba może zajrzeć do poczty po kilku dniach.</summary>
    private static readonly TimeSpan RecipientTestLinkLifetime = TimeSpan.FromDays(7);
    private static readonly TimeSpan MaxTestDelay = TimeSpan.FromDays(366);
    /// <summary>Nieudana teczka próbna: kolejna próba najwcześniej po godzinie, a doba po terminie - odwołanie z wpisem w dzienniku.</summary>
    private static readonly TimeSpan TestRetryInterval = TimeSpan.FromHours(1);
    private static readonly TimeSpan TestRetryLimit = TimeSpan.FromHours(24);

    /// <summary>Rodzaj wiadomości dla osoby: prawdziwa teczka, podgląd wysłany właścicielowi albo zaplanowana próba do samej osoby.</summary>
    private enum MessageKind
    {
        Real,
        OwnerPreview,
        RecipientTest,
    }
    private static readonly TimeSpan TicketLifetime = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan LockDuration = TimeSpan.FromHours(24);
    private static readonly CultureInfo Pl = new("pl-PL");

    // ---------------------------------------------------------------- ustawienia właściciela

    public async Task<RedFolderAlertView> GetAsync(Guid ownerId, CancellationToken ct = default)
    {
        var owner = await users.GetByIdAsync(ownerId, ct) ?? throw new DomainException("Użytkownik nie istnieje.");
        var alert = await repository.GetAlertAsync(ownerId, ct) ?? new RedFolderAlert { OwnerUserId = ownerId };
        var recipients = await repository.GetRecipientsAsync(ownerId, ct);
        var mailSettings = await mail.GetSettingsAsync(ct);
        var since = LastActivity(owner, alert);
        var now = clock.UtcNow;
        return new RedFolderAlertView(alert.Enabled, alert.InactivityDays, alert.Delivery, alert.GraceHours, alert.Message, alert.TriggeredAtUtc, since,
            alert.Enabled && alert.TriggeredAtUtc is null ? since.AddDays(alert.InactivityDays) : null, alert.LastWarningAtUtc, owner.Email,
            mailSettings.IsConfigured, mailSettings.PublicUrl is not null,
            recipients.Select(r => new RedFolderRecipientView(r.Id, r.Name, r.Email, r.Question1, r.Question2, r.Question3, r.WelcomeSentAtUtc, r.NotifiedAtUtc,
                HasActiveLink(r, now), r.AccessIsTest, r.FailedAttempts, r.LockedUntilUtc > now ? r.LockedUntilUtc : null, IsPermanentlyLocked(r),
                r.AccessGrantedAtUtc is null ? r.AccessRequestedAtUtc : null, r.LastOpenedAtUtc, AnswersLost(r), r.TestScheduledAtUtc, r.TestSentAtUtc)).ToList(),
            await repository.GetEventsAsync(ownerId, 30, ct),
            keyStore.IsEnabled(ownerId),
            (await repository.GetDeliveryStampsAsync(ownerId, ct)).Select(d => (DateTime?)d.PreparedAtUtc).DefaultIfEmpty().Min());
    }

    public async Task SaveSettingsAsync(Guid ownerId, RedFolderAlertInput input, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, ownerId, ct);
        if (input.InactivityDays is < RedFolderAlertRules.MinInactivityDays or > RedFolderAlertRules.MaxInactivityDays)
        {
            throw new DomainException($"Czas bez aktywności: od {RedFolderAlertRules.MinInactivityDays} do {RedFolderAlertRules.MaxInactivityDays} dni.");
        }

        if (!RedFolderAlertRules.GraceHoursOptions.Contains(input.GraceHours))
        {
            throw new DomainException("Wybierz karencję z listy.");
        }

        if (input.Message?.Length > 2000)
        {
            throw new DomainException("Wiadomość osobista może mieć do 2000 znaków.");
        }

        if (input.Enabled)
        {
            await EnsureCanEnableAsync(ownerId, input.Delivery, ct);
        }

        var now = clock.UtcNow;
        var (wasEnabled, triggered) = (false, false);
        void Apply(RedFolderAlert alert)
        {
            (wasEnabled, triggered) = (alert.Enabled, alert.TriggeredAtUtc is not null);
            alert.Enabled = input.Enabled;
            alert.InactivityDays = input.InactivityDays;
            alert.Delivery = input.Delivery;
            alert.GraceHours = input.Delivery == RedFolderDelivery.Link ? input.GraceHours : 0;
            alert.Message = string.IsNullOrWhiteSpace(input.Message) ? null : input.Message.Trim();
            alert.UpdatedAtUtc = now;
            if (input.Enabled != wasEnabled)
            {
                // Włączenie liczy się jak aktywność - termin od teraz; wyłączenie kasuje ostrzeżenia.
                alert.CheckInAtUtc = input.Enabled ? now : alert.CheckInAtUtc;
                alert.ResetWarnings();
            }
        }

        // Pola formularza w bieżącym wierszu - zapis całej kopii odczytanej przed chwilą cofał zmiany zadania w tle (np. wysłanie teczki).
        if (await repository.GetAlertAsync(ownerId, ct) is { } existing)
        {
            await repository.UpdateAlertAsync(existing.Id, Apply, ct);
        }
        else
        {
            var created = new RedFolderAlert { OwnerUserId = ownerId };
            Apply(created);
            await repository.UpsertAlertAsync(created, ct);
        }

        if (input.Enabled != wasEnabled && triggered)
        {
            // Teczka była już wysłana: wyłączenie zamyka linki osób, a ponowne włączenie zaczyna od nowa - bez natychmiastowej wysyłki
            // do osób, do których wcześniej nie doszła (jak „Unieważnij linki”).
            await RevokeAllAsync(ownerId, ct);
            await LogAsync(ownerId, null, RedFolderAlertEventKind.Revoked, null, ct);
        }

        if (input.Enabled != wasEnabled)
        {
            await LogAsync(ownerId, null, input.Enabled ? RedFolderAlertEventKind.Enabled : RedFolderAlertEventKind.Disabled, null, ct);
        }

        // PDF teczek na czas nieobecności: przygotowane od nowa, a po wyłączeniu powiadomienia - usunięte.
        await PrepareDeliveriesAsync(ownerId, ct);
    }

    private async Task EnsureCanEnableAsync(Guid ownerId, RedFolderDelivery delivery, CancellationToken ct)
    {
        var mailSettings = await mail.GetSettingsAsync(ct);
        if (!mailSettings.IsConfigured)
        {
            throw new DomainException("Najpierw administrator musi ustawić pocztę wychodzącą (Ustawienia → Serwer i poczta).");
        }

        if (delivery == RedFolderDelivery.Link && mailSettings.PublicUrl is null)
        {
            throw new DomainException("Link w mailu wymaga adresu aplikacji z internetu (Ustawienia → Serwer i poczta) - albo wybierz zaszyfrowany załącznik.");
        }

        if (!EmailAddresses.IsValid((await users.GetByIdAsync(ownerId, ct))?.Email))
        {
            throw new DomainException("Wpisz swój poprawny adres e-mail w Ustawienia → Profil - na niego przyjdą ostrzeżenia przed wysłaniem teczki.");
        }

        if ((await repository.GetRecipientsAsync(ownerId, ct)).Count == 0)
        {
            throw new DomainException("Dodaj co najmniej jedną zaufaną osobę.");
        }
    }

    public async Task<Guid> SaveRecipientAsync(Guid ownerId, Guid? recipientId, RedFolderRecipientInput input, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, ownerId, ct);
        var recipients = await repository.GetRecipientsAsync(ownerId, ct);
        var recipient = recipientId is { } id
            ? recipients.FirstOrDefault(r => r.Id == id) ?? throw new DomainException("Nie ma takiej osoby.")
            : new RedFolderRecipient { OwnerUserId = ownerId, CreatedAtUtc = clock.UtcNow, SortOrder = recipients.Count == 0 ? 0 : recipients.Max(r => r.SortOrder) + 1 };
        if (recipientId is null && recipients.Count >= MaxRecipients)
        {
            throw new DomainException($"Można wskazać do {MaxRecipients} osób.");
        }

        var name = input.Name?.Trim() ?? string.Empty;
        var email = input.Email?.Trim() ?? string.Empty;
        if (name.Length is < 1 or > 80)
        {
            throw new DomainException("Podaj imię osoby (do 80 znaków).");
        }

        if (!MailService.IsEmail(email))
        {
            throw new DomainException("Podaj poprawny adres e-mail.");
        }

        var questions = new[] { input.Question1, input.Question2, input.Question3 }.Select(q => q?.Trim() ?? string.Empty).ToArray();
        if (questions.Any(q => q.Length is < 3 or > 200))
        {
            throw new DomainException("Wpisz trzy pytania (każde od 3 do 200 znaków).");
        }

        var answers = new[] { input.Answer1, input.Answer2, input.Answer3 };
        var answersGiven = answers.Count(a => !string.IsNullOrWhiteSpace(a));
        if (answersGiven is > 0 and < 3 || answersGiven == 0 && recipientId is null)
        {
            throw new DomainException("Podaj odpowiedzi na wszystkie trzy pytania.");
        }

        if (answersGiven == 0 && AnswersLost(recipient))
        {
            throw new DomainException("Wpisz ponownie odpowiedzi na trzy pytania - poprzednie przepadły razem z kluczami, którymi były zaszyfrowane.");
        }

        if (answersGiven == 3 && !answers.All(RedFolderAnswers.IsSingleWord))
        {
            throw new DomainException("Każda odpowiedź to jedno słowo (bez spacji, co najmniej 2 litery lub cyfry).");
        }

        if (recipient.AccessIsTest && !string.Equals(recipient.Email, email, StringComparison.OrdinalIgnoreCase))
        {
            // Nowy adres: link próbny wysłany na poprzedni (np. z literówką) przestaje działać - inaczej obcy miałby do 7 dni na zgadywanie
            // odpowiedzi. Prawdziwy link wysłanej teczki zostaje.
            (recipient.AccessTokenHash, recipient.AccessExpiresAtUtc, recipient.AccessIsTest, recipient.AccessIsEmptyTest) = (null, null, false, false);
            (recipient.DownloadTicketHash, recipient.DownloadTicketExpiresAtUtc) = (null, null);
        }

        recipient.Name = name;
        recipient.Email = email;
        (recipient.Question1, recipient.Question2, recipient.Question3) = (questions[0], questions[1], questions[2]);
        var normalized = string.Join('\n', answers.Select(RedFolderAnswers.Normalize));
        if (answersGiven == 3)
        {
            await SetAnswersAsync(recipient, normalized, ct);
            // Nowe odpowiedzi - próby od zera (także blokada z prób policzonych, gdy odpowiedzi nie dało się sprawdzić).
            (recipient.FailedAttempts, recipient.LockedUntilUtc) = (0, null);
        }

        await repository.UpsertRecipientAsync(recipient, ct);
        if (answersGiven == 3 && (recipient.TestScheduledAtUtc is not null || recipient.AccessIsEmptyTest && HasActiveLink(recipient, clock.UtcNow)))
        {
            // Zaplanowana próba albo działający link pustej teczki: PDF próbny od nowa - osoba otworzy go nowymi odpowiedziami.
            await PrepareTestPdfAsync(ownerId, recipient.Id, normalized, ct);
        }

        await PrepareDeliveriesAsync(ownerId, ct);
        return recipient.Id;
    }

    public async Task DeleteRecipientAsync(Guid ownerId, Guid recipientId, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, ownerId, ct);
        var alert = await repository.GetAlertAsync(ownerId, ct);
        if (alert is { Enabled: true } && (await repository.GetRecipientsAsync(ownerId, ct)).Count == 1)
        {
            throw new DomainException("To ostatnia zaufana osoba - najpierw wyłącz powiadomienie albo dodaj kogoś innego.");
        }

        await repository.DeleteRecipientAsync(ownerId, recipientId, ct);
    }

    /// <summary>Wiadomość powitalna bez linku: „wskazano Cię jako zaufaną osobę” - sprawdza adres i przygotowuje na ewentualną wiadomość.</summary>
    public async Task SendWelcomeAsync(Guid ownerId, Guid recipientId, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, ownerId, ct);
        var owner = await users.GetByIdAsync(ownerId, ct) ?? throw new DomainException("Użytkownik nie istnieje.");
        var recipient = await RecipientAsync(ownerId, recipientId, ct);
        var alert = await repository.GetAlertAsync(ownerId, ct) ?? new RedFolderAlert { OwnerUserId = ownerId };
        var name = OwnerName(owner);
        await mail.SendAsync(new EmailMessage(recipient.Email, recipient.Name, $"{name} wskazuje Cię jako zaufaną osobę",
            $"""
            {recipient.Name}, dzień dobry.

            {name} wskazuje Cię jako zaufaną osobę w aplikacji FinTeczka, w której prowadzi „czerwoną teczkę” - zestawienie finansów, kont, polis,
            dokumentów i ważnych kontaktów na trudną chwilę.

            Jeśli przez {alert.InactivityDays} dni nie będzie żadnej aktywności na koncie (i {name} nie potwierdzi, że wszystko w porządku), dostaniesz wiadomość
            {(alert.Delivery == RedFolderDelivery.Link ? "z osobistym linkiem do teczki" : "z teczką w zaszyfrowanym pliku PDF")}. Żeby ją otworzyć, odpowiesz na trzy pytania,
            które zna tylko {name} i Ty - odpowiedzią na każde jest jedno słowo.

            Ta wiadomość nie zawiera żadnych danych ani linku - nic nie trzeba teraz robić. Zachowaj ją, żeby w razie czego wiedzieć, skąd przychodzi kolejna.
            """), ct);
        // Po wysyłce tylko to pole bieżącego wiersza - kopia osoby sprzed wysyłki cofałaby zmiany zrobione w tym czasie (np. link z wysłanej teczki).
        var sentAt = clock.UtcNow;
        await repository.UpdateRecipientAsync(recipient.Id, r => r.WelcomeSentAtUtc = sentAt, ct);
        await LogAsync(ownerId, recipient.Id, RedFolderAlertEventKind.Welcome, recipient.Email, ct);
    }

    /// <summary>
    /// Wiadomość próbna do właściciela - dokładnie taka, jaką dostanie osoba (link ważny 24 godziny albo zaszyfrowany PDF), żeby sprawdzić całą drogę
    /// z jej odpowiedziami. Zwraca link próbny (przy linku) - aplikacja pokazuje go też od razu, gdyby filtr poczty zatrzymał wiadomość.
    /// </summary>
    public async Task<string?> SendTestAsync(Guid ownerId, Guid recipientId, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, ownerId, ct);
        var owner = await users.GetByIdAsync(ownerId, ct) ?? throw new DomainException("Użytkownik nie istnieje.");
        if (owner.Email is not { Length: > 0 } ownerEmail)
        {
            throw new DomainException("Wpisz swój adres e-mail w Ustawienia → Profil.");
        }

        var alert = await repository.GetAlertAsync(ownerId, ct) ?? new RedFolderAlert { OwnerUserId = ownerId };
        if (alert.TriggeredAtUtc is not null)
        {
            throw new DomainException("Teczka została już wysłana - próba nadpisałaby prawdziwy link. Najpierw unieważnij linki.");
        }

        var recipient = await RecipientAsync(ownerId, recipientId, ct);
        var (message, link) = await RecipientMessageAsync(owner, alert, recipient, MessageKind.OwnerPreview, ct);
        if (link is not null && !await SaveLinkAsync(recipient, MessageKind.OwnerPreview, ct))
        {
            throw new DomainException("Nie ma takiej osoby.");
        }

        await mail.SendAsync(message with { ToAddress = ownerEmail, ToName = OwnerName(owner), Subject = $"[PRÓBA] {message.Subject}" }, ct);
        await LogAsync(ownerId, recipient.Id, RedFolderAlertEventKind.Test, ownerEmail, ct);
        return link;
    }

    /// <summary>Unieważnia linki osób i wznawia odliczanie od teraz (np. po fałszywym alarmie).</summary>
    public async Task RevokeAsync(Guid ownerId, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, ownerId, ct);
        await RevokeAllAsync(ownerId, ct);
        await LogAsync(ownerId, null, RedFolderAlertEventKind.Revoked, null, ct);
    }

    public async Task UnlockRecipientAsync(Guid ownerId, Guid recipientId, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, ownerId, ct);
        var recipient = await RecipientAsync(ownerId, recipientId, ct);
        await repository.UpdateRecipientAsync(recipient.Id, r => (r.FailedAttempts, r.LockedUntilUtc) = (0, null), ct);
        await LogAsync(ownerId, recipient.Id, RedFolderAlertEventKind.Unlocked, null, ct);
    }

    // ---------------------------------------------------------------- teczka próbna dla bliskiej osoby (Opis.txt pkt 35)

    /// <summary>
    /// Planuje pustą teczkę próbną dla osoby na wybrany dzień i godzinę (czas lokalny): ta sama wiadomość co prawdziwa (link albo zaszyfrowany PDF,
    /// te same pytania), wyraźnie oznaczona jako próba, z PDF bez danych - same nagłówki sekcji. PDF powstaje teraz (odpowiedzi osoby otwiera
    /// klucz właściciela), więc próba wyjdzie także pod jego nieobecność.
    /// </summary>
    public async Task ScheduleTestAsync(Guid ownerId, Guid recipientId, DateTime localWhen, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, ownerId, ct);
        var alert = await repository.GetAlertAsync(ownerId, ct) ?? new RedFolderAlert { OwnerUserId = ownerId };
        if (alert.TriggeredAtUtc is not null)
        {
            throw new DomainException("Teczka została już wysłana - próba nadpisałaby prawdziwy link. Najpierw unieważnij linki.");
        }

        var when = clock.ToUtc(localWhen);
        if (when <= clock.UtcNow.AddMinutes(1) || when > clock.UtcNow + MaxTestDelay)
        {
            throw new DomainException("Wybierz dzień i godzinę w przyszłości (najwyżej rok naprzód).");
        }

        var mailSettings = await mail.GetSettingsAsync(ct);
        if (!mailSettings.IsConfigured)
        {
            throw new DomainException("Najpierw administrator musi ustawić pocztę wychodzącą (Ustawienia → Serwer i poczta) - bez niej teczka próbna nie wyjdzie.");
        }

        if (alert.Delivery == RedFolderDelivery.Link && mailSettings.PublicUrl is null)
        {
            throw new DomainException("Link wymaga adresu aplikacji z internetu (Ustawienia → Serwer i poczta) - bez niego wybierz zaszyfrowany załącznik.");
        }

        var recipient = await RecipientAsync(ownerId, recipientId, ct);
        if (StoredAnswers(recipient) is not { } answers)
        {
            throw new DomainException(AnswersLost(recipient)
                ? "Najpierw wpisz ponownie odpowiedzi tej osoby (Edytuj) - pusta teczka też otwiera się jej odpowiedziami."
                : "Twoje dane są teraz zamknięte - zaloguj się ponownie hasłem i zaplanuj próbę jeszcze raz.");
        }

        await PrepareTestPdfAsync(ownerId, recipient.Id, answers, ct);
        await repository.UpdateRecipientAsync(recipient.Id, r => (r.TestScheduledAtUtc, r.TestFailedAtUtc) = (when, null), ct);
        await LogAsync(ownerId, recipient.Id, RedFolderAlertEventKind.TestScheduled, $"{recipient.Email} · {Format(when, "d MMMM yyyy, HH:mm")}", ct);
    }

    public async Task CancelTestAsync(Guid ownerId, Guid recipientId, CancellationToken ct = default)
    {
        await DemoGuard.EnsureNotDemoAsync(users, ownerId, ct);
        var recipient = await RecipientAsync(ownerId, recipientId, ct);
        await repository.UpdateRecipientAsync(recipient.Id, r => r.TestScheduledAtUtc = null, ct);
    }

    /// <summary>
    /// Wysyłka teczek próbnych, których pora nadeszła (zadanie w tle co kilka minut). Po nieudanej wysyłce kolejna najwcześniej za godzinę.
    /// Wynik - liczba wysłanych.
    /// </summary>
    public async Task<int> SendScheduledTestsAsync(CancellationToken ct = default)
    {
        if (ServerKeyUnreadable())
        {
            return 0;
        }

        var sent = 0;
        foreach (var due in await repository.GetDueTestsAsync(clock.UtcNow, ct))
        {
            if (due.TestFailedAtUtc is { } failed && clock.UtcNow - failed < TestRetryInterval)
            {
                continue;
            }

            try
            {
                sent += await SendRecipientTestAsync(due, ct) ? 1 : 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                var (error, cause) = ForLog(ex);
                logger.LogError(error, "Nie udało się wysłać teczki próbnej do osoby {RecipientId} właściciela {OwnerId}: {Cause}", due.Id, due.OwnerUserId, cause);
                await TestFailedAsync(due, ex, ct);
            }
        }

        return sent;
    }

    /// <summary>
    /// Nieudana wysyłka teczki próbnej. Błąd trwały (adres odrzucony na stałe, brak poczty wychodzącej albo innego ustawienia) albo doba od terminu -
    /// próba odwołana; chwilowy (np. serwer poczty niedostępny) - kolejna za godzinę. Wpis w dzienniku przy pierwszym błędzie i przy odwołaniu,
    /// nie co godzinę. Termin zmieniony w trakcie wysyłki (właściciel przeplanował albo odwołał próbę) zostaje bez zmian.
    /// </summary>
    private async Task TestFailedAsync(RedFolderRecipient due, Exception ex, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var term = due.TestScheduledAtUtc;
        var callOff = ex is EmailAddressRejectedException or DomainException || now - term >= TestRetryLimit;
        var current = false;
        await repository.UpdateRecipientAsync(due.Id, r =>
        {
            if (r.TestScheduledAtUtc != term)
            {
                return;
            }

            current = true;
            if (callOff)
            {
                (r.TestScheduledAtUtc, r.TestFailedAtUtc) = (null, null);
            }
            else
            {
                r.TestFailedAtUtc = now;
            }
        }, ct);

        if (current && (callOff || due.TestFailedAtUtc is null))
        {
            await LogAsync(due.OwnerUserId, due.Id, RedFolderAlertEventKind.SendFailed,
                $"teczka próbna: {ex.Message.TrimEnd('.')} - {(callOff ? "próba odwołana, zaplanuj ją ponownie" : "kolejna próba za godzinę")}", ct);
        }
    }

    private async Task<bool> SendRecipientTestAsync(RedFolderRecipient recipient, CancellationToken ct)
    {
        var alert = await repository.GetAlertAsync(recipient.OwnerUserId, ct) ?? new RedFolderAlert { OwnerUserId = recipient.OwnerUserId };
        var realLink = recipient.AccessTokenHash is not null && !recipient.AccessIsTest && recipient.AccessExpiresAtUtc > clock.UtcNow;
        // Termin, dla którego wychodzi próba - zerowany tylko wtedy, gdy właściciel nie zmienił go w tym czasie (przeplanowana próba zostaje).
        var term = recipient.TestScheduledAtUtc;
        if (await users.GetByIdAsync(recipient.OwnerUserId, ct) is not { IsActive: true } owner || alert.TriggeredAtUtc is not null || realLink)
        {
            // Konto właściciela zablokowane przez administratora - próba nie wychodzi (jak prawdziwa teczka przy sprawdzaniu); prawdziwa teczka
            // już wyszła - próba nie może nadpisać jej linku.
            var skipped = false;
            await repository.UpdateRecipientAsync(recipient.Id, r =>
            {
                if (r.TestScheduledAtUtc == term)
                {
                    (r.TestScheduledAtUtc, skipped) = (null, true);
                }
            }, ct);
            if (skipped)
            {
                await LogAsync(recipient.OwnerUserId, recipient.Id, RedFolderAlertEventKind.TestSkipped,
                    $"{recipient.Email} · {(alert.TriggeredAtUtc is not null || realLink ? "wysłano prawdziwą teczkę" : "konto właściciela zablokowane")}", ct);
            }

            return false;
        }

        var (message, link) = await RecipientMessageAsync(owner, alert, recipient, MessageKind.RecipientTest, ct);
        await mail.SendAsync(message, ct);
        var now = clock.UtcNow;
        // Link próbny zapisany dopiero po udanej wysyłce - nieudana nie unieważnia działającego linku osoby ani nie zeruje jego licznika prób.
        await repository.UpdateRecipientAsync(recipient.Id, r =>
        {
            r.TestSentAtUtc = now;
            if (r.TestScheduledAtUtc == term)
            {
                (r.TestScheduledAtUtc, r.TestFailedAtUtc) = (null, null);
            }

            if (link is not null)
            {
                IssueLink(r, recipient.AccessTokenHash!, recipient.AccessExpiresAtUtc!.Value, MessageKind.RecipientTest);
            }
        }, ct);
        await LogAsync(owner.Id, recipient.Id, RedFolderAlertEventKind.TestSent, recipient.Email, ct);
        return true;
    }

    // ---------------------------------------------------------------- sprawdzanie (zadanie w tle co godzinę)

    public async Task RunChecksAsync(CancellationToken ct = default)
    {
        if (ServerKeyUnreadable())
        {
            return;
        }

        foreach (var alert in await repository.GetEnabledAlertsAsync(ct))
        {
            try
            {
                await CheckAsync(alert, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // Np. chwilowy błąd serwera poczty - kolejna próba za godzinę.
                var (error, cause) = ForLog(ex);
                logger.LogError(error, "Błąd sprawdzania powiadomienia czerwonej teczki właściciela {OwnerId}: {Cause}", alert.OwnerUserId, cause);
            }
        }
    }

    /// <summary>
    /// Zamknięty sejf kluczy serwera: adresy e-mail i nazwy (klucz serwera) są puste. Ostrzeżenie na pusty adres liczyłoby się jak odrzucone
    /// przez skrzynkę (odliczanie trwa dalej), więc po otwarciu sejfu teczka wyszłaby do bliskich bez żadnego ostrzeżenia - sprawdzanie
    /// i próby czekają do otwarcia sejfu (wtedy wychodzi zaległe ostrzeżenie, a teczka najwcześniej dobę po nim).
    /// </summary>
    private bool ServerKeyUnreadable()
    {
        if (keyStore.ServerKey is not null)
        {
            return false;
        }

        logger.LogWarning("Powiadomienia czerwonej teczki czekają na otwarcie sejfu kluczy serwera - adresy e-mail i nazwy są teraz nieczytelne");
        return true;
    }

    private async Task CheckAsync(RedFolderAlert listed, CancellationToken ct)
    {
        // Świeży odczyt - lista z początku przebiegu mogła się zestarzeć (właściciel potwierdził albo wyłączył powiadomienie).
        var alert = await repository.GetAlertAsync(listed.OwnerUserId, ct);
        var owner = await users.GetByIdAsync(listed.OwnerUserId, ct);
        if (alert is not { Enabled: true } || owner is not { IsActive: true })
        {
            return;
        }

        var now = clock.UtcNow;
        var recipients = await repository.GetRecipientsAsync(owner.Id, ct);
        await GrantAfterGraceAsync(owner, alert, recipients, ct);
        if (alert.TriggeredAtUtc is not null)
        {
            // Po wysłaniu: osoby, do których wiadomość nie doszła (albo dodane później) - ponowna próba.
            await NotifyRecipientsAsync(owner, alert, recipients.Where(r => r.NotifiedAtUtc is null).ToList(), ct);
            await repository.UpdateAlertAsync(alert.Id, a => a.LastCheckAtUtc = now, ct);
            return;
        }

        var since = LastActivity(owner, alert);
        var left = since.AddDays(alert.InactivityDays) - now;
        var warned = alert.WarnedForSinceUtc == since ? alert.LastWarningDays : null;
        var due = RedFolderAlertRules.WarningDays.Where(d => left <= TimeSpan.FromDays(d)).Order().Cast<int?>().FirstOrDefault();
        if (due is { } days && (warned is null || days < warned))
        {
            await WarnOwnerAsync(owner, alert, recipients, left, days, since, ct);
        }
        else if (left <= TimeSpan.Zero && warned == 1 && now - alert.LastWarningAtUtc >= TimeSpan.FromHours(24))
        {
            // Ostatnie ostrzeżenie co najmniej dobę wcześniej - także po dłuższej przerwie w pracy serwera teczka nie wychodzi bez ostrzeżenia.
            // Wysyłka tylko wtedy, gdy w międzyczasie właściciel się nie odezwał (logowanie, potwierdzenie, wyłączenie, unieważnienie).
            var latest = await users.GetByIdAsync(owner.Id, ct);
            var triggered = false;
            if (latest is not null && LastActivity(latest, alert) == since)
            {
                await repository.UpdateAlertAsync(alert.Id, a =>
                {
                    if (a is { Enabled: true, TriggeredAtUtc: null } && a.CheckInAtUtc == alert.CheckInAtUtc && a.WarnedForSinceUtc == alert.WarnedForSinceUtc)
                    {
                        (a.TriggeredAtUtc, triggered) = (now, true);
                    }
                }, ct);
            }

            if (triggered)
            {
                alert.TriggeredAtUtc = now;
                await LogAsync(owner.Id, null, RedFolderAlertEventKind.Triggered, string.Join(", ", recipients.Select(r => r.Name)), ct);
                var sent = await NotifyRecipientsAsync(owner, alert, recipients, ct);
                await NotifyOwnerAboutTriggerAsync(owner, recipients, sent, ct);
            }
        }

        await repository.UpdateAlertAsync(alert.Id, a => a.LastCheckAtUtc = now, ct);
    }

    private async Task WarnOwnerAsync(User owner, RedFolderAlert alert, IReadOnlyList<RedFolderRecipient> recipients, TimeSpan left, int days, DateTime since,
        CancellationToken ct)
    {
        var token = NewToken();
        var publicUrl = await mail.GetPublicUrlAsync(ct);
        var deadline = clock.UtcNow + (left > TimeSpan.Zero ? left : TimeSpan.FromHours(24));
        var lastCall = days == 1;
        var link = publicUrl is null
            ? "Zaloguj się do aplikacji - samo wejście zeruje licznik."
            : $"Jeśli wszystko w porządku, potwierdź jednym kliknięciem (bez logowania):\n{publicUrl}/teczka/jestem/{token}\n\nAlbo po prostu zaloguj się do aplikacji - samo wejście też zeruje licznik.";
        try
        {
            await mail.SendAsync(new EmailMessage(owner.Email ?? string.Empty, OwnerName(owner),
                lastCall
                    ? "FinTeczka: ostatnie ostrzeżenie - czerwona teczka zostanie wysłana w ciągu doby"
                    : $"FinTeczka: potwierdź, że wszystko w porządku (zostało {Math.Max(1, (int)Math.Ceiling(left.TotalDays))} dni)",
                $"""
                Od {Format(since, "d MMMM yyyy")} nie ma aktywności na Twoim koncie w FinTeczce.

                {(lastCall ? "Jeśli nie potwierdzisz w ciągu doby" : $"Jeśli nic się nie zmieni, {Format(deadline, "d MMMM yyyy 'około' HH:mm")}")} czerwona teczka zostanie wysłana do:
                {string.Join("\n", recipients.Select(r => $"- {r.Name} ({r.Email})"))}

                {link}
                """), ct);
        }
        catch (EmailAddressRejectedException ex)
        {
            // Adres właściciela nie przyjmie ostrzeżenia (pusty, z literówką, skrzynka nie istnieje) - odliczanie trwa dalej, inaczej
            // teczka nigdy by nie wyszła. Chwilowe błędy serwera poczty (inne wyjątki) - ponowna próba za godzinę.
            var (error, cause) = ForLog(ex);
            logger.LogWarning(error, "Ostrzeżenie czerwonej teczki właściciela {OwnerId} nie wyszło: {Cause}", owner.Id, cause);
            await LogAsync(owner.Id, null, RedFolderAlertEventKind.SendFailed, $"ostrzeżenie ({days} d) do właściciela: {ex.Reason} - odliczanie trwa dalej", ct);
        }

        var warnedAt = clock.UtcNow;
        await repository.UpdateAlertAsync(alert.Id, a =>
        {
            if (a.Enabled && a.CheckInAtUtc == alert.CheckInAtUtc)
            {
                (a.CheckInTokenHash, a.WarnedForSinceUtc, a.LastWarningDays, a.LastWarningAtUtc) = (Hash(token), since, days, warnedAt);
            }
        }, ct);
        await LogAsync(owner.Id, null, RedFolderAlertEventKind.Warning, $"{days} d", ct);
    }

    /// <summary>Wysyła teczkę osobom (link albo załącznik); zwraca osoby, do których wiadomość wyszła.</summary>
    private async Task<List<RedFolderRecipient>> NotifyRecipientsAsync(User owner, RedFolderAlert alert, IReadOnlyList<RedFolderRecipient> recipients, CancellationToken ct)
    {
        var sent = new List<RedFolderRecipient>();
        foreach (var recipient in recipients)
        {
            var now = clock.UtcNow;
            if (recipient.SendFailedAtUtc is { } failed && now - failed < TimeSpan.FromHours(1))
            {
                continue;
            }

            var (delivered, issued) = (false, (string?)null);
            try
            {
                var (message, link) = await RecipientMessageAsync(owner, alert, recipient, MessageKind.Real, ct);
                if (link is not null)
                {
                    // Link zapisany przed wysyłką; osoby usuniętej w międzyczasie już nie ma - teczka do niej nie wychodzi.
                    if (!await SaveLinkAsync(recipient, MessageKind.Real, ct))
                    {
                        continue;
                    }

                    issued = recipient.AccessTokenHash;
                }

                await mail.SendAsync(message, ct);
                delivered = true;
                sent.Add(recipient);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                var (error, cause) = ForLog(ex);
                logger.LogWarning(error, "Nie wysłano czerwonej teczki do osoby {RecipientId} właściciela {OwnerId}: {Cause}", recipient.Id, owner.Id, cause);
                if (recipient.SendFailedAtUtc is null || now - recipient.SendFailedAtUtc > TimeSpan.FromHours(24))
                {
                    await LogAsync(owner.Id, recipient.Id, RedFolderAlertEventKind.SendFailed, ex.Message, ct);
                }
            }

            // Wynik w polach bieżącego wiersza - zapis kopii osoby z początku przebiegu dodawał osobę usuniętą w międzyczasie, przywracał
            // odpowiedzi wyzerowane przy „zacznij od nowa” i cofał zmiany właściciela (odwołaną albo przeplanowaną próbę, unieważniony link).
            await repository.UpdateRecipientAsync(recipient.Id, r =>
            {
                if (!delivered)
                {
                    r.SendFailedAtUtc = now;
                    if (r.NotifiedAtUtc is null && issued is not null && r.AccessTokenHash == issued)
                    {
                        r.AccessTokenHash = null; // link z niewysłanej wiadomości nie działa
                    }
                }
                else if (issued is null || r.AccessTokenHash == issued)
                {
                    (r.NotifiedAtUtc, r.SendFailedAtUtc) = (now, null);
                }
            }, ct);
        }

        return sent;
    }

    private async Task NotifyOwnerAboutTriggerAsync(User owner, IReadOnlyList<RedFolderRecipient> recipients, List<RedFolderRecipient> sent, CancellationToken ct)
    {
        var failed = recipients.Except(sent).ToList();
        await TrySendAsync(new EmailMessage(owner.Email ?? string.Empty, OwnerName(owner), "FinTeczka: czerwona teczka została wysłana bliskim",
            $"""
            Po {LastActivityDays(owner)} dniach bez aktywności na koncie w FinTeczce czerwona teczka została wysłana do:
            {string.Join("\n", sent.Select(r => $"- {r.Name} ({r.Email})"))}
            {(failed.Count > 0 ? $"\nNie udało się wysłać (kolejna próba za godzinę): {string.Join(", ", failed.Select(r => r.Name))}\n" : "")}
            Jeśli to pomyłka, zaloguj się i w Czerwona teczka → Powiadomienie bliskich unieważnij linki.
            """), owner.Id, null, ct);
    }

    private async Task GrantAfterGraceAsync(User owner, RedFolderAlert alert, IReadOnlyList<RedFolderRecipient> recipients, CancellationToken ct)
    {
        foreach (var recipient in recipients.Where(r => r.AccessRequestedAtUtc is not null && r.AccessGrantedAtUtc is null && GraceEnded(alert, r)))
        {
            if (!await GrantAsync(owner, recipient, ct))
            {
                continue; // właściciel zablokował dostęp w międzyczasie albo osoba dostała go już po odpowiedziach
            }

            await TrySendAsync(new EmailMessage(recipient.Email, recipient.Name, $"{OwnerName(owner)} - dostęp do czerwonej teczki otwarty",
                $"""
                {recipient.Name}, dostęp do czerwonej teczki jest już otwarty.

                Otwórz link z poprzedniej wiadomości i ponownie odpowiedz na trzy pytania - teczka pobierze się od razu.
                """), owner.Id, recipient.Id, ct);
        }
    }

    /// <summary>
    /// Dostęp po karencji - w bieżącym wierszu i tylko dla tej samej prośby z tego samego linku: zapis kopii osoby z początku przebiegu przywracał
    /// link zablokowany w tym czasie przez właściciela (i dodawał usuniętą osobę). False - prośba już nieaktualna.
    /// </summary>
    private async Task<bool> GrantAsync(User owner, RedFolderRecipient recipient, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var granted = false;
        await repository.UpdateRecipientAsync(recipient.Id, r =>
        {
            if (r.AccessGrantedAtUtc is null && r.AccessRequestedAtUtc == recipient.AccessRequestedAtUtc && r.AccessTokenHash == recipient.AccessTokenHash)
            {
                (r.AccessGrantedAtUtc, r.BlockTokenHash, granted) = (now, null, true);
            }
        }, ct);

        if (granted)
        {
            await LogAsync(owner.Id, recipient.Id, RedFolderAlertEventKind.AccessGranted, null, ct);
        }

        return granted;
    }

    // ---------------------------------------------------------------- strony pod linkami (bez logowania)

    public async Task<RedFolderAccessPage> GetAccessPageAsync(string token, CancellationToken ct = default)
    {
        var (recipient, alert, owner) = await ActiveLinkAsync(token, ct);
        if (recipient is null || alert is null || owner is null)
        {
            return RedFolderAccessPage.Invalid;
        }

        var now = clock.UtcNow;
        var page = new RedFolderAccessPage(RedFolderAccessState.Questions, OwnerName(owner), recipient.Name,
            [recipient.Question1, recipient.Question2, recipient.Question3], AttemptsLeft(recipient), null, recipient.AccessIsTest, recipient.AccessIsEmptyTest);
        if (IsPermanentlyLocked(recipient) || recipient.LockedUntilUtc > now)
        {
            return page with
            {
                State = RedFolderAccessState.Locked, Questions = [], AttemptsLeft = 0, Until = IsPermanentlyLocked(recipient) ? null : recipient.LockedUntilUtc,
            };
        }

        if (recipient.AccessRequestedAtUtc is { } requested && recipient.AccessGrantedAtUtc is null && !GraceEnded(alert, recipient))
        {
            return page with { State = RedFolderAccessState.Waiting, Until = requested.AddHours(alert.GraceHours) };
        }

        return page;
    }

    public async Task<RedFolderAnswerOutcome> VerifyAnswersAsync(string token, string? answer1, string? answer2, string? answer3, string? client,
        CancellationToken ct = default)
    {
        var (recipient, alert, owner) = await ActiveLinkAsync(token, ct);
        if (recipient is null || alert is null || owner is null)
        {
            return new RedFolderAnswerOutcome(RedFolderAnswerResult.Invalid);
        }

        // Odpowiedzi nie da się teraz sprawdzić (nieczytelny sekret serwera albo odpowiedzi przepadły) - próba się nie liczy, a osoba widzi, że teczka
        // jest chwilowo niedostępna. Wcześniej próba liczyła się przed sprawdzeniem, więc poprawne odpowiedzi prowadziły do blokady (5 prób - doba,
        // 15 - na stałe).
        if (await AnswerCheckAsync(recipient, ct) is not { } check)
        {
            logger.LogError("Nie można sprawdzić odpowiedzi osoby {RecipientId} - nieczytelny sekret serwera albo utracone klucze szyfrowania", recipient.Id);
            return new RedFolderAnswerOutcome(RedFolderAnswerResult.Unavailable);
        }

        var now = clock.UtcNow;
        var tokenHash = Hash(token);
        // Próba liczy się, zanim odpowiedzi zostaną porównane - atomowo na bieżącym wierszu (z blokadą zapisu), więc równoległe
        // żądania nie omijają limitu (wcześniej każde czytało ten sam licznik i zapisywało go +1). Poprawna odpowiedź licznik zeruje.
        // Link unieważniony albo wymieniony w międzyczasie - próba nieważna i niepoliczona.
        var (stale, counted, lockedNow) = (false, false, false);
        var current = await repository.UpdateRecipientAsync(recipient.Id, r =>
        {
            if (r.AccessTokenHash != tokenHash)
            {
                stale = true;
                return;
            }

            if (IsPermanentlyLocked(r) || r.LockedUntilUtc > now)
            {
                return;
            }

            counted = true;
            r.FailedAttempts++;
            if (IsPermanentlyLocked(r) || r.FailedAttempts % RedFolderAlertRules.AttemptsPerLock == 0)
            {
                lockedNow = true;
                r.LockedUntilUtc = IsPermanentlyLocked(r) ? r.LockedUntilUtc : now + LockDuration;
            }
        }, ct);
        if (current is null || stale)
        {
            return new RedFolderAnswerOutcome(RedFolderAnswerResult.Invalid);
        }

        if (!counted)
        {
            return new RedFolderAnswerOutcome(RedFolderAnswerResult.Locked, Until: IsPermanentlyLocked(current) ? null : current.LockedUntilUtc);
        }

        var given = string.Join('\n', new[] { answer1, answer2, answer3 }.Select(RedFolderAnswers.Normalize));
        if (!await check(given))
        {
            return await WrongAnswersAsync(owner, alert, current, lockedNow, client, ct);
        }

        // Poprawne odpowiedzi: licznik od zera, a potem prośba o dostęp (karencja), dostęp po karencji albo bilet pobrania - w bieżącym wierszu
        // i tylko przy tym samym linku. Wcześniej zapis kopii osoby sprzed sprawdzania (PBKDF2 trwa) przywracał link unieważniony w tym czasie,
        // a osobę usuniętą dodawał z powrotem.
        var (ticket, blockToken) = (NewToken(), NewToken());
        var (requested, granted) = (false, false);
        RedFolderAnswerOutcome? outcome = null;
        await repository.UpdateRecipientAsync(recipient.Id, r =>
        {
            if (r.AccessTokenHash != tokenHash)
            {
                return;
            }

            (r.FailedAttempts, r.LockedUntilUtc) = (0, null);
            if (!r.AccessIsTest && alert.GraceHours > 0 && r.AccessGrantedAtUtc is null)
            {
                if (r.AccessRequestedAtUtc is null)
                {
                    (r.AccessRequestedAtUtc, r.BlockTokenHash, requested) = (now, Hash(blockToken), true);
                }

                if (!GraceEnded(alert, r))
                {
                    outcome = new RedFolderAnswerOutcome(RedFolderAnswerResult.Waiting, Until: r.AccessRequestedAtUtc!.Value.AddHours(alert.GraceHours));
                    return;
                }

                (r.AccessGrantedAtUtc, r.BlockTokenHash, granted) = (now, null, true);
            }

            (r.DownloadTicketHash, r.DownloadTicketExpiresAtUtc) = (Hash(ticket), now + TicketLifetime);
            outcome = new RedFolderAnswerOutcome(RedFolderAnswerResult.Granted, Ticket: ticket, Password: RedFolderAnswers.Password(given.Split('\n')));
        }, ct);

        if (outcome is null)
        {
            return new RedFolderAnswerOutcome(RedFolderAnswerResult.Invalid);
        }

        if (requested)
        {
            await AccessRequestedAsync(owner, alert, recipient, blockToken, now, client, ct);
        }
        else if (granted)
        {
            await LogAsync(owner.Id, recipient.Id, RedFolderAlertEventKind.AccessGranted, null, ct);
        }

        return outcome;
    }

    /// <param name="recipient">Stan po policzeniu tej próby.</param>
    /// <param name="locked">Ta próba zablokowała link (co piąta błędna, po piętnastu na stałe).</param>
    private async Task<RedFolderAnswerOutcome> WrongAnswersAsync(User owner, RedFolderAlert alert, RedFolderRecipient recipient, bool locked, string? client,
        CancellationToken ct)
    {
        await LogAsync(owner.Id, recipient.Id, locked ? RedFolderAlertEventKind.Locked : RedFolderAlertEventKind.WrongAnswers, client, ct);
        if (!locked)
        {
            return new RedFolderAnswerOutcome(RedFolderAnswerResult.Wrong, AttemptsLeft(recipient));
        }

        var until = IsPermanentlyLocked(recipient) ? "do odblokowania przez Ciebie w aplikacji" : $"do {Format(recipient.LockedUntilUtc!.Value, "d MMMM HH:mm")}";
        await TrySendAsync(new EmailMessage(owner.Email ?? string.Empty, OwnerName(owner), "FinTeczka: zablokowano link do czerwonej teczki",
            $"""
            Link osoby {recipient.Name} do czerwonej teczki został zablokowany {until} po {recipient.FailedAttempts} błędnych odpowiedziach.

            Jeśli to nie {recipient.Name}, ktoś mógł dostać ten link - w aplikacji możesz unieważnić linki (Czerwona teczka → Powiadomienie bliskich).
            {(alert.TriggeredAtUtc is null ? "" : "Jeśli wszystko w porządku, zaloguj się - teczka została wysłana, bo przez dłuższy czas nie było aktywności.")}
            """), owner.Id, recipient.Id, ct);
        return new RedFolderAnswerOutcome(RedFolderAnswerResult.Locked, Until: IsPermanentlyLocked(recipient) ? null : recipient.LockedUntilUtc);
    }

    /// <summary>Prośba o dostęp zapisana (karencja): wpis w dzienniku i wiadomość do właściciela z linkiem „zablokuj dostęp”.</summary>
    private async Task AccessRequestedAsync(User owner, RedFolderAlert alert, RedFolderRecipient recipient, string blockToken, DateTime requestedAt,
        string? client, CancellationToken ct)
    {
        await LogAsync(owner.Id, recipient.Id, RedFolderAlertEventKind.AccessRequested, client, ct);
        var publicUrl = await mail.GetPublicUrlAsync(ct);
        await TrySendAsync(new EmailMessage(owner.Email ?? string.Empty, OwnerName(owner), $"FinTeczka: {recipient.Name} prosi o dostęp do czerwonej teczki",
            $"""
            {recipient.Name} poprawnie odpowiada na pytania i prosi o dostęp do czerwonej teczki.
            Dostęp otworzy się {Format(requestedAt.AddHours(alert.GraceHours), "d MMMM yyyy 'o' HH:mm")}.

            Jeśli wszystko w porządku, zablokuj dostęp (linki zostaną unieważnione, a odliczanie zacznie się od nowa):
            {publicUrl}/teczka/zablokuj/{blockToken}
            """), owner.Id, recipient.Id, ct);
    }

    /// <summary>PDF dla osoby z ważnym biletem (wydanym po poprawnych odpowiedziach), zaszyfrowany jej odpowiedziami. Null - nieważny link albo bilet.</summary>
    /// <exception cref="DomainException">Bilet ważny, ale PDF nie ma skąd wziąć (dane właściciela zaszyfrowane, a PDF nie został przygotowany zawczasu).</exception>
    public async Task<RedFolderPdfFile?> GetPdfAsync(string token, string ticket, string? client, CancellationToken ct = default)
    {
        var (recipient, alert, owner) = await ActiveLinkAsync(token, ct);
        var now = clock.UtcNow;
        if (recipient is null || alert is null || owner is null || recipient.DownloadTicketHash is null || recipient.DownloadTicketExpiresAtUtc < now
            || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(recipient.DownloadTicketHash), Encoding.ASCII.GetBytes(Hash(ticket))))
        {
            return null;
        }

        if ((recipient.AccessIsEmptyTest ? await TestPdfAsync(recipient, ct) : await RecipientPdfAsync(owner, recipient, ct)) is not { } pdf)
        {
            // Strona pod linkiem wyjaśnia to osobie - wcześniej (null jak przy nieważnym bilecie) wracała do pytań, a po odpowiedziach znów tu, w kółko.
            logger.LogError("Brak PDF teczki dla osoby {RecipientId} - właściciel szyfruje dane, a PDF nie został przygotowany zawczasu", recipient.Id);
            throw new DomainException("Teczki nie da się teraz otworzyć - plik dla tej osoby nie został przygotowany zawczasu, a bez kluczy właściciela nie powstanie.");
        }

        // Otwarcie w bieżącym wierszu, tylko przy tym samym linku - zapis kopii osoby sprzed przygotowania PDF przywracał link unieważniony
        // w tym czasie (albo usuniętą osobę), a link unieważniony w trakcie nie wydaje już pliku.
        var (opened, notify) = (false, false);
        await repository.UpdateRecipientAsync(recipient.Id, r =>
        {
            if (r.AccessTokenHash == recipient.AccessTokenHash)
            {
                notify = !r.AccessIsTest && (r.LastOpenedAtUtc is null || now - r.LastOpenedAtUtc > TimeSpan.FromHours(24));
                (r.LastOpenedAtUtc, opened) = (now, true);
            }
        }, ct);
        if (!opened)
        {
            return null;
        }

        await LogAsync(owner.Id, recipient.Id, RedFolderAlertEventKind.Opened, client, ct);
        if (notify)
        {
            // Jawność: o otwarciu wiedzą właściciel i pozostałe osoby, które dostały teczkę - fałszywy alarm wychodzi od razu.
            var text = $"Czerwoną teczkę ({OwnerName(owner)}) otwarto z osobistego linku osoby {recipient.Name} - {Format(now, "d MMMM yyyy 'o' HH:mm")}.";
            await TrySendAsync(new EmailMessage(owner.Email ?? string.Empty, OwnerName(owner), "FinTeczka: otwarto czerwoną teczkę",
                $"{text}\n\nJeśli to pomyłka, zaloguj się i unieważnij linki (Czerwona teczka → Powiadomienie bliskich)."), owner.Id, recipient.Id, ct);
            foreach (var other in (await repository.GetRecipientsAsync(owner.Id, ct)).Where(r => r.Id != recipient.Id && r.NotifiedAtUtc is not null))
            {
                await TrySendAsync(new EmailMessage(other.Email, other.Name, $"{OwnerName(owner)} - otwarto czerwoną teczkę", text), owner.Id, other.Id, ct);
            }
        }

        // Nazwa pliku z datą jego danych - PDF przygotowany zawczasu może pochodzić sprzed tygodni.
        return new RedFolderPdfFile(pdf.Content, $"czerwona-teczka-{Format(pdf.AsOfUtc, "yyyy-MM-dd")}.pdf");
    }

    /// <summary>Imię właściciela, gdy link „wszystko w porządku” jest ważny (null - nieważny albo teczka już wysłana).</summary>
    public async Task<string?> GetCheckInOwnerAsync(string token, CancellationToken ct = default) =>
        await CheckInAlertAsync(token, ct) is { } found ? OwnerName(found.Owner) : null;

    public async Task<bool> CheckInAsync(string token, CancellationToken ct = default)
    {
        if (await CheckInAlertAsync(token, ct) is not { } found)
        {
            return false;
        }

        // Odliczanie od nowa w bieżącym wierszu i tylko wtedy, gdy link jest nadal aktualny - zapis kopii ustawień odczytanej przed chwilą cofał
        // wysłanie teczki przez zadanie w tle (linki z wysłanych maili przestawały działać, a teczka uchodziła za niewysłaną).
        var (now, tokenHash, confirmed) = (clock.UtcNow, Hash(token), false);
        await repository.UpdateAlertAsync(found.Alert.Id, a =>
        {
            if (a is { Enabled: true, TriggeredAtUtc: null } && a.CheckInTokenHash == tokenHash)
            {
                a.RestartCountdown(now);
                confirmed = true;
            }
        }, ct);
        if (!confirmed)
        {
            return false;
        }

        await LogAsync(found.Owner.Id, null, RedFolderAlertEventKind.CheckIn, "z maila", ct);
        return true;
    }

    private async Task<(RedFolderAlert Alert, User Owner)?> CheckInAlertAsync(string token, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(token) || await repository.FindAlertByCheckInTokenAsync(Hash(token), ct) is not { Enabled: true, TriggeredAtUtc: null } alert
            || await users.GetByIdAsync(alert.OwnerUserId, ct) is not { } owner)
        {
            return null;
        }

        return (alert, owner);
    }

    /// <summary>Osoba i właściciel, gdy link „zablokuj dostęp” jest ważny.</summary>
    public async Task<(string Recipient, string Owner)?> GetBlockPageAsync(string token, CancellationToken ct = default) =>
        await BlockTargetAsync(token, ct) is { } found ? (found.Recipient.Name, OwnerName(found.Owner)) : null;

    /// <summary>Właściciel blokuje dostęp w karencji: żyje, więc linki są unieważniane, a odliczanie zaczyna się od nowa.</summary>
    public async Task<bool> BlockAsync(string token, CancellationToken ct = default)
    {
        if (await BlockTargetAsync(token, ct) is not { } found)
        {
            return false;
        }

        await RevokeAllAsync(found.Owner.Id, ct);
        await LogAsync(found.Owner.Id, found.Recipient.Id, RedFolderAlertEventKind.AccessBlocked, null, ct);
        await TrySendAsync(new EmailMessage(found.Recipient.Email, found.Recipient.Name, $"{OwnerName(found.Owner)} - czerwona teczka niepotrzebna",
            $"{found.Recipient.Name}, {OwnerName(found.Owner)} potwierdza, że wszystko w porządku - dostęp do czerwonej teczki został zamknięty, a link unieważniony."),
            found.Owner.Id, found.Recipient.Id, ct);
        return true;
    }

    private async Task<(RedFolderRecipient Recipient, User Owner)?> BlockTargetAsync(string token, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(token) || await repository.FindRecipientByBlockTokenAsync(Hash(token), ct) is not { AccessGrantedAtUtc: null } recipient
            || recipient.AccessRequestedAtUtc is null || await users.GetByIdAsync(recipient.OwnerUserId, ct) is not { } owner)
        {
            return null;
        }

        return (recipient, owner);
    }

    // ---------------------------------------------------------------- pomocnicze

    /// <summary>
    /// Wiadomość dla osoby i jej link (null przy załączniku). Nowy link jest tylko w obiekcie <paramref name="recipient"/> - zapisuje go wywołujący
    /// w bieżącym wierszu: prawdziwa teczka i próba do właściciela przed wysyłką (<see cref="SaveLinkAsync"/>), teczka próbna dla osoby dopiero
    /// po udanej (SendRecipientTestAsync).
    /// </summary>
    private async Task<(EmailMessage Message, string? Link)> RecipientMessageAsync(User owner, RedFolderAlert alert, RedFolderRecipient recipient, MessageKind kind,
        CancellationToken ct)
    {
        var name = OwnerName(owner);
        var test = kind != MessageKind.Real;
        var recipientTest = kind == MessageKind.RecipientTest;
        // W próbie dla osoby nie ma prawdziwej treści - zamiast wiadomości osobistej tylko informacja, że w prawdziwej tu będzie.
        var personal = alert.Message is not { } note ? string.Empty
            : recipientTest ? $"\n(W prawdziwej wiadomości w tym miejscu będzie wiadomość osobista od {name}.)\n" : $"\nWiadomość od {name}:\n{note}\n";
        var days = LastActivityDays(owner);
        var intro = kind switch
        {
            MessageKind.OwnerPreview => $"To wiadomość próbna - tak będzie wyglądać wiadomość dla osoby {recipient.Name} ({recipient.Email}).",
            MessageKind.RecipientTest => $"{recipient.Name}, dzień dobry.\n\nTO TYLKO PRÓBA - nic się nie stało. {name} sprawdza, czy „czerwona teczka” z aplikacji FinTeczka "
                                         + "dojdzie do Ciebie i czy uda Ci się ją otworzyć. Prawdziwa wiadomość wygląda tak samo, a teczka zawiera zestawienie finansów, "
                                         + "kont, polis, dokumentów i ważnych kontaktów. W tej próbie teczka jest pusta - ma tylko nagłówki sekcji.",
            _ => $"{recipient.Name}, dzień dobry.\n\nOd {days} dni nie ma aktywności na koncie {name} w aplikacji FinTeczka. {name} wskazuje Cię jako zaufaną osobę, " +
                 "która w takiej sytuacji ma dostać „czerwoną teczkę” - zestawienie finansów, kont, polis, dokumentów i ważnych kontaktów.",
        };
        var subject = recipientTest ? $"[PRÓBA] {name} - czerwona teczka (próba, nic się nie stało)" : $"{name} - czerwona teczka";
        if (alert.Delivery == RedFolderDelivery.Link)
        {
            var publicUrl = await mail.GetPublicUrlAsync(ct) ?? throw new DomainException("Brak adresu aplikacji z internetu (Ustawienia → Serwer i poczta).");
            var token = NewToken();
            IssueLink(recipient, Hash(token), clock.UtcNow + kind switch
            {
                MessageKind.Real => LinkLifetime,
                MessageKind.OwnerPreview => TestLinkLifetime,
                _ => RecipientTestLinkLifetime,
            }, kind);
            var link = $"{publicUrl}/teczka/{token}";
            return (new EmailMessage(recipient.Email, recipient.Name, subject,
                $"""
                {intro}

                Teczka jest pod osobistym linkiem{(recipientTest ? " (próbnym, ważnym 7 dni)" : test ? " (próbnym, ważnym 24 godziny)" : "")}:
                {link}

                Żeby ją otworzyć, odpowiesz na trzy pytania, które zna tylko {name} i Ty - odpowiedzią na każde jest jedno słowo.
                Plik PDF otworzy się hasłem złożonym z tych samych odpowiedzi (strona je podpowie).
                {(alert.GraceHours > 0 ? $"Po odpowiedziach dostęp otworzy się po {GraceText(alert.GraceHours)} - {name} może go w tym czasie zablokować.\n" : "")}
                Link jest tylko dla Ciebie - nie przekazuj go dalej. Każde otwarcie jest zapisywane, a o pierwszym dowiadują się pozostałe zaufane osoby.
                {(recipientTest ? "W próbie dostęp otwiera się od razu, a pozostałe osoby nie dostają informacji o otwarciu.\n" : "")}{personal}
                """), link);
        }

        // Data w treści i w nazwie pliku - z danych PDF (przygotowany zawczasu może pochodzić sprzed tygodni), dzisiejsza tylko dla świeżego.
        var pdf = (recipientTest ? await TestPdfAsync(recipient, ct) : await RecipientPdfAsync(owner, recipient, ct))
            ?? throw new DomainException(MissingPdfReason(owner, recipient, recipientTest));
        return (new EmailMessage(recipient.Email, recipient.Name, subject,
            $"""
            {intro}

            Teczka jest w załączonym pliku PDF (stan na {Format(pdf.AsOfUtc, "d MMMM yyyy")}). Plik otwiera się hasłem: to odpowiedzi na trzy pytania,
            wpisane jedna po drugiej bez spacji, małymi literami i bez polskich znaków (np. odpowiedzi „Kraków”, „Burek”, „zielony” dają hasło krakowburekzielony):
            1. {recipient.Question1}
            2. {recipient.Question2}
            3. {recipient.Question3}

            Nie przekazuj tej wiadomości dalej.
            {personal}
            """)
        {
            Attachments = [new EmailAttachment($"czerwona-teczka-{(recipientTest ? "proba-" : "")}{Format(pdf.AsOfUtc, "yyyy-MM-dd")}.pdf", "application/pdf", pdf.Content)],
        }, null);
    }

    /// <summary>Nowy osobisty link osoby (skrót tokenu, ważność, rodzaj) - od zera: bez błędnych prób, blokady, prośby o dostęp i biletu pobrania.</summary>
    private static void IssueLink(RedFolderRecipient recipient, string tokenHash, DateTime expiresAtUtc, MessageKind kind)
    {
        (recipient.AccessTokenHash, recipient.AccessExpiresAtUtc) = (tokenHash, expiresAtUtc);
        (recipient.AccessIsTest, recipient.AccessIsEmptyTest) = (kind != MessageKind.Real, kind == MessageKind.RecipientTest);
        (recipient.FailedAttempts, recipient.LockedUntilUtc, recipient.AccessRequestedAtUtc, recipient.AccessGrantedAtUtc, recipient.BlockTokenHash) = (0, null, null, null, null);
        (recipient.DownloadTicketHash, recipient.DownloadTicketExpiresAtUtc) = (null, null);
    }

    /// <summary>
    /// Link wydany w <paramref name="recipient"/> (<see cref="IssueLink"/>) zapisany w bieżącym wierszu osoby - tylko pola linku, bez kopii osoby
    /// (usunięta osoba nie wraca, zmiany właściciela zostają). False - osoby już nie ma.
    /// </summary>
    private async Task<bool> SaveLinkAsync(RedFolderRecipient recipient, MessageKind kind, CancellationToken ct) =>
        await repository.UpdateRecipientAsync(recipient.Id, r => IssueLink(r, recipient.AccessTokenHash!, recipient.AccessExpiresAtUtc!.Value, kind), ct) is not null;

    // ---------------------------------------------------------------- odpowiedzi i PDF przygotowane zawczasu (szyfrowanie danych)

    /// <summary>
    /// PDF teczek wszystkich osób przygotowane zawczasu - u właściciela, który szyfruje dane, z włączonym powiadomieniem, gdy jego klucze są
    /// otwarte (jest aktywny). Wysyłka i pobranie działają dzięki temu bez jego kluczy - właśnie wtedy, gdy go nie ma. Bez zmian w teczce
    /// i odpowiedziach PDF powstaje od nowa raz na dobę (bieżące wartości portfela). Przy wyłączonym powiadomieniu PDF są usuwane - pełna treść
    /// teczki nie zostaje w bazie ani w kopii zapasowej. Wynik - liczba przygotowanych.
    /// </summary>
    public async Task<int> PrepareDeliveriesAsync(Guid ownerId, CancellationToken ct = default)
    {
        if (await repository.GetAlertAsync(ownerId, ct) is not { Enabled: true })
        {
            // Usunięcie nie wymaga kluczy właściciela. Pusta teczka próbna zostaje: nie ma w niej danych, a zaplanowana próba i link próbny
            // działają także przy wyłączonym powiadomieniu (próbę można zrobić przed włączeniem).
            await repository.DeleteDeliveriesAsync(ownerId, [], ct);
            return 0;
        }

        // Znacznik otwarcia kluczy - po renderze musi być ten sam (niżej).
        if (!keyStore.IsEnabled(ownerId) || keyStore.UnlockStamp(ownerId) is not { } unlocked)
        {
            return 0;
        }

        var recipients = await repository.GetRecipientsAsync(ownerId, ct);
        await MigrateLegacyAnswersAsync(recipients, ct);
        await repository.DeleteDeliveriesAsync(ownerId, recipients.Select(r => r.Id).ToList(), ct);
        var stamps = (await repository.GetDeliveryStampsAsync(ownerId, ct)).ToDictionary(d => d.RecipientId, d => d.SourceStamp);
        // Konta (lokaty, salda) i nieruchomości we wpisach - przed znacznikiem zmian, żeby PDF nie był przygotowywany dwa razy.
        await redFolder.RefreshLinkedEntriesAsync(ownerId, ct);
        var source = $"{clock.Today:yyyy-MM-dd}|{await redFolder.GetEntriesStampAsync(ownerId, ct)}";
        var due = new List<(RedFolderRecipient Recipient, string Password, string Stamp)>();
        foreach (var recipient in recipients)
        {
            if (StoredAnswers(recipient) is not { } answers)
            {
                continue;
            }

            var stamp = Hash($"{source}|{recipient.AnswersVerifier}");
            if (!stamps.TryGetValue(recipient.Id, out var prepared) || prepared != stamp)
            {
                due.Add((recipient, RedFolderAnswers.Password(answers.Split('\n')), stamp));
            }
        }

        if (due.Count == 0)
        {
            return 0;
        }

        var pdfs = await redFolder.RenderProtectedPdfsAsync(ownerId, due.Select(d => d.Password).ToList(), ct);
        if (keyStore.UnlockStamp(ownerId) != unlocked)
        {
            // Klucze zamknęły się w trakcie renderu (wylogowanie, wygaśnięcie) albo otworzyły na nowo - wpisy teczki i portfel mogły się czytać
            // jako wartości neutralne. Taki pusty PDF z poprawnym znacznikiem zostałby do kolejnego przygotowania (i wyszedł do bliskich) -
            // zostają poprzednie, a nowe powstaną przy kolejnym przygotowaniu z otwartymi kluczami.
            logger.LogInformation("Klucze właściciela {OwnerId} zamknęły się albo otworzyły na nowo w trakcie przygotowania PDF teczki - PDF nie został zapisany",
                ownerId);
            return 0;
        }

        var now = clock.UtcNow;
        for (var i = 0; i < due.Count; i++)
        {
            await repository.UpsertDeliveryAsync(new RedFolderPreparedPdf
            {
                Id = due[i].Recipient.Id, OwnerUserId = ownerId, PreparedAtUtc = now, SourceStamp = due[i].Stamp, Pdf = Convert.ToBase64String(pdfs[i]),
            }, ct);
        }

        return due.Count;
    }

    /// <summary>PDF teczek wszystkich aktywnych teraz właścicieli (otwarte klucze) - zadanie w tle co kilka minut. Wynik - liczba przygotowanych.</summary>
    public async Task<int> PrepareActiveOwnersAsync(CancellationToken ct = default)
    {
        var count = 0;
        foreach (var ownerId in keyStore.UnlockedUserIds)
        {
            try
            {
                count += await PrepareDeliveriesAsync(ownerId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Nie udało się przygotować PDF teczki właściciela {OwnerId}", ownerId);
            }
        }

        return count;
    }

    /// <summary>
    /// Wylogowanie: PDF teczek właściciela przygotowane, póki jego klucze są jeszcze otwarte (zaraz się zamkną) - z ostatnimi zmianami, także gdy
    /// zadanie w tle (co 5 minut) nie zdążyło, np. tuż po pierwszym logowaniu po aktualizacji. Błąd nie blokuje wylogowania.
    /// </summary>
    public async Task PrepareBeforeSignOutAsync(Guid ownerId, CancellationToken ct = default)
    {
        try
        {
            await PrepareDeliveriesAsync(ownerId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Nie udało się przygotować PDF teczki właściciela {OwnerId} przy wylogowaniu", ownerId);
        }
    }

    /// <summary>PDF teczki i chwila, z której pochodzą jego dane: przygotowany zawczasu - chwila przygotowania (data „stan na” w pliku), świeży - teraz.</summary>
    private readonly record struct FolderPdf(byte[] Content, DateTime AsOfUtc);

    /// <summary>
    /// PDF teczki dla osoby (hasło - jej odpowiedzi): świeży z danych właściciela, gdy to możliwe (nie szyfruje danych albo jego klucze są otwarte
    /// przez cały render), a pod jego nieobecność - przygotowany zawczasu albo świeży, dopóki żadne jego dane nie są zaszyfrowane. Null - nie ma
    /// skąd go wziąć.
    /// </summary>
    private async Task<FolderPdf?> RecipientPdfAsync(User owner, RedFolderRecipient recipient, CancellationToken ct)
    {
        var answers = StoredAnswers(recipient);
        var unlocked = keyStore.UnlockStamp(owner.Id);
        if ((!keyStore.IsEnabled(owner.Id) || unlocked is not null) && answers is not null)
        {
            var fresh = await redFolder.RenderProtectedPdfAsync(owner.Id, RedFolderAnswers.Password(answers.Split('\n')), ct);
            // Klucze zamknięte (albo otwarte na nowo) w trakcie renderu - PDF mógł powstać z wartości neutralnych; zamiast niego przygotowany zawczasu.
            if (keyStore.UnlockStamp(owner.Id) == unlocked)
            {
                return new FolderPdf(fresh, clock.UtcNow);
            }
        }

        if (await repository.GetDeliveryAsync(recipient.Id, ct) is { Pdf.Length: > 0 } prepared)
        {
            return new FolderPdf(Convert.FromBase64String(prepared.Pdf), prepared.PreparedAtUtc);
        }

        // Bez przygotowanego PDF i bez kluczy właściciela: świeży PDF tylko wtedy, gdy żaden jego wiersz nie jest jeszcze zaszyfrowany (np. pierwsze
        // zaszyfrowanie się nie udało), a odpowiedzi są w dawnym zapisie kluczem serwera. Z zaszyfrowanymi wierszami raport miałby puste nazwy
        // i zera zamiast danych - lepiej żaden (wpis w dzienniku albo komunikat na stronie osoby).
        return answers is not null && !await sealedData.HasSealedOwnerRowsAsync(owner.Id, ct)
            ? new FolderPdf(await redFolder.RenderProtectedPdfAsync(owner.Id, RedFolderAnswers.Password(answers.Split('\n')), ct), clock.UtcNow)
            : null;
    }

    /// <summary>Czytelny powód braku PDF dla osoby - trafia do dziennika właściciela (wysyłka w załączniku) albo do komunikatu błędu.</summary>
    private string MissingPdfReason(User owner, RedFolderRecipient recipient, bool test) =>
        test ? "Brak pustej teczki przygotowanej przy planowaniu próby."
        : keyStore.IsEnabled(owner.Id) && !keyStore.IsUnlocked(owner.Id) && !AnswersLost(recipient)
            ? "Twoje dane są zaszyfrowane, a PDF teczki dla tej osoby nie został przygotowany zawczasu (powstaje podczas Twojej sesji w programie) - "
              + "po Twoim zalogowaniu wyjdzie przy kolejnej próbie."
            : "Odpowiedzi tej osoby są nieczytelne (przepadły razem z kluczami) - wpisz je ponownie (Edytuj).";

    private static string AnswersContext(Guid recipientId) => $"RedFolderRecipient.Answers|{recipientId:N}";

    /// <summary>Pusta teczka próbna przygotowana przy planowaniu (null - brak).</summary>
    private async Task<FolderPdf?> TestPdfAsync(RedFolderRecipient recipient, CancellationToken ct) =>
        await repository.GetTestPdfAsync(recipient.Id, ct) is { Pdf.Length: > 0 } prepared ? new FolderPdf(Convert.FromBase64String(prepared.Pdf), prepared.PreparedAtUtc) : null;

    /// <summary>
    /// Pusta teczka próbna zaszyfrowana odpowiedziami osoby (znormalizowanymi, wiersz na odpowiedź) - przy planowaniu próby i po zmianie
    /// odpowiedzi, dopóki próba czeka albo działa jej link. Zapisana kluczem serwera, więc wychodzi także pod nieobecność właściciela.
    /// </summary>
    private async Task PrepareTestPdfAsync(Guid ownerId, Guid recipientId, string answers, CancellationToken ct)
    {
        var pdf = await redFolder.RenderEmptyTestPdfAsync(ownerId, RedFolderAnswers.Password(answers.Split('\n')), ct);
        await repository.UpsertTestPdfAsync(new RedFolderTestPdf { Id = recipientId, OwnerUserId = ownerId, PreparedAtUtc = clock.UtcNow, Pdf = Convert.ToBase64String(pdf) }, ct);
    }

    /// <summary>
    /// Odpowiedzi przepadły razem z kluczami (właściciel zaczął od nowa albo administrator porzucił zamknięte klucze sejfu) - trzeba je wpisać
    /// ponownie, inaczej PDF teczki się nie odświeża. Każda zapisana osoba ma odpowiedzi w jednym z dwóch zapisów.
    /// </summary>
    private static bool AnswersLost(RedFolderRecipient recipient) => recipient.AnswersSealed is null && recipient.AnswersProtected.Length == 0;

    /// <summary>Odpowiedzi osoby (znormalizowane, wiersz na odpowiedź): z klucza teczki właściciela, gdy otwarty, albo z dawnego zapisu kluczem serwera.</summary>
    private string? StoredAnswers(RedFolderRecipient recipient) =>
        recipient.AnswersSealed is { } sealedAnswers ? sealer.Open(KeyArea.RedFolder, recipient.OwnerUserId, sealedAnswers, AnswersContext(recipient.Id))
        : recipient.AnswersProtected.Length > 0 ? protector.Unprotect(AnswersPurpose, recipient.AnswersProtected)
        : null;

    /// <summary>
    /// Zapis odpowiedzi: u właściciela szyfrującego dane - kluczem teczki (do PDF) i weryfikatorem z sekretem serwera (do strony pod linkiem);
    /// u pozostałych jak dotąd - kluczem serwera.
    /// </summary>
    private async Task SetAnswersAsync(RedFolderRecipient recipient, string normalized, CancellationToken ct)
    {
        if (sealer.TrySeal(KeyArea.RedFolder, recipient.OwnerUserId, normalized, AnswersContext(recipient.Id)) is { } sealedAnswers)
        {
            recipient.AnswersSealed = sealedAnswers;
            recipient.AnswersVerifier = Security.SecretVerifier.Create(normalized, await pepper.GetOrCreateAsync(ct), keyOptions.PasswordIterations);
            recipient.AnswersProtected = string.Empty;
        }
        else
        {
            recipient.AnswersProtected = protector.Protect(AnswersPurpose, normalized);
            (recipient.AnswersSealed, recipient.AnswersVerifier) = (null, null);
        }
    }

    /// <summary>
    /// Porównanie odpowiedzi osoby (podanych, znormalizowanych) z zapisanymi - weryfikatorem z sekretem serwera albo z dawnym zapisem kluczem
    /// serwera; null - nie da się ich teraz sprawdzić (nieczytelny sekret serwera, weryfikator z innym sekretem albo nieczytelne odpowiedzi).
    /// Sekret i odpowiedzi odczytane od razu, więc wiadomo to przed policzeniem próby.
    /// </summary>
    private async Task<Func<string, Task<bool>>?> AnswerCheckAsync(RedFolderRecipient recipient, CancellationToken ct)
    {
        if (recipient.AnswersVerifier is { } verifier)
        {
            return await pepper.TryGetAsync(ct) is { } serverPepper && Security.SecretVerifier.CanCheck(verifier, serverPepper)
                ? given => Task.Run(() => Security.SecretVerifier.Matches(verifier, given, serverPepper) == true, ct)
                : null;
        }

        return recipient.AnswersProtected.Length > 0 && protector.Unprotect(AnswersPurpose, recipient.AnswersProtected) is { } stored
            ? given => Task.FromResult(CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(stored)))
            : null;
    }

    /// <summary>Odpowiedzi zapisane przed włączeniem szyfrowania (kluczem serwera) przechodzą na klucz teczki właściciela i weryfikator.</summary>
    private async Task MigrateLegacyAnswersAsync(IReadOnlyList<RedFolderRecipient> recipients, CancellationToken ct)
    {
        foreach (var recipient in recipients.Where(r => r.AnswersSealed is null && r.AnswersProtected.Length > 0))
        {
            if (protector.Unprotect(AnswersPurpose, recipient.AnswersProtected) is not { } plain)
            {
                continue; // nieczytelne (utracone klucze) - właściciel ustawi je ponownie
            }

            await SetAnswersAsync(recipient, plain, ct);
            await repository.UpdateRecipientAsync(recipient.Id, current =>
                (current.AnswersSealed, current.AnswersVerifier, current.AnswersProtected) = (recipient.AnswersSealed, recipient.AnswersVerifier, recipient.AnswersProtected), ct);
        }
    }

    private async Task<(RedFolderRecipient? Recipient, RedFolderAlert? Alert, User? Owner)> ActiveLinkAsync(string token, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 100 || await repository.FindRecipientByAccessTokenAsync(Hash(token), ct) is not { } recipient
            || !HasActiveLink(recipient, clock.UtcNow))
        {
            return (null, null, null);
        }

        var alert = await repository.GetAlertAsync(recipient.OwnerUserId, ct) ?? (recipient.AccessIsTest ? new RedFolderAlert { OwnerUserId = recipient.OwnerUserId } : null);
        var owner = await users.GetByIdAsync(recipient.OwnerUserId, ct);
        // Prawdziwy link działa tylko po wysłaniu teczki, przy włączonym powiadomieniu (unieważnienie, wznowienie odliczania i wyłączenie go
        // zamykają), także gdy administrator zablokował konto właściciela - teczka ma dojść po jego śmierci; próbny - do końca ważności,
        // dopóki konto właściciela nie jest zablokowane.
        return alert is null || owner is null || !recipient.AccessIsTest && (alert.TriggeredAtUtc is null || !alert.Enabled)
               || recipient.AccessIsTest && !owner.IsActive
            ? (null, null, null)
            : (recipient, alert, owner);
    }

    /// <summary>
    /// Unieważnia linki osób i wznawia odliczanie od teraz - w bieżących wierszach: zapis kopii osób i ustawień odczytanych przed chwilą
    /// przywracał osoby usunięte w międzyczasie, odpowiedzi wyzerowane przy „zacznij od nowa” i cofał inne zmiany (np. ustawienia właściciela).
    /// </summary>
    private async Task RevokeAllAsync(Guid ownerId, CancellationToken ct)
    {
        foreach (var recipient in await repository.GetRecipientsAsync(ownerId, ct))
        {
            await repository.UpdateRecipientAsync(recipient.Id, r => r.RevokeAccess(), ct);
        }

        if (await repository.GetAlertAsync(ownerId, ct) is { } alert)
        {
            var now = clock.UtcNow;
            await repository.UpdateAlertAsync(alert.Id, a => a.Revoke(now), ct);
        }
    }

    private async Task<RedFolderRecipient> RecipientAsync(Guid ownerId, Guid recipientId, CancellationToken ct) =>
        (await repository.GetRecipientsAsync(ownerId, ct)).FirstOrDefault(r => r.Id == recipientId) ?? throw new DomainException("Nie ma takiej osoby.");

    /// <summary>
    /// Wiadomości poboczne (ostrzeżenia o próbach, informacje) - błąd poczty nie przerywa głównej operacji. W logu identyfikatory właściciela
    /// i osoby, której dotyczy wiadomość - temat zawiera imiona.
    /// </summary>
    private async Task TrySendAsync(EmailMessage message, Guid ownerId, Guid? recipientId, CancellationToken ct)
    {
        if (message.ToAddress.Length == 0)
        {
            return;
        }

        try
        {
            await mail.SendAsync(message, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var (error, cause) = ForLog(ex);
            logger.LogWarning(error, "Nie wysłano wiadomości czerwonej teczki właściciela {OwnerId} (osoba {RecipientId}): {Cause}", ownerId, recipientId, cause);
        }
    }

    /// <summary>
    /// Wyjątek do logu aplikacji (journal systemd, pliki logów) i krótki opis błędu - bez adresów i imion, które w bazie są zaszyfrowane kluczem
    /// serwera. Odrzucony adres i błąd serwera poczty powtarzają adres w komunikacie albo w odpowiedzi serwera (np. „550 5.1.1 anna@example.com:
    /// User unknown”), więc z nich tylko rodzaj, kod i typ przyczyny - pełny powód jest w dzienniku powiadomień właściciela. Pozostałe wyjątki
    /// (błąd w kodzie, bazy, PDF; komunikaty bez danych osób) - w całości.
    /// </summary>
    private static (Exception? Exception, string Cause) ForLog(Exception ex) => ex switch
    {
        EmailAddressRejectedException => (null, "adres odrzucony na stałe"),
        SmtpException smtp => (null, $"błąd serwera poczty {smtp.StatusCode}{(smtp.InnerException is { } inner ? $" ({inner.GetType().Name})" : "")}"),
        _ => (ex, ex.GetType().Name),
    };

    private Task LogAsync(Guid ownerId, Guid? recipientId, RedFolderAlertEventKind kind, string? detail, CancellationToken ct) =>
        repository.AddEventAsync(new RedFolderAlertEvent
        {
            OwnerUserId = ownerId, RecipientId = recipientId, AtUtc = clock.UtcNow, Kind = kind, Detail = detail is { Length: > 300 } ? detail[..300] : detail,
        }, ct);

    /// <summary>Ostatnia aktywność: użycie aplikacji, logowanie, potwierdzenie z maila albo włączenie powiadomienia.</summary>
    private static DateTime LastActivity(User owner, RedFolderAlert alert) =>
        new[] { owner.LastSeenAtUtc, owner.LastLoginAtUtc, alert.CheckInAtUtc, owner.CreatedAtUtc }.Max() ?? owner.CreatedAtUtc;

    private int LastActivityDays(User owner) =>
        Math.Max(0, (int)(clock.UtcNow - (new[] { owner.LastSeenAtUtc, owner.LastLoginAtUtc }.Max() ?? owner.CreatedAtUtc)).TotalDays);

    private bool GraceEnded(RedFolderAlert alert, RedFolderRecipient recipient) =>
        recipient.AccessRequestedAtUtc is { } requested && clock.UtcNow >= requested.AddHours(alert.GraceHours);

    private static bool HasActiveLink(RedFolderRecipient recipient, DateTime now) => recipient.AccessTokenHash is not null && recipient.AccessExpiresAtUtc > now;

    private static bool IsPermanentlyLocked(RedFolderRecipient recipient) => recipient.FailedAttempts >= RedFolderAlertRules.MaxFailedAttempts;

    /// <summary>Próby do najbliższej blokady.</summary>
    private static int AttemptsLeft(RedFolderRecipient recipient) =>
        RedFolderAlertRules.AttemptsPerLock - recipient.FailedAttempts % RedFolderAlertRules.AttemptsPerLock;

    private static string OwnerName(User owner) => DisplayNames.ForMessages(owner.DisplayName.Length > 0 ? owner.DisplayName : owner.UserName);

    private static string GraceText(int hours) => hours switch
    {
        24 => "dobie",
        168 => "7 dniach",
        _ => $"{hours} godzinach",
    };

    /// <summary>Data w czasie polskim, z polskimi nazwami miesięcy (niezależnie od kultury serwera).</summary>
    private string Format(DateTime utc, string format) => clock.ToLocal(utc).ToString(format, Pl);

    /// <summary>Losowy token do linku (256 bitów, base64url); w bazie tylko jego skrót.</summary>
    private static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
