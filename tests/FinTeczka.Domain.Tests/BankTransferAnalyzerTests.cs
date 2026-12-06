using FinTeczka.Domain.Budget;

namespace FinTeczka.Domain.Tests;

public class BankTransferAnalyzerTests
{
    private static readonly Guid Main = Guid.NewGuid();
    private static readonly Guid Savings = Guid.NewGuid();
    private static readonly Guid Euro = Guid.NewGuid();
    private static readonly Dictionary<Guid, string?> Accounts = new() { [Main] = "11111111111111111111111111", [Savings] = null, [Euro] = null };

    private static BankTransaction Tx(Guid account, string date, decimal amount, string description, string? counterparty = null, string? counterAccount = null,
        string currency = "PLN", decimal? pln = null) => new()
    {
        BankAccountId = account, Date = DateOnly.Parse(date), Amount = amount, Currency = currency, AmountPln = pln ?? amount, Description = description,
        Counterparty = counterparty, CounterpartyAccount = counterAccount,
    };

    private static IReadOnlyList<BankSuggestion> Analyze(List<BankTransaction> all, IEnumerable<BankRule>? rules = null, params string?[] names)
    {
        BankTransactionClassifier.Classify(all, Accounts, [], [], rules);
        return BankTransferAnalyzer.Analyze(all, Accounts, rules ?? [], names);
    }

    [Fact]
    public void Uncertain_own_transfers_are_suggested_and_certain_ones_are_marked_right_away()
    {
        const string sister = "PL27114020040000300201355387";
        var lent = Tx(Main, "2026-09-01", -500m, "Pożyczka", "ANNA NOWAK", sister);
        var returned = Tx(Main, "2026-09-20", 200m, "Zwrot części", "ANNA NOWAK", "27 1140 2004 0000 3002 0135 5387");
        var friday = Tx(Main, "2026-09-04", -700m, "Na oszczędności");
        var wednesday = Tx(Savings, "2026-09-09", 700m, "Przelew przychodzący"); // 5 dni - poza pewnym oknem 3 dni
        var sameDay = Tx(Main, "2026-09-10", -300m, "Na wakacje");
        var sameDayIn = Tx(Savings, "2026-09-11", 300m, "Na wakacje"); // 1 dzień - przelew własny od razu
        var pln = Tx(Main, "2026-09-12", -430m, "Przelew na rachunek w euro");
        var eur = Tx(Euro, "2026-09-13", 100m, "Top-up", currency: "EUR", pln: 425m); // 1,2% różnicy w złotych
        var revolut = Tx(Main, "2026-09-15", -250m, "Przelew na telefon", "JAN KOWALSKI UL. POLNA 1 WARSZAWA");
        var shop = Tx(Main, "2026-09-16", -120m, "Biedronka");
        var all = new List<BankTransaction> { lent, returned, friday, wednesday, sameDay, sameDayIn, pln, eur, revolut, shop };

        var suggestions = Analyze(all, names: "Jan Kowalski");

        Assert.Equal((BankTransactionKind.Transfer, BankTransactionKind.Transfer), (sameDay.Kind, sameDayIn.Kind));
        Assert.Equal(BankTransactionKind.Expense, friday.Kind); // analizator niczego nie zmienia - tylko podpowiada
        Assert.Collection(suggestions,
            s => Assert.Equal((BankSuggestionType.OwnAccount, "27114020040000300201355387", "ANNA NOWAK", 2),
                (s.Type, s.CounterpartyAccount, s.Counterparty, s.TransactionIds.Count)),
            s => Assert.Equal((BankSuggestionType.Pair, $"{friday.Id},{wednesday.Id}"), (s.Type, string.Join(',', s.TransactionIds))),
            s =>
            {
                Assert.Equal((BankSuggestionType.Pair, $"{pln.Id},{eur.Id}"), (s.Type, string.Join(',', s.TransactionIds)));
                Assert.Contains("1,2%", s.Reason, StringComparison.Ordinal);
            },
            s => Assert.Equal((BankSuggestionType.OwnName, revolut.Id, "Jan Kowalski"), (s.Type, Assert.Single(s.TransactionIds), s.Counterparty)));
    }

    [Fact]
    public void Pair_is_the_closest_inflow_then_the_smallest_difference_then_the_first_listed()
    {
        var outflow = Tx(Main, "2026-10-01", -100m, "Na oszczędności");
        var tooLate = Tx(Savings, "2026-10-09", 100m, "Wpływ"); // 8 dni - poza oknem
        var first = Tx(Savings, "2026-10-06", 100m, "Wpływ");
        var same = Tx(Savings, "2026-10-06", 100m, "Wpływ"); // ten sam dzień i kwota - wygrywa pierwszy na liście
        var euro = Tx(Euro, "2026-10-05", 24m, "Top-up", currency: "EUR", pln: 101m); // 4 dni - bliżej niż wpływy w złotych
        var second = Tx(Main, "2026-10-02", -100m, "Na oszczędności");
        var toEuro = Tx(Main, "2026-11-01", -200m, "Na konto w euro");
        var larger = Tx(Euro, "2026-11-05", 48m, "Top-up", currency: "EUR", pln: 205m); // różnica 2,5%
        var closer = Tx(Euro, "2026-11-05", 49m, "Top-up", currency: "EUR", pln: 201m); // ten sam dzień, różnica 0,5%
        var all = new List<BankTransaction> { outflow, tooLate, first, same, euro, second, toEuro, larger, closer };

        var pairs = Analyze(all).Where(s => s.Type == BankSuggestionType.Pair).Select(s => (s.TransactionIds[0], s.TransactionIds[1]));

        Assert.Equal([(outflow.Id, euro.Id), (second.Id, first.Id), (toEuro.Id, closer.Id)], pairs);
    }

    [Fact]
    public void Decisions_and_rules_stop_suggestions_and_names_are_learned_from_own_transfers()
    {
        var confirmed = Tx(Main, "2026-09-01", -1000m, "Na konto w innym banku", "Marta Wiśniewska");
        (confirmed.Kind, confirmed.KindSetByUser) = (BankTransactionKind.Transfer, true);
        var later = Tx(Main, "2026-10-01", -800m, "Przelew", "MARTA WISNIEWSKA");
        var friday = Tx(Main, "2026-09-04", -700m, "Na oszczędności");
        var wednesday = Tx(Savings, "2026-09-09", 700m, "Przelew przychodzący");
        (wednesday.Kind, wednesday.KindSetByUser) = (BankTransactionKind.Income, true); // „to nie przelew własny”
        var spouse = Tx(Main, "2026-09-05", -300m, "Na zakupy", counterAccount: "PL27114020040000300201355387");
        var spouseBack = Tx(Main, "2026-09-25", 100m, "Zwrot", counterAccount: "PL27114020040000300201355387");
        var all = new List<BankTransaction> { confirmed, later, friday, wednesday, spouse, spouseBack };
        var notMine = new BankRule { Match = BankRuleMatch.CounterpartyAccount, Pattern = "27114020040000300201355387", Action = BankRuleAction.Regular };

        var suggestion = Assert.Single(Analyze(all, [notMine]));

        Assert.Equal((BankSuggestionType.OwnName, later.Id), (suggestion.Type, Assert.Single(suggestion.TransactionIds)));
        Assert.Equal(BankTransactionKind.Expense, spouse.Kind);
    }
}
