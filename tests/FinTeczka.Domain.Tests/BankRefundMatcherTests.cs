using FinTeczka.Domain.Budget;

namespace FinTeczka.Domain.Tests;

/// <summary>Zwroty zakupów - zmyślone operacje.</summary>
public class BankRefundMatcherTests
{
    private static readonly Guid Card = Guid.NewGuid();
    private static readonly Guid Other = Guid.NewGuid();

    private static BankTransaction Tx(string date, decimal amount, string description, string currency = "EUR", Guid? account = null) => new()
    {
        BankAccountId = account ?? Card, Date = DateOnly.Parse(date), Amount = amount, Currency = currency, AmountPln = amount * (currency == "PLN" ? 1m : 4.3m),
        Description = description, Kind = amount < 0 ? BankTransactionKind.Expense : BankTransactionKind.Income,
    };

    [Fact]
    public void Refund_with_a_refund_word_is_linked_to_the_purchase_even_months_later_and_zeroes_it_in_its_month()
    {
        var purchase = Tx("2026-09-04", -588.38m, "CARD PAYMENT WWW.AMAZON.X AMZN MKTP LUXEMBOURG,LUX");
        var refund = Tx("2026-11-20", 588.38m, "REFUND WWW.AMAZON.X LUXEMBOURG");
        var other = Tx("2026-09-10", -20m, "CARD PAYMENT SPAR");
        var all = new List<BankTransaction> { purchase, refund, other };

        BankRefundMatcher.Link(all);

        Assert.Equal((BankTransactionKind.Refund, purchase.Id), (refund.Kind, refund.RefundOfId));
        Assert.Equal(588.38m, purchase.RefundedAmount);
        Assert.Equal(0m, BudgetCalculator.Spent(purchase)); // zakup we wrześniu nie liczy się do wydatków
        Assert.Null(BudgetCalculator.Spent(refund)); // zwrot nie jest ani wydatkiem
        var months = BudgetCalculator.Monthly(all, null);
        Assert.All(months, m => Assert.Equal(0m, m.Income)); // ani wpływem
        Assert.Equal(86m, months.Single(m => m.Start.Month == 9).Expenses); // zostaje tylko SPAR (20 EUR × 4,3)
    }

    [Fact]
    public void Partial_refunds_reduce_the_purchase_and_cannot_exceed_it()
    {
        var purchase = Tx("2026-10-01", -200m, "ZAKUP PRZY UŻYCIU KARTY ALLEGRO.PL", "PLN");
        var first = Tx("2026-10-08", 50m, "Zwrot ALLEGRO.PL", "PLN");
        var second = Tx("2026-10-09", 120m, "ZWROT allegro.pl reklamacja", "PLN");
        var tooMuch = Tx("2026-10-10", 40m, "Zwrot Allegro", "PLN"); // ponad niezwróconą resztę (30) - zostaje wpływem
        var all = new List<BankTransaction> { purchase, first, second, tooMuch };

        BankRefundMatcher.Link(all);

        Assert.Equal(170m, purchase.RefundedAmount);
        Assert.Equal(30m, BudgetCalculator.Spent(purchase));
        Assert.Equal([BankTransactionKind.Refund, BankTransactionKind.Refund, BankTransactionKind.Income], new[] { first, second, tooMuch }.Select(t => t.Kind));
    }

