using System.Globalization;
using System.Text;
using FinTeczka.Domain.Budget;

namespace FinTeczka.Domain.Tests;

public class BudgetTests
{
    private static readonly Guid Main = Guid.NewGuid();
    private static readonly Guid Savings = Guid.NewGuid();

    private static BankTransaction Tx(Guid account, string date, decimal amount, string description, string? category = null, string? counterAccount = null) => new()
    {
        BankAccountId = account, Date = DateOnly.Parse(date), Amount = amount, AmountPln = amount, Description = description, Category = category,
        CategoryKey = category, CounterpartyAccount = counterAccount,
    };

    private static readonly Dictionary<Guid, string?> Accounts = new() { [Main] = "11 1111 1111 1111 1111 1111 1111", [Savings] = "22 2222 2222 2222 2222 2222 2222" };

    [Fact]
    public void Each_investment_flow_pairs_with_one_bank_operation_the_first_matching_in_order()
    {
        // Obie wpłaty mieszczą się w 5 dniach od pierwszego przelewu - bierze on pierwszą z listy, więc drugi przelew nie ma już wpłaty
        // w swoim oknie i zostaje wydatkiem. Wypłata w tej samej kwocie pasowałaby tylko do wpływu z banku.
        var first = Tx(Main, "2026-09-10", -1000m, "Przelew");
        var second = Tx(Main, "2026-09-15", -1000m, "Przelew");
        var all = new List<BankTransaction> { first, second };

        BankTransactionClassifier.Classify(all, Accounts, [], [new InvestmentFlow(new DateOnly(2026, 9, 14), -1000m),
            new InvestmentFlow(new DateOnly(2026, 9, 13), 1000m), new InvestmentFlow(new DateOnly(2026, 9, 9), 1000m)]);

        Assert.Equal((BankTransactionKind.Transfer, BankTransactionKind.Expense), (first.Kind, second.Kind));
    }

    [Fact]
    public void Normalized_text_is_the_same_as_after_unicode_decomposition()
    {
        // Szybka ścieżka (znaki ASCII i polskie litery) daje ten sam tekst co rozkład Unicode - reguły, kategorie i podpowiedzi porównują go dalej.
        static string Decomposed(string value)
        {
            var decomposed = value.ToLowerInvariant().Replace('ł', 'l').Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(decomposed.Length);
            foreach (var c in decomposed.Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark))
            {
                sb.Append(char.IsWhiteSpace(c) ? ' ' : c);
            }

            return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        }

        const string alphabet = "AaBbZz09 .,-%&/\t\nąćęłńóśźżĄĆĘŁŃÓŚŹŻéüÄ€–\u00A0";
        var random = new Random(38);
        for (var i = 0; i < 5000; i++)
        {
            var text = new string(Enumerable.Range(0, random.Next(0, 40)).Select(_ => alphabet[random.Next(alphabet.Length)]).ToArray());
            Assert.Equal(Decomposed(text), BankTransactionClassifier.Normalize(text));
        }

