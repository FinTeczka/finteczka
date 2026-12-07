using FinTeczka.Domain.Instruments;

namespace FinTeczka.Web.Services;

/// <summary>
/// Reguły filtrowania katalogu instrumentów (<see cref="Components.Pages.InstrumentsCatalog"/>): zakres posiadanych pozycji,
/// ukrywanie nieposiadanych serii obligacji skarbowych oraz osobny widok opcji po terminie wygaśnięcia.
/// </summary>
public static class InstrumentsCatalogFilter
{
    public sealed record Options(
        DateOnly Today,
        IReadOnlySet<Guid> HeldIds,
        IReadOnlySet<Guid> HeldBondIds,
        IReadOnlySet<InstrumentType> TypeFilter,
        bool HeldOnly,
        bool ShowUnheldBonds,
        bool ExpiredOptionsOnly,
        bool ReviewOnly,
        string? Text);

    /// <summary>Liczba aktualnie posiadanych, aktywnych walorów widocznych w katalogu (zgodna z widokiem przycisku „Posiadane”).</summary>
    public static int CountHeld(IEnumerable<Instrument> all, IReadOnlySet<Guid> heldIds, DateOnly today) =>
        all.Count(i => heldIds.Contains(i.Id) && !i.IsExpiredOption(today));

    /// <summary>Liczba opcji po terminie wygaśnięcia w bieżącym zakresie (cały katalog albo tylko posiadane).</summary>
    public static int CountExpiredOptions(IEnumerable<Instrument> all, IReadOnlySet<Guid> heldIds, bool heldOnly, DateOnly today) =>
        Scope(all, heldIds, heldOnly).Count(i => i.IsExpiredOption(today));

    /// <summary>Rodzaje obecne wśród aktywnych instrumentów (po uwzględnieniu „Posiadane” i obligacji) oraz wybrane przez użytkownika.</summary>
    public static List<(InstrumentType Type, int Count)> CountTypes(IEnumerable<Instrument> all, Options options)
    {
        var counts = ActiveListed(all, options).GroupBy(i => i.Type).ToDictionary(g => g.Key, g => g.Count());
        return counts.Keys.Concat(options.TypeFilter).Distinct().Order().Select(t => (t, counts.GetValueOrDefault(t))).ToList();
    }

    /// <summary>
    /// Wiersze katalogu po wszystkich filtrach paska narzędzi. „Ręczne do sprawdzenia” (widok administratora) oraz „Wygasłe opcje”
    /// pokazują bezpośrednio dopasowane pozycje, bez blokowania przez zapamiętane filtry rodzajów (a przy „Ręczne do sprawdzenia” także „Posiadane”).
    /// </summary>
    public static List<Instrument> Apply(IEnumerable<Instrument> all, Options options)
    {
        var rows = options.ReviewOnly
            ? all.Where(i => i.NeedsReview)
            : options.ExpiredOptionsOnly
                ? Scope(all, options.HeldIds, options.HeldOnly).Where(i => i.IsExpiredOption(options.Today))
                : ActiveListed(all, options).Where(i => options.TypeFilter.Count == 0 || options.TypeFilter.Contains(i.Type));

        if (!string.IsNullOrWhiteSpace(options.Text))
        {
            var query = options.Text;
            rows = rows.Where(i =>
                i.Symbol.Contains(query, StringComparison.OrdinalIgnoreCase)
                || i.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                || (i.Isin?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false));
        }

        return rows.ToList();
    }

    private static IEnumerable<Instrument> Scope(IEnumerable<Instrument> all, IReadOnlySet<Guid> heldIds, bool heldOnly) =>
        heldOnly ? all.Where(i => heldIds.Contains(i.Id)) : all;

    private static IEnumerable<Instrument> ActiveListed(IEnumerable<Instrument> all, Options options) =>
        Scope(all, options.HeldIds, options.HeldOnly)
            .Where(i => options.HeldOnly || options.ShowUnheldBonds || i.Type != InstrumentType.TreasuryBond || options.HeldBondIds.Contains(i.Id))
            .Where(i => !i.IsExpiredOption(options.Today));
}
