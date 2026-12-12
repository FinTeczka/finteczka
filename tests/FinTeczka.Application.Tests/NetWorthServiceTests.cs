using System.Text.Json;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Estates;
using FinTeczka.Domain.NetWorth;
using FinTeczka.Domain.Settings;

namespace FinTeczka.Application.Tests;

/// <summary>Majątek netto i kredyty (Opis.txt pkt 56).</summary>
public class NetWorthServiceTests
{
    private static NetWorthService Service(TestHost host) => host.Get<NetWorthService>();

    [Fact]
    public async Task Net_worth_adds_investments_bank_accounts_and_estates_and_subtracts_loans_today_and_over_time()
    {
        using var host = new TestHost(); // dziś 15.10.2025
        var jan = await host.RegisterAsync("jan");
        var service = Service(host);

        // Inwestycje: 10 000 zł gotówki na koncie maklerskim od 1.09.2025.
        var broker = await host.CreateAccountAsync(jan.Id, "Maklerskie");
        await host.DepositAsync(jan.Id, broker, 10_000m, new DateTime(2025, 9, 1));
        // Konto bankowe: stan 5 000 zł na 30.09, potem wpływ 3 000 zł (10.10) i wydatek 800 zł (12.10); wcześniej wydatek 500 zł (20.09).
        var account = await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Osobiste", BankKind.Other, "PLN", null));
        var savings = await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Oszczędnościowe", BankKind.Other, "PLN", null));
        await host.Bank.SaveManualTransactionAsync(jan.Id, null, new ManualBankTransactionInput(account.Id, new DateOnly(2025, 9, 20), -500m, BankTransactionKind.Expense, "Zakupy"));
        await host.Bank.SaveManualTransactionAsync(jan.Id, null, new ManualBankTransactionInput(account.Id, new DateOnly(2025, 10, 10), 3_000m, BankTransactionKind.Income, "Wypłata"));
        await host.Bank.SaveManualTransactionAsync(jan.Id, null, new ManualBankTransactionInput(account.Id, new DateOnly(2025, 10, 12), -800m, BankTransactionKind.Expense, "Rachunki"));
        await service.SetBankBalanceAsync(jan.Id, account.Id, new BalanceAnchor(new DateOnly(2025, 9, 30), 5_000m));
        // Dom kupiony 15.10.2024 za 400 000 zł, dziś wart 460 000 zł; kredyt 200 000 zł od 1.01.2025 na 240 rat, 6%.
        var house = await host.Estates.SaveEstateAsync(jan.Id, null,
            new EstateInput("Dom", EstateKind.House, PurchaseDate: new DateOnly(2024, 10, 15), PurchasePrice: 400_000m, EstimatedValue: 460_000m));
        var loan = await service.SaveLoanAsync(jan.Id, null,
            new LoanInput("Kredyt na dom", LoanKind.Mortgage, 200_000m, new DateOnly(2025, 1, 1), 240, 6m, Lender: "Bank Przykład", EstateId: house.Id));

        var view = await service.GetAsync(jan.Id);

        Assert.Equal(10_000m, view.Investments);
        // Do majątku liczy się tylko konto z wpisanym stanem; drugie zostaje poza nim, do dodania.
        var bank = Assert.Single(view.Bank);
        Assert.Equal((account.Id, 7_200m, 7_200m), (bank.Account.Id, bank.Balance, bank.TotalPln)); // 5 000 + 3 000 - 800
        Assert.Equal(savings.Id, Assert.Single(view.BankOutside).Id);
        Assert.Equal(460_000m, view.EstatesPln);
        var loanView = Assert.Single(view.Loans);
        var schedule = LoanCalculator.Schedule(loan);
        // Do 15.10.2025 zapłacone 9 rat (1.02-1.10); następna 1.11.
        Assert.Equal((schedule.Installments[8].Balance, new DateOnly(2025, 11, 1), "Dom"), (loanView.Balance, loanView.Next!.Date, loanView.EstateName));
        Assert.Equal(10_000m + 7_200m + 460_000m - loanView.Balance, view.Net);
        Assert.Equal(view.Net, view.History[^1].Net);

        // Historia co miesiąc od zakupu domu: 31.10.2024 sam dom (liniowo od ceny zakupu), bez kredytu i inwestycji; 30.09.2025 - wszystko.
        Assert.Equal(new DateOnly(2024, 10, 31), view.History[0].Date);
        Assert.Equal((0m, 0m), (view.History[0].Investments, view.History[0].Loans));
        Assert.InRange(view.History[0].Estates, 402_000m, 403_500m);
        // Konto bankowe przed pierwszą operacją stoi na stanie sprzed niej: 5 000 + 500.
        Assert.Equal(5_500m, view.History[0].Bank);
        var september = view.History.Single(p => p.Date == new DateOnly(2025, 9, 30));
        Assert.Equal((10_000m, 5_000m, schedule.Installments[7].Balance), (september.Investments, september.Bank, september.Loans));
        Assert.InRange(september.Estates, 457_000m, 458_000m);
        // Rok temu (15.10.2024) nie ma jeszcze punktu historii - zmiana roczna dopiero po roku.
        Assert.Null(view.YearChange);

        // Nadpłata i zmiana oprocentowania zmieniają harmonogram; usunięcie stanu konta zdejmuje je z majątku.
        await service.AddLoanEventAsync(jan.Id, loan.Id, new LoanEvent(new DateOnly(2025, 6, 15), LoanEventKind.Overpayment, 20_000m));
        await service.AddLoanEventAsync(jan.Id, loan.Id, new LoanEvent(new DateOnly(2025, 8, 15), LoanEventKind.RateChange, 5m));
        var changed = Assert.Single((await service.GetAsync(jan.Id)).Loans);
        Assert.True(changed.Balance < loanView.Balance - 20_000m && changed.Schedule.Installments.Count < 240);
        await service.RemoveLoanEventAsync(jan.Id, loan.Id, new LoanEvent(new DateOnly(2025, 6, 15), LoanEventKind.Overpayment, 20_000m));
        Assert.Equal(LoanEventKind.RateChange, Assert.Single((await service.GetLoansAsync(jan.Id)).Single().Events).Kind);
        await service.SetBankBalanceAsync(jan.Id, account.Id, null);
        var without = await service.GetAsync(jan.Id);
        Assert.Equal((0m, 0, 2), (without.BankPln, without.Bank.Count, without.BankOutside.Count));
    }

