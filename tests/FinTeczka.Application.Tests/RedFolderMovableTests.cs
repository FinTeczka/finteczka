using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.NetWorth;
using FinTeczka.Domain.RedFolder;

namespace FinTeczka.Application.Tests;

/// <summary>
/// Czerwona teczka z danymi programu: ruchomości z Majątku (kosztowności i pojazdy), osoby uprawnione przy rachunkach, subskrypcje z Wydatków
/// i lista, gdzie zgłosić zgon (zmyślone dane).
/// </summary>
public class RedFolderMovableTests
{
    [Fact]
    public async Task Movables_are_in_the_red_folder_on_their_own_as_valuables_and_vehicles()
    {
        using var host = new TestHost(); // dziś 15.10.2025
        var jan = await host.RegisterAsync("jan");
        var netWorth = host.Get<NetWorthService>();
        var ring = await netWorth.SaveMovableAsync(jan.Id, null, new MovableInput("Pierścionek z brylantem", MovableKind.Jewelry, PurchaseDate: new DateOnly(2020, 5, 1),
            PurchasePrice: 9_500m, OwnValue: 12_000m, OwnValueDate: new DateOnly(2025, 9, 1), Location: "Skrytka w banku", Notes: "Wycena jubilera"));
        var car = await netWorth.SaveMovableAsync(jan.Id, null, new MovableInput("Samochód rodzinny", MovableKind.Vehicle, PurchasePrice: 60_000m,
            Location: "Garaż, dowód rejestracyjny w szufladzie", Registration: "WPI 12345", Vin: "VIN0000000000001", Insurer: "Ubezpieczenia Przykład",
            PolicyNumber: "P-1", InsuranceEnd: new DateOnly(2026, 3, 1), InspectionDue: new DateOnly(2025, 12, 1), Workshop: "Warsztat Przykład, 500 000 000"));

        // Wizyta właściciela w teczce zakłada wpisy ruchomości z wartością.
        var report = await host.RedFolder.BuildReportAsync(jan.Id, jan.Id);
        var valuable = Assert.Single(report.Entries[RedFolderCategory.Valuables]);
        Assert.Equal((ring.Id, "Pierścionek z brylantem", 12_000m, "PLN", (string?)null), (valuable.MovableId, valuable.Title, valuable.Amount, valuable.Currency, valuable.Identifier));
        var facts = valuable.FactList.ToDictionary(f => f.Label, f => f.Value);
        Assert.Equal(("Biżuteria", "Skrytka w banku", "01.05.2020, 9 500,00 zł", "wycena właściciela z 01.09.2025", "Wycena jubilera"),
            (facts["Rodzaj"], facts["Gdzie jest"], facts["Zakup"].Replace(' ', ' '), facts["Wartość we wpisie"], facts["Notatki z Majątku"]));
        var vehicle = Assert.Single(report.Entries[RedFolderCategory.Vehicle]);
        Assert.Equal((car.Id, (string?)null, 60_000m), (vehicle.MovableId, vehicle.Identifier, vehicle.Amount));
        facts = vehicle.FactList.ToDictionary(f => f.Label, f => f.Value);
        Assert.Equal(("WPI 12345", "VIN0000000000001", "Ubezpieczenia Przykład, polisa P-1, do 01.03.2026", "do 01.12.2025", "Warsztat Przykład, 500 000 000"),
            (facts["Numer rejestracyjny"], facts["VIN"], facts["Ubezpieczenie"], facts["Badanie techniczne"], facts["Warsztat"]));
        Assert.False(facts.ContainsKey("Rodzaj")); // sekcja „Pojazdy” mówi to sama
        Assert.True(vehicle.IsSynced);
        // Pojazd dokłada do listy „Gdzie zgłosić zgon” ubezpieczyciela i wydział komunikacji.
        Assert.Contains(report.Notices, n => n.Where == "Ubezpieczyciel pojazdu i wydział komunikacji");
        Assert.Contains("Ubezpieczenia Przykład", report.Notices.Single(n => n.Where == "Ubezpieczyciele").What, StringComparison.Ordinal);

        // Właściciel dopisuje w teczce informacje; nazwy, kategorii i kwoty formularz teczki nie zmienia.
        await host.RedFolder.SaveAsync(jan.Id, new RedFolderEntry
        {
            Id = valuable.Id, Category = RedFolderCategory.Other, Title = "Inna nazwa", Amount = 1m, MovableId = ring.Id, Notes = "Certyfikat w segregatorze",
        });
        var stored = (await host.RedFolder.GetEntriesAsync(jan.Id, jan.Id)).Single(e => e.MovableId == ring.Id);
        Assert.Equal((RedFolderCategory.Valuables, "Pierścionek z brylantem", 12_000m, "Certyfikat w segregatorze"), (stored.Category, stored.Title, stored.Amount, stored.Notes));

        // Zmiana w Majątku przechodzi do teczki przy odświeżeniu, dopisek zostaje; wpisu ruchomości nie usuwa się z teczki.
        await netWorth.SaveMovableAsync(jan.Id, ring.Id, new MovableInput("Pierścionek zaręczynowy", MovableKind.Jewelry, PurchasePrice: 9_500m, OwnValue: 13_000m));
        await host.RedFolder.RefreshLinkedEntriesAsync(jan.Id);
        stored = (await host.RedFolder.GetEntriesAsync(jan.Id, jan.Id)).Single(e => e.MovableId == ring.Id);
        Assert.Equal(("Pierścionek zaręczynowy", 13_000m, "Certyfikat w segregatorze"), (stored.Title, stored.Amount, stored.Notes));
        await Assert.ThrowsAsync<DomainException>(() => host.RedFolder.DeleteAsync(jan.Id, stored.Id));

        // Ruchomość usunięta z Majątku znika z teczki.
        await netWorth.DeleteMovableAsync(jan.Id, car.Id);
        await host.RedFolder.RefreshLinkedEntriesAsync(jan.Id);
        Assert.DoesNotContain(await host.RedFolder.GetEntriesAsync(jan.Id, jan.Id), e => e.MovableId == car.Id);
    }

