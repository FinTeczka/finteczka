using System.Text.RegularExpressions;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Security;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.RedFolder;
using FinTeczka.Domain.Settings;
using FinTeczka.Domain.Users;
using FinTeczka.Infrastructure.Persistence.EfCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace FinTeczka.Application.Tests.Security;

/// <summary>
/// Czerwona teczka z szyfrowaniem danych (etap 2): treść kluczem teczki właściciela, dane do wysyłki kluczem serwera, odpowiedzi z weryfikatorem,
/// PDF przygotowane zawczasu - teczka dochodzi do bliskich, choć klucze właściciela są zamknięte - i udostępnienie teczki przez klucze ECDH.
/// </summary>
public sealed partial class RedFolderEncryptionTests
{
    private const string OwnerMail = "jan@example.com";
    private const string Anna = "anna@example.com";
    private const string Password = "burekkrakowzielony";
    private static readonly RedFolderRecipientInput AnnaInput =
        new("Anna", Anna, "Jak miał na imię nasz pierwszy pies?", "W jakim mieście był ślub?", "Ulubiony kolor babci?", "Burek", "Kraków", "zielony");

    [GeneratedRegex(@"/teczka/([A-Za-z0-9_-]{43})")]
    private static partial Regex AccessLink();

    /// <summary>Właściciel bez szyfrowania (jak przed pierwszym logowaniem po wdrożeniu), z pocztą, wpisem teczki i jedną zaufaną osobą.</summary>
    private static async Task<User> SetupAsync(TestHost host, RedFolderDelivery delivery, bool encryptFirst)
    {
        var owner = await host.Users.RegisterAsync("jan", "Jan", TestHost.Password);
        await host.Users.UpdateProfileAsync(owner.Id, "Jan", OwnerMail, "auto");
        await host.Get<MailService>().SaveSettingsAsync(owner.Id,
            new MailSettingsInput("smtp.example.com", 587, true, "jan", "haslo-aplikacji", "finteczka@example.com", "FinTeczka", "https://finteczka.example.com/"));
        if (encryptFirst)
        {
            await host.OpenKeysAsync(owner);
        }

        await host.RedFolder.SaveAsync(owner.Id, new RedFolderEntry
        {
            Category = RedFolderCategory.Insurance, Title = "Polisa na życie", Institution = "PZU", Identifier = "PL-998877", Notes = "Oryginał w sejfie",
        });
        await host.Alerts.SaveRecipientAsync(owner.Id, null, AnnaInput);
        await host.Alerts.SaveSettingsAsync(owner.Id, new RedFolderAlertInput(true, 30, delivery, 0, "Klucz do sejfu jest u notariusza."));
        return owner;
    }

    /// <summary>Ostrzeżenia 14, 7 i 1 dzień przed terminem, wysyłka dobę po ostatnim - jak zadanie w tle.</summary>
    private static async Task TriggerAsync(TestHost host)
    {
        foreach (var days in new[] { 16, 7, 6, 1 })
        {
            host.Time.Advance(TimeSpan.FromDays(days));
            await host.Alerts.RunChecksAsync();
        }
    }

    private static string Text(byte[] pdf)
    {
        return string.Concat(PdfText.Pages(pdf, Password));
    }

    /// <summary>Wiersze tak, jak leżą w bazie - bez odszyfrowania.</summary>
    private static async Task<T> StoredAsync<T>(TestHost host, Func<IQueryable<T>, Task<T>> query) where T : class
    {
        await using var db = await host.Get<IDbContextFactory<FinTeczkaDbContext>>().CreateDbContextAsync();
        db.RawSealing = true;
        return await query(db.Set<T>().AsNoTracking());
    }

    /// <summary>Usługa powiadomień z rendererem PDF z punktem zaczepienia (w osobnym zakresie usług, jak zadanie w tle albo strona pod linkiem).</summary>
    private static (RedFolderAlertService Alerts, HookedRedFolderPdfRenderer Renderer) WithHookedRenderer(TestHost host, IServiceScope scope)
    {
        var renderer = new HookedRedFolderPdfRenderer(host.Get<IRedFolderPdfRenderer>());
        var redFolder = ActivatorUtilities.CreateInstance<RedFolderService>(scope.ServiceProvider, renderer);
        return (ActivatorUtilities.CreateInstance<RedFolderAlertService>(scope.ServiceProvider, redFolder), renderer);
    }

