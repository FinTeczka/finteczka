using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Security;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Estates;
using FinTeczka.Domain.Utilities;
using FinTeczka.Infrastructure.Persistence.EfCore;
using Microsoft.EntityFrameworkCore;

namespace FinTeczka.Application.Tests;

/// <summary>Nieruchomości (Opis.txt pkt 48): media, przeglądy, ubezpieczenia i najem - zmyślone dane. Dzień testów: 15.10.2025.</summary>
public class EstateServiceTests
{
    private static UtilityMeterInput Meter(string name, Guid? estateId = null, UtilityMedium medium = UtilityMedium.Electricity) =>
        new(name, medium, null, UtilityMeterRole.Consumption, EstateId: estateId);

    [Fact]
    public async Task Meters_from_before_estates_go_to_a_default_estate_and_later_ones_to_the_first_estate()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var power = await host.Media.SaveMeterAsync(jan.Id, null, Meter("Prąd"));
        await host.Media.SaveReadingsAsync(jan.Id, [new UtilityReadingInput(power.Id, new DateOnly(2025, 1, 1), 100m)]);

        var estate = Assert.Single(await host.Estates.GetEstatesAsync(jan.Id));
        Assert.Equal((Estate.DefaultName, EstateKind.House), (estate.Name, estate.Kind));
        Assert.Equal(power.Id, Assert.Single(await host.Media.GetMetersAsync(jan.Id, estate.Id)).Id);
        Assert.Single(await host.Media.GetReadingsAsync(jan.Id, estate.Id));

        // Licznik bez nieruchomości później (np. z dawnej kopii zapasowej) - do pierwszej nieruchomości, bez drugiej domyślnej.
        var gas = await host.Media.SaveMeterAsync(jan.Id, null, Meter("Gaz", medium: UtilityMedium.Gas));
        Assert.Null(gas.EstateId);
        Assert.Single(await host.Estates.GetEstatesAsync(jan.Id));
        Assert.Equal(2, (await host.Media.GetMetersAsync(jan.Id, estate.Id)).Count);

