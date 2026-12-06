namespace FinTeczka.Web.Components.Ui;

/// <summary>Prostokąt kafelka mapy w jednostkach obszaru układu (np. 1000 × 440).</summary>
public readonly record struct TreemapRect(double X, double Y, double Width, double Height);

/// <summary>
/// Układ mapy prostokątów (treemap) algorytmem „squarified” (Bruls, Huizing, van Wijk, 2000): pole kafelka proporcjonalne do wagi, kafelki
/// możliwie bliskie kwadratom - kolejne wagi (od największej) trafiają do bieżącego pasa przy krótszym boku wolnego obszaru, dopóki nie pogarsza
/// to najgorszych proporcji w pasie; potem pas się zamyka, a reszta obszaru dostaje następny.
/// </summary>
public static class TreemapLayout
{
    /// <summary>Prostokąty dla wag w kolejności wejścia; waga zerowa albo ujemna - pusty prostokąt (bez kafelka).</summary>
    public static IReadOnlyList<TreemapRect> Squarify(IReadOnlyList<double> weights, double width, double height)
    {
        var result = new TreemapRect[weights.Count];
        var total = weights.Where(w => w > 0).Sum();
        if (total <= 0 || width <= 0 || height <= 0)
        {
            return result;
        }

        var scale = width * height / total;
        var areas = weights.Select(w => w > 0 ? w * scale : 0).ToArray();
        var order = Enumerable.Range(0, weights.Count).Where(i => areas[i] > 0).OrderByDescending(i => areas[i]).ToList();
        var free = new TreemapRect(0, 0, width, height);
        var row = new List<int>();
        var rowArea = 0d;
        foreach (var i in order)
        {
            var side = Math.Min(free.Width, free.Height);
            if (row.Count > 0 && Worst(row, areas, rowArea + areas[i], areas[i], side) > Worst(row, areas, rowArea, null, side))
            {
                free = Place(row, areas, rowArea, free, result);
                (row, rowArea) = ([], 0);
            }

            row.Add(i);
            rowArea += areas[i];
        }

        if (row.Count > 0)
        {
            Place(row, areas, rowArea, free, result);
        }

        return result;
    }

    /// <summary>Najgorsze proporcje boków w pasie o sumie pól <paramref name="sum"/> przy boku <paramref name="side"/> (1 - kwadraty).</summary>
    private static double Worst(List<int> row, double[] areas, double sum, double? extra, double side)
    {
        var max = row.Max(i => areas[i]);
        var min = row.Min(i => areas[i]);
        if (extra is { } added)
        {
            (max, min) = (Math.Max(max, added), Math.Min(min, added));
        }

        var side2 = side * side;
        var sum2 = sum * sum;
        return Math.Max(side2 * max / sum2, sum2 / (side2 * min));
    }

    /// <summary>Pas kafelków przy krótszym boku wolnego obszaru; zwraca obszar, który zostaje.</summary>
    private static TreemapRect Place(List<int> row, double[] areas, double rowArea, TreemapRect free, TreemapRect[] result)
    {
        if (free.Width >= free.Height)
        {
            // Kolumna przy lewej krawędzi, kafelki jeden pod drugim.
            var columnWidth = rowArea / free.Height;
            var y = free.Y;
            foreach (var i in row)
            {
                var h = areas[i] / columnWidth;
                result[i] = new TreemapRect(free.X, y, columnWidth, h);
                y += h;
            }

            return free with { X = free.X + columnWidth, Width = Math.Max(0, free.Width - columnWidth) };
        }

        // Wiersz przy górnej krawędzi, kafelki obok siebie.
        var rowHeight = rowArea / free.Width;
        var x = free.X;
        foreach (var i in row)
        {
            var w = areas[i] / rowHeight;
            result[i] = new TreemapRect(x, free.Y, w, rowHeight);
            x += w;
        }

        return free with { Y = free.Y + rowHeight, Height = Math.Max(0, free.Height - rowHeight) };
    }
}
