using System.Globalization;

namespace FinTeczka.Domain.Budget;

/// <summary>
/// Zakup do wskazania przy zwrocie: niezwrócona część po wskazaniu, bez tego zwrotu (<see cref="BankRefundMatcher.Unrefunded"/>), i czy to ten sam
/// sprzedawca i konto co zwrot.
/// </summary>
public sealed record RefundPurchaseCandidate(BankTransaction Purchase, decimal Remaining, bool SameMerchant, bool SameAccount);

/// <summary>
/// Zwroty zakupów: wpływ na tym samym koncie, w tej samej walucie, w kwocie nie większej niż niezwrócona część wcześniejszego (do 2 lat i 2 miesięcy - rękojmia) zakupu
/// u tego samego sprzedawcy. Zwrot zakupu kartą ze słowem zwrotu w opisie („refund”, „zwrot”…) - rozpoznawany sam; pozostałe (bez słowa
/// albo zwrot przelewu, np. od osoby - to bywa spłata pożyczki) w tej samej kwocie - podpowiedź do sprawdzenia. Zwrot nie jest wpływem,
/// a zakup liczy się do wydatków pomniejszony o zwroty - w swoim miesiącu.
/// </summary>
public static class BankRefundMatcher
{
    /// <summary>
    /// Najdłuższy odstęp między zakupem a zwrotem: rękojmia trwa 2 lata od wydania towaru, a reklamację zgłoszoną pod jej koniec sprzedawca
    /// rozpatruje i zwraca pieniądze jeszcze przez kilka tygodni.
    /// </summary>
    public const int MaxDays = 2 * 365 + 60;

    private static readonly CultureInfo Pl = CultureInfo.GetCultureInfo("pl-PL");

    private static readonly string[] RefundWords =
    [
        "refund", "refunded", "return", "returned", "reversal", "reversed", "chargeback", "storno", "zwrot", "zwrotu", "zwrocono", "cofniecie",
        "anulowanie", "reklamacja", "reklamacji", "rekojmia", "rekojmi",
    ];

    /// <summary>
    /// Wiąże zwroty z zakupami: zwroty ustawione ręcznie albo potwierdzone (z zapamiętanym zakupem albo dopasowanym bez słowa zwrotu)
    /// i rozpoznane automatycznie (wpływy bez decyzji użytkownika ze słowem zwrotu); wylicza od nowa kwoty zwrócone przy zakupach.
    /// Wywoływane po rozpoznaniu rodzajów (<see cref="BankTransactionClassifier.Classify"/>).
    /// </summary>
    public static void Link(IReadOnlyList<BankTransaction> transactions)
    {
        var byId = transactions.ToDictionary(t => t.Id);
        var refunded = new Dictionary<Guid, decimal>();
        decimal Remaining(BankTransaction purchase) => Math.Abs(purchase.Amount) - refunded.GetValueOrDefault(purchase.Id);
        void Assign(BankTransaction refund, BankTransaction purchase)
        {
            refund.RefundOfId = purchase.Id;
            refunded[purchase.Id] = refunded.GetValueOrDefault(purchase.Id) + refund.Amount;
        }

        // Zwroty z decyzją użytkownika: zapamiętany zakup (jeśli wciąż jest i spełnia warunki ręcznego wskazania - np. po przeniesieniu na konto
        // w innej walucie już nie), inaczej najlepiej pasujący - u tego samego sprzedawcy, a gdy opis zwrotu nazywa go inaczej (np. „AMZN”
        // i „AMAZON”), zakup w tej samej kwocie na tym samym koncie.
        foreach (var refund in transactions.Where(t => t.KindSetByUser && t.Kind == BankTransactionKind.Refund).OrderBy(t => t.Date))
        {
            var purchase = refund.RefundOfId is { } id && byId.TryGetValue(id, out var chosen) && CanRefund(chosen, refund) ? chosen
                : Best(refund, transactions, Remaining) ?? Candidates(refund, transactions, Remaining, sameMerchant: false).Where(p => Remaining(p) == refund.Amount).MaxBy(p => p.Date);
            refund.RefundOfId = null;
            if (purchase is not null)
            {
                Assign(refund, purchase);
            }
        }

        // Pozostałe wpływy bez decyzji: ze słowem zwrotu i pasującym zakupem kartą - zwrot rozpoznany automatycznie.
        foreach (var t in transactions.Where(t => !t.KindSetByUser))
        {
            t.RefundOfId = null;
        }

        foreach (var refund in transactions.Where(t => !t.KindSetByUser && t.Kind == BankTransactionKind.Income && HasRefundWord(t)).OrderBy(t => t.Date))
        {
            if (Best(refund, transactions, Remaining, cardOnly: true) is { } purchase)
            {
                refund.Kind = BankTransactionKind.Refund;
                Assign(refund, purchase);
            }
        }

        foreach (var t in transactions.Where(t => t.Kind != BankTransactionKind.Refund))
        {
            t.RefundOfId = null;
        }

        foreach (var t in transactions)
        {
            t.RefundedAmount = refunded.TryGetValue(t.Id, out var sum) && sum > 0 ? Math.Min(sum, Math.Abs(t.Amount)) : null;
        }
    }

