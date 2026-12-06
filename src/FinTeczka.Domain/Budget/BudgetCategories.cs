using FinTeczka.Domain.Common;
using FinTeczka.Domain.Users;

namespace FinTeczka.Domain.Budget;

/// <summary>Kategoria wydatków albo wpływów.</summary>
public enum BankCategoryKind
{
    Expense = 0,
    Income = 1,
}

/// <summary>Kategoria do wyboru: wbudowana (klucz tekstowy) albo własna użytkownika (klucz z <see cref="BudgetCategories.UserKey"/>).</summary>
public sealed record BudgetCategory(string Key, string Name, string Group, BankCategoryKind Kind, bool BuiltIn = true);

/// <summary>Własna kategoria użytkownika - uzupełnia kategorie wbudowane.</summary>
public class BankCategory : Entity, ISealedEntity
{
    public Guid OwnerUserId { get; set; }
    public string Name { get; set; } = string.Empty;
    /// <summary>Grupa (jedna z grup kategorii wbudowanych albo „Własne”).</summary>
    public string Group { get; set; } = BudgetCategories.OwnGroup;
    public BankCategoryKind Kind { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>Nazwa własnej kategorii - kluczem wydatków właściciela (<see cref="ISealedEntity"/>).</summary>
    public string? Sealed { get; set; }
}

/// <summary>
/// Reguła kategorii: operacje pasujące do wzorca (rachunek kontrahenta albo słowo z opisu, np. „allegro”) dostają kategorię -
/// powstaje przy ręcznym przypisaniu kategorii, żeby podobne operacje (także z kolejnych importów) trafiały do niej same.
/// </summary>
public class BankCategoryRule : Entity, ISealedEntity
{
    public Guid OwnerUserId { get; set; }
    public BankRuleMatch Match { get; set; }
    public string Pattern { get; set; } = string.Empty;
    public string CategoryKey { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>Wzorzec i kategoria - kluczem wydatków właściciela (<see cref="ISealedEntity"/>).</summary>
    public string? Sealed { get; set; }

    /// <summary>
    /// Rachunek - jak w regułach rodzaju; tekst - całe słowa (np. „allegro” pasuje do „ALLEGRO.PL”, ale nie do „allegrolokalnie”), % - dowolny
    /// ciąg znaków („allegro%” łapie też „allegrolokalnie”).
    /// </summary>
    public bool Matches(BankTransaction t) => Match == BankRuleMatch.CounterpartyAccount
        ? BankRule.MatchesPattern(Match, Pattern, t)
        : BankTransactionClassifier.PatternLength(Pattern) >= 3 && BankTransactionClassifier.MatchesText($"{t.Description} {t.Counterparty}", Pattern, wholeWord: true);
}

/// <summary>
/// Kategorie wbudowane - według działów klasyfikacji spożycia COICOP (używanej przez GUS w badaniu budżetów gospodarstw domowych),
/// z rozdzielonymi opłatami za mieszkanie i łączność (prąd, gaz, ogrzewanie, woda, śmieci, internet, telefon, telewizja), żeby łatwo
/// sprawdzić i wybrać, co liczy się do wydatków.
/// </summary>
public static class BudgetCategories
{
    public const string OwnGroup = "Własne";
    public const string IncomeGroup = "Wpływy";
    /// <summary>Klucz „bez kategorii” w filtrach i zestawieniach.</summary>
    public const string None = "";

