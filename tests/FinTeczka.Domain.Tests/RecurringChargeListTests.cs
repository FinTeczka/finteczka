using FinTeczka.Domain.Budget;

namespace FinTeczka.Domain.Tests;

/// <summary>Lista stałych obciążeń użytkownika na tle operacji kont (Wydatki → Stałe obciążenia; zmyślone operacje).</summary>
public class RecurringChargeListTests
{
    private static readonly Guid Main = Guid.NewGuid();
    private static readonly Dictionary<string, decimal> Rates = new(StringComparer.OrdinalIgnoreCase) { ["PLN"] = 1m, ["EUR"] = 4.25m };

    private static BankTransaction Charge(DateOnly date, decimal amount, string counterparty, string description = "Płatność kartą") => new()
    {
        BankAccountId = Main, Date = date, Amount = -amount, Currency = "PLN", AmountPln = -amount, Description = description, Counterparty = counterparty,
        Kind = BankTransactionKind.Expense,
    };

    private static IEnumerable<BankTransaction> Monthly(string from, string to, decimal amount, string counterparty, string description = "Płatność kartą")
    {
        // Kolejne miesiące od dnia początku - obciążenie z 31. dnia wraca na 31. po krótszym miesiącu.
        var start = DateOnly.Parse(from);
        for (var i = 0; start.AddMonths(i) <= DateOnly.Parse(to); i++)
        {
            yield return Charge(start.AddMonths(i), amount, counterparty, description);
        }
    }

    /// <summary>Pozycja listy z wykrytego obciążenia - tak dopisuje ją „Wykryj stałe obciążenia”.</summary>
    private static RecurringChargeItem Item(RecurringCharge charge, string? name = null) => new()
    {
        Id = Guid.NewGuid(), Name = name ?? charge.Name, Source = RecurringChargeSource.Detected, BankAccountId = charge.BankAccountId, Currency = charge.Currency,
        Cadence = charge.Cadence, PayeeKey = charge.PayeeKey, Amount = charge.LastAmount, LastDate = charge.LastDate,
    };

    private static RecurringChargeBook Book(params RecurringChargeItem[] items) => new() { Items = [.. items] };

    [Fact]
    public void Detected_items_keep_their_series_after_a_price_change_also_with_two_services_of_one_payee()
    {
        // Dwie usługi rozliczane pod jednym opisem w wyciągu: tańsza 3. dnia miesiąca, droższa 15.
        var operations = new List<BankTransaction>();
        operations.AddRange(Monthly("2026-01-03", "2026-06-03", 12.99m, "APPLE.COM/BILL"));
        operations.AddRange(Monthly("2026-01-15", "2026-06-15", 19.99m, "APPLE.COM/BILL"));
        var detected = RecurringChargeDetector.Detect(operations, new DateOnly(2026, 6, 20));
        var cloud = Item(detected.Single(c => c.LastAmount == 12.99m), "Chmura na zdjęcia") with { Note = "Najpierw pobrać zdjęcia" };
        var music = Item(detected.Single(c => c.LastAmount == 19.99m), "Muzyka");

        // Od lipca tańsza usługa kosztuje więcej - pozycja zostaje ta sama, z nazwą i notatką użytkownika.
        operations.AddRange(Monthly("2026-07-03", "2026-09-03", 14.99m, "APPLE.COM/BILL"));
        operations.AddRange(Monthly("2026-07-15", "2026-09-15", 19.99m, "APPLE.COM/BILL"));
        var resolution = RecurringChargeList.Resolve(Book(cloud, music), operations, new DateOnly(2026, 9, 20), Rates);

        Assert.Empty(resolution.NewDetected);
        var states = resolution.Items.ToDictionary(s => s.Item.Name);
        Assert.Equal((14.99m, new DateOnly(2026, 9, 3), new DateOnly(2026, 10, 3), 14.99m, true, ChargeCadence.Monthly),
            (states["Chmura na zdjęcia"].Amount, states["Chmura na zdjęcia"].LastDate, states["Chmura na zdjęcia"].NextDate, states["Chmura na zdjęcia"].MonthlyPln,
                states["Chmura na zdjęcia"].IsActive, states["Chmura na zdjęcia"].Cadence));
        Assert.Equal("Najpierw pobrać zdjęcia", states["Chmura na zdjęcia"].Item.Note);
        Assert.Equal((19.99m, new DateOnly(2026, 9, 15), true), (states["Muzyka"].Amount, states["Muzyka"].LastDate, states["Muzyka"].IsActive));

        // Dwie usługi w tej samej cenie: pozycje dzielą się ciągami po dniu miesiąca, a nie obie biorą ten sam.
        var same = new List<BankTransaction>();
        same.AddRange(Monthly("2026-01-03", "2026-09-03", 30m, "Operator Przykład"));
        same.AddRange(Monthly("2026-01-17", "2026-09-17", 30m, "Operator Przykład"));
        var both = RecurringChargeDetector.Detect(same, new DateOnly(2026, 9, 20));
        Assert.Equal(2, both.Count);
        var early = Item(both.Single(c => c.LastDate.Day == 3), "Telefon syna");
        var late = Item(both.Single(c => c.LastDate.Day == 17), "Telefon córki");
        var pair = RecurringChargeList.Resolve(Book(late, early), same, new DateOnly(2026, 9, 20), Rates);
        Assert.Empty(pair.NewDetected);
        Assert.Equal([("Telefon córki", 17), ("Telefon syna", 3)], pair.Items.Select(s => (s.Item.Name, s.LastDate!.Value.Day)));
    }

