using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Settings;

namespace FinTeczka.Application.Tests;

/// <summary>
/// Lista stałych obciążeń w Wydatkach: wykrywanie na żądanie, zmiana, usuwanie i dodawanie pozycji, a z listy - czerwona teczka i kalendarz
/// (zmyślone operacje; dziś 15.10.2025).
/// </summary>
public class RecurringChargeServiceTests
{
    private static async Task<BankAccount> AccountAsync(TestHost host, Guid userId, string name = "Osobiste", string currency = "PLN") =>
        await host.Bank.SaveAccountAsync(userId, null, new BankAccountInput(name, BankKind.Other, currency, null));

    /// <summary>Obciążenia w tym samym dniu kolejnych miesięcy od <paramref name="from"/> do dziś; kwoty po kolei z <paramref name="amounts"/> (jedna - stała).</summary>
    private static async Task ChargesAsync(TestHost host, Guid userId, BankAccount account, DateOnly from, string description, params decimal[] amounts)
    {
        for (var i = 0; from.AddMonths(i) <= TestHost.Today; i++)
        {
            await host.Bank.SaveManualTransactionAsync(userId, null,
                new ManualBankTransactionInput(account.Id, from.AddMonths(i), -amounts[i % amounts.Length], BankTransactionKind.Expense, description));
        }
    }

    /// <summary>Obciążenia tego samego dnia kolejnych miesięcy w podanym zakresie (włącznie).</summary>
    private static async Task ChargesAsync(TestHost host, Guid userId, BankAccount account, DateOnly from, DateOnly to, string description, decimal amount)
    {
        for (var i = 0; from.AddMonths(i) <= to; i++)
        {
            await host.Bank.SaveManualTransactionAsync(userId, null,
                new ManualBankTransactionInput(account.Id, from.AddMonths(i), -amount, BankTransactionKind.Expense, description));
        }
    }

