using System.Globalization;

namespace FinTeczka.Domain.Budget;

public enum BankSuggestionType
{
    /// <summary>Rachunek, na który pieniądze wychodzą i z którego wracają - może to być własne konto w innym banku.</summary>
    OwnAccount = 0,
    /// <summary>Para operacji na dwóch własnych kontach: ta sama kwota po kilku dniach albo ta sama wartość w innej walucie.</summary>
    Pair = 1,
    /// <summary>Odbiorca albo nadawca nazywa się tak jak w przelewach własnych użytkownika.</summary>
    OwnName = 2,
    /// <summary>Wpływ, który może być zwrotem zakupu (pierwsza operacja - wpływ, druga - zakup).</summary>
    Refund = 3,
}

/// <summary>Podpowiedź analizatora: operacje, które wyglądają na przelew własny, ale nie na tyle pewnie, by oznaczyć je bez pytania.</summary>
public sealed record BankSuggestion(BankSuggestionType Type, IReadOnlyList<Guid> TransactionIds, string Reason, string? CounterpartyAccount = null,
    string? Counterparty = null)
{
    /// <summary>Stały identyfikator podpowiedzi (klucz w interfejsie).</summary>
    public string Key => $"{Type}:{CounterpartyAccount}:{string.Join(',', TransactionIds.Order())}";
}

/// <summary>
/// Analizator przelewów własnych uruchamiany po każdym imporcie: szuka operacji, których klasyfikator nie uznał za przelew własny, a które
/// mogą nim być - pieniądze krążące z rachunkiem spoza zaimportowanych kont, para kwot księgowana z opóźnieniem albo w innej walucie,
/// odbiorca o nazwie z przelewów własnych. Nie zmienia operacji - decyzję podejmuje użytkownik (i może ją zapamiętać jako regułę).
/// Pomija operacje z rodzajem ustawionym ręcznie i objęte regułami.
/// </summary>
public static class BankTransferAnalyzer
{
    /// <summary>Para w tej samej walucie i kwocie - najwyżej tyle dni (do 3 dni klasyfikator oznacza ją sam).</summary>
    public const int PairDays = 7;
    /// <summary>Para w różnych walutach (np. zasilenie konta walutowego) - najwyżej tyle dni.</summary>
    public const int CurrencyPairDays = 5;
    /// <summary>Największa różnica wartości w złotych między stronami pary walutowej (kursy NBP i banku się różnią).</summary>
    public const decimal CurrencyTolerance = 0.03m;

    private static readonly CultureInfo Pl = CultureInfo.GetCultureInfo("pl-PL");

    /// <param name="bankAccountNumbers">Numery kont bankowych użytkownika (po identyfikatorze konta).</param>
    /// <param name="ownNames">Imię i nazwisko użytkownika - nadawca albo odbiorca przelewów własnych (uzupełniane o nazwy z rozpoznanych przelewów).</param>
    public static IReadOnlyList<BankSuggestion> Analyze(IReadOnlyList<BankTransaction> transactions, IReadOnlyDictionary<Guid, string?> bankAccountNumbers,
        IEnumerable<BankRule> rules, IEnumerable<string?> ownNames)
    {
        var ruleList = rules.ToList();
        var ownNumbers = bankAccountNumbers.Values.Select(BankTransactionClassifier.Digits).Where(d => d.Length >= 8).ToList();
        bool IsOwnNumber(string digits) => digits.Length >= 8 && ownNumbers.Any(o => BankTransactionClassifier.SameAccount(o, digits));
        var candidates = transactions.Where(t => !t.KindSetByUser && t.Kind is BankTransactionKind.Expense or BankTransactionKind.Income
                                                 && !ruleList.Any(r => r.Matches(t))).ToList();
        var used = new HashSet<Guid>();
        var result = new List<BankSuggestion>();

        // 1. Rachunek spoza własnych kont, na który pieniądze idą i z którego wracają.
        foreach (var group in candidates.Select(t => (T: t, Account: AccountKey(t.CounterpartyAccount)))
                     .Where(x => x.Account.Length >= 10 && !IsOwnNumber(x.Account))
                     .GroupBy(x => x.Account))
        {
            var outs = group.Count(x => x.T.Amount < 0);
            var ins = group.Count(x => x.T.Amount > 0);
            if (outs == 0 || ins == 0)
            {
                continue;
            }

            var ids = group.Select(x => x.T.Id).ToList();
            used.UnionWith(ids);
            result.Add(new BankSuggestion(BankSuggestionType.OwnAccount, ids,
                $"Pieniądze idą na ten rachunek ({outs} {Times(outs)}) i z niego wracają ({ins} {Times(ins)}). Jeśli to Twoje konto w innym banku, "
                + "przelewy na nie nie są wydatkami ani wpływami.",
                group.Key, MostCommon(group.Select(x => x.T.Counterparty))));
        }

        // 2. Para na dwóch własnych kontach: ta sama kwota po 4-7 dniach albo ta sama wartość w innej walucie - najbliższy datą wpływ, potem
        // z najmniejszą różnicą wartości, a przy remisie pierwszy na liście. Wpływy posortowane po dacie: przy każdym wydatku tylko okno
        // ±PairDays (dłuższe z obu okien), bez porównywania z każdym wpływem.
        var inflows = candidates.Where(t => t.Amount > 0 && !used.Contains(t.Id)).Select((t, order) => (T: t, Order: order)).OrderBy(x => x.T.Date).ToList();
        var inflowDays = inflows.Select(x => x.T.Date.DayNumber).ToArray();
        foreach (var outflow in candidates.Where(t => t.Amount < 0 && !used.Contains(t.Id)).OrderBy(t => t.Date))
        {
            var day = outflow.Date.DayNumber;
            (BankTransaction? Inflow, int Days, decimal Difference, int Order) best = default;
            for (var k = FirstAtLeast(inflowDays, day - PairDays); k < inflows.Count && inflowDays[k] <= day + PairDays; k++)
            {
                var (inflow, order) = inflows[k];
                var days = Math.Abs(inflowDays[k] - day);
                if (inflow.BankAccountId == outflow.BankAccountId || used.Contains(inflow.Id) || Difference(outflow, inflow) is not { } difference
                    || (inflow.Currency == outflow.Currency ? days > PairDays : difference > CurrencyTolerance || days > CurrencyPairDays))
                {
                    continue;
                }

                if (best.Inflow is null || (days, difference, order).CompareTo((best.Days, best.Difference, best.Order)) < 0)
                {
                    best = (inflow, days, difference, order);
                }
            }

            if (best.Inflow is null)
            {
                continue;
            }

            used.Add(outflow.Id);
            used.Add(best.Inflow.Id);
            var when = best.Days == 0 ? "tego samego dnia" : best.Days == 1 ? "dzień później" : $"{best.Days} dni później";
            result.Add(new BankSuggestion(BankSuggestionType.Pair, [outflow.Id, best.Inflow.Id], best.Inflow.Currency == outflow.Currency
                ? $"Ta sama kwota wpływa na inne Twoje konto {when} - przelew między bankami bywa księgowany z opóźnieniem (np. przez weekend)."
                : string.Format(Pl, "Ta sama wartość w innej walucie wpływa na inne Twoje konto {0} (różnica {1:0.#}% - kursy banku i NBP się różnią).",
                    when, best.Difference * 100m)));
        }

        // 3. Odbiorca albo nadawca nazywa się tak jak w przelewach własnych.
        var names = OwnNames(transactions, ownNames, IsOwnNumber);
        foreach (var group in candidates.Where(t => names.Count > 0 && !used.Contains(t.Id))
                     .Select(t => (T: t, Text: BankTransactionClassifier.Normalize($"{t.Counterparty} {t.Description}")))
                     .Select(x => (x.T, Name: names.FirstOrDefault(n => BankTransactionClassifier.ContainsWord(x.Text, n.Key)).Value))
                     .Where(x => x.Name is not null)
                     .GroupBy(x => (x.Name, Account: AccountKey(x.T.CounterpartyAccount))))
        {
            var ids = group.Select(x => x.T.Id).ToList();
            used.UnionWith(ids);
            result.Add(new BankSuggestion(BankSuggestionType.OwnName, ids,
                $"Odbiorca lub nadawca to „{group.Key.Name}” - tak jak w Twoich przelewach własnych.",
                group.Key.Account.Length >= 10 ? group.Key.Account : null, group.Key.Name));
        }

        return result;
    }