    [Fact]
    public void Detected_item_without_charges_stays_on_the_list_as_inactive_and_new_detections_skip_dismissed_ones()
    {
        var operations = new List<BankTransaction>();
        operations.AddRange(Monthly("2025-11-05", "2026-04-05", 43m, "Serwis filmowy"));
        var film = Item(RecurringChargeDetector.Detect(operations, new DateOnly(2026, 4, 10)).Single());
        // Serwis wypowiedziany w kwietniu; od czerwca nowy abonament i drugi, który użytkownik usunął z listy.
        operations.AddRange(Monthly("2026-06-08", "2026-09-08", 25m, "Siłownia"));
        operations.AddRange(Monthly("2026-06-12", "2026-09-12", 60m, "Sklep osiedlowy", "Zakupy na zeszyt"));
        var shop = RecurringChargeDetector.Detect(operations, new DateOnly(2026, 9, 15)).Single(c => c.LastAmount == 60m);
        var book = Book(film) with { Dismissed = [new DismissedCharge(shop.BankAccountId, "pln", shop.PayeeKey, shop.Cadence, shop.Name, shop.LastAmount, shop.LastDate)] };

        var resolution = RecurringChargeList.Resolve(book, operations, new DateOnly(2026, 9, 15), Rates);

        var state = Assert.Single(resolution.Items);
        Assert.Equal((false, 43m, new DateOnly(2026, 4, 5), null, null, "Program nie widzi już tego obciążenia w operacjach kont."),
            (state.IsActive, state.Amount, state.LastDate, state.NextDate, state.MonthlyPln, state.Status));
        Assert.Empty(RecurringChargeList.Occurrences(state, new DateOnly(2026, 9, 1), new DateOnly(2027, 9, 1)));
        Assert.Equal(["Siłownia - Płatność kartą"], resolution.NewDetected.Select(c => c.Name));
        Assert.Equal(60m, Assert.Single(resolution.Hidden)!.LastAmount);
    }

