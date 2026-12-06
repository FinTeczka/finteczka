using System.Net.Mail;
using System.Text.RegularExpressions;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Security;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.RedFolder;
using FinTeczka.Domain.Users;
using Microsoft.Extensions.DependencyInjection;

namespace FinTeczka.Application.Tests;

/// <summary>Zmyślone osoby, adresy i odpowiedzi - bez prawdziwego serwera poczty.</summary>
public partial class RedFolderAlertServiceTests
{
    private const string Owner = "jan@example.com";
    private const string Anna = "anna@example.com";
    private static readonly RedFolderRecipientInput AnnaInput =
        new("Anna", Anna, "Jak miał na imię nasz pierwszy pies?", "W jakim mieście był ślub?", "Ulubiony kolor babci?", "Burek", "Kraków", "zielony");

    [GeneratedRegex(@"/teczka/([A-Za-z0-9_-]{43})")]
    private static partial Regex AccessLink();

    [GeneratedRegex(@"/teczka/jestem/([A-Za-z0-9_-]{43})")]
    private static partial Regex CheckInLink();

    [GeneratedRegex(@"/teczka/zablokuj/([A-Za-z0-9_-]{43})")]
    private static partial Regex BlockLink();

    private static async Task<User> SetupAsync(TestHost host, RedFolderDelivery delivery = RedFolderDelivery.Link, int graceHours = 0, bool enable = true)
    {
        var owner = await host.RegisterAsync("jan", "Jan"); // pierwszy użytkownik - administrator
        await host.Users.UpdateProfileAsync(owner.Id, "Jan", Owner, "auto");
        await host.Get<MailService>().SaveSettingsAsync(owner.Id,
            new MailSettingsInput("smtp.example.com", 587, true, "jan", "haslo-aplikacji", "finteczka@example.com", "FinTeczka", "https://finteczka.example.com/"));
        await host.Alerts.SaveRecipientAsync(owner.Id, null, AnnaInput);
        await host.Alerts.SaveSettingsAsync(owner.Id, new RedFolderAlertInput(enable, 30, delivery, graceHours, "Klucz do sejfu jest u notariusza."));
        return owner;
    }

    /// <summary>Przesuwa czas o podaną liczbę dni i uruchamia sprawdzanie jak zadanie w tle.</summary>
    private static async Task AdvanceAsync(TestHost host, double days)
    {
        host.Time.Advance(TimeSpan.FromDays(days));
        await host.Alerts.RunChecksAsync();
    }

    /// <summary>Do wysłania: ostrzeżenia 14, 7 i 1 dzień przed terminem, wysyłka dobę po ostatnim.</summary>
    private static async Task TriggerAsync(TestHost host)
    {
        await LastWarningAsync(host);
        await AdvanceAsync(host, 1);
    }

    /// <summary>Ostrzeżenia 14, 7 i 1 dzień przed terminem - teczka wyjdzie przy sprawdzaniu dobę później.</summary>
    private static async Task LastWarningAsync(TestHost host)
    {
        await AdvanceAsync(host, 16);
        await AdvanceAsync(host, 7);
        await AdvanceAsync(host, 6);
    }

    /// <summary>
    /// Usługa powiadomień na repozytorium z punktem zaczepienia przed zapisami (w osobnym zakresie usług, jak równoległe żądanie) - zmiany
    /// zrobione w nim przez właściciela albo zadanie w tle (zwykła usługa) trafiają między odczyt a zapis.
    /// </summary>
    private static (RedFolderAlertService Alerts, HookedRedFolderAlertRepository Repository) Hooked(TestHost host, IServiceScope scope)
    {
        var repository = new HookedRedFolderAlertRepository(host.Get<IRedFolderAlertRepository>());
        return (ActivatorUtilities.CreateInstance<RedFolderAlertService>(scope.ServiceProvider, repository), repository);
    }

    /// <summary>Zmiana przed drugim zapisem osoby - przy odpowiedziach pierwszy liczy próbę, drugi zapisuje wynik (po sprawdzeniu odpowiedzi).</summary>
    private static Func<string, Task> BeforeSecondRecipientWrite(Func<Task> change)
    {
        var writes = 0;
        return async method =>
        {
            if (method.EndsWith("RecipientAsync", StringComparison.Ordinal) && ++writes == 2)
            {
                await change();
            }
        };
    }