    [Fact]
    public async Task New_metal_quote_changes_the_amount_in_the_red_folder_but_not_the_entry_stamp()
    {
        using var host = new TestHost(); // dziś 15.10.2025
        var jan = await host.RegisterAsync("jan");
        await host.Get<FxService>().RefreshCurrentTableAsync(); // dolar po 4,00 zł
        host.Quotes.Set("GC=F", 2_500m, "USD", type: "FUTURE", exchange: "CMX");
        var netWorth = host.Get<NetWorthService>();
        var marketData = host.Get<MarketDataService>();
        var coins = await netWorth.SaveMovableAsync(jan.Id, null, new MovableInput("Krugerrand 1 oz", MovableKind.Gold, 4, 1m, MetalWeightUnit.TroyOunce));
        await marketData.RefreshQuotesAsync();
        await host.RedFolder.RefreshLinkedEntriesAsync(jan.Id);
        var entry = (await host.RedFolder.GetEntriesAsync(jan.Id, jan.Id)).Single(e => e.MovableId == coins.Id);
        Assert.Equal(40_000m, entry.Amount);

        // Nowe notowanie godzinę później: kwota idzie za kursem, a chwila wpisu (od niej zależy ponowne przygotowanie PDF dla bliskich) zostaje.
        host.Time.Advance(TimeSpan.FromHours(1));
        host.Quotes.Set("GC=F", 2_600m, "USD", type: "FUTURE", exchange: "CMX");
        await marketData.RefreshQuotesAsync();
        await host.RedFolder.RefreshLinkedEntriesAsync(jan.Id);
        var after = (await host.RedFolder.GetEntriesAsync(jan.Id, jan.Id)).Single(e => e.MovableId == coins.Id);
        Assert.Equal((41_600m, entry.UpdatedAtUtc), (after.Amount, after.UpdatedAtUtc));

        // Zmiana ruchomości w Majątku (piąta moneta) zmienia też chwilę wpisu.
        await netWorth.SaveMovableAsync(jan.Id, coins.Id, new MovableInput("Krugerrand 1 oz", MovableKind.Gold, 5, 1m, MetalWeightUnit.TroyOunce));
        await host.RedFolder.RefreshLinkedEntriesAsync(jan.Id);
        after = (await host.RedFolder.GetEntriesAsync(jan.Id, jan.Id)).Single(e => e.MovableId == coins.Id);
        Assert.Equal(52_000m, after.Amount);
        Assert.True(after.UpdatedAtUtc > entry.UpdatedAtUtc);
    }