        Assert.Equal("zakup przy uzyciu karty zolta lodz", BankTransactionClassifier.Normalize("  ZAKUP PRZY  UŻYCIU\tKARTY Żółta Łódź "));
        Assert.Equal("cafe 5 €", BankTransactionClassifier.Normalize("CAFÉ  5\u00A0€"));
        Assert.Equal(string.Empty, BankTransactionClassifier.Normalize(null));
    }

    [Fact]
    public void Own_transfers_and_investments_are_not_expenses()
    {
        var shop = Tx(Main, "2026-09-02", -120m, "Biedronka");
        var salary = Tx(Main, "2026-09-10", 8000m, "Wynagrodzenie");
        var toSavings = Tx(Main, "2026-09-11", -1000m, "Na wakacje");
        var savingsIn = Tx(Savings, "2026-09-12", 1000m, "Na wakacje");
        var toBroker = Tx(Main, "2026-09-15", -2000m, "Zasilenie rachunku");
        var keyword = Tx(Main, "2026-09-16", -300m, "PRZELEW WŁASNY");
        var category = Tx(Main, "2026-09-17", -50m, "Coś", "Nieistotne - inne");
        var ownNumber = Tx(Main, "2026-09-18", -70m, "Przelew", counterAccount: "PL22222222222222222222222222");
        var selfNumber = Tx(Main, "2026-09-19", -80m, "Płatność kartą", counterAccount: "11111111111111111111111111"); // własny rachunek tej operacji
        var broker = Tx(Main, "2026-09-20", -500m, "Przelew do XTB S.A.");
        var textbook = Tx(Main, "2026-09-21", -40m, "Textbook store"); // „xtb” tylko jako fragment słowa
        var manual = Tx(Main, "2026-09-22", -999m, "PRZELEW WŁASNY");
        (manual.Kind, manual.KindSetByUser) = (BankTransactionKind.Expense, true);
        // mBank: „przelew wewnętrzny” to przelew na dowolny rachunek w mBanku - czynsz dla wynajmującego jest wydatkiem, a przelew
        // między własnymi kontami bank oznacza kategorią „Nieistotne”.
        var rent = Tx(Main, "2026-09-23", -2500m, "PRZELEW WEWNĘTRZNY WYCHODZĄCY Czynsz 10/2026", "Opłaty i odsetki");
        var ownInternal = Tx(Main, "2026-09-24", -400m, "PRZELEW WEWNĘTRZNY WYCHODZĄCY Oszczędności", "Nieistotne - inne");
        var all = new List<BankTransaction> { shop, salary, toSavings, savingsIn, toBroker, keyword, category, ownNumber, selfNumber, broker, textbook, manual, rent, ownInternal };

        BankTransactionClassifier.Classify(all, Accounts, ["99990000111122223333"], [new InvestmentFlow(new DateOnly(2026, 9, 17), 2000m)]);

        Assert.Equal(BankTransactionKind.Expense, shop.Kind);
        Assert.Equal(BankTransactionKind.Income, salary.Kind);
        Assert.All(new[] { toSavings, savingsIn, toBroker, keyword, category, ownNumber, broker, ownInternal }, t => Assert.Equal(BankTransactionKind.Transfer, t.Kind));
        Assert.Equal(BankTransactionKind.Expense, selfNumber.Kind);
        Assert.Equal(BankTransactionKind.Expense, rent.Kind);
        Assert.Equal(BankTransactionKind.Expense, textbook.Kind);
        Assert.Equal(BankTransactionKind.Expense, manual.Kind); // ustawione ręcznie - bez zmian
    }

    [Fact]
    public void Cash_entered_by_hand_pairs_with_the_cash_withdrawal_and_not_with_a_card_payment_of_the_same_amount()
    {
        var wallet = Guid.NewGuid();
        var dentist = Tx(Main, "2026-09-08", -500m, "ZAKUP PRZY UŻYCIU KARTY GABINET DENTYSTYCZNY");
        var atm = Tx(Main, "2026-09-10", -500m, "WYPŁATA Z BANKOMATU EURONET");
        // Wpłata do portfela wpisana ręcznie jako przelew własny - wcześniej parowała się z wcześniejszym wydatkiem (dentysta znikał z sum).
        var deposit = new BankTransaction
        {
            BankAccountId = wallet, Date = DateOnly.Parse("2026-09-10"), Amount = 500m, AmountPln = 500m, Description = "Gotówka z bankomatu",
            Kind = BankTransactionKind.Transfer, KindSetByUser = true, ExternalId = BankTransaction.ManualPrefix + "1",
        };

        BankTransactionClassifier.Classify([dentist, atm, deposit], Accounts, [], []);

        Assert.Equal((BankTransactionKind.Expense, BankTransactionKind.Transfer, BankTransactionKind.Transfer), (dentist.Kind, atm.Kind, deposit.Kind));
    }

    [Theory]
    [InlineData("WYPŁATA W BANKOMACIE EURONET 1234 WARSZAWA", -300, true)] // „bankomacie” to nie całe słowo „bankomat”
    [InlineData("Wypłata kartą z bankomatu", -300, true)]
    [InlineData("WYPŁATA GOTÓWKOWA W ODDZIALE", -300, true)]
    [InlineData("Wypłaty gotówki", -300, true)]
    [InlineData("WPŁATA WE WPŁATOMACIE", 300, true)] // gotówka z portfela wpłacona do banku
    [InlineData("Wpłata gotówkowa na rachunek", 300, true)]
    [InlineData("RATA KREDYTU GOTÓWKOWEGO", -300, false)] // sama „gotówka” w nazwie kredytu to nie wypłata
    public void Cash_entered_by_hand_pairs_with_the_bank_side_described_with_inflected_words(string description, int amount, bool cash)
    {
        var wallet = Guid.NewGuid();
        var bank = Tx(Main, "2026-09-10", amount, description);
        var manual = new BankTransaction
        {
            BankAccountId = wallet, Date = DateOnly.Parse("2026-09-11"), Amount = -amount, AmountPln = -amount, Description = "Gotówka",
            Kind = BankTransactionKind.Transfer, KindSetByUser = true, ExternalId = BankTransaction.ManualPrefix + "1",
        };

        BankTransactionClassifier.Classify([bank, manual], Accounts, [], []);

        // Wcześniej wypłata opisana odmienionym słowem zostawała wydatkiem obok wydatków z tej gotówki - gotówka liczyła się dwa razy.
        Assert.Equal(cash ? BankTransactionKind.Transfer : amount < 0 ? BankTransactionKind.Expense : BankTransactionKind.Income, bank.Kind);
    }

    [Fact]
    public void Top_up_of_an_own_wallet_is_an_own_transfer_on_both_sides()
    {
        var zen = Guid.NewGuid();
        var banks = new Dictionary<Guid, BankKind> { [Main] = BankKind.MBank, [Savings] = BankKind.Alior, [zen] = BankKind.Zen };
        var accounts = new Dictionary<Guid, string?>(Accounts) { [zen] = null };
        var topUp = new BankTransaction { BankAccountId = zen, Date = DateOnly.Parse("2026-09-03"), Amount = 200m, Currency = "EUR", AmountPln = 852m,
            Description = "Incoming transfer From: ZEN.COM UAB, ZEN account top-up, Card 5168****1234" };
        var card = Tx(Main, "2026-09-02", -860m, "ZAKUP PRZY UŻYCIU KARTY ZEN.COM VILNIUS");
        var fee = Tx(zen, "2026-09-05", -5m, "ZEN.COM UAB monthly plan fee"); // opłata portfela na jego koncie - wydatek
        var phone = Tx(Main, "2026-09-06", -50m, "Doładowanie telefonu PLAY");
        // „Przelew własny” tylko po jednej stronie - druga strona (ta sama kwota następnego dnia) też jest przelewem własnym.
        var own = Tx(Main, "2026-09-07", -1000m, "PRZELEW WŁASNY");
        var ownIn = Tx(Savings, "2026-09-08", 1000m, "Przelew przychodzący");
        // Zasilenie konta walutowego opisane po stronie złotowej - strona w euro (ta sama wartość w złotych, 1,2% różnicy) też jest przelewem.
        var toEuro = Tx(Main, "2026-09-12", -430m, "Zasilenie konta walutowego");
        var euroIn = new BankTransaction { BankAccountId = zen, Date = DateOnly.Parse("2026-09-13"), Amount = 100m, Currency = "EUR", AmountPln = 425m,
            Description = "Incoming transfer" };
        var all = new List<BankTransaction> { topUp, card, fee, phone, own, ownIn, toEuro, euroIn };

        BankTransactionClassifier.Classify(all, accounts, [], [], null, banks);

        Assert.All(new[] { topUp, card, own, ownIn, toEuro, euroIn }, t => Assert.Equal(BankTransactionKind.Transfer, t.Kind));
        Assert.Equal((BankTransactionKind.Expense, BankTransactionKind.Expense), (fee.Kind, phone.Kind));

        // Bez konta ZEN wśród kont płatność „ZEN.COM” jest wydatkiem - pieniądze wychodzą poza śledzone konta.
        card.Kind = BankTransactionKind.Expense;
        BankTransactionClassifier.Classify([card], Accounts, [], [], null, new Dictionary<Guid, BankKind> { [Main] = BankKind.MBank });
        Assert.Equal(BankTransactionKind.Expense, card.Kind);
    }

    [Fact]
    public void Currency_exchange_between_own_sub_accounts_is_an_own_transfer_and_the_foreign_card_payment_stays_an_expense()
    {
        // Konto wielowalutowe (np. ZEN): przewalutowanie PLN → EUR, potem płatność kartą w euro - obie strony wymiany na tym samym koncie.
        var plnOut = Tx(Main, "2026-09-02", -2560.85m, "CURRENCY EXCHANGE PLN TO EUR ORIGINAL AMOUNT PLN 2560,85 RATE 1 PLN 0,229760 EUR");
        var eurIn = new BankTransaction { BankAccountId = Main, Date = DateOnly.Parse("2026-09-02"), Amount = 588.38m, Currency = "EUR", AmountPln = 2530.03m,
            Description = "CURRENCY EXCHANGE PLN TO EUR ORIGINAL AMOUNT PLN 2560,85 RATE 1 PLN 0,229760 EUR" };
        var amazon = new BankTransaction { BankAccountId = Main, Date = DateOnly.Parse("2026-09-04"), Amount = -588.38m, Currency = "EUR", AmountPln = -2530.03m,
            Description = "CARD PAYMENT WWW.AMAZON.X LUXEMBOURG,LUX CARD:MASTERCARD 5168XXXX1234" };
        var revolut = Tx(Savings, "2026-09-05", -400m, "Exchanged to EUR");
        var kantor = Tx(Savings, "2026-09-06", 300m, "Wymiana walut - kantor mBank");
        var fee = Tx(Savings, "2026-09-07", -4.5m, "Currency exchange fee"); // opłata za wymianę - wydatek
        var all = new List<BankTransaction> { plnOut, eurIn, amazon, revolut, kantor, fee };

        BankTransactionClassifier.Classify(all, Accounts, [], []);

        Assert.All(new[] { plnOut, eurIn, revolut, kantor }, t => Assert.Equal(BankTransactionKind.Transfer, t.Kind));
        Assert.Equal((BankTransactionKind.Expense, BankTransactionKind.Expense), (amazon.Kind, fee.Kind));
    }

    [Fact]
    public void Rules_come_before_automatic_recognition_but_not_before_a_manual_kind()
    {
        const string revolut = "LT12 3250 0000 1234 5678";
        var topUp = Tx(Main, "2026-09-02", -400m, "Doładowanie", counterAccount: "LT123250000012345678");
        var cinema = Tx(Main, "2026-09-03", -60m, "KINO HELIOS");
        var toSavings = Tx(Main, "2026-09-04", -1000m, "Na wakacje", counterAccount: "22222222222222222222222222");
        var manual = Tx(Main, "2026-09-05", -50m, "Kino z dziećmi");
        (manual.Kind, manual.KindSetByUser) = (BankTransactionKind.Expense, true);
        var all = new List<BankTransaction> { topUp, cinema, toSavings, manual };
        var rules = new[]
        {
            new BankRule { Match = BankRuleMatch.CounterpartyAccount, Pattern = revolut, Action = BankRuleAction.Transfer },
            new BankRule { Match = BankRuleMatch.Text, Pattern = "kino", Action = BankRuleAction.Excluded },
            // „To nie moje konto” - wygrywa z numerem własnego rachunku (reguła rachunku przed rozpoznawaniem automatycznym).
            new BankRule { Match = BankRuleMatch.CounterpartyAccount, Pattern = "2222 2222", Action = BankRuleAction.Regular },
        };

        BankTransactionClassifier.Classify(all, Accounts, [], [], rules);

        Assert.Equal((BankTransactionKind.Transfer, BankTransactionKind.Excluded, BankTransactionKind.Expense, BankTransactionKind.Expense),
            (topUp.Kind, cinema.Kind, toSavings.Kind, manual.Kind));
        Assert.False(cinema.KindSetByUser); // reguła nie oznacza operacji jako ustawionej ręcznie - po usunięciu reguły wraca rozpoznawanie
    }

    [Fact]
    public void Covered_part_and_excluded_operations_do_not_count_as_expenses()
    {
        var dinner = Tx(Main, "2026-09-02", -300m, "Restauracja", "Jedzenie");
        dinner.CoveredAmount = 200m; // znajomi oddali gotówką swoją część
        var tickets = Tx(Main, "2026-09-03", -500m, "Bilety na koncert", "Rozrywka");
        tickets.Kind = BankTransactionKind.Excluded; // całość pokryta przez kogoś innego
        var euro = new BankTransaction { BankAccountId = Main, Date = new DateOnly(2026, 9, 4), Amount = -100m, Currency = "EUR", AmountPln = -430m, Description = "Hotel",
            CoveredAmount = 50m };
        var all = new List<BankTransaction> { dinner, tickets, euro };
        all.Where(t => t.Kind != BankTransactionKind.Excluded).ToList().ForEach(t => t.Kind = BankTransactionKind.Expense);

        var month = Assert.Single(BudgetCalculator.Monthly(all));

        Assert.Equal((100m, (decimal?)null, 215m), (BudgetCalculator.Spent(dinner)!.Value, BudgetCalculator.Spent(tickets), BudgetCalculator.Spent(euro)!.Value));
        Assert.Equal(315m, month.Expenses);
        Assert.Equal(100m, month.ExpensesByCategory["Jedzenie"]);
        Assert.False(month.ExpensesByCategory.ContainsKey("Rozrywka"));
    }

    [Fact]
    public void Expenses_are_summed_per_month_quarter_and_year_for_comparisons()
    {
        var all = new List<BankTransaction>
        {
            Tx(Main, "2025-03-10", -100m, "Prąd", "housing.electricity"),
            Tx(Main, "2025-04-02", -40m, "Biedronka", "food.groceries"),
            Tx(Main, "2026-03-05", -120m, "Prąd", "housing.electricity"),
            Tx(Main, "2026-03-20", -60m, "Lidl", "food.groceries"),
            Tx(Main, "2026-03-25", -500m, "Bilety", "recreation.culture"),
            Tx(Main, "2026-03-26", 9000m, "Wynagrodzenie"),
        };
        all.ForEach(t => t.Kind = t.Amount < 0 ? BankTransactionKind.Expense : BankTransactionKind.Income);
        all[3].CoveredAmount = 20m; // część pokryta przez innych się nie liczy
        all[4].Kind = BankTransactionKind.Excluded;

        var quarters = BudgetCalculator.ExpensesByPeriod(all, BudgetPeriod.Quarter, t => t.CategoryKey!);
        var q1 = new PeriodKey(BudgetPeriod.Quarter, 2026, 1);
        Assert.Equal(new Dictionary<string, decimal> { ["housing.electricity"] = 120m, ["food.groceries"] = 40m }, quarters[q1]);
        Assert.Equal(100m, quarters[q1.YearBefore]["housing.electricity"]);
        Assert.Equal((new PeriodKey(BudgetPeriod.Quarter, 2025, 4), "I kw. 2026", new DateOnly(2026, 3, 31)), (q1.Previous, q1.Label, q1.End));

        var years = BudgetCalculator.ExpensesByPeriod(all, BudgetPeriod.Year, t => "razem", t => t.CategoryKey != "food.groceries");
        Assert.Equal((100m, 120m), (years[new PeriodKey(BudgetPeriod.Year, 2025, 0)]["razem"], years[new PeriodKey(BudgetPeriod.Year, 2026, 0)]["razem"]));
        var march = PeriodKey.Of(BudgetPeriod.Month, new DateOnly(2026, 3, 31));
        Assert.Equal(("03.2026", new PeriodKey(BudgetPeriod.Month, 2026, 2), new PeriodKey(BudgetPeriod.Month, 2025, 12)),
            (march.Label, march.Previous, PeriodKey.Of(BudgetPeriod.Month, new DateOnly(2026, 1, 1)).Previous));
    }

    [Fact]
    public void Monthly_and_yearly_averages_count_only_months_with_operations()
    {
        var all = new List<BankTransaction>
        {
            Tx(Main, "2025-11-03", -1000m, "Czynsz", "Opłaty"),
            Tx(Main, "2025-11-20", -500m, "Sklep", "Żywność"),
            Tx(Main, "2025-12-05", -2000m, "Prezenty", "Żywność"),
            Tx(Main, "2025-12-10", 7000m, "Wynagrodzenie"),
            Tx(Main, "2026-01-07", -3000m, "Wakacje"),
            Tx(Savings, "2026-01-08", -9000m, "Przelew własny"),
        };
        all[3].Kind = BankTransactionKind.Income;
        all[5].Kind = BankTransactionKind.Transfer;
        all.ForEach(t => t.Kind = t.Amount < 0 && t.Kind != BankTransactionKind.Transfer ? BankTransactionKind.Expense : t.Kind);

        var months = BudgetCalculator.Monthly(all);

        Assert.Equal([(2025, 11, 1500m), (2025, 12, 2000m), (2026, 1, 3000m)], months.Select(m => (m.Year, m.Month, m.Expenses)));
        Assert.Equal(new Dictionary<string, decimal> { ["Opłaty"] = 1000m, ["Żywność"] = 500m }, months[0].ExpensesByCategory);
        Assert.Equal(BudgetCategories.None, months[2].ExpensesByCategory.Keys.Single());
        var y2025 = BudgetCalculator.Yearly(months).Single(y => y.Year == 2025);
        Assert.Equal((2, 1750m, 3500m), (y2025.Months, y2025.AverageExpenses, y2025.AverageIncome));
        // Ostatnie 12 pełnych miesięcy przed lutym 2026: listopad-styczeń.
        var last = BudgetCalculator.LastTwelveMonths(months, new DateOnly(2026, 2, 15))!;
        Assert.Equal((3, 2166.67m, 2026), (last.Months, last.AverageExpenses, last.Year));
        Assert.Null(BudgetCalculator.LastTwelveMonths(months, new DateOnly(2028, 1, 1)));

        // Gotówka sprzed lat wpisana ręcznie do portfela (przelew własny) nie dodaje miesiąca - ten sam warunek liczy miesiące w zestawieniu kategorii.
        var cash = Tx(Main, "2026-02-03", 500m, "Wypłata z bankomatu sprzed lat");
        (cash.ExternalId, cash.Kind) = ("manual:1", BankTransactionKind.Transfer);
        all.Add(cash);
        Assert.Equal(3, BudgetCalculator.Monthly(all).Count);
        Assert.Equal(3, all.Where(BudgetCalculator.MarksMonth).Select(t => (t.Date.Year, t.Date.Month)).Distinct().Count());
    }

    [Fact]
    public void Linear_trend_fits_the_least_squares_line_also_with_gaps_in_months()
    {
        // Wydatki rosną z szumem (nachylenie 900 / 10 = 90 zł na miesiąc); brak operacji w marcu (x = 3) nie przesuwa punktów.
        var trend = BudgetCalculator.LinearTrend([(1, 1000m), (2, 1150m), (4, 1250m), (5, 1400m)]);

        Assert.NotNull(trend);
        Assert.Equal([1020m, 1110m, 1290m, 1380m], trend);
        Assert.Null(BudgetCalculator.LinearTrend([(1, 500m)]));
        Assert.Null(BudgetCalculator.LinearTrend([(1, 500m), (1, 700m)]));
        Assert.Equal([600m, 600m], BudgetCalculator.LinearTrend([(2024, 600m), (2025, 600m)]));
    }
}
