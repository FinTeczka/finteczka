namespace FinTeczka.Web.Components.Ui;

/// <summary>
/// Dane serii wykresów liczone raz dla danych źródłowych (np. wyniku z serwisu), a nie przy każdym renderze. Seria Radzen porównuje dane
/// referencją, a przybliżanie (<see cref="ChartZoomArea"/>) pamięta wycinki po referencji listy - nowa lista przy każdym renderze to praca
/// od nowa (a w Radzen także odświeżanie wykresu). Nowe dane źródłowe (inny klucz) - wszystko liczy się ponownie.
/// </summary>
public sealed class SeriesMemo
{
    private object? key;
    private readonly Dictionary<string, object> values = [];

    /// <param name="source">Dane, z których liczy się seria (porównanie - Equals, dla obiektów referencją).</param>
    /// <param name="name">Nazwa serii w obrębie komponentu.</param>
    public T Get<T>(object? source, string name, Func<T> compute) where T : class
    {
        if (!Equals(key, source))
        {
            values.Clear();
            key = source;
        }

        if (!values.TryGetValue(name, out var value))
        {
            values[name] = value = compute();
        }

        return (T)value;
    }
}
