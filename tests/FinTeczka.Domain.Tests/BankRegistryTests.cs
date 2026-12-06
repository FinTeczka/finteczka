using FinTeczka.Domain.Budget;
using FinTeczka.Domain.NetWorth;
using FinTeczka.Domain.RedFolder;

namespace FinTeczka.Domain.Tests;

/// <summary>Wspólna lista kont bankowych: bank wpisany tekstem, lokaty pod kontem, saldo z wpisanych stanów i wpis czerwonej teczki idący za kontem.</summary>
public class BankRegistryTests
{
    private static DateOnly D(int year, int month, int day) => new(year, month, day);

    [Theory]
    [InlineData("mBank", BankKind.MBank, null)]
    [InlineData(" BANK PEKAO ", BankKind.Pekao, null)]
    [InlineData("gotówka", BankKind.Cash, null)]
    [InlineData("", BankKind.Other, null)]
    [InlineData(null, BankKind.Other, null)]
    [InlineData("Inny bank", BankKind.Other, null)]
    [InlineData("  Bank Przykładowy ", BankKind.Other, "Bank Przykładowy")]
    public void Bank_typed_as_text_becomes_a_known_bank_or_a_custom_name(string? text, BankKind bank, string? name)
    {
        Assert.Equal((bank, name), BankKindExtensions.Parse(text));
    }

    [Fact]
    public void Account_shows_the_custom_bank_name_and_knows_whether_the_bank_is_named()
    {
        Assert.Equal(("Bank Przykładowy", true), Label(new BankAccount { Bank = BankKind.Other, BankName = "Bank Przykładowy" }));
        Assert.Equal(("mBank", true), Label(new BankAccount { Bank = BankKind.MBank }));
        Assert.Equal(("Inny bank", false), Label(new BankAccount { Bank = BankKind.Other }));

        static (string, bool) Label(BankAccount account) => (account.BankLabel, account.HasBankName);
    }

    [Fact]
    public void Deposit_counts_from_its_first_day_to_the_day_before_its_end_and_estimates_interest_after_tax()
    {
        var deposit = new BankDeposit { Name = "Lokata", Amount = 10_000m, StartDate = D(2025, 3, 1), EndDate = D(2025, 9, 1), RatePercent = 6m };

        Assert.Equal((false, true, true, false), (deposit.IsActiveOn(D(2025, 2, 28)), deposit.IsActiveOn(D(2025, 3, 1)), deposit.IsActiveOn(D(2025, 8, 31)),
            deposit.IsActiveOn(D(2025, 9, 1)))); // w dniu końca pieniądze są już na koncie
        // 184 dni: 10 000 × 6% × 184/365 = 302,47 zł, po podatku 19% - 245,00 zł.
        Assert.Equal(245.00m, deposit.NetInterestAtEnd());
        // Bez terminu trwa do usunięcia; bez terminu albo oprocentowania nie ma szacunku odsetek.
        var open = deposit with { EndDate = null };
        Assert.True(open.IsActiveOn(D(2040, 1, 1)));
        Assert.Null(open.NetInterestAtEnd());
        Assert.Null((deposit with { RatePercent = null }).NetInterestAtEnd());
    }

    [Fact]
    public void Balance_follows_the_last_entered_state_and_the_operations_after_it()
    {
        BalanceAnchor[] states = [new(D(2025, 3, 31), 1_000m), new(D(2025, 6, 30), 5_000m)];
        (DateOnly, decimal)[] operations = [(D(2025, 3, 10), -200m), (D(2025, 4, 15), 300m), (D(2025, 6, 30), 999m), (D(2025, 7, 5), -50m)];

        // Przed pierwszym stanem - wstecz od niego: 1 000 minus operacje między dniem a stanem.
        Assert.Equal(1_200m, NetWorthCalculator.BalanceOn(states, operations, D(2025, 3, 1)));
        Assert.Equal(1_000m, NetWorthCalculator.BalanceOn(states, operations, D(2025, 3, 31)));
        // Między stanami - od wcześniejszego stanu z operacjami po nim.
        Assert.Equal(1_300m, NetWorthCalculator.BalanceOn(states, operations, D(2025, 5, 1)));
        // Nowy stan obowiązuje od swojego dnia (operacja z tego dnia jest już w nim), dalej dochodzą późniejsze operacje.
        Assert.Equal(5_000m, NetWorthCalculator.BalanceOn(states, operations, D(2025, 6, 30)));
        Assert.Equal(4_950m, NetWorthCalculator.BalanceOn(states, operations, D(2025, 8, 1)));
        // Konto bez operacji: ostatni wpisany stan, a przed pierwszym - pierwszy.
        Assert.Equal((1_000m, 1_000m, 5_000m), (NetWorthCalculator.BalanceOn(states, [], D(2024, 1, 1)), NetWorthCalculator.BalanceOn(states, [], D(2025, 6, 29)),
            NetWorthCalculator.BalanceOn(states, [], D(2026, 1, 1))));
        Assert.Equal(0m, NetWorthCalculator.BalanceOn([], operations, D(2025, 6, 30)));
    }

