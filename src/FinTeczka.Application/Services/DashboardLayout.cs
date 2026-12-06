using System.Globalization;
using System.Text.Json;

namespace FinTeczka.Application.Services;

/// <summary>
/// Rozmiar kafelka Pulpitu. Szerokości to kolejne potęgi złotej liczby φ (1 : φ : φ² : φ³), więc kafelki w wierszu dzielą go w złotym
/// podziale: duży ze średnim 61,8% : 38,2%, dwa średnie z małym 38,2% : 38,2% : 23,6%, a „cały wiersz” (φ³ = 2φ + 1) to właśnie ich suma.
/// </summary>
public enum DashboardTileSize
{
    Small = 0,
    Medium = 1,
    Large = 2,
    Full = 3,
}

/// <summary>Grupa w katalogu kafelków: liczby (kafelki z jedną wartością) albo wykresy i listy.</summary>
public enum DashboardTileGroup
{
    Numbers = 0,
    Panels = 1,
}

/// <summary>Kafelek z katalogu Pulpitu.</summary>
/// <param name="Id">Stały identyfikator - trafia do zapisu układu, więc się nie zmienia.</param>
/// <param name="Icon">Nazwa ikony programu.</param>
/// <param name="Sizes">Rozmiary do wyboru, rosnąco.</param>
/// <param name="OwnerOnly">Dane prywatne właściciela (majątek) - kafelka nie ma przy oglądaniu udostępnionego portfela.</param>
public sealed record DashboardTileDefinition(string Id, string Title, string Icon, DashboardTileGroup Group, DashboardTileSize DefaultSize,
    IReadOnlyList<DashboardTileSize> Sizes, bool OwnerOnly = false);

/// <summary>Kafelek na Pulpicie użytkownika: który i w jakim rozmiarze; kolejność to kolejność na liście.</summary>
public sealed record DashboardTile(string Id, DashboardTileSize Size);

/// <summary>Wiersz Pulpitu po ułożeniu kafelków (<see cref="DashboardLayout.Pack"/>).</summary>
public sealed record DashboardRow(IReadOnlyList<DashboardTile> Tiles)
{
    private double Used => Tiles.Sum(t => DashboardLayout.Weight(t.Size));

    /// <summary>
    /// Pusta reszta wiersza: jeden albo dwa kafelki z liczbami (najwyżej połowa pojemności wiersza) zostają w swojej szerokości zamiast
    /// rozciągać się na cały ekran. Pozostałe wiersze kafelki wypełniają w proporcji wag.
    /// </summary>
    public double Filler => NumbersOnly && Used <= DashboardLayout.RowCapacity / 2 + 1e-9 ? DashboardLayout.RowCapacity - Used : 0;

