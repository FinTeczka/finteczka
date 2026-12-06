using System.Collections;
using System.Text.RegularExpressions;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Security;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.RedFolder;
using FinTeczka.Domain.Settings;
using FinTeczka.Domain.Users;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Tests;

public sealed partial class BackupServiceTests
{
    private const string BackupPassword = "Kopia-zapasowa-2026";
    private const string Anna = "anna@example.com";
    private static readonly RedFolderRecipientInput Piotr = new("Piotr", "piotr@example.com", "Pies?", "Miasto?", "Kolor?", "azor", "gdansk", "niebieski");

    [GeneratedRegex(@"/teczka/([A-Za-z0-9_-]{43})")]
    private static partial Regex AccessLink();

    [Fact]
    public async Task Backup_restores_every_table_into_an_empty_installation_and_reencrypts_secrets()
    {
        using var source = new TestHost();
        var admin = await source.RegisterAsync("admin");
        var jan = await source.RegisterAsync("jan");
        var account = await source.CreateAccountAsync(jan.Id, "XTB", additionalCurrencies: "USD");
        await source.DepositAsync(jan.Id, account, 1000m, new DateTime(2025, 9, 1));
        var instrument = await source.AddInstrumentAsync("PKN.WA", 60m, "PLN", exchange: "WSE");
        await source.TradeAsync(jan.Id, account, instrument, TransactionType.Buy, 10, 50m, new DateTime(2025, 9, 2));
        var protector = source.Get<ISecretProtector>();
        await source.Get<ISettingsRepository>().SetAsync(SettingKeys.SmtpPassword, protector.Protect(MailService.PasswordPurpose, "haslo-smtp"));
        await source.Settings.SetAlphaVantageKeyAsync(admin.Id, "KLUCZAV123456789");
        await source.Alerts.SaveRecipientAsync(jan.Id, null,
            new RedFolderRecipientInput("Anna", "anna@example.com", "Imię kota?", "Ulubione miejsce?", "Drzewo w ogrodzie?", "Mruczek", "Morze", "Lipa"));

        using var file = new MemoryStream();
        var created = await source.Backups.CreateAsync(admin.Id, BackupPassword, BackupPassword, file);
        Assert.Empty(created.Warnings);
        Assert.EndsWith(BackupService.FileExtension, created.FileName);
        Assert.Equal(["admin", "jan"], created.Manifest.UserNames);
        Assert.Equal(2, created.Manifest.Counts.Single(c => c.Name == "transactions").Count);

        using var target = new TestHost();
        Assert.True(await target.Backups.IsEmptyInstallationAsync());
        file.Position = 0;
        var inspection = await target.Backups.InspectAsync(null, file, BackupPassword);
        Assert.True(inspection.Compatible);
        file.Position = 0;
        var restored = await target.Backups.RestoreAsync(null, file, BackupPassword);
        Assert.Null(restored.SafetyCopy); // pusta instalacja - nie ma czego zabezpieczać

        // Wszystkie tabele w tej samej liczności, logowanie dotychczasowym hasłem, konto z rachunkami, transakcje
        var before = await source.Get<IBackupStore>().ReadAllAsync();
        var after = await target.Get<IBackupStore>().ReadAllAsync();
        Assert.Equal(Counts(before), Counts(after));
        Assert.NotNull(await target.Users.ValidateCredentialsAsync("jan", TestHost.Password));
        var restoredAccount = Assert.Single(await target.Access.GetOwnAccountsAsync(jan.Id));
        Assert.Equal(["PLN", "USD"], restoredAccount.CashAccounts.Select(c => c.Currency));
        Assert.Equal(2, (await target.Transactions.GetAsync(jan.Id, jan.Id, null)).Count);

        // Sekrety: w bazie zaszyfrowane kluczami instalacji (nigdy jawnie), odczytują się tak samo jak przed kopią
        var smtp = after.Settings.Single(s => s.Key == SettingKeys.SmtpPassword).Value;
        Assert.DoesNotContain("haslo-smtp", smtp);
        Assert.Equal("haslo-smtp", target.Get<ISecretProtector>().Unprotect(MailService.PasswordPurpose, smtp));
        Assert.DoesNotContain("KLUCZAV123456789", after.Settings.Single(s => s.Key == SettingKeys.AlphaVantageApiKey).Value);
        Assert.Equal("KLUCZAV123456789", await target.Settings.GetAlphaVantageKeyAsync());
        var recipientAfter = after.RedFolderRecipients.Single();
        if (TestHost.EncryptAllUsers)
        {
            // Właściciel szyfruje dane: odpowiedzi w kopii jako szyfrogram kluczem jego teczki (otwierają się po jego zalogowaniu) i weryfikator.
            Assert.Empty(recipientAfter.AnswersProtected);
            Assert.Equal(before.RedFolderRecipients.Single().AnswersVerifier, recipientAfter.AnswersVerifier);
            await target.OpenKeysAsync((await target.Users.GetAsync(jan.Id))!);
            Assert.Equal("mruczek\nmorze\nlipa", target.Get<UserSecretSealer>().Open(KeyArea.RedFolder, jan.Id, recipientAfter.AnswersSealed!,
                $"RedFolderRecipient.Answers|{recipientAfter.Id:N}"));
            return;
        }

        var answersBefore = protector.Unprotect(RedFolderAlertService.AnswersPurpose, before.RedFolderRecipients.Single().AnswersProtected);
        var answersAfter = target.Get<ISecretProtector>().Unprotect(RedFolderAlertService.AnswersPurpose, recipientAfter.AnswersProtected);
        Assert.NotNull(answersAfter);
        Assert.Equal(answersBefore, answersAfter);
    }