    /// <summary>
    /// Nazwy z przelewów własnych (klucz - bez polskich znaków, wartość - do wyświetlenia): podane imię i nazwisko oraz kontrahenci
    /// przelewów na własne rachunki i przelewów oznaczonych jako własne przez użytkownika.
    /// </summary>
    private static Dictionary<string, string> OwnNames(IReadOnlyList<BankTransaction> transactions, IEnumerable<string?> ownNames, Func<string, bool> isOwnNumber)
    {
        var names = new Dictionary<string, string>();
        void Add(string? name)
        {
            var key = BankTransactionClassifier.Normalize(name);
            if (key.Length >= 5 && key.Contains(' ', StringComparison.Ordinal) && key.Any(char.IsLetter))
            {
                names.TryAdd(key, name!.Trim());
            }
        }

        foreach (var name in ownNames)
        {
            Add(name);
        }

        foreach (var t in transactions.Where(t => t.Kind == BankTransactionKind.Transfer
                                                  && (t.KindSetByUser || isOwnNumber(BankTransactionClassifier.Digits(t.CounterpartyAccount)))))
        {
            Add(t.Counterparty);
        }

        return names;
    }

    /// <summary>Różnica stron pary: 0 - ta sama kwota w tej samej walucie; dla różnych walut - względna różnica w złotych; null - to nie para.</summary>
    private static decimal? Difference(BankTransaction outflow, BankTransaction inflow)
    {
        if (inflow.Currency == outflow.Currency)
        {
            return inflow.Amount == -outflow.Amount ? 0m : null;
        }

        return outflow.AmountPln is { } o and < 0 && inflow.AmountPln is { } i and > 0 ? Math.Abs(i + o) / -o : null;
    }

    /// <summary>Pierwsza pozycja w posortowanej tablicy z wartością co najmniej <paramref name="value"/> (długość tablicy - nie ma takiej).</summary>
    private static int FirstAtLeast(int[] sorted, int value)
    {
        var (low, high) = (0, sorted.Length);
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (sorted[middle] < value)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    /// <summary>Cyfry numeru rachunku (najwyżej 26 ostatnich - IBAN i NRB tego samego rachunku dają ten sam klucz).</summary>
    private static string AccountKey(string? account)
    {
        var digits = BankTransactionClassifier.Digits(account);
        return digits.Length > 26 ? digits[^26..] : digits;
    }

    private static string? MostCommon(IEnumerable<string?> values) =>
        values.Where(v => !string.IsNullOrWhiteSpace(v)).GroupBy(v => v!.Trim()).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();

    private static string Times(int count) => count == 1 ? "raz" : "razy";
}
