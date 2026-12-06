using FinTeczka.Domain.Common;

namespace FinTeczka.Domain.Budget;

/// <summary>Skąd pozycja listy stałych obciążeń bierze kwotę i dni.</summary>
public enum RecurringChargeSource
{
    /// <summary>Wykryta przez program: kwota, rytm i dni z ciągu obciążeń w operacjach (<see cref="RecurringChargeDetector"/>).</summary>
    Detected = 0,
    /// <summary>Powiązana przez użytkownika z odbiorcą z operacji konta (rachunek o zmiennej kwocie): rytm z wyboru, kwota i dni z operacji.</summary>
    Linked = 1,
    /// <summary>Wpisana ręcznie - usługa opłacana spoza kont w programie (karta innego banku, gotówka): kwota, rytm i termin z wpisu.</summary>
    Manual = 2,
}

/// <summary>
/// Pozycja listy stałych obciążeń użytkownika (Wydatki → Stałe obciążenia; ustawienie <c>Budget.RecurringCharges</c> kluczem wydatków).
/// Lista jest trwała: pozycje dopisuje „Wykryj stałe obciążenia” albo użytkownik, a znikają tylko po usunięciu - wartości pozycji wykrytych
/// i powiązanych liczą się na bieżąco z operacji (<see cref="RecurringChargeList.Resolve"/>).
/// </summary>
public sealed record RecurringChargeItem
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public RecurringChargeSource Source { get; init; }
    /// <summary>Konto obciążane; przy pozycji wpisanej ręcznie opcjonalne (usługa spoza kont w programie).</summary>
    public Guid? BankAccountId { get; init; }
    public string Currency { get; init; } = Currencies.Pln;
    public ChargeCadence Cadence { get; init; }
    /// <summary>Odbiorca z operacji (<see cref="RecurringChargeDetector.PayeeKey"/>) - pozycje wykryte i powiązane.</summary>
    public string? PayeeKey { get; init; }
    /// <summary>Kwota pozycji ręcznej; przy wykrytej i powiązanej - ostatnio znana (po niej wykryta pozycja znajduje swój ciąg wśród usług odbiorcy).</summary>
    public decimal Amount { get; init; }
    /// <summary>Ostatnie znane obciążenie pozycji wykrytej albo powiązanej.</summary>
    public DateOnly? LastDate { get; init; }
    /// <summary>Termin obciążenia pozycji ręcznej - od niego liczą się kolejne w rytmie.</summary>
    public DateOnly? NextDate { get; init; }
    /// <summary>Notatka dla bliskich, np. jak wypowiedzieć usługę.</summary>
    public string? Note { get; init; }
}

/// <summary>
/// Wykryte obciążenie usunięte z listy przez użytkownika („to nie jest stałe obciążenie”) - wykrywanie go nie dopisuje. Wpis ukrywa jeden ciąg
/// odbiorcy: ten o najbliższej kwocie w tym samym rytmie (<see cref="RecurringChargeList.Resolve"/>), więc pozostałe i nowe usługi tego samego
/// odbiorcy (kilka subskrypcji pod jednym opisem w wyciągu) są wykrywane dalej.
/// </summary>
/// <param name="Amount">Kwota obciążenia w chwili usunięcia - po niej wpis znajduje swój ciąg wśród usług odbiorcy.</param>
/// <param name="LastDate">Ostatnie obciążenie w chwili usunięcia - dzień miesiąca rozróżnia dwie usługi w tej samej cenie.</param>
public sealed record DismissedCharge(Guid BankAccountId, string Currency, string PayeeKey, ChargeCadence Cadence, string Name, decimal Amount = 0m,
    DateOnly? LastDate = null);

/// <summary>Zapis listy stałych obciążeń użytkownika.</summary>
public sealed record RecurringChargeBook
{
    public List<RecurringChargeItem> Items { get; init; } = [];
    public List<DismissedCharge> Dismissed { get; init; } = [];
}