    [Fact]
    public void Folder_entry_follows_the_account_unless_it_has_its_own_name_or_bank()
    {
        var account = new BankAccount { Name = "Osobiste", Bank = BankKind.Other, BankName = "Bank Pierwszy", Currency = "EUR", AccountNumber = "61109010140000071219812874" };
        var entry = RedFolderEntry.ForBankAccount(account);
        Assert.Equal(("Osobiste", "Bank Pierwszy", "61 1090 1014 0000 0712 1981 2874", "EUR", RedFolderCategory.BankAccount),
            (entry.Title, entry.Institution, entry.Identifier, entry.Currency, entry.Category));

        // Zmiana nazwy i banku konta przechodzi do wpisu, który ich sam nie zmieniał.
        (account.Name, account.BankName, account.Currency) = ("Osobiste wspólne", "Bank Drugi", "PLN");
        entry.SyncWith(account, previousName: "Osobiste", previousBank: "Bank Pierwszy");
        Assert.Equal(("Osobiste wspólne", "Bank Drugi", "PLN"), (entry.Title, entry.Institution, entry.Currency));

        // Wpis z własną nazwą i instytucją (nadanymi kiedyś w teczce) zostaje - zmieniają się tylko numer i waluta.
        (entry.Title, entry.Institution) = ("Konto na czarną godzinę", "Bank Drugi, oddział 3");
        (account.Name, account.BankName, account.AccountNumber) = ("Inna nazwa", "Bank Trzeci", null);
        entry.SyncWith(account, previousName: "Osobiste wspólne", previousBank: "Bank Drugi");
        Assert.Equal(("Konto na czarną godzinę", "Bank Drugi, oddział 3", null), (entry.Title, entry.Institution, entry.Identifier));

        // Konto bez nazwy banku nie kasuje instytucji wpisu; pustą instytucję uzupełnia bank konta.
        (account.Bank, account.BankName) = (BankKind.Other, null);
        Assert.Equal("Bank Drugi, oddział 3", entry.SyncWith(account).Institution);
        entry.Institution = null;
        account.Bank = BankKind.Alior;
        Assert.Equal("Alior Bank", entry.SyncWith(account).Institution);
    }

    [Fact]
    public void Folder_entry_keeps_deposits_for_relatives_and_flags_those_past_their_term()
    {
        RedFolderDeposit[] deposits = [new("Lokata roczna", 20_000m, D(2025, 3, 1), D(2026, 3, 1)), new("Lokata bez terminu", 1_500.5m, D(2024, 1, 10), null)];
        var entry = new RedFolderEntry { Title = "Osobiste", Deposits = RedFolderEntry.DepositsJson(deposits), AmountAsOf = "2025-10-15" };

        Assert.Equal(deposits, entry.DepositList);
        Assert.Equal(D(2025, 10, 15), entry.AmountDate);
        Assert.Equal("Lokata roczna: 20\u00a0000,00 PLN, od 01.03.2025 do 01.03.2026", deposits[0].Describe("PLN"));
        Assert.Equal("Lokata bez terminu: 1\u00a0500,50 EUR, od 10.01.2024, bez terminu", deposits[1].Describe("EUR"));
        // Termin mija w dniu końca (pieniądze mają być już na koncie); lokata bez terminu nie wygasa.
        Assert.Equal((false, true, true), (deposits[0].IsExpiredOn(D(2026, 2, 28)), deposits[0].IsExpiredOn(D(2026, 3, 1)), deposits[0].IsExpiredOn(D(2027, 1, 1))));
        Assert.Equal((true, false), (deposits[0].IsActiveOn(D(2026, 2, 28)), deposits[0].IsActiveOn(D(2026, 3, 1))));
        Assert.False(deposits[1].IsExpiredOn(D(2040, 1, 1)));

        // Bez lokat, z uszkodzonym zapisem i z kwotą wpisaną ręcznie.
        Assert.Null(RedFolderEntry.DepositsJson([]));
        Assert.Empty(new RedFolderEntry().DepositList);
        Assert.Empty(new RedFolderEntry { Deposits = "{to nie jest lista" }.DepositList);
        Assert.Null(new RedFolderEntry { Amount = 100m }.AmountDate);
    }
}