    [Fact]
    public async Task Accounts_count_by_entered_states_with_running_deposits_and_older_records_are_carried_over()
    {
        using var host = new TestHost(); // dziś 15.10.2025
        var jan = await host.RegisterAsync("jan");
        var anna = await host.RegisterAsync("anna");
        var service = Service(host);
        await host.Get<FxService>().RefreshCurrentTableAsync(); // euro po 4,30 zł
        // Konto oszczędnościowe w euro bez wyciągów: stan 1 000 EUR na 31.05 i 1 200 EUR na 31.08 (wpis z tego samego dnia zastępuje poprzedni).
        var savings = await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Oszczędnościowe", BankKind.Other, "EUR", null, "Bank Przykład"));
        await service.SetBankBalanceAsync(jan.Id, savings.Id, new BalanceAnchor(new DateOnly(2025, 8, 31), 1_100m));
        await service.SetBankBalanceAsync(jan.Id, savings.Id, new BalanceAnchor(new DateOnly(2025, 5, 31), 1_000m));
        await service.SetBankBalanceAsync(jan.Id, savings.Id, new BalanceAnchor(new DateOnly(2025, 8, 31), 1_200m));
        // Lokaty pod kontem: trwająca 500 EUR (1.07-1.12), zakończona 300 EUR (1.06-1.09) i przyszła 700 EUR od 1.11.
        await host.Bank.SaveDepositAsync(jan.Id, null, new BankDepositInput(savings.Id, "Lokata półroczna", 500m, new DateOnly(2025, 7, 1), new DateOnly(2025, 12, 1), 4m));
        await host.Bank.SaveDepositAsync(jan.Id, null, new BankDepositInput(savings.Id, "Lokata kwartalna", 300m, new DateOnly(2025, 6, 1), new DateOnly(2025, 9, 1)));
        await host.Bank.SaveDepositAsync(jan.Id, null, new BankDepositInput(savings.Id, null, 700m, new DateOnly(2025, 11, 1)));
        // Konto techniczne bez stanu i konto w archiwum (mimo stanu) są poza majątkiem.
        var technical = await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Rozliczeniowe", BankKind.Other, "PLN", null));
        var closed = await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Zlikwidowane", BankKind.Other, "PLN", null));
        await service.SetBankBalanceAsync(jan.Id, closed.Id, new BalanceAnchor(TestHost.Today, 900m));
        await host.Bank.SetArchivedAsync(jan.Id, closed.Id, true);

        var view = await service.GetAsync(jan.Id);

        // Konto bez operacji: przelew na lokatę zmniejsza saldo, a jej koniec (1.09 - lokata kwartalna) zwraca pieniądze na konto, zanim
        // pojawi się kolejny wpisany stan - 1 200 + 300 EUR.
        var bank = Assert.Single(view.Bank);
        Assert.Equal((savings.Id, 1_500m, 500m, 2_000m, 8_600m, 2, new DateOnly(2025, 8, 31)),
            (bank.Account.Id, bank.Balance, bank.DepositsTotal, bank.Total, bank.TotalPln, bank.States.Count, bank.Anchor.Date));
        Assert.Equal("Lokata półroczna", Assert.Single(bank.Deposits).Name);
        // To samo saldo widzi okno konta („Saldo dziś”) i czerwona teczka - z przelewem na lokatę i jej zwrotem, jak w Majątku.
        Assert.Equal(1_500m, (await service.GetBankBalancesAsync(jan.Id))[savings.Id]);
        Assert.Equal(technical.Id, Assert.Single(view.BankOutside).Id);
        Assert.Equal(8_600m, view.BankPln);
        // Historia w złotych: saldo z ostatniego stanu nie późniejszego niż dzień, przelewy na lokaty i ich zwroty po nim, plus lokaty trwające
        // tego dnia - pieniądze przeniesione na lokatę nie liczą się dwa razy, a lokata nie znika w dniu końca.
        Assert.Equal([(new DateOnly(2025, 5, 31), 4_300m), (new DateOnly(2025, 6, 30), 4_300m), (new DateOnly(2025, 7, 31), 4_300m), (new DateOnly(2025, 8, 31), 8_600m),
            (new DateOnly(2025, 9, 30), 8_600m), (TestHost.Today, 8_600m)], view.History.Select(p => (p.Date, p.Bank)));

        // Pomyłkowy stan da się usunąć (wraca poprzedni), ostatniego nie - wtedy konto zdejmuje się z majątku.
        await service.RemoveBankStateAsync(jan.Id, savings.Id, new DateOnly(2025, 8, 31));
        Assert.Equal(500m, Assert.Single((await service.GetAsync(jan.Id)).Bank).Balance); // 1 000 - 300 - 500 + 300
        Assert.Equal(500m, (await service.GetBankBalancesAsync(jan.Id))[savings.Id]);
        await Assert.ThrowsAsync<DomainException>(() => service.RemoveBankStateAsync(jan.Id, savings.Id, new DateOnly(2025, 5, 31)));
        await Assert.ThrowsAsync<DomainException>(() => service.RemoveBankStateAsync(jan.Id, technical.Id, TestHost.Today));

        // Stan sprawdzany przed zapisem konta (okno konta): tylko dziś albo wcześniej, saldo w zakresie.
        service.CheckBankState(new BalanceAnchor(TestHost.Today, -2_500m));
        Assert.Throws<DomainException>(() => service.CheckBankState(new BalanceAnchor(TestHost.Today.AddDays(1), 100m)));
        Assert.Throws<DomainException>(() => service.CheckBankState(new BalanceAnchor(TestHost.Today, 2_000_000_000m)));
        // Konto przywrócone z archiwum wraca do majątku ze swoim stanem.
        await host.Bank.SetArchivedAsync(jan.Id, closed.Id, false);
        Assert.Equal(["Oszczędnościowe", "Zlikwidowane"], (await service.GetAsync(jan.Id)).Bank.Select(b => b.Account.Name).Order());

        // Starsze zapisy Anny: jeden stan na konto i konto wpisane ręcznie w majątku - stany zostają, konto ręczne trafia na listę kont.
        var personal = await host.Bank.SaveAccountAsync(anna.Id, null, new BankAccountInput("Osobiste", BankKind.MBank, "PLN", null));
        await host.Settings.SetUserSettingAsync(anna.Id, SettingKeys.NetWorthBankBalances,
            JsonSerializer.Serialize(new Dictionary<Guid, BalanceAnchor> { [personal.Id] = new(new DateOnly(2025, 9, 30), 2_000m) }));
        await host.Settings.SetUserSettingAsync(anna.Id, SettingKeys.NetWorthManualAccounts,
            """[{"Id":"7f4a2c1e-0b7d-4f0a-9c55-2f6d8b1e3a90","Name":"Lokata dawna","Currency":"PLN","OpenedOn":null,"States":[{"Date":"2025-08-31","Balance":5000}]}]""");
        var older = await service.GetAsync(anna.Id);
        Assert.Equal([("Lokata dawna", 5_000m), ("Osobiste", 2_000m)], older.Bank.Select(b => (b.Account.Name, b.Balance)).Order());
        Assert.Equal(2, (await host.Bank.GetAccountsAsync(anna.Id)).Count);
        // Zdjęte konto nie wraca ze starszego zapisu, a przeniesienie nie powtarza się.
        await service.SetBankBalanceAsync(anna.Id, personal.Id, null);
        Assert.Equal("Lokata dawna", Assert.Single((await service.GetAsync(anna.Id)).Bank).Account.Name);
        Assert.Equal(2, (await host.Bank.GetAccountsAsync(anna.Id)).Count);
    }

