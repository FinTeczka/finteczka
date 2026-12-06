using System.Text.RegularExpressions;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Security;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.RedFolder;
using FinTeczka.Domain.Users;

namespace FinTeczka.Application.Tests;

/// <summary>
/// Teczka próbna dla bliskiej osoby (Opis.txt pkt 35): w wybranym dniu i godzinie ta sama wiadomość co prawdziwa, wyraźnie oznaczona jako próba,
/// z PDF bez danych (same nagłówki sekcji) - także pod nieobecność właściciela; link próbny nigdy nie prowadzi do prawdziwej teczki.
/// </summary>
public sealed partial class RedFolderTestDeliveryTests
{
    private const string OwnerMail = "jan@example.com";
    private const string Password = "burekkrakowzielony";
    private static readonly RedFolderRecipientInput Anna =
        new("Anna", "anna@example.com", "Jak miał na imię nasz pierwszy pies?", "W jakim mieście był ślub?", "Ulubiony kolor babci?", "Burek", "Kraków", "zielony");

    [GeneratedRegex(@"/teczka/([A-Za-z0-9_-]{43})")]
    private static partial Regex AccessLink();

    private static async Task<(User Owner, RedFolderRecipientView Anna)> SetupAsync(TestHost host, RedFolderDelivery delivery)
    {
        var owner = await host.Users.RegisterAsync("jan", "Jan", TestHost.Password);
        await host.Users.UpdateProfileAsync(owner.Id, "Jan", OwnerMail, "auto");
        await host.Get<MailService>().SaveSettingsAsync(owner.Id,
            new MailSettingsInput("smtp.example.com", 587, true, "jan", "haslo-aplikacji", "finteczka@example.com", "FinTeczka", "https://finteczka.example.com/"));
        await host.OpenKeysAsync(owner);
        await host.RedFolder.SaveAsync(owner.Id, new RedFolderEntry
        {
            Category = RedFolderCategory.Insurance, Title = "Polisa na zycie", Institution = "PZU", Identifier = "PL-998877",
        });
        await host.Alerts.SaveRecipientAsync(owner.Id, null, Anna);
        await host.Alerts.SaveSettingsAsync(owner.Id, new RedFolderAlertInput(true, 30, delivery, 0, "Klucz do sejfu jest u notariusza."));
        return (owner, Assert.Single((await host.Alerts.GetAsync(owner.Id)).Recipients));
    }

    private static string Text(byte[] pdf, string password = Password)
    {
        return string.Concat(PdfText.Pages(pdf, password));
    }

