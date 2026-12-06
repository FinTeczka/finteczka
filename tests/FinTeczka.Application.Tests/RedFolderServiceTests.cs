using System.Text;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.RedFolder;
using FinTeczka.Domain.Users;

namespace FinTeczka.Application.Tests;

public class RedFolderServiceTests
{
    private static async Task<(TestHost Host, User Owner)> CreateAsync()
    {
        var host = new TestHost();
        var owner = await host.RegisterAsync("anna", "Anna Nowak");
        var account = await host.Accounts.CreateAsync(owner.Id, new Services.AccountInput
        {
            Name = "XTB", Broker = Domain.Accounts.BrokerKind.Xtb, AccountNumber = "PL61 1090 1014 0000 0712 1981 2874", InstitutionContact = "22 201 95 50",
        });
        await host.DepositAsync(owner.Id, account, 5000m, new DateTime(2025, 9, 1));

        await host.RedFolder.SaveAsync(owner.Id, new RedFolderEntry { Category = RedFolderCategory.Liability, Title = "Kredyt hipoteczny", Amount = 150_000m });
        await host.RedFolder.SaveAsync(owner.Id, new RedFolderEntry { Category = RedFolderCategory.BankAccount, Title = "Konto osobiste PKO", Amount = 20_000m, SortOrder = 2 });
        await host.RedFolder.SaveAsync(owner.Id, new RedFolderEntry { Category = RedFolderCategory.BankAccount, Title = "Lokata", Amount = 10_000m, SortOrder = 1 });
        await host.RedFolder.SaveAsync(owner.Id, new RedFolderEntry
        {
            Category = RedFolderCategory.Insurance, Title = "Polisa na życie", Institution = "PZU", Beneficiaries = "Dzieci",
        });
        return (host, owner);
    }

    [Fact]
    public async Task Entries_are_saved_and_returned_in_category_order()
    {
        var (host, owner) = await CreateAsync();
        using var disposeHost = host;

        var entries = await host.RedFolder.GetEntriesAsync(owner.Id, owner.Id);

        Assert.Equal(["Lokata", "Konto osobiste PKO", "Polisa na życie", "Kredyt hipoteczny"], entries.Select(e => e.Title));
        Assert.All(entries, e => Assert.Equal(owner.Id, e.OwnerUserId));
        Assert.All(entries, e => Assert.Equal(TestHost.DefaultNow.UtcDateTime, e.UpdatedAtUtc));

        var policy = entries.Single(e => e.Category == RedFolderCategory.Insurance);
        policy.Amount = 300_000m;
        await host.RedFolder.SaveAsync(owner.Id, policy);
        Assert.Equal(300_000m, (await host.RedFolder.GetEntriesAsync(owner.Id, owner.Id)).Single(e => e.Id == policy.Id).Amount);
        Assert.Equal(4, (await host.RedFolder.GetEntriesAsync(owner.Id, owner.Id)).Count);

        await host.RedFolder.DeleteAsync(owner.Id, policy.Id);
        Assert.Equal(3, (await host.RedFolder.GetEntriesAsync(owner.Id, owner.Id)).Count);
        await Assert.ThrowsAsync<DomainException>(() => host.RedFolder.SaveAsync(owner.Id, new RedFolderEntry { Title = "  " }));
    }

    [Fact]
    public async Task Report_combines_accounts_entries_and_checklist()
    {
        var (host, owner) = await CreateAsync();
        using var disposeHost = host;

        var report = await host.RedFolder.BuildReportAsync(owner.Id, owner.Id);

        Assert.Equal("Anna Nowak", report.OwnerName);
        Assert.Equal(new DateTime(2025, 10, 15, 12, 0, 0), report.GeneratedAtLocal); // czas warszawski (CEST)
        Assert.Equal(2025, report.TaxYear);
        Assert.Equal(5000m, report.InvestmentsPln);
        Assert.Equal(30_000m, report.OtherAssetsPln);
        Assert.Equal(150_000m, report.LiabilitiesPln);
        Assert.Equal(-115_000m, report.NetWorthPln);

        var account = Assert.Single(report.Accounts);
        Assert.Equal("XTB", account.Name);
        Assert.Equal("XTB", account.Broker);
        Assert.Equal("Zwykły", account.Wrapper);
        Assert.Equal("PL61 1090 1014 0000 0712 1981 2874", account.AccountNumber);
        Assert.Equal("22 201 95 50", account.Contact);
        Assert.Equal(5000m, account.TotalPln);
        Assert.Equal(5000m, Assert.Single(account.Cash).Balance);

        Assert.Equal(8, report.Checklist.Count);
        var checklist = report.Checklist.ToDictionary(c => c.Category, c => c.Done);
        Assert.False(checklist[RedFolderCategory.Work]);
        Assert.Contains(report.Notices, n => n.Where == "Urząd skarbowy" && n.What.Contains("SD-Z2", StringComparison.Ordinal));
        Assert.DoesNotContain(report.Notices, n => n.Where.StartsWith("Ubezpieczyciel pojazdu", StringComparison.Ordinal)); // bez pojazdów
        Assert.Contains("Ubezpieczyciele z teczki: PZU.", report.Notices.Single(n => n.Where == "Ubezpieczyciele").What, StringComparison.Ordinal);
        Assert.Empty(report.RecurringCharges);
        Assert.True(checklist[RedFolderCategory.BankAccount]);
        Assert.True(checklist[RedFolderCategory.Insurance]);
        Assert.False(checklist[RedFolderCategory.Contact]);
        Assert.False(checklist[RedFolderCategory.Document]);
        Assert.Equal(2, report.Entries[RedFolderCategory.BankAccount].Count);
        Assert.NotEmpty(report.FirstSteps);
        Assert.Empty(report.Bonds);
        Assert.Null(report.TaxDueThisYearPln);

        var pdf = await host.RedFolder.RenderPdfAsync(owner.Id, owner.Id);
        Assert.Equal("%PDF", Encoding.ASCII.GetString(pdf, 0, 4));
    }

