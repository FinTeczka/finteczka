using FinTeczka.Domain.Budget;

namespace FinTeczka.Domain.Tests;

/// <summary>Subskrypcje i stałe obciążenia wykryte w operacjach kont - lista dla bliskich w czerwonej teczce (zmyślone operacje).</summary>
public class RecurringChargesTests
{
    private static readonly Guid Main = Guid.NewGuid();
    private static readonly Guid Card = Guid.NewGuid();
    private static readonly DateOnly Today = new(2026, 9, 15);

    private static BankTransaction Charge(string date, decimal amount, string? counterparty, string description, Guid? account = null,
        string currency = "PLN", decimal? pln = null, BankTransactionKind kind = BankTransactionKind.Expense) => new()
    {
        BankAccountId = account ?? Main, Date = DateOnly.Parse(date), Amount = -amount, Currency = currency,
        AmountPln = currency == "PLN" ? -amount : -pln, Description = description, Counterparty = counterparty, Kind = kind,
    };

    /// <summary>Obciążenia w tym samym dniu kolejnych miesięcy, od <paramref name="from"/> do <paramref name="to"/>.</summary>
    private static IEnumerable<BankTransaction> Monthly(string from, string to, decimal amount, string? counterparty, string description, Guid? account = null)
    {
        for (var date = DateOnly.Parse(from); date <= DateOnly.Parse(to); date = date.AddMonths(1))
        {
            // Opis z numerem karty i datą - zmienia się co miesiąc, ale odbiorca jest ten sam.
            yield return Charge(date.ToString("yyyy-MM-dd"), amount, counterparty, $"{description} 4567 {date:dd.MM}", account);
        }
    }

    [Fact]
    public void Monthly_quarterly_and_yearly_charges_that_last_until_today_are_found()
    {
        var operations = new List<BankTransaction>();
        operations.AddRange(Monthly("2026-01-05", "2026-09-05", 43m, "NETFLIX.COM", "Płatność kartą"));
        // Podwyżka w lipcu: liczą się obciążenia w nowej cenie.
        operations.AddRange(Monthly("2026-02-10", "2026-06-10", 23.99m, "Spotify", "Płatność kartą"));
        operations.AddRange(Monthly("2026-07-10", "2026-09-10", 26.99m, "Spotify", "Płatność kartą"));
        // Dwie usługi jednego operatora to dwie pozycje.
        operations.AddRange(Monthly("2026-03-20", "2026-08-20", 80m, "Orange Polska", "Internet światłowód"));
        operations.AddRange(Monthly("2026-03-20", "2026-08-20", 50m, "Orange Polska", "Abonament telefon"));
        // Dwie usługi z jednym opisem w wyciągu (rozliczenie przez sklep z aplikacjami) w różnych kwotach - też dwie pozycje.
        operations.AddRange(Monthly("2026-02-03", "2026-09-03", 12.99m, "APPLE.COM/BILL", "Płatność kartą"));
        operations.AddRange(Monthly("2026-02-15", "2026-08-15", 19.99m, "APPLE.COM/BILL", "Płatność kartą"));
        // Co kwartał (odpady) i co rok (ubezpieczenie) - kwota na miesiąc dzielona przez rytm.
        operations.AddRange(new[] { "2025-12-15", "2026-03-16", "2026-06-15", "2026-09-14" }.Select(d => Charge(d, 300m, "Gmina Przykładowo", "Opłata za odpady")));
        operations.Add(Charge("2025-09-10", 1_280m, "Ubezpieczenia Przykład", "Polisa OC i AC"));
        operations.Add(Charge("2026-09-08", 1_320m, "Ubezpieczenia Przykład", "Polisa OC i AC"));
        // Roczna opłata odnowiona przed 10 miesiącami - poprzednia jest sprzed prawie dwóch lat, a usługa nadal trwa.
        operations.Add(Charge("2024-11-20", 240m, "Program antywirusowy", "Licencja roczna"));
        operations.Add(Charge("2025-11-19", 240m, "Program antywirusowy", "Licencja roczna"));
        // Opłata banku z kategorią nadaną w Wydatkach - słowo o bankomacie w opisie nie robi z niej wypłaty gotówki.
        operations.AddRange(Monthly("2026-03-28", "2026-08-28", 5m, "Bank Przykład", "Opłata za pakiet wypłat z bankomatów").Select(o => { o.CategoryKey = "other.bankfees"; return o; }));
        // Subskrypcja w euro na innym koncie - na miesiąc w złotych z kwoty w złotych.
        operations.AddRange(new[] { "2026-06-01", "2026-07-01", "2026-08-01", "2026-09-01" }.Select(d => Charge(d, 10m, null, "GITHUB.COM subscription", Card, "EUR", 42.5m)));

        var charges = RecurringChargeDetector.Detect(operations, Today).ToDictionary(c => c.Name);

        Assert.Equal(11, charges.Count);
        Assert.Contains(charges.Keys, k => k.StartsWith("Bank Przykład - Opłata za pakiet", StringComparison.Ordinal));
        Assert.Equal([12.99m, 19.99m], charges.Values.Where(c => c.Name.StartsWith("APPLE.COM/BILL", StringComparison.Ordinal)).Select(c => c.LastAmount).Order());
        var netflix = charges.Single(c => c.Key.StartsWith("NETFLIX.COM", StringComparison.Ordinal)).Value;
        Assert.Equal((ChargeCadence.Monthly, 43m, 43m, 9, new DateOnly(2026, 9, 5), Main), (netflix.Cadence, netflix.LastAmount, netflix.MonthlyPln, netflix.Count, netflix.LastDate, netflix.BankAccountId));
        Assert.Equal("NETFLIX.COM - Płatność kartą 4567 05.09", netflix.Name); // nazwa z ostatniej operacji
        var spotify = charges.Single(c => c.Key.StartsWith("Spotify", StringComparison.Ordinal)).Value;
        Assert.Equal((26.99m, 3), (spotify.LastAmount, spotify.Count));
        Assert.Equal(2, charges.Keys.Count(k => k.StartsWith("Orange Polska", StringComparison.Ordinal)));
        var waste = charges["Gmina Przykładowo - Opłata za odpady"];
        Assert.Equal((ChargeCadence.Quarterly, 100m), (waste.Cadence, waste.MonthlyPln));
        var policy = charges["Ubezpieczenia Przykład - Polisa OC i AC"];
        Assert.Equal((ChargeCadence.Yearly, 1_320m, 110m), (policy.Cadence, policy.LastAmount, policy.MonthlyPln));
        Assert.Equal((ChargeCadence.Yearly, 20m), (charges["Program antywirusowy - Licencja roczna"].Cadence, charges["Program antywirusowy - Licencja roczna"].MonthlyPln));
        var github = charges["GITHUB.COM subscription"];
        Assert.Equal((Card, "EUR", 10m, 42.5m), (github.BankAccountId, github.Currency, github.LastAmount, github.MonthlyPln));

        // Kolejność: od największej kwoty na miesiąc.
        Assert.Equal(policy.Name, RecurringChargeDetector.Detect(operations, Today)[0].Name);
        Assert.Equal("co kwartał", ChargeCadence.Quarterly.DisplayName());
    }

