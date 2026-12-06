using System.Globalization;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Estates;
using FinTeczka.Domain.NetWorth;
using FinTeczka.Domain.RedFolder;

namespace FinTeczka.Application.Tests;

/// <summary>Kredyty z Majątku w czerwonej teczce - wpisy zobowiązań tworzone i odświeżane samoczynnie (zmyślone umowy).</summary>
public class RedFolderLoanTests
{
    private static readonly CultureInfo Pl = CultureInfo.GetCultureInfo("pl-PL");

    private static string Money(decimal amount) => amount.ToString("N2", Pl) + " zł";

    [Fact]
    public async Task Loans_are_in_the_red_folder_on_their_own_and_follow_the_repayment_schedule()
    {
        using var host = new TestHost(); // dziś 15.10.2025
        var jan = await host.RegisterAsync("jan");
        var netWorth = host.Get<NetWorthService>();
        var house = await host.Estates.SaveEstateAsync(jan.Id, null, new EstateInput("Dom", EstateKind.House, "ul. Przykładowa 1", EstimatedValue: 460_000m));
        var mortgage = await netWorth.SaveLoanAsync(jan.Id, null, new LoanInput("Kredyt na dom", LoanKind.Mortgage, 200_000m, new DateOnly(2025, 1, 1), 240, 6m,
            Lender: "Bank Przykład", EstateId: house.Id, Notes: "Umowa 123/2025, marża 2%"));
        var cash = await netWorth.SaveLoanAsync(jan.Id, null, new LoanInput("Pożyczka", LoanKind.Cash, 30_000m, new DateOnly(2025, 3, 10), 36, 9.5m, InstallmentKind.Decreasing));
        await netWorth.SaveLoanAsync(jan.Id, null, new LoanInput("Spłacony", LoanKind.Car, 10_000m, new DateOnly(2024, 1, 1), 12, 8m)); // bez kapitału do spłaty - poza teczką
        var schedule = LoanCalculator.Schedule(mortgage);
        var balance = schedule.BalanceOn(TestHost.Today);

        // Wizyta właściciela w teczce zakłada wpisy kredytów; kapitał do spłaty wchodzi do zobowiązań.
        var report = await host.RedFolder.BuildReportAsync(jan.Id, jan.Id);
        var liabilities = report.Entries[RedFolderCategory.Liability];
        Assert.Equal(["Kredyt na dom", "Pożyczka"], liabilities.Select(e => e.Title));
        var entry = liabilities[0];
        Assert.Equal((mortgage.Id, "Bank Przykład", balance, "PLN", new DateOnly(2025, 10, 1)), (entry.LoanId, entry.Institution, entry.Amount, entry.Currency, entry.AmountDate));
        Assert.True(balance is < 200_000m and > 190_000m);
        var facts = entry.FactList.ToDictionary(f => f.Label, f => f.Value);
        Assert.Equal(("Kredyt hipoteczny, raty równe", "Dom", "6% rocznie", "Umowa 123/2025, marża 2%"),
            (facts["Rodzaj"], facts["Nieruchomość"], facts["Oprocentowanie"], facts["Notatki z Majątku"]));
        Assert.StartsWith("01.11.2025, ", facts["Najbliższa rata"], StringComparison.Ordinal);
        Assert.Equal($"{schedule.EndDate:dd.MM.yyyy} (pozostało rat: 231)", facts["Koniec spłaty"]); // 240 rat, 9 zapłaconych do dziś
        Assert.Equal(MoneyMath.Round2(balance + LoanCalculator.Schedule(cash).BalanceOn(TestHost.Today)), report.LiabilitiesPln);
        // Nieruchomość ma dopisek o kredycie, który ją obciąża.
        var estate = Assert.Single(report.Entries[RedFolderCategory.RealEstate]);
        Assert.Contains(estate.FactList, f => f.Label == "Obciążona kredytem" && f.Value == $"Kredyt na dom, Bank Przykład, do spłaty {Money(balance)}");

        // Właściciel dopisuje numer umowy i informacje dla bliskich; nazwy, kredytodawcy i kwoty formularz teczki nie zmienia.
        await host.RedFolder.SaveAsync(jan.Id, new RedFolderEntry
        {
            Id = entry.Id, Category = RedFolderCategory.Other, Title = "Inna nazwa", Institution = "Inny bank", Amount = 1m, Identifier = "UM/2025/77", Location = "Umowa w segregatorze",
        });
        var stored = (await host.RedFolder.GetEntriesAsync(jan.Id, jan.Id)).Single(e => e.LoanId == mortgage.Id);
        Assert.Equal((RedFolderCategory.Liability, "Kredyt na dom", "Bank Przykład", balance, "UM/2025/77", "Umowa w segregatorze"),
            (stored.Category, stored.Title, stored.Institution, stored.Amount, stored.Identifier, stored.Location));
        Assert.Equal(entry.Facts, stored.Facts);

        // Bez zmian odświeżenie niczego nie zapisuje; po kolejnej racie kapitał i dzień się zmieniają, a dopisane informacje zostają.
        var stamp = stored.UpdatedAtUtc;
        host.Time.Advance(TimeSpan.FromDays(3));
        await host.RedFolder.RefreshLinkedEntriesAsync(jan.Id);
        Assert.Equal(stamp, (await host.RedFolder.GetEntriesAsync(jan.Id, jan.Id)).Single(e => e.LoanId == mortgage.Id).UpdatedAtUtc);
        host.Time.Advance(TimeSpan.FromDays(20)); // 7.11.2025 - po racie z 1.11
        await host.RedFolder.RefreshLinkedEntriesAsync(jan.Id);
        stored = (await host.RedFolder.GetEntriesAsync(jan.Id, jan.Id)).Single(e => e.LoanId == mortgage.Id);
        Assert.Equal((schedule.BalanceOn(new DateOnly(2025, 11, 7)), new DateOnly(2025, 11, 1), "UM/2025/77"), (stored.Amount, stored.AmountDate, stored.Identifier));
        Assert.True(stored.Amount < balance);

        // W dniu raty kapitał jest już po niej, a najbliższa rata to kolejna.
        host.Time.Advance(TimeSpan.FromDays(24)); // 1.12.2025
        await host.RedFolder.RefreshLinkedEntriesAsync(jan.Id);
        stored = (await host.RedFolder.GetEntriesAsync(jan.Id, jan.Id)).Single(e => e.LoanId == mortgage.Id);
        Assert.Equal(new DateOnly(2025, 12, 1), stored.AmountDate);
        Assert.StartsWith("01.01.2026, ", stored.FactList.Single(f => f.Label == "Najbliższa rata").Value, StringComparison.Ordinal);

        // Wpisu kredytu nie usuwa się z teczki i nie da się pod kredyt podpiąć wpisu ręcznego.
        await Assert.ThrowsAsync<DomainException>(() => host.RedFolder.DeleteAsync(jan.Id, stored.Id));
        await host.RedFolder.SaveAsync(jan.Id, new RedFolderEntry { Category = RedFolderCategory.Liability, Title = "Pożyczka od rodziny", Amount = 5_000m, LoanId = mortgage.Id });

        // Kredyt usunięty z Majątku znika z teczki razem z dopiskiem przy nieruchomości; wpis ręczny zostaje.
        await netWorth.DeleteLoanAsync(jan.Id, mortgage.Id);
        report = await host.RedFolder.BuildReportAsync(jan.Id, jan.Id);
        Assert.Equal([("Pożyczka", cash.Id), ("Pożyczka od rodziny", (Guid?)null)],
            report.Entries[RedFolderCategory.Liability].OrderBy(e => e.Title, StringComparer.Ordinal).Select(e => (e.Title, e.LoanId)));
        Assert.DoesNotContain(Assert.Single(report.Entries[RedFolderCategory.RealEstate]).FactList, f => f.Label == "Obciążona kredytem");
    }

    [Fact]
    public async Task Loan_entries_are_not_created_for_the_demo_account()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        await host.Get<NetWorthService>().SaveLoanAsync(jan.Id, null, new LoanInput("Kredyt", LoanKind.Cash, 30_000m, new DateOnly(2025, 3, 10), 36, 9.5m));
        await host.Get<IUserRepository>().PatchAsync(jan.Id, u => u.IsDemo = true);

        var report = await host.RedFolder.BuildReportAsync(jan.Id, jan.Id);

        Assert.False(report.Entries.ContainsKey(RedFolderCategory.Liability));
    }
}