    /// <summary>Kolumny siatki CSS - szerokości w proporcji wag kafelków (i pustej reszty, gdy jest).</summary>
    public string Columns => string.Join(' ', Tiles.Select(t => DashboardLayout.Weight(t.Size)).Concat(Filler > 0 ? [Filler] : [])
        .Select(w => $"minmax(0, {w.ToString("0.###", CultureInfo.InvariantCulture)}fr)"));

    /// <summary>Udział najszerszego kafelka w szerokości wiersza - z niego liczy się wysokość wiersza (szerokość / φ: najszerszy kafelek
    /// jest złotym prostokątem, a średni obok dużego wychodzi kwadratem).</summary>
    public double WidestShare => Tiles.Max(t => DashboardLayout.Weight(t.Size)) / (Used + Filler);

    /// <summary>Wiersz samych liczb - niższy niż wiersz z wykresem albo listą.</summary>
    public bool NumbersOnly => Tiles.All(t => DashboardLayout.Find(t.Id)?.Group == DashboardTileGroup.Numbers);
}

/// <summary>
/// Układ Pulpitu z własnych kafelków (ustawienie użytkownika <c>Ui.Dashboard</c>): katalog kafelków, układ domyślny, odczyt i zapis układu
/// oraz ułożenie kafelków w wiersze. Czyste funkcje - stan trzyma strona.
/// </summary>
public static class DashboardLayout
{
    /// <summary>Złota liczba φ.</summary>
    public const double Phi = 1.6180339887498949;

    /// <summary>Pojemność wiersza: φ³ - mieści duży ze średnim, dwa średnie z małym albo cztery małe (te rozciągają się po równo).</summary>
    public static readonly double RowCapacity = Math.Pow(Phi, 3);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly DashboardTileSize[] NumberSizes = [DashboardTileSize.Small, DashboardTileSize.Medium];
    private static readonly DashboardTileSize[] PanelSizes = [DashboardTileSize.Medium, DashboardTileSize.Large, DashboardTileSize.Full];
    private static readonly DashboardTileSize[] ListSizes = [DashboardTileSize.Small, DashboardTileSize.Medium, DashboardTileSize.Large];

    public const string Value = "value", Gain = "gain", Unrealized = "unrealized", Tax = "tax", Cash = "cash", Income = "income", Bonds = "bonds",
        NetWorth = "net-worth", Chart = "chart", Allocation = "allocation", Top = "top", Markets = "markets", Accounts = "accounts",
        Recent = "recent", Events = "events", Map = "map", Movers = "movers";

    /// <summary>Wszystkie kafelki do wyboru - w kolejności katalogu.</summary>
    public static IReadOnlyList<DashboardTileDefinition> Catalog { get; } =
    [
        new(Value, "Wartość portfela", "wallet", DashboardTileGroup.Numbers, DashboardTileSize.Small, NumberSizes),
        new(Gain, "Zysk całkowity", "trending-up", DashboardTileGroup.Numbers, DashboardTileSize.Small, NumberSizes),
        new(Unrealized, "Niezrealizowany zysk", "activity", DashboardTileGroup.Numbers, DashboardTileSize.Small, NumberSizes),
        new(Tax, "Podatek za bieżący rok", "receipt", DashboardTileGroup.Numbers, DashboardTileSize.Small, NumberSizes),
        new(Cash, "Gotówka na rachunkach", "banknote", DashboardTileGroup.Numbers, DashboardTileSize.Small, NumberSizes),
        new(Income, "Dywidendy i odsetki", "coins", DashboardTileGroup.Numbers, DashboardTileSize.Small, NumberSizes),
        new(Bonds, "Obligacje skarbowe", "landmark", DashboardTileGroup.Numbers, DashboardTileSize.Small, NumberSizes),
        new(NetWorth, "Majątek netto", "target", DashboardTileGroup.Numbers, DashboardTileSize.Small, NumberSizes, OwnerOnly: true),
        new(Chart, "Wartość portfela w czasie", "activity", DashboardTileGroup.Panels, DashboardTileSize.Large, PanelSizes),
        new(Allocation, "Alokacja", "pie", DashboardTileGroup.Panels, DashboardTileSize.Medium, PanelSizes),
        new(Top, "Największe pozycje", "briefcase", DashboardTileGroup.Panels, DashboardTileSize.Medium, ListSizes),
        new(Markets, "Rynki", "globe", DashboardTileGroup.Panels, DashboardTileSize.Medium, ListSizes),
        new(Accounts, "Rachunki inwestycyjne", "wallet", DashboardTileGroup.Panels, DashboardTileSize.Small, ListSizes),
        new(Recent, "Ostatnie operacje", "list", DashboardTileGroup.Panels, DashboardTileSize.Large, PanelSizes),
        new(Events, "Przychody i wydarzenia", "calendar", DashboardTileGroup.Panels, DashboardTileSize.Medium, PanelSizes),
        new(Map, "Mapa pozycji", "treemap", DashboardTileGroup.Panels, DashboardTileSize.Large, PanelSizes),
        new(Movers, "Dziś w portfelu", "zap", DashboardTileGroup.Panels, DashboardTileSize.Medium, ListSizes),
    ];

    /// <summary>Układ domyślny - cztery wiersze w złotym podziale: liczby, wykres z alokacją, listy, operacje z wydarzeniami.</summary>
    public static IReadOnlyList<DashboardTile> Default { get; } =
    [
        new(Value, DashboardTileSize.Small), new(Gain, DashboardTileSize.Small), new(Unrealized, DashboardTileSize.Small), new(Tax, DashboardTileSize.Small),
        new(Chart, DashboardTileSize.Large), new(Allocation, DashboardTileSize.Medium),
        new(Top, DashboardTileSize.Medium), new(Markets, DashboardTileSize.Medium), new(Accounts, DashboardTileSize.Small),
        new(Recent, DashboardTileSize.Large), new(Events, DashboardTileSize.Medium),
    ];

    public static DashboardTileDefinition? Find(string id) => Catalog.FirstOrDefault(d => d.Id == id);

    /// <summary>Waga szerokości kafelka: 1, φ, φ², φ³.</summary>
    public static double Weight(DashboardTileSize size) => Math.Pow(Phi, (int)size);

    /// <summary>Nazwa rozmiaru w oknie układania.</summary>
    public static string SizeName(DashboardTileSize size) => size switch
    {
        DashboardTileSize.Small => "mały",
        DashboardTileSize.Medium => "średni",
        DashboardTileSize.Large => "duży",
        _ => "cały wiersz",
    };

    /// <summary>Układ z zapisu: bez zapisu albo przy uszkodzonym zapisie - domyślny; pusta lista to świadomie pusty Pulpit.</summary>
    public static IReadOnlyList<DashboardTile> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Default;
        }

        try
        {
            return JsonSerializer.Deserialize<List<Stored>>(json, Json) is { } stored
                ? Normalize(stored.Select(s => new DashboardTile(s.Id ?? "", Enum.TryParse<DashboardTileSize>(s.Size, true, out var size) ? size : (DashboardTileSize)(-1))))
                : Default;
        }
        catch (JsonException)
        {
            return Default;
        }
    }