    [Fact]
    public void Dismissed_entry_hides_one_service_of_the_payee_and_leaves_the_others_to_detection()
    {
        // Trzy subskrypcje pod jednym opisem w wyciągu; użytkownik usunął z listy tę za 9,99 zł, na liście jest ta za 29,99 zł.
        var operations = new List<BankTransaction>();
        operations.AddRange(Monthly("2026-01-03", "2026-09-03", 9.99m, "APPLE.COM/BILL"));
        operations.AddRange(Monthly("2026-01-15", "2026-09-15", 29.99m, "APPLE.COM/BILL"));
        operations.AddRange(Monthly("2026-06-20", "2026-09-20", 4.99m, "APPLE.COM/BILL"));
        var today = new DateOnly(2026, 9, 22);
        var detected = RecurringChargeDetector.Detect(operations, today);
        Assert.Equal(3, detected.Count);
        var cheap = detected.Single(c => c.LastAmount == 9.99m);
        var book = Book(Item(detected.Single(c => c.LastAmount == 29.99m), "Muzyka")) with
        {
            Dismissed = [new DismissedCharge(Main, "PLN", cheap.PayeeKey, cheap.Cadence, "Gra", 9.99m, new DateOnly(2026, 5, 3))],
        };

        var resolution = RecurringChargeList.Resolve(book, operations, today, Rates);

        // Nowa usługa tego samego odbiorcy w tym samym rytmie nie jest usunięta razem z tamtą.
        Assert.Equal([4.99m], resolution.NewDetected.Select(c => c.LastAmount));
        Assert.Equal(9.99m, Assert.Single(resolution.Hidden)!.LastAmount);
        Assert.True(resolution.Items.Single().IsActive);

        // Wpis nie zabiera ciągu pozycji z listy, nawet gdy kwotą pasuje do niego lepiej: usługa z listy podrożała do ceny usuniętej, a usunięta się skończyła.
        var raised = Monthly("2026-01-15", "2026-06-15", 8m, "Operator Przykład").Concat(Monthly("2026-07-15", "2026-09-15", 11m, "Operator Przykład")).ToList();
        var phone = RecurringChargeDetector.Detect(raised, today).Single();
        var kept = Book(Item(phone, "Telefon") with { Amount = 8m, LastDate = new DateOnly(2026, 6, 15) }) with
        {
            Dismissed = [new DismissedCharge(Main, "PLN", phone.PayeeKey, phone.Cadence, "Dodatkowy numer", 11m, new DateOnly(2026, 3, 2))],
        };
        var afterRise = RecurringChargeList.Resolve(kept, raised, today, Rates);
        Assert.Equal((true, 11m), (afterRise.Items.Single().IsActive, afterRise.Items.Single().Amount));
        Assert.Null(Assert.Single(afterRise.Hidden));
        Assert.Empty(afterRise.NewDetected);

        // Dwie usługi w tej samej cenie, jedna usunięta: wpis ukrywa tę ze swojego dnia miesiąca, druga zostaje do wykrycia.
        var same = new List<BankTransaction>();
        same.AddRange(Monthly("2026-01-03", "2026-09-03", 30m, "Operator Przykład"));
        same.AddRange(Monthly("2026-01-17", "2026-09-17", 30m, "Operator Przykład"));
        var late = RecurringChargeDetector.Detect(same, today).Single(c => c.LastDate.Day == 17);
        var oneGone = new RecurringChargeBook { Dismissed = [new DismissedCharge(Main, "PLN", late.PayeeKey, late.Cadence, "Telefon córki", 30m, new DateOnly(2026, 4, 17))] };
        var half = RecurringChargeList.Resolve(oneGone, same, today, Rates);
        Assert.Equal(3, Assert.Single(half.NewDetected).LastDate.Day);
        Assert.Equal(17, Assert.Single(half.Hidden)!.LastDate.Day);

        // Rytm wpisu się liczy: opłata roczna tego odbiorcy w zbliżonej kwocie nie jest usuniętą usługą miesięczną.
        var yearly = new[] { Charge(new DateOnly(2025, 9, 10), 32m, "Operator Przykład"), Charge(new DateOnly(2026, 9, 10), 33m, "Operator Przykład") };
        var withYearly = RecurringChargeList.Resolve(oneGone with { Dismissed = [.. oneGone.Dismissed, oneGone.Dismissed[0] with { LastDate = new DateOnly(2026, 4, 3) }] },
            [.. same, .. yearly], today, Rates);
        Assert.Equal([ChargeCadence.Yearly], withYearly.NewDetected.Select(c => c.Cadence));
        Assert.Equal([17, 3], withYearly.Hidden.Select(h => h!.LastDate.Day));
    }

