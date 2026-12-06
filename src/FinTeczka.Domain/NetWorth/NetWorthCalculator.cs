using FinTeczka.Domain.Estates;

namespace FinTeczka.Domain.NetWorth;

/// <summary>Saldo konta bankowego wpisane na koniec dnia - z wpisanych stanów i operacji liczy się saldo na każdy inny dzień.</summary>
public sealed record BalanceAnchor(DateOnly Date, decimal Balance);

/// <summary>Majątek na koniec dnia: inwestycje, konta bankowe, nieruchomości i ruchomości minus kredyty (w złotych).</summary>
public sealed record NetWorthPoint(DateOnly Date, decimal Investments, decimal Bank, decimal Estates, decimal Movables, decimal Loans)
{
    public decimal Assets => Investments + Bank + Estates + Movables;
    public decimal Net => Assets - Loans;
}

/// <summary>Składniki majątku netto w czasie (Opis.txt pkt 56).</summary>
public static class NetWorthCalculator
{
    /// <summary>Historia sięga najwyżej tyle lat wstecz.</summary>
    public const int MaxHistoryYears = 15;

    /// <summary>
    /// Operacje konta do liczenia salda. Konto z operacjami z wyciągów ma przelewy na lokaty wśród nich. Konto bez operacji (same wpisane stany)
    /// dostaje je z lokat: przelew na lokatę w dniu założenia i jej zwrot z odsetkami w dniu końca - inaczej w dniu końca lokata znikała
    /// z majątku, a pieniądze wracały dopiero z kolejnym wpisanym stanem (a przy stanie sprzed lokaty liczyły się w czasie jej trwania dwa razy).
    /// Jedno miejsce dla Majątku, okna konta („Saldo dziś”) i czerwonej teczki - saldo tego samego konta ma być wszędzie takie samo.
    /// </summary>
    public static IEnumerable<(DateOnly Date, decimal Amount)> AccountOperations(IEnumerable<(DateOnly Date, decimal Amount)> operations,
        IEnumerable<Budget.BankDeposit> deposits, bool taxFree = false)
    {
        var known = operations as IReadOnlyCollection<(DateOnly Date, decimal Amount)> ?? [.. operations];
        return known.Count > 0
            ? known
            : deposits.SelectMany(d => d.EndDate is { } end
                ? new[] { (d.StartDate, -d.Amount), (end, d.Amount + (d.NetInterestAtEnd(taxFree) ?? 0m)) }
                : [(d.StartDate, -d.Amount)]);
    }

    /// <summary>
    /// Saldo konta na koniec dnia z wpisanych stanów (od najstarszego, niepuste) i operacji: ostatni stan wpisany nie później niż tego dnia
    /// plus operacje po nim, a dla dnia sprzed pierwszego stanu - pierwszy stan minus operacje między tym dniem a stanem. Przed pierwszą
    /// operacją z wyciągów saldo stoi w miejscu (starszych operacji program nie zna); konto bez operacji ma saldo ostatniego wpisanego stanu.
    /// </summary>
    public static decimal BalanceOn(IReadOnlyList<BalanceAnchor> states, IEnumerable<(DateOnly Date, decimal Amount)> operations, DateOnly date)
    {
        if (states.Count == 0)
        {
            return 0m;
        }

        var first = states[0];
        if (date < first.Date)
        {
            return first.Balance - operations.Where(o => o.Date > date && o.Date <= first.Date).Sum(o => o.Amount);
        }

        var state = states.Last(s => s.Date <= date);
        return state.Balance + operations.Where(o => o.Date > state.Date && o.Date <= date).Sum(o => o.Amount);
    }

    /// <summary>
    /// Wartość nieruchomości na dzień: przed zakupem zero; między zakupem a dziś liniowo od ceny zakupu do wartości szacowanej (jedyne dwie
    /// znane wyceny); bez daty zakupu albo bez jednej z kwot - stale bieżąca wartość. Bez żadnej wartości - zero.
    /// </summary>
    public static decimal EstateValueOn(Estate estate, DateOnly date, DateOnly today) =>
        ValueOn(estate.ValueForYield, estate.PurchaseDate, estate.PurchasePrice, date, today);

    /// <summary>Wartość ruchomości na dzień - tak samo jak nieruchomości: liniowo od ceny zakupu do dzisiejszej wartości.</summary>
    public static decimal MovableValueOn(Movable movable, decimal? value, DateOnly date, DateOnly today) =>
        ValueOn(value, movable.PurchaseDate, movable.PurchasePrice, date, today);

    /// <summary>
    /// Wartość składnika na dzień z dwóch znanych wycen - ceny zakupu w dniu zakupu i dzisiejszej wartości: przed zakupem zero, między nimi
    /// liniowo, bez daty zakupu albo bez ceny zakupu - stale dzisiejsza wartość; bez dzisiejszej wartości - zero.
    /// </summary>
    public static decimal ValueOn(decimal? value, DateOnly? purchaseDate, decimal? purchasePrice, DateOnly date, DateOnly today)
    {
        if (value is not { } current)
        {
            return 0m;
        }

        if (purchaseDate is not { } bought)
        {
            return current;
        }

        if (date < bought)
        {
            return 0m;
        }

        return purchasePrice is { } price && date < today && today > bought
            ? Math.Round(price + (current - price) * (date.DayNumber - bought.DayNumber) / (today.DayNumber - bought.DayNumber), 2)
            : current;
    }

    /// <summary>Dni historii: końce miesięcy od <paramref name="from"/> (nie dalej niż <see cref="MaxHistoryYears"/> lat wstecz) i dzisiejszy.</summary>
    public static IReadOnlyList<DateOnly> HistoryDates(DateOnly from, DateOnly today)
    {
        var start = from < today.AddYears(-MaxHistoryYears) ? today.AddYears(-MaxHistoryYears) : from;
        var dates = new List<DateOnly>();
        for (var month = new DateOnly(start.Year, start.Month, 1); month.AddMonths(1).AddDays(-1) < today; month = month.AddMonths(1))
        {
            dates.Add(month.AddMonths(1).AddDays(-1));
        }

        dates.Add(today);
        return dates;
    }
}