    private static void SetToday(TestHost host, int year, int month, int day) => host.Time.SetUtcNow(new DateTimeOffset(year, month, day, 10, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task Detecting_starts_the_users_list_which_can_be_renamed_annotated_trimmed_and_restored()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var service = host.Get<RecurringChargeService>();
        var account = await AccountAsync(host, jan.Id);
        await ChargesAsync(host, jan.Id, account, new DateOnly(2025, 3, 5), "Serwis filmowy - abonament", 49.99m);
        await ChargesAsync(host, jan.Id, account, new DateOnly(2025, 4, 9), "Klub sportowy karnet", 120m);
        await ChargesAsync(host, jan.Id, account, new DateOnly(2025, 3, 7), "Sklep", 117m, 203m, 151m, 288m, 95m);

        // Dopóki użytkownik nie prowadzi listy, zakładka jest pusta z podpowiedzią, a czerwona teczka i kalendarz biorą obciążenia wykryte samoczynnie.
        var before = await service.GetAsync(jan.Id);
        Assert.Equal((false, 0, 2), (before.IsManaged, before.Items.Count, before.NewDetected));
        Assert.Equal(["Klub sportowy karnet", "Serwis filmowy - abonament"], (await service.GetEffectiveAsync(jan.Id)).Active.Select(i => i.Name));
        Assert.Equal(2, (await host.RedFolder.BuildReportAsync(jan.Id, jan.Id)).RecurringCharges.Count);

        Assert.Equal(2, await service.DetectAsync(jan.Id));
        Assert.Equal(0, await service.DetectAsync(jan.Id)); // drugi raz niczego nie powiela

        var list = await service.GetAsync(jan.Id);
        Assert.Equal((true, 0, 169.99m, 0), (list.IsManaged, list.NewDetected, list.MonthlyPln, list.WithoutPln));
        var film = list.Items.Single(i => i.Name.StartsWith("Serwis", StringComparison.Ordinal));
        Assert.Equal(("wykryte", "Osobiste", "co miesiąc", 49.99m, new DateOnly(2025, 10, 5), new DateOnly(2025, 11, 5), 49.99m, "aktywne"),
            (film.SourceName, film.Account, film.CadenceName, film.Amount, film.LastDate, film.NextDate, film.MonthlyPln, film.StatusName));

        // Pozycji wykrytej zmienia się nazwę i notatkę - rytm i kwota zostają z operacji.
        await service.SaveAsync(jan.Id, film.Id, new RecurringChargeInput("  Filmy  ", ChargeCadence.Yearly, " Wypowiedzenie w ustawieniach konta ", Amount: 1m));
        film = (await service.GetAsync(jan.Id)).Items.Single(i => i.Id == film.Id);
        Assert.Equal(("Filmy", "Wypowiedzenie w ustawieniach konta", "co miesiąc", 49.99m), (film.Name, film.Note, film.CadenceName, film.Amount));

        // Teczka dla bliskich pokazuje listę użytkownika: nazwę i notatkę, także w PDF.
        var report = await host.RedFolder.BuildReportAsync(jan.Id, jan.Id);
        Assert.Equal([("Klub sportowy karnet", null), ("Filmy", "Wypowiedzenie w ustawieniach konta")], report.RecurringCharges.Select(c => (c.Name, c.Note)));
        var pdf = string.Join(" ", PdfText.Pages(host.Get<IRedFolderPdfRenderer>().Render(report))).Replace(' ', ' ').ReplaceLineEndings(" ");
        Assert.Contains("Filmy - Wypowiedzenie w ustawieniach konta", pdf, StringComparison.Ordinal);

        // Usunięta pozycja wykryta („to nie jest stałe obciążenie”) nie wraca przy następnym wykrywaniu ani jako nowa w liczniku.
        var gym = list.Items.Single(i => i.Name.StartsWith("Klub", StringComparison.Ordinal));
        await service.DeleteAsync(jan.Id, gym.Id);
        var trimmed = await service.GetAsync(jan.Id);
        Assert.Equal((1, 0, "Klub sportowy karnet"), (trimmed.Items.Count, trimmed.NewDetected, Assert.Single(trimmed.Dismissed).Name));
        Assert.Equal(0, await service.DetectAsync(jan.Id));
        Assert.Equal(["Filmy"], (await host.RedFolder.BuildReportAsync(jan.Id, jan.Id)).RecurringCharges.Select(c => c.Name));

        // „Przywróć” oddaje ją na listę - o ile program nadal widzi obciążenie.
        Assert.True(await service.RestoreAsync(jan.Id, trimmed.Dismissed[0]));
        var restored = await service.GetAsync(jan.Id);
        Assert.Equal((2, 0), (restored.Items.Count, restored.Dismissed.Count));
        Assert.False(await service.RestoreAsync(jan.Id, trimmed.Dismissed[0])); // nie ma już czego przywracać

        // Pusta lista użytkownika to jego decyzja - teczka nie wraca wtedy do obciążeń wykrytych samoczynnie.
        foreach (var item in restored.Items)
        {
            await service.DeleteAsync(jan.Id, item.Id);
        }

        Assert.Empty((await host.RedFolder.BuildReportAsync(jan.Id, jan.Id)).RecurringCharges);
        Assert.Empty((await service.GetEffectiveAsync(jan.Id)).Items);
    }

    [Fact]
    public async Task Bills_are_linked_with_a_payee_and_services_paid_elsewhere_are_entered_by_hand()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var service = host.Get<RecurringChargeService>();
        var account = await AccountAsync(host, jan.Id);
        // Rachunek w zmiennej kwocie - wykrywanie go nie znajduje.
        await ChargesAsync(host, jan.Id, account, new DateOnly(2024, 11, 12), "Sprzedawca Prądu faktura", 310m, 420m, 280m, 150m, 240m, 390m);
        await ChargesAsync(host, jan.Id, account, new DateOnly(2025, 5, 20), "Serwis muzyczny", 23.99m);
        Assert.Equal(1, await service.DetectAsync(jan.Id));

        var payees = await service.GetPayeesAsync(jan.Id);
        Assert.Equal(["Serwis muzyczny", "Sprzedawca Prądu faktura"], payees.Select(p => p.Payee.Name).Order());
        var power = payees.Single(p => p.Payee.Name.StartsWith("Sprzedawca", StringComparison.Ordinal));
        Assert.Equal("Sprzedawca Prądu faktura · Osobiste · obciążeń: 12", power.Label);

        var linked = await service.SaveAsync(jan.Id, null,
            new RecurringChargeInput("Prąd", ChargeCadence.Monthly, "Umowa na Jana", power.Payee.BankAccountId, power.Payee.PayeeKey, Currency: power.Payee.Currency));
        Assert.Equal(RecurringChargeSource.Linked, linked.Source);
        var view = (await service.GetAsync(jan.Id)).Items.Single(i => i.Id == linked.Id);
        // Ostatnie obciążenie z 12.10.2025 (12. w kolejności: 390 zł), suma z roku: dwa razy po sześć kwot, razem 3580 zł na 12 miesięcy.
        Assert.Equal(("z operacji konta", 390m, new DateOnly(2025, 10, 12), new DateOnly(2025, 11, 12), 298.33m, true),
            (view.SourceName, view.Amount, view.LastDate, view.NextDate, view.MonthlyPln, view.IsActive));
        Assert.DoesNotContain(await service.GetPayeesAsync(jan.Id), p => p.Key == power.Key);
        await Assert.ThrowsAsync<DomainException>(() => service.SaveAsync(jan.Id, null,
            new RecurringChargeInput("Prąd drugi raz", ChargeCadence.Monthly, null, power.Payee.BankAccountId, power.Payee.PayeeKey, Currency: "PLN")));

        // Pozycji powiązanej zmienia się też rytm - kwota i dni zostają z operacji. Rytm przesuwa termin, a kwoty miesięcznie nie dzieli:
        // te same 3580 zł z roku rozkładają się na 13 miesięcy (11 między pierwszym a ostatnim rachunkiem i odstęp rytmu po ostatnim).
        await service.SaveAsync(jan.Id, linked.Id, new RecurringChargeInput("Prąd", ChargeCadence.EveryTwoMonths, "Umowa na Jana", Amount: 5m));
        view = (await service.GetAsync(jan.Id)).Items.Single(i => i.Id == linked.Id);
        Assert.Equal(("co 2 miesiące", 390m, new DateOnly(2025, 12, 12), 275.38m), (view.CadenceName, view.Amount, view.NextDate, view.MonthlyPln));

        // Powiązanie odbiorcy, którego obciążenie program już wykrył, zastępuje pozycję wykrytą - te same pieniądze nie liczą się dwa razy.
        var music = payees.Single(p => p.Payee.Name == "Serwis muzyczny");
        await service.SaveAsync(jan.Id, null, new RecurringChargeInput("Muzyka", ChargeCadence.Monthly, null, music.Payee.BankAccountId, music.Payee.PayeeKey, Currency: "PLN"));
        var list = await service.GetAsync(jan.Id);
        Assert.Equal((2, 0), (list.Items.Count, list.NewDetected));
        Assert.All(list.Items, i => Assert.Equal(RecurringChargeSource.Linked, i.Source));

        // Usługa spoza kont w programie: kwota, waluta, rytm i termin z wpisu; konto nie jest potrzebne.
        var manual = await service.SaveAsync(jan.Id, null, new RecurringChargeInput("Prenumerata", ChargeCadence.Yearly, "Karta innego banku", Amount: 348.004m,
            Currency: "pln", NextDate: new DateOnly(2026, 2, 1)));
        var manualView = (await service.GetAsync(jan.Id)).Items.Single(i => i.Id == manual.Id);
        Assert.Equal(("wpisane ręcznie", "—", 348m, "PLN", null, new DateOnly(2026, 2, 1), 29m),
            (manualView.SourceName, manualView.Account, manualView.Amount, manualView.Currency, manualView.LastDate, manualView.NextDate, manualView.MonthlyPln));
        await service.SaveAsync(jan.Id, manual.Id, new RecurringChargeInput("Prenumerata", ChargeCadence.HalfYearly, null, account.Id, Amount: 180m, Currency: "PLN",
            NextDate: new DateOnly(2025, 9, 1)));
        manualView = (await service.GetAsync(jan.Id)).Items.Single(i => i.Id == manual.Id);
        // Miniony termin przesuwa się o odstęp rytmu.
        Assert.Equal(("Osobiste", 180m, new DateOnly(2026, 3, 1), 30m, null), (manualView.Account, manualView.Amount, manualView.NextDate, manualView.MonthlyPln, manualView.Note));

        // Braki i błędy wpisu.
        RecurringChargeInput Valid() => new("Usługa", ChargeCadence.Monthly, null, Amount: 10m, Currency: "PLN", NextDate: new DateOnly(2025, 11, 1));
        foreach (var wrong in new[]
                 {
                     Valid() with { Name = "  " }, Valid() with { Name = new string('x', RecurringChargeService.MaxNameLength + 1) },
                     Valid() with { Note = new string('x', RecurringChargeService.MaxNoteLength + 1) }, Valid() with { Cadence = (ChargeCadence)99 },
                     Valid() with { Amount = null }, Valid() with { Amount = 0m }, Valid() with { Currency = "XXX" }, Valid() with { NextDate = null },
                     Valid() with { NextDate = new DateOnly(2024, 10, 1) }, Valid() with { NextDate = new DateOnly(2031, 1, 1) },
                     Valid() with { BankAccountId = Guid.NewGuid() },
                 })
        {
            await Assert.ThrowsAsync<DomainException>(() => service.SaveAsync(jan.Id, null, wrong));
        }

        await Assert.ThrowsAsync<DomainException>(() => service.SaveAsync(jan.Id, Guid.NewGuid(), Valid()));
        Assert.Equal(3, (await service.GetAsync(jan.Id)).Items.Count);

        // Listy innego użytkownika nie widać i nie da się do niej nic dopisać cudzym kontem ani odbiorcą.
        var ola = await host.RegisterAsync("ola");
        Assert.Empty((await service.GetAsync(ola.Id)).Items);
        await Assert.ThrowsAsync<DomainException>(() => service.SaveAsync(ola.Id, null,
            new RecurringChargeInput("Cudzy prąd", ChargeCadence.Monthly, null, power.Payee.BankAccountId, power.Payee.PayeeKey, Currency: "PLN")));
        await Assert.ThrowsAsync<DomainException>(() => service.SaveAsync(ola.Id, manual.Id, Valid()));
    }

