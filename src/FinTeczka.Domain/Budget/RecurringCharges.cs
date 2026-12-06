using System.Globalization;
using System.Text;
using FinTeczka.Domain.Common;

namespace FinTeczka.Domain.Budget;

/// <summary>Co ile powtarza się stałe obciążenie konta.</summary>
public enum ChargeCadence
{
    Monthly = 0,
    Quarterly = 1,
    Yearly = 2,
    /// <summary>Co dwa miesiące (np. woda) - tylko z wyboru użytkownika; wykrywanie zna rytm miesięczny, kwartalny i roczny.</summary>
    EveryTwoMonths = 3,
    /// <summary>Co pół roku (np. składka w dwóch ratach) - tylko z wyboru użytkownika.</summary>
    HalfYearly = 4,
}

/// <summary>Subskrypcja albo inne stałe obciążenie konta wykryte w operacjach z wyciągów.</summary>
/// <param name="Name">Odbiorca (kontrahent albo początek opisu ostatniej operacji).</param>
/// <param name="LastAmount">Kwota ostatniego obciążenia w walucie konta (dodatnia).</param>
/// <param name="MonthlyPln">Średnio na miesiąc w złotych; null - operacje bez kwoty w złotych.</param>
/// <param name="Count">Liczba obciążeń z okna operacji (<see cref="RecurringChargeDetector.WindowDays"/>), z których wynika powtarzalność.</param>
/// <param name="PayeeKey">Odbiorca do porównań (<see cref="RecurringChargeDetector.PayeeKey"/>) - po nim pozycja listy użytkownika znajduje swoje obciążenia.</param>
public sealed record RecurringCharge(string Name, Guid BankAccountId, ChargeCadence Cadence, decimal LastAmount, string Currency, DateOnly LastDate,
    int Count, decimal? MonthlyPln, string PayeeKey = "");

/// <summary>Odbiorca z operacji konta do powiązania z pozycją listy stałych obciążeń (wybór w oknie pozycji).</summary>
public sealed record ChargePayee(Guid BankAccountId, string Currency, string PayeeKey, string Name, int Count, DateOnly LastDate, decimal LastAmount);

/// <summary>
/// Subskrypcje i stałe obciążenia z operacji kont (czerwona teczka - bliscy wiedzą, co wypowiedzieć): wydatki z tym samym odbiorcą i opisem
/// na tym samym koncie, w jednej kwocie (do 5% różnicy) i w stałym odstępie - co miesiąc, co kwartał albo co rok - trwające do dziś.
/// Każda kwota odbiorcy to osobny ciąg, więc kilka usług z jednym opisem to kilka pozycji - także w tej samej cenie, gdy są pobierane w różne
/// dni miesiąca albo po kilka jednego dnia. Po zmianie ceny usługa zostaje na liście w nowej kwocie (<see cref="PriceChangeRatio"/>,
/// <see cref="YearlyTolerance"/>). Zakupy w tym samym sklepie w różnych kwotach albo co kilka dni nie są stałym obciążeniem - także wtedy, gdy
/// podobna kwota wraca co kilka miesięcy (<see cref="SimilarAmount"/>) - a raty kredytów (są w zobowiązaniach teczki), podatki i wypłaty
/// gotówki (bez kategorii - po opisie, jak w budżecie) nie są usługami do wypowiedzenia.
/// </summary>
public static class RecurringChargeDetector
{
    /// <summary>
    /// Okno operacji: dwa lata wstecz - obciążenie roczne opłacone przed niecałym rokiem ma poprzednie sprzed niecałych dwóch lat
    /// (przy krótszym oknie roczna polisa byłaby widoczna tylko przez kilka tygodni po odnowieniu).
    /// </summary>
    public const int WindowDays = 760;

    /// <summary>Kategorie wydatków, które nie są usługami do wypowiedzenia: raty kredytów, podatki i opłaty urzędowe, wypłaty gotówki.</summary>
    private static readonly HashSet<string> NotCancellable = ["other.loans", "other.taxes", "other.cash"];

    /// <summary>Dopuszczalna różnica kwoty od najnowszego obciążenia w tej kwocie (kurs waluty, drobna zmiana ceny).</summary>
    public const decimal AmountTolerance = 0.05m;

    /// <summary>
    /// Zmiana ceny usługi z ustalonym rytmem miesięcznym albo kwartalnym: nowa kwota najwyżej półtora raza większa albo mniejsza od poprzedniej
    /// (podwyżka, koniec promocji) - większa różnica to raczej inny zakup u tego samego odbiorcy.
    /// </summary>
    public const decimal PriceChangeRatio = 1.5m;