    [Fact]
    public void Shopping_ended_subscriptions_transfers_and_income_are_not_recurring_charges()
    {
        var operations = new List<BankTransaction>();
        // Zakupy w tym samym sklepie co kilka dni i w różnych kwotach.
        decimal[] amounts = [87.12m, 143.5m, 52.3m, 210m, 99.99m, 61.4m, 175.25m, 33.8m, 120m, 64.1m];
        operations.AddRange(amounts.Select((a, i) => Charge(Today.AddDays(-4 * i).ToString("yyyy-MM-dd"), a, "Sklep Spożywczy", "Zakup przy użyciu karty")));
        // Siłownia wypowiedziana w maju - ostatnie obciążenie dawno temu.
        operations.AddRange(Monthly("2026-01-10", "2026-05-10", 129m, "Klub Fitness", "Karnet"));
        // Stałe przelewy na własne konto i stałe wpływy to nie obciążenia do wypowiedzenia.
        operations.AddRange(Monthly("2026-01-02", "2026-09-02", 1_000m, "Jan Przykładowy", "Na oszczędności").Select(o => { o.Kind = BankTransactionKind.Transfer; return o; }));
        operations.AddRange(Monthly("2026-01-02", "2026-09-02", 100m, "Najemca", "Czynsz").Select(o => { o.Kind = BankTransactionKind.Income; o.Amount = -o.Amount; return o; }));
        // Jedno obciążenie to jeszcze nie rytm.
        operations.Add(Charge("2026-09-01", 59m, "Serwis Filmowy", "Pierwszy miesiąc"));
        // Raty kredytu (są w zobowiązaniach), podatki i wypłaty gotówki co miesiąc to nie usługi do wypowiedzenia.
        operations.AddRange(Monthly("2026-01-05", "2026-09-05", 2_180m, "Bank Przykład", "Rata kredytu").Select(o => { o.CategoryKey = "other.loans"; return o; }));
        operations.AddRange(Monthly("2026-01-20", "2026-08-20", 233.75m, "Urząd Skarbowy", "Ryczałt od najmu").Select(o => { o.CategoryKey = "other.taxes"; return o; }));
        operations.AddRange(Monthly("2026-01-01", "2026-09-01", 500m, "Bankomat", "Wypłata gotówki").Select(o => { o.CategoryKey = "other.cash"; return o; }));
        // Wypłata z bankomatu bez kategorii - rozpoznana po opisie, jak w budżecie.
        operations.AddRange(Monthly("2026-01-12", "2026-09-12", 300m, "Euronet", "Wypłata w bankomacie"));
        // Licencja roczna bez odnowienia - ostatnia opłata ponad rok i dwa tygodnie temu.
        operations.Add(Charge("2024-08-20", 240m, "Program antywirusowy", "Licencja roczna"));
        operations.Add(Charge("2025-08-10", 240m, "Program antywirusowy", "Licencja roczna"));

        Assert.Empty(RecurringChargeDetector.Detect(operations, Today));
    }