    [Fact]
    public void Linked_item_takes_every_charge_of_the_payee_and_spreads_the_last_year_over_its_months()
    {
        // Rachunek za prąd w zmiennej kwocie - wykrywanie go nie znajduje, powiązanie z odbiorcą tak.
        decimal[] amounts = [310m, 420m, 280m, 150m, 240m, 390m, 205m, 330m, 180m, 450m, 260m, 385m];
        var operations = amounts.Select((amount, i) => Charge(new DateOnly(2025, 10, 12).AddMonths(i), amount, "Sprzedawca Prądu", "Faktura za energię")).ToList();
        // Rozliczenie wody co dwa miesiące.
        operations.AddRange(new[] { "2026-04-16", "2026-06-16", "2026-08-17" }.Select((d, i) => Charge(DateOnly.Parse(d), 120m + i * 12m, "Wodociągi", "Woda i ścieki")));
        var today = new DateOnly(2026, 9, 20);
        Assert.Empty(RecurringChargeDetector.Detect(operations, today));
        var payees = RecurringChargeDetector.Payees(operations, today);
        Assert.Equal(["Sprzedawca Prądu - Faktura za energię", "Wodociągi - Woda i ścieki"], payees.Select(p => p.Name));
        Assert.Equal((12, new DateOnly(2026, 9, 12), 385m), (payees[0].Count, payees[0].LastDate, payees[0].LastAmount));

        RecurringChargeItem Linked(ChargePayee payee, string name, ChargeCadence cadence) => new()
        {
            Id = Guid.NewGuid(), Name = name, Source = RecurringChargeSource.Linked, BankAccountId = payee.BankAccountId, Currency = payee.Currency, Cadence = cadence,
            PayeeKey = payee.PayeeKey,
        };
        var book = Book(Linked(payees[0], "Prąd", ChargeCadence.Monthly), Linked(payees[1], "Woda", ChargeCadence.EveryTwoMonths));

        var resolution = RecurringChargeList.Resolve(book, operations, today, Rates);

        var power = resolution.Items[0];
        Assert.Equal((385m, new DateOnly(2026, 9, 12), new DateOnly(2026, 10, 12), 300m, true, 12),
            (power.Amount, power.LastDate, power.NextDate, power.MonthlyPln, power.IsActive, power.Count));
        var water = resolution.Items[1];
        // Trzy rozliczenia co dwa miesiące, razem 396 zł za sześć miesięcy, to 66 zł na miesiąc.
        Assert.Equal((144m, new DateOnly(2026, 10, 17), 66m, true), (water.Amount, water.NextDate, water.MonthlyPln, water.IsActive));
        Assert.Equal([new DateOnly(2026, 10, 17), new DateOnly(2026, 12, 17)], RecurringChargeList.Occurrences(water, today, new DateOnly(2026, 12, 31)));

        // Po odstępie rytmu i półtora miesiąca bez obciążenia pozycja przestaje się liczyć, ale zostaje na liście z powodem.
        var later = RecurringChargeList.Resolve(book, operations, new DateOnly(2026, 12, 5), Rates).Items;
        Assert.Equal((false, "Brak obciążeń od 12.09.2026.", null), (later[0].IsActive, later[0].Status, later[0].MonthlyPln));
        Assert.True(later[1].IsActive); // rytm co dwa miesiące czeka dłużej
        var muchLater = RecurringChargeList.Resolve(book, operations, new DateOnly(2026, 12, 10), Rates).Items[1];
        Assert.Equal((false, 144m, new DateOnly(2026, 8, 17), "Brak obciążeń od 17.08.2026."), (muchLater.IsActive, muchLater.Amount, muchLater.LastDate, muchLater.Status));

        // Dopłata po rozliczeniu rocznym między rachunkami co dwa miesiące wchodzi do sumy: 6 x 300 zł i 600 zł dopłaty to 2400 zł na rok,
        // czyli 200 zł miesięcznie - a nie średni rachunek podzielony przez rytm.
        var gas = new[] { "2025-10-08", "2025-12-08", "2026-02-09", "2026-04-08", "2026-06-08", "2026-08-10" }
            .Select(d => Charge(DateOnly.Parse(d), 300m, "Gazownia", "Faktura za gaz")).Append(Charge(new DateOnly(2026, 3, 20), 600m, "Gazownia", "Faktura za gaz")).ToList();
        var gasPayee = RecurringChargeDetector.Payees(gas, today).Single();
        var gasState = RecurringChargeList.Resolve(Book(Linked(gasPayee, "Gaz", ChargeCadence.EveryTwoMonths)), gas, today, Rates).Items.Single();
        Assert.Equal((300m, new DateOnly(2026, 10, 10), 200m, 7), (gasState.Amount, gasState.NextDate, gasState.MonthlyPln, gasState.Count));

        // Opłata raz w roku to jedna kwota na dwanaście miesięcy; kilka obciążeń w miesiącu (bilety) sumuje się, zamiast liczyć jedno z nich.
        var yearly = new[] { Charge(new DateOnly(2025, 3, 1), 480m, "Ubezpieczyciel", "Polisa"), Charge(new DateOnly(2026, 3, 2), 600m, "Ubezpieczyciel", "Polisa") };
        var policy = RecurringChargeList.Resolve(Book(Linked(RecurringChargeDetector.Payees(yearly, today).Single(), "Polisa", ChargeCadence.Yearly)), yearly, today, Rates).Items.Single();
        Assert.Equal((600m, 50m, new DateOnly(2027, 3, 2)), (policy.Amount, policy.MonthlyPln, policy.NextDate));
        var tickets = Monthly("2025-10-03", "2026-09-03", 20m, "Przewoźnik", "Bilet").Concat(Monthly("2025-10-17", "2026-09-17", 20m, "Przewoźnik", "Bilet")).ToList();
        var rides = RecurringChargeList.Resolve(Book(Linked(RecurringChargeDetector.Payees(tickets, today).Single(), "Bilety", ChargeCadence.Monthly)), tickets, today, Rates).Items.Single();
        Assert.Equal(40m, rides.MonthlyPln);

        // Obciążenie w walucie obcej bez kwoty w złotych liczy się jak przeciętne z pozostałych; gdy żadne jej nie ma - pozycja jest bez kwoty miesięcznie.
        var foreign = Monthly("2026-04-05", "2026-09-05", 10m, "Serwer", "Hosting").Select((c, i) => new BankTransaction
        {
            BankAccountId = c.BankAccountId, Date = c.Date, Amount = c.Amount, Currency = "EUR", AmountPln = i == 2 ? null : -42m, Description = c.Description,
            Counterparty = c.Counterparty, Kind = c.Kind,
        }).ToList();
        var hosting = Linked(RecurringChargeDetector.Payees(foreign, today).Single(), "Serwer", ChargeCadence.Monthly);
        Assert.Equal(42m, RecurringChargeList.Resolve(Book(hosting), foreign, today, Rates).Items.Single().MonthlyPln);
        var withoutPln = foreign.Select(c => new BankTransaction
        {
            BankAccountId = c.BankAccountId, Date = c.Date, Amount = c.Amount, Currency = c.Currency, Description = c.Description, Counterparty = c.Counterparty, Kind = c.Kind,
        }).ToList();
        Assert.Null(RecurringChargeList.Resolve(Book(hosting), withoutPln, today, Rates).Items.Single().MonthlyPln);

        // Odbiorca powiązany nie wraca jako nowe wykryte obciążenie, gdy jego kwoty się ustabilizują.
        var steady = operations.Concat(Monthly("2026-10-12", "2027-02-12", 385m, "Sprzedawca Prądu", "Faktura za energię")).ToList();
        Assert.Contains(RecurringChargeDetector.Detect(steady, new DateOnly(2027, 2, 15)), c => c.PayeeKey == payees[0].PayeeKey);
        Assert.Empty(RecurringChargeList.Resolve(book, steady, new DateOnly(2027, 2, 15), Rates).NewDetected);
    }