    [Fact]
    public async Task Account_beneficiaries_recurring_charges_and_notices_are_in_the_report()
    {
        using var host = new TestHost(); // dziś 15.10.2025
        var jan = await host.RegisterAsync("jan");
        var ike = await host.CreateAccountAsync(jan.Id, "IKE");
        await host.DepositAsync(jan.Id, ike, 1_000m, new DateTime(2025, 2, 1));
        await host.Accounts.UpdateAsync(jan.Id, ike.Id, new AccountInput { Name = "IKE", Broker = BrokerKind.Xtb, Beneficiaries = "  Żona 50%, syn 50%  " });
        await Assert.ThrowsAsync<DomainException>(() =>
            host.Accounts.UpdateAsync(jan.Id, ike.Id, new AccountInput { Name = "IKE", Broker = BrokerKind.Xtb, Beneficiaries = new string('x', 1001) }));

        // Abonament co miesiąc z konta osobistego; zakupy w różnych kwotach to nie subskrypcja.
        var account = await host.Bank.SaveAccountAsync(jan.Id, null, new BankAccountInput("Osobiste", BankKind.Other, "PLN", null));
        for (var date = new DateOnly(2025, 3, 5); date <= TestHost.Today; date = date.AddMonths(1))
        {
            await host.Bank.SaveManualTransactionAsync(jan.Id, null, new ManualBankTransactionInput(account.Id, date, -49.99m, BankTransactionKind.Expense, "Serwis filmowy - abonament"));
            await host.Bank.SaveManualTransactionAsync(jan.Id, null, new ManualBankTransactionInput(account.Id, date.AddDays(2), -(100m + date.Month * 17m), BankTransactionKind.Expense, "Sklep"));
        }

        var report = await host.RedFolder.BuildReportAsync(jan.Id, jan.Id);

        Assert.Equal("Żona 50%, syn 50%", report.Accounts.Single(a => a.Name == "IKE").Beneficiaries);
        var charge = Assert.Single(report.RecurringCharges);
        Assert.Equal(("Serwis filmowy - abonament", "Osobiste", "co miesiąc", 49.99m, 49.99m, new DateOnly(2025, 10, 5)),
            (charge.Name, charge.Account, charge.Cadence, charge.LastAmount, charge.MonthlyPln, charge.LastDate));
        Assert.Contains("lista z Wydatków", report.Notices.Single(n => n.Where == "Subskrypcje i stałe obciążenia").What, StringComparison.Ordinal);
        Assert.Equal("Notariusz - gdy zmarły prowadził firmę", report.Notices[^1].Where);

        // PDF dla bliskich: lista „Gdzie zgłosić zgon”, osoby uprawnione przy rachunku i subskrypcje z kwotą w złotych.
        var pdf = string.Join("\n", PdfText.Pages(host.Get<IRedFolderPdfRenderer>().Render(report))).Replace('\u00a0', ' ');
        Assert.Contains("Gdzie zgłosić zgon", pdf, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Osoby uprawnione na wypadek śmierci: Żona 50%, syn 50%", pdf, StringComparison.Ordinal);
        Assert.Contains("Subskrypcje i stałe obciążenia", pdf, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("05.10.2025, 49,99 zł", pdf, StringComparison.Ordinal);

        Assert.Contains("Razem miesięcznie", pdf, StringComparison.Ordinal);
        Assert.DoesNotContain("w walucie obcej)", pdf, StringComparison.Ordinal);

        // Obciążenie w walucie obcej bez kwoty w złotych nie wchodzi do sumy - wiersz sumy mówi, ilu pozycji nie obejmuje (strona i PDF).
        var mixed = report with
        {
            RecurringCharges = [.. report.RecurringCharges, new RedFolderRecurringCharge("Serwis muzyczny", "Walutowe", "co miesiąc", 9.99m, "EUR", new DateOnly(2025, 10, 1), null)],
        };
        Assert.Equal((49.99m, "Razem miesięcznie", 49.99m, "Razem miesięcznie (bez 1 pozycji w walucie obcej)"),
            (report.RecurringMonthlyPln, report.RecurringTotalLabel, mixed.RecurringMonthlyPln, mixed.RecurringTotalLabel));
        var mixedPdf = string.Join(" ", PdfText.Pages(host.Get<IRedFolderPdfRenderer>().Render(mixed))).Replace('\u00a0', ' ').ReplaceLineEndings(" ");
        Assert.Contains("pozycji w walucie obcej)", mixedPdf, StringComparison.Ordinal);
        Assert.Null((report with { RecurringCharges = [mixed.RecurringCharges[^1]] }).RecurringMonthlyPln);

        // Oglądający udostępnioną teczkę nie widzi wydatków właściciela.
        var ola = await host.RegisterAsync("ola");
        await host.Shares.ShareAsync(jan.Id, "ola", includeRedFolder: true);
        var shared = await host.RedFolder.BuildReportAsync(ola.Id, jan.Id);
        Assert.Empty(shared.RecurringCharges);
        Assert.DoesNotContain("lista z Wydatków", shared.Notices.Single(n => n.Where == "Subskrypcje i stałe obciążenia").What, StringComparison.Ordinal);
    }
}