    /// <summary>
    /// Opłata roczna: kwoty z kolejnych lat mogą się różnić do 20% (składka polisy, odnowienie licencji) - przy 5% polisa z inną składką
    /// co rok nie trafiłaby na listę nigdy.
    /// </summary>
    public const decimal YearlyTolerance = 0.20m;

    /// <summary>
    /// Kwoty zbliżone (do 25%): gdy odbiorca pobiera je w czasie rzadkiego ciągu (co kwartał, co rok) częściej niż raz na jego odstęp, ciąg jest
    /// wycinkiem zmiennych rachunków albo zakupów (sklep co miesiąc za 420-500 zł), a nie usługą.
    /// </summary>
    public const decimal SimilarAmount = 0.25m;

    /// <summary>Najwięcej usług w jednej kwocie u jednego odbiorcy rozdzielanych po dniu miesiąca; więcej to obciążenia bez stałego dnia.</summary>
    private const int MaxServicesPerAmount = 3;

    /// <summary>Usługa pobierana „tego samego dnia miesiąca”: do 3 dni różnicy (dzień wolny, koniec krótszego miesiąca).</summary>
    private const int BillingDayTolerance = 3;

    /// <summary>Najwięcej kolejnych zmian ceny jednej usługi łączonych w jeden ciąg (okno operacji to dwa lata).</summary>
    private const int MaxPriceChanges = 4;

    /// <summary>Rytm: odstęp w dniach, miesiące na jedno obciążenie i najmniej odstępów w rytmie (co miesiąc i co kwartał - trzy obciążenia).</summary>
    private sealed record Band(ChargeCadence Cadence, int Min, int Max, int Months, int MinIntervals)
    {
        public bool Fits(int days) => days >= Min && days <= Max;
    }

    private static readonly Band[] Bands =
    [
        new(ChargeCadence.Monthly, 25, 36, 1, 2),
        new(ChargeCadence.Quarterly, 84, 98, 3, 2),
        new(ChargeCadence.Yearly, 350, 380, 12, 1),
    ];

    /// <summary>Obciążenia jednej usługi od najstarszego; <see cref="Band"/> null - bez stałego rytmu.</summary>
    private sealed record Series(List<BankTransaction> Charges, Band? Band)
    {
        public BankTransaction First => Charges[0];
        public BankTransaction Last => Charges[^1];
    }

