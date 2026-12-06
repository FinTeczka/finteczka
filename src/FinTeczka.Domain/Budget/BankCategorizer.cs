using System.Text.RegularExpressions;

namespace FinTeczka.Domain.Budget;

/// <summary>
/// Automatyczne kategorie operacji (bez kategorii ustawionych ręcznie): reguły kategorii użytkownika, potem kategoria banku
/// (np. mBanku), potem znani sprzedawcy, na końcu ogólne kategorie banku („… - inne”). Kategoria musi pasować do kierunku operacji -
/// wydatki do obciążeń, wpływy do uznań.
/// </summary>
public static class BankCategorizer
{
    /// <summary>Ogólne określenia z opisów operacji (bez polskich znaków) - nie wskazują sprzedawcy, pomijane przy szukaniu podobnych.</summary>
    private static readonly string[] GenericPhrases =
    [
        "zakup przy uzyciu karty", "platnosc karta kredytowa", "platnosc karta", "transakcja karta", "operacja karta", "card payment", "card purchase",
        "przelew zewnetrzny wychodzacy", "przelew zewnetrzny przychodzacy", "przelew wewnetrzny wychodzacy", "przelew wewnetrzny przychodzacy",
        "przelew na telefon", "przelew srodkow", "zlecenie stale", "polecenie zaplaty", "incoming transfer from", "outgoing transfer to",
        "p2p-wychodzacy", "p2p-przychodzacy",
    ];

    /// <summary>Części adresów stron bez nazwy sprzedawcy (domeny najwyższego poziomu, typowe przedrostki).</summary>
    private static readonly HashSet<string> DomainNoise =
    [
        "www", "pl", "com", "eu", "net", "org", "info", "biz", "io", "de", "uk", "co", "ebok", "e-bok", "m", "pay", "sklep", "shop", "app", "online", "secure",
    ];

    /// <summary>
    /// Słowa, które nie są nazwą sprzedawcy - pomijane. Krótkie słowa z opisów (przyimki, spójniki, skróty jak „nr” i „ul”) nie są też krótką
    /// marką, więc wzorcem zostaje dalsze słowo („Przelew od Anna Testowa” → „anna testowa”, „To Jan Kowalski” → „jan kowalski”).
    /// </summary>
    private static readonly HashSet<string> StopWords =
    [
        "zakup", "platnosc", "payment", "purchase", "przelew", "transfer", "blik", "pos", "visa", "mastercard", "debit", "credit", "from", "card",
        "sklep", "market", "supermarket", "the", "www", "com", "sp", "zoo", "spolka", "z", "o", "oo", "sa", "ul", "pl", "uab", "ltd", "gmbh", "inc", "srl",
        "a", "i", "u", "w", "we", "ze", "do", "od", "na", "za", "po", "np", "tj", "nr", "al", "os", "r", "zl", "gr", "dn", "fv",
        "to", "of", "at", "in", "on", "by", "an", "id", "no",
    ];

    /// <summary>
    /// Popularne imiona (bez polskich znaków) - przelew do osoby rozpoznaje się po imieniu z nazwiskiem, bo samo imię pasowałoby do każdej
    /// osoby o tym imieniu. Bez imion, które są też nazwami marek (np. Lech).
    /// </summary>
    private static readonly HashSet<string> FirstNames =
    [
        "anna", "maria", "katarzyna", "malgorzata", "agnieszka", "barbara", "ewa", "krystyna", "elzbieta", "magdalena", "joanna", "zofia", "aleksandra",
        "monika", "teresa", "danuta", "natalia", "julia", "karolina", "marta", "beata", "dorota", "halina", "jadwiga", "janina", "iwona", "jolanta",
        "grazyna", "irena", "alicja", "justyna", "renata", "ewelina", "paulina", "sylwia", "agata", "patrycja", "wiktoria", "izabela", "kinga", "emilia",
        "hanna", "weronika", "martyna", "gabriela", "urszula", "lucyna", "wanda", "stanislawa", "helena", "oliwia", "amelia", "zuzanna", "maja", "lena",
        "laura", "nikola", "klaudia", "dominika", "angelika", "edyta", "mariola", "bozena", "kamila", "marzena", "wioletta", "anita", "milena", "sandra",
        "roksana", "daria", "adrianna", "aneta", "kornelia", "ilona", "lidia", "genowefa", "wieslawa", "czeslawa", "regina", "jagoda", "antonina",
        "michalina", "aurelia", "ksenia",
        "piotr", "krzysztof", "andrzej", "tomasz", "pawel", "jan", "michal", "marcin", "jakub", "adam", "marek", "lukasz", "grzegorz", "mateusz",
        "wojciech", "mariusz", "dariusz", "zbigniew", "jerzy", "maciej", "rafal", "robert", "kamil", "jozef", "janusz", "tadeusz", "stanislaw", "jacek",
        "ryszard", "kazimierz", "henryk", "szymon", "damian", "sebastian", "artur", "bartosz", "daniel", "karol", "przemyslaw", "slawomir", "roman",
        "dawid", "waldemar", "wieslaw", "patryk", "filip", "leszek", "sylwester", "zdzislaw", "edward", "mieczyslaw", "bogdan", "hubert", "adrian",
        "kacper", "antoni", "aleksander", "franciszek", "wiktor", "igor", "oskar", "mikolaj", "stefan", "wladyslaw", "ireneusz", "arkadiusz", "norbert",
        "konrad", "emil", "krystian", "radoslaw", "witold", "eugeniusz", "bronislaw", "czeslaw", "boguslaw", "jaroslaw", "miroslaw", "zenon", "julian",
        "marian", "ignacy", "tymon", "borys", "gabriel", "oliwer", "nikodem", "fabian", "cezary", "dominik", "lucjan", "maksymilian", "bartlomiej",
        "sergiusz", "eryk", "ksawery",
    ];