/// <summary>Pozycja listy z wartościami na dziś.</summary>
/// <param name="Cadence">Rytm: pozycji wykrytej - z operacji, pozostałych - z pozycji.</param>
/// <param name="Amount">Ostatnia kwota w walucie pozycji.</param>
/// <param name="NextDate">Przewidywany termin najbliższego obciążenia, nie wcześniej niż dziś; null - pozycja nieaktywna.</param>
/// <param name="MonthlyPln">Średnio na miesiąc w złotych; null - bez kwoty w złotych.</param>
/// <param name="IsActive">Liczy się do sum, czerwonej teczki i kalendarza; nieaktywna - nie widać już jej obciążeń.</param>
/// <param name="Status">Powód nieaktywności dla użytkownika.</param>
/// <param name="Count">Liczba obciążeń z okna operacji; pozycja ręczna - 0.</param>
public sealed record RecurringChargeState(RecurringChargeItem Item, ChargeCadence Cadence, decimal Amount, DateOnly? LastDate, DateOnly? NextDate,
    decimal? MonthlyPln, bool IsActive, string? Status, int Count);

/// <param name="NewDetected">Wykryte w operacjach obciążenia, których nie ma na liście ani wśród usuniętych - doda je „Wykryj stałe obciążenia”.</param>
/// <param name="Hidden">Dla każdego wpisu „usunięte z wykrywania” (w kolejności zapisu) obciążenie, które ten wpis dziś ukrywa; null - program go już nie widzi.</param>
public sealed record RecurringChargeResolution(IReadOnlyList<RecurringChargeState> Items, IReadOnlyList<RecurringCharge> NewDetected,
    IReadOnlyList<RecurringCharge?> Hidden);

/// <summary>
/// Lista stałych obciążeń użytkownika na tle operacji kont: pozycja wykryta znajduje swój ciąg wśród wykrytych dziś (ten sam odbiorca na koncie,
/// najbliższa kwota - po zmianie ceny pozycja trwa), pozycja powiązana bierze wszystkie obciążenia odbiorcy (suma z roku rozłożona na miesiące -
/// rachunki o zmiennej kwocie), pozycja ręczna liczy się z wpisu. Pozycja, której obciążeń już nie widać, zostaje na liście jako nieaktywna - usuwa ją użytkownik.
/// </summary>
public static class RecurringChargeList
{
    /// <summary>
    /// Pozycja powiązana z operacjami przez użytkownika jest aktywna, gdy ostatnie obciążenie nie jest starsze niż odstęp rytmu i półtora miesiąca -
    /// rachunek bywa wystawiany nieregularnie, a decyzję o powiązaniu podjął użytkownik.
    /// </summary>
    public const int LinkedGraceDays = 45;

    public static RecurringChargeResolution Resolve(RecurringChargeBook book, IReadOnlyList<BankTransaction> operations, DateOnly today,
        IReadOnlyDictionary<string, decimal> ratesToPln)
    {
        var detected = RecurringChargeDetector.Detect(operations, today);
        var matched = Match(book.Items.Where(i => i.Source == RecurringChargeSource.Detected).ToList(), detected);
        var states = book.Items.Select(item => item.Source switch
        {
            RecurringChargeSource.Detected => OfDetected(item, matched.GetValueOrDefault(item.Id), today),
            RecurringChargeSource.Linked => OfLinked(item, operations, today),
            _ => OfManual(item, today, ratesToPln),
        }).ToList();

        var taken = new HashSet<RecurringCharge>(matched.Values, ReferenceEqualityComparer.Instance);
        var linked = book.Items.Where(i => i.Source == RecurringChargeSource.Linked).Select(Key).ToHashSet();
        var free = detected.Where(d => !taken.Contains(d) && !linked.Contains(Key(d))).ToList();

        // Wpisy usunięte z wykrywania szukają swoich ciągów tak jak pozycje, ale po nich (pozycja listy ma pierwszeństwo) i tylko w swoim rytmie:
        // każdy wpis ukrywa jeden ciąg, reszta usług odbiorcy zostaje do wykrycia.
        var shadows = book.Dismissed.Select(d => new RecurringChargeItem
        {
            Id = Guid.NewGuid(), Source = RecurringChargeSource.Detected, BankAccountId = d.BankAccountId, Currency = d.Currency, Cadence = d.Cadence,
            PayeeKey = d.PayeeKey, Amount = d.Amount, LastDate = d.LastDate,
        }).ToList();
        var shadowed = Match(shadows, free, sameCadence: true);
        var hidden = shadows.Select(s => shadowed.GetValueOrDefault(s.Id)).ToList();
        var hiddenNow = new HashSet<RecurringCharge>(shadowed.Values, ReferenceEqualityComparer.Instance);
        return new RecurringChargeResolution(states, free.Where(d => !hiddenNow.Contains(d)).ToList(), hidden);
    }