    [Fact]
    public async Task Owner_gets_three_warnings_and_trusted_person_gets_a_personal_link_a_day_after_the_last_one()
    {
        using var host = new TestHost();
        await SetupAsync(host);

        await AdvanceAsync(host, 15); // 15 dni do terminu - jeszcze bez ostrzeżenia
        Assert.Empty(host.Mail.Sent);
        await AdvanceAsync(host, 1);
        var first = Assert.Single(host.Mail.To(Owner));
        Assert.Contains("zostało 14 dni", first.Subject, StringComparison.Ordinal);
        Assert.Matches(CheckInLink(), first.Body);
        Assert.Contains("Anna (anna@example.com)", first.Body, StringComparison.Ordinal);
        await host.Alerts.RunChecksAsync(); // to samo ostrzeżenie nie wychodzi drugi raz
        Assert.Single(host.Mail.Sent);

        await AdvanceAsync(host, 7);
        await AdvanceAsync(host, 6);
        Assert.Contains("ostatnie ostrzeżenie", host.Mail.To(Owner)[^1].Subject, StringComparison.Ordinal);
        Assert.Empty(host.Mail.To(Anna));

        await AdvanceAsync(host, 1);
        var letter = Assert.Single(host.Mail.To(Anna));
        Assert.Contains("https://finteczka.example.com/teczka/", letter.Body, StringComparison.Ordinal);
        Assert.Contains("Klucz do sejfu jest u notariusza.", letter.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Burek", letter.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(letter.Attachments);
        Assert.Contains("została wysłana", host.Mail.To(Owner)[^1].Subject, StringComparison.Ordinal);
        Assert.Equal(5, host.Mail.Sent.Count); // 3 ostrzeżenia, teczka, informacja dla właściciela

        var token = AccessLink().Match(letter.Body).Groups[1].Value;
        var page = await host.Alerts.GetAccessPageAsync(token);
        Assert.Equal((RedFolderAccessState.Questions, "Jan", "Anna"), (page.State, page.OwnerName, page.RecipientName));
        Assert.Equal(AnnaInput.Question2, page.Questions[1]);
    }

    [Fact]
    public async Task Owner_address_rejected_for_good_does_not_stop_the_countdown_and_the_folder_still_goes_out()
    {
        using var host = new TestHost();
        var owner = await SetupAsync(host);
        host.Mail.Rejected.Add(Owner); // np. skrzynka usunięta - serwer odrzuca adres na stałe

        await TriggerAsync(host);

        Assert.Empty(host.Mail.To(Owner));
        Assert.Single(host.Mail.To(Anna));
        var events = (await host.Alerts.GetAsync(owner.Id)).Events;
        Assert.Equal(3, events.Count(e => e.Kind == RedFolderAlertEventKind.SendFailed && e.Detail!.Contains("do właściciela", StringComparison.Ordinal)));
        Assert.Contains(events, e => e.Kind == RedFolderAlertEventKind.Triggered);

        // Niepoprawny adres nie trafia do profilu, a bez poprawnego adresu powiadomienia nie da się włączyć.
        await Assert.ThrowsAsync<DomainException>(() => host.Users.UpdateProfileAsync(owner.Id, "Jan", "jan kowalski@example.com", "auto"));
        await Assert.ThrowsAsync<DomainException>(() => host.Users.UpdateProfileAsync(owner.Id, "Jan", "Jan <jan@example.com>", "auto"));
    }

    [Fact]
    public async Task Correct_password_alone_does_not_reset_the_countdown_only_a_completed_sign_in_does()
    {
        using var host = new TestHost();
        var owner = await SetupAsync(host);
        await AdvanceAsync(host, 16); // pierwsze ostrzeżenie

        // Ktoś z rodziny zna hasło, ale nie ma telefonu z kodem - zatrzymuje się na drugim kroku logowania; odliczanie trwa dalej.
        Assert.NotNull(await host.Users.ValidateCredentialsAsync("jan", TestHost.Password));
        Assert.Null((await host.Users.GetAsync(owner.Id))!.LastLoginAtUtc);
        await AdvanceAsync(host, 7);
        await AdvanceAsync(host, 6);
        await AdvanceAsync(host, 1);
        Assert.Single(host.Mail.To(Anna));

        // Zalogowanie zakończone drugim składnikiem (albo passkeyem) jest logowaniem.
        await host.Users.RecordLoginAsync(owner);
        Assert.Equal(host.Get<IAppClock>().UtcNow, (await host.Users.GetAsync(owner.Id))!.LastLoginAtUtc);
    }

    [Fact]
    public async Task While_the_server_key_vault_is_locked_warnings_are_not_used_up_and_the_folder_waits_for_a_warning_after_it_is_opened()
    {
        using var host = new TestHost();
        var owner = await SetupAsync(host);
        host.Mail.Rejected.Add(string.Empty); // jak serwer SMTP: pusty adres („brak adresu”) odrzucony na stałe
        await host.Alerts.ScheduleTestAsync(owner.Id, Assert.Single((await host.Alerts.GetAsync(owner.Id)).Recipients).Id,
            host.Get<IAppClock>().LocalNow.AddDays(1));
        var protector = (FakeSecretProtector)host.Get<ISecretProtector>();
        var keys = protector.ChangeKeys(); // nowy plik klucza z hosta: klucz serwera (adresy e-mail i nazwy) nieczytelny
        await host.Get<UserKeyMaintenance>().LoadAsync();

        await TriggerAsync(host); // termin minął, gdy sejf był zamknięty
        Assert.Equal(0, await host.Alerts.SendScheduledTestsAsync());

        Assert.Empty(host.Mail.Sent);
        var alert = await host.Get<IRedFolderAlertRepository>().GetAlertAsync(owner.Id);
        Assert.Equal((null, null, null), (alert!.LastWarningDays, alert.LastWarningAtUtc, alert.TriggeredAtUtc));

        // Administrator otwiera sejf: najpierw zaległe ostatnie ostrzeżenie, teczka najwcześniej dobę później.
        protector.RestoreKeys(keys);
        await host.Get<UserKeyMaintenance>().LoadAsync();
        await host.Alerts.RunChecksAsync();
        Assert.Contains("ostatnie ostrzeżenie", Assert.Single(host.Mail.To(Owner)).Subject, StringComparison.Ordinal);
        Assert.Empty(host.Mail.To(Anna));
        await AdvanceAsync(host, 1);
        Assert.Single(host.Mail.To(Anna));
    }

    [Fact]
    public async Task Parallel_wrong_answers_cannot_bypass_the_attempt_limit()
    {
        using var host = new TestHost();
        await SetupAsync(host);
        await TriggerAsync(host);
        var token = AccessLink().Match(host.Mail.To(Anna)[0].Body).Groups[1].Value;

        // 20 równoległych prób z jednej strony (token formularza działa wielokrotnie) - wcześniej każda czytała ten sam licznik.
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(i => Task.Run(() => host.Alerts.VerifyAnswersAsync(token, "zgadywane" + i, "krakow", "zielony", "127.0.0.1"))));

        // Po piątej błędnej link jest zablokowany - pozostałe próby nie są już porównywane z odpowiedziami.
        Assert.Equal(4, outcomes.Count(o => o.Result == RedFolderAnswerResult.Wrong));
        Assert.Equal(16, outcomes.Count(o => o.Result == RedFolderAnswerResult.Locked));
        Assert.Equal(RedFolderAnswerResult.Locked, (await host.Alerts.VerifyAnswersAsync(token, "burek", "krakow", "zielony", "127.0.0.1")).Result);
    }