    [Fact]
    public async Task Test_folder_goes_out_at_the_chosen_time_while_the_owner_is_away_marked_as_a_test_and_without_any_data()
    {
        using var host = new TestHost();
        var (owner, anna) = await SetupAsync(host, RedFolderDelivery.Attachment);
        var clock = host.Get<IAppClock>();

        await Assert.ThrowsAsync<DomainException>(() => host.Alerts.ScheduleTestAsync(owner.Id, anna.Id, clock.LocalNow.AddMinutes(-5)));
        var when = clock.LocalNow.Date.AddDays(2).AddHours(18);
        await host.Alerts.ScheduleTestAsync(owner.Id, anna.Id, when);
        Assert.Equal(clock.ToUtc(when), Assert.Single((await host.Alerts.GetAsync(owner.Id)).Recipients).TestScheduledAtUtc);

        // Właściciela nie ma - klucze zamknięte; przed czasem nic nie wychodzi, o czasie - próba (PDF przygotowany przy planowaniu).
        host.Get<UserKeyStore>().Lock(owner.Id);
        Assert.Equal(0, await host.Alerts.SendScheduledTestsAsync());
        host.Time.Advance(TimeSpan.FromDays(3));
        Assert.Equal(1, await host.Alerts.SendScheduledTestsAsync());
        Assert.Equal(0, await host.Alerts.SendScheduledTestsAsync()); // nie drugi raz

        var letter = Assert.Single(host.Mail.To(Anna.Email));
        Assert.StartsWith("[PRÓBA]", letter.Subject);
        Assert.Contains("TO TYLKO PRÓBA", letter.Body, StringComparison.Ordinal);
        Assert.Contains(Anna.Question1, letter.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("Klucz do sejfu", letter.Body, StringComparison.Ordinal); // treść wiadomości osobistej zostaje dla prawdziwej
        var text = Text(Assert.Single(letter.Attachments).Content);
        Assert.Contains("teczka bez danych", text, StringComparison.Ordinal);
        Assert.Contains("Konta inwestycyjne", text, StringComparison.OrdinalIgnoreCase); // nagłówki sekcji wersalikami
        Assert.Contains("Obligacje skarbowe", text, StringComparison.OrdinalIgnoreCase); // nagłówki sekcji wersalikami
        Assert.DoesNotContain("Polisa na zycie", text, StringComparison.Ordinal);
        Assert.DoesNotContain("PL-998877", text, StringComparison.Ordinal);

        var view = Assert.Single((await host.Alerts.GetAsync(owner.Id)).Recipients);
        Assert.Equal((null, true), (view.TestScheduledAtUtc, view.TestSentAtUtc is not null));
        Assert.Contains((await host.Alerts.GetAsync(owner.Id)).Events, e => e.Kind == RedFolderAlertEventKind.TestSent);
    }

    [Fact]
    public async Task Test_link_opens_right_away_gives_only_the_empty_folder_and_tells_nobody()
    {
        using var host = new TestHost();
        var (owner, anna) = await SetupAsync(host, RedFolderDelivery.Link);
        var clock = host.Get<IAppClock>();
        await host.Alerts.ScheduleTestAsync(owner.Id, anna.Id, clock.LocalNow.AddHours(2));
        host.Time.Advance(TimeSpan.FromHours(3));
        Assert.Equal(1, await host.Alerts.SendScheduledTestsAsync());

        var letter = Assert.Single(host.Mail.To(Anna.Email));
        Assert.Contains("próbnym, ważnym 7 dni", letter.Body, StringComparison.Ordinal);
        var token = AccessLink().Match(letter.Body).Groups[1].Value;
        var outcome = await host.Alerts.VerifyAnswersAsync(token, "burek", "krakow", "Zielony", "127.0.0.1");
        Assert.Equal(RedFolderAnswerResult.Granted, outcome.Result); // w próbie bez karencji

        var file = await host.Alerts.GetPdfAsync(token, outcome.Ticket!, "127.0.0.1");
        Assert.NotNull(file);
        var text = Text(file.Content);
        Assert.Contains("teczka bez danych", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Polisa na zycie", text, StringComparison.Ordinal);
        Assert.Empty(host.Mail.To(OwnerMail)); // otwarcie próby nie zawiadamia nikogo
    }

    [Fact]
    public async Task Link_page_tells_the_owner_preview_apart_from_the_test_folder_sent_to_the_person_and_from_the_real_one()
    {
        using var host = new TestHost();
        var (owner, anna) = await SetupAsync(host, RedFolderDelivery.Link);
        var clock = host.Get<IAppClock>();

        // „Próba do mnie” - link z wiadomości do właściciela, ważny dobę.
        var preview = AccessLink().Match((await host.Alerts.SendTestAsync(owner.Id, anna.Id))!).Groups[1].Value;
        var page = await host.Alerts.GetAccessPageAsync(preview);
        Assert.Equal((RedFolderAccessState.Questions, true, false), (page.State, page.IsTest, page.IsEmptyTest));

        // Teczka próbna wysłana Annie - link ważny 7 dni, z pustą teczką; wcześniej strona mówiła jej o wiadomości do właściciela i 24 godzinach.
        await host.Alerts.ScheduleTestAsync(owner.Id, anna.Id, clock.LocalNow.AddHours(1));
        host.Time.Advance(TimeSpan.FromHours(2));
        Assert.Equal(1, await host.Alerts.SendScheduledTestsAsync());
        var test = AccessLink().Match(Assert.Single(host.Mail.To(Anna.Email)).Body).Groups[1].Value;
        page = await host.Alerts.GetAccessPageAsync(test);
        Assert.Equal((RedFolderAccessState.Questions, true, true), (page.State, page.IsTest, page.IsEmptyTest));

        // Prawdziwa teczka - bez oznaczenia próby.
        foreach (var days in new[] { 16, 7, 6, 1 })
        {
            host.Time.Advance(TimeSpan.FromDays(days));
            await host.Alerts.RunChecksAsync();
        }

        var real = AccessLink().Match(host.Mail.To(Anna.Email)[^1].Body).Groups[1].Value;
        page = await host.Alerts.GetAccessPageAsync(real);
        Assert.Equal((RedFolderAccessState.Questions, false, false), (page.State, page.IsTest, page.IsEmptyTest));
    }

    [Fact]
    public async Task Planned_test_of_an_owner_blocked_by_the_admin_is_called_off_and_the_test_link_stops_working()
    {
        using var host = new TestHost();
        var (owner, anna) = await SetupAsync(host, RedFolderDelivery.Link);
        var clock = host.Get<IAppClock>();
        await host.Alerts.ScheduleTestAsync(owner.Id, anna.Id, clock.LocalNow.AddHours(1));
        host.Time.Advance(TimeSpan.FromHours(2));
        Assert.Equal(1, await host.Alerts.SendScheduledTestsAsync());
        var token = AccessLink().Match(Assert.Single(host.Mail.To(Anna.Email)).Body).Groups[1].Value;
        var ticket = (await host.Alerts.VerifyAnswersAsync(token, "burek", "krakow", "zielony", null)).Ticket!;
        await host.Alerts.ScheduleTestAsync(owner.Id, anna.Id, clock.LocalNow.AddHours(1)); // kolejna próba

        // Administrator blokuje konto właściciela (właściciel jest pierwszym użytkownikiem - blokuje go drugi administrator).
        var admin = await host.Users.RegisterAsync("ewa", "Ewa", TestHost.Password);
        await host.Users.AdminSetAdminAsync(owner.Id, TestHost.Password, admin.Id, true);
        await host.Users.AdminSetActiveAsync(admin.Id, owner.Id, false);

        // Link próbny przestaje działać od razu (strona, odpowiedzi, pobranie), a zaplanowana próba nie wychodzi - termin wyzerowany, wpis w dzienniku.
        Assert.Equal(RedFolderAccessState.Invalid, (await host.Alerts.GetAccessPageAsync(token)).State);
        Assert.Equal(RedFolderAnswerResult.Invalid, (await host.Alerts.VerifyAnswersAsync(token, "burek", "krakow", "zielony", null)).Result);
        Assert.Null(await host.Alerts.GetPdfAsync(token, ticket, null));
        host.Time.Advance(TimeSpan.FromHours(2));
        Assert.Equal(0, await host.Alerts.SendScheduledTestsAsync());
        Assert.Single(host.Mail.To(Anna.Email));
        var view = await host.Alerts.GetAsync(owner.Id);
        Assert.Null(Assert.Single(view.Recipients).TestScheduledAtUtc);
        Assert.Contains(view.Events, e => e.Kind == RedFolderAlertEventKind.TestSkipped);
    }

    [Fact]
    public async Task Changed_answers_prepare_the_empty_folder_again_for_a_planned_test_and_for_a_working_test_link()
    {
        using var host = new TestHost();
        var (owner, anna) = await SetupAsync(host, RedFolderDelivery.Link);
        var clock = host.Get<IAppClock>();
        await host.Alerts.ScheduleTestAsync(owner.Id, anna.Id, clock.LocalNow.AddHours(2));

        // Odpowiedzi zmienione po zaplanowaniu - pusta teczka otwiera się nowymi (wcześniej tylko tymi z chwili planowania: fałszywa porażka próby).
        await host.Alerts.SaveRecipientAsync(owner.Id, anna.Id, Anna with { Answer1 = "Azor", Answer2 = "Gdańsk", Answer3 = "niebieski" });
        host.Time.Advance(TimeSpan.FromHours(3));
        Assert.Equal(1, await host.Alerts.SendScheduledTestsAsync());
        var token = AccessLink().Match(Assert.Single(host.Mail.To(Anna.Email)).Body).Groups[1].Value;
        var outcome = await host.Alerts.VerifyAnswersAsync(token, "azor", "gdansk", "Niebieski", null);
        Assert.Equal(RedFolderAnswerResult.Granted, outcome.Result);
        var pdf = (await host.Alerts.GetPdfAsync(token, outcome.Ticket!, null))!.Content;
        Assert.Contains("teczka bez danych", Text(pdf, "azorgdanskniebieski"), StringComparison.Ordinal);
        Assert.ThrowsAny<Exception>(() => Text(pdf));

        // Kolejna zmiana, gdy link próbny jeszcze działa - ten sam link prowadzi do pustej teczki otwieranej najnowszymi odpowiedziami.
        await host.Alerts.SaveRecipientAsync(owner.Id, anna.Id, Anna with { Answer1 = "Reksio", Answer2 = "Toruń", Answer3 = "czerwony" });
        outcome = await host.Alerts.VerifyAnswersAsync(token, "reksio", "torun", "czerwony", null);
        Assert.Equal(RedFolderAnswerResult.Granted, outcome.Result);
        pdf = (await host.Alerts.GetPdfAsync(token, outcome.Ticket!, null))!.Content;
        Assert.Contains("teczka bez danych", Text(pdf, "reksiotorunczerwony"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Failed_test_waits_an_hour_is_logged_once_and_leaves_the_working_test_link_with_its_attempt_count()
    {
        using var host = new TestHost();
        var (owner, anna) = await SetupAsync(host, RedFolderDelivery.Link);
        var clock = host.Get<IAppClock>();
        async Task<List<RedFolderAlertEvent>> FailuresAsync() =>
            (await host.Alerts.GetAsync(owner.Id)).Events.Where(e => e.Kind == RedFolderAlertEventKind.SendFailed).ToList();

        // Działający link próbny (wiadomość próbna do właściciela) po dwóch błędnych odpowiedziach.
        var preview = AccessLink().Match((await host.Alerts.SendTestAsync(owner.Id, anna.Id))!).Groups[1].Value;
        Assert.Equal(RedFolderAnswerResult.Wrong, (await host.Alerts.VerifyAnswersAsync(preview, "azor", "krakow", "zielony", null)).Result);
        Assert.Equal(RedFolderAnswerResult.Wrong, (await host.Alerts.VerifyAnswersAsync(preview, "azor", "krakow", "zielony", null)).Result);

        await host.Alerts.ScheduleTestAsync(owner.Id, anna.Id, clock.LocalNow.AddHours(1));
        host.Mail.Failure = new InvalidOperationException("Serwer poczty niedostępny");
        host.Time.Advance(TimeSpan.FromHours(2));
        Assert.Equal(0, await host.Alerts.SendScheduledTestsAsync());

        // Nieudana wysyłka nie wydaje nowego linku - poprzedni działa dalej z tym samym licznikiem prób; próba czeka na kolejną.
        var page = await host.Alerts.GetAccessPageAsync(preview);
        Assert.Equal((RedFolderAccessState.Questions, 3), (page.State, page.AttemptsLeft));
        var failure = Assert.Single(await FailuresAsync());
        Assert.Contains("teczka próbna", failure.Detail, StringComparison.Ordinal);
        Assert.Contains("za godzinę", failure.Detail, StringComparison.Ordinal);
        Assert.NotNull(Assert.Single((await host.Alerts.GetAsync(owner.Id)).Recipients).TestScheduledAtUtc);

        // Poczta wraca, ale kolejna próba najwcześniej godzinę po nieudanej (wcześniej co 5 minut bez końca).
        host.Mail.Failure = null;
        host.Time.Advance(TimeSpan.FromMinutes(35));
        Assert.Equal(0, await host.Alerts.SendScheduledTestsAsync());
        host.Time.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal(1, await host.Alerts.SendScheduledTestsAsync());
        Assert.Single(host.Mail.To(Anna.Email));
        Assert.Single(await FailuresAsync());
        Assert.Contains((await host.Alerts.GetAsync(owner.Id)).Events, e => e.Kind == RedFolderAlertEventKind.TestSent);
    }

    [Fact]
    public async Task Changed_address_closes_the_working_test_link_but_not_the_real_one()
    {
        using var host = new TestHost();
        var (owner, anna) = await SetupAsync(host, RedFolderDelivery.Link);
        var clock = host.Get<IAppClock>();
        await host.Alerts.ScheduleTestAsync(owner.Id, anna.Id, clock.LocalNow.AddHours(1));
        host.Time.Advance(TimeSpan.FromHours(2));
        Assert.Equal(1, await host.Alerts.SendScheduledTestsAsync());
        var test = AccessLink().Match(Assert.Single(host.Mail.To(Anna.Email)).Body).Groups[1].Value;
        var unchanged = Anna with { Answer1 = null, Answer2 = null, Answer3 = null };

        // Sama wielkość liter adresu to ta sama skrzynka - link próbny działa dalej.
        await host.Alerts.SaveRecipientAsync(owner.Id, anna.Id, unchanged with { Email = "Anna@Example.com" });
        Assert.Equal(RedFolderAccessState.Questions, (await host.Alerts.GetAccessPageAsync(test)).State);

        // Próba poszła na adres z literówką - po poprawieniu adresu link z niej nie działa (wcześniej obcy miał 7 dni na zgadywanie odpowiedzi).
        await host.Alerts.SaveRecipientAsync(owner.Id, anna.Id, unchanged with { Email = "anna.nowak@example.com" });
        Assert.Equal(RedFolderAccessState.Invalid, (await host.Alerts.GetAccessPageAsync(test)).State);
        Assert.Equal(RedFolderAnswerResult.Invalid, (await host.Alerts.VerifyAnswersAsync(test, "burek", "krakow", "zielony", null)).Result);
        Assert.False(Assert.Single((await host.Alerts.GetAsync(owner.Id)).Recipients).HasLink);

        // Prawdziwy link wysłanej teczki zmiana adresu zostawia.
        foreach (var days in new[] { 16, 7, 6, 1 })
        {
            host.Time.Advance(TimeSpan.FromDays(days));
            await host.Alerts.RunChecksAsync();
        }

        var real = AccessLink().Match(Assert.Single(host.Mail.To("anna.nowak@example.com")).Body).Groups[1].Value;
        await host.Alerts.SaveRecipientAsync(owner.Id, anna.Id, unchanged);
        Assert.Equal(RedFolderAccessState.Questions, (await host.Alerts.GetAccessPageAsync(real)).State);
    }

    [Fact]
    public async Task Test_sent_while_the_owner_plans_the_next_one_keeps_the_new_date()
    {
        using var host = new TestHost();
        var (owner, anna) = await SetupAsync(host, RedFolderDelivery.Link);
        var clock = host.Get<IAppClock>();
        await host.Alerts.ScheduleTestAsync(owner.Id, anna.Id, clock.LocalNow.AddHours(1));
        host.Time.Advance(TimeSpan.FromHours(2));
        var next = clock.LocalNow.AddDays(3);

        // Właściciel planuje kolejną próbę, gdy zadanie w tle wysyła bieżącą - wcześniej zapis po wysyłce zerował nowy termin.
        host.Mail.Sending = async _ =>
        {
            host.Mail.Sending = null;
            await host.Alerts.ScheduleTestAsync(owner.Id, anna.Id, next);
        };
        Assert.Equal(1, await host.Alerts.SendScheduledTestsAsync());

        var view = Assert.Single((await host.Alerts.GetAsync(owner.Id)).Recipients);
        Assert.Equal(clock.ToUtc(next), view.TestScheduledAtUtc);
        Assert.NotNull(view.TestSentAtUtc);
        var token = AccessLink().Match(Assert.Single(host.Mail.To(Anna.Email)).Body).Groups[1].Value;
        Assert.Equal(RedFolderAccessState.Questions, (await host.Alerts.GetAccessPageAsync(token)).State); // link z wysłanej próby działa
    }

    [Fact]
    public async Task Test_is_called_off_with_a_log_entry_after_a_permanent_error_or_a_day_of_failures_and_cannot_be_planned_without_mail()
    {
        using var host = new TestHost();
        var (owner, anna) = await SetupAsync(host, RedFolderDelivery.Attachment);
        var clock = host.Get<IAppClock>();
        async Task<List<RedFolderAlertEvent>> FailuresAsync() =>
            (await host.Alerts.GetAsync(owner.Id)).Events.Where(e => e.Kind == RedFolderAlertEventKind.SendFailed).ToList();
        async Task<DateTime?> PlannedAsync() => Assert.Single((await host.Alerts.GetAsync(owner.Id)).Recipients).TestScheduledAtUtc;

        // Adres odrzucony na stałe (jak 550) - próba odwołana od razu, bez ponawiania.
        host.Mail.Rejected.Add(Anna.Email);
        await host.Alerts.ScheduleTestAsync(owner.Id, anna.Id, clock.LocalNow.AddHours(1));
        host.Time.Advance(TimeSpan.FromHours(2));
        Assert.Equal(0, await host.Alerts.SendScheduledTestsAsync());
        Assert.Null(await PlannedAsync());
        Assert.Contains("odwołana", Assert.Single(await FailuresAsync()).Detail, StringComparison.Ordinal);

        // Chwilowe błędy przez dobę od terminu: ponawiane co godzinę, w dzienniku tylko pierwszy błąd i odwołanie.
        host.Mail.Rejected.Clear();
        host.Mail.Failure = new InvalidOperationException("Serwer poczty niedostępny");
        await host.Alerts.ScheduleTestAsync(owner.Id, anna.Id, clock.LocalNow.AddHours(1));
        host.Time.Advance(TimeSpan.FromHours(1));
        for (var hour = 0; hour < 24; hour++)
        {
            Assert.Equal(0, await host.Alerts.SendScheduledTestsAsync());
            Assert.NotNull(await PlannedAsync());
            host.Time.Advance(TimeSpan.FromHours(1));
        }

        Assert.Equal(0, await host.Alerts.SendScheduledTestsAsync());
        Assert.Null(await PlannedAsync());
        Assert.Equal(3, (await FailuresAsync()).Count);
        Assert.Contains("odwołana", (await FailuresAsync())[0].Detail, StringComparison.Ordinal);

        // Poczta wyłączona po zaplanowaniu - odwołanie z wyjaśnieniem; bez poczty wychodzącej próby nie da się zaplanować.
        host.Mail.Failure = null;
        await host.Alerts.ScheduleTestAsync(owner.Id, anna.Id, clock.LocalNow.AddHours(1));
        await host.Get<MailService>().SaveSettingsAsync(owner.Id, new MailSettingsInput(null, 587, true, null, null, null, null, null));
        host.Time.Advance(TimeSpan.FromHours(2));
        Assert.Equal(0, await host.Alerts.SendScheduledTestsAsync());
        Assert.Null(await PlannedAsync());
        Assert.Contains("nie jest skonfigurowana", (await FailuresAsync())[0].Detail, StringComparison.Ordinal);
        var refused = await Assert.ThrowsAsync<DomainException>(() => host.Alerts.ScheduleTestAsync(owner.Id, anna.Id, clock.LocalNow.AddHours(1)));
        Assert.Contains("poczt", refused.Message, StringComparison.Ordinal);
        Assert.Empty(host.Mail.To(Anna.Email));
    }

    [Fact]
    public async Task Real_folder_is_never_replaced_by_a_test_and_local_times_follow_daylight_saving()
    {
        using var host = new TestHost();
        var (owner, anna) = await SetupAsync(host, RedFolderDelivery.Link);
        var clock = host.Get<IAppClock>();
        await host.Alerts.ScheduleTestAsync(owner.Id, anna.Id, clock.LocalNow.AddDays(40));

        // Prawdziwe powiadomienie (30 dni bez aktywności): osoba dostaje prawdziwy link, a zaplanowana próba zostaje pominięta.
        foreach (var days in new[] { 16, 7, 6, 1, 1 })
        {
            host.Time.Advance(TimeSpan.FromDays(days));
            await host.Alerts.RunChecksAsync();
        }

        var real = Assert.Single(host.Mail.To(Anna.Email));
        Assert.DoesNotContain("PRÓBA", real.Subject, StringComparison.Ordinal);
        await Assert.ThrowsAsync<DomainException>(() => host.Alerts.ScheduleTestAsync(owner.Id, anna.Id, clock.LocalNow.AddDays(1)));
        host.Time.Advance(TimeSpan.FromDays(15));
        Assert.Equal(0, await host.Alerts.SendScheduledTestsAsync());
        Assert.Single(host.Mail.To(Anna.Email));
        Assert.Contains((await host.Alerts.GetAsync(owner.Id)).Events, e => e.Kind == RedFolderAlertEventKind.TestSkipped);

        // Godzina wybrana w Polsce: zimą UTC+1, latem UTC+2, a godzina, której nie ma (zmiana czasu), przesuwa się na pierwszą istniejącą.
        Assert.Equal(new DateTime(2026, 1, 15, 17, 0, 0, DateTimeKind.Utc), clock.ToUtc(new DateTime(2026, 1, 15, 18, 0, 0)));
        Assert.Equal(new DateTime(2026, 7, 15, 16, 0, 0, DateTimeKind.Utc), clock.ToUtc(new DateTime(2026, 7, 15, 18, 0, 0)));
        Assert.Equal(new DateTime(2026, 3, 29, 1, 30, 0, DateTimeKind.Utc), clock.ToUtc(new DateTime(2026, 3, 29, 2, 30, 0)));
    }
}