    public static IReadOnlyList<RecurringCharge> Detect(IEnumerable<BankTransaction> operations, DateOnly today)
    {
        // Wypłata gotówki bez kategorii - po opisie; operacja z kategorią liczy się według kategorii (opłata za pakiet bankomatowy to usługa).
        var groups = Expenses(operations, today)
            .Where(o => o.CategoryKey is null ? !BankTransactionClassifier.IsCashOperation(o) : !NotCancellable.Contains(o.CategoryKey))
            .GroupBy(o => (o.BankAccountId, Currency: o.Currency.ToUpperInvariant(), Key: PayeeKey(o)))
            .Where(g => g.Key.Key.Length > 1);
        return groups.SelectMany(g => ForPayee(g.OrderBy(o => o.Date).ToList(), g.Key.BankAccountId, g.Key.Key, today))
            .OrderByDescending(r => r.MonthlyPln ?? 0m).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>Stałe obciążenia jednego odbiorcy na jednym koncie (obciążenia od najstarszego).</summary>
    private static List<RecurringCharge> ForPayee(List<BankTransaction> charges, Guid bankAccountId, string payeeKey, DateOnly today)
    {
        // Każda kwota - od najnowszego obciążenia - z obciążeniami w jej pobliżu to osobny ciąg (dwie subskrypcje „APPLE.COM/BILL” w różnych cenach).
        var all = new List<Series>();
        var rest = charges.AsEnumerable().Reverse().ToList();
        while (rest.Count > 0)
        {
            var reference = -rest[0].Amount;
            var cluster = rest.Where(o => Near(-o.Amount, reference, AmountTolerance)).Reverse().ToList();
            var taken = Set(cluster);
            rest.RemoveAll(taken.Contains);
            all.AddRange(Layers(cluster).SelectMany(Split));
        }

        ContinueAfterPriceChange(all, today);
        var monthly = Set(all.Where(s => s.Band?.Cadence == ChargeCadence.Monthly).SelectMany(s => s.Charges));
        var result = new List<RecurringCharge>();
        foreach (var series in all)
        {
            // Ostatnie obciążenie dawniej niż odstęp i dwa tygodnie - usługa się skończyła.
            if (series.Band is not { } band || today.DayNumber - series.Last.Date.DayNumber > band.Max + 15
                || band.Cadence != ChargeCadence.Monthly && IsSliceOfDenserCharges(series, charges, monthly))
            {
                continue;
            }

            var last = series.Last;
            var amount = -last.Amount;
            result.Add(new RecurringCharge(DisplayName(last), bankAccountId, band.Cadence, amount, last.Currency, last.Date, series.Charges.Count,
                InPln(last) is { } inPln ? MoneyMath.Round2(inPln / band.Months) : null, payeeKey));
        }

        return result;
    }

    /// <summary>Kwota obciążenia w złotych (dodatnia); null - operacja w walucie obcej bez kwoty w złotych.</summary>
    internal static decimal? InPln(BankTransaction charge) =>
        charge.AmountPln is { } pln ? -pln : string.Equals(charge.Currency, Currencies.Pln, StringComparison.OrdinalIgnoreCase) ? -charge.Amount : null;

    /// <summary>
    /// Obciążenia jednego odbiorcy na koncie z okna operacji, od najstarszego - dla pozycji powiązanej z operacjami przez użytkownika
    /// (rachunek o zmiennej kwocie). Bez wyłączeń po kategorii: powiązanie jest decyzją użytkownika.
    /// </summary>
    public static List<BankTransaction> ChargesOf(IEnumerable<BankTransaction> operations, DateOnly today, Guid bankAccountId, string currency, string payeeKey) =>
        Expenses(operations, today)
            .Where(o => o.BankAccountId == bankAccountId && string.Equals(o.Currency, currency, StringComparison.OrdinalIgnoreCase) && PayeeKey(o) == payeeKey)
            .OrderBy(o => o.Date).ToList();

    /// <summary>Odbiorcy wydatków z okna operacji (co najmniej dwa obciążenia), od ostatnio obciążających - do wyboru przy powiązaniu pozycji z operacjami.</summary>
    public static IReadOnlyList<ChargePayee> Payees(IEnumerable<BankTransaction> operations, DateOnly today) =>
        Expenses(operations, today)
            .GroupBy(o => (o.BankAccountId, Currency: o.Currency.ToUpperInvariant(), Key: PayeeKey(o)))
            .Where(g => g.Key.Key.Length > 1 && g.Count() > 1)
            .Select(g =>
            {
                var last = g.MaxBy(o => o.Date)!;
                return new ChargePayee(g.Key.BankAccountId, g.Key.Currency, g.Key.Key, DisplayName(last), g.Count(), last.Date, -last.Amount);
            })
            .OrderByDescending(p => p.LastDate).ThenBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    private static IEnumerable<BankTransaction> Expenses(IEnumerable<BankTransaction> operations, DateOnly today)
    {
        var from = today.AddDays(-WindowDays);
        return operations.Where(o => o is { Kind: BankTransactionKind.Expense, Amount: < 0 } && o.Date >= from && o.Date <= today);
    }

    private static bool Near(decimal amount, decimal reference, decimal tolerance) => Math.Abs(amount - reference) <= Math.Max(reference * tolerance, 0.5m);

    private static HashSet<BankTransaction> Set(IEnumerable<BankTransaction> charges) => new(charges, ReferenceEqualityComparer.Instance);

    private static List<int> Intervals(List<BankTransaction> charges) =>
        charges.Zip(charges.Skip(1), (a, b) => b.Date.DayNumber - a.Date.DayNumber).ToList();

    /// <summary>
    /// Obciążenia w jednej kwocie pobrane tego samego dnia to osobne usługi (dwa abonamenty w tej samej cenie): kolejna warstwa bierze kolejne
    /// obciążenie każdego dnia. Zwykle jedna warstwa - cały ciąg.
    /// </summary>
    private static IEnumerable<List<BankTransaction>> Layers(List<BankTransaction> cluster)
    {
        var days = cluster.GroupBy(o => o.Date).Select(g => g.ToList()).ToList();
        for (var i = 0; i < days.Max(d => d.Count); i++)
        {
            var index = i;
            yield return days.Where(d => d.Count > index).Select(d => d[index]).ToList();
        }
    }

    /// <summary>
    /// Ciągi z obciążeń w jednej kwocie (każde innego dnia): jeden z rytmem całości, a gdy całość rytmu nie ma - części pobierane w różne dni
    /// miesiąca (abonamenty w tej samej cenie 5. i 20. dnia; abonament i dwa zakupy w jego cenie), o ile któraś ma własny rytm. Inaczej jeden
    /// ciąg bez rytmu.
    /// </summary>
    private static IEnumerable<Series> Split(List<BankTransaction> charges)
    {
        if (BandOf(charges) is { } band)
        {
            return [new Series(charges, band)];
        }

        var parts = ByBillingDay(charges).Select(p => new Series(p, BandOf(p))).ToList();
        return parts.Count > 1 && parts.Any(p => p.Band is not null) ? parts : [new Series(charges, null)];
    }

    /// <summary>Obciążenia podzielone po dniu miesiąca (od dnia najnowszego); pusta lista - więcej dni, niż jeden odbiorca ma usług w jednej kwocie.</summary>
    private static List<List<BankTransaction>> ByBillingDay(List<BankTransaction> charges)
    {
        static int Distance(int a, int b) => Math.Min(Math.Abs(a - b), 31 - Math.Abs(a - b));

        var parts = new List<List<BankTransaction>>();
        var rest = charges.ToList();
        while (rest.Count > 0 && parts.Count < MaxServicesPerAmount)
        {
            var day = rest[^1].Date.Day;
            parts.Add(rest.Where(o => Distance(o.Date.Day, day) <= BillingDayTolerance).ToList());
            rest.RemoveAll(o => Distance(o.Date.Day, day) <= BillingDayTolerance);
        }

        return rest.Count > 0 ? [] : parts;
    }

    /// <summary>Rytm, w którym mieści się odstęp obciążeń (co najmniej trzy czwarte odstępów - pominięty miesiąc nie zrywa ciągu); null - bez stałego rytmu.</summary>
    private static Band? BandOf(List<BankTransaction> charges)
    {
        var intervals = Intervals(charges);
        return Bands.FirstOrDefault(b => intervals.Count(b.Fits) is var inBand && inBand >= b.MinIntervals && inBand * 4 >= intervals.Count * 3);
    }

    /// <summary>
    /// Zmiana ceny: krótki ciąg w nowej kwocie (jedno albo dwa obciążenia - za mało na własny rytm), który zaczyna się jeden odstęp po ostatnim
    /// obciążeniu wcześniejszego ciągu tego odbiorcy, jest dalszym ciągiem tej samej usługi. Bez tego usługa po podwyżce znikałaby z listy
    /// do trzeciego obciążenia w nowej cenie, a opłata roczna z inną kwotą co rok nie trafiłaby na nią nigdy.
    /// </summary>
    private static void ContinueAfterPriceChange(List<Series> all, DateOnly today)
    {
        // Kolejne przejścia: ciąg po pierwszej zmianie ceny ma już rytm, więc może mieć dalszy ciąg po następnej.
        for (var pass = 0; pass < MaxPriceChanges; pass++)
        {
            var joined = false;
            foreach (var next in all.Where(s => s.Band is null && s.Charges.Count <= 2).OrderByDescending(s => s.Last.Date).ToList())
            {
                if (!all.Contains(next))
                {
                    continue; // już dołączony jako wcześniejsza część innego ciągu
                }

                var found = all.Where(s => s.Last.Date < next.First.Date).Select(s => (Series: s, Band: ContinuationBand(s, next, today)))
                    .Where(x => x.Band is not null).OrderBy(x => Math.Abs(x.Series.Last.Amount - next.First.Amount)).FirstOrDefault();
                if (found.Series is { } previous)
                {
                    all.Remove(previous);
                    all.Remove(next);
                    all.Add(new Series([.. previous.Charges, .. next.Charges], found.Band));
                    joined = true;
                }
            }

            if (!joined)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Rytm, w którym <paramref name="next"/> jest dalszym ciągiem <paramref name="previous"/>: wcześniejszy ciąg ma ten rytm (rytm roczny -
    /// także jedno obciążenie sprzed roku), nowa kwota przyszła w jego odstępie i mieści się w dopuszczalnej zmianie ceny. Dopóki kolejne
    /// obciążenie w starej cenie nie jest spóźnione, ciągi zostają osobno: pojedynczy zakup u tego samego odbiorcy (aplikacja kupiona dzień
    /// przed odnowieniem subskrypcji) nie zmienia kwoty usługi.
    /// </summary>
    private static Band? ContinuationBand(Series previous, Series next, DateOnly today)
    {
        var (before, after) = (-previous.Last.Amount, -next.First.Amount);
        foreach (var band in Bands)
        {
            var yearly = band.Cadence == ChargeCadence.Yearly;
            var known = previous.Band == band ? today.DayNumber - previous.Last.Date.DayNumber > band.Max
                : yearly && previous.Band is null && previous.Charges.Count == 1 && next.Charges.Count == 1;
            var priceChange = yearly ? Near(before, after, YearlyTolerance) : Math.Max(before, after) <= Math.Min(before, after) * PriceChangeRatio;
            if (known && priceChange && band.Fits(next.First.Date.DayNumber - previous.Last.Date.DayNumber) && Intervals(next.Charges).All(band.Fits))
            {
                return band;
            }
        }

        return null;
    }

    /// <summary>
    /// Rzadki rytm (co kwartał, co rok) wycięty z gęstszych obciążeń: między pierwszym a ostatnim obciążeniem ciągu odbiorca pobrał też inne
    /// zbliżone kwoty (<see cref="SimilarAmount"/>) - więcej niż jedną na odstęp ciągu. To zmienne rachunki albo zakupy, a nie usługa
    /// co kwartał. Obciążenia usług miesięcznych tego odbiorcy się nie liczą (subskrypcja miesięczna obok rocznej).
    /// </summary>
    private static bool IsSliceOfDenserCharges(Series series, List<BankTransaction> payee, HashSet<BankTransaction> monthly)
    {
        var own = Set(series.Charges);
        var reference = -series.Last.Amount;
        var others = payee.Count(o => o.Date > series.First.Date && o.Date < series.Last.Date && !own.Contains(o) && !monthly.Contains(o)
            && Near(-o.Amount, reference, SimilarAmount));
        return others > series.Charges.Count - 1;
    }

    public static string DisplayName(this ChargeCadence cadence) => cadence switch
    {
        ChargeCadence.Quarterly => "co kwartał",
        ChargeCadence.Yearly => "co rok",
        ChargeCadence.EveryTwoMonths => "co 2 miesiące",
        ChargeCadence.HalfYearly => "co pół roku",
        _ => "co miesiąc",
    };

    /// <summary>Miesiące na jedno obciążenie w rytmie.</summary>
    public static int Months(this ChargeCadence cadence) => cadence switch
    {
        ChargeCadence.Quarterly => 3,
        ChargeCadence.Yearly => 12,
        ChargeCadence.EveryTwoMonths => 2,
        ChargeCadence.HalfYearly => 6,
        _ => 1,
    };

    /// <summary>
    /// Najdłuższy odstęp między obciążeniami w rytmie, w dniach (rytmy z wykrywania: <see cref="Bands"/>). Rytm spoza znanych (zapis nowszej
    /// wersji programu) liczy się jak w <see cref="Months"/> - odczyt listy nie może się na nim wywrócić.
    /// </summary>
    public static int MaxGapDays(this ChargeCadence cadence) => cadence switch
    {
        ChargeCadence.EveryTwoMonths => 67,
        ChargeCadence.HalfYearly => 190,
        _ => Bands.FirstOrDefault(b => b.Cadence == cadence)?.Max ?? cadence.Months() * 31 + 5,
    };

    /// <summary>
    /// Odbiorca operacji do porównań: kontrahent i opis - małymi literami, bez cyfr i znaków (daty, numery kart i faktur zmieniają się co miesiąc),
    /// po kilka pierwszych słów. Dwa różne obciążenia jednego kontrahenta (internet i telefon u tego samego operatora) to dwie pozycje.
    /// </summary>
    public static string PayeeKey(BankTransaction operation) => $"{Words(operation.Counterparty)}|{Words(operation.Description)}";

    private static string Words(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(text.Length);
        foreach (var c in text.ToLower(CultureInfo.GetCultureInfo("pl-PL")))
        {
            builder.Append(char.IsLetter(c) ? c : ' ');
        }

        return string.Join(' ', builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length > 1).Take(5));
    }

    /// <summary>Nazwa dla bliskich: kontrahent z opisem ostatniej operacji (sam opis, gdy kontrahenta brak).</summary>
    private static string DisplayName(BankTransaction operation)
    {
        var text = string.IsNullOrWhiteSpace(operation.Counterparty) ? operation.Description.Trim() : $"{operation.Counterparty.Trim()} - {operation.Description.Trim()}";
        return text.Length > 70 ? text[..70].TrimEnd() + "…" : text;
    }
}