    /// <summary>
    /// Wpływy bez decyzji (nierozpoznane jako zwrot) w tej samej kwocie co niezwrócony zakup u tego samego sprzedawcy - do potwierdzenia.
    /// Wywoływane po <see cref="Link"/>.
    /// </summary>
    public static IReadOnlyList<BankSuggestion> Suggest(IReadOnlyList<BankTransaction> transactions)
    {
        var result = new List<BankSuggestion>();
        var used = new HashSet<Guid>();
        decimal Remaining(BankTransaction p) => Math.Abs(p.Amount) - (p.RefundedAmount ?? 0m);
        // Zakupy pogrupowane po koncie, walucie i niezwróconej kwocie (równej wpływowi) - bez porównywania każdego wpływu z każdym zakupem.
        var purchases = transactions.Where(p => p.Amount < 0 && p.Kind == BankTransactionKind.Expense).ToLookup(p => (p.BankAccountId, p.Currency, Remaining(p)));
        foreach (var inflow in transactions.Where(t => !t.KindSetByUser && t.Kind == BankTransactionKind.Income).OrderBy(t => t.Date))
        {
            var purchase = Candidates(inflow, purchases[(inflow.BankAccountId, inflow.Currency, inflow.Amount)], Remaining)
                .Where(p => !used.Contains(p.Id))
                .MaxBy(p => p.Date);
            if (purchase is null)
            {
                continue;
            }

            used.Add(purchase.Id);
            result.Add(new BankSuggestion(BankSuggestionType.Refund, [inflow.Id, purchase.Id],
                $"Wpływ {inflow.Amount.ToString("N2", Pl)} {inflow.Currency} od tego samego sprzedawcy co zakup z {purchase.Date.ToString("dd.MM.yyyy", Pl)} "
                + "w tej samej kwocie. Jeśli to zwrot, nie będzie wpływem, a zakup przestanie liczyć się do wydatków."));
        }

        return result;
    }

    /// <summary>
    /// Zakupy do ręcznego wskazania jako zwracane przez <paramref name="refund"/> - np. gdy sprzedawca nazywa się w zwrocie inaczej niż w zakupie
    /// albo zwrot jest mniejszy o potrącone koszty: wydatki w tej samej walucie, nie późniejsze niż zwrot, na dowolnym koncie i u dowolnego
    /// sprzedawcy. Niezwrócona część - taka, jaka zostanie dla tego zwrotu po wskazaniu (<see cref="Unrefunded"/>). Kolejność: ten sam sprzedawca,
    /// to samo konto, niezwrócona część co najmniej równa zwrotowi, najnowsze.
    /// </summary>
    public static IReadOnlyList<RefundPurchaseCandidate> ManualCandidates(BankTransaction refund, IReadOnlyList<BankTransaction> transactions)
    {
        var text = MerchantText(refund);
        var refunds = transactions.Where(t => t.RefundOfId is not null).ToLookup(t => t.RefundOfId!.Value);
        return transactions
            .Where(p => CanRefund(p, refund))
            .Select(p => new RefundPurchaseCandidate(p, Unrefunded(p, refund, refunds[p.Id]), SameMerchant(p, refund, text), p.BankAccountId == refund.BankAccountId))
            .Where(c => c.Remaining > 0m || c.Purchase.Id == refund.RefundOfId)
            .OrderByDescending(c => c.SameMerchant)
            .ThenByDescending(c => c.SameAccount)
            .ThenByDescending(c => c.Remaining >= refund.Amount)
            .ThenByDescending(c => c.Purchase.Date)
            .ToList();
    }

    /// <summary>
    /// Niezwrócona część zakupu dla zwrotu <paramref name="refund"/> wskazanego przy nim ręcznie (bez tego zwrotu), tak jak przypisuje zwroty
    /// <see cref="Link"/>: najpierw inne zwroty wskazane albo potwierdzone ręcznie - w pełnej kwocie, bez przycinania do kwoty zakupu - potem
    /// rozpoznane automatycznie, po kolei według daty, tylko jeśli zmieszczą się obok wskazanych (pozostałe przestają pomniejszać zakup i wracają
    /// do wpływów). Najmniej 0; zwrot większy pomniejsza zakup do zera, a nadwyżka nie liczy się ani do wydatków, ani do wpływów.
    /// </summary>
    public static decimal Unrefunded(BankTransaction purchase, BankTransaction refund, IReadOnlyList<BankTransaction> transactions) =>
        Unrefunded(purchase, refund, transactions.Where(t => t.RefundOfId == purchase.Id));