    [Fact]
    public async Task Ended_service_stays_on_the_list_as_inactive_and_a_deleted_account_takes_its_items()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var service = host.Get<RecurringChargeService>();
        var account = await AccountAsync(host, jan.Id);
        var card = await AccountAsync(host, jan.Id, "Karta");
        await ChargesAsync(host, jan.Id, account, new DateOnly(2025, 3, 5), "Serwis filmowy - abonament", 49.99m);
        await ChargesAsync(host, jan.Id, card, new DateOnly(2025, 4, 9), "Klub sportowy karnet", 120m);
        await ChargesAsync(host, jan.Id, card, new DateOnly(2025, 4, 11), "Gazeta cyfrowa", 19m);
        Assert.Equal(3, await service.DetectAsync(jan.Id));
        var manual = await service.SaveAsync(jan.Id, null,
            new RecurringChargeInput("Składka klubu", ChargeCadence.Quarterly, null, card.Id, Amount: 90m, Currency: "PLN", NextDate: new DateOnly(2025, 12, 1)));
        var newspaper = (await service.GetAsync(jan.Id)).Items.Single(i => i.Name == "Gazeta cyfrowa");
        await service.DeleteAsync(jan.Id, newspaper.Id);

        // Trzy miesiące bez obciążeń: pozycje wykryte zostają na liście, ale nie liczą się do sum, teczki ani kalendarza.
        host.Time.SetUtcNow(new DateTimeOffset(2026, 1, 20, 10, 0, 0, TimeSpan.Zero));
        var list = await service.GetAsync(jan.Id);
        Assert.Equal([("Składka klubu", true), ("Klub sportowy karnet", false), ("Serwis filmowy - abonament", false)], list.Items.Select(i => (i.Name, i.IsActive)));
        Assert.Equal((30m, "Program nie widzi już tego obciążenia w operacjach kont.", 49.99m, new DateOnly(2025, 10, 5)),
            (list.MonthlyPln, list.Items[2].StatusName, list.Items[2].Amount, list.Items[2].LastDate));
        Assert.Equal(["Składka klubu"], (await host.RedFolder.BuildReportAsync(jan.Id, jan.Id)).RecurringCharges.Select(c => c.Name));
        Assert.Equal([new DateOnly(2026, 3, 1), new DateOnly(2026, 6, 1)],
            (await service.GetDatesAsync(jan.Id, new DateOnly(2026, 1, 20), new DateOnly(2026, 8, 31))).Select(d => d.Date));