    [Fact]
    public async Task Text_with_control_characters_from_imported_files_survives_backup_and_restore()
    {
        using var source = new TestHost();
        var admin = await source.RegisterAsync("admin");
        var account = await source.Bank.SaveAccountAsync(admin.Id, null, new BankAccountInput("Konto", BankKind.Other, "PLN", null));
        // Bajty sterujące z wyciągu CSV (niedozwolone w XML 1.0) i końce wierszy CR - wcześniej kopii nie dało się w ogóle utworzyć.
        await source.Get<IBankRepository>().AddTransactionsAsync([new BankTransaction
        {
            OwnerUserId = admin.Id, BankAccountId = account.Id, Date = new DateOnly(2025, 9, 1), Amount = -10m, AmountPln = -10m,
            Description = "Zakup\u0002BLIK\u001F", Note = "wiersz 1\r\nwiersz 2\rkoniec", ExternalId = "x",
        }]);

        using var file = new MemoryStream();
        await source.Backups.CreateAsync(admin.Id, BackupPassword, BackupPassword, file);
        using var target = new TestHost();
        file.Position = 0;
        await target.Backups.RestoreAsync(null, file, BackupPassword);
        if (TestHost.EncryptAllUsers)
        {
            await target.OpenKeysAsync((await target.Users.GetAsync(admin.Id))!); // wydatki zaszyfrowane - czytelne po zalogowaniu właściciela
        }

        var restored = Assert.Single(await target.Get<IBankRepository>().GetTransactionsAsync(admin.Id));
        Assert.Equal(("Zakup\u0002BLIK\u001F", "wiersz 1\r\nwiersz 2\rkoniec"), (restored.Description, restored.Note));
    }