        var anna = await host.RegisterAsync("anna"); // bez liczników - bez nieruchomości
        Assert.Empty(await host.Estates.GetEstatesAsync(anna.Id));
    }

    [Fact]
    public async Task Estate_keeps_inspections_insurance_and_rental_with_deadlines_and_net_yield()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var flat = await host.Estates.SaveEstateAsync(jan.Id, null, new EstateInput("Mieszkanie", EstateKind.Apartment, "ul. Długa 1, Kraków", "KR1P/00000001/1",
            Area: 50m, PurchasePrice: 400_000m, EstimatedValue: 600_000m, IsRented: true));
        await Assert.ThrowsAsync<DomainException>(() => host.Estates.SaveEstateAsync(jan.Id, null, new EstateInput("mieszkanie", EstateKind.House)));
        await Assert.ThrowsAsync<DomainException>(() => host.Estates.SaveEstateAsync(jan.Id, null, new EstateInput("Dom", EstateKind.House, YearBuilt: 1200)));
        // Dom ma też powierzchnię działki, na której stoi (Opis.txt pkt 51).
        await Assert.ThrowsAsync<DomainException>(() => host.Estates.SaveEstateAsync(jan.Id, null, new EstateInput("Dom", EstateKind.House, PlotArea: -1m)));
        await Assert.ThrowsAsync<DomainException>(() => host.Estates.SaveEstateAsync(jan.Id, null, new EstateInput("Dom", EstateKind.House, PlotArea: 100_000_001m)));
        var house = await host.Estates.SaveEstateAsync(jan.Id, null, new EstateInput("Dom", EstateKind.House, Area: 148m, PlotArea: 920.5m));
        Assert.Equal((148m, 920.5m), ((await host.Estates.GetDetailsAsync(jan.Id, house.Id)).Estate.Area, (await host.Estates.GetDetailsAsync(jan.Id, house.Id)).Estate.PlotArea));
        await host.Estates.DeleteEstateAsync(jan.Id, house.Id);

        await host.Estates.SaveInspectionAsync(jan.Id, null, new InspectionInput(flat.Id, InspectionKind.Gas, new DateOnly(2024, 10, 1), 12, Performer: "Gazownik"));
        await host.Estates.SaveInspectionAsync(jan.Id, null, new InspectionInput(flat.Id, InspectionKind.Chimney, new DateOnly(2024, 11, 5), 12));
        await Assert.ThrowsAsync<DomainException>(() =>
            host.Estates.SaveInspectionAsync(jan.Id, null, new InspectionInput(flat.Id, InspectionKind.Other, new DateOnly(2025, 1, 1), 12))); // bez nazwy
        await Assert.ThrowsAsync<DomainException>(() =>
            host.Estates.SaveInspectionAsync(jan.Id, null, new InspectionInput(flat.Id, InspectionKind.Gas, new DateOnly(2025, 12, 1), 12))); // z przyszłości
        await host.Estates.SaveInsuranceAsync(jan.Id, null, new InsuranceInput(flat.Id, "TU Przykład", new DateOnly(2025, 3, 1), new DateOnly(2026, 2, 28), "POL/1", Premium: 500m));
        await Assert.ThrowsAsync<DomainException>(() =>
            host.Estates.SaveInsuranceAsync(jan.Id, null, new InsuranceInput(flat.Id, "TU", new DateOnly(2025, 3, 1), new DateOnly(2025, 2, 1))));
        await host.Estates.SaveEntryAsync(jan.Id, null, new EstateEntryInput(flat.Id, new DateOnly(2025, 9, 10), EstateEntryKind.Income, 3_000m, "czynsz"));
        await host.Estates.SaveEntryAsync(jan.Id, null, new EstateEntryInput(flat.Id, new DateOnly(2025, 9, 20), EstateEntryKind.Tax, 255m));
        await host.Estates.SaveEntryAsync(jan.Id, null, new EstateEntryInput(flat.Id, new DateOnly(2025, 5, 2), EstateEntryKind.Cost, 1_000m));
        await Assert.ThrowsAsync<DomainException>(() =>
            host.Estates.SaveEntryAsync(jan.Id, null, new EstateEntryInput(flat.Id, new DateOnly(2025, 9, 10), EstateEntryKind.Income, 0m)));

        var details = await host.Estates.GetDetailsAsync(jan.Id, flat.Id);
        Assert.Equal(("ul. Długa 1, Kraków", "KR1P/00000001/1", 50m), (details.Estate.Address, details.Estate.LandRegistryNumber, details.Estate.Area));
        // Gazowy po terminie (01.10.2025), kominiarski za 21 dni (05.11.2025).
        Assert.Equal([(InspectionKind.Gas, DeadlineState.Overdue), (InspectionKind.Chimney, DeadlineState.DueSoon)],
            details.InspectionStatuses.Select(s => (s.Last.Kind, s.State)));
        Assert.Equal((new DateOnly(2026, 2, 28), DeadlineState.Ok), (details.Coverage!.CoveredUntil!.Value, details.Coverage.State));
        Assert.Equal(1_745m, details.TrailingRental.Net);
        Assert.Equal(1_745m / 600_000m, details.RentalYield);

        var summary = Assert.Single(await host.Estates.GetSummariesAsync(jan.Id));
        // Między przeglądami wpłata ryczałtu za wrzesień (do 20.10.2025) - wyliczonego z przychodu, ręczny wpis podatku 255 zł nie liczy się drugi raz.
        Assert.Equal(["Przegląd: Instalacja gazowa", "Ryczałt od najmu za wrzesień 2025: 255 zł", "Przegląd: Kominiarski"], summary.Deadlines.Select(d => d.What));
        Assert.Equal(1_745m, summary.Rental!.Net);

        // Kolejny wykonany przegląd gazowy - termin przestaje wymagać uwagi.
        await host.Estates.SaveInspectionAsync(jan.Id, null, new InspectionInput(flat.Id, InspectionKind.Gas, new DateOnly(2025, 10, 10), 12));
        Assert.Equal(["Ryczałt od najmu za wrzesień 2025: 255 zł", "Przegląd: Kominiarski"], (await host.Estates.GetDeadlinesAsync(jan.Id)).Select(d => d.What));
    }

    [Fact]
    public async Task Estate_belongs_to_its_owner_and_deleting_it_removes_its_meters_and_records()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var anna = await host.RegisterAsync("anna");
        var house = await host.Estates.SaveEstateAsync(jan.Id, null, new EstateInput("Dom", EstateKind.House));
        var plot = await host.Estates.SaveEstateAsync(jan.Id, null, new EstateInput("Działka", EstateKind.Plot));
        var meter = await host.Media.SaveMeterAsync(jan.Id, null, Meter("Prąd", house.Id));
        var sameName = await host.Media.SaveMeterAsync(jan.Id, null, Meter("Prąd", plot.Id)); // ta sama nazwa w innej nieruchomości
        await Assert.ThrowsAsync<DomainException>(() => host.Media.SaveMeterAsync(jan.Id, null, Meter("prąd", house.Id)));
        await host.Media.SaveReadingsAsync(jan.Id, [new UtilityReadingInput(meter.Id, new DateOnly(2025, 1, 1), 10m)]);
        await host.Estates.SaveInspectionAsync(jan.Id, null, new InspectionInput(house.Id, InspectionKind.Chimney, new DateOnly(2025, 1, 1), 12));
        await host.Estates.SaveInsuranceAsync(jan.Id, null, new InsuranceInput(house.Id, "TU", new DateOnly(2025, 1, 1), new DateOnly(2025, 12, 31)));
        await host.Estates.SaveEntryAsync(jan.Id, null, new EstateEntryInput(house.Id, new DateOnly(2025, 1, 10), EstateEntryKind.Income, 100m));

        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Estates.GetDetailsAsync(anna.Id, house.Id));
        await Assert.ThrowsAsync<AccessDeniedException>(() =>
            host.Estates.SaveInspectionAsync(anna.Id, null, new InspectionInput(house.Id, InspectionKind.Gas, new DateOnly(2025, 1, 1), 12)));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Media.SaveMeterAsync(anna.Id, null, Meter("Gaz", house.Id)));
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Estates.DeleteEstateAsync(anna.Id, house.Id));

        await host.Estates.DeleteEstateAsync(jan.Id, house.Id);

        Assert.Equal([plot.Id], (await host.Estates.GetEstatesAsync(jan.Id)).Select(e => e.Id));
        Assert.Equal([sameName.Id], (await host.Media.GetMetersAsync(jan.Id)).Select(m => m.Id));
        Assert.Empty(await host.Media.GetReadingsAsync(jan.Id));
        var repository = host.Get<IEstateRepository>();
        Assert.Empty(await repository.GetInspectionsAsync(jan.Id));
        Assert.Empty(await repository.GetInsurancesAsync(jan.Id));
        Assert.Empty(await repository.GetEntriesAsync(jan.Id));
    }

    [Fact]
    public async Task Rental_counts_in_passive_income_only_in_the_owners_whole_portfolio_view()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var account = await host.CreateAccountAsync(jan.Id);
        await host.DepositAsync(jan.Id, account, 10_000m, new DateTime(2025, 9, 1));
        var flat = await host.Estates.SaveEstateAsync(jan.Id, null, new EstateInput("Mieszkanie", EstateKind.Apartment, IsRented: true));
        await host.Estates.SaveEntryAsync(jan.Id, null, new EstateEntryInput(flat.Id, new DateOnly(2025, 10, 10), EstateEntryKind.Income, 3_000m));
        await host.Estates.SaveEntryAsync(jan.Id, null, new EstateEntryInput(flat.Id, new DateOnly(2025, 10, 10), EstateEntryKind.Tax, 255m));
        var analytics = host.Get<PortfolioAnalyticsService>();

        var whole = await analytics.GetIncomeAsync(new PerformanceRequest { ViewerId = jan.Id, OwnerId = jan.Id });
        Assert.Equal((2_745m, 255m), (whole.RentNetPln, whole.TaxPln));
        Assert.Contains(whole.Sources, s => s.Name == "Najem: Mieszkanie" && s.NetPln == 2_745m);

        var oneAccount = await analytics.GetIncomeAsync(new PerformanceRequest { ViewerId = jan.Id, OwnerId = jan.Id, AccountIds = [account.Id] });
        Assert.Equal(0m, oneAccount.RentNetPln);
        Assert.DoesNotContain(oneAccount.Sources, s => s.Name.StartsWith("Najem", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Demo_account_gets_sample_estates_once_and_stays_read_only()
    {
        using var host = new TestHost();
        var demo = await host.RegisterAsync("pokaz");
        await host.Get<IUserRepository>().PatchAsync(demo.Id, u => u.IsDemo = true);

        var estates = await host.Estates.GetEstatesAsync(demo.Id);

        Assert.Equal(["Dom", "Mieszkanie na wynajem"], estates.Select(e => e.Name));
        Assert.Equal(estates.Select(e => e.Id), (await host.Estates.GetEstatesAsync(demo.Id)).Select(e => e.Id)); // bez drugiego kompletu
        var summaries = await host.Estates.GetSummariesAsync(demo.Id);
        Assert.Equal(3, summaries[0].Meters);
        Assert.Contains(summaries[0].Deadlines, d => d.State == DeadlineState.Overdue); // przegląd gazowy po terminie
        Assert.Contains(summaries[0].Deadlines, d => d.What == "Koniec ubezpieczenia");
        Assert.True(summaries[1].Rental!.Net > 0);
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Estates.SaveEstateAsync(demo.Id, null, new EstateInput("Nowa", EstateKind.Other)));
    }

    [Fact]
    public async Task Estate_details_are_encrypted_with_the_media_key_including_the_default_estate()
    {
        using var host = new TestHost();
        var jan = await host.Users.RegisterAsync("jan", "Jan", TestHost.Password);
        await host.Media.SaveMeterAsync(jan.Id, null, Meter("Prąd"));
        var adopted = Assert.Single(await host.Estates.GetEstatesAsync(jan.Id)); // domyślna nieruchomość - jawna do pierwszego otwarcia kluczy

        await host.OpenKeysAsync(jan);
        var house = await host.Estates.SaveEstateAsync(jan.Id, null, new EstateInput("Dom", EstateKind.House, "ul. Tajna 1", "WA1M/00000001/1", PurchasePrice: 500_000m));
        await host.Estates.SaveInsuranceAsync(jan.Id, null, new InsuranceInput(house.Id, "TU Tajne", new DateOnly(2025, 1, 1), new DateOnly(2025, 12, 31), "POL-TAJNA"));
        await host.Estates.SaveEntryAsync(jan.Id, null, new EstateEntryInput(house.Id, new DateOnly(2025, 1, 10), EstateEntryKind.Income, 1_234.56m, "czynsz"));
        await host.Estates.SaveInspectionAsync(jan.Id, null, new InspectionInput(house.Id, InspectionKind.Gas, new DateOnly(2025, 1, 1), 12, Performer: "Pan Gazownik"));

        await using (var db = await host.Get<IDbContextFactory<FinTeczkaDbContext>>().CreateDbContextAsync())
        {
            db.RawSealing = true;
            Assert.All(await db.Estates.AsNoTracking().ToListAsync(), e =>
            {
                Assert.True(SealedValue.IsSealed(e.Sealed));
                Assert.Equal((string.Empty, null, null, null), (e.Name, e.Address, e.LandRegistryNumber, e.PurchasePrice));
            });
            var policy = await db.EstateInsurances.AsNoTracking().SingleAsync();
            Assert.Equal((string.Empty, null, true), (policy.Insurer, policy.PolicyNumber, SealedValue.IsSealed(policy.Sealed)));
            Assert.Equal((0m, null), ((await db.EstateEntries.AsNoTracking().SingleAsync()).Amount, (await db.EstateEntries.AsNoTracking().SingleAsync()).Note));
            Assert.Null((await db.EstateInspections.AsNoTracking().SingleAsync()).Performer);
        }

        var details = await host.Estates.GetDetailsAsync(jan.Id, house.Id);
        Assert.Equal(("ul. Tajna 1", 500_000m), (details.Estate.Address, details.Estate.PurchasePrice!.Value));
        Assert.Equal(1_234.56m, Assert.Single(details.Entries).Amount);
        Assert.Equal(Estate.DefaultName, (await host.Estates.GetDetailsAsync(jan.Id, adopted.Id)).Estate.Name);
    }

    [Fact]
    public async Task Rental_flat_tax_is_calculated_from_income_with_payment_deadlines_unless_the_owner_enters_tax_by_hand()
    {
        using var host = new TestHost(); // dziś 15.10.2025
        var jan = await host.RegisterAsync("jan");
        var flat = await host.Estates.SaveEstateAsync(jan.Id, null, new EstateInput("Mieszkanie", EstateKind.Apartment, EstimatedValue: 600_000m, IsRented: true));
        var garage = await host.Estates.SaveEstateAsync(jan.Id, null, new EstateInput("Garaż", EstateKind.Garage, IsRented: true));
        foreach (var month in new[] { 8, 9, 10 })
        {
            await host.Estates.SaveEntryAsync(jan.Id, null, new EstateEntryInput(flat.Id, new DateOnly(2025, month, 10), EstateEntryKind.Income, 3_000m));
        }

        await host.Estates.SaveEntryAsync(jan.Id, null, new EstateEntryInput(garage.Id, new DateOnly(2025, 9, 12), EstateEntryKind.Income, 400m));
        await host.Estates.SaveEntryAsync(jan.Id, null, new EstateEntryInput(flat.Id, new DateOnly(2025, 9, 20), EstateEntryKind.Tax, 999m, "wpis ręczny"));

        // Ryczałt z przychodów obu nieruchomości: wrzesień 3 400 zł → 289 zł (255 zł mieszkania i 34 zł garażu); ręczny wpis podatku pominięty.
        var details = await host.Estates.GetDetailsAsync(jan.Id, flat.Id);
        Assert.Equal((9_000m, 765m, 8_235m), (details.TrailingRental.Income, details.TrailingRental.Tax, details.TrailingRental.Net));
        Assert.Equal(34m, (await host.Estates.GetDetailsAsync(jan.Id, garage.Id)).TrailingRental.Tax);
        Assert.Single(details.Entries, e => e.Kind == EstateEntryKind.Tax); // na liście wpisów zostaje - jak zapisano
        var tax = details.RentalTax;
        Assert.Equal((2025, 9_400m, 799m, 100_000m), (tax.Year, tax.Income, tax.Tax, tax.Limit));
        Assert.Equal([("2025-08", 255m), ("2025-09", 289m), ("2025-10", 255m)], tax.Periods.Select(p => (p.Key, p.Tax)));
        Assert.Equal(new DateOnly(2026, 4, 30), tax.ReturnDeadline);

        // Terminy wpłat wśród terminów nieruchomości: sierpień po terminie (20.09 to sobota - 22.09), wrzesień do 20.10; październik jeszcze trwa.
        var deadlines = await host.Estates.GetDeadlinesAsync(jan.Id);
        Assert.Equal(
            [
                ("Ryczałt od najmu za sierpień 2025: 255 zł", new DateOnly(2025, 9, 22), DeadlineState.Overdue),
                ("Ryczałt od najmu za wrzesień 2025: 289 zł", new DateOnly(2025, 10, 20), DeadlineState.DueSoon),
            ], deadlines.Select(d => (d.What, d.Date, d.State)));
        Assert.All(deadlines, d => Assert.Equal("Mieszkanie", d.EstateName));

        await host.Estates.SetRentalTaxPaidAsync(jan.Id, "2025-08", true);
        Assert.Equal(new DateOnly(2025, 10, 20), Assert.Single(await host.Estates.GetDeadlinesAsync(jan.Id)).Date);
        await host.Estates.SetRentalTaxPaidAsync(jan.Id, "2025-08", false);
        Assert.Equal(2, (await host.Estates.GetDeadlinesAsync(jan.Id)).Count);

        // Wpłaty kwartalne: III kwartał 6 400 zł → 544 zł do 20.10; oznaczenia okresów zostają przy zmianie ustawień.
        await host.Estates.SetRentalTaxPaidAsync(jan.Id, "2025-Q3", true);
        await host.Estates.SaveRentalTaxSettingsAsync(jan.Id, automatic: true, spousesJointLimit: true, quarterly: true, remind: true);
        var quarterly = await host.Estates.GetRentalTaxAsync(jan.Id);
        Assert.Equal([("2025-Q3", 544m), ("2025-Q4", 255m)], quarterly.Periods.Select(p => (p.Key, p.Tax)));
        Assert.Equal((200_000m, true), (quarterly.Limit, quarterly.Settings.Paid.Contains("2025-Q3")));
        Assert.Empty(await host.Estates.GetDeadlinesAsync(jan.Id));

        // Podatek z wpisów ręcznych: liczy się wpis 999 zł, bez wyliczenia i terminów.
        await host.Estates.SaveRentalTaxSettingsAsync(jan.Id, automatic: false, spousesJointLimit: false, quarterly: false, remind: true);
        Assert.Equal(999m, (await host.Estates.GetDetailsAsync(jan.Id, flat.Id)).TrailingRental.Tax);
        Assert.Empty(await host.Estates.GetDeadlinesAsync(jan.Id));

        // Każdy ma swoje ustawienia; konto demonstracyjne ich nie zmienia.
        var anna = await host.RegisterAsync("anna");
        Assert.True((await host.Estates.GetRentalTaxAsync(anna.Id)).Settings.Automatic);
        await host.Get<IUserRepository>().PatchAsync(anna.Id, u => u.IsDemo = true);
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Estates.SetRentalTaxPaidAsync(anna.Id, "2025-09", true));
    }

    [Fact]
    public async Task Rental_tax_of_a_co_owner_is_calculated_from_the_saved_income_share()
    {
        using var host = new TestHost(); // dziś 15.10.2025
        var jan = await host.RegisterAsync("jan");
        var flat = await host.Estates.SaveEstateAsync(jan.Id, null, new EstateInput("Mieszkanie", EstateKind.Apartment, IsRented: true));
        await host.Estates.SaveEntryAsync(jan.Id, null, new EstateEntryInput(flat.Id, new DateOnly(2025, 9, 10), EstateEntryKind.Income, 4_000m));

        await host.Estates.SetRentalIncomeShareAsync(jan.Id, flat.Id, 50m);

        // Połowa z 4 000 zł → 2 000 zł × 8,5% = 170 zł; udział zapisany w ustawieniach (zaszyfrowanych kluczem użytkownika).
        var tax = await host.Estates.GetRentalTaxAsync(jan.Id);
        Assert.Equal((2_000m, 170m), (tax.Income, tax.Tax));
        Assert.Equal(50m, tax.Settings.IncomeShares[flat.Id]);
        await host.Estates.SetRentalIncomeShareAsync(jan.Id, flat.Id, 100m); // 100% - bez wpisu
        Assert.Empty((await host.Estates.GetRentalTaxAsync(jan.Id)).Settings.IncomeShares);

        // Oświadczenie małżonków przy współwłasności z osobą trzecią: łączny udział małżonków osobno od udziału bez oświadczenia.
        await host.Estates.SetRentalIncomeShareAsync(jan.Id, flat.Id, 40m);
        await host.Estates.SaveRentalTaxSettingsAsync(jan.Id, automatic: true, spousesJointLimit: true, quarterly: false, remind: true);
        Assert.Equal(4_000m, (await host.Estates.GetRentalTaxAsync(jan.Id)).Income); // udział 40% nie dotyczy oświadczenia - domyślnie 100%
        await host.Estates.SetRentalIncomeShareAsync(jan.Id, flat.Id, 50m, spouses: true);
        tax = await host.Estates.GetRentalTaxAsync(jan.Id);
        Assert.Equal((2_000m, 50m, 40m), (tax.Income, tax.Settings.SpousesIncomeShares[flat.Id], tax.Settings.IncomeShares[flat.Id]));

        await Assert.ThrowsAsync<DomainException>(() => host.Estates.SetRentalIncomeShareAsync(jan.Id, flat.Id, 0m));
        var anna = await host.RegisterAsync("anna");
        await Assert.ThrowsAsync<AccessDeniedException>(() => host.Estates.SetRentalIncomeShareAsync(anna.Id, flat.Id, 50m)); // cudza nieruchomość
    }
}
