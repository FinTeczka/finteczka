using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.NetWorth;
using FinTeczka.Domain.RedFolder;

namespace FinTeczka.Application.Tests;

/// <summary>
/// Wspólna lista kont bankowych: jedno konto dla Wydatków, Majątku i czerwonej teczki - bank wpisany tekstem, informacje dla bliskich
/// z okna konta, archiwum, lokaty pod kontem i przenoszenie rachunków wpisanych ręcznie w teczce. Zmyślone numery rachunków.
/// </summary>
public class BankAccountRegistryTests
{
    private const string Number = "61109010140000071219812874";

    [Fact]
    public async Task One_account_carries_its_bank_name_and_the_information_for_relatives_into_the_red_folder()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var (kind, bankName) = BankKindExtensions.Parse("Bank Przykładowy");
        var account = await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Osobiste", kind, "PLN", Number, bankName));
        Assert.Equal((BankKind.Other, "Bank Przykładowy", "Bank Przykładowy"), (account.Bank, account.BankName, account.BankLabel));

        // Informacje dla bliskich z okna konta zakładają wpis w teczce - nazwa, bank, numer i waluta idą z konta.
        await host.RedFolder.SaveBankDetailsAsync(jan.Id, account.Id, new BankFolderDetails("Żona - pełnomocnictwo", "Doradca", " 600 100 200 ", null, null, "Segregator w szafie", "Dyspozycja złożona", 12_000m));
        var entry = Assert.Single(await host.RedFolder.GetEntriesAsync(jan.Id, jan.Id));
        Assert.Equal((account.Id, "Osobiste", "Bank Przykładowy", "61 1090 1014 0000 0712 1981 2874", "PLN"),
            (entry.BankAccountId, entry.Title, entry.Institution, entry.Identifier, entry.Currency));
        Assert.Equal(("Żona - pełnomocnictwo", "Doradca", "600 100 200", "Segregator w szafie", "Dyspozycja złożona", 12_000m),
            (entry.Beneficiaries, entry.ContactPerson, entry.Phone, entry.Location, entry.Notes, entry.Amount));
        Assert.Equal(entry.Id, (await host.RedFolder.GetBankEntryAsync(jan.Id, account.Id))!.Id);

        // Zmiana nazwy i banku konta (bank z listy znanych) przechodzi do wpisu; informacje dla bliskich zostają.
        await host.Bank.SaveAccountAsync(jan.Id, account.Id, new BankAccountInput("Osobiste wspólne", BankKind.MBank, "EUR", null, "ta nazwa jest pomijana"));
        entry = Assert.Single(await host.RedFolder.GetEntriesAsync(jan.Id, jan.Id));
        Assert.Equal(("Osobiste wspólne", "mBank", null, "EUR", "Żona - pełnomocnictwo"), (entry.Title, entry.Institution, entry.Identifier, entry.Currency, entry.Beneficiaries));
        Assert.Null((await host.Bank.GetAccountsAsync(jan.Id)).Single().BankName); // nazwa własna tylko przy „innym banku”

