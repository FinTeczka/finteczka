namespace FinTeczka.Web.Components.Ui;

/// <summary>
/// Wiersze tabeli zaznaczone do działania na wielu naraz (kolumna <see cref="SelectColumn{TItem}"/>, pasek <see cref="SelectionBar{TItem}"/>).
/// Zaznaczenie trzyma klucz wiersza (np. identyfikator operacji), a nie sam wiersz - strony budują wiersze od nowa przy każdym wczytaniu
/// danych, a zaznaczenie ma to przetrwać. Zmianę zgłasza <see cref="Changed"/>: pola wyboru i pasek odświeżają się same, bez renderu całej
/// strony (kliknięcie pola w długiej tabeli obok wykresu nie może czekać na przerysowanie obu).
/// </summary>
public sealed class GridSelection<TItem>(Func<TItem, object> key)
    where TItem : class
{
    private readonly HashSet<object> keys = [];

    /// <summary>Zaznaczenie się zmieniło - wołane w kontekście strony (obsługa kliknięcia albo render tabeli).</summary>
    public event Action? Changed;

    public int Count => keys.Count;

    public bool Contains(TItem row) => keys.Contains(key(row));

    public void Set(TItem row, bool selected) => SetAll([row], selected);

    public void SetAll(IEnumerable<TItem> rows, bool selected)
    {
        var changed = false;
        foreach (var row in rows)
        {
            changed |= selected ? keys.Add(key(row)) : keys.Remove(key(row));
        }

        Notify(changed);
    }

    public void Clear()
    {
        var changed = keys.Count > 0;
        keys.Clear();
        Notify(changed);
    }

    /// <summary>Zaznaczone spośród podanych wierszy - w ich kolejności.</summary>
    public List<TItem> Of(IEnumerable<TItem> rows) => rows.Where(Contains).ToList();

    /// <summary>
    /// Zostają zaznaczenia wierszy, które nadal są w tabeli, widać je po filtrach i dają się zaznaczyć - wiersz usunięty, odfiltrowany albo
    /// zmieniony (np. partia wykupiona) nie może zostać w liczniku paska ani trafić do następnego działania.
    /// </summary>
    public void KeepOnly(IEnumerable<TItem> rows)
    {
        if (keys.Count == 0)
        {
            return;
        }

        var present = rows.Select(key).ToHashSet();
        Notify(keys.RemoveWhere(k => !present.Contains(k)) > 0);
    }

    private void Notify(bool changed)
    {
        if (changed)
        {
            Changed?.Invoke();
        }
    }
}