        // Pozycja nieaktywna po usunięciu po prostu znika - wznowiona usługa zostanie wykryta od nowa.
        await service.DeleteAsync(jan.Id, list.Items[2].Id);
        Assert.Single((await service.GetAsync(jan.Id)).Dismissed);

        // Usunięcie konta zabiera pozycje wykryte z jego operacji i wpisy „usunięte z wykrywania”; pozycja wpisana ręcznie zostaje bez konta.
        await host.Bank.DeleteAccountAsync(jan.Id, card.Id);
        var after = await service.GetAsync(jan.Id);
        Assert.Equal((true, 0), (after.IsManaged, after.Dismissed.Count));
        var left = Assert.Single(after.Items);
        Assert.Equal((manual.Id, "—", true), (left.Id, left.Account, left.IsActive));
    }

    [Fact]
    public async Task Demo_account_reads_its_list_but_cannot_change_it()
    {
        using var host = new TestHost();
        var admin = await host.RegisterAsync("admin");
        await host.Get<DemoAccountService>().SetEnabledAsync(admin.Id, true);
        var demoId = (await host.Users.GetAllAsync()).Single(u => u.IsDemo).Id;
        var service = host.Get<RecurringChargeService>();

        // Lista konta demo: wykryte abonamenty, rachunki powiązane z odbiorcą i usługa wpisana ręcznie z notatką dla bliskich.
        var list = await service.GetAsync(demoId);
        Assert.True(list.IsManaged);
        Assert.Equal([RecurringChargeSource.Detected, RecurringChargeSource.Linked, RecurringChargeSource.Manual], list.Items.Select(i => i.Source).Distinct().Order());
        Assert.All(list.Items, i => Assert.True(i.IsActive));
        Assert.Equal(["Gaz", "Prąd", "Woda i ścieki"], list.Items.Where(i => i.Source == RecurringChargeSource.Linked).Select(i => i.Name).Order());
        Assert.Equal("co 2 miesiące", list.Items.Single(i => i.Name == "Woda i ścieki").CadenceName);
        Assert.Contains(list.Items, i => i is { Currency: "EUR", Note.Length: > 0, MonthlyPln: > 0 });
        Assert.Equal(0, list.NewDetected);

        var first = list.Items[0];
        await Assert.ThrowsAsync<AccessDeniedException>(() => service.DetectAsync(demoId));
        await Assert.ThrowsAsync<AccessDeniedException>(() => service.SaveAsync(demoId, first.Id, new RecurringChargeInput("Inna nazwa", first.Cadence)));
        await Assert.ThrowsAsync<AccessDeniedException>(() => service.DeleteAsync(demoId, first.Id));
        Assert.Equal(list.Items.Select(i => i.Name), (await service.GetAsync(demoId)).Items.Select(i => i.Name));
    }

    [Fact]
    public async Task Calendar_shows_predicted_charge_dates_to_the_owner_only()
    {
        using var host = new TestHost();
        var owner = await host.RegisterAsync("ola");
        var viewer = await host.RegisterAsync("bartek");
        var service = host.Get<RecurringChargeService>();
        var agenda = host.Get<AgendaService>();
        var account = await AccountAsync(host, owner.Id, "Konto osobiste");
        await ChargesAsync(host, owner.Id, account, new DateOnly(2025, 3, 5), "Serwis filmowy - abonament", 49.99m);
        var from = TestHost.Today;
        var to = new DateOnly(2026, 1, 31);

        // Bez prowadzonej listy kalendarz bierze obciążenia wykryte samoczynnie.
        string Text(AgendaItem item) => FormattableString.Invariant($"{item.Date:yyyy-MM-dd} {item.Title} ({item.Detail}) {item.Amount} {item.Currency} {item.Href}");
        var automatic = (await agenda.GetAsync(owner.Id, owner.Id, from, to)).Where(i => i.Kind == AgendaKind.RecurringCharge).Select(Text).ToList();
        Assert.Equal(
            [
                "2025-11-05 Serwis filmowy - abonament (co miesiąc, termin przewidywany · Konto osobiste) 49.99 PLN expenses?tab=stale",
                "2025-12-05 Serwis filmowy - abonament (co miesiąc, termin przewidywany · Konto osobiste) 49.99 PLN expenses?tab=stale",
                "2026-01-05 Serwis filmowy - abonament (co miesiąc, termin przewidywany · Konto osobiste) 49.99 PLN expenses?tab=stale",
            ], automatic);

        // Z listą użytkownika: nazwa z listy i usługa wpisana ręcznie, bez konta.
        await service.DetectAsync(owner.Id);
        var film = (await service.GetAsync(owner.Id)).Items.Single();
        await service.SaveAsync(owner.Id, film.Id, new RecurringChargeInput("Filmy", film.Cadence));
        await service.SaveAsync(owner.Id, null, new RecurringChargeInput("Domena", ChargeCadence.Yearly, null, Amount: 12m, Currency: "EUR", NextDate: new DateOnly(2025, 12, 20)));
        var items = (await agenda.GetAsync(owner.Id, owner.Id, from, to)).Where(i => i.Kind == AgendaKind.RecurringCharge).Select(Text).ToList();
        Assert.Equal(4, items.Count);
        Assert.StartsWith("2025-11-05 Filmy (co miesiąc, termin przewidywany · Konto osobiste)", items[0], StringComparison.Ordinal);
        Assert.Contains("2025-12-20 Domena (co rok, termin przewidywany) 12 EUR expenses?tab=stale", items);

        // Wydatki są prywatne: oglądający udostępniony portfel nie widzi stałych obciążeń właściciela.
        await host.Shares.ShareAsync(owner.Id, "bartek", includeRedFolder: true);
        Assert.DoesNotContain(await agenda.GetAsync(viewer.Id, owner.Id, from, to), i => i.Kind == AgendaKind.RecurringCharge);
    }

    [Fact]
    public async Task First_item_added_by_hand_takes_the_detected_charges_onto_the_list()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var service = host.Get<RecurringChargeService>();
        var account = await AccountAsync(host, jan.Id);
        await ChargesAsync(host, jan.Id, account, new DateOnly(2025, 3, 5), "Serwis filmowy - abonament", 49.99m);
        await ChargesAsync(host, jan.Id, account, new DateOnly(2025, 4, 9), "Klub sportowy karnet", 120m);
        Assert.Equal(2, (await host.RedFolder.BuildReportAsync(jan.Id, jan.Id)).RecurringCharges.Count);

        // Lista nie jest jeszcze prowadzona: usługa dodana ręcznie nie może zabrać z teczki i kalendarza obciążeń, które program pokazywał sam.
        await service.SaveAsync(jan.Id, null, new RecurringChargeInput("Prenumerata", ChargeCadence.Yearly, null, Amount: 348m, Currency: "PLN", NextDate: new DateOnly(2026, 2, 1)));

        var list = await service.GetAsync(jan.Id);
        Assert.Equal((true, 0), (list.IsManaged, list.NewDetected));
        Assert.Equal(["Klub sportowy karnet", "Serwis filmowy - abonament", "Prenumerata"], list.Items.Select(i => i.Name));
        Assert.Equal(3, (await host.RedFolder.BuildReportAsync(jan.Id, jan.Id)).RecurringCharges.Count);
        Assert.Equal(3, (await service.GetDatesAsync(jan.Id, TestHost.Today, new DateOnly(2026, 2, 1))).Select(d => d.Name).Distinct().Count());

        // Lista prowadzona rośnie już tylko z woli użytkownika: usunięta pozycja nie wraca przy następnym dodaniu ręcznym.
        await service.DeleteAsync(jan.Id, list.Items[0].Id);
        await service.SaveAsync(jan.Id, null, new RecurringChargeInput("Domena", ChargeCadence.Yearly, null, Amount: 60m, Currency: "PLN", NextDate: new DateOnly(2026, 5, 1)));
        Assert.Equal(["Serwis filmowy - abonament", "Prenumerata", "Domena"], (await service.GetAsync(jan.Id)).Items.Select(i => i.Name));
    }

    [Fact]
    public async Task Linking_a_payee_replaces_its_detected_items_and_keeps_their_notes()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var service = host.Get<RecurringChargeService>();
        var account = await AccountAsync(host, jan.Id);
        await ChargesAsync(host, jan.Id, account, new DateOnly(2025, 3, 5), "Serwis filmowy - abonament", 49.99m);
        await ChargesAsync(host, jan.Id, account, new DateOnly(2025, 5, 20), "Serwis muzyczny", 23.99m);
        var payees = await service.GetPayeesAsync(jan.Id);
        var music = payees.Single(p => p.Payee.Name == "Serwis muzyczny").Payee;
        var film = payees.Single(p => p.Payee.Name.StartsWith("Serwis filmowy", StringComparison.Ordinal)).Payee;

        // Powiązanie jako pierwsza pozycja listy: obciążenie wykryte u tego odbiorcy nie liczy się drugi raz, pozostałe wykryte trafia na listę.
        await service.SaveAsync(jan.Id, null, new RecurringChargeInput("Muzyka", ChargeCadence.Monthly, null, music.BankAccountId, music.PayeeKey, Currency: music.Currency));
        var list = await service.GetAsync(jan.Id);
        Assert.Equal([("Serwis filmowy - abonament", RecurringChargeSource.Detected), ("Muzyka", RecurringChargeSource.Linked)], list.Items.Select(i => (i.Name, i.Source)));
        Assert.Equal((0, 73.98m), (list.NewDetected, list.MonthlyPln));

        // Notatka dla bliskich z pozycji wykrytej przechodzi do pozycji, która ją zastępuje - chyba że ta ma własną.
        var detected = list.Items[0];
        await service.SaveAsync(jan.Id, detected.Id, new RecurringChargeInput("Filmy", detected.Cadence, "Wypowiedzenie przez formularz na stronie"));
        var linked = await service.SaveAsync(jan.Id, null, new RecurringChargeInput("Filmy i seriale", ChargeCadence.Monthly, null, film.BankAccountId, film.PayeeKey, Currency: film.Currency));
        Assert.Equal("Wypowiedzenie przez formularz na stronie", linked.Note);
        list = await service.GetAsync(jan.Id);
        Assert.Equal(["Filmy i seriale", "Muzyka"], list.Items.Select(i => i.Name));
        Assert.Equal("Wypowiedzenie przez formularz na stronie", list.Items[0].Note);
    }

    [Fact]
    public async Task Manual_item_can_be_changed_long_after_its_first_date_and_keeps_its_billing_day()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var service = host.Get<RecurringChargeService>();
        var manual = await service.SaveAsync(jan.Id, null,
            new RecurringChargeInput("Siłownia", ChargeCadence.Monthly, null, Amount: 99m, Currency: "PLN", NextDate: new DateOnly(2025, 10, 31)));
        RecurringChargeInput Input(DateOnly? next, string? note = "Karnet na okaziciela", ChargeCadence cadence = ChargeCadence.Monthly, decimal amount = 109m) =>
            new("Siłownia", cadence, note, Amount: amount, Currency: "PLN", NextDate: next);
        async Task<RecurringChargeView> ViewAsync() => (await service.GetAsync(jan.Id)).Items.Single();

        // Ponad rok po wpisanym dniu okno pozycji pokazuje najbliższy termin (luty: 28.), a zmiana kwoty i notatki nie wymaga poprawiania daty.
        SetToday(host, 2027, 2, 10);
        var view = await ViewAsync();
        Assert.Equal(new DateOnly(2027, 2, 28), view.NextDate);
        await service.SaveAsync(jan.Id, manual.Id, Input(view.NextDate));
        view = await ViewAsync();
        Assert.Equal((109m, "Karnet na okaziciela", new DateOnly(2027, 2, 28)), (view.Amount, view.Note, view.NextDate));

        // Niezmieniony termin zostawia dzień, od którego liczą się kolejne: po lutym obciążenie wraca na 31., a nie zostaje przy 28.
        SetToday(host, 2027, 3, 5);
        Assert.Equal(new DateOnly(2027, 3, 31), (await ViewAsync()).NextDate);
        await service.SaveAsync(jan.Id, manual.Id, Input(new DateOnly(2025, 10, 31), note: null)); // zapisany dzień podany wprost też przechodzi
        Assert.Equal((null, new DateOnly(2027, 3, 31)), ((await ViewAsync()).Note, (await ViewAsync()).NextDate));

        // Termin zmieniony przez użytkownika albo zmiana rytmu liczą od podanego dnia - ten musi być w dozwolonym zakresie.
        await Assert.ThrowsAsync<DomainException>(() => service.SaveAsync(jan.Id, manual.Id, Input(new DateOnly(2025, 12, 1))));
        await Assert.ThrowsAsync<DomainException>(() => service.SaveAsync(jan.Id, manual.Id, Input(null)));
        await Assert.ThrowsAsync<DomainException>(() => service.SaveAsync(jan.Id, manual.Id, Input(new DateOnly(2025, 10, 31), cadence: ChargeCadence.Quarterly)));
        await service.SaveAsync(jan.Id, manual.Id, Input(new DateOnly(2027, 3, 31), cadence: ChargeCadence.Quarterly));
        Assert.Equal(("co kwartał", new DateOnly(2027, 3, 31)), ((await ViewAsync()).CadenceName, (await ViewAsync()).NextDate));
        await service.SaveAsync(jan.Id, manual.Id, Input(new DateOnly(2027, 4, 15), cadence: ChargeCadence.Quarterly));
        Assert.Equal([new DateOnly(2027, 4, 15), new DateOnly(2027, 7, 15)],
            (await service.GetDatesAsync(jan.Id, new DateOnly(2027, 3, 5), new DateOnly(2027, 9, 30))).Select(d => d.Date));
    }

    [Fact]
    public async Task Removing_one_service_of_a_payee_leaves_its_other_services_to_detection()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var service = host.Get<RecurringChargeService>();
        var account = await AccountAsync(host, jan.Id);
        // Dwie subskrypcje pod jednym opisem w wyciągu: tańsza 3. dnia miesiąca, droższa 15.
        await ChargesAsync(host, jan.Id, account, new DateOnly(2025, 3, 3), "Sklep z aplikacjami", 9.99m);
        await ChargesAsync(host, jan.Id, account, new DateOnly(2025, 3, 15), "Sklep z aplikacjami", 29.99m);
        Assert.Equal(2, await service.DetectAsync(jan.Id));
        var cheap = (await service.GetAsync(jan.Id)).Items.Single(i => i.Amount == 9.99m);
        await service.SaveAsync(jan.Id, cheap.Id, new RecurringChargeInput("Gra", cheap.Cadence));
        await service.DeleteAsync(jan.Id, cheap.Id);
        var dismissed = Assert.Single((await service.GetAsync(jan.Id)).Dismissed);
        Assert.Equal(("Gra", 9.99m, new DateOnly(2025, 10, 3), ChargeCadence.Monthly), (dismissed.Name, dismissed.Amount, dismissed.LastDate, dismissed.Cadence));

        // Trzecia subskrypcja tego samego odbiorcy, też co miesiąc: usunięta tamta jej nie zasłania.
        SetToday(host, 2026, 1, 22);
        await ChargesAsync(host, jan.Id, account, new DateOnly(2025, 11, 3), new DateOnly(2026, 1, 3), "Sklep z aplikacjami", 9.99m);
        await ChargesAsync(host, jan.Id, account, new DateOnly(2025, 11, 15), new DateOnly(2026, 1, 15), "Sklep z aplikacjami", 29.99m);
        await ChargesAsync(host, jan.Id, account, new DateOnly(2025, 11, 20), new DateOnly(2026, 1, 20), "Sklep z aplikacjami", 4.99m);
        var list = await service.GetAsync(jan.Id);
        Assert.Equal((1, 1, 1), (list.Items.Count, list.NewDetected, list.Dismissed.Count));
        Assert.Equal(1, await service.DetectAsync(jan.Id));
        Assert.Equal([29.99m, 4.99m], (await service.GetAsync(jan.Id)).Items.Select(i => i.Amount));
        Assert.Equal(0, await service.DetectAsync(jan.Id)); // usunięta nadal nie wraca

        // „Przywróć” oddaje tylko tę usługę, pod nazwą, którą nadał jej użytkownik.
        Assert.True(await service.RestoreAsync(jan.Id, dismissed));
        list = await service.GetAsync(jan.Id);
        Assert.Equal((3, 0, 0), (list.Items.Count, list.NewDetected, list.Dismissed.Count));
        Assert.Equal(("Gra", true, new DateOnly(2026, 1, 3)), (list.Items.Single(i => i.Amount == 9.99m).Name, list.Items.Single(i => i.Amount == 9.99m).IsActive,
            list.Items.Single(i => i.Amount == 9.99m).LastDate));
    }

    [Fact]
    public async Task Detected_item_follows_its_service_through_several_price_rises_without_any_change_of_the_list()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var service = host.Get<RecurringChargeService>();
        var account = await AccountAsync(host, jan.Id);
        await ChargesAsync(host, jan.Id, account, new DateOnly(2025, 3, 5), "Serwis filmowy - abonament", 20m);
        Assert.Equal(1, await service.DetectAsync(jan.Id));
        var film = (await service.GetAsync(jan.Id)).Items.Single();
        await service.SaveAsync(jan.Id, film.Id, new RecurringChargeInput("Filmy", film.Cadence, "Wypowiedzenie przez formularz"));
        async Task<RecurringChargeItem> StoredAsync() =>
            System.Text.Json.JsonSerializer.Deserialize<RecurringChargeBook>((await host.Get<SettingsService>().GetUserSettingAsync(jan.Id, SettingKeys.RecurringCharges))!)!.Items.Single();

        // Pierwsza podwyżka: użytkownik tylko ogląda listę (albo teczkę) - zapis sam zapamiętuje nową kwotę i dzień, bez zmiany nazwy i notatki.
        SetToday(host, 2026, 1, 15);
        await ChargesAsync(host, jan.Id, account, new DateOnly(2025, 11, 5), new DateOnly(2026, 1, 5), "Serwis filmowy - abonament", 25m);
        Assert.Equal((true, 25m), ((await service.GetAsync(jan.Id)).Items.Single().IsActive, (await service.GetAsync(jan.Id)).Items.Single().Amount));
        Assert.Equal((25m, new DateOnly(2026, 1, 5), "Filmy", "Wypowiedzenie przez formularz"),
            ((await StoredAsync()).Amount, (await StoredAsync()).LastDate, (await StoredAsync()).Name, (await StoredAsync()).Note));

        // Druga podwyżka: razem 1,55 raza od kwoty z dnia wykrycia - pozycja nadal jest tą samą usługą, a nie „nowym” obciążeniem.
        SetToday(host, 2026, 4, 15);
        await ChargesAsync(host, jan.Id, account, new DateOnly(2026, 2, 5), new DateOnly(2026, 4, 5), "Serwis filmowy - abonament", 31m);
        var report = await host.RedFolder.BuildReportAsync(jan.Id, jan.Id);
        Assert.Equal([("Filmy", "Wypowiedzenie przez formularz")], report.RecurringCharges.Select(c => (c.Name, c.Note)));
        var list = await service.GetAsync(jan.Id);
        Assert.Equal((1, 0, true, 31m), (list.Items.Count, list.NewDetected, list.Items[0].IsActive, list.Items[0].Amount));
        Assert.Equal(31m, (await StoredAsync()).Amount);
    }

    [Fact]
    public async Task Stored_list_with_gaps_or_an_unknown_cadence_is_read_and_the_list_keeps_its_size_limit()
    {
        using var host = new TestHost();
        var jan = await host.RegisterAsync("jan");
        var service = host.Get<RecurringChargeService>();
        var settings = host.Get<SettingsService>();
        var account = await AccountAsync(host, jan.Id);
        await ChargesAsync(host, jan.Id, account, new DateOnly(2024, 11, 12), "Sprzedawca Prądu faktura", 310m, 420m, 280m, 150m, 240m, 390m);
        await ChargesAsync(host, jan.Id, account, new DateOnly(2025, 3, 5), "Serwis filmowy - abonament", 49.99m);
        await ChargesAsync(host, jan.Id, account, new DateOnly(2025, 4, 9), "Klub sportowy karnet", 120m);
        var power = (await service.GetPayeesAsync(jan.Id)).Single(p => p.Payee.Name.StartsWith("Sprzedawca", StringComparison.Ordinal)).Payee;

        // Zapis z nowszej wersji albo poprawiany ręcznie: puste wpisy i teksty, lista usuniętych bez wartości, rytm, którego ta wersja nie zna.
        var json = $$"""
            {"Items":[null,{"Id":"{{Guid.NewGuid()}}","Name":null,"Source":1,"BankAccountId":"{{account.Id}}","Currency":null,"Cadence":9,
            "PayeeKey":{{System.Text.Json.JsonSerializer.Serialize(power.PayeeKey)}},"Amount":390}],"Dismissed":null}
            """;
        await settings.SetUserSettingAsync(jan.Id, SettingKeys.RecurringCharges, json);
        var list = await service.GetAsync(jan.Id);
        var item = Assert.Single(list.Items);
        Assert.Equal((true, "", "PLN", "co miesiąc", true, 390m), (list.IsManaged, item.Name, item.Currency, item.CadenceName, item.IsActive, item.Amount));
        Assert.Equal((2, 0), (list.NewDetected, list.Dismissed.Count));
        Assert.Single((await host.RedFolder.BuildReportAsync(jan.Id, jan.Id)).RecurringCharges);

        // Limit pozycji obowiązuje też wykrywanie: do pełnej listy dopisuje tyle, ile się mieści, reszta zostaje w liczniku.
        var full = new RecurringChargeBook
        {
            Items = Enumerable.Range(1, RecurringChargeService.MaxItems - 1).Select(n => new RecurringChargeItem
            {
                Id = Guid.NewGuid(), Name = $"Usługa {n}", Source = RecurringChargeSource.Manual, Cadence = ChargeCadence.Yearly, Amount = 12m, NextDate = new DateOnly(2026, 1, 1),
            }).ToList(),
        };
        await settings.SetUserSettingAsync(jan.Id, SettingKeys.RecurringCharges, System.Text.Json.JsonSerializer.Serialize(full));
        Assert.Equal(1, await service.DetectAsync(jan.Id));
        list = await service.GetAsync(jan.Id);
        Assert.Equal((RecurringChargeService.MaxItems, 1), (list.Items.Count, list.NewDetected));
        Assert.Equal(0, await service.DetectAsync(jan.Id));
        await Assert.ThrowsAsync<DomainException>(() => service.SaveAsync(jan.Id, null,
            new RecurringChargeInput("Ponad limit", ChargeCadence.Monthly, null, Amount: 10m, Currency: "PLN", NextDate: new DateOnly(2025, 11, 1))));
    }
}