    public static readonly IReadOnlyList<BudgetCategory> BuiltIn =
    [
        Expense("food.groceries", "Artykuły spożywcze", "Żywność"),
        Expense("food.alcohol", "Alkohol i papierosy", "Żywność"),
        Expense("clothing", "Odzież i obuwie", "Odzież i obuwie"),
        Expense("housing.rent", "Czynsz i najem", "Mieszkanie i media"),
        Expense("housing.electricity", "Energia elektryczna", "Mieszkanie i media"),
        Expense("housing.gas", "Gaz", "Mieszkanie i media"),
        Expense("housing.heating", "Ogrzewanie", "Mieszkanie i media"),
        Expense("housing.water", "Woda i ścieki", "Mieszkanie i media"),
        Expense("housing.waste", "Wywóz śmieci", "Mieszkanie i media"),
        Expense("housing.repairs", "Remonty i usługi domowe", "Mieszkanie i media"),
        Expense("household.furnishing", "Meble i wyposażenie", "Wyposażenie domu"),
        Expense("household.electronics", "Elektronika i AGD", "Wyposażenie domu"),
        Expense("household.supplies", "Chemia i drobne artykuły domowe", "Wyposażenie domu"),
        Expense("health.pharmacy", "Apteka i leki", "Zdrowie"),
        Expense("health.medical", "Lekarze i badania", "Zdrowie"),
        Expense("transport.fuel", "Paliwo", "Transport"),
        Expense("transport.public", "Komunikacja publiczna", "Transport"),
        Expense("transport.taxi", "Taksówki i przejazdy", "Transport"),
        Expense("transport.parking", "Parkingi i opłaty drogowe", "Transport"),
        Expense("transport.car", "Serwis i utrzymanie auta", "Transport"),
        Expense("communication.internet", "Internet", "Łączność"),
        Expense("communication.phone", "Telefon", "Łączność"),
        Expense("communication.tv", "Telewizja", "Łączność"),
        Expense("recreation.subscriptions", "Subskrypcje i streaming", "Rekreacja i kultura"),
        Expense("recreation.culture", "Kultura i rozrywka", "Rekreacja i kultura"),
        Expense("recreation.sport", "Sport i hobby", "Rekreacja i kultura"),
        Expense("recreation.travel", "Podróże i wakacje", "Rekreacja i kultura"),
        Expense("education", "Edukacja i kursy", "Edukacja"),
        Expense("restaurants", "Restauracje, kawiarnie, dowóz", "Restauracje i hotele"),
        Expense("hotels", "Hotele i noclegi", "Restauracje i hotele"),
        Expense("other.shopping", "Zakupy internetowe i różne", "Inne towary i usługi"),
        Expense("other.personal", "Higiena i uroda", "Inne towary i usługi"),
        Expense("other.insurance", "Ubezpieczenia", "Inne towary i usługi"),
        Expense("other.bankfees", "Opłaty bankowe", "Inne towary i usługi"),
        Expense("other.loans", "Raty kredytów i pożyczek", "Inne towary i usługi"),
        Expense("other.taxes", "Podatki i opłaty urzędowe", "Inne towary i usługi"),
        Expense("other.children", "Dzieci", "Inne towary i usługi"),
        Expense("other.pets", "Zwierzęta", "Inne towary i usługi"),
        Expense("other.gifts", "Prezenty i darowizny", "Inne towary i usługi"),
        Expense("other.cash", "Wypłaty gotówki", "Inne towary i usługi"),
        Expense("other.misc", "Inne wydatki", "Inne towary i usługi"),
        Income("income.salary", "Wynagrodzenie"),
        Income("income.business", "Działalność gospodarcza"),
        Income("income.benefits", "Świadczenia i emerytury"),
        Income("income.interest", "Odsetki"),
        Income("income.refunds", "Zwroty"),
        Income("income.sale", "Sprzedaż"),
        Income("income.gifts", "Prezenty i przelewy od bliskich"),
        Income("income.other", "Inne wpływy"),
    ];

    /// <summary>Grupy w kolejności wyświetlania (wydatki według działów COICOP, potem własne i wpływy).</summary>
    public static readonly IReadOnlyList<string> Groups = BuiltIn.Select(c => c.Group).Distinct().Where(g => g != IncomeGroup)
        .Append(OwnGroup).Append(IncomeGroup).ToList();

    /// <summary>Pozycja grupy na liście (nieznane - na końcu).</summary>
    public static int GroupOrder(string group) => Groups.ToList().IndexOf(group) is var i and >= 0 ? i : Groups.Count;

    private static BudgetCategory Expense(string key, string name, string group) => new(key, name, group, BankCategoryKind.Expense);
    private static BudgetCategory Income(string key, string name) => new(key, name, IncomeGroup, BankCategoryKind.Income);

    public static string UserKey(Guid id) => "u:" + id.ToString("N");

    /// <summary>Kategorie wbudowane i własne użytkownika (własne w swoich grupach, za wbudowanymi).</summary>
    public static IReadOnlyList<BudgetCategory> All(IEnumerable<BankCategory> own) =>
        BuiltIn.Concat(own.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(c => new BudgetCategory(UserKey(c.Id), c.Name, c.Kind == BankCategoryKind.Income ? IncomeGroup : c.Group, c.Kind, BuiltIn: false)))
            .OrderBy(c => GroupOrder(c.Group))
            .ToList();

    /// <summary>Kategoria pasuje do kierunku operacji: wydatki do obciążeń, wpływy do uznań.</summary>
    public static bool Fits(BudgetCategory category, BankTransaction t) =>
        category.Kind == (t.Amount < 0 ? BankCategoryKind.Expense : BankCategoryKind.Income);