    [Fact]
    public async Task Correct_answers_ignore_case_and_polish_letters_and_give_a_pdf_locked_with_the_same_words()
    {
        using var host = new TestHost();
        await SetupAsync(host);
        await TriggerAsync(host);
        var token = AccessLink().Match(host.Mail.To(Anna)[0].Body).Groups[1].Value;

        var outcome = await host.Alerts.VerifyAnswersAsync(token, " BUREK ", "krakow", "Zielony", "127.0.0.1");

        Assert.Equal(RedFolderAnswerResult.Granted, outcome.Result);
        Assert.Equal("burekkrakowzielony", outcome.Password);
        var file = await host.Alerts.GetPdfAsync(token, outcome.Ticket!, "127.0.0.1");
        Assert.NotNull(file);
        Assert.NotEmpty(PdfText.Pages(file.Content, "burekkrakowzielony"));
        Assert.ThrowsAny<Exception>(() => PdfText.Pages(file.Content));
        Assert.Contains("otwarto", host.Mail.To(Owner)[^1].Subject, StringComparison.Ordinal);

        // Bilet ważny 30 minut, potem trzeba znów odpowiedzieć.
        host.Time.Advance(TimeSpan.FromMinutes(31));
        Assert.Null(await host.Alerts.GetPdfAsync(token, outcome.Ticket!, null));
        Assert.Null(await host.Alerts.GetPdfAsync("zly-token", outcome.Ticket!, null));
    }

    [Fact]
    public async Task Wrong_answers_lock_the_link_for_a_day_and_tell_the_owner()
    {
        using var host = new TestHost();
        await SetupAsync(host);
        await TriggerAsync(host);
        var token = AccessLink().Match(host.Mail.To(Anna)[0].Body).Groups[1].Value;

        for (var left = 4; left >= 1; left--)
        {
            var wrong = await host.Alerts.VerifyAnswersAsync(token, "Azor", "Kraków", "zielony", null);
            Assert.Equal((RedFolderAnswerResult.Wrong, left), (wrong.Result, wrong.AttemptsLeft));
        }

        Assert.Equal(RedFolderAnswerResult.Locked, (await host.Alerts.VerifyAnswersAsync(token, "Azor", "Kraków", "zielony", null)).Result);
        Assert.Contains("zablokowano", host.Mail.To(Owner)[^1].Subject, StringComparison.Ordinal);
        // Zablokowany link nie sprawdza odpowiedzi - nawet poprawnych.
        Assert.Equal(RedFolderAnswerResult.Locked, (await host.Alerts.VerifyAnswersAsync(token, "Burek", "Kraków", "zielony", null)).Result);
        Assert.Equal(RedFolderAccessState.Locked, (await host.Alerts.GetAccessPageAsync(token)).State);

        host.Time.Advance(TimeSpan.FromHours(25));
        Assert.Equal(RedFolderAccessState.Questions, (await host.Alerts.GetAccessPageAsync(token)).State);
        Assert.Equal(RedFolderAnswerResult.Granted, (await host.Alerts.VerifyAnswersAsync(token, "Burek", "Kraków", "zielony", null)).Result);
    }