    [Fact]
    public void Shopping_in_changing_amounts_is_not_a_quarterly_or_yearly_charge()
    {
        var operations = new List<BankTransaction>();
        // Zakupy i paliwo raz w miesiącu, co miesiąc w innej kwocie: zbliżona kwota wraca co trzy miesiące, ale odbiorca pobiera w tym czasie
        // także inne podobne kwoty - to zakupy, a nie usługa co kwartał.
        for (var m = 13; m >= 0; m--)
        {
            var month = new DateOnly(Today.Year, Today.Month, 1).AddMonths(-m);
            var jitter = m * 37 % 11;
            operations.Add(Charge(month.AddDays(2).ToString("yyyy-MM-dd"), 415m + jitter * 9m, "Sklep Spożywczy", "Zakupy spożywcze"));
            operations.Add(Charge(month.AddDays(5).ToString("yyyy-MM-dd"), 265m + jitter * 6m, "Stacja Paliw", "Tankowanie paliwa"));
        }

        // Dwa zakupy w zbliżonej kwocie w odstępie roku, a między nimi inne w podobnych kwotach - nie opłata roczna.
        operations.Add(Charge("2025-09-01", 205m, "Market Budowlany", "Zakup przy użyciu karty"));
        operations.Add(Charge("2026-01-10", 190m, "Market Budowlany", "Zakup przy użyciu karty"));
        operations.Add(Charge("2026-04-18", 232m, "Market Budowlany", "Zakup przy użyciu karty"));
        operations.Add(Charge("2026-08-28", 210m, "Market Budowlany", "Zakup przy użyciu karty"));
        operations.Add(Charge("2026-09-10", 61.4m, "Market Budowlany", "Zakup przy użyciu karty"));
        // Zakupy rok po roku w zupełnie innych kwotach - nie opłata roczna po zmianie ceny.
        operations.Add(Charge("2025-09-01", 1_290m, "Sklep Komputerowy", "Zamówienie"));
        operations.Add(Charge("2026-08-30", 349m, "Sklep Komputerowy", "Zamówienie"));
        // Ta sama kwota co dwa tygodnie - bez stałego dnia miesiąca to nie dwie usługi miesięczne.
        operations.AddRange(Enumerable.Range(0, 20).Select(i => Charge(Today.AddDays(-14 * i).ToString("yyyy-MM-dd"), 200m, "Stacja Benzynowa", "Paliwo")));

        Assert.Empty(RecurringChargeDetector.Detect(operations, Today));
    }

