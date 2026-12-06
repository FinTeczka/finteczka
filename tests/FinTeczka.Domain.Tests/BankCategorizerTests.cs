using FinTeczka.Domain.Budget;

namespace FinTeczka.Domain.Tests;

public class BankCategorizerTests
{
    private static readonly Guid Main = Guid.NewGuid();

    private static BankTransaction Tx(decimal amount, string description, string? bankCategory = null, string? counterAccount = null) => new()
    {
        BankAccountId = Main, Date = new DateOnly(2026, 9, 1), Amount = amount, AmountPln = amount, Description = description, Category = bankCategory,
        CounterpartyAccount = counterAccount,
    };

    [Fact]
    public void Categories_come_from_rules_then_the_bank_then_known_merchants_in_the_direction_of_the_operation()
    {
        var own = new BankCategory { Name = "Sprzęt do domu", Kind = BankCategoryKind.Expense, Group = "Wyposażenie domu" };
        var categories = BudgetCategories.All([own]);
        var ownKey = BudgetCategories.UserKey(own.Id);
        var shop = Tx(-50m, "ZAKUP PRZY UŻYCIU KARTY BIEDRONKA 1234 WARSZAWA");
        var fuel = Tx(-250m, "STACJA NR 12", bankCategory: "Paliwo");
        var allegro = Tx(-200m, "CARD PAYMENT Allegro Poznan");
        var payout = Tx(300m, "Allegro - wypłata środków ze sprzedaży"); // reguła wydatku nie pasuje do wpływu
        var power = Tx(-180m, "PGE OBRÓT S.A. faktura 10/2026");
        var salary = Tx(9000m, "WYNAGRODZENIE ZA 10/2026", bankCategory: "Wpływy - inne"); // ogólna kategoria banku słabsza niż znany opis
        var transfer = Tx(500m, "PRZELEW OD JANA", bankCategory: "Wpływy - inne");
        var manual = Tx(-40m, "BIEDRONKA");
        (manual.CategoryKey, manual.CategorySetByUser) = ("other.misc", true);
        var unknown = Tx(-10m, "Coś zupełnie innego");
        var all = new List<BankTransaction> { shop, fuel, allegro, payout, power, salary, transfer, manual, unknown };
        var rules = new[]
        {
            new BankCategoryRule { Match = BankRuleMatch.Text, Pattern = "allegro", CategoryKey = ownKey },
            new BankCategoryRule { Match = BankRuleMatch.Text, Pattern = "stacja", CategoryKey = "u:usunieta" }, // usunięta kategoria - pomijana
        };

        BankCategorizer.Categorize(all, rules, categories);

        Assert.Equal(["food.groceries", "transport.fuel", ownKey, "income.sale", "housing.electricity", "income.salary", "income.other", "other.misc", null],
            all.Select(t => t.CategoryKey));
        Assert.True(manual.CategorySetByUser);
    }

    [Theory]
    [InlineData("ebok.myorlen.pl", "housing.gas", "myorlen")] // e-BOK dawnego PGNiG (gaz) - nie stacja Orlen
    [InlineData("MOSHI MOSHI SUSHI", "restaurants", "moshi")]
    [InlineData("STACJA P. KOLONIA BORE Kolonia Borek", "transport.fuel", "stacja")] // nazwa z terminala ucięta po 22 znakach
    public void Examples_from_real_statements(string description, string category, string similar)
    {
        var t = Tx(-100m, description);

        BankCategorizer.Categorize([t], [], BudgetCategories.All([]));

        Assert.Equal((category, similar), (t.CategoryKey, BankCategorizer.SimilarPattern(t)?.Pattern));
    }

    [Theory]
    [InlineData("WYPŁATA W BANKOMACIE EURONET 1234 WARSZAWA", "other.cash")] // „bankomacie” to nie całe słowo „bankomat”
    [InlineData("Wypłata kartą z bankomatu", "other.cash")]
    [InlineData("Wypłaty gotówkowe w oddziale", "other.cash")]
    [InlineData("KREDYT GOTÓWKOWY OPŁATA", null)] // sama „gotówka” w nazwie kredytu to nie wypłata
    public void Cash_withdrawals_are_recognized_also_by_inflected_words(string description, string? category)
    {
        var t = Tx(-300m, description);

        BankCategorizer.Categorize([t], [], BudgetCategories.All([]));

        Assert.Equal(category, t.CategoryKey);
    }