    [Fact]
    public async Task Answers_that_cannot_be_checked_now_use_up_no_attempts_and_new_answers_start_the_count_again()
    {
        using var host = new TestHost();
        var owner = await SetupAsync(host);
        await TriggerAsync(host);
        var token = AccessLink().Match(host.Mail.To(Anna)[0].Body).Groups[1].Value;
        var protector = (FakeSecretProtector)host.Get<ISecretProtector>();
        var keys = protector.ChangeKeys(); // sekret serwera do weryfikatora (i dawny zapis odpowiedzi) nieczytelny - np. zamknięty sejf kluczy

        // Poprawne odpowiedzi, których nie da się porównać - „teczka chwilowo niedostępna” bez liczenia prób (wcześniej 5 dawało dobę, 15 blokadę na stałe).
        for (var i = 0; i <= RedFolderAlertRules.MaxFailedAttempts; i++)
        {
            Assert.Equal(RedFolderAnswerResult.Unavailable, (await host.Alerts.VerifyAnswersAsync(token, "burek", "krakow", "zielony", null)).Result);
        }

        var page = await host.Alerts.GetAccessPageAsync(token);
        Assert.Equal((RedFolderAccessState.Questions, RedFolderAlertRules.AttemptsPerLock), (page.State, page.AttemptsLeft));
        protector.RestoreKeys(keys);
        Assert.Equal(RedFolderAnswerResult.Granted, (await host.Alerts.VerifyAnswersAsync(token, "burek", "krakow", "zielony", null)).Result);

        // Weryfikator z innym sekretem serwera (np. z kopii zapasowej z innej instalacji) - też bez liczenia prób.
        var anna = Assert.Single((await host.Alerts.GetAsync(owner.Id)).Recipients);
        var repository = host.Get<IRedFolderAlertRepository>();
        var foreign = SecretVerifier.Create("burek\nkrakow\nzielony", new ServerPepper("0123456789ABCDEF", new byte[32]), 1_000);
        await repository.UpdateRecipientAsync(anna.Id, r => r.AnswersVerifier = foreign);
        Assert.Equal(RedFolderAnswerResult.Unavailable, (await host.Alerts.VerifyAnswersAsync(token, "burek", "krakow", "zielony", null)).Result);
        Assert.Equal(RedFolderAlertRules.AttemptsPerLock, (await host.Alerts.GetAccessPageAsync(token)).AttemptsLeft);

        // Blokada z prób policzonych wcześniej (np. przed tą poprawką) znika, gdy właściciel wpisze odpowiedzi osoby ponownie.
        await repository.UpdateRecipientAsync(anna.Id, r => r.FailedAttempts = RedFolderAlertRules.MaxFailedAttempts);
        Assert.Equal(RedFolderAccessState.Locked, (await host.Alerts.GetAccessPageAsync(token)).State);
        await host.Alerts.SaveRecipientAsync(owner.Id, anna.Id, AnnaInput);
        page = await host.Alerts.GetAccessPageAsync(token);
        Assert.Equal((RedFolderAccessState.Questions, RedFolderAlertRules.AttemptsPerLock), (page.State, page.AttemptsLeft));
        Assert.Equal(RedFolderAnswerResult.Granted, (await host.Alerts.VerifyAnswersAsync(token, "burek", "krakow", "zielony", null)).Result);
    }

    [Fact]
    public async Task Using_the_app_or_confirming_from_the_warning_restarts_the_countdown()
    {
        using var host = new TestHost();
        var owner = await SetupAsync(host);
        await AdvanceAsync(host, 16);
        var warning = Assert.Single(host.Mail.To(Owner));

        // Wejście do aplikacji (ostatnia aktywność) - ostrzeżenia od nowa, teczka nie wychodzi.
        await host.Users.MarkSeenAsync((await host.Get<IUserRepository>().GetByIdAsync(owner.Id))!);
        await AdvanceAsync(host, 15);
        Assert.Single(host.Mail.To(Owner));
        await AdvanceAsync(host, 1);
        Assert.Equal(2, host.Mail.To(Owner).Count);

        // Link „wszystko w porządku” z najnowszego ostrzeżenia: strona bez zmian przy otwarciu, potwierdzenie przyciskiem.
        var token = CheckInLink().Match(host.Mail.To(Owner)[^1].Body).Groups[1].Value;
        Assert.Null(await host.Alerts.GetCheckInOwnerAsync(CheckInLink().Match(warning.Body).Groups[1].Value)); // starsze ostrzeżenie - nieaktualny
        Assert.Equal("Jan", await host.Alerts.GetCheckInOwnerAsync(token));
        Assert.True(await host.Alerts.CheckInAsync(token));
        await AdvanceAsync(host, 15);
        Assert.Equal(2, host.Mail.To(Owner).Count);
        await AdvanceAsync(host, 1);
        await AdvanceAsync(host, 7);
        Assert.Equal(4, host.Mail.To(Owner).Count); // po potwierdzeniu: znów 14 i 7 dni przed terminem
        Assert.Empty(host.Mail.To(Anna));
        Assert.Contains((await host.Alerts.GetAsync(owner.Id)).Events, e => e.Kind == RedFolderAlertEventKind.CheckIn);
    }

    [Fact]
    public async Task After_a_long_server_break_the_owner_still_gets_a_last_warning_a_day_before_sending()
    {
        using var host = new TestHost();
        await SetupAsync(host);

        await AdvanceAsync(host, 45); // serwer wyłączony przez cały okres - pierwsze sprawdzenie po terminie

        Assert.Contains("ostatnie ostrzeżenie", Assert.Single(host.Mail.Sent).Subject, StringComparison.Ordinal);
        await AdvanceAsync(host, 0.5);
        Assert.Empty(host.Mail.To(Anna));
        await AdvanceAsync(host, 0.5);
        Assert.Single(host.Mail.To(Anna));
    }

    [Fact]
    public async Task Grace_period_lets_the_owner_block_access_which_revokes_links_and_restarts_the_countdown()
    {
        using var host = new TestHost();
        var owner = await SetupAsync(host, graceHours: 48);
        await TriggerAsync(host);
        var token = AccessLink().Match(host.Mail.To(Anna)[0].Body).Groups[1].Value;

        var waiting = await host.Alerts.VerifyAnswersAsync(token, "burek", "krakow", "zielony", null);

        Assert.Equal(RedFolderAnswerResult.Waiting, waiting.Result);
        Assert.Equal(host.Time.GetUtcNow().UtcDateTime.AddHours(48), waiting.Until);
        Assert.Equal(RedFolderAccessState.Waiting, (await host.Alerts.GetAccessPageAsync(token)).State);
        var request = host.Mail.To(Owner)[^1];
        Assert.Contains("prosi o dostęp", request.Subject, StringComparison.Ordinal);
        var block = BlockLink().Match(request.Body).Groups[1].Value;
        Assert.Equal(("Anna", "Jan"), await host.Alerts.GetBlockPageAsync(block));

        Assert.True(await host.Alerts.BlockAsync(block));

        Assert.Equal(RedFolderAccessState.Invalid, (await host.Alerts.GetAccessPageAsync(token)).State);
        Assert.Contains("niepotrzebna", host.Mail.To(Anna)[^1].Subject, StringComparison.Ordinal);
        var view = await host.Alerts.GetAsync(owner.Id);
        Assert.Null(view.TriggeredAtUtc);
        Assert.NotNull(view.DeadlineUtc);
        Assert.False(await host.Alerts.BlockAsync(block));
    }