    /// <summary>Przewidywane terminy obciążeń pozycji w zakresie dat (włącznie): kolejne odstępy rytmu od ostatniego obciążenia albo od terminu pozycji ręcznej.</summary>
    public static IEnumerable<DateOnly> Occurrences(RecurringChargeState state, DateOnly from, DateOnly to)
    {
        if (!state.IsActive || Anchor(state) is not { } anchor)
        {
            yield break;
        }

        var months = state.Cadence.Months();
        // Termin pozycji ręcznej sam jest obciążeniem; po ostatnim obciążeniu z operacji następne jest o jeden odstęp dalej.
        for (var k = state.Item.Source == RecurringChargeSource.Manual ? 0 : 1; anchor.AddMonths(k * months) is var date && date <= to; k++)
        {
            if (date >= from)
            {
                yield return date;
            }
        }
    }

    private static DateOnly? Anchor(RecurringChargeState state) => state.Item.Source == RecurringChargeSource.Manual ? state.Item.NextDate : state.LastDate;

    private static (Guid? Account, string Currency, string? Payee) Key(RecurringChargeItem item) => (item.BankAccountId, item.Currency.ToUpperInvariant(), item.PayeeKey);

    private static (Guid? Account, string Currency, string? Payee) Key(RecurringCharge charge) => (charge.BankAccountId, charge.Currency.ToUpperInvariant(), charge.PayeeKey);

    /// <summary>
    /// Pozycje wykryte z ich ciągami: w obrębie odbiorcy na koncie pary od najbliższej kwoty (w granicy zmiany ceny, którą wykrywanie samo
    /// uznaje za dalszy ciąg usługi), a przy równej kwocie - od najbliższego dnia miesiąca (dwie usługi w tej samej cenie). Każdy ciąg ma jedną pozycję.
    /// </summary>
    /// <param name="sameCadence">Tylko ciągi w rytmie pozycji - dla wpisów usuniętych z wykrywania (pozycja listy bierze rytm z ciągu).</param>
    private static Dictionary<Guid, RecurringCharge> Match(List<RecurringChargeItem> items, IReadOnlyList<RecurringCharge> detected, bool sameCadence = false)
    {
        static int DayDistance(DateOnly? a, DateOnly b) => a is { } date ? Math.Min(Math.Abs(date.Day - b.Day), 31 - Math.Abs(date.Day - b.Day)) : 0;

        var result = new Dictionary<Guid, RecurringCharge>();
        var used = new HashSet<RecurringCharge>(ReferenceEqualityComparer.Instance);
        var pairs = from item in items
                    from charge in detected
                    where Key(item) == Key(charge) && (!sameCadence || item.Cadence == charge.Cadence)
                        && Math.Max(item.Amount, charge.LastAmount) <= Math.Min(item.Amount, charge.LastAmount) * RecurringChargeDetector.PriceChangeRatio
                    orderby Math.Abs(item.Amount - charge.LastAmount), DayDistance(item.LastDate, charge.LastDate)
                    select (item, charge);
        foreach (var (item, charge) in pairs)
        {
            if (!result.ContainsKey(item.Id) && used.Add(charge))
            {
                result[item.Id] = charge;
            }
        }

        return result;
    }

    /// <summary>
    /// Najbliższy przewidywany termin nie wcześniej niż dziś: dzień odniesienia przesunięty o całe odstępy rytmu, od <paramref name="first"/>
    /// (liczone zawsze od dnia odniesienia - 31. dzień nie zmienia się po krótszym miesiącu w 28.). Obciążenie, którego jeszcze nie ma
    /// w operacjach (wyciąg sprzed kilku dni), nie zostawia więc w kolumnie „Następne” minionego dnia.
    /// </summary>
    private static DateOnly Upcoming(DateOnly anchor, int months, DateOnly today, int first)
    {
        var k = first;
        while (anchor.AddMonths(k * months) < today)
        {
            k++;
        }

        return anchor.AddMonths(k * months);
    }