    [Fact]
    public async Task Folder_is_encrypted_after_the_first_login_and_reaches_relatives_as_an_attachment_while_the_owner_is_away()
    {
        using var host = new TestHost();
        var owner = await SetupAsync(host, RedFolderDelivery.Attachment, encryptFirst: false);
        Assert.NotEmpty((await host.Get<IRedFolderAlertRepository>().GetRecipientsAsync(owner.Id)).Single().AnswersProtected); // jak dotąd - kluczem serwera

        Assert.Equal(KeyOpenStatus.Enabled, (await host.OpenKeysAsync(owner)).Status);

        var entry = await StoredAsync<RedFolderEntry>(host, q => q.SingleAsync());
        Assert.True(SealedValue.IsSealed(entry.Sealed));
        Assert.Equal((string.Empty, null, null), (entry.Title, entry.Identifier, entry.Notes)); // treść tylko w pakiecie
        var storedRecipient = await StoredAsync<RedFolderRecipient>(host, q => q.SingleAsync());
        Assert.Equal((string.Empty, string.Empty), (storedRecipient.Name, storedRecipient.Email));
        Assert.Null((await StoredAsync<RedFolderAlert>(host, q => q.SingleAsync())).Message);
        Assert.Equal("Polisa na życie", (await host.RedFolder.GetEntriesAsync(owner.Id, owner.Id)).Single().Title);

        // Aktywny właściciel: odpowiedzi przechodzą na klucz teczki i weryfikator, a PDF dla Anny powstaje zawczasu - potem tylko przy zmianach
        // teczki i raz na dobę.
        Assert.Equal(1, await host.Alerts.PrepareDeliveriesAsync(owner.Id));
        var recipient = (await host.Get<IRedFolderAlertRepository>().GetRecipientsAsync(owner.Id)).Single();
        Assert.Empty(recipient.AnswersProtected);
        Assert.True(SealedValue.IsSealed(recipient.AnswersSealed));
        Assert.StartsWith("v1.", recipient.AnswersVerifier);
        Assert.True(SealedValue.IsSealed((await StoredAsync<RedFolderPreparedPdf>(host, q => q.SingleAsync())).Sealed));
        Assert.Equal(0, await host.Alerts.PrepareDeliveriesAsync(owner.Id));
        await host.RedFolder.SaveAsync(owner.Id, new RedFolderEntry { Category = RedFolderCategory.Contact, Title = "Notariusz Nowak" });
        Assert.Equal(1, await host.Alerts.PrepareDeliveriesAsync(owner.Id));
        host.Time.Advance(TimeSpan.FromDays(1));
        Assert.Equal(1, await host.Alerts.PrepareDeliveriesAsync(owner.Id));

        // Właściciela nie ma - jego klucze są zamknięte, a teczka i tak wychodzi: z PDF przygotowanego zawczasu.
        host.Get<UserKeyStore>().Lock(owner.Id);
        Assert.Equal(0, await host.Alerts.PrepareDeliveriesAsync(owner.Id));
        await TriggerAsync(host);

        var letter = Assert.Single(host.Mail.To(Anna));
        Assert.Contains("Klucz do sejfu jest u notariusza.", letter.Body, StringComparison.Ordinal); // wiadomość osobista - klucz serwera
        Assert.Contains(AnnaInput.Question1, letter.Body, StringComparison.Ordinal);
        Assert.NotEmpty(PdfText.Pages(Assert.Single(letter.Attachments).Content, Password));
    }

    [Fact]
    public async Task Link_checks_answers_with_the_verifier_and_gives_the_prepared_pdf_while_the_owner_is_away()
    {
        using var host = new TestHost();
        var owner = await SetupAsync(host, RedFolderDelivery.Link, encryptFirst: true);
        var recipient = (await host.Get<IRedFolderAlertRepository>().GetRecipientsAsync(owner.Id)).Single();
        Assert.Equal((string.Empty, true), (recipient.AnswersProtected, SealedValue.IsSealed(recipient.AnswersSealed))); // od razu kluczem teczki

        host.Get<UserKeyStore>().Lock(owner.Id);
        await TriggerAsync(host);
        var token = AccessLink().Match(host.Mail.To(Anna)[0].Body).Groups[1].Value;

        Assert.Equal(RedFolderAnswerResult.Wrong, (await host.Alerts.VerifyAnswersAsync(token, "Azor", "Kraków", "zielony", null)).Result);
        var outcome = await host.Alerts.VerifyAnswersAsync(token, " BUREK ", "krakow", "Zielony", "127.0.0.1");
        Assert.Equal((RedFolderAnswerResult.Granted, Password), (outcome.Result, outcome.Password));
        var file = await host.Alerts.GetPdfAsync(token, outcome.Ticket!, "127.0.0.1");
        Assert.NotNull(file);
        Assert.NotEmpty(PdfText.Pages(file.Content, Password));

        Assert.Equal("czerwona-teczka-2025-10-15.pdf", file.FileName); // data przygotowania pliku (przy włączeniu), nie pobrania
        Assert.False(host.Get<UserKeyStore>().IsUnlocked(owner.Id)); // przez cały czas bez kluczy właściciela
    }