    [Fact]
    public async Task Loans_and_balances_are_checked_private_and_read_only_for_the_demo_account()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var anna = await host.RegisterAsync("anna");
        var service = Service(host);
        var input = new LoanInput("Kredyt", LoanKind.Cash, 30_000m, new DateOnly(2025, 3, 10), 36, 9.5m, InstallmentKind.Decreasing);

        var loan = await service.SaveLoanAsync(jan.Id, null, input);
        Assert.Equal((new DateOnly(2025, 4, 10), InstallmentKind.Decreasing), (loan.FirstInstallment, loan.Installment));
        // Edycja zachowuje zdarzenia od nowego dnia początkowego; wcześniejsze odpadają.
        await service.AddLoanEventAsync(jan.Id, loan.Id, new LoanEvent(new DateOnly(2025, 5, 1), LoanEventKind.Overpayment, 1_000m));
        await service.AddLoanEventAsync(jan.Id, loan.Id, new LoanEvent(new DateOnly(2025, 9, 1), LoanEventKind.Overpayment, 2_000m, OverpaymentEffect.LowerInstallment));
        var edited = await service.SaveLoanAsync(jan.Id, loan.Id, input with { Name = "Kredyt gotówkowy", StartDate = new DateOnly(2025, 6, 10) });
        Assert.Equal((loan.Id, "Kredyt gotówkowy", 2_000m), (edited.Id, edited.Name, Assert.Single(edited.Events).Value));