    [Fact]
    public void Manual_item_counts_from_the_entry_and_its_date_moves_by_the_cadence()
    {
        var today = new DateOnly(2026, 9, 20);
        RecurringChargeItem Manual(string name, decimal amount, string currency, ChargeCadence cadence, string next) => new()
        {
            Id = Guid.NewGuid(), Name = name, Source = RecurringChargeSource.Manual, Currency = currency, Cadence = cadence, Amount = amount, NextDate = DateOnly.Parse(next),
        };
        var book = Book(
            Manual("Prenumerata", 348m, "PLN", ChargeCadence.Yearly, "2026-11-30"),
            Manual("Serwer", 10m, "EUR", ChargeCadence.Monthly, "2026-03-31"),
            Manual("Składka", 600m, "PLN", ChargeCadence.HalfYearly, "2025-08-01"),
            Manual("Licencja", 50m, "CHF", ChargeCadence.Quarterly, "2026-10-01"));

        var items = RecurringChargeList.Resolve(book, [], today, Rates).Items;

        Assert.All(items, s => Assert.True(s.IsActive));
        Assert.Equal((new DateOnly(2026, 11, 30), 29m, null), (items[0].NextDate, items[0].MonthlyPln, items[0].LastDate));
        // Miniony termin przesuwa się o całe odstępy od zapisanego dnia - 31. dzień wraca po krótszych miesiącach.
        Assert.Equal((new DateOnly(2026, 9, 30), 42.5m), (items[1].NextDate, items[1].MonthlyPln));
        Assert.Equal((new DateOnly(2027, 2, 1), 100m), (items[2].NextDate, items[2].MonthlyPln));
        // Waluta bez kursu: pozycja jest na liście, ale bez kwoty w złotych.
        Assert.Null(items[3].MonthlyPln);

        Assert.Equal([new DateOnly(2026, 9, 30), new DateOnly(2026, 10, 31), new DateOnly(2026, 11, 30), new DateOnly(2026, 12, 31)],
            RecurringChargeList.Occurrences(items[1], today, new DateOnly(2026, 12, 31)));
        Assert.Equal([new DateOnly(2026, 11, 30), new DateOnly(2027, 11, 30)], RecurringChargeList.Occurrences(items[0], today, new DateOnly(2027, 12, 31)));
        Assert.Equal([new DateOnly(2026, 10, 1)], RecurringChargeList.Occurrences(items[3], today, new DateOnly(2026, 12, 31)));
    }