    [Fact]
    public async Task Folder_prepared_in_advance_carries_the_date_it_was_prepared_in_the_letter_and_the_file_name()
    {
        using var host = new TestHost();
        var owner = await SetupAsync(host, RedFolderDelivery.Attachment, encryptFirst: true); // PDF przygotowany przy włączeniu, 15 października
        host.Get<UserKeyStore>().Lock(owner.Id);

        await TriggerAsync(host); // miesiąc później, bez właściciela - z PDF przygotowanego zawczasu

        // Wcześniej mail i nazwa pliku miały datę wysyłki („stan na 14 listopada”), choć dane w pliku były z 15 października.
        var letter = Assert.Single(host.Mail.To(Anna));
        Assert.Contains("(stan na 15 października 2025)", letter.Body, StringComparison.Ordinal);
        Assert.Equal("czerwona-teczka-2025-10-15.pdf", Assert.Single(letter.Attachments).FileName);
    }

    [Fact]
    public async Task Disabling_the_alert_removes_the_prepared_pdfs_with_the_folder_and_keeps_the_empty_test_folder_of_a_planned_test()
    {
        using var host = new TestHost();
        var owner = await SetupAsync(host, RedFolderDelivery.Attachment, encryptFirst: true);
        var repository = host.Get<IRedFolderAlertRepository>();
        var anna = Assert.Single(await repository.GetRecipientsAsync(owner.Id));
        Assert.Single(await repository.GetDeliveryStampsAsync(owner.Id)); // PDF z pełną treścią teczki - przygotowany przy włączeniu
        await host.Alerts.ScheduleTestAsync(owner.Id, anna.Id, host.Get<IAppClock>().LocalNow.AddDays(1));

        await host.Alerts.SaveSettingsAsync(owner.Id, new RedFolderAlertInput(false, 30, RedFolderDelivery.Attachment, 0, null));

        // Treść teczki nie zostaje w bazie (ani w kopii zapasowej .ftkopia); pusta teczka próbna - tak, bo zaplanowana próba wyjdzie i tak.
        Assert.Empty(await repository.GetDeliveryStampsAsync(owner.Id));
        Assert.NotNull(await repository.GetTestPdfAsync(anna.Id));
        host.Time.Advance(TimeSpan.FromDays(2));
        Assert.Equal(1, await host.Alerts.SendScheduledTestsAsync());
        Assert.Contains("teczka bez danych", Text(Assert.Single(Assert.Single(host.Mail.To(Anna)).Attachments).Content), StringComparison.Ordinal);

        // PDF zapisany przy wyłączonym powiadomieniu (np. przez zadanie w tle w trakcie wyłączania) znika przy kolejnym przygotowaniu - także
        // bez kluczy właściciela.
        await repository.UpsertDeliveryAsync(new RedFolderPreparedPdf
        {
            Id = anna.Id, OwnerUserId = owner.Id, PreparedAtUtc = host.Time.GetUtcNow().UtcDateTime, SourceStamp = "stary", Pdf = Convert.ToBase64String([1, 2, 3]),
        });
        host.Get<UserKeyStore>().Lock(owner.Id);
        Assert.Equal(0, await host.Alerts.PrepareDeliveriesAsync(owner.Id));
        Assert.Empty(await repository.GetDeliveryStampsAsync(owner.Id));
    }