    [Fact]
    public async Task Restoring_an_older_backup_restarts_red_folder_countdowns_instead_of_sending_the_folders()
    {
        using var source = new TestHost();
        var owner = await source.RegisterAsync("jan", "Jan");
        await source.Users.UpdateProfileAsync(owner.Id, "Jan", "jan@example.com", "auto");
        await source.Get<MailService>().SaveSettingsAsync(owner.Id,
            new MailSettingsInput("smtp.example.com", 587, true, "jan", "haslo-aplikacji", "finteczka@example.com", "FinTeczka", "https://finteczka.example.com/"));
        await source.Alerts.SaveRecipientAsync(owner.Id, null, new RedFolderRecipientInput("Anna", "anna@example.com", "Pies?", "Miasto?", "Kolor?", "burek", "krakow", "zielony"));
        await source.Alerts.SaveSettingsAsync(owner.Id, new RedFolderAlertInput(true, 30, RedFolderDelivery.Link, 0, null));
        using var file = new MemoryStream();
        await source.Backups.CreateAsync(owner.Id, BackupPassword, BackupPassword, file);

        // Przywrócenie po awarii 40 dni później - według dat z kopii właściciel byłby nieaktywny dłużej niż 30 dni.
        using var target = new TestHost();
        target.Time.Advance(TimeSpan.FromDays(40));
        file.Position = 0;
        await target.Backups.RestoreAsync(null, file, BackupPassword);
        await target.Alerts.RunChecksAsync();

        Assert.Empty(target.Mail.Sent);
        var view = await target.Alerts.GetAsync(owner.Id);
        Assert.Equal(target.Time.GetUtcNow().UtcDateTime.AddDays(30), view.DeadlineUtc);
        Assert.Contains(view.Events, e => e.Kind == RedFolderAlertEventKind.CheckIn && e.Detail!.StartsWith("przywrócenie kopii", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restoring_a_backup_of_a_folder_already_sent_revokes_its_links_instead_of_bringing_them_back()
    {
        using var source = new TestHost();
        var owner = await SetupRedFolderAsync(source, graceHours: 24);
        foreach (var days in new[] { 16, 7, 6, 1 }) // ostrzeżenia 14, 7 i 1 dzień przed terminem, wysyłka dobę po ostatnim
        {
            source.Time.Advance(TimeSpan.FromDays(days));
            await source.Alerts.RunChecksAsync();
        }

        var token = AccessLink().Match(Assert.Single(source.Mail.To(Anna)).Body).Groups[1].Value;
        Assert.Equal(RedFolderAnswerResult.Waiting, (await source.Alerts.VerifyAnswersAsync(token, "burek", "krakow", "zielony", null)).Result); // karencja
        await source.Alerts.SaveRecipientAsync(owner.Id, null, Piotr); // dodany po wysyłce - teczka jeszcze do niego nie wyszła
        using var file = new MemoryStream();
        await source.Backups.CreateAsync(owner.Id, BackupPassword, BackupPassword, file);

        // Przywrócenie dwa dni później (karencja Anny już minęła); linki mogły zostać w tym czasie unieważnione.
        using var target = new TestHost();
        target.Time.Advance(TimeSpan.FromDays(32));
        file.Position = 0;
        await target.Backups.RestoreAsync(null, file, BackupPassword);
        await target.Alerts.RunChecksAsync();

        // Wcześniej link z maila znów działał, Piotr od razu dostawał teczkę, a Anna - dostęp po karencji.
        Assert.Empty(target.Mail.Sent);
        Assert.Equal(RedFolderAccessState.Invalid, (await target.Alerts.GetAccessPageAsync(token)).State);
        var view = await target.Alerts.GetAsync(owner.Id);
        Assert.Equal((null, target.Time.GetUtcNow().UtcDateTime.AddDays(30)), (view.TriggeredAtUtc, view.DeadlineUtc));
        Assert.All(view.Recipients, r => Assert.Equal((null, false, null), (r.NotifiedAtUtc, r.HasLink, r.AccessRequestedAtUtc)));
        Assert.Contains(view.Events, e => e.Kind == RedFolderAlertEventKind.Revoked && e.Detail!.StartsWith("przywrócenie kopii", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Restoring_a_backup_calls_off_test_folders_whose_time_has_passed_instead_of_sending_them_at_once()
    {
        using var source = new TestHost();
        var owner = await SetupRedFolderAsync(source, graceHours: 0);
        var clock = source.Get<IAppClock>();
        var anna = Assert.Single((await source.Alerts.GetAsync(owner.Id)).Recipients);
        var piotr = await source.Alerts.SaveRecipientAsync(owner.Id, null, Piotr);
        await source.Alerts.ScheduleTestAsync(owner.Id, anna.Id, clock.LocalNow.AddDays(1));
        var piotrTest = clock.LocalNow.AddDays(10);
        await source.Alerts.ScheduleTestAsync(owner.Id, piotr, piotrTest);
        using var file = new MemoryStream();
        await source.Backups.CreateAsync(owner.Id, BackupPassword, BackupPassword, file);

        // Przywrócenie po awarii 3 dni później: termin próby Anny minął, próba Piotra jeszcze przed nami.
        using var target = new TestHost();
        target.Time.Advance(TimeSpan.FromDays(3));
        file.Position = 0;
        await target.Backups.RestoreAsync(null, file, BackupPassword);

        Assert.Equal(0, await target.Alerts.SendScheduledTestsAsync()); // wcześniej zaległa próba wychodziła od razu
        Assert.Empty(target.Mail.Sent);
        var view = await target.Alerts.GetAsync(owner.Id);
        Assert.Null(view.Recipients.Single(r => r.Id == anna.Id).TestScheduledAtUtc);
        Assert.Equal(clock.ToUtc(piotrTest), view.Recipients.Single(r => r.Id == piotr).TestScheduledAtUtc);
        var skipped = Assert.Single(view.Events, e => e.Kind == RedFolderAlertEventKind.TestSkipped);
        Assert.Equal(anna.Id, skipped.RecipientId);
        Assert.Contains("przywróceniem kopii", skipped.Detail, StringComparison.Ordinal);

        target.Time.Advance(TimeSpan.FromDays(8));
        Assert.Equal(1, await target.Alerts.SendScheduledTestsAsync());
        Assert.StartsWith("[PRÓBA]", Assert.Single(target.Mail.To(Piotr.Email)).Subject, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Restore_replaces_current_data_after_saving_a_safety_copy_that_can_be_restored_back()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        await host.CreateAccountAsync(admin.Id, "Pierwsze");
        using var file = new MemoryStream();
        await host.Backups.CreateAsync(admin.Id, BackupPassword, BackupPassword, file);

        await host.CreateAccountAsync(admin.Id, "Dodane po kopii");
        await host.RegisterAsync("ewa");

        file.Position = 0;
        var restored = await host.Backups.RestoreAsync(admin.Id, file, BackupPassword);
        await ReloginAsync(); // przywrócenie wylogowuje wszystkich - przy szyfrowaniu danych klucze otwiera dopiero nowe logowanie

        Assert.Equal(["Pierwsze"], (await host.Access.GetOwnAccountsAsync(admin.Id)).Select(a => a.Name));
        Assert.Null(await host.Users.ValidateCredentialsAsync("ewa", TestHost.Password));
        Assert.NotNull(restored.SafetyCopy);
        var safety = Assert.Single(await host.Backups.GetSafetyCopiesAsync(admin.Id));
        Assert.Equal(restored.SafetyCopy, safety.FileName);

        // Kopia zabezpieczająca jest zaszyfrowana tym samym hasłem i przywraca stan sprzed przywrócenia
        await using (var stream = File.OpenRead(await host.Backups.GetSafetyCopyPathAsync(admin.Id, safety.FileName)))
        {
            await host.Backups.RestoreAsync(admin.Id, stream, BackupPassword);
        }

        await ReloginAsync();
        Assert.Equal(["Pierwsze", "Dodane po kopii"], (await host.Access.GetOwnAccountsAsync(admin.Id)).Select(a => a.Name));
        Assert.NotNull(await host.Users.ValidateCredentialsAsync("ewa", TestHost.Password));

        async Task ReloginAsync()
        {
            if (TestHost.EncryptAllUsers)
            {
                await host.OpenKeysAsync((await host.Users.GetAsync(admin.Id))!);
            }
        }
    }

    [Fact]
    public async Task Only_an_administrator_creates_and_restores_and_anonymous_restore_needs_an_empty_installation()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        var user = await host.RegisterAsync("jan");
        using var file = new MemoryStream();

        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Backups.CreateAsync(user.Id, BackupPassword, BackupPassword, new MemoryStream()));
        var tooShort = await Assert.ThrowsAsync<DomainException>(() => host.Backups.CreateAsync(admin.Id, "krotkie", "krotkie", new MemoryStream()));
        Assert.Contains("12 znaków", tooShort.Message);
        await Assert.ThrowsAsync<DomainException>(() => host.Backups.CreateAsync(admin.Id, BackupPassword, BackupPassword + "x", new MemoryStream()));

        await host.Backups.CreateAsync(admin.Id, BackupPassword, BackupPassword, file);
        file.Position = 0;
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Backups.InspectAsync(user.Id, file, BackupPassword));
        file.Position = 0;
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Backups.RestoreAsync(null, file, BackupPassword));
        Assert.False(await host.Backups.IsEmptyInstallationAsync());

        file.Position = 0;
        var wrong = await Assert.ThrowsAsync<DomainException>(() => host.Backups.InspectAsync(admin.Id, file, "Zle-haslo-do-kopii"));
        Assert.Equal("Nieprawidłowe hasło do kopii.", wrong.Message);
    }

    /// <summary>Właściciel z pocztą (link z adresem aplikacji), zaufaną osobą Anną i włączonym powiadomieniem (30 dni).</summary>
    private static async Task<User> SetupRedFolderAsync(TestHost host, int graceHours)
    {
        var owner = await host.RegisterAsync("jan", "Jan");
        await host.Users.UpdateProfileAsync(owner.Id, "Jan", "jan@example.com", "auto");
        await host.Get<MailService>().SaveSettingsAsync(owner.Id,
            new MailSettingsInput("smtp.example.com", 587, true, "jan", "haslo-aplikacji", "finteczka@example.com", "FinTeczka", "https://finteczka.example.com/"));
        await host.Alerts.SaveRecipientAsync(owner.Id, null, new RedFolderRecipientInput("Anna", Anna, "Pies?", "Miasto?", "Kolor?", "burek", "krakow", "zielony"));
        await host.Alerts.SaveSettingsAsync(owner.Id, new RedFolderAlertInput(true, 30, RedFolderDelivery.Link, graceHours, null));
        return owner;
    }

    private static List<(string Name, int Count)> Counts(BackupSnapshot snapshot) =>
        typeof(BackupSnapshot).GetProperties()
            .Where(p => p.Name != nameof(BackupSnapshot.Secrets))
            .Select(p => (p.Name, ((ICollection)p.GetValue(snapshot)!).Count))
            .ToList();
}