        foreach (var wrong in new[]
                 {
                     input with { Name = "K" }, input with { Principal = 0m }, input with { Installments = 0 }, input with { Installments = 601 },
                     input with { RatePercent = 51m }, input with { FirstInstallment = input.StartDate }, input with { EstateId = Guid.NewGuid() },
                     input with { Name = "kredyt gotówkowy" }, // taki już jest
                 })
        {
            await Assert.ThrowsAsync<DomainException>(() => service.SaveLoanAsync(jan.Id, null, wrong));
        }

        await Assert.ThrowsAsync<DomainException>(() => service.AddLoanEventAsync(jan.Id, loan.Id, new LoanEvent(new DateOnly(2025, 1, 1), LoanEventKind.Overpayment, 100m)));
        await Assert.ThrowsAsync<DomainException>(() => service.AddLoanEventAsync(jan.Id, loan.Id, new LoanEvent(new DateOnly(2025, 7, 1), LoanEventKind.RateChange, 60m)));
        await Assert.ThrowsAsync<DomainException>(() => service.AddLoanEventAsync(jan.Id, loan.Id, new LoanEvent(new DateOnly(2025, 7, 1), LoanEventKind.Overpayment, 0m)));

        // Cudze dane: Anna nie widzi kredytu Jana, nie zmieni go ani nie ustawi stanu jego konta; stan na przyszły dzień odrzucony.
        Assert.Empty((await service.GetAsync(anna.Id)).Loans);
        await Assert.ThrowsAsync<DomainException>(() => service.AddLoanEventAsync(anna.Id, loan.Id, new LoanEvent(new DateOnly(2025, 7, 1), LoanEventKind.Overpayment, 100m)));
        var account = await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Osobiste", BankKind.Other, "PLN", null));
        await Assert.ThrowsAsync<DomainException>(() => service.SetBankBalanceAsync(anna.Id, account.Id, new BalanceAnchor(TestHost.Today, 1m)));
        await Assert.ThrowsAsync<DomainException>(() => service.SetBankBalanceAsync(jan.Id, account.Id, new BalanceAnchor(TestHost.Today.AddDays(1), 1m)));

