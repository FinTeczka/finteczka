using FinTeczka.Application.Services;

namespace FinTeczka.Application.Tests;

/// <summary>Układ Pulpitu z własnych kafelków: wiersze w złotym podziale, odczyt i zapis układu, zmiana rozmiaru i kolejności.</summary>
public class DashboardLayoutTests
{
    private static DashboardTile Tile(string id, DashboardTileSize size) => new(id, size);

    [Fact]
    public void Default_layout_makes_four_golden_rows()
    {
        var rows = DashboardLayout.Pack(DashboardLayout.Default);

        Assert.Equal([4, 2, 3, 2], rows.Select(r => r.Tiles.Count));
        Assert.True(rows[0].NumbersOnly);
        Assert.False(rows[1].NumbersOnly);
        // wykres z alokacją: 61,8% : 38,2%; dwie listy z rachunkami: 38,2% : 38,2% : 23,6%
        Assert.Equal(0.618, rows[1].WidestShare, 3);
        Assert.Equal(0.382, rows[2].WidestShare, 3);
        Assert.Equal("minmax(0, 2.618fr) minmax(0, 1.618fr)", rows[1].Columns);
        Assert.Equal(0.25, rows[0].WidestShare, 3);
    }

    [Fact]
    public void Row_closes_when_the_next_tile_does_not_fit()
    {
        var five = Enumerable.Repeat(0, 5).Select((_, i) => Tile(DashboardLayout.Catalog[i].Id, DashboardTileSize.Small));
        Assert.Equal([4, 1], DashboardLayout.Pack(five).Select(r => r.Tiles.Count));

        var mixed = new[]
        {
            Tile(DashboardLayout.Value, DashboardTileSize.Small), Tile(DashboardLayout.Gain, DashboardTileSize.Small), Tile(DashboardLayout.Tax, DashboardTileSize.Small),
            Tile(DashboardLayout.Allocation, DashboardTileSize.Medium), Tile(DashboardLayout.Chart, DashboardTileSize.Full), Tile(DashboardLayout.Top, DashboardTileSize.Large),
            Tile(DashboardLayout.Accounts, DashboardTileSize.Small),
        };
        var rows = DashboardLayout.Pack(mixed);
        Assert.Equal([3, 1, 1, 2], rows.Select(r => r.Tiles.Count));
        Assert.Equal(1, rows[2].WidestShare, 6);                         // cały wiersz - sam
        Assert.Equal(DashboardLayout.Top, rows[3].Tiles[0].Id);
    }

    [Fact]
    public void One_or_two_number_tiles_keep_their_width_instead_of_filling_the_row()
    {
        var single = DashboardLayout.Pack([Tile(DashboardLayout.Tax, DashboardTileSize.Small)])[0];
        Assert.Equal("minmax(0, 1fr) minmax(0, 3.236fr)", single.Columns);
        Assert.Equal(0.236, single.WidestShare, 3);                       // tak jak mały kafelek obok dwóch średnich

        var pair = DashboardLayout.Pack([Tile(DashboardLayout.Tax, DashboardTileSize.Small), Tile(DashboardLayout.Cash, DashboardTileSize.Small)])[0];
        Assert.Equal("minmax(0, 1fr) minmax(0, 1fr) minmax(0, 2.236fr)", pair.Columns);

        // trzy liczby i każdy wiersz z wykresem albo listą wypełniają szerokość
        var three = DashboardLayout.Pack([Tile(DashboardLayout.Tax, DashboardTileSize.Small), Tile(DashboardLayout.Cash, DashboardTileSize.Small), Tile(DashboardLayout.Gain, DashboardTileSize.Small)])[0];
        Assert.Equal(0, three.Filler);
        Assert.Equal(0, DashboardLayout.Pack([Tile(DashboardLayout.Top, DashboardTileSize.Medium)])[0].Filler);
    }

    [Fact]
    public void Full_width_equals_large_plus_medium_and_two_medium_plus_small()
    {
        var full = DashboardLayout.Weight(DashboardTileSize.Full);
        Assert.Equal(full, DashboardLayout.Weight(DashboardTileSize.Large) + DashboardLayout.Weight(DashboardTileSize.Medium), 9);
        Assert.Equal(full, 2 * DashboardLayout.Weight(DashboardTileSize.Medium) + DashboardLayout.Weight(DashboardTileSize.Small), 9);
        Assert.Equal(full, DashboardLayout.RowCapacity, 9);
    }