    /// <param name="rules">Reguły kategorii użytkownika (dowolna kolejność - rachunki przed opisem, nowsza przed starszą).</param>
    /// <param name="categories">Kategorie istniejące (wbudowane i własne) - reguła wskazująca usuniętą kategorię się nie liczy.</param>
    public static void Categorize(IReadOnlyList<BankTransaction> transactions, IEnumerable<BankCategoryRule> rules, IReadOnlyList<BudgetCategory> categories)
    {
        var byKey = categories.ToDictionary(c => c.Key);
        var ordered = rules.Where(r => byKey.ContainsKey(r.CategoryKey))
            .OrderBy(r => r.Match == BankRuleMatch.CounterpartyAccount ? 0 : 1).ThenByDescending(r => r.CreatedAtUtc).ToList();
        foreach (var t in transactions.Where(t => !t.CategorySetByUser))
        {
            t.CategoryKey = ordered.FirstOrDefault(r => BudgetCategories.Fits(byKey[r.CategoryKey], t) && r.Matches(t))?.CategoryKey
                            ?? FromBank(t, byKey, generic: false) ?? FromKeywords(t, byKey) ?? FromBank(t, byKey, generic: true);
        }
    }

    /// <param name="generic">Ogólna kategoria banku („Wpływy - inne”) - słabsza niż znany opis operacji (np. „WYNAGRODZENIE”).</param>
    private static string? FromBank(BankTransaction t, IReadOnlyDictionary<string, BudgetCategory> byKey, bool generic)
    {
        var name = BankTransactionClassifier.Normalize(t.Category);
        return IsGenericBankCategory(name) == generic && BudgetCategories.BankCategoryMap.TryGetValue(name, out var key)
               && byKey.TryGetValue(key, out var category) && BudgetCategories.Fits(category, t)
            ? key
            : null;
    }

    /// <summary>Kategoria banku bez treści („Bez kategorii”, „… - inne”) - nie podpowiada nic konkretnego.</summary>
    public static bool IsGenericBankCategory(string? bankCategory)
    {
        var name = BankTransactionClassifier.Normalize(bankCategory);
        return name.Length == 0 || name == "bez kategorii" || name == "inne" || name.EndsWith(" inne", StringComparison.Ordinal);
    }

    private static string? FromKeywords(BankTransaction t, IReadOnlyDictionary<string, BudgetCategory> byKey)
    {
        var text = BankTransactionClassifier.Normalize($"{t.Description} {t.Counterparty}");
        return BudgetCategories.Keywords
            .FirstOrDefault(k => byKey.TryGetValue(k.Key, out var category) && BudgetCategories.Fits(category, t)
                                 && k.Words.Any(w => BankTransactionClassifier.ContainsKeyword(text, w)))
            .Key;
    }

    /// <summary>
    /// Wzorzec „podobnych operacji” do reguły kategorii: rachunek kontrahenta (np. indywidualny rachunek do opłat za prąd), a bez niego
    /// pierwsze znaczące słowo z nazwy kontrahenta albo opisu - np. „CARD PAYMENT Allegro Poznan” → „allegro”, a przy osobie imię z nazwiskiem
    /// („Anna Kowalska” → „anna kowalska”). Null - nie da się wskazać (także osoba podana samym imieniem i marka z mniej niż 3 literami).
    /// </summary>
    public static (BankRuleMatch Match, string Pattern)? SimilarPattern(BankTransaction t) => MerchantPattern(t, withShortBrand: false);

    /// <summary>
    /// Tożsamość sprzedawcy do porównania zakupu ze zwrotem (<see cref="BankRefundMatcher"/>): jak <see cref="SimilarPattern"/>, a przy marce
    /// z mniej niż 3 literami („BP”, „H&amp;M”, „H &amp; M”, „C&amp;A”) - sama marka. Reguła kategorii z taką marką łapałaby przypadkowe operacje
    /// (dlatego wzorzec podobnych jej nie daje), a zwrot porównuje się tylko z wcześniejszymi zakupami i marka musi być w nim całym słowem.
    /// </summary>
    public static (BankRuleMatch Match, string Pattern)? MerchantIdentity(BankTransaction t) => MerchantPattern(t, withShortBrand: true);

