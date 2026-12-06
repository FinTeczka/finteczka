using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.FileProviders;

namespace FinTeczka.Web.Components.Analytics;

/// <summary>
/// Kształty krajów mapy portfela (<see cref="WorldMapCard"/>) z <c>wwwroot/data/world-map.json</c> (GeoJSON z Natural Earth 1:110m, kod ISO
/// kraju we właściwości „iso” - plik robi <c>tools/world-map.py</c>) jako ścieżki SVG w rzucie Mercatora - jak domyślny rzut SfMaps, bez Antarktydy (szerokości od 60° S do 84° N). Liczone raz na proces.
/// Plik czyta się przez <c>WebRootFileProvider</c>, a nie ścieżkę <c>WebRootPath</c>: w osobnym hoście, który wpina moduły
/// (<see cref="FinTeczka.Web.Services.IFinTeczkaWebModule"/>) i jest uruchomiony z katalogu swojego projektu, zasoby FinTeczka.Web są dostępne tylko przez manifest
/// statycznych zasobów, a katalogu wwwroot hosta nie ma.
/// </summary>
public static class WorldShapes
{
    /// <summary>Szerokość mapy w jednostkach SVG (viewBox).</summary>
    public const double Width = 1000;
    private const double North = 84, South = -60;

    private static readonly double Top = Project(North), Bottom = Project(South);
    private static IReadOnlyList<(string? Iso, string Path)>? shapes;
    private static IReadOnlySet<string>? codes;
    private static readonly Lock Gate = new();

    /// <summary>Wysokość mapy w jednostkach SVG.</summary>
    public static double Height => (Bottom - Top) * Width / (2 * Math.PI);

    /// <summary>Kraje z pliku: kod ISO 3166-1 alfa-2 (null - obszar bez kodu, np. Somaliland) i ścieżka SVG (kolejność z pliku).</summary>
    public static IReadOnlyList<(string? Iso, string Path)> All(IFileProvider webRoot)
    {
        lock (Gate)
        {
            return shapes ??= Load(webRoot.GetFileInfo("data/world-map.json"));
        }
    }

    /// <summary>Kody krajów, które są na mapie (pozostałe karta wypisuje pod mapą).</summary>
    public static IReadOnlySet<string> Codes(IFileProvider webRoot)
    {
        lock (Gate)
        {
            return codes ??= All(webRoot).Select(s => s.Iso).OfType<string>().ToHashSet(StringComparer.Ordinal);
        }
    }

    /// <summary>Rzut Mercatora szerokości geograficznej (radiany „w dół” od równika).</summary>
    private static double Project(double latitude) => -Math.Log(Math.Tan(Math.PI / 4 + latitude * Math.PI / 360));

    private static List<(string?, string)> Load(IFileInfo file)
    {
        if (!file.Exists)
        {
            throw new FileNotFoundException("Brak pliku mapy świata wwwroot/data/world-map.json.");
        }

        using var stream = file.CreateReadStream();
        using var document = JsonDocument.Parse(stream);
        var result = new List<(string?, string)>();
        var scale = Width / (2 * Math.PI);
        foreach (var feature in document.RootElement.GetProperty("features").EnumerateArray())
        {
            var iso = feature.GetProperty("properties").TryGetProperty("iso", out var code) ? code.GetString() : null;
            var geometry = feature.GetProperty("geometry");
            var polygons = geometry.GetProperty("type").GetString() == "MultiPolygon"
                ? geometry.GetProperty("coordinates").EnumerateArray().ToList()
                : [geometry.GetProperty("coordinates")];
            var path = new StringBuilder();
            foreach (var ring in polygons.SelectMany(polygon => polygon.EnumerateArray()))
            {
                var first = true;
                foreach (var point in ring.EnumerateArray())
                {
                    var x = (point[0].GetDouble() + 180) / 360 * Width;
                    var y = (Project(Math.Clamp(point[1].GetDouble(), South, North)) - Top) * scale;
                    path.Append(first ? 'M' : 'L').Append(x.ToString("0.#", CultureInfo.InvariantCulture)).Append(',')
                        .Append(y.ToString("0.#", CultureInfo.InvariantCulture));
                    first = false;
                }

                path.Append('Z');
            }

            result.Add((iso, path.ToString()));
        }

        return result;
    }
}