    [Theory]
    [InlineData("CARD PAYMENT Allegro Poznan", null, "allegro")]
    [InlineData("ZAKUP PRZY UŻYCIU KARTY ALLEGRO.PL 5168****1234", null, "allegro")]
    [InlineData("Card payment SPAR", null, "spar")]
    [InlineData("PRZELEW ZEWNĘTRZNY WYCHODZĄCY", "NETFLIX.COM", "netflix")]
    [InlineData("BIEDRONKA KRAKOW", null, "biedronka")]
    [InlineData("Zakup w Biedronka nr 1234", null, "biedronka")] // krótkie słowa z opisu („w”, „nr”) to nie marka
    [InlineData("Card payment at SPAR Krakow", null, "spar")]
    [InlineData("SMITH & WESSON STORE", null, "smith")] // „&” między dłuższymi słowami nie skleja ich w jedno
    public void Similar_operations_are_found_by_the_merchant_word(string description, string? counterparty, string word)
    {
        var t = Tx(-10m, description);
        t.Counterparty = counterparty;

        Assert.Equal((BankRuleMatch.Text, word), BankCategorizer.SimilarPattern(t));
    }

    [Theory]
    [InlineData("Card payment H&M Warszawa", null, "h&m")]
    [InlineData("ZAKUP PRZY UŻYCIU KARTY", "C&A POLSKA", "c&a")]
    [InlineData("BP KRAKOW", null, "bp")] // marka z 2 liter - wcześniej pomijana jak krótkie słowo, a wzorcem zostawało miasto
    [InlineData("H & M WARSZAWA", null, "h&m")] // marka rozbita na pojedyncze litery
    [InlineData("PŁATNOŚĆ KARTĄ 05.11 WARSZAWA", "H&M", "h&m")] // krótka marka w nazwie kontrahenta - bez sięgania po słowo z opisu
    public void Brand_with_fewer_than_three_letters_gives_no_pattern_instead_of_a_too_general_next_word(string description, string? counterparty, string brand)
    {
        var t = Tx(-10m, description);
        t.Counterparty = counterparty;

        // Nie „krakow”, „warszawa” ani „polska” - reguła na nazwę miasta przejęłaby kategorie wszystkich operacji z tym słowem,
        // a „bp” czy „h&m” reguła tekstowa nie złapie (najmniej 3 litery).
        Assert.Null(BankCategorizer.SimilarPattern(t));
        Assert.Equal((BankRuleMatch.Text, brand), BankCategorizer.MerchantIdentity(t)); // do porównania zakupu ze zwrotem - sama marka
    }

    [Theory]
    [InlineData("Przelew za obiad", "Anna Testowa", "anna testowa")]
    [InlineData("PRZELEW ZEWNĘTRZNY WYCHODZĄCY", "JAN KOWALSKI UL. KWIATOWA 5 00-001 WARSZAWA", "jan kowalski")]
    [InlineData("Przelew od Małgorzata Nowak-Wiśniewska za bilety", null, "malgorzata nowak-wisniewska")]
    [InlineData("Przelew na telefon", "Łukasz Żak", "lukasz zak")]
    [InlineData("To Jan Testowy", null, "jan testowy")]
    public void Transfers_to_people_use_the_first_name_with_the_surname(string description, string? counterparty, string pattern)
    {
        var t = Tx(-35m, description);
        t.Counterparty = counterparty;

        Assert.Equal((BankRuleMatch.Text, pattern), BankCategorizer.SimilarPattern(t));
        var rule = new BankCategoryRule { Match = BankRuleMatch.Text, Pattern = pattern, CategoryKey = "restaurants" };
        Assert.True(rule.Matches(t));
    }

    [Fact]
    public void A_person_named_only_by_first_name_gives_no_pattern_instead_of_matching_everyone_with_that_name()
    {
        var t = Tx(-20m, "Przelew za kino");
        t.Counterparty = "Anna";

        Assert.Null(BankCategorizer.SimilarPattern(t)); // nie „anna” ani słowo z opisu („kino”)
        Assert.Null(BankCategorizer.MerchantIdentity(t)); // tak samo przy porównaniu ze zwrotem
        var rule = new BankCategoryRule { Match = BankRuleMatch.Text, Pattern = "anna testowa", CategoryKey = "restaurants" };
        var other = Tx(-20m, "Przelew za obiad");
        other.Counterparty = "Anna Nowak";
        Assert.False(rule.Matches(other)); // inna Anna
    }

    [Fact]
    public void Similar_operations_of_a_bill_are_found_by_its_account_and_rules_match_whole_words()
    {
        var bill = Tx(-120m, "Opłata za prąd 10/2026", counterAccount: "PL61 1090 1014 0000 0712 1981 2874");
        Assert.Equal((BankRuleMatch.CounterpartyAccount, "61109010140000071219812874"), BankCategorizer.SimilarPattern(bill));
        Assert.Null(BankCategorizer.SimilarPattern(Tx(-10m, "BLIK P2P-WYCHODZĄCY 12345")));

        var rule = new BankCategoryRule { Match = BankRuleMatch.Text, Pattern = "allegro", CategoryKey = "other.shopping" };
        Assert.True(rule.Matches(Tx(-10m, "ZAKUP ALLEGRO.PL")));
        Assert.False(rule.Matches(Tx(-10m, "allegrolokalnie zakup")));
    }
}