    [Fact]
    public async Task Red_folder_is_visible_only_to_owner_and_users_with_red_folder_share()
    {
        var (host, owner) = await CreateAsync();
        using var disposeHost = host;
        var stranger = await host.RegisterAsync("obcy");
        var viewer = await host.RegisterAsync("bartek");
        var trusted = await host.RegisterAsync("celina");
        await host.Shares.ShareAsync(owner.Id, "bartek", includeRedFolder: false);
        await host.Shares.ShareAsync(owner.Id, "celina", includeRedFolder: true);

        await Assert.ThrowsAsync<AccessDeniedException>(() => host.RedFolder.GetEntriesAsync(stranger.Id, owner.Id));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.RedFolder.BuildReportAsync(stranger.Id, owner.Id));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.RedFolder.GetEntriesAsync(viewer.Id, owner.Id));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.RedFolder.RenderPdfAsync(viewer.Id, owner.Id));

        Assert.Equal(4, (await host.RedFolder.GetEntriesAsync(trusted.Id, owner.Id)).Count);
        var report = await host.RedFolder.BuildReportAsync(trusted.Id, owner.Id);
        Assert.Equal("Anna Nowak", report.OwnerName);
        Assert.Equal(5000m, report.InvestmentsPln);

        // Tylko właściciel może zmieniać i usuwać wpisy.
        var entry = (await host.RedFolder.GetEntriesAsync(owner.Id, owner.Id))[0];
        entry.Title = "Przejęte";
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.RedFolder.SaveAsync(trusted.Id, entry));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.RedFolder.DeleteAsync(trusted.Id, entry.Id));
        Assert.DoesNotContain(await host.RedFolder.GetEntriesAsync(owner.Id, owner.Id), e => e.Title == "Przejęte");
    }

    [Fact]
    public async Task Foreign_currency_entries_are_converted_to_pln_and_entries_without_a_rate_are_left_out_with_a_note()
    {
        using var host = new TestHost();
        var owner = await host.RegisterAsync("jan");
        await host.Get<IFxRateRepository>().UpsertAsync(
        [
            new FxRate { Currency = "EUR", Date = new DateOnly(2025, 10, 14), Rate = 4.30m },
            new FxRate { Currency = "CHF", Date = new DateOnly(2025, 10, 14), Rate = 4.60m },
        ]);
        await host.RedFolder.SaveAsync(owner.Id, new RedFolderEntry { Category = RedFolderCategory.BankAccount, Title = "Konto Revolut", Amount = 10_000m, Currency = "EUR" });
        await host.RedFolder.SaveAsync(owner.Id, new RedFolderEntry { Category = RedFolderCategory.Liability, Title = "Kredyt CHF", Amount = 50_000m, Currency = "CHF" });
        await host.RedFolder.SaveAsync(owner.Id, new RedFolderEntry { Category = RedFolderCategory.BankAccount, Title = "Konto w Norwegii", Amount = 1_000m, Currency = "NOK" });

        var report = await host.RedFolder.BuildReportAsync(owner.Id, owner.Id);

        Assert.Equal(43_000m, report.OtherAssetsPln);   // 10 000 EUR × 4,30 - nie 10 000 zł; NOK bez kursu pominięte
        Assert.Equal(230_000m, report.LiabilitiesPln); // 50 000 CHF × 4,60
        Assert.Equal(["Konto w Norwegii (1 000,00 NOK)"], report.AmountsWithoutRate.Select(a => a.Replace('\u00A0', ' ')));
    }

}
