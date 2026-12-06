using FinTeczka.Web.Components.Ui;

namespace FinTeczka.Web.Tests;

/// <summary>Układ mapy prostokątów (mapa pozycji portfela): pola proporcjonalne do wag, cały obszar bez nakładania, kafelki bliskie kwadratom.</summary>
public sealed class TreemapLayoutTests
{
    [Fact]
    public void Example_from_the_squarified_paper_fills_the_area_with_near_square_tiles()
    {
        // Przykład z pracy Bruls, Huizing, van Wijk: wagi 6, 6, 4, 3, 2, 2, 1 w prostokącie 6 × 4 (wejście nie musi być posortowane).
        double[] weights = [2, 6, 4, 6, 1, 3, 2];
        var rects = TreemapLayout.Squarify(weights, 6, 4);

        AssertTiles(weights, rects, 6, 4);
        // Dwie szóstki - kolumna przy lewej krawędzi (szerokość 3, kafelki 3 × 2).
        Assert.Equal(new TreemapRect(0, 0, 3, 2), Round(rects[1]));
        Assert.Equal(new TreemapRect(0, 2, 3, 2), Round(rects[3]));
        Assert.All(rects, r => Assert.True(Math.Max(r.Width / r.Height, r.Height / r.Width) < 3, $"{r} za wydłużony"));
    }

    [Fact]
    public void Single_weight_takes_the_whole_area_and_empty_weights_get_no_tile()
    {
        var rects = TreemapLayout.Squarify([0, 5, -1], 1000, 440);

        Assert.Equal(new TreemapRect(0, 0, 1000, 440), rects[1]);
        Assert.Equal(default, rects[0]);
        Assert.Equal(default, rects[2]);
        Assert.All(TreemapLayout.Squarify([0, 0], 100, 100), r => Assert.Equal(default, r));
        Assert.Empty(TreemapLayout.Squarify([], 100, 100));
    }

    [Fact]
    public void Many_uneven_weights_cover_a_wide_and_a_tall_area()
    {
        var weights = Enumerable.Range(1, 40).Select(i => 1000.0 / (i * i) + 3).ToArray();
        AssertTiles(weights, TreemapLayout.Squarify(weights, 1000, 440), 1000, 440);
        AssertTiles(weights, TreemapLayout.Squarify(weights, 600, 720), 600, 720);
    }

    /// <summary>Pola proporcjonalne do wag, kafelki w obszarze i bez nakładania - razem cały obszar.</summary>
    private static void AssertTiles(double[] weights, IReadOnlyList<TreemapRect> rects, double width, double height)
    {
        const double Eps = 1e-6;
        var total = weights.Sum();
        for (var i = 0; i < rects.Count; i++)
        {
            var r = rects[i];
            Assert.Equal(weights[i] / total * width * height, r.Width * r.Height, 6);
            Assert.True(r.X >= -Eps && r.Y >= -Eps && r.X + r.Width <= width + Eps && r.Y + r.Height <= height + Eps, $"{r} poza obszarem");
            for (var j = i + 1; j < rects.Count; j++)
            {
                var o = rects[j];
                var overlap = Math.Max(0, Math.Min(r.X + r.Width, o.X + o.Width) - Math.Max(r.X, o.X))
                    * Math.Max(0, Math.Min(r.Y + r.Height, o.Y + o.Height) - Math.Max(r.Y, o.Y));
                Assert.True(overlap < Eps, $"{r} nachodzi na {o}");
            }
        }

        Assert.Equal(width * height, rects.Sum(r => r.Width * r.Height), 6);
    }

    private static TreemapRect Round(TreemapRect r) =>
        new(Math.Round(r.X, 9), Math.Round(r.Y, 9), Math.Round(r.Width, 9), Math.Round(r.Height, 9));
}
