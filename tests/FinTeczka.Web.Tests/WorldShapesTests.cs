using FinTeczka.Web.Components.Analytics;
using Microsoft.Extensions.FileProviders;

namespace FinTeczka.Web.Tests;

/// <summary>Mapa świata karty „Kraje” (wwwroot/data/world-map.json z Natural Earth, tools/world-map.py): kraje po kodzie ISO.</summary>
public sealed class WorldShapesTests
{
    [Fact]
    public void Map_has_countries_by_iso_code_without_antarctica()
    {
        using var webRoot = new PhysicalFileProvider(Path.Combine(RepoPaths.Root(), "src", "FinTeczka.Web", "wwwroot"));
        var shapes = WorldShapes.All(webRoot);
        var codes = shapes.Select(s => s.Iso).OfType<string>().ToList();

        Assert.InRange(shapes.Count, 170, 180);
        Assert.Equal(codes.Count, codes.Distinct().Count());
        // Francja i Norwegia nie mają kodu w ISO_A2 Natural Earth - skrypt bierze ISO_A2_EH; Tajwan - „TW”, nie „CN-TW”.
        Assert.Superset(new HashSet<string> { "PL", "US", "GB", "DE", "FR", "NO", "TW", "KR", "CZ", "IE", "NL", "CH", "JP", "CN" }, WorldShapes.Codes(webRoot).ToHashSet());
        Assert.DoesNotContain("AQ", codes);
        Assert.All(codes, c => Assert.Matches("^[A-Z]{2}$", c));
        Assert.All(shapes, s => Assert.StartsWith("M", s.Path, StringComparison.Ordinal));
    }
}
