namespace FinTeczka.Web.Components.Ui;

/// <summary>
/// Wiersze widoczne po filtrach z nagłówków tabeli (<see cref="AppGrid{TItem}"/>) - do liczników i sum nad nią („548 operacji · wydatki …”).
/// <see cref="Rows"/> == null: filtry z nagłówków niczego nie odfiltrowały, liczniki liczą z danych tabeli (po filtrach paska narzędzi).
/// Wiersze porównywane zwykłą równością - rekordy budowane od nowa przy każdym odświeżeniu (np. grupowane dywidendy) są równe po wartościach,
/// więc odświeżenie nie zapętla się.
/// </summary>
public sealed class GridShownRows<T> where T : class
{
    public IReadOnlyList<T>? Rows { get; private set; }

    public bool IsFiltered => Rows is not null;

    /// <summary>Nowe wiersze po filtrach; true - zmieniły się (trzeba odświeżyć liczniki).</summary>
    /// <param name="rows">Wiersze po filtrach z nagłówków; null albo tyle co w danych - filtry niczego nie odfiltrowały.</param>
    /// <param name="sourceCount">Liczba wierszy przekazanych tabeli.</param>
    public bool Update(IReadOnlyList<T>? rows, int sourceCount)
    {
        if (rows is not null && rows.Count == sourceCount)
        {
            rows = null;
        }

        var changed = rows is null != Rows is null
                      || rows is not null && Rows is not null && !rows.SequenceEqual(Rows);
        Rows = rows;
        return changed;
    }

    /// <summary>Wiersze do liczników: po filtrach z nagłówków, a bez nich - wszystkie z tabeli.</summary>
    public IReadOnlyList<T> Or(IEnumerable<T> source) => Rows ?? source as IReadOnlyList<T> ?? source.ToList();
}