    private static (BankRuleMatch Match, string Pattern)? MerchantPattern(BankTransaction t, bool withShortBrand)
    {
        if (BankTransactionClassifier.Digits(t.CounterpartyAccount) is { Length: >= 10 } account)
        {
            return (BankRuleMatch.CounterpartyAccount, account);
        }

        // Kontrahent bez wzorca (samo imię, krótka marka jak „H&M”) - słowo z opisu (np. miasto) dotyczyłoby kogoś innego albo byłoby za ogólne.
        var word = Merchant(t.Counterparty, out var personWithoutSurname, out var brand);
        if (word is null && !personWithoutSurname && brand is null)
        {
            word = Merchant(t.Description, out _, out brand);
        }

        word ??= withShortBrand && BankTransactionClassifier.PatternLength(brand) > 0 ? brand : null;
        return word is null ? null : (BankRuleMatch.Text, word);
    }

    /// <summary>
    /// Pierwsze słowo, które może być nazwą sprzedawcy: bez ogólnych określeń, liczb, numerów kart i form prawnych; z adresu strony - nazwa
    /// domeny (ebok.myorlen.pl → myorlen, allegro.pl → allegro); imię - razem z nazwiskiem (samo imię bez nazwiska - null); marka z mniej
    /// niż 3 literami („BP”, „H &amp; M”) - null, a nie kolejne słowo.
    /// </summary>
    public static string? MerchantWord(string? text) => Merchant(text, out _, out _);

    private static readonly Regex ShortBrandParts =
        new(@"(?<![\p{L}\p{N}&])(\p{L}) ?& ?(\p{L})(?![\p{L}\p{N}&])", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));

    /// <summary>
    /// Krótka marka z „&amp;” zapisana ze spacjami jako jedno słowo („h &amp; m” → „h&amp;m”, tak jak bez spacji) - w tekście znormalizowanym
    /// (<see cref="BankTransactionClassifier.Normalize"/>). Tylko pojedyncze litery, więc złączona marka zostaje krótką marką (wzorzec podobnych
    /// operacji się nie zmienia), a „at &amp; t” czy „smith &amp; wesson” zostają bez zmian - reguła ze złączonym słowem nie pasowałaby do opisu.
    /// </summary>
    internal static string JoinShortBrands(string normalized) => ShortBrandParts.Replace(normalized, "$1&$2");

    /// <param name="shortBrand">Pierwszym słowem jest marka z mniej niż 3 literami (np. „h&amp;m”) - reguła tekstowa jej nie złapie.</param>
    private static string? Merchant(string? text, out bool personWithoutSurname, out string? shortBrand)
    {
        personWithoutSurname = false;
        shortBrand = null;
        var normalized = JoinShortBrands(BankTransactionClassifier.Normalize(text));
        foreach (var phrase in GenericPhrases)
        {
            normalized = normalized.Replace(phrase, " ", StringComparison.Ordinal);
        }

        var tokens = normalized.Split([' ', ',', ';', ':', '/', '*', '(', ')', '"', '\'', '|', '#'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i].Trim('.', '-', '_');
            if (token.Contains('.', StringComparison.Ordinal))
            {
                token = token.Split('.', StringSplitOptions.RemoveEmptyEntries).Where(p => !DomainNoise.Contains(p))
                    .LastOrDefault(p => p.Length >= 3 && p.Any(char.IsLetter) && p.All(c => char.IsLetterOrDigit(c) || c == '-')) ?? string.Empty;
            }

            if (token.Any(char.IsDigit) || !token.Any(c => char.IsLetter(c) || c == '&') || StopWords.Contains(token))
            {
                continue;
            }

            // Marka z mniej niż 3 literami („BP”, „H & M”, „H&M”, „C&A”) - reguła tekstowa jej nie złapie, a kolejne słowo (np. miasto)
            // byłoby za ogólne i przejmowałoby kategorie wszystkich operacji z tym słowem.
            if (BankTransactionClassifier.PatternLength(token) < 3)
            {
                shortBrand = token;
                return null;
            }

            if (!FirstNames.Contains(token))
            {
                return token;
            }

            // Osoba: samo imię pasowałoby do każdej osoby o tym imieniu - wzorcem imię z nazwiskiem.
            var surname = i + 1 < tokens.Length ? tokens[i + 1].Trim('.', '-', '_') : string.Empty;
            if (surname.Length >= 2 && surname.All(c => char.IsLetter(c) || c == '-') && !StopWords.Contains(surname))
            {
                return $"{token} {surname}";
            }

            personWithoutSurname = true;
            return null;
        }

        return null;
    }
}