    /// <summary>Kategorie banków (np. mBanku) odpowiadające kategoriom wbudowanym - nazwy bez polskich znaków.</summary>
    internal static readonly IReadOnlyDictionary<string, string> BankCategoryMap = new Dictionary<string, string>
    {
        ["zywnosc i chemia domowa"] = "food.groceries", ["zywnosc"] = "food.groceries", ["jedzenie poza domem"] = "restaurants",
        ["alkohol"] = "food.alcohol", ["papierosy"] = "food.alcohol", ["alkohol i papierosy"] = "food.alcohol", ["zwierzeta"] = "other.pets",
        ["remont i ogrod"] = "housing.repairs", ["uslugi domowe"] = "housing.repairs", ["wyposazenie domu"] = "household.furnishing",
        ["czynsz i wynajem"] = "housing.rent", ["czynsz"] = "housing.rent", ["prad"] = "housing.electricity", ["gaz"] = "housing.gas",
        ["ogrzewanie"] = "housing.heating", ["woda i kanalizacja"] = "housing.water", ["tv, internet, telefon"] = "communication.internet",
        ["ubezpieczenia"] = "other.insurance", ["ubezpieczenie auta"] = "other.insurance", ["paliwo"] = "transport.fuel",
        ["parking i oplaty"] = "transport.parking", ["przejazdy"] = "transport.public", ["serwis i czesci"] = "transport.car",
        ["odziez i obuwie"] = "clothing", ["zdrowie i uroda"] = "health.medical", ["edukacja"] = "education", ["elektronika"] = "household.electronics",
        ["prezenty i wsparcie"] = "other.gifts", ["multimedia, ksiazki i prasa"] = "recreation.culture", ["podroze i wyjazdy"] = "recreation.travel",
        ["sport i hobby"] = "recreation.sport", ["wyjscia i wydarzenia"] = "recreation.culture", ["przedszkole i opiekunka"] = "other.children",
        ["szkola, wyprawka"] = "other.children", ["zajecia dodatkowe"] = "other.children", ["zabawki"] = "other.children", ["dzieci - inne"] = "other.children",
        ["wyplata gotowki"] = "other.cash", ["oplaty i odsetki"] = "other.bankfees", ["podatki"] = "other.taxes",
        ["wynagrodzenie"] = "income.salary", ["odsetki"] = "income.interest", ["zwrot"] = "income.refunds", ["zwroty"] = "income.refunds",
        ["swiadczenia"] = "income.benefits", ["wplywy - inne"] = "income.other",
    };

