using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace FinTeczka.Domain.Budget;

/// <summary>Wpłata albo wypłata na rachunku inwestycyjnym - jej odpowiednik na koncie bankowym to przelew własny, nie wydatek.</summary>
public readonly record struct InvestmentFlow(DateOnly Date, decimal AmountPln);

/// <summary>
/// Automatyczne rozpoznawanie rodzaju operacji bankowych: wydatek, wpływ albo przelew własny (między własnymi kontami lub na rachunek
/// inwestycyjny). Przelewy własne nie liczą się do wydatków - inaczej np. odkładanie na konto oszczędnościowe zawyżałoby średnią.
/// Operacji oznaczonych ręcznie nie zmienia; zapamiętane reguły użytkownika mają pierwszeństwo przed rozpoznawaniem automatycznym.
/// Przypadki niepewne zostawia analizatorowi (<see cref="BankTransferAnalyzer"/>), który pyta użytkownika.
/// </summary>
public static class BankTransactionClassifier
{
    /// <summary>
    /// Opisy i kategorie przelewów własnych (bez polskich znaków, małymi literami). Bez „przelew wewnętrzny” - w mBanku to przelew na
    /// dowolny rachunek w tym banku, także do obcej osoby (czynsz, pensja); przelewy między własnymi kontami mBank opisuje jako
    /// „przelew własny” i kategorią „Nieistotne”.
    /// </summary>
    private static readonly string[] TransferPhrases =
    [
        "przelew wlasny", "miedzy rachunkami", "miedzy wlasnymi", "transfer wlasny", "na wlasne konto", "own transfer",
        "between own accounts", "internal transfer", "nieistotne",
        // Zasilenie własnego konta (np. kartą z innego banku) - nie „doładowanie telefonu”, które jest wydatkiem.
        "account top-up", "account top up", "wallet top-up", "wallet top up", "doladowanie konta", "doladowanie rachunku", "doladowanie portfela",
        "zasilenie konta", "zasilenie portfela",
    ];

    /// <summary>
    /// Wypłata gotówki z bankomatu albo wpłata gotówki do banku (opis lub kategoria) - druga strona gotówki wpisanej ręcznie. Rdzenie słów
    /// (% jak we wzorcach reguł), bo banki odmieniają słowa: „wypłata w bankomacie”, „wypłata kartą z bankomatu”, „wpłata gotówkowa”.
    /// </summary>
    private static readonly string[] CashPhrases =
        ["bankomat%", "bankomac%", "atm", "wypla% gotowk%", "cash withdrawal", "wplatomat%", "wplatomac%", "wpla% gotowk%", "cash deposit"];

    internal static bool IsCashOperation(BankTransaction t)
    {
        var text = Normalize($"{t.Description} {t.Counterparty} {t.Category}");
        return t.CategoryKey == "other.cash" || CashPhrases.Any(p => ContainsKeyword(text, p));
    }

    /// <summary>
    /// Wymiana walut między własnymi subkontami (konto wielowalutowe, kantor banku): obie strony to przelew własny - także gdy są na jednym
    /// koncie albo w pliku jest tylko jedna z nich (wyciąg samego rachunku w euro). Opłata za wymianę zostaje wydatkiem.
    /// </summary>
    private static readonly string[] ExchangePhrases = ["currency exchange", "exchanged to", "exchanged from", "wymiana walut", "wymiana waluty"];

    private static readonly string[] FeeWords = ["fee", "oplata", "prowizja", "commission"];

    /// <summary>
    /// Płatność kartą na rzecz portfela, który użytkownik ma wśród kont (np. „ZEN.COM” w mBanku przy koncie ZEN) - to zasilenie własnego
    /// konta. Na koncie samego portfela ta nazwa oznacza jego opłaty, więc tam się nie liczy.
    /// </summary>
    private static readonly (string Phrase, BankKind Bank)[] WalletPhrases = [("zen.com", BankKind.Zen), ("zen com", BankKind.Zen)];