    [Fact]
    public void A_price_change_keeps_the_charge_on_the_list()
    {
        var operations = new List<BankTransaction>();
        operations.AddRange(Monthly("2026-01-05", "2026-07-05", 43m, "NETFLIX.COM", "Płatność kartą"));
        operations.AddRange(Monthly("2026-08-05", "2026-09-05", 49m, "NETFLIX.COM", "Płatność kartą"));
        // Polisa z inną składką co rok (o 9%).
        operations.Add(Charge("2025-09-10", 1_280m, "Ubezpieczenia Przykład", "Polisa OC i AC"));
        operations.Add(Charge("2026-09-08", 1_400m, "Ubezpieczenia Przykład", "Polisa OC i AC"));
        // Dwie podwyżki w krótkim czasie: po drugiej usługa nie znika z listy do trzeciego obciążenia w najnowszej cenie.
        operations.AddRange(Monthly("2025-12-12", "2026-05-12", 60m, "Operator Telewizji", "Abonament"));
        operations.AddRange(Monthly("2026-06-12", "2026-07-12", 66m, "Operator Telewizji", "Abonament"));
        operations.AddRange(Monthly("2026-08-12", "2026-09-12", 72m, "Operator Telewizji", "Abonament"));
        // Opłata kwartalna po podwyżce.
        operations.AddRange(new[] { "2025-09-15", "2025-12-15", "2026-03-16" }.Select(d => Charge(d, 300m, "Gmina Przykładowo", "Opłata za odpady")));
        operations.Add(Charge("2026-06-15", 345m, "Gmina Przykładowo", "Opłata za odpady"));

        // Trzy dni po pierwszym obciążeniu w nowej cenie kolejne w starej nie jest jeszcze spóźnione: usługa zostaje w starej cenie
        // (pojedynczy zakup u tego samego odbiorcy nie zmienia kwoty usługi).
        var early = RecurringChargeDetector.Detect(operations, new DateOnly(2026, 8, 8)).Single(c => c.Name.StartsWith("NETFLIX.COM", StringComparison.Ordinal));
        Assert.Equal((ChargeCadence.Monthly, 43m, new DateOnly(2026, 7, 5)), (early.Cadence, early.LastAmount, early.LastDate));

        // Dwa tygodnie później: obciążenie w starej cenie nie przyszło - usługa trwa w nowej, z jednym obciążeniem w nowej cenie.
        var changed = RecurringChargeDetector.Detect(operations, new DateOnly(2026, 8, 20)).Single(c => c.Name.StartsWith("NETFLIX.COM", StringComparison.Ordinal));
        Assert.Equal((ChargeCadence.Monthly, 49m, 49m, 8, new DateOnly(2026, 8, 5)), (changed.Cadence, changed.LastAmount, changed.MonthlyPln, changed.Count, changed.LastDate));

        // Po drugim obciążeniu w nowej cenie (za mało na własny rytm) - nadal jedna pozycja.
        var charges = RecurringChargeDetector.Detect(operations, Today);
        Assert.Equal(4, charges.Count);
        var tv = charges.Single(c => c.Name.StartsWith("Operator Telewizji", StringComparison.Ordinal));
        Assert.Equal((ChargeCadence.Monthly, 72m, 10, new DateOnly(2026, 9, 12)), (tv.Cadence, tv.LastAmount, tv.Count, tv.LastDate));
        var netflix = charges.Single(c => c.Name.StartsWith("NETFLIX.COM", StringComparison.Ordinal));
        Assert.Equal((ChargeCadence.Monthly, 49m, 9, new DateOnly(2026, 9, 5)), (netflix.Cadence, netflix.LastAmount, netflix.Count, netflix.LastDate));
        var policy = charges.Single(c => c.Name.StartsWith("Ubezpieczenia", StringComparison.Ordinal));
        Assert.Equal((ChargeCadence.Yearly, 1_400m, 116.67m), (policy.Cadence, policy.LastAmount, policy.MonthlyPln));
        var waste = charges.Single(c => c.Name.StartsWith("Gmina", StringComparison.Ordinal));
        Assert.Equal((ChargeCadence.Quarterly, 345m, 115m, 4), (waste.Cadence, waste.LastAmount, waste.MonthlyPln, waste.Count));
    }

    [Fact]
    public void Services_at_the_same_price_under_one_description_are_separate_charges()
    {
        var operations = new List<BankTransaction>();
        // Dwa abonamenty po 23,99 zł: jeden pobierany 5., drugi 20. dnia miesiąca.
        operations.AddRange(Monthly("2026-02-05", "2026-09-05", 23.99m, "Spotify", "Płatność kartą"));
        operations.AddRange(Monthly("2026-02-20", "2026-08-20", 23.99m, "Spotify", "Płatność kartą"));
        // Dwa pakiety w tej samej cenie pobierane tego samego dnia.
        operations.AddRange(Monthly("2026-03-10", "2026-09-10", 30m, "Operator Komórkowy", "Abonament"));
        operations.AddRange(Monthly("2026-03-10", "2026-09-10", 30m, "Operator Komórkowy", "Abonament"));
        // Abonament i dwa zakupy w jego cenie w inne dni miesiąca: zakupy nie zrywają rytmu abonamentu.
        operations.AddRange(Monthly("2026-04-03", "2026-09-03", 15m, "Sklep z Aplikacjami", "Subskrypcja"));
        operations.Add(Charge("2026-06-17", 15m, "Sklep z Aplikacjami", "Subskrypcja"));
        operations.Add(Charge("2026-08-18", 15m, "Sklep z Aplikacjami", "Subskrypcja"));

        var charges = RecurringChargeDetector.Detect(operations, Today);

        Assert.Equal(5, charges.Count);
        Assert.Equal((6, new DateOnly(2026, 9, 3)), charges.Where(c => c.Name.StartsWith("Sklep z Aplikacjami", StringComparison.Ordinal)).Select(c => (c.Count, c.LastDate)).Single());
        Assert.All(charges, c => Assert.Equal(ChargeCadence.Monthly, c.Cadence));
        Assert.Equal([new DateOnly(2026, 8, 20), new DateOnly(2026, 9, 5)], charges.Where(c => c.Name.StartsWith("Spotify", StringComparison.Ordinal)).Select(c => c.LastDate).Order());
        Assert.Equal([(30m, 7), (30m, 7)], charges.Where(c => c.Name.StartsWith("Operator", StringComparison.Ordinal)).Select(c => (c.MonthlyPln ?? 0m, c.Count)));
    }
}