    [Fact]
    public async Task Without_a_block_access_opens_after_the_grace_period()
    {
        using var host = new TestHost();
        await SetupAsync(host, graceHours: 24);
        await TriggerAsync(host);
        var token = AccessLink().Match(host.Mail.To(Anna)[0].Body).Groups[1].Value;
        Assert.Equal(RedFolderAnswerResult.Waiting, (await host.Alerts.VerifyAnswersAsync(token, "burek", "krakow", "zielony", null)).Result);

        await AdvanceAsync(host, 1);

        Assert.Contains("dostęp do czerwonej teczki otwarty", host.Mail.To(Anna)[^1].Subject, StringComparison.Ordinal);
        Assert.Equal(RedFolderAnswerResult.Granted, (await host.Alerts.VerifyAnswersAsync(token, "burek", "krakow", "zielony", null)).Result);
    }

    [Fact]
    public async Task Attachment_delivery_sends_the_pdf_locked_with_the_answers_and_the_questions_in_the_letter()
    {
        using var host = new TestHost();
        await SetupAsync(host, RedFolderDelivery.Attachment);

        await TriggerAsync(host);

        var letter = Assert.Single(host.Mail.To(Anna));
        Assert.DoesNotMatch(AccessLink(), letter.Body);
        Assert.Contains(AnnaInput.Question1, letter.Body, StringComparison.Ordinal);
        var pdf = Assert.Single(letter.Attachments);
        Assert.Equal("application/pdf", pdf.ContentType);
        // Świeży PDF (klucze właściciela otwarte albo dane niezaszyfrowane) - z datą wysyłki.
        Assert.Contains("(stan na 14 listopada 2025)", letter.Body, StringComparison.Ordinal);
        Assert.Equal("czerwona-teczka-2025-11-14.pdf", pdf.FileName);
        Assert.NotEmpty(PdfText.Pages(pdf.Content, "burekkrakowzielony"));
    }

    [Fact]
    public async Task Failed_sending_is_retried_and_reported_to_the_owner()
    {
        using var host = new TestHost();
        await SetupAsync(host);
        await AdvanceAsync(host, 16);
        await AdvanceAsync(host, 7);
        await AdvanceAsync(host, 6);
        host.Mail.Failure = new InvalidOperationException("Serwer poczty niedostępny");

        await AdvanceAsync(host, 1);

        Assert.Empty(host.Mail.To(Anna));
        host.Mail.Failure = null;
        host.Time.Advance(TimeSpan.FromHours(1));
        await host.Alerts.RunChecksAsync();
        Assert.Single(host.Mail.To(Anna));
        Assert.Contains((await host.Alerts.GetAsync((await host.Get<IUserRepository>().GetByUserNameAsync("jan"))!.Id)).Events,
            e => e.Kind == RedFolderAlertEventKind.SendFailed);
    }