    /// <summary>
    /// Znani sprzedawcy i opisy (całe słowa, bez polskich znaków; % jak we wzorcach reguł - „bankomat%” to też „bankomatu”) - domyślne
    /// kategorie, zanim użytkownik ustawi własne.
    /// </summary>
    internal static readonly IReadOnlyList<(string Key, string[] Words)> Keywords =
    [
        ("food.groceries", ["biedronka", "jmp s.a", "lidl", "zabka", "kaufland", "auchan", "carrefour", "netto", "dino", "stokrotka", "lewiatan", "aldi",
            "intermarche", "polomarket", "frisco", "spar", "delikatesy centrum", "topaz", "leclerc", "freshmarket", "piotr i pawel", "mila"]),
        ("food.alcohol", ["duzy ben", "alkohole"]),
        ("clothing", ["zalando", "reserved", "h&m", "zara", "ccc", "deichmann", "sinsay", "cropp", "house", "mohito", "half price", "tk maxx", "lpp"]),
        ("housing.rent", ["czynsz", "wspolnota mieszkaniowa", "spoldzielnia mieszkaniowa"]),
        ("housing.electricity", ["pge", "tauron", "enea", "energa", "e.on", "eon", "innogy", "stoen"]),
        ("housing.gas", ["pgnig", "polska spolka gazownictwa", "psg", "myorlen"]), // myORLEN - e-BOK dawnego PGNiG Obrót Detaliczny, nie stacje Orlen
        ("housing.heating", ["veolia", "fortum", "mpec", "pec", "cieplownia"]),
        ("housing.water", ["mpwik", "wodociagi", "aquanet", "wodkan", "pwik"]),
        ("housing.waste", ["wywoz smieci", "odpady", "odpadami", "odpadow komunalnych"]),
        ("housing.repairs", ["castorama", "leroy merlin", "obi", "bricomarche", "mrowka", "psb"]),
        ("household.furnishing", ["ikea", "jysk", "agata meble", "black red white", "brw", "home&you", "duka"]),
        ("household.electronics", ["media expert", "rtv euro agd", "euro rtv agd", "mediamarkt", "media markt", "x-kom", "morele", "komputronik", "neonet"]),
        ("household.supplies", ["pepco", "action", "tedi", "kik"]),
        ("health.pharmacy", ["apteka", "doz", "ziko", "gemini", "super-pharm", "dbam o zdrowie"]),
        ("health.medical", ["luxmed", "lux med", "medicover", "enel-med", "diagnostyka", "alab", "znanylekarz", "stomatolog", "dentysta", "przychodnia"]),
        ("transport.fuel", ["orlen", "bp", "shell", "circle k", "moya", "amic", "lotos", "statoil", "stacja paliw", "stacja p", "stacja benzynowa"]),
        ("transport.public", ["pkp", "intercity", "koleo", "jakdojade", "mpk", "ztm", "skm", "polregio", "koleje", "flixbus", "skycash"]),
        ("transport.taxi", ["uber", "bolt", "free now", "freenow", "itaxi"]),
        ("transport.parking", ["parking", "parkowania", "mobilet", "e-toll", "etoll", "autostrada", "autopay"]),
        ("transport.car", ["wulkanizacja", "myjnia", "inter cars", "serwis samochodowy", "stacja kontroli pojazdow"]),
        ("communication.internet", ["upc", "vectra", "inea", "netia", "toya", "multimedia polska", "starlink", "internet"]),
        ("communication.phone", ["orange", "t-mobile", "heyah", "nju", "polkomtel", "plus gsm", "play.pl", "p4 sp", "virgin mobile", "lycamobile"]),
        ("communication.tv", ["canal+", "polsat box", "cyfrowy polsat", "nc+"]),
        ("recreation.subscriptions", ["netflix", "spotify", "hbo", "max.com", "disney", "youtube", "google play", "apple.com", "icloud", "amazon prime",
            "prime video", "player.pl", "tidal", "audible", "storytel", "legimi", "chatgpt", "openai", "canva"]),
        ("recreation.culture", ["kino", "cinema city", "multikino", "helios", "teatr", "filharmonia", "empik", "ebilet", "eventim", "biletyna"]),
        ("recreation.sport", ["decathlon", "go sport", "multisport", "benefit systems", "fitness", "silownia", "basen", "zdrofit", "calypso"]),
        ("recreation.travel", ["ryanair", "wizz", "wizzair", "lot polish", "itaka", "tui", "rainbow", "coral travel"]),
        ("education", ["udemy", "coursera", "uczelnia", "uniwersytet", "politechnika", "szkola jezykowa"]),
        ("restaurants", ["mcdonald", "mcdonalds", "kfc", "burger king", "pizza hut", "dominos", "starbucks", "costa coffee", "pyszne", "glovo", "uber eats",
            "wolt", "bolt food", "restauracja", "bistro", "kebab", "sushi", "pizzeria", "kawiarnia", "cafe"]),
        ("hotels", ["booking.com", "booking", "airbnb", "hotel", "hostel"]),
        ("other.shopping", ["allegro", "amazon", "aliexpress", "temu", "shein", "ebay", "olx", "vinted"]),
        ("other.personal", ["rossmann", "hebe", "douglas", "sephora", "notino", "fryzjer", "barber", "kosmetyczka", "inglot"]),
        ("other.insurance", ["pzu", "warta", "hestia", "allianz", "generali", "link4", "uniqa", "compensa", "aviva", "nationale-nederlanden", "axa", "mtu", "beesafe"]),
        ("other.bankfees", ["oplata za prowadzenie", "prowizja", "oplata za karte", "oplata miesieczna", "monthly fee", "oplata za przelew"]),
        ("other.loans", ["rata kredytu", "splata kredytu", "splata raty", "rata pozyczki"]),
        ("other.taxes", ["urzad skarbowy", "mikrorachunek", "podatek", "zus", "oplata skarbowa"]),
        ("other.children", ["przedszkole", "zlobek", "smyk"]),
        ("other.pets", ["maxi zoo", "kakadu", "weterynarz", "weterynaria", "zooplus"]),
        ("other.gifts", ["darowizna", "zbiorka", "zrzutka", "pomagam", "siepomaga", "wosp", "patronite"]),
        ("other.cash", ["bankomat%", "bankomac%", "atm", "wypla% gotowk%", "cash withdrawal"]), // „wypłata w bankomacie”, „wypłaty gotówkowe”
        ("income.salary", ["wynagrodzenie", "pensja", "wyplata wynagrodzenia", "salary", "payroll", "premia", "lista plac"]),
        ("income.benefits", ["800+", "800 plus", "swiadczenie", "zasilek", "zus", "krus", "mops", "emerytura", "renta"]),
        ("income.interest", ["odsetki", "kapitalizacja odsetek", "kapitalizacja", "interest"]),
        ("income.refunds", ["zwrot", "refund", "chargeback", "reklamacja", "cashback"]),
        ("income.sale", ["olx", "vinted", "allegro"]),
    ];
}
