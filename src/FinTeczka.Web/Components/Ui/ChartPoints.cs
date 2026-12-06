namespace FinTeczka.Web.Components.Ui;

/// <summary>
/// Ograniczenie liczby punktów serii czasowej do tego, co widać na ekranie. Radzen rysuje dla każdego punktu osobny element (znacznik pod
/// kursor), więc seria z kilku tysięcy dni to kilka tysięcy elementów strony i setki kilobajtów przesyłanych przy każdym odświeżeniu,
/// a wykres szeroki na tysiąc pikseli i tak nie pokaże więcej niż kilkaset punktów.
/// </summary>
public static class ChartPoints
{
    /// <summary>Tyle punktów serii wystarcza wykresowi na całą szerokość strony (około jednego na 3 px).</summary>
    public const int Max = 360;

    /// <summary>
    /// Najwyżej <paramref name="max"/> punktów: pierwszy, ostatni, a ze środka - z kolejnych równych odcinków - najmniejsza i największa
    /// wartość (w kolejności występowania). Szczyty i dołki zostają na miejscu, więc kształt linii się nie zmienia; po przybliżeniu wykresu
    /// odcinek ma mniej punktów i wracają wszystkie. Krótka seria wraca bez zmian (ta sama lista).
    /// </summary>
    public static IReadOnlyList<T> Reduce<T>(IReadOnlyList<T> rows, Func<T, double> value, int max = Max)
    {
        if (rows.Count <= max || max < 4)
        {
            return rows;
        }

        var buckets = (max - 2) / 2;
        var inner = rows.Count - 2;
        var result = new List<T>(max) { rows[0] };
        for (var bucket = 0; bucket < buckets; bucket++)
        {
            var start = 1 + (int)((long)bucket * inner / buckets);
            var end = 1 + (int)((long)(bucket + 1) * inner / buckets);
            if (start >= end)
            {
                continue;
            }

            int low = start, high = start;
            for (var i = start + 1; i < end; i++)
            {
                var v = value(rows[i]);
                if (v < value(rows[low]))
                {
                    low = i;
                }

                if (v > value(rows[high]))
                {
                    high = i;
                }
            }

            result.Add(rows[Math.Min(low, high)]);
            if (low != high)
            {
                result.Add(rows[Math.Max(low, high)]);
            }
        }

        result.Add(rows[^1]);
        return result;
    }
}