        await service.DeleteLoanAsync(jan.Id, loan.Id);
        Assert.Empty(await service.GetLoansAsync(jan.Id));
        await host.Get<IUserRepository>().PatchAsync(anna.Id, u => u.IsDemo = true);
        await Assert.ThrowsAsync<AccessDeniedException>(() => service.SaveLoanAsync(anna.Id, null, input));
        await Assert.ThrowsAsync<AccessDeniedException>(() => service.SetBankBalanceAsync(anna.Id, account.Id, null));
    }

    [Fact]
    public async Task GetSummaryAsync_matches_full_view_caches_and_invalidates_on_changes()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var service = Service(host);
        var cache = host.Get<NetWorthSummaryCache>();
        var broker = await host.CreateAccountAsync(jan.Id, "XTB");
        await host.DepositAsync(jan.Id, broker, 10_000m, new DateTime(2025, 1, 10));
        var bankAccount = await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Osobiste", BankKind.MBank, "PLN", null));
        await service.SetBankBalanceAsync(jan.Id, bankAccount.Id, new BalanceAnchor(new DateOnly(2025, 9, 1), 5_000m));
        var estate = await host.Estates.SaveEstateAsync(jan.Id, null, new EstateInput(
            "Mieszkanie", EstateKind.Apartment, PurchaseDate: new DateOnly(2022, 5, 1), PurchasePrice: 400_000m, EstimatedValue: 500_000m));
        await service.SaveLoanAsync(jan.Id, null, new LoanInput("Hipoteka", LoanKind.Mortgage, 200_000m, new DateOnly(2025, 1, 10), 240, 7m));

        var snapshot = await host.Portfolio.GetSnapshotAsync(jan.Id, jan.Id);
        var summary = await service.GetSummaryAsync(jan.Id, snapshot.TotalPln);
        var full = await service.GetAsync(jan.Id, snapshot.TotalPln, []);

        Assert.Equal((full.Assets, full.LoansPln, full.Net), (summary.Assets, summary.LoansPln, summary.Net));
        Assert.Equal(1, cache.Count(jan.Id));

        // Zmiana stanu konta bankowego, nieruchomości oraz operacji bankowej natychmiast odświeża wynik skrótu.
        await service.SetBankBalanceAsync(jan.Id, bankAccount.Id, new BalanceAnchor(new DateOnly(2025, 9, 1), 7_500m));
        var afterBank = await service.GetSummaryAsync(jan.Id, snapshot.TotalPln);
        Assert.Equal(summary.Net + 2_500m, afterBank.Net);

        await host.Estates.SaveEstateAsync(jan.Id, estate.Id, new EstateInput(
            "Mieszkanie", EstateKind.Apartment, PurchaseDate: new DateOnly(2022, 5, 1), PurchasePrice: 400_000m, EstimatedValue: 520_000m));
        var afterEstate = await service.GetSummaryAsync(jan.Id, snapshot.TotalPln);
        Assert.Equal(afterBank.Net + 20_000m, afterEstate.Net);

        await host.Bank.SaveManualTransactionAsync(jan.Id, null, new ManualBankTransactionInput(
            bankAccount.Id, new DateOnly(2025, 9, 5), -500m, BankTransactionKind.Expense, "Zakupy"));
        var afterExpense = await service.GetSummaryAsync(jan.Id, snapshot.TotalPln);
        Assert.Equal(afterEstate.Net - 500m, afterExpense.Net);

        // Zapomnienie użytkownika czyści wpis z pamięci podręcznej.
        cache.Forget(jan.Id);
        Assert.Equal(0, cache.Count(jan.Id));
    }
}