    [Theory]
    [InlineData("CARD PAYMENT H&M WARSZAWA", null, "ZWROT H&M WARSZAWA", null)]
    [InlineData("H & M WARSZAWA 0123", null, "REFUND H&M", null)] // marka raz ze spacjami, raz bez
    [InlineData("ZAKUP PRZY UŻYCIU KARTY", "C&A POLSKA", "ZWROT TOWARU", "C&A POLSKA")]
    [InlineData("BP KRAKOW 0123", null, "ZWROT BP KRAKOW", null)]
    public void Refund_from_a_shop_with_a_short_brand_is_linked_to_its_purchase_and_not_to_another_shop_with_the_same_amount(
        string purchaseDescription, string? purchaseCounterparty, string refundDescription, string? refundCounterparty)
    {
        var purchase = Tx("2026-10-01", -79.99m, purchaseDescription, "PLN");
        purchase.Counterparty = purchaseCounterparty;
        var otherShop = Tx("2026-10-03", -79.99m, "CARD PAYMENT TK MAXX WARSZAWA", "PLN"); // też krótka marka, ta sama kwota, bliżej zwrotu
        var refund = Tx("2026-10-10", 79.99m, refundDescription, "PLN");
        refund.Counterparty = refundCounterparty;
        var all = new List<BankTransaction> { purchase, otherShop, refund };

        BankRefundMatcher.Link(all);

        // Wcześniej marka z mniej niż 3 literami nie wyznaczała sprzedawcy: zwrot zostawał wpływem, a zakup liczył się do wydatków w całości.
        Assert.Equal((BankTransactionKind.Refund, purchase.Id), (refund.Kind, refund.RefundOfId));
        Assert.Equal(((decimal?)79.99m, (decimal?)null), (purchase.RefundedAmount, otherShop.RefundedAmount));
        Assert.Null(BankCategorizer.SimilarPattern(purchase)); // reguła kategorii z tak krótkiej marki dalej nie powstaje
    }