    [Fact]
    public async Task Logout_prepares_the_folder_with_the_latest_changes_before_the_keys_close()
    {
        using var host = new TestHost();
        var owner = await SetupAsync(host, RedFolderDelivery.Attachment, encryptFirst: false);

        // Pierwsze logowanie po aktualizacji (szyfrowanie się włącza), zmiana w teczce i wylogowanie przed zadaniem w tle (co 5 minut).
        var session = (await host.OpenKeysAsync(owner)).Session!;
        await host.RedFolder.SaveAsync(owner.Id, new RedFolderEntry { Category = RedFolderCategory.Contact, Title = "Notariusz Nowak" });
        await host.Alerts.PrepareBeforeSignOutAsync(owner.Id);
        await host.Get<UserKeyService>().EndSessionAsync(owner.Id, session.SessionId);
        Assert.False(host.Get<UserKeyStore>().IsUnlocked(owner.Id));

        await TriggerAsync(host);

        var text = Text(Assert.Single(Assert.Single(host.Mail.To(Anna)).Attachments).Content);
        Assert.Contains("PL-998877", text, StringComparison.Ordinal);
        Assert.Contains("Notariusz Nowak", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Logout_goes_on_when_the_folder_cannot_be_prepared()
    {
        using var host = new TestHost();
        var owner = await SetupAsync(host, RedFolderDelivery.Attachment, encryptFirst: false);
        var session = (await host.OpenKeysAsync(owner)).Session!;
        // Sekret serwera nieczytelny (np. sejf kluczy zamknięty w trakcie sesji) - przeniesienie odpowiedzi na klucz teczki się nie udaje.
        await host.Get<ISettingsRepository>().SetAsync(SettingKeys.UserKeyPepper, "nieczytelny");

        await host.Alerts.PrepareBeforeSignOutAsync(owner.Id);
        await host.Get<UserKeyService>().EndSessionAsync(owner.Id, session.SessionId);

        Assert.False(host.Get<UserKeyStore>().IsUnlocked(owner.Id));
        Assert.Empty(await host.Get<IRedFolderAlertRepository>().GetDeliveryStampsAsync(owner.Id));
    }

    [Fact]
    public async Task Keys_closed_while_the_folder_is_rendered_leave_the_previous_pdf_instead_of_saving_one_read_without_them()
    {
        using var host = new TestHost();
        var owner = await SetupAsync(host, RedFolderDelivery.Attachment, encryptFirst: true); // PDF dla Anny przygotowany przy włączeniu
        var repository = host.Get<IRedFolderAlertRepository>();
        var store = host.Get<UserKeyStore>();
        var prepared = Assert.Single(await repository.GetDeliveryStampsAsync(owner.Id));
        await host.RedFolder.SaveAsync(owner.Id, new RedFolderEntry { Category = RedFolderCategory.Contact, Title = "Notariusz Nowak" });
        using var scope = host.CreateScope();
        var (alerts, renderer) = WithHookedRenderer(host, scope);

        // Zadanie w tle przygotowuje PDF po zmianie w teczce, a klucze właściciela zamykają się w trakcie renderu (wylogowanie, wygaśnięcie) -
        // wpisy czytają się wtedy jako wartości neutralne. Wcześniej taki pusty PDF zapisywał się z poprawnym znacznikiem i zostawał do kolejnego
        // przygotowania, więc pod nieobecność właściciela bliscy dostaliby pustą teczkę.
        renderer.BeforeRender = () => store.Lock(owner.Id);
        Assert.Equal(0, await alerts.PrepareDeliveriesAsync(owner.Id));
        Assert.Equal(prepared, Assert.Single(await repository.GetDeliveryStampsAsync(owner.Id)));

        // Zamknięte i od razu otwarte na nowo (np. ponowne logowanie) - też bez zapisu: część odczytów mogła trafić na zamknięte klucze.
        await host.OpenKeysAsync(owner);
        renderer.BeforeRender = () =>
        {
            store.Lock(owner.Id);
            Task.Run(() => host.OpenKeysAsync(owner)).GetAwaiter().GetResult();
        };
        Assert.Equal(0, await alerts.PrepareDeliveriesAsync(owner.Id));
        Assert.Equal(prepared, Assert.Single(await repository.GetDeliveryStampsAsync(owner.Id)));

        // Klucze otwarte przez cały render - PDF z ostatnią zmianą; to on wychodzi do Anny pod nieobecność właściciela.
        renderer.BeforeRender = null;
        Assert.Equal(1, await alerts.PrepareDeliveriesAsync(owner.Id));
        store.Lock(owner.Id);
        await TriggerAsync(host);
        Assert.Contains("Notariusz Nowak", Text(Assert.Single(Assert.Single(host.Mail.To(Anna)).Attachments).Content), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Fresh_pdf_rendered_while_the_keys_close_gives_way_to_the_one_prepared_in_advance()
    {
        using var host = new TestHost();
        var owner = await SetupAsync(host, RedFolderDelivery.Attachment, encryptFirst: true); // PDF dla Anny przygotowany przy włączeniu
        var anna = Assert.Single((await host.Alerts.GetAsync(owner.Id)).Recipients);
        await host.RedFolder.SaveAsync(owner.Id, new RedFolderEntry { Category = RedFolderCategory.Contact, Title = "Notariusz Nowak" });
        var store = host.Get<UserKeyStore>();
        using var scope = host.CreateScope();
        var (alerts, renderer) = WithHookedRenderer(host, scope);

        // Przy otwartych kluczach PDF powstaje od razu z bieżących danych (tu próba do właściciela z załącznikiem; tak samo wysyłka i pobranie
        // z linku), ale klucze zamykają się w trakcie renderu - zamiast PDF, który mógł powstać z wartości neutralnych, wychodzi przygotowany
        // zawczasu (bez wpisu dodanego później).
        renderer.BeforeRender = () => store.Lock(owner.Id);
        await alerts.SendTestAsync(owner.Id, anna.Id);

        var text = Text(Assert.Single(Assert.Single(host.Mail.To(OwnerMail)).Attachments).Content);
        Assert.Contains("PL-998877", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Notariusz Nowak", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_prepared_pdf_a_fresh_one_is_made_without_keys_while_none_of_the_owner_data_is_encrypted_yet()
    {
        using var host = new TestHost();
        var owner = await SetupAsync(host, RedFolderDelivery.Attachment, encryptFirst: false);
        // Szyfrowanie włączone, ale żaden wiersz nie jest jeszcze zaszyfrowany (np. pierwsze zaszyfrowanie się nie udało), a klucze są zamknięte.
        host.Get<UserKeyStore>().MarkEnabled(owner.Id);

        await TriggerAsync(host);

        var text = Text(Assert.Single(Assert.Single(host.Mail.To(Anna)).Attachments).Content);
        Assert.Contains("PL-998877", text, StringComparison.Ordinal);
        Assert.False(host.Get<UserKeyStore>().IsUnlocked(owner.Id));
    }

    [Fact]
    public async Task Attachment_without_a_prepared_pdf_leaves_one_clear_log_entry_and_goes_out_after_the_owner_signs_in()
    {
        using var host = new TestHost();
        var owner = await SetupAsync(host, RedFolderDelivery.Attachment, encryptFirst: false);
        // Pierwsze logowanie po aktualizacji szyfruje dane, a klucze zamykają się bez wylogowania (np. restart serwera) - PDF nie powstał.
        await host.OpenKeysAsync(owner);
        host.Get<UserKeyStore>().Lock(owner.Id);

        await TriggerAsync(host);
        for (var hour = 0; hour < 3; hour++)
        {
            host.Time.Advance(TimeSpan.FromHours(1));
            await host.Alerts.RunChecksAsync();
        }

        // Dane zaszyfrowane - bez kluczy PDF miałby puste wartości, więc teczka czeka; właściciel widzi w dzienniku powód (raz, nie co godzinę).
        Assert.Empty(host.Mail.To(Anna));
        var failure = Assert.Single((await host.Alerts.GetAsync(owner.Id)).Events, e => e.Kind == RedFolderAlertEventKind.SendFailed);
        Assert.Contains("nie został przygotowany zawczasu", failure.Detail, StringComparison.Ordinal);

        await host.OpenKeysAsync(owner);
        host.Time.Advance(TimeSpan.FromHours(1));
        await host.Alerts.RunChecksAsync();
        Assert.Contains("PL-998877", Text(Assert.Single(Assert.Single(host.Mail.To(Anna)).Attachments).Content), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Link_without_a_prepared_pdf_reports_the_folder_as_unavailable_instead_of_an_expired_ticket()
    {
        using var host = new TestHost();
        var owner = await SetupAsync(host, RedFolderDelivery.Link, encryptFirst: false);
        await host.OpenKeysAsync(owner);
        host.Get<UserKeyStore>().Lock(owner.Id);
        await TriggerAsync(host);
        var token = AccessLink().Match(Assert.Single(host.Mail.To(Anna)).Body).Groups[1].Value;
        var outcome = await host.Alerts.VerifyAnswersAsync(token, "burek", "krakow", "zielony", null);
        Assert.Equal(RedFolderAnswerResult.Granted, outcome.Result);

        // Bilet ważny, ale pliku nie ma skąd wziąć - wyjaśnienie dla strony zamiast null jak przy nieważnym bilecie (strona wracała do pytań w kółko).
        var unavailable = await Assert.ThrowsAsync<DomainException>(() => host.Alerts.GetPdfAsync(token, outcome.Ticket!, null));
        Assert.Contains("przygotowany zawczasu", unavailable.Message, StringComparison.Ordinal);
        Assert.Null(await host.Alerts.GetPdfAsync(token, "nieznany-bilet", null));
    }

    [Fact]
    public async Task Sending_in_the_background_does_not_bring_back_a_removed_person_nor_answers_and_a_test_cleared_in_the_meantime()
    {
        using var host = new TestHost();
        var owner = await SetupAsync(host, RedFolderDelivery.Link, encryptFirst: true);
        const string piotrMail = "piotr@example.com";
        var piotr = await host.Alerts.SaveRecipientAsync(owner.Id, null, AnnaInput with { Name = "Piotr", Email = piotrMail });
        await host.Alerts.ScheduleTestAsync(owner.Id, piotr, host.Get<IAppClock>().LocalNow.AddDays(60));
        var repository = host.Get<IRedFolderAlertRepository>();
        var anna = (await repository.GetRecipientsAsync(owner.Id)).Single(r => r.Name == "Anna").Id;

        // Zadanie w tle wysyła teczkę z kopiami osób z początku przebiegu, a w tym czasie właściciel usuwa Annę, „zaczyna od nowa” (odpowiedzi
        // Piotra zaszyfrowane kluczem teczki przepadają) i odwołuje próbę Piotra - wcześniej zapis tych kopii cofał wszystkie trzy zmiany.
        host.Mail.Sending = async message =>
        {
            if (message.ToAddress == Anna)
            {
                await repository.DeleteRecipientAsync(owner.Id, anna);
            }
            else if (message.ToAddress == piotrMail)
            {
                await host.Get<ISealedDataMigrator>().DiscardOwnerAsync(owner.Id);
                await host.Alerts.CancelTestAsync(owner.Id, piotr);
            }
        };
        await TriggerAsync(host);
        host.Mail.Sending = null;

        var left = Assert.Single((await host.Alerts.GetAsync(owner.Id)).Recipients);
        Assert.Equal(("Piotr", true, null), (left.Name, left.AnswersNeeded, left.TestScheduledAtUtc));
        Assert.NotNull(left.NotifiedAtUtc);
        var token = AccessLink().Match(Assert.Single(host.Mail.To(piotrMail)).Body).Groups[1].Value;
        Assert.Equal(RedFolderAccessState.Questions, (await host.Alerts.GetAccessPageAsync(token)).State);
    }

    [Fact]
    public async Task Shared_red_folder_stays_readable_for_the_grantee_while_the_owner_is_away_until_the_share_is_revoked()
    {
        using var host = new TestHost();
        var jan = await host.Users.RegisterAsync("jan", "Jan", TestHost.Password);
        var ewa = await host.Users.RegisterAsync("ewa", "Ewa", TestHost.Password);
        await host.OpenKeysAsync(jan);
        await host.OpenKeysAsync(ewa);
        await host.RedFolder.SaveAsync(jan.Id, new RedFolderEntry { Category = RedFolderCategory.Insurance, Title = "Polisa na życie" });
        var keys = host.Get<IUserKeyRepository>();
        var store = host.Get<UserKeyStore>();

        await host.Shares.ShareAsync(jan.Id, "ewa", includeRedFolder: false);
        Assert.Equal([KeyArea.Portfolio], (await keys.GetShareKeysForGranteeAsync(ewa.Id)).Select(k => k.Area));
        await host.Shares.ShareAsync(jan.Id, "ewa", includeRedFolder: true);
        Assert.Equal([KeyArea.RedFolder, KeyArea.Portfolio], (await keys.GetShareKeysForGranteeAsync(ewa.Id)).Select(k => k.Area).Order());

        // Jana nie ma: Ewa widzi teczkę kluczem otrzymanym przy udostępnieniu, a po swoim ponownym logowaniu - otwartym jej kluczem prywatnym.
        store.Lock(jan.Id);
        Assert.Equal("Polisa na życie", (await host.RedFolder.GetEntriesAsync(ewa.Id, jan.Id)).Single().Title);
        store.Lock(ewa.Id);
        Assert.Equal(string.Empty, (await host.RedFolder.GetEntriesAsync(ewa.Id, jan.Id)).Single().Title);
        await host.OpenKeysAsync(ewa);
        Assert.Equal("Polisa na życie", (await host.RedFolder.GetEntriesAsync(ewa.Id, jan.Id)).Single().Title);

        // Cofnięcie (Jan zalogowany): zawinięcia znikają, a Ewa traci klucze Jana od razu, także w otwartej sesji.
        await host.OpenKeysAsync(jan);
        var share = Assert.Single(await host.Shares.GetOutgoingAsync(jan.Id));
        await host.Shares.RevokeAsync(jan.Id, share.ShareId);
        Assert.Empty(await keys.GetShareKeysForGranteeAsync(ewa.Id));
        store.Lock(jan.Id);
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.RedFolder.GetEntriesAsync(ewa.Id, jan.Id));
        var janKey = (await keys.GetAreaKeysAsync(jan.Id)).Single(k => k.Area == KeyArea.RedFolder);
        Assert.Null(store.ForRead(KeyArea.RedFolder, jan.Id, janKey.Id));
    }

    [Fact]
    public async Task Share_changed_or_revoked_while_the_owner_keys_are_locked_takes_the_wrapped_keys_away_from_the_grantee_at_once()
    {
        using var host = new TestHost();
        var jan = await host.Users.RegisterAsync("jan", "Jan", TestHost.Password);
        var ewa = await host.Users.RegisterAsync("ewa", "Ewa", TestHost.Password);
        await host.OpenKeysAsync(jan);
        await host.OpenKeysAsync(ewa);
        await host.CreateAccountAsync(jan.Id, "Konto emerytalne");
        await host.Shares.ShareAsync(jan.Id, "ewa", includeRedFolder: true);
        var keys = host.Get<IUserKeyRepository>();
        var store = host.Get<UserKeyStore>();
        var janKeys = await keys.GetAreaKeysAsync(jan.Id);
        var (redFolderKey, portfolioKey) = (janKeys.Single(k => k.Area == KeyArea.RedFolder).Id, janKeys.Single(k => k.Area == KeyArea.Portfolio).Id);

        // Klucze Jana zamknięte (reset hasła przez administratora, zamknięty sejf albo po prostu brak sesji) - zmiana udostępnienia nie może
        // czekać na jego kolejne logowanie, bo do tego czasu Ewa (i każdy z kopią bazy i jej hasłem) otwierałaby jego dane.
        store.Lock(jan.Id);

        // Bez teczki: jej zawinięcie znika z bazy i klucz z pamięci Ewy, a portfel zostaje udostępniony.
        await host.Shares.ShareAsync(jan.Id, "ewa", includeRedFolder: false);
        Assert.Equal([KeyArea.Portfolio], (await keys.GetShareKeysForGranteeAsync(ewa.Id)).Select(k => k.Area));
        Assert.Null(store.ForRead(KeyArea.RedFolder, jan.Id, redFolderKey));
        Assert.Equal("Konto emerytalne", Assert.Single(await host.Access.GetVisibleAccountsAsync(ewa.Id, jan.Id)).Name);

        // Cofnięcie całego udostępnienia: nic nie zostaje w bazie ani w pamięci Ewy, także po jej ponownym logowaniu.
        var share = Assert.Single(await host.Shares.GetOutgoingAsync(jan.Id));
        await host.Shares.RevokeAsync(jan.Id, share.ShareId);
        Assert.Empty(await keys.GetShareKeysForGranteeAsync(ewa.Id));
        Assert.Null(store.ForRead(KeyArea.Portfolio, jan.Id, portfolioKey));
        store.Lock(ewa.Id);
        Assert.Equal(KeyOpenStatus.Opened, (await host.OpenKeysAsync(ewa)).Status);
        Assert.Null(store.ForRead(KeyArea.Portfolio, jan.Id, portfolioKey));
    }
}