    private static RecurringChargeState OfDetected(RecurringChargeItem item, RecurringCharge? charge, DateOnly today) => charge is null
        ? new RecurringChargeState(item, item.Cadence, item.Amount, item.LastDate, null, null, false, "Program nie widzi już tego obciążenia w operacjach kont.", 0)
        : new RecurringChargeState(item, charge.Cadence, charge.LastAmount, charge.LastDate, Upcoming(charge.LastDate, charge.Cadence.Months(), today, 1),
            charge.MonthlyPln, true, null, charge.Count);

    private static RecurringChargeState OfLinked(RecurringChargeItem item, IReadOnlyList<BankTransaction> operations, DateOnly today)
    {
        var charges = item is { BankAccountId: { } account, PayeeKey: { } payee }
            ? RecurringChargeDetector.ChargesOf(operations, today, account, item.Currency, payee)
            : [];
        if (charges.Count == 0)
        {
            return new RecurringChargeState(item, item.Cadence, item.Amount, item.LastDate, null, null, false, "Na koncie nie ma już operacji tego odbiorcy.", 0);
        }

        var last = charges[^1];
        if (today.DayNumber - last.Date.DayNumber > item.Cadence.MaxGapDays() + LinkedGraceDays)
        {
            return new RecurringChargeState(item, item.Cadence, -last.Amount, last.Date, null, null, false, $"Brak obciążeń od {last.Date:dd.MM.yyyy}.", charges.Count);
        }

        return new RecurringChargeState(item, item.Cadence, -last.Amount, last.Date, Upcoming(last.Date, item.Cadence.Months(), today, 1),
            LinkedMonthlyPln(charges, item.Cadence), true, null, charges.Count);
    }

    /// <summary>
    /// Kwota miesięcznie pozycji powiązanej: suma obciążeń z roku przed ostatnim obciążeniem rozłożona na miesiące, które te obciążenia opłacają -
    /// od pierwszego z nich do ostatniego i jeszcze jeden odstęp rytmu (ostatni rachunek też jest za cały okres). Rachunek o zmiennej kwocie
    /// (prąd, gaz) wygładza sezon, dopłata albo korekta między rachunkami wchodzi do sumy zamiast zaniżać średnią, a opłata roczna to jedna
    /// kwota na dwanaście miesięcy. Obciążenie bez kwoty w złotych (waluta obca) liczy się jak przeciętne z pozostałych; null - żadne jej nie ma.
    /// </summary>
    private static decimal? LinkedMonthlyPln(List<BankTransaction> charges, ChargeCadence cadence)
    {
        var last = charges[^1];
        var year = charges.Where(c => c.Date > last.Date.AddDays(-365)).ToList();
        var inPln = year.Select(RecurringChargeDetector.InPln).OfType<decimal>().ToList();
        if (inPln.Count == 0)
        {
            return null;
        }

        var span = (int)Math.Round((last.Date.DayNumber - year[0].Date.DayNumber) / 30.4375m, MidpointRounding.AwayFromZero);
        return MoneyMath.Round2(inPln.Average() * year.Count / (span + cadence.Months()));
    }

    private static RecurringChargeState OfManual(RecurringChargeItem item, DateOnly today, IReadOnlyDictionary<string, decimal> ratesToPln)
    {
        var months = item.Cadence.Months();
        // Miniony termin przesuwa się o kolejne odstępy od zapisanego dnia.
        DateOnly? next = item.NextDate is { } anchor ? Upcoming(anchor, months, today, 0) : null;
        var monthly = ratesToPln.TryGetValue(item.Currency, out var rate) ? MoneyMath.Round2(item.Amount * rate / months) : (decimal?)null;
        return new RecurringChargeState(item, item.Cadence, item.Amount, null, next, monthly, true, null, 0);
    }
}