    public static string Serialize(IEnumerable<DashboardTile> tiles) =>
        JsonSerializer.Serialize(Normalize(tiles).Select(t => new Stored(t.Id, t.Size.ToString().ToLowerInvariant())), Json);

    /// <summary>Tylko kafelki z katalogu, każdy raz, w rozmiarze, który kafelek dopuszcza (inny - rozmiar domyślny kafelka).</summary>
    public static IReadOnlyList<DashboardTile> Normalize(IEnumerable<DashboardTile> tiles)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<DashboardTile>();
        foreach (var tile in tiles)
        {
            if (Find(tile.Id) is { } definition && seen.Add(tile.Id))
            {
                result.Add(definition.Sizes.Contains(tile.Size) ? tile : tile with { Size = definition.DefaultSize });
            }
        }

        return result;
    }

    /// <summary>Kafelki katalogu, których nie ma w układzie - do dodania.</summary>
    public static IReadOnlyList<DashboardTileDefinition> Missing(IEnumerable<DashboardTile> tiles)
    {
        var used = tiles.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        return Catalog.Where(d => !used.Contains(d.Id)).ToList();
    }

    /// <summary>Następny (krok 1) albo poprzedni (krok -1) rozmiar kafelka z dopuszczonych; na końcu zakresu - bez zmiany.</summary>
    public static DashboardTileSize Resize(DashboardTile tile, int step)
    {
        if (Find(tile.Id) is not { } definition)
        {
            return tile.Size;
        }

        var index = Math.Max(0, definition.Sizes.ToList().IndexOf(tile.Size));
        return definition.Sizes[Math.Clamp(index + step, 0, definition.Sizes.Count - 1)];
    }

    /// <summary>Przeniesienie kafelka na miejsce innego (przeciągnięcie): pozostałe przesuwają się o jedno miejsce.</summary>
    public static IReadOnlyList<DashboardTile> Move(IReadOnlyList<DashboardTile> tiles, string id, string targetId)
    {
        var from = IndexOf(tiles, id);
        var to = IndexOf(tiles, targetId);
        if (from < 0 || to < 0 || from == to)
        {
            return tiles;
        }

        var list = tiles.ToList();
        var moved = list[from];
        list.RemoveAt(from);
        list.Insert(to, moved);
        return list;
    }

    /// <summary>
    /// Ułożenie w wiersze: kafelki idą po kolei, wiersz zamyka się, gdy następny by się nie zmieścił (suma wag ponad φ³). Wiersz zawsze
    /// wypełnia szerokość - kafelki dzielą ją w proporcji wag. Kafelki spoza katalogu są pomijane.
    /// </summary>
    public static IReadOnlyList<DashboardRow> Pack(IEnumerable<DashboardTile> tiles)
    {
        var rows = new List<DashboardRow>();
        var current = new List<DashboardTile>();
        var used = 0d;
        foreach (var tile in tiles.Where(t => Find(t.Id) is not null))
        {
            var weight = Weight(tile.Size);
            if (current.Count > 0 && used + weight > RowCapacity + 1e-9)
            {
                rows.Add(new DashboardRow(current));
                current = [];
                used = 0;
            }

            current.Add(tile);
            used += weight;
        }

        if (current.Count > 0)
        {
            rows.Add(new DashboardRow(current));
        }

        return rows;
    }

    private static int IndexOf(IReadOnlyList<DashboardTile> tiles, string id)
    {
        for (var i = 0; i < tiles.Count; i++)
        {
            if (tiles[i].Id == id)
            {
                return i;
            }
        }

        return -1;
    }

    private sealed record Stored(string? Id, string? Size);
}