        // Kolejny zapis szczegółów zmienia ten sam wpis; odznaczenie teczki usuwa go, konto zostaje.
        await host.RedFolder.SaveBankDetailsAsync(jan.Id, account.Id, new BankFolderDetails("Syn"));
        entry = Assert.Single(await host.RedFolder.GetEntriesAsync(jan.Id, jan.Id));
        Assert.Equal(("Syn", null, null), (entry.Beneficiaries, entry.ContactPerson, entry.Amount));
        await host.RedFolder.SaveBankDetailsAsync(jan.Id, account.Id, null);
        Assert.Empty(await host.RedFolder.GetEntriesAsync(jan.Id, jan.Id));
        Assert.Single(await host.Bank.GetAccountsAsync(jan.Id));
    }

    [Fact]
    public async Task Archived_account_leaves_the_red_folder_and_a_manual_folder_entry_can_move_to_the_account_list()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var anna = await host.RegisterAsync("anna");
        var account = await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Stare konto", BankKind.Alior, "PLN", Number));
        await host.RedFolder.SaveBankDetailsAsync(jan.Id, account.Id, new BankFolderDetails("Żona"));

        // Konto zlikwidowane: archiwum usuwa wpis z teczki; przywrócenie go nie odtwarza. Cudzego konta nie da się zarchiwizować.
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Bank.SetArchivedAsync(anna.Id, account.Id, true));
        await host.Bank.SetArchivedAsync(jan.Id, account.Id, true);
        Assert.True((await host.Bank.GetAccountsAsync(jan.Id)).Single().IsArchived);
        Assert.Empty(await host.RedFolder.GetEntriesAsync(jan.Id, jan.Id));
        await host.Bank.SetArchivedAsync(jan.Id, account.Id, false);
        Assert.Empty(await host.RedFolder.GetEntriesAsync(jan.Id, jan.Id));

        // Rachunek wpisany ręcznie w teczce przechodzi na listę kont: powstaje konto z jego nazwą, bankiem, numerem i walutą, a wpis zostaje z nim powiązany.
        var manual = new RedFolderEntry
        {
            Category = RedFolderCategory.BankAccount, Title = "Oszczędności za granicą", Institution = "Bank Zagraniczny", Identifier = "DE89 3704 0044 0532 0130 00",
            Currency = "EUR", Beneficiaries = "Córka",
        };
        await host.RedFolder.SaveAsync(jan.Id, manual);
        var insurance = new RedFolderEntry { Category = RedFolderCategory.Insurance, Title = "Polisa" };
        await host.RedFolder.SaveAsync(jan.Id, insurance);

        var adopted = await host.Bank.AdoptFolderEntryAsync(jan.Id, manual.Id);

        Assert.Equal(("Oszczędności za granicą", BankKind.Other, "Bank Zagraniczny", "EUR", "DE89 3704 0044 0532 0130 00"),
            (adopted.Name, adopted.Bank, adopted.BankName, adopted.Currency, adopted.AccountNumber));
        var linked = (await host.RedFolder.GetEntriesAsync(jan.Id, jan.Id)).Single(e => e.Id == manual.Id);
        Assert.Equal((adopted.Id, "Córka", "Bank Zagraniczny"), (linked.BankAccountId, linked.Beneficiaries, linked.Institution));
        Assert.Contains(adopted.Id, await host.RedFolder.GetBankAccountsInFolderAsync(jan.Id));
        // Drugi raz, wpis innej kategorii i cudzy wpis - odmowa.
        await Assert.ThrowsAsync<DomainException>(() => host.Bank.AdoptFolderEntryAsync(jan.Id, manual.Id));
        await Assert.ThrowsAsync<DomainException>(() => host.Bank.AdoptFolderEntryAsync(jan.Id, insurance.Id));
        await Assert.ThrowsAsync<DomainException>(() => host.Bank.AdoptFolderEntryAsync(anna.Id, manual.Id));
        Assert.Equal(2, (await host.Bank.GetAccountsAsync(jan.Id)).Count);
    }

    [Fact]
    public async Task Deposits_live_under_an_account_are_checked_and_disappear_with_it()
    {
        using var host = new TestHost(); // dziś 15.10.2025
        var jan = await host.RegisterAsync("jan");
        var anna = await host.RegisterAsync("anna");
        var account = await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Lokacyjne", BankKind.Other, "PLN", Number, "Bank Przykładowy"));
        var cash = await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Gotówka", BankKind.Cash, "PLN", null));
        var input = new BankDepositInput(account.Id, " Lokata roczna ", 20_000.005m, new DateOnly(2025, 9, 1), new DateOnly(2026, 9, 1), 5.5m);

        var deposit = await host.Bank.SaveDepositAsync(jan.Id, null, input);
        Assert.Equal(("Lokata roczna", 20_000.01m, account.Id), (deposit.Name, deposit.Amount, deposit.BankAccountId));
        var unnamed = await host.Bank.SaveDepositAsync(jan.Id, null, input with { Name = null, EndDate = null, RatePercent = null });
        Assert.Equal(("Lokata", null, null), (unnamed.Name, unnamed.EndDate, unnamed.RatePercent));
        // Zmiana lokaty zachowuje jej identyfikator.
        var changed = await host.Bank.SaveDepositAsync(jan.Id, deposit.Id, input with { Name = "Lokata roczna", Amount = 25_000m });
        Assert.Equal((deposit.Id, 25_000m, 2), (changed.Id, changed.Amount, (await host.Bank.GetDepositsAsync(jan.Id)).Count));

        foreach (var wrong in new[]
                 {
                     input with { Amount = 0m }, input with { EndDate = input.StartDate }, input with { EndDate = input.StartDate.AddYears(31) },
                     input with { RatePercent = 51m }, input with { StartDate = TestHost.Today.AddYears(2), EndDate = null }, input with { Name = new string('x', 81) },
                     input with { BankAccountId = cash.Id }, // lokata tylko pod rachunkiem bankowym
                 })
        {
            await Assert.ThrowsAsync<DomainException>(() => host.Bank.SaveDepositAsync(jan.Id, null, wrong));
        }

        await Assert.ThrowsAsync<DomainException>(() => host.Bank.SaveDepositAsync(jan.Id, Guid.NewGuid(), input));
        // Cudze konto i konto demonstracyjne.
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Bank.SaveDepositAsync(anna.Id, null, input));
        Assert.Empty(await host.Bank.GetDepositsAsync(anna.Id));
        await host.Bank.DeleteDepositAsync(anna.Id, deposit.Id); // nic nie usuwa - to nie jej lokata
        Assert.Equal(2, (await host.Bank.GetDepositsAsync(jan.Id)).Count);

        await host.Bank.DeleteDepositAsync(jan.Id, unnamed.Id);
        Assert.Equal(deposit.Id, Assert.Single(await host.Bank.GetDepositsAsync(jan.Id)).Id);
        // Usunięcie konta zabiera jego lokaty.
        await host.Bank.DeleteAccountAsync(jan.Id, account.Id);
        Assert.Empty(await host.Bank.GetDepositsAsync(jan.Id));

        await host.Get<IUserRepository>().PatchAsync(anna.Id, u => u.IsDemo = true);
        var own = await Assert.ThrowsAsync<AccessDeniedException>(() => host.Bank.SaveAccountAsync(anna.Id, null, new BankAccountInput("Konto", BankKind.Other, "PLN", null)));
        Assert.Equal(DemoGuard.Message, own.Message);
    }

    [Fact]
    public async Task Folder_entry_lists_the_deposits_of_its_account_and_takes_the_balance_from_net_worth()
    {
        using var host = new TestHost(); // dziś 15.10.2025
        var jan = await host.RegisterAsync("jan");
        var wealth = host.Get<NetWorthService>();
        var account = await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Osobiste", BankKind.MBank, "PLN", Number));
        var second = await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Drugie", BankKind.Alior, "PLN", null));
        var running = await host.Bank.SaveDepositAsync(jan.Id, null,
            new BankDepositInput(account.Id, "Lokata trwająca", 20_000m, new DateOnly(2025, 9, 1), new DateOnly(2026, 3, 1)));
        await host.Bank.SaveDepositAsync(jan.Id, null, new BankDepositInput(account.Id, "Lokata po terminie", 5_000m, new DateOnly(2025, 4, 1), new DateOnly(2025, 10, 1)));

        // Konto poza majątkiem: kwota orientacyjna wpisana ręcznie zostaje, a lokaty spod konta są we wpisie od razu.
        await host.RedFolder.SaveBankDetailsAsync(jan.Id, account.Id, new BankFolderDetails("Żona", Amount: 1_000m));
        await host.RedFolder.SaveBankDetailsAsync(jan.Id, second.Id, new BankFolderDetails("Żona", Amount: 300m));
        var entry = (await host.RedFolder.GetBankEntryAsync(jan.Id, account.Id))!;
        Assert.Equal((1_000m, null), (entry.Amount, entry.AmountDate));
        Assert.Equal([("Lokata po terminie", true), ("Lokata trwająca", false)], entry.DepositList.Select(d => (d.Name, d.IsExpiredOn(TestHost.Today))));

        // Konto dodane do majątku: przy wizycie właściciela kwota wpisu staje się saldem konta (stan i operacje, bez lokat).
        await wealth.SetBankBalanceAsync(jan.Id, account.Id, new BalanceAnchor(new DateOnly(2025, 9, 30), 7_000m));
        await host.Bank.SaveManualTransactionAsync(jan.Id, null,
            new ManualBankTransactionInput(account.Id, new DateOnly(2025, 10, 5), -500m, BankTransactionKind.Expense, "Zakupy"));
        var report = await host.RedFolder.BuildReportAsync(jan.Id, jan.Id);
        entry = report.Entries[RedFolderCategory.BankAccount].Single(e => e.BankAccountId == account.Id);
        Assert.Equal((6_500m, TestHost.Today, TestHost.Today), (entry.Amount, entry.AmountDate, report.Today));
        // Pozostałe aktywa: saldo 6 500 + trwająca lokata 20 000 (ta po terminie nie) + ręczne 300 drugiego konta.
        Assert.Equal(26_800m, report.OtherAssetsPln);

        // Formularz nie nadpisuje salda; drugie odświeżenie tego samego dnia niczego nie zapisuje.
        await host.RedFolder.SaveBankDetailsAsync(jan.Id, account.Id, new BankFolderDetails("Żona i syn", Amount: 1m));
        entry = (await host.RedFolder.GetBankEntryAsync(jan.Id, account.Id))!;
        Assert.Equal((6_500m, "Żona i syn"), (entry.Amount, entry.Beneficiaries));
        var stamp = entry.UpdatedAtUtc;
        host.Time.Advance(TimeSpan.FromMinutes(5));
        await host.RedFolder.RefreshBankEntriesAsync(jan.Id);
        Assert.Equal(stamp, (await host.RedFolder.GetBankEntryAsync(jan.Id, account.Id))!.UpdatedAtUtc);

        // Konto zdjęte z majątku traci kwotę wyliczoną (ręczna drugiego konta zostaje), a usunięta lokata znika z wpisu.
        await wealth.SetBankBalanceAsync(jan.Id, account.Id, null);
        await host.Bank.DeleteDepositAsync(jan.Id, running.Id);
        await host.RedFolder.RefreshBankEntriesAsync(jan.Id);
        entry = (await host.RedFolder.GetBankEntryAsync(jan.Id, account.Id))!;
        Assert.Equal((null, null, "Lokata po terminie"), (entry.Amount, entry.AmountDate, Assert.Single(entry.DepositList).Name));
        Assert.Equal(300m, (await host.RedFolder.GetBankEntryAsync(jan.Id, second.Id))!.Amount);

        // Konto demonstracyjne: odświeżenie niczego nie zmienia.
        await host.Get<IUserRepository>().PatchAsync(jan.Id, u => u.IsDemo = true);
        await host.RedFolder.RefreshBankEntriesAsync(jan.Id);
        Assert.Single((await host.RedFolder.GetBankEntryAsync(jan.Id, account.Id))!.DepositList);
    }
}