    [Fact]
    public async Task Failed_sending_leaves_ids_in_the_application_log_but_no_addresses_or_names()
    {
        using var host = new TestHost();
        var owner = await SetupAsync(host, graceHours: 24);
        var anna = Assert.Single((await host.Alerts.GetAsync(owner.Id)).Recipients);

        // Adresy Anny i właściciela odrzucone na stałe (jak 550): teczka próbna, ostrzeżenia, teczka i informacja dla właściciela nie wychodzą.
        host.Mail.Rejected.Add(Anna);
        host.Mail.Rejected.Add(Owner);
        await host.Alerts.ScheduleTestAsync(owner.Id, anna.Id, host.Get<IAppClock>().LocalNow.AddHours(1));
        host.Time.Advance(TimeSpan.FromHours(2));
        Assert.Equal(0, await host.Alerts.SendScheduledTestsAsync());
        await TriggerAsync(host);

        // Ponowna wysyłka teczki do Anny - chwilowy błąd serwera, którego odpowiedź powtarza adres (np. greylisting); kolejna dochodzi.
        host.Mail.Rejected.Clear();
        host.Mail.Failure = new SmtpFailedRecipientException(SmtpStatusCode.MailboxBusy, Anna, $"4.2.0 <{Anna}>: Recipient address rejected: Greylisted");
        host.Time.Advance(TimeSpan.FromHours(1));
        await host.Alerts.RunChecksAsync();
        host.Mail.Failure = null;
        host.Time.Advance(TimeSpan.FromHours(1));
        await host.Alerts.RunChecksAsync();

        // Prośba Anny o dostęp (temat z jej imieniem) nie dochodzi do właściciela - taki sam błąd z jego adresem.
        var token = AccessLink().Match(Assert.Single(host.Mail.To(Anna)).Body).Groups[1].Value;
        host.Mail.Failure = new SmtpFailedRecipientException(SmtpStatusCode.MailboxBusy, Owner, $"4.2.0 <{Owner}>: Recipient address rejected: Greylisted");
        Assert.Equal(RedFolderAnswerResult.Waiting, (await host.Alerts.VerifyAnswersAsync(token, "burek", "krakow", "zielony", null)).Result);

        // W logu aplikacji (journal, pliki logów) identyfikatory osoby i właściciela zamiast adresów i imion, które w bazie są zaszyfrowane.
        var logged = host.Logs.Entries.Where(e => e.Category == typeof(RedFolderAlertService).FullName).ToList();
        Assert.Equal(8, logged.Count); // próba, 3 ostrzeżenia, teczka, informacja dla właściciela, ponowna wysyłka, prośba o dostęp
        Assert.All(host.Logs.Entries, e =>
        {
            Assert.DoesNotContain(Anna, e.Text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Owner, e.Text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Anna", e.Text, StringComparison.Ordinal);
        });
        Assert.Contains(logged, e => e.Message.Contains(anna.Id.ToString(), StringComparison.Ordinal) && e.Message.Contains(owner.Id.ToString(), StringComparison.Ordinal));
        // Powód zostaje w dzienniku powiadomień - zaszyfrowanym, dla właściciela.
        Assert.Contains((await host.Alerts.GetAsync(owner.Id)).Events,
            e => e.Kind == RedFolderAlertEventKind.SendFailed && e.Detail!.Contains("skrzynka nie istnieje", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Test_message_goes_to_the_owner_with_a_link_valid_for_a_day_and_no_grace_period()
    {
        using var host = new TestHost();
        var owner = await SetupAsync(host, graceHours: 48, enable: false);
        var anna = (await host.Alerts.GetAsync(owner.Id)).Recipients[0];

        var link = await host.Alerts.SendTestAsync(owner.Id, anna.Id);

        var test = Assert.Single(host.Mail.Sent);
        Assert.Equal(Owner, test.ToAddress);
        Assert.StartsWith("[PRÓBA]", test.Subject, StringComparison.Ordinal);
        var token = AccessLink().Match(test.Body).Groups[1].Value;
        Assert.Equal($"https://finteczka.example.com/teczka/{token}", link); // ten sam link aplikacja pokazuje od razu
        Assert.True((await host.Alerts.GetAccessPageAsync(token)).IsTest);
        Assert.Equal(RedFolderAnswerResult.Granted, (await host.Alerts.VerifyAnswersAsync(token, "burek", "krakow", "zielony", null)).Result);
        host.Time.Advance(TimeSpan.FromHours(25));
        Assert.Equal(RedFolderAccessState.Invalid, (await host.Alerts.GetAccessPageAsync(token)).State);
    }

    [Fact]
    public async Task Revoking_after_sending_closes_links_and_restarts_the_countdown()
    {
        using var host = new TestHost();
        var owner = await SetupAsync(host);
        await TriggerAsync(host);
        var token = AccessLink().Match(host.Mail.To(Anna)[0].Body).Groups[1].Value;

        await host.Alerts.RevokeAsync(owner.Id);

        Assert.Equal(RedFolderAnswerResult.Invalid, (await host.Alerts.VerifyAnswersAsync(token, "burek", "krakow", "zielony", null)).Result);
        var view = await host.Alerts.GetAsync(owner.Id);
        Assert.Equal((null, host.Time.GetUtcNow().UtcDateTime.AddDays(30)), (view.TriggeredAtUtc, view.DeadlineUtc));
        Assert.Null(view.Recipients[0].NotifiedAtUtc);
    }

    [Fact]
    public async Task Answers_and_downloads_while_the_owner_removes_the_person_or_revokes_the_links_do_not_bring_them_back()
    {
        using var host = new TestHost();
        var owner = await SetupAsync(host);
        var piotr = await host.Alerts.SaveRecipientAsync(owner.Id, null, AnnaInput with { Name = "Piotr", Email = "piotr@example.com" });
        var anna = (await host.Alerts.GetAsync(owner.Id)).Recipients.Single(r => r.Name == "Anna").Id;
        // Wiadomości próbne do właściciela - linki ważne dobę, prowadzą do prawdziwej teczki.
        var annaLink = AccessLink().Match((await host.Alerts.SendTestAsync(owner.Id, anna))!).Groups[1].Value;
        var piotrLink = AccessLink().Match((await host.Alerts.SendTestAsync(owner.Id, piotr))!).Groups[1].Value;
        using var scope = host.CreateScope();
        var (alerts, repository) = Hooked(host, scope);

        // Właściciel usuwa Piotra, gdy jego odpowiedzi są sprawdzane - wcześniej zapis kopii osoby sprzed sprawdzania dodawał go z powrotem.
        repository.BeforeWrite = BeforeSecondRecipientWrite(() => host.Alerts.DeleteRecipientAsync(owner.Id, piotr));
        Assert.Equal(RedFolderAnswerResult.Invalid, (await alerts.VerifyAnswersAsync(piotrLink, "burek", "krakow", "zielony", null)).Result);
        Assert.Equal(["Anna"], (await host.Alerts.GetAsync(owner.Id)).Recipients.Select(r => r.Name));

        // Właściciel unieważnia linki, gdy PDF dla Anny się przygotowuje - pliku już nie ma, a link nie wraca (wcześniej znów działał).
        var ticket = (await host.Alerts.VerifyAnswersAsync(annaLink, "burek", "krakow", "zielony", null)).Ticket!;
        repository.BeforeWrite = async _ =>
        {
            repository.BeforeWrite = null;
            await host.Alerts.RevokeAsync(owner.Id);
        };
        Assert.Null(await alerts.GetPdfAsync(annaLink, ticket, null));
        Assert.Equal(RedFolderAccessState.Invalid, (await host.Alerts.GetAccessPageAsync(annaLink)).State);

        // Unieważnienie w trakcie sprawdzania odpowiedzi Anny (z nowej próby) - link też nie wraca.
        annaLink = AccessLink().Match((await host.Alerts.SendTestAsync(owner.Id, anna))!).Groups[1].Value;
        repository.BeforeWrite = BeforeSecondRecipientWrite(() => host.Alerts.RevokeAsync(owner.Id));
        Assert.Equal(RedFolderAnswerResult.Invalid, (await alerts.VerifyAnswersAsync(annaLink, "burek", "krakow", "zielony", null)).Result);
        Assert.Equal(RedFolderAccessState.Invalid, (await host.Alerts.GetAccessPageAsync(annaLink)).State);
        Assert.False(Assert.Single((await host.Alerts.GetAsync(owner.Id)).Recipients).HasLink);
    }

    [Fact]
    public async Task Confirmation_from_the_warning_or_saved_settings_do_not_undo_a_folder_sent_at_the_same_time()
    {
        using var host = new TestHost();
        var owner = await SetupAsync(host);
        await LastWarningAsync(host);
        var checkIn = CheckInLink().Match(host.Mail.To(Owner)[^1].Body).Groups[1].Value;
        using var scope = host.CreateScope();
        var (alerts, repository) = Hooked(host, scope);
        Func<string, Task> sendInTheMeantime = async _ =>
        {
            repository.BeforeWrite = null;
            await AdvanceAsync(host, 1); // zadanie w tle dobę po ostatnim ostrzeżeniu - teczka wychodzi
        };

        // „Wszystko w porządku” kliknięte w chwili wysyłki - wcześniej zapis kopii ustawień sprzed wysyłki ją cofał: link z maila Anny nie działał,
        // a teczka uchodziła za niewysłaną.
        repository.BeforeWrite = sendInTheMeantime;
        Assert.False(await alerts.CheckInAsync(checkIn));
        Assert.NotNull((await host.Alerts.GetAsync(owner.Id)).TriggeredAtUtc);
        var link = AccessLink().Match(Assert.Single(host.Mail.To(Anna)).Body).Groups[1].Value;
        Assert.Equal(RedFolderAccessState.Questions, (await host.Alerts.GetAccessPageAsync(link)).State);

        // To samo przy zapisie ustawień (nowa wiadomość osobista) po unieważnieniu linków i kolejnym okresie bez aktywności.
        await host.Alerts.RevokeAsync(owner.Id);
        await LastWarningAsync(host);
        repository.BeforeWrite = sendInTheMeantime;
        await alerts.SaveSettingsAsync(owner.Id, new RedFolderAlertInput(true, 30, RedFolderDelivery.Link, 0, "Klucz jest u notariusza Nowaka."));
        var view = await host.Alerts.GetAsync(owner.Id);
        Assert.Equal("Klucz jest u notariusza Nowaka.", view.Message);
        Assert.NotNull(view.TriggeredAtUtc);
        link = AccessLink().Match(host.Mail.To(Anna)[^1].Body).Groups[1].Value;
        Assert.Equal(RedFolderAccessState.Questions, (await host.Alerts.GetAccessPageAsync(link)).State);
    }

    [Fact]
    public async Task Access_is_not_opened_after_the_grace_period_when_the_owner_blocks_it_at_the_same_time()
    {
        using var host = new TestHost();
        var owner = await SetupAsync(host, graceHours: 24);
        await TriggerAsync(host);
        var token = AccessLink().Match(host.Mail.To(Anna)[0].Body).Groups[1].Value;
        Assert.Equal(RedFolderAnswerResult.Waiting, (await host.Alerts.VerifyAnswersAsync(token, "burek", "krakow", "zielony", null)).Result);
        var block = BlockLink().Match(host.Mail.To(Owner)[^1].Body).Groups[1].Value;
        using var scope = host.CreateScope();
        var (alerts, repository) = Hooked(host, scope);

        // Zadanie w tle otwiera dostęp po karencji, a właściciel w tej samej chwili blokuje go z maila - wcześniej zapis kopii osoby z początku
        // przebiegu przywracał zablokowany link z otwartym dostępem, a Anna dostawała wiadomość „dostęp otwarty”.
        repository.BeforeWrite = async _ =>
        {
            repository.BeforeWrite = null;
            Assert.True(await host.Alerts.BlockAsync(block));
        };
        host.Time.Advance(TimeSpan.FromDays(1));
        await alerts.RunChecksAsync();

        Assert.DoesNotContain(host.Mail.To(Anna), m => m.Subject.Contains("dostęp do czerwonej teczki otwarty", StringComparison.Ordinal));
        var view = await host.Alerts.GetAsync(owner.Id);
        var anna = Assert.Single(view.Recipients);
        Assert.Equal((false, null, null), (anna.HasLink, anna.AccessRequestedAtUtc, anna.NotifiedAtUtc));
        Assert.DoesNotContain(view.Events, e => e.Kind == RedFolderAlertEventKind.AccessGranted);
    }

    [Fact]
    public async Task Real_link_keeps_working_after_the_admin_blocks_the_owner_account()
    {
        using var host = new TestHost();
        var owner = await SetupAsync(host);
        await TriggerAsync(host);
        var token = AccessLink().Match(Assert.Single(host.Mail.To(Anna)).Body).Groups[1].Value;
        var admin = await host.RegisterAsync("ewa", "Ewa");
        await host.Users.AdminSetAdminAsync(owner.Id, TestHost.Password, admin.Id, true);

        await host.Users.AdminSetActiveAsync(admin.Id, owner.Id, false);

        // Teczka po śmierci właściciela ma dojść także wtedy, gdy administrator zablokował jego konto (link próbny - nie).
        Assert.Equal(RedFolderAccessState.Questions, (await host.Alerts.GetAccessPageAsync(token)).State);
        var outcome = await host.Alerts.VerifyAnswersAsync(token, "burek", "krakow", "zielony", null);
        Assert.Equal(RedFolderAnswerResult.Granted, outcome.Result);
        Assert.NotNull(await host.Alerts.GetPdfAsync(token, outcome.Ticket!, null));
    }

    [Fact]
    public async Task Disabling_after_sending_closes_the_links_and_enabling_again_starts_a_new_countdown_without_sending()
    {
        using var host = new TestHost();
        var owner = await SetupAsync(host);
        await TriggerAsync(host);
        var token = AccessLink().Match(host.Mail.To(Anna)[0].Body).Groups[1].Value;
        await host.Alerts.SaveRecipientAsync(owner.Id, null, AnnaInput with { Name = "Piotr", Email = "piotr@example.com" }); // dodany po wysłaniu

        var settings = new RedFolderAlertInput(false, 30, RedFolderDelivery.Link, 0, null);
        await host.Alerts.SaveSettingsAsync(owner.Id, settings);
        Assert.Equal(RedFolderAccessState.Invalid, (await host.Alerts.GetAccessPageAsync(token)).State);

        // Ponowne włączenie - nowe odliczanie; teczka nie wychodzi od razu do osoby dodanej po wysyłce.
        await host.Alerts.SaveSettingsAsync(owner.Id, settings with { Enabled = true });
        var sent = host.Mail.Sent.Count;
        await AdvanceAsync(host, 1);
        Assert.Equal(sent, host.Mail.Sent.Count);
        var view = await host.Alerts.GetAsync(owner.Id);
        Assert.Equal((null, host.Time.GetUtcNow().UtcDateTime.AddDays(29)), (view.TriggeredAtUtc, view.DeadlineUtc));
        Assert.Equal(RedFolderAccessState.Invalid, (await host.Alerts.GetAccessPageAsync(token)).State);
    }

    [Fact]
    public async Task Enabling_requires_mail_owner_email_public_address_for_links_and_a_trusted_person()
    {
        using var host = new TestHost();
        var owner = await host.RegisterAsync("jan", "Jan");
        var enable = new RedFolderAlertInput(true, 30, RedFolderDelivery.Link, 0, null);

        Assert.Contains("poczt", (await Assert.ThrowsAsync<DomainException>(() => host.Alerts.SaveSettingsAsync(owner.Id, enable))).Message, StringComparison.Ordinal);
        await host.Get<MailService>().SaveSettingsAsync(owner.Id, new MailSettingsInput("smtp.example.com", 587, true, null, null, "finteczka@example.com", null, null));
        Assert.Contains("adresu aplikacji", (await Assert.ThrowsAsync<DomainException>(() => host.Alerts.SaveSettingsAsync(owner.Id, enable))).Message, StringComparison.Ordinal);
        var attachment = enable with { Delivery = RedFolderDelivery.Attachment };
        Assert.Contains("e-mail", (await Assert.ThrowsAsync<DomainException>(() => host.Alerts.SaveSettingsAsync(owner.Id, attachment))).Message, StringComparison.Ordinal);
        await host.Users.UpdateProfileAsync(owner.Id, "Jan", Owner, "auto");
        Assert.Contains("zaufaną osobę", (await Assert.ThrowsAsync<DomainException>(() => host.Alerts.SaveSettingsAsync(owner.Id, attachment))).Message, StringComparison.Ordinal);

        // Odpowiedź to jedno słowo; przy edycji puste odpowiedzi zostają bez zmian.
        await Assert.ThrowsAsync<DomainException>(() => host.Alerts.SaveRecipientAsync(owner.Id, null, AnnaInput with { Answer2 = "Nowy Sącz" }));
        await Assert.ThrowsAsync<DomainException>(() => host.Alerts.SaveRecipientAsync(owner.Id, null, AnnaInput with { Answer3 = null }));
        var id = await host.Alerts.SaveRecipientAsync(owner.Id, null, AnnaInput);
        await host.Alerts.SaveRecipientAsync(owner.Id, id, AnnaInput with { Name = "Anna K.", Answer1 = null, Answer2 = null, Answer3 = null });
        await host.Alerts.SaveSettingsAsync(owner.Id, attachment);

        var stored = (await host.Get<IRedFolderAlertRepository>().GetRecipientsAsync(owner.Id)).Single();
        Assert.Equal("Anna K.", stored.Name);
        Assert.DoesNotContain("burek", stored.AnswersProtected, StringComparison.Ordinal); // odpowiedzi nie leżą w bazie jawnym tekstem
        await Assert.ThrowsAsync<DomainException>(() => host.Alerts.DeleteRecipientAsync(owner.Id, id)); // ostatnia osoba przy włączonym powiadomieniu
    }
}