    private static decimal Unrefunded(BankTransaction purchase, BankTransaction refund, IEnumerable<BankTransaction> refundsOfPurchase)
    {
        var others = refundsOfPurchase.Where(t => t.Kind == BankTransactionKind.Refund && t.Id != refund.Id).ToList();
        var left = Math.Abs(purchase.Amount) - others.Where(t => t.KindSetByUser).Sum(t => t.Amount);
        foreach (var automatic in others.Where(t => !t.KindSetByUser).OrderBy(t => t.Date))
        {
            if (left - refund.Amount >= automatic.Amount)
            {
                left -= automatic.Amount;
            }
        }

        return Math.Max(0m, left);
    }

    /// <summary>
    /// Zakup, który można wskazać jako zwracany przez <paramref name="refund"/>: wydatek w walucie zwrotu, nie późniejszy niż zwrot - te same
    /// warunki co przy potwierdzeniu w BankService.ConfirmRefundAsync; zapamiętany zakup, który przestał je spełniać, nie jest już zwracany.
    /// </summary>
    private static bool CanRefund(BankTransaction purchase, BankTransaction refund) =>
        purchase.Amount < 0 && purchase.Kind == BankTransactionKind.Expense && purchase.Currency == refund.Currency && purchase.Date <= refund.Date;

    /// <summary>Słowo zwrotu w opisie albo nazwie kontrahenta (całe słowo, bez wielkości liter i polskich znaków).</summary>
    public static bool HasRefundWord(BankTransaction t)
    {
        var text = BankTransactionClassifier.Normalize($"{t.Description} {t.Counterparty}");
        return RefundWords.Any(w => BankTransactionClassifier.ContainsWord(text, w));
    }

    /// <summary>Najlepszy zakup do zwrotu: najpierw ta sama kwota co niezwrócona część, potem najpóźniejszy przed zwrotem.</summary>
    /// <param name="cardOnly">Tylko zakupy kartą (bez rachunku kontrahenta) - przy rozpoznawaniu automatycznym.</param>
    private static BankTransaction? Best(BankTransaction refund, IReadOnlyList<BankTransaction> transactions, Func<BankTransaction, decimal> remaining,
        bool cardOnly = false) =>
        Candidates(refund, transactions, remaining).Where(p => !cardOnly || BankTransactionClassifier.Digits(p.CounterpartyAccount).Length < 10)
            .OrderByDescending(p => remaining(p) == refund.Amount).ThenByDescending(p => p.Date).FirstOrDefault();

    /// <summary>Wcześniejsze zakupy (wydatki) na tym samym koncie, w tej samej walucie (i u tego samego sprzedawcy), z niezwróconą kwotą co najmniej równą zwrotowi.</summary>
    private static IEnumerable<BankTransaction> Candidates(BankTransaction refund, IEnumerable<BankTransaction> transactions, Func<BankTransaction, decimal> remaining,
        bool sameMerchant = true)
    {
        var text = MerchantText(refund);
        return transactions.Where(p => p.Amount < 0 && p.Kind == BankTransactionKind.Expense && p.BankAccountId == refund.BankAccountId && p.Currency == refund.Currency
                                       && p.Date <= refund.Date && refund.Date.DayNumber - p.Date.DayNumber <= MaxDays && remaining(p) >= refund.Amount
                                       && (!sameMerchant || SameMerchant(p, refund, text)));
    }

    /// <summary>
    /// Ten sam sprzedawca: rachunek kontrahenta zakupu albo jego tożsamość sprzedawcy (<see cref="BankCategorizer.MerchantIdentity"/> - słowo,
    /// np. „amazon”, także krótka marka, np. „h&amp;m” czy „bp”) całym słowem w opisie zwrotu (<see cref="MerchantText"/>).
    /// </summary>
    private static bool SameMerchant(BankTransaction purchase, BankTransaction refund, string refundText) => BankCategorizer.MerchantIdentity(purchase) switch
    {
        { Match: BankRuleMatch.CounterpartyAccount } account => BankRule.MatchesPattern(BankRuleMatch.CounterpartyAccount, account.Pattern, refund),
        { } word => BankTransactionClassifier.MatchesText(refundText, word.Pattern, wholeWord: true),
        null => false,
    };

    /// <summary>Opis i kontrahent zwrotu do porównania ze sprzedawcą zakupu - krótka marka ze spacjami („H &amp; M”) jak bez nich („h&amp;m”).</summary>
    private static string MerchantText(BankTransaction refund) =>
        BankCategorizer.JoinShortBrands(BankTransactionClassifier.Normalize($"{refund.Description} {refund.Counterparty}"));
}
