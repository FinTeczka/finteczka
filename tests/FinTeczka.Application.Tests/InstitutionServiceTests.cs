using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.NetWorth;
using FinTeczka.Domain.Settings;

namespace FinTeczka.Application.Tests;

/// <summary>Konta i instytucje (B6 w Opis.txt): lista instytucji, powiązanie kont i kredytów, karty i czerwona teczka.</summary>
public class InstitutionServiceTests
{
    [Fact]
    public async Task Bank_account_brokerage_account_and_loan_of_the_same_bank_share_one_institution()
    {
        using var host = new TestHost(); // dziś 15.10.2025
        var jan = await host.RegisterAsync("jan");
        var bankAccount = await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("eKonto", BankKind.MBank, "PLN", "11 2222 3333"));
        var emakler = await host.CreateAccountAsync(jan.Id, "mBank eMakler", BrokerKind.MBank);
        var xtb = await host.CreateAccountAsync(jan.Id, "XTB", BrokerKind.Xtb);
        await host.Get<NetWorthService>().SaveLoanAsync(jan.Id, null,
            new LoanInput("Hipoteka", LoanKind.Mortgage, 300_000m, new DateOnly(2025, 1, 1), 360, 7m, Lender: "mBank S.A."));

        var overview = await host.Get<InstitutionOverviewService>().GetAsync(jan.Id, jan.Id);