    [Fact]
    public void Layout_survives_save_and_read()
    {
        var layout = new[] { Tile(DashboardLayout.Map, DashboardTileSize.Full), Tile(DashboardLayout.Cash, DashboardTileSize.Medium), Tile(DashboardLayout.Value, DashboardTileSize.Small) };

        var read = DashboardLayout.Parse(DashboardLayout.Serialize(layout));

        Assert.Equal(layout, read);
    }

    [Fact]
    public void Missing_or_broken_record_gives_the_default_layout_and_an_empty_list_stays_empty()
    {
        Assert.Same(DashboardLayout.Default, DashboardLayout.Parse(null));
        Assert.Same(DashboardLayout.Default, DashboardLayout.Parse("  "));
        Assert.Same(DashboardLayout.Default, DashboardLayout.Parse("{nie json"));
        Assert.Empty(DashboardLayout.Parse("[]"));
    }

    [Fact]
    public void Reading_drops_unknown_and_repeated_tiles_and_fixes_sizes()
    {
        var read = DashboardLayout.Parse("""
            [{"id":"value","size":"small"},{"id":"dawny-kafelek","size":"large"},{"id":"value","size":"medium"},
             {"id":"chart","size":"small"},{"id":"tax","size":"olbrzymi"},{"id":"top"}]
            """);

        Assert.Equal(
        [
            Tile(DashboardLayout.Value, DashboardTileSize.Small),
            Tile(DashboardLayout.Chart, DashboardTileSize.Large),      // wykres nie ma rozmiaru małego - domyślny
            Tile(DashboardLayout.Tax, DashboardTileSize.Small),
            Tile(DashboardLayout.Top, DashboardTileSize.Medium),
        ], read);
    }

    [Fact]
    public void Every_default_tile_is_in_the_catalog_with_an_allowed_size()
    {
        Assert.Equal(DashboardLayout.Default, DashboardLayout.Normalize(DashboardLayout.Default));
        Assert.Equal(DashboardLayout.Catalog.Count, DashboardLayout.Catalog.Select(d => d.Id).Distinct().Count());
        Assert.All(DashboardLayout.Catalog, d => Assert.Contains(d.DefaultSize, d.Sizes));
    }

    [Fact]
    public void Resize_moves_within_the_sizes_of_the_tile()
    {
        var chart = Tile(DashboardLayout.Chart, DashboardTileSize.Large);
        Assert.Equal(DashboardTileSize.Full, DashboardLayout.Resize(chart, 1));
        Assert.Equal(DashboardTileSize.Medium, DashboardLayout.Resize(chart, -1));
        Assert.Equal(DashboardTileSize.Full, DashboardLayout.Resize(chart with { Size = DashboardTileSize.Full }, 1));
        Assert.Equal(DashboardTileSize.Small, DashboardLayout.Resize(Tile(DashboardLayout.Value, DashboardTileSize.Small), -1));
    }

    [Fact]
    public void Move_puts_the_tile_in_the_place_of_another()
    {
        var layout = DashboardLayout.Default;

        var later = DashboardLayout.Move(layout, DashboardLayout.Value, DashboardLayout.Unrealized);
        Assert.Equal([DashboardLayout.Gain, DashboardLayout.Unrealized, DashboardLayout.Value, DashboardLayout.Tax], later.Take(4).Select(t => t.Id));

        var earlier = DashboardLayout.Move(layout, DashboardLayout.Allocation, DashboardLayout.Value);
        Assert.Equal(DashboardLayout.Allocation, earlier[0].Id);
        Assert.Equal(layout.Count, earlier.Count);
        Assert.Same(layout, DashboardLayout.Move(layout, DashboardLayout.Value, "nieznany"));
    }

    [Fact]
    public void Missing_lists_catalog_tiles_that_are_not_on_the_dashboard()
    {
        var missing = DashboardLayout.Missing(DashboardLayout.Default).Select(d => d.Id);

        Assert.Equal([DashboardLayout.Cash, DashboardLayout.Income, DashboardLayout.Bonds, DashboardLayout.NetWorth, DashboardLayout.Map, DashboardLayout.Movers], missing);
    }
}