    [Fact]
    public void Calendar_dates_of_a_detected_charge_follow_its_last_charge()
    {
        var operations = Monthly("2026-01-31", "2026-08-31", 43m, "Serwis filmowy").ToList();
        var today = new DateOnly(2026, 9, 2);
        var state = RecurringChargeList.Resolve(Book(Item(RecurringChargeDetector.Detect(operations, today).Single())), operations, today, Rates).Items.Single();

        Assert.Equal(new DateOnly(2026, 8, 31), state.LastDate);
        // Kolejne terminy liczą się od ostatniego obciążenia, a nie jeden od drugiego - po wrześniu (30 dni) wraca 31. dzień.
        Assert.Equal([new DateOnly(2026, 9, 30), new DateOnly(2026, 10, 31), new DateOnly(2026, 11, 30)],
            RecurringChargeList.Occurrences(state, today, new DateOnly(2026, 12, 15)));
        Assert.Empty(RecurringChargeList.Occurrences(state, new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 30)));

        // Wyciąg sprzed kilku dni: wrześniowego obciążenia jeszcze nie ma w operacjach, ale „Następne” nie pokazuje minionego dnia -
        // kalendarz zostawia go jako termin przewidywany.
        var book = Book(state.Item);
        var late = RecurringChargeList.Resolve(book, operations, new DateOnly(2026, 10, 3), Rates).Items.Single();
        Assert.Equal((true, new DateOnly(2026, 8, 31), new DateOnly(2026, 10, 31)), (late.IsActive, late.LastDate, late.NextDate));
        Assert.Equal([new DateOnly(2026, 9, 30), new DateOnly(2026, 10, 31)],
            RecurringChargeList.Occurrences(late, new DateOnly(2026, 9, 1), new DateOnly(2026, 11, 15)));
    }

    [Theory]
    [InlineData(ChargeCadence.Monthly, 1, "co miesiąc")]
    [InlineData(ChargeCadence.EveryTwoMonths, 2, "co 2 miesiące")]
    [InlineData(ChargeCadence.Quarterly, 3, "co kwartał")]
    [InlineData(ChargeCadence.HalfYearly, 6, "co pół roku")]
    [InlineData(ChargeCadence.Yearly, 12, "co rok")]
    public void Every_cadence_has_its_months_name_and_longest_gap(ChargeCadence cadence, int months, string name)
    {
        Assert.Equal((months, name), (cadence.Months(), cadence.DisplayName()));
        Assert.InRange(cadence.MaxGapDays(), months * 31, months * 31 + 10);
    }

    [Fact]
    public void Unknown_cadence_from_a_newer_version_reads_as_monthly_instead_of_failing()
    {
        var unknown = (ChargeCadence)99;
        Assert.Equal((1, "co miesiąc", 36), (unknown.Months(), unknown.DisplayName(), unknown.MaxGapDays()));
    }
}
