using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.RedFolder;

namespace FinTeczka.Application.Tests;

/// <summary>Konta bankowe z Wydatków w czerwonej teczce - zmyślone numery rachunków.</summary>
public class RedFolderBankAccountTests
{
    private const string Number = "61109010140000071219812874";

    [Fact]
    public async Task Adding_a_bank_account_creates_one_linked_entry_with_bank_number_and_currency()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var account = await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Konto osobiste", BankKind.MBank, "PLN", Number));

        var entry = await host.RedFolder.AddBankAccountAsync(jan.Id, account.Id);
        var again = await host.RedFolder.AddBankAccountAsync(jan.Id, account.Id);

        Assert.Equal(entry.Id, again.Id); // drugie dodanie nie tworzy kopii
        var stored = Assert.Single(await host.RedFolder.GetEntriesAsync(jan.Id, jan.Id));
        Assert.Equal(RedFolderCategory.BankAccount, stored.Category);
        Assert.Equal("Konto osobiste", stored.Title);
        Assert.Equal("mBank", stored.Institution);
        Assert.Equal("mbank.pl", stored.Website);
        Assert.Equal("61 1090 1014 0000 0712 1981 2874", stored.Identifier);
        Assert.Equal("PLN", stored.Currency);
        Assert.Equal(account.Id, stored.BankAccountId);
        Assert.Equal([account.Id], await host.RedFolder.GetBankAccountsInFolderAsync(jan.Id));
        var report = await host.RedFolder.BuildReportAsync(jan.Id, jan.Id);
        Assert.Contains(report.Checklist, c => c is { Category: RedFolderCategory.BankAccount, Done: true });
    }

    [Fact]
    public async Task Number_and_currency_follow_the_bank_account_while_texts_written_in_the_folder_stay()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var account = await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Konto", BankKind.Other, "PLN", null));
        var entry = await host.RedFolder.AddBankAccountAsync(jan.Id, account.Id);
        Assert.Null(entry.Institution);
        Assert.Null(entry.Identifier);

        // Formularz teczki: nowa nazwa, instytucja i pełnomocnik zostają; numer, waluta i kategoria z formularza są pomijane
        entry.Title = "Konto w PKO - wspólne z żoną";
        entry.Institution = "PKO BP";
        entry.Beneficiaries = "Anna - pełnomocnik";
        entry.Identifier = "wpisany ręcznie";
        entry.Category = RedFolderCategory.Other;
        entry.BankAccountId = null;
        await host.RedFolder.SaveAsync(jan.Id, entry);

        await host.Bank.SaveAccountAsync(jan.Id, account.Id, new BankAccountInput("Inna nazwa w Wydatkach", BankKind.Other, "EUR", Number));

        var stored = Assert.Single(await host.RedFolder.GetEntriesAsync(jan.Id, jan.Id));
        Assert.Equal("Konto w PKO - wspólne z żoną", stored.Title);
        Assert.Equal("PKO BP", stored.Institution);
        Assert.Equal("Anna - pełnomocnik", stored.Beneficiaries);
        Assert.Equal(RedFolderCategory.BankAccount, stored.Category);
        Assert.Equal(account.Id, stored.BankAccountId);
        Assert.Equal("61 1090 1014 0000 0712 1981 2874", stored.Identifier);
        Assert.Equal("EUR", stored.Currency);
    }

    [Fact]
    public async Task Removing_from_the_folder_deletes_the_entry_and_deleting_the_bank_account_keeps_it_unlinked()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var first = await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Pierwsze", BankKind.Zen, "PLN", null));
        var second = await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Drugie", BankKind.Pekao, "PLN", Number));
        await host.RedFolder.AddBankAccountAsync(jan.Id, first.Id);
        await host.RedFolder.AddBankAccountAsync(jan.Id, second.Id);

        await host.RedFolder.RemoveBankAccountAsync(jan.Id, first.Id);
        await host.Bank.DeleteAccountAsync(jan.Id, second.Id);

        var left = Assert.Single(await host.RedFolder.GetEntriesAsync(jan.Id, jan.Id));
        Assert.Equal("Drugie", left.Title); // prawdziwy rachunek - zostaje w teczce, już bez powiązania
        Assert.Null(left.BankAccountId);
        Assert.Equal("61 1090 1014 0000 0712 1981 2874", left.Identifier);
        Assert.Empty(await host.RedFolder.GetBankAccountsInFolderAsync(jan.Id));
    }

    [Fact]
    public async Task Only_the_owner_adds_own_bank_account_and_a_new_entry_cannot_point_at_one()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var ewa = await host.RegisterAsync("ewa");
        var account = await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Konto", BankKind.MBank, "PLN", Number));

        await Assert.ThrowsAsync<AccessDeniedException>(() => host.RedFolder.AddBankAccountAsync(ewa.Id, account.Id));
        await host.RedFolder.SaveAsync(ewa.Id, new RedFolderEntry { Title = "Cudze konto", Category = RedFolderCategory.BankAccount, BankAccountId = account.Id });

        Assert.Null(Assert.Single(await host.RedFolder.GetEntriesAsync(ewa.Id, ewa.Id)).BankAccountId);
        Assert.Empty(await host.RedFolder.GetBankAccountsInFolderAsync(jan.Id));
    }
}