    /// <summary>Instytucje inwestycyjne - przelew do nich (albo od nich) to przeniesienie oszczędności, nie wydatek.</summary>
    private static readonly string[] InvestmentPhrases =
    [
        "xtb", "x-trade", "interactive brokers", "ibkr", "dm mbank", "emakler", "bossa", "dom maklerski", "biuro maklerskie", "trade republic",
        "degiro", "exante", "obligacje skarbowe", "obligacji skarbowych",
    ];

    /// <param name="bankAccountNumbers">Numery kont bankowych użytkownika (po identyfikatorze konta).</param>
    /// <param name="otherOwnNumbers">Pozostałe własne rachunki, np. maklerskie.</param>
    /// <param name="rules">Zapamiętane decyzje użytkownika (dowolna kolejność).</param>
    /// <param name="accountBanks">Banki kont użytkownika (po identyfikatorze konta) - do rozpoznania zasileń własnych portfeli.</param>
    public static void Classify(IReadOnlyList<BankTransaction> transactions, IReadOnlyDictionary<Guid, string?> bankAccountNumbers,
        IEnumerable<string?> otherOwnNumbers, IReadOnlyList<InvestmentFlow> investmentFlows, IEnumerable<BankRule>? rules = null,
        IReadOnlyDictionary<Guid, BankKind>? accountBanks = null)
    {
        var banks = accountBanks ?? new Dictionary<Guid, BankKind>();
        var ownBanks = banks.Values.ToHashSet();
        var bankNumbers = bankAccountNumbers.ToDictionary(p => p.Key, p => Digits(p.Value));
        var others = otherOwnNumbers.Select(Digits).Where(d => d.Length >= 8).ToList();
        var ordered = BankRule.InOrder(rules ?? []);
        var byRule = new HashSet<BankTransaction>();
        foreach (var t in transactions.Where(t => !t.KindSetByUser))
        {
            if (ordered.FirstOrDefault(r => r.Matches(t)) is { } rule)
            {
                t.Kind = rule.KindFor(t);
                byRule.Add(t);
            }
        }

        // Dalej tylko operacje bez decyzji użytkownika - ani przy operacji, ani w regule.
        var automatic = transactions.Where(t => !t.KindSetByUser && !byRule.Contains(t)).ToList();
        foreach (var t in automatic)
        {
            var text = Normalize($"{t.Description} {t.Counterparty} {t.Category}");
            var counterAccount = Digits(t.CounterpartyAccount);
            // Numer innego własnego konta po drugiej stronie - pełny albo końcówka (co najmniej 8 cyfr; IBAN i NRB mają te same cyfry).
            // Numer konta, na którym jest operacja, się nie liczy (niektóre banki podają w pliku oba rachunki).
            var own = bankNumbers.Where(p => p.Key != t.BankAccountId).Select(p => p.Value).Where(d => d.Length >= 8).Concat(others);
            var toOwnAccount = counterAccount.Length >= 8 && !(bankNumbers.GetValueOrDefault(t.BankAccountId) is { Length: >= 8 } self && SameAccount(self, counterAccount))
                               && own.Any(o => SameAccount(o, counterAccount));
            var walletTopUp = WalletPhrases.Any(w => ownBanks.Contains(w.Bank) && banks.GetValueOrDefault(t.BankAccountId) != w.Bank && ContainsWord(text, w.Phrase));
            var exchange = ExchangePhrases.Any(text.Contains) && !FeeWords.Any(f => ContainsWord(text, f));
            t.Kind = toOwnAccount || walletTopUp || exchange || TransferPhrases.Any(text.Contains) || InvestmentPhrases.Any(p => ContainsWord(text, p))
                ? BankTransactionKind.Transfer
                : t.Amount < 0 ? BankTransactionKind.Expense : BankTransactionKind.Income;
        }

        // Ta sama kwota wychodzi z jednego własnego konta i wpływa na drugie w ciągu 3 dni - przelew własny po obu stronach. Stroną pary
        // może być operacja już uznana za przelew własny (np. „przelew własny” albo zasilenie tylko w opisie jednej strony) - wtedy druga
        // strona też nim jest.
        // Przelew własny wpisany ręcznie nie jest pewną stroną pary - inaczej np. wpłata gotówki do portfela zamieniała w przelew własny
        // dowolny wydatek z wyciągu w tej samej kwocie (płatność kartą) i znikał on z sum; łączy się tylko z wypłatą gotówki (niżej).
        var open = automatic.ToHashSet();
        var paired = new HashSet<BankTransaction>();
        bool Pairable(BankTransaction t) => open.Contains(t) || t.Kind == BankTransactionKind.Transfer && !t.IsManual;
        var inflows = transactions.Where(t => t.Amount > 0 && Pairable(t)).ToList();
        foreach (var outflow in transactions.Where(t => t.Amount < 0 && Pairable(t)).OrderBy(t => t.Date))
        {
            var pair = inflows.Where(i => i.BankAccountId != outflow.BankAccountId && i.Amount == -outflow.Amount && i.Currency == outflow.Currency
                                          && Math.Abs(i.Date.DayNumber - outflow.Date.DayNumber) <= PairDays
                                          && (open.Contains(outflow) && outflow.Kind != BankTransactionKind.Transfer
                                              || open.Contains(i) && i.Kind != BankTransactionKind.Transfer
                                              || outflow.Kind == BankTransactionKind.Transfer && i.Kind == BankTransactionKind.Transfer))
                .MinBy(i => Math.Abs(i.Date.DayNumber - outflow.Date.DayNumber));
            if (pair is null)
            {
                continue;
            }

            foreach (var side in new[] { outflow, pair }.Where(open.Contains))
            {
                side.Kind = BankTransactionKind.Transfer;
            }

            inflows.Remove(pair);
            paired.UnionWith([outflow, pair]);
        }

        // Gotówka wpisana ręcznie na konto gotówkowe (przelew własny) i wypłata z bankomatu z wyciągu (albo wpłata gotówki do banku)
        // w tej samej kwocie w ciągu 3 dni - wypłata też jest przelewem własnym, więc wydatki z tej gotówki nie liczą się dwa razy.
        foreach (var manual in transactions.Where(t => t.IsManual && t.Kind == BankTransactionKind.Transfer && !paired.Contains(t)).OrderBy(t => t.Date))
        {
            var cash = automatic.Where(o => o.Kind != BankTransactionKind.Transfer && !paired.Contains(o) && o.BankAccountId != manual.BankAccountId
                                            && o.Amount == -manual.Amount && o.Currency == manual.Currency
                                            && Math.Abs(o.Date.DayNumber - manual.Date.DayNumber) <= PairDays && IsCashOperation(o))
                .MinBy(o => Math.Abs(o.Date.DayNumber - manual.Date.DayNumber));
            if (cash is not null)
            {
                cash.Kind = BankTransactionKind.Transfer;
                paired.UnionWith([manual, cash]);
            }
        }

        // Zasilenie konta w innej walucie: jedna strona już jest przelewem własnym (np. „zasilenie konta”, „account top-up”), druga to ta
        // sama wartość w złotych (z dokładnością kursów banku i NBP) w przeciwną stronę na innym własnym koncie w ciągu 3 dni.
        foreach (var anchor in transactions.Where(t => t.Kind == BankTransactionKind.Transfer && !t.IsManual && t.AmountPln is not null && !paired.Contains(t))
                     .OrderBy(t => t.Date))
        {
            var value = Math.Abs(anchor.AmountPln!.Value);
            var partner = automatic.Where(o => o.Kind != BankTransactionKind.Transfer && !paired.Contains(o) && o.BankAccountId != anchor.BankAccountId
                                               && o.Currency != anchor.Currency && Math.Sign(o.Amount) == -Math.Sign(anchor.Amount)
                                               && o.AmountPln is { } pln && Math.Abs(Math.Abs(pln) - value) <= BankTransferAnalyzer.CurrencyTolerance * value
                                               && Math.Abs(o.Date.DayNumber - anchor.Date.DayNumber) <= PairDays)
                .MinBy(o => Math.Abs(o.Date.DayNumber - anchor.Date.DayNumber));
            if (partner is not null)
            {
                partner.Kind = BankTransactionKind.Transfer;
                paired.UnionWith([anchor, partner]);
            }
        }

        // Wpłata na rachunek inwestycyjny (albo wypłata z niego) w tej samej kwocie w ciągu 5 dni - pierwsza pasująca w kolejności przepływów
        // (przepływy pogrupowane po kwocie: bez przeglądania wszystkich przy każdej operacji).
        var flows = investmentFlows.GroupBy(f => f.AmountPln).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var t in automatic.Where(t => t.Kind != BankTransactionKind.Transfer && t.AmountPln is not null))
        {
            if (flows.TryGetValue(-t.AmountPln!.Value, out var sameAmount)
                && sameAmount.FindIndex(f => Math.Abs(f.Date.DayNumber - t.Date.DayNumber) <= 5) is var match and >= 0)
            {
                t.Kind = BankTransactionKind.Transfer;
                sameAmount.RemoveAt(match);
            }
        }
    }

    /// <summary>Przelew między własnymi kontami w tej samej kwocie - najwyżej tyle dni między obciążeniem a uznaniem (dalsze pyta analizator).</summary>
    public const int PairDays = 3;

    public static string Digits(string? value) => new((value ?? string.Empty).Where(char.IsAsciiDigit).ToArray());

    /// <summary>Ten sam rachunek: jeden numer jest końcówką drugiego (IBAN i NRB mają te same cyfry, banki podają też same końcówki).</summary>
    public static bool SameAccount(string a, string b) => a.EndsWith(b, StringComparison.Ordinal) || b.EndsWith(a, StringComparison.Ordinal);

    /// <summary>Małe litery bez polskich znaków - porównania odporne na kodowanie i wielkość liter w plikach banków.</summary>
    public static string Normalize(string? value) => string.IsNullOrEmpty(value) ? string.Empty : NormalizeSimple(value) ?? NormalizeUnicode(value);

    /// <summary>Litera polska bez znaku diakrytycznego (jak po rozkładzie Unicode w <see cref="NormalizeUnicode"/>); '\0' - inny znak.</summary>
    private static char PolishBase(char c) => c switch
    {
        'ą' or 'Ą' => 'a', 'ć' or 'Ć' => 'c', 'ę' or 'Ę' => 'e', 'ł' or 'Ł' => 'l', 'ń' or 'Ń' => 'n', 'ó' or 'Ó' => 'o', 'ś' or 'Ś' => 's',
        'ź' or 'Ź' or 'ż' or 'Ż' => 'z', _ => '\0',
    };

    /// <summary>
    /// Szybka ścieżka dla tekstu z samych znaków ASCII i polskich liter (opisy operacji bankowych - tysiące przy każdym rozpoznawaniu): wynik
    /// taki sam jak <see cref="NormalizeUnicode"/>, ale bez rozkładu Unicode i kopii pośrednich. Null - inny znak, tekst idzie ścieżką ogólną.
    /// </summary>
    private static string? NormalizeSimple(string value)
    {
        var buffer = value.Length <= 512 ? stackalloc char[value.Length] : new char[value.Length];
        var length = 0;
        var space = false;
        foreach (var c in value)
        {
            char mapped;
            if (c < 128)
            {
                if (char.IsWhiteSpace(c))
                {
                    space = length > 0; // odstępy na początku znikają, kilka pod rząd - jeden
                    continue;
                }

                mapped = char.IsAsciiLetterUpper(c) ? (char)(c + ('a' - 'A')) : c;
            }
            else if ((mapped = PolishBase(c)) == '\0')
            {
                return null;
            }

            if (space)
            {
                buffer[length++] = ' ';
                space = false;
            }

            buffer[length++] = mapped;
        }

        return new string(buffer[..length]);
    }

    private static string NormalizeUnicode(string value)
    {
        var decomposed = value.ToLowerInvariant().Replace('ł', 'l').Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed.Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark))
        {
            sb.Append(char.IsWhiteSpace(c) ? ' ' : c);
        }

        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>Znak „dowolny ciąg znaków” we wzorcach reguł (jak w SQL LIKE): „spotify%” łapie też „spotifyab”.</summary>
    public const char Wildcard = '%';

    private static readonly ConcurrentDictionary<(string Pattern, bool WholeWord), Regex> WildcardPatterns = new();

    /// <summary>Znaczące znaki wzorca tekstowego - litery i cyfry, bez % i odstępów (reguła wymaga co najmniej 3).</summary>
    public static int PatternLength(string? pattern) => Normalize(pattern).Count(char.IsLetterOrDigit);

    /// <summary>
    /// Wzorzec reguły w tekście operacji (porównanie bez wielkości liter i polskich znaków): bez % - fragment tekstu, a przy
    /// <paramref name="wholeWord"/> całe słowa; % - dowolny ciąg znaków, granica słowa obowiązuje tylko na końcach bez % („spotify%” - słowo
    /// zaczynające się od „spotify”, „%fy” - kończące się na „fy”, „przelew%anna” - z czymkolwiek pomiędzy).
    /// </summary>
    public static bool MatchesText(string? text, string pattern, bool wholeWord) =>
        PatternLength(pattern) > 0 && FindIn(Normalize(text), Normalize(pattern), wholeWord) is not null;

    /// <summary>
    /// Miejsce wzorca w oryginalnym tekście (do zaznaczenia w podglądzie reguły) - porównanie jak w regułach (<see cref="MatchesText"/>).
    /// Null - wzorzec nie występuje.
    /// </summary>
    public static (int Start, int Length)? FindMatch(string? text, string pattern, bool wholeWord)
    {
        var word = Normalize(pattern);
        if (string.IsNullOrEmpty(text) || PatternLength(word) == 0)
        {
            return null;
        }

        // Tekst znormalizowany znak po znaku z odwzorowaniem na pozycje w oryginale (litera z ogonkiem zostaje jedną literą). Para zastępcza
        // (np. emoji) to jeden znak - normalizacja samej połowy rzucała wyjątek i wywracała podgląd dopasowań na stronie Wydatków.
        var normalized = new StringBuilder(text.Length);
        var starts = new List<int>(text.Length);
        var ends = new List<int>(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                if (normalized.Length > 0 && normalized[^1] != ' ')
                {
                    normalized.Append(' ');
                    starts.Add(i);
                    ends.Add(i);
                }

                continue;
            }

            var length = char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
            var unit = text.Substring(i, length);
            var folded = char.IsSurrogate(text[i]) && length == 1 ? unit : unit.ToLowerInvariant().Replace('ł', 'l').Normalize(NormalizationForm.FormD);
            foreach (var c in folded)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                {
                    normalized.Append(c);
                    starts.Add(i);
                    ends.Add(i + length - 1);
                }
            }

            i += length - 1;
        }

        if (FindIn(normalized.ToString(), word, wholeWord) is not { Length: > 0 } found)
        {
            return null;
        }

        var (start, end) = (starts[found.Start], ends[found.Start + found.Length - 1]);
        return (start, end - start + 1);
    }

    /// <summary>Pierwsze wystąpienie znormalizowanego wzorca w znormalizowanym tekście.</summary>
    private static (int Start, int Length)? FindIn(string haystack, string word, bool wholeWord)
    {
        if (word.Contains(Wildcard, StringComparison.Ordinal))
        {
            var match = WildcardPatterns.GetOrAdd((word, wholeWord), key => WildcardRegex(key.Pattern, key.WholeWord)).Match(haystack);
            return match.Success ? (match.Index, match.Length) : null;
        }

        for (var at = haystack.IndexOf(word, StringComparison.Ordinal); at >= 0; at = haystack.IndexOf(word, at + 1, StringComparison.Ordinal))
        {
            var whole = (at == 0 || !char.IsLetterOrDigit(haystack[at - 1])) && (at + word.Length >= haystack.Length || !char.IsLetterOrDigit(haystack[at + word.Length]));
            if (!wholeWord || whole)
            {
                return (at, word.Length);
            }
        }

        return null;
    }

    /// <summary>
    /// % w środku - dowolny ciąg znaków; % na początku albo końcu - reszta słowa (zaznaczenie obejmuje całe słowo, np. „spotifyab”), bez granicy
    /// słowa po tej stronie.
    /// </summary>
    private static Regex WildcardRegex(string word, bool wholeWord)
    {
        var core = string.Join(".*?", word.Trim(Wildcard).Split(Wildcard).Select(Regex.Escape));
        var start = word[0] == Wildcard ? "[^ ]*" : wholeWord ? @"(?<![\p{L}\p{N}])" : string.Empty;
        var end = word[^1] == Wildcard ? "[^ ]*" : wholeWord ? @"(?![\p{L}\p{N}])" : string.Empty;
        return new Regex(start + core + end, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
    }

    /// <summary>Fraza jako osobne słowo (np. „xtb”, ale nie fragment innego wyrazu).</summary>
    public static bool ContainsWord(string text, string phrase)
    {
        for (var i = text.IndexOf(phrase, StringComparison.Ordinal); i >= 0; i = text.IndexOf(phrase, i + 1, StringComparison.Ordinal))
        {
            var before = i == 0 || !char.IsLetterOrDigit(text[i - 1]);
            var after = i + phrase.Length >= text.Length || !char.IsLetterOrDigit(text[i + phrase.Length]);
            if (before && after)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Słowo kluczowe z wbudowanych list (bez polskich znaków) w znormalizowanym tekście: całe słowa jak <see cref="ContainsWord"/>, a % jak we
    /// wzorcach reguł - „bankomat%” to słowo zaczynające się od „bankomat” („bankomatu”, „bankomatowa”), „wypla% gotowk%” - z czymkolwiek pomiędzy.
    /// </summary>
    public static bool ContainsKeyword(string text, string keyword) => FindIn(text, keyword, wholeWord: true) is not null;
}

/// <summary>Wydatki i wpływy w miesiącu (w złotych) z podziałem na kategorie (klucz <see cref="BudgetCategories"/>; pusty - bez kategorii).</summary>
public sealed record MonthlyBudget(int Year, int Month, decimal Expenses, decimal Income, int Operations, IReadOnlyDictionary<string, decimal> ExpensesByCategory,
    IReadOnlyDictionary<string, decimal>? IncomeByCategory = null)
{
    public DateOnly Start => new(Year, Month, 1);
}

/// <summary>Okres zestawień porównawczych.</summary>
public enum BudgetPeriod
{
    Month = 0,
    Quarter = 1,
    Year = 2,
}

/// <summary>Okres: rok i numer miesiąca (1-12), kwartału (1-4) albo 0 dla całego roku.</summary>
public readonly record struct PeriodKey(BudgetPeriod Kind, int Year, int Number) : IComparable<PeriodKey>
{
    public static PeriodKey Of(BudgetPeriod kind, DateOnly date) => kind switch
    {
        BudgetPeriod.Month => new(kind, date.Year, date.Month),
        BudgetPeriod.Quarter => new(kind, date.Year, (date.Month + 2) / 3),
        _ => new(kind, date.Year, 0),
    };

    /// <summary>Poprzedni okres (dla roku - rok wcześniej).</summary>
    public PeriodKey Previous => Kind switch
    {
        BudgetPeriod.Month => Number == 1 ? new(Kind, Year - 1, 12) : new(Kind, Year, Number - 1),
        BudgetPeriod.Quarter => Number == 1 ? new(Kind, Year - 1, 4) : new(Kind, Year, Number - 1),
        _ => new(Kind, Year - 1, 0),
    };

    /// <summary>Następny okres.</summary>
    public PeriodKey Next => Kind switch
    {
        BudgetPeriod.Month => Number == 12 ? new(Kind, Year + 1, 1) : new(Kind, Year, Number + 1),
        BudgetPeriod.Quarter => Number == 4 ? new(Kind, Year + 1, 1) : new(Kind, Year, Number + 1),
        _ => new(Kind, Year + 1, 0),
    };

    /// <summary>Ten sam okres rok wcześniej (porównanie rok do roku).</summary>
    public PeriodKey YearBefore => this with { Year = Year - 1 };

    public DateOnly Start => Kind switch
    {
        BudgetPeriod.Month => new(Year, Number, 1),
        BudgetPeriod.Quarter => new(Year, Number * 3 - 2, 1),
        _ => new(Year, 1, 1),
    };

    public DateOnly End => Kind switch
    {
        BudgetPeriod.Month => Start.AddMonths(1).AddDays(-1),
        BudgetPeriod.Quarter => Start.AddMonths(3).AddDays(-1),
        _ => new(Year, 12, 31),
    };

    public string Label => Kind switch
    {
        BudgetPeriod.Month => $"{Number:00}.{Year}",
        BudgetPeriod.Quarter => $"{new[] { "I", "II", "III", "IV" }[Number - 1]} kw. {Year}",
        _ => Year.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    public int CompareTo(PeriodKey other) => (Year, Number).CompareTo((other.Year, other.Number));

    public static bool operator <(PeriodKey left, PeriodKey right) => left.CompareTo(right) < 0;
    public static bool operator <=(PeriodKey left, PeriodKey right) => left.CompareTo(right) <= 0;
    public static bool operator >(PeriodKey left, PeriodKey right) => left.CompareTo(right) > 0;
    public static bool operator >=(PeriodKey left, PeriodKey right) => left.CompareTo(right) >= 0;
}

/// <summary>Średnie miesięczne w roku - z miesięcy, w których są operacje (rok niepełny albo z przerwami w imporcie - mniej miesięcy).</summary>
public sealed record YearlyBudget(int Year, int Months, decimal AverageExpenses, decimal AverageIncome, decimal TotalExpenses, decimal TotalIncome);

public static class BudgetCalculator
{
    /// <summary>
    /// Kwota wydatku w złotych liczona do budżetu (dodatnia): bez części pokrytej przez innych; null - operacja nie jest wydatkiem
    /// albo nie ma kursu.
    /// </summary>
    public static decimal? Spent(BankTransaction t)
    {
        if (t.Kind != BankTransactionKind.Expense || t.AmountPln is not { } pln)
        {
            return null;
        }

        var amount = Math.Abs(t.Amount);
        var covered = Math.Clamp((t.CoveredAmount ?? 0m) + (t.RefundedAmount ?? 0m), 0m, amount); // pokryte przez innych i zwrócone
        return covered == 0m || amount == 0m ? -pln : Math.Round(-pln * (amount - covered) / amount, 2);
    }

    /// <summary>
    /// Operacja wyznacza miesiąc z operacjami (do średnich): z kwotą w złotych i nie wpisana ręcznie jako przelew własny albo pominięta (np. dawno
    /// wypłacona gotówka wpłacona do portfela nie dodaje miesiąca bez wydatków). Ten sam warunek w podsumowaniu i w zestawieniu kategorii.
    /// </summary>
    public static bool MarksMonth(BankTransaction t) =>
        t.AmountPln is not null && !(t.IsManual && t.Kind is BankTransactionKind.Transfer or BankTransactionKind.Excluded);

    /// <summary>
    /// Miesiące z operacjami (<see cref="MarksMonth"/>), od najstarszego. Operacje bez kwoty w złotych (brak kursu) są pomijane;
    /// <paramref name="counts"/> - które wydatki i wpływy liczą się do sum (np. tylko wybrane kategorie).
    /// </summary>
    public static IReadOnlyList<MonthlyBudget> Monthly(IEnumerable<BankTransaction> transactions, Func<BankTransaction, bool>? counts = null) =>
        transactions.Where(MarksMonth)
            .GroupBy(t => (t.Date.Year, t.Date.Month))
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                var expenses = g.Where(t => t.Kind == BankTransactionKind.Expense && (counts is null || counts(t))).ToList();
                var income = g.Where(t => t.Kind == BankTransactionKind.Income && (counts is null || counts(t))).ToList();
                return new MonthlyBudget(g.Key.Year, g.Key.Month,
                    expenses.Sum(t => Spent(t)!.Value),
                    income.Sum(t => t.AmountPln!.Value),
                    g.Count(),
                    expenses.GroupBy(t => t.CategoryKey ?? BudgetCategories.None).ToDictionary(c => c.Key, c => c.Sum(t => Spent(t)!.Value)),
                    income.GroupBy(t => t.CategoryKey ?? BudgetCategories.None).ToDictionary(c => c.Key, c => c.Sum(t => t.AmountPln!.Value)));
            })
            .ToList();

    /// <summary>
    /// Linia trendu (regresja liniowa metodą najmniejszych kwadratów) - wartość trendu w każdym punkcie; null, gdy punktów jest mniej niż dwa
    /// albo wszystkie mają to samo x. <paramref name="points"/> - x może mieć przerwy (np. numer miesiąca, gdy brakuje miesięcy bez operacji).
    /// </summary>
    public static IReadOnlyList<decimal>? LinearTrend(IReadOnlyList<(double X, decimal Y)> points)
    {
        if (points.Count < 2)
        {
            return null;
        }

        var meanX = points.Average(p => p.X);
        var meanY = points.Average(p => (double)p.Y);
        var spread = points.Sum(p => (p.X - meanX) * (p.X - meanX));
        if (spread == 0)
        {
            return null;
        }

        var slope = points.Sum(p => (p.X - meanX) * ((double)p.Y - meanY)) / spread;
        return points.Select(p => Math.Round((decimal)(meanY + slope * (p.X - meanX)), 2)).ToList();
    }

    public static IReadOnlyList<YearlyBudget> Yearly(IReadOnlyList<MonthlyBudget> months) =>
        months.GroupBy(m => m.Year)
            .OrderByDescending(g => g.Key)
            .Select(g =>
            {
                var expenses = g.Sum(m => m.Expenses);
                var income = g.Sum(m => m.Income);
                var count = g.Count();
                return new YearlyBudget(g.Key, count, Math.Round(expenses / count, 2), Math.Round(income / count, 2), expenses, income);
            })
            .ToList();

    /// <summary>
    /// Wydatki w okresach z podziałem według <paramref name="keyOf"/> (np. grupa albo kategoria) - do wykresów porównawczych; tylko wydatki,
    /// które liczą się według <paramref name="counts"/>, bez części pokrytych przez innych.
    /// </summary>
    public static IReadOnlyDictionary<PeriodKey, IReadOnlyDictionary<string, decimal>> ExpensesByPeriod(IEnumerable<BankTransaction> transactions,
        BudgetPeriod period, Func<BankTransaction, string> keyOf, Func<BankTransaction, bool>? counts = null) =>
        transactions.Where(t => Spent(t) is not null && (counts is null || counts(t)))
            .GroupBy(t => PeriodKey.Of(period, t.Date))
            .ToDictionary(g => g.Key, g => (IReadOnlyDictionary<string, decimal>)g.GroupBy(keyOf).ToDictionary(k => k.Key, k => k.Sum(t => Spent(t)!.Value)));

    /// <summary>Ostatnie 12 pełnych miesięcy przed bieżącym (tylko te z operacjami); null - brak danych.</summary>
    public static YearlyBudget? LastTwelveMonths(IReadOnlyList<MonthlyBudget> months, DateOnly today)
    {
        var end = new DateOnly(today.Year, today.Month, 1);
        var window = months.Where(m => m.Start < end && m.Start >= end.AddMonths(-12)).ToList();
        if (window.Count == 0)
        {
            return null;
        }

        var expenses = window.Sum(m => m.Expenses);
        var income = window.Sum(m => m.Income);
        return new YearlyBudget(end.AddMonths(-1).Year, window.Count, Math.Round(expenses / window.Count, 2), Math.Round(income / window.Count, 2), expenses, income);
    }
}