        var mbank = Assert.Single(overview.Cards, c => c.Institution?.Name == "mBank");
        Assert.Equal(InstitutionKind.Bank, mbank.Institution!.Kind);
        Assert.Equal([bankAccount.Id], mbank.BankAccounts.Select(b => b.Account.Id));
        Assert.Equal([emakler.Id], mbank.Investment.Select(a => a.Account.Id));
        Assert.Equal(["Hipoteka"], mbank.Loans.Select(l => l.Loan.Name)); // „mBank S.A.” to ta sama instytucja
        Assert.Equal([xtb.Id], Assert.Single(overview.Cards, c => c.Institution?.Name == "XTB").Investment.Select(a => a.Account.Id));
        Assert.Equal(2, overview.InstitutionCount);
        Assert.Equal("mBank", (await host.Access.GetEditableAsync(jan.Id, emakler.Id)).InstitutionDisplayName);
    }

    [Fact]
    public async Task Renaming_an_institution_renames_its_accounts_and_loans_but_keeps_the_statement_format()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var bankAccount = await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("eKonto", BankKind.MBank, "PLN", null));
        var emakler = await host.CreateAccountAsync(jan.Id, "eMakler", BrokerKind.MBank);
        var institutions = host.Get<InstitutionService>();
        var mbank = Assert.Single(await institutions.GetAsync(jan.Id));
        await host.Get<NetWorthService>().SaveLoanAsync(jan.Id, null,
            new LoanInput("Gotówkowy", LoanKind.Cash, 10_000m, new DateOnly(2025, 1, 1), 24, 9m, Lender: "mBank"));
        var folderEntry = await host.RedFolder.AddBankAccountAsync(jan.Id, bankAccount.Id);
        Assert.Equal("mBank", folderEntry.Institution);

        await institutions.SaveAsync(jan.Id, mbank.Id, new InstitutionInput("Mój mBank", InstitutionKind.Bank, "801 300 800", Note: "Pełnomocnik: Anna"));
        Assert.Equal("Mój mBank", Assert.Single(await host.RedFolder.GetEntriesAsync(jan.Id, jan.Id)).Institution); // wpis teczki konta też

        var account = (await host.Bank.GetAccountsAsync(jan.Id)).Single(a => a.Id == bankAccount.Id);
        Assert.Equal(("Mój mBank", BankKind.MBank), (account.BankLabel, account.Bank)); // format wyciągów mBanku zostaje
        Assert.Equal("Mój mBank", (await host.Access.GetEditableAsync(jan.Id, emakler.Id)).InstitutionDisplayName);
        Assert.Equal("Mój mBank", Assert.Single(await host.Get<NetWorthService>().GetLoansAsync(jan.Id)).Lender);

        // Zapis konta z nazwą zmienionej instytucji nie zmienia rodzaju banku ani nie zakłada nowej instytucji.
        await host.Bank.SaveAccountAsync(jan.Id, bankAccount.Id, new BankAccountInput("eKonto", BankKind.Other, "PLN", null, "Mój mBank"));
        Assert.Equal(BankKind.MBank, (await host.Bank.GetAccountsAsync(jan.Id)).Single().Bank);
        Assert.Single(await institutions.GetAsync(jan.Id));

        await Assert.ThrowsAsync<DomainException>(() => institutions.DeleteAsync(jan.Id, mbank.Id)); // ma konta
        // Instytucja z samym kredytem - sprawdzenie po stronie serwera, nie flagą z okna.
        await host.Get<NetWorthService>().SaveLoanAsync(jan.Id, null,
            new LoanInput("Leasing", LoanKind.Cash, 5_000m, new DateOnly(2025, 1, 1), 12, 8m, Lender: "Bank Kredytowy"));
        var lender = (await institutions.GetAsync(jan.Id)).Single(i => i.Name == "Bank Kredytowy");
        await Assert.ThrowsAsync<DomainException>(() => institutions.DeleteAsync(jan.Id, lender.Id));
        await Assert.ThrowsAsync<DomainException>(() => institutions.SaveAsync(jan.Id, null, new InstitutionInput("MÓJ MBANK", InstitutionKind.Bank)));
    }

    [Fact]
    public async Task A_long_bank_name_allowed_at_the_account_is_also_a_valid_institution_name()
    {
        // Okno konta przyjmuje nazwę banku do 120 znaków - instytucja z tą nazwą powstaje bez błędu na stronie kont.
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var name = "Spółdzielczy Bank " + new string('x', 100);
        await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Konto", BankKind.Other, "PLN", null, name));

        var overview = await host.Get<InstitutionOverviewService>().GetAsync(jan.Id, jan.Id);

        Assert.Equal(name, Assert.Single(overview.Cards, c => c.Institution is not null).Institution!.Name);
        Assert.True(name.Length is > 80 and <= InstitutionService.MaxNameLength);
    }

    [Fact]
    public async Task Institution_typed_at_an_account_is_found_by_name_or_added_to_the_list()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var first = await host.Accounts.CreateAsync(jan.Id, new AccountInput { Name = "Krypto", Broker = BrokerKind.CryptoExchange, InstitutionName = " Binance " });
        var second = await host.Accounts.CreateAsync(jan.Id, new AccountInput { Name = "Krypto 2", Broker = BrokerKind.CryptoExchange, InstitutionName = "binance" });
        var bankBrokerage = await host.Accounts.CreateAsync(jan.Id, new AccountInput { Name = "Maklerskie", Broker = BrokerKind.Bank });

        var binance = Assert.Single(await host.Get<InstitutionService>().GetAsync(jan.Id));
        Assert.Equal(("Binance", InstitutionKind.CryptoExchange), (binance.Name, binance.Kind));
        Assert.Equal([binance.Id, binance.Id], new[] { first, second }.Select(a => a.InstitutionId!.Value));
        Assert.Null(bankBrokerage.InstitutionId); // „Bank” bez nazwy - do przypisania na karcie „Bez instytucji”

        var overview = await host.Get<InstitutionOverviewService>().GetAsync(jan.Id, jan.Id);
        Assert.Equal([bankBrokerage.Id], Assert.Single(overview.Cards, c => c.Institution is null).Investment.Select(a => a.Account.Id));
    }

    [Fact]
    public async Task Website_typed_at_an_account_goes_to_its_institution_and_a_wrong_one_saves_nothing()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var institutions = host.Get<InstitutionService>();
        await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Konto", BankKind.Other, "PLN", null, "Bank Przykładowy", "https://www.przyklad-bank.pl/klient"));
        await host.Accounts.CreateAsync(jan.Id, new AccountInput { Name = "Krypto", Broker = BrokerKind.CryptoExchange, InstitutionName = "Giełda X", InstitutionWebsite = "gielda-x.com" });

        var list = await institutions.GetAsync(jan.Id);
        var bank = Assert.Single(list, i => i.Name == "Bank Przykładowy");
        Assert.Equal("przyklad-bank.pl", InstitutionNames.Domain(bank)); // ikona z domeny strony
        Assert.Equal("gielda-x.com", Assert.Single(list, i => i.Name == "Giełda X").Website);

        // Puste pole strony przy kolejnym koncie nie kasuje strony instytucji.
        await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Oszczędności", BankKind.Other, "PLN", null, "bank przykładowy"));
        Assert.Equal("https://www.przyklad-bank.pl/klient", (await institutions.GetAsync(jan.Id)).Single(i => i.Id == bank.Id).Website);

        // Błędna strona - nic się nie zapisuje: ani konto, ani nowa instytucja.
        await Assert.ThrowsAsync<DomainException>(() =>
            host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Inne", BankKind.Other, "PLN", null, "Nowy Bank", "to nie jest strona")));
        await Assert.ThrowsAsync<DomainException>(() =>
            host.Accounts.CreateAsync(jan.Id, new AccountInput { Name = "Makler", Broker = BrokerKind.Other, InstitutionName = "Nowy Dom", InstitutionWebsite = "zła strona" }));
        Assert.Equal(2, (await host.Bank.GetAccountsAsync(jan.Id)).Count);
        Assert.Equal(2, (await institutions.GetAsync(jan.Id)).Count);
    }

    [Fact]
    public async Task List_saved_by_an_older_version_in_settings_is_read_and_moved_to_the_table_on_the_first_change()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var (mbankId, xtbId) = (Guid.NewGuid(), Guid.NewGuid());
        // Kształt zapisu starszej wersji: lista w ustawieniu użytkownika (konta i kredyty wskazują te identyfikatory).
        await host.Settings.SetUserSettingAsync(jan.Id, SettingKeys.Institutions, JsonSerializer.Serialize(new object[]
        {
            new { Id = mbankId, Name = "mBank", Kind = InstitutionKind.Bank, Contact = "801 300 800" },
            new { Id = xtbId, Name = "XTB", Kind = InstitutionKind.Broker },
        }));
        var institutions = host.Get<InstitutionService>();
        var table = host.Get<IInstitutionRepository>();

        Assert.Equal(["mBank", "XTB"], (await institutions.GetAsync(jan.Id)).Select(i => i.Name)); // sam odczyt niczego nie przenosi
        Assert.Empty(await table.GetByOwnerAsync(jan.Id));

        await institutions.DeleteAsync(jan.Id, xtbId);

        var moved = Assert.Single(await table.GetByOwnerAsync(jan.Id));
        Assert.Equal((mbankId, "mBank", "801 300 800", jan.Id), (moved.Id, moved.Name, moved.Contact, moved.OwnerUserId));
        Assert.Null(await host.Settings.GetUserSettingAsync(jan.Id, SettingKeys.Institutions));
        Assert.Equal(["mBank"], (await institutions.GetAsync(jan.Id)).Select(i => i.Name)); // usunięta nie wraca ze starego zapisu
    }

    [Fact]
    public async Task Viewer_of_a_shared_portfolio_sees_only_institutions_of_investment_accounts()
    {
        using var host = new TestHost();
        var owner = await host.RegisterAsync("anna");
        var viewer = await host.RegisterAsync("bartek");
        await host.Bank.SaveAccountAsync(owner.Id, null, new BankAccountInput("eKonto", BankKind.Pekao, "PLN", null));
        await host.CreateAccountAsync(owner.Id, "XTB", BrokerKind.Xtb);
        await host.Get<InstitutionOverviewService>().GetAsync(owner.Id, owner.Id); // wizyta właściciela - powiązanie kont
        await host.Shares.ShareAsync(owner.Id, "bartek", includeRedFolder: false);

        var seen = await host.Get<InstitutionOverviewService>().GetAsync(viewer.Id, owner.Id);

        Assert.False(seen.IsOwner);
        Assert.Equal(["XTB"], seen.Cards.Select(c => c.Institution?.Name)); // bez banku z prywatnych kont właściciela
        Assert.All(seen.Cards, c => Assert.Empty(c.BankAccounts));
    }

    [Fact]
    public async Task Red_folder_lists_each_institution_once_with_its_contact_and_accounts()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var bankAccount = await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Konto osobiste", BankKind.MBank, "PLN", "11 2222"));
        await host.RedFolder.AddBankAccountAsync(jan.Id, bankAccount.Id);
        await host.CreateAccountAsync(jan.Id, "mBank IKE", BrokerKind.MBank, AccountWrapper.Ike);
        var institutions = host.Get<InstitutionService>();
        var mbank = Assert.Single(await institutions.GetAsync(jan.Id));
        await institutions.SaveAsync(jan.Id, mbank.Id, new InstitutionInput("mBank", InstitutionKind.Bank, "801 300 800", "mbank.pl", "Dyspozycja na wypadek śmierci: tak"));

        var report = await host.RedFolder.BuildReportAsync(jan.Id, jan.Id);

        var section = Assert.Single(report.Institutions);
        Assert.Equal(("mBank", "801 300 800", "Dyspozycja na wypadek śmierci: tak"), (section.Name, section.Contact, section.Note));
        Assert.Contains(section.Items, i => i.StartsWith("Konto bankowe: Konto osobiste", StringComparison.Ordinal));
        Assert.Contains(section.Items, i => i.StartsWith("Rachunek inwestycyjny: mBank IKE (IKE)", StringComparison.Ordinal));
    }
}