    [Fact]
    public void Without_a_refund_word_the_same_amount_from_the_same_merchant_is_only_suggested()
    {
        var purchase = Tx("2026-09-04", -588.38m, "CARD PAYMENT WWW.AMAZON.X LUXEMBOURG");
        var inflow = Tx("2026-09-30", 588.38m, "WWW.AMAZON.X LUXEMBOURG");
        var otherShop = Tx("2026-09-30", 20m, "SPAR"); // inny sprzedawca
        var all = new List<BankTransaction> { purchase, inflow, otherShop };

        BankRefundMatcher.Link(all);
        var suggestion = Assert.Single(BankRefundMatcher.Suggest(all));

        Assert.Equal((BankTransactionKind.Income, (Guid?)null), (inflow.Kind, inflow.RefundOfId));
        Assert.Equal(BankSuggestionType.Refund, suggestion.Type);
        Assert.Equal([inflow.Id, purchase.Id], suggestion.TransactionIds);
        Assert.Contains("04.09.2026", suggestion.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Each_purchase_is_suggested_once_and_the_latest_with_the_same_unrefunded_amount_goes_first()
    {
        var older = Tx("2026-09-01", -50m, "CARD PAYMENT WWW.AMAZON.X");
        var newer = Tx("2026-09-10", -50m, "CARD PAYMENT WWW.AMAZON.X");
        var bigger = Tx("2026-09-12", -80m, "CARD PAYMENT WWW.AMAZON.X"); // inna kwota
        var otherAccount = Tx("2026-09-14", -50m, "CARD PAYMENT WWW.AMAZON.X", account: Other); // inne konto
        var firstInflow = Tx("2026-09-20", 50m, "WWW.AMAZON.X");
        var secondInflow = Tx("2026-09-25", 50m, "WWW.AMAZON.X");
        var all = new List<BankTransaction> { older, newer, bigger, otherAccount, firstInflow, secondInflow };

        BankRefundMatcher.Link(all);

        Assert.Equal([(firstInflow.Id, newer.Id), (secondInflow.Id, older.Id)],
            BankRefundMatcher.Suggest(all).Select(s => (s.TransactionIds[0], s.TransactionIds[1])));
    }

    [Fact]
    public void Refund_must_be_later_within_the_warranty_period_on_the_same_account_and_currency()
    {
        var purchase = Tx("2025-08-01", -100m, "CARD PAYMENT WWW.AMAZON.X");
        var tooLate = Tx("2027-10-15", 100m, "REFUND WWW.AMAZON.X"); // ponad 2 lata i 2 miesiące
        var elsewhere = Tx("2025-08-05", 100m, "REFUND WWW.AMAZON.X", account: Other);
        var dollars = Tx("2025-08-05", 100m, "REFUND WWW.AMAZON.X", "USD");
        var before = Tx("2025-07-30", 100m, "REFUND WWW.AMAZON.X");
        var all = new List<BankTransaction> { purchase, tooLate, elsewhere, dollars, before };

        BankRefundMatcher.Link(all);

        Assert.All(new[] { tooLate, elsewhere, dollars, before }, t => Assert.Equal(BankTransactionKind.Income, t.Kind));
        Assert.Null(purchase.RefundedAmount);
    }

    [Fact]
    public void User_decisions_win_confirmed_refund_keeps_its_purchase_and_a_manual_income_is_not_a_refund()
    {
        var purchase = Tx("2026-09-04", -588.38m, "CARD PAYMENT AMZN MKTP DE");
        var confirmed = Tx("2026-10-01", 588.38m, "AMAZON PAYMENTS EUROPE"); // inna nazwa sprzedawcy, bez słowa zwrotu
        (confirmed.Kind, confirmed.KindSetByUser) = (BankTransactionKind.Refund, true);
        var shopPurchase = Tx("2026-09-10", -30m, "CARD PAYMENT DECATHLON");
        var notRefund = Tx("2026-09-20", 30m, "DECATHLON zwrot"); // użytkownik: to zwykły wpływ (np. sprzedaż)
        (notRefund.Kind, notRefund.KindSetByUser) = (BankTransactionKind.Income, true);
        var all = new List<BankTransaction> { purchase, confirmed, shopPurchase, notRefund };

        BankRefundMatcher.Link(all);

        Assert.Equal(purchase.Id, confirmed.RefundOfId); // zwrot ustawiony ręcznie - powiązany po kwocie na tym samym koncie
        Assert.Equal(588.38m, purchase.RefundedAmount);
        Assert.Equal((BankTransactionKind.Income, (Guid?)null, (decimal?)null), (notRefund.Kind, notRefund.RefundOfId, shopPurchase.RefundedAmount));
        Assert.Empty(BankRefundMatcher.Suggest(all)); // decyzje użytkownika nie wracają jako podpowiedzi
    }

    [Theory]
    [InlineData("waluta")]
    [InlineData("rodzaj")]
    [InlineData("data")]
    public void Remembered_purchase_that_no_longer_fits_the_refund_gives_way_to_automatic_matching(string change)
    {
        var chosen = Tx("2026-09-04", -100m, "ZAKUP PRZY UŻYCIU KARTY ALLEGRO.PL", "PLN");
        var other = Tx("2026-09-10", -100m, "ZAKUP PRZY UŻYCIU KARTY ALLEGRO.PL", "PLN");
        var refund = Tx("2026-09-20", 100m, "Zwrot ALLEGRO.PL", "PLN");
        (refund.Kind, refund.KindSetByUser, refund.RefundOfId) = (BankTransactionKind.Refund, true, chosen.Id); // zakup wskazany ręcznie
        var all = new List<BankTransaction> { chosen, other, refund };
        BankRefundMatcher.Link(all);
        Assert.Equal((chosen.Id, 100m), (refund.RefundOfId, chosen.RefundedAmount));

        switch (change)
        {
            case "waluta": // zakup przeniesiony na konto w euro - zwrot 100 zł pomniejszałby go jak 100 EUR
                (chosen.BankAccountId, chosen.Currency, chosen.AmountPln) = (Other, "EUR", -430m);
                break;
            case "rodzaj":
                chosen.Kind = BankTransactionKind.Transfer;
                break;
            default: // poprawiona data zakupu - po zwrocie
                chosen.Date = new DateOnly(2026, 9, 25);
                break;
        }

        BankRefundMatcher.Link(all);

        // Jak zwrot bez wskazania: zakup w tej samej walucie, na tym samym koncie i u tego samego sprzedawcy - a zapamiętany przestaje być zwracany.
        Assert.Equal(other.Id, refund.RefundOfId);
        Assert.Equal(((decimal?)null, (decimal?)100m), (chosen.RefundedAmount, other.RefundedAmount));
    }

    [Fact]
    public void Money_returned_by_a_person_or_for_a_transfer_is_only_suggested_and_only_for_the_same_amount()
    {
        const string anna = "PL27114020040000300201355387";
        var loan = Tx("2026-10-01", -500m, "Pożyczka", "PLN");
        loan.CounterpartyAccount = anna;
        var part = Tx("2026-10-20", 200m, "Zwrot części", "PLN"); // spłata części pożyczki - nie zwrot zakupu bez pytania
        part.CounterpartyAccount = anna;
        var invoice = Tx("2026-10-02", -99m, "Faktura FV/10/2026 sklep internetowy", "PLN");
        invoice.CounterpartyAccount = "PL61109010140000071219812874";
        var invoiceRefund = Tx("2026-10-15", 99m, "Zwrot za fakturę FV/10/2026", "PLN");
        invoiceRefund.CounterpartyAccount = "PL61109010140000071219812874";
        var all = new List<BankTransaction> { loan, part, invoice, invoiceRefund };

        BankRefundMatcher.Link(all);

        Assert.Equal((BankTransactionKind.Income, BankTransactionKind.Income), (part.Kind, invoiceRefund.Kind));
        var suggestion = Assert.Single(BankRefundMatcher.Suggest(all)); // tylko ta sama kwota (99), nie część pożyczki
        Assert.Equal([invoiceRefund.Id, invoice.Id], suggestion.TransactionIds);
    }

    [Fact]
    public void Warranty_refund_almost_two_years_later_is_still_linked()
    {
        var purchase = Tx("2024-11-20", -1299m, "ZAKUP PRZY UŻYCIU KARTY MEDIAEXPERT.PL", "PLN");
        var warranty = Tx("2026-12-10", 1299m, "Rękojmia MEDIAEXPERT nr 12345", "PLN"); // reklamacja pod koniec 2 lat rękojmi, bez słowa „zwrot”
        var all = new List<BankTransaction> { purchase, warranty };

        BankRefundMatcher.Link(all);

        Assert.Equal((BankTransactionKind.Refund, purchase.Id), (warranty.Kind, warranty.RefundOfId));
        Assert.Equal(0m, BudgetCalculator.Spent(purchase));
    }

    [Fact]
    public void Manual_choice_lists_earlier_expenses_in_the_refund_currency_from_any_merchant_and_account_most_likely_first()
    {
        // Zwrot 90 ze 100 EUR (sprzedawca potrącił koszty) bez słowa zwrotu - automat go nie połączy, zakup wskazuje użytkownik.
        var refund = Tx("2026-10-08", 90m, "ZALANDO SE GUTSCHRIFT 4711");
        var purchase = Tx("2026-09-12", -100m, "CARD PAYMENT WWW.ZALANDO.DE BERLIN");
        var smallSameShop = Tx("2026-09-25", -40m, "CARD PAYMENT WWW.ZALANDO.DE BERLIN"); // ten sam sprzedawca, ale mniej niż zwrot
        var hotel = Tx("2026-09-20", -150m, "CARD PAYMENT HOTEL ADLON", account: Other);
        var hotelRefund = Tx("2026-09-30", 30m, "REFUND HOTEL ADLON", account: Other);
        var spar = Tx("2026-10-01", -30m, "CARD PAYMENT SPAR");
        var later = Tx("2026-10-20", -300m, "CARD PAYMENT WWW.ZALANDO.DE BERLIN"); // po zwrocie
        var zloty = Tx("2026-09-15", -100m, "ZAKUP BIEDRONKA", "PLN"); // inna waluta
        var all = new List<BankTransaction> { refund, purchase, smallSameShop, hotel, hotelRefund, spar, later, zloty };
        BankRefundMatcher.Link(all);
        Assert.Equal((BankTransactionKind.Income, hotel.Id), (refund.Kind, hotelRefund.RefundOfId));

        var candidates = BankRefundMatcher.ManualCandidates(refund, all);

        // Najpierw ten sam sprzedawca (z kwotą wystarczającą na zwrot), potem to samo konto, potem reszta; bez późniejszych i innej waluty.
        Assert.Equal([purchase.Id, smallSameShop.Id, spar.Id, hotel.Id], candidates.Select(c => c.Purchase.Id));
        Assert.Equal((true, true, 100m), (candidates[0].SameMerchant, candidates[0].SameAccount, candidates[0].Remaining));
        Assert.Equal(120m, candidates[^1].Remaining); // hotel: 30 EUR już zwrócone

        // Zwrot już połączony z zakupem nie zmniejsza jego dostępnej kwoty na liście (można go przenieść albo zostawić).
        refund.Kind = BankTransactionKind.Refund;
        refund.KindSetByUser = true;
        refund.RefundOfId = purchase.Id;
        BankRefundMatcher.Link(all);
        Assert.Equal((90m, 100m), (purchase.RefundedAmount!.Value, BankRefundMatcher.ManualCandidates(refund, all)[0].Remaining));
        Assert.Equal(43m, BudgetCalculator.Spent(purchase)); // do wydatków tylko potrącone 10 EUR (× 4,3)
    }

    [Fact]
    public void Unrefunded_part_in_the_manual_choice_is_what_the_assignment_leaves_for_this_refund_also_with_two_refunds_pointed_by_hand()
    {
        // Zakup 100 EUR: zwrot rozpoznany sam (50) i dwa zwroty bez słowa zwrotu wskazywane ręcznie (30 i 90) - razem więcej niż zakup.
        var purchase = Tx("2026-09-12", -100m, "CARD PAYMENT WWW.ZALANDO.DE BERLIN");
        var automatic = Tx("2026-09-20", 50m, "REFUND WWW.ZALANDO.DE BERLIN");
        var first = Tx("2026-09-25", 30m, "ZLD SE GUTSCHRIFT 1111");
        var second = Tx("2026-10-08", 90m, "ZLD SE GUTSCHRIFT 4711");
        var all = new List<BankTransaction> { purchase, automatic, first, second };
        void Reclassify() // jak BankService.ReclassifyAsync
        {
            BankTransactionClassifier.Classify(all, new Dictionary<Guid, string?>(), [], []);
            BankRefundMatcher.Link(all);
        }

        decimal Shown(BankTransaction refund) => BankRefundMatcher.ManualCandidates(refund, all).Single(c => c.Purchase.Id == purchase.Id).Remaining;
        void Choose(BankTransaction refund) // jak BankService.ConfirmRefundAsync
        {
            (refund.Kind, refund.KindSetByUser, refund.RefundOfId) = (BankTransactionKind.Refund, true, purchase.Id);
            Reclassify();
        }

        Reclassify();
        Assert.Equal((BankTransactionKind.Refund, 50m), (automatic.Kind, purchase.RefundedAmount!.Value));

        // 30 zmieści się obok automatycznego zwrotu - ten zostaje przy zakupie, więc dla wskazywanego zwrotu zostaje 50.
        Assert.Equal(50m, Shown(first));
        Choose(first);
        Assert.Equal((80m, purchase.Id), (purchase.RefundedAmount!.Value, automatic.RefundOfId));

        // Przy 30 + 90 automatyczny zwrot ustępuje wskazanym i wraca do wpływów: niezwrócone 70, nadwyżka 20 - wcześniej okienko pokazywało 20
        // (odejmowało automatyczny zwrot), czyli zapowiadało nadwyżkę 70.
        Assert.Equal(70m, Shown(second));
        Choose(second);
        Assert.Equal((100m, BankTransactionKind.Income), (purchase.RefundedAmount!.Value, automatic.Kind));
        Assert.Equal(20m, second.Amount - BankRefundMatcher.Unrefunded(purchase, second, all)); // nadwyżka jak w ConfirmRefundAsync

        // Po potwierdzeniu okienko pokazuje to samo - wcześniej kwota zwrócona przycięta do kwoty zakupu dawała 90 dla drugiego i 30 dla pierwszego.
        Assert.Equal((70m, 10m), (Shown(second), Shown(first)));
    }
}
