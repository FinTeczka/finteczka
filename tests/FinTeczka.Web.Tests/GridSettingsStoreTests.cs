using System.Text.Json;
using FinTeczka.Web.Services;
using Radzen;

namespace FinTeczka.Web.Tests;

/// <summary>Zapamiętany wygląd tabel (AppGrid z kluczem): co trafia do ustawienia użytkownika i jak znosi uszkodzony zapis.</summary>
public sealed class GridSettingsStoreTests
{
    [Fact]
    public void Layout_keeps_columns_groups_and_page_size_but_not_the_page()
    {
        var settings = new DataGridSettings
        {
            Columns =
            [
                new DataGridColumnSettings
                {
                    UniqueID = "Date", Property = "Date", Visible = true, Width = "120px", OrderIndex = 1, SortOrder = SortOrder.Descending, SortIndex = 0,
                },
                new DataGridColumnSettings { UniqueID = "Type", Property = "Type", Visible = false, FilterValue = new[] { "Dywidenda", "Kupno" } },
            ],
            Groups = [new GroupDescriptor { Property = "Type", Title = "Operacja", SortOrder = SortOrder.Ascending }],
            CurrentPage = 7,
            PageSize = 100,
        };

        var restored = GridSettingsStore.Unpack(GridSettingsStore.Pack(settings));

        Assert.NotNull(restored);
        Assert.Null(restored.CurrentPage); // tabela otwiera się na pierwszej stronie
        Assert.Equal(100, restored.PageSize);
        var date = restored.Columns.Single(c => c.UniqueID == "Date");
        Assert.Equal(("120px", 1, SortOrder.Descending, 0), (date.Width, date.OrderIndex, date.SortOrder, date.SortIndex));
        var type = restored.Columns.Single(c => c.UniqueID == "Type");
        Assert.False(type.Visible);
        // Wartości filtra wracają jako JSON - zamienia je tabela Radzen według typu kolumny (LoadSettings).
        Assert.Equal("""["Dywidenda","Kupno"]""", JsonSerializer.Serialize(type.FilterValue));
        Assert.Equal(("Type", "Operacja"), (restored.Groups.Single().Property, restored.Groups.Single().Title));
    }

    [Fact]
    public void Damaged_records_give_the_default_layout()
    {
        Assert.Null(GridSettingsStore.Unpack("{zepsute"));
        Assert.Empty(GridSettingsStore.Parse(null));
        Assert.Empty(GridSettingsStore.Parse("[1, 2]"));
        Assert.Empty(GridSettingsStore.Parse("{zepsute"));

        var grids = GridSettingsStore.Parse("""{"Operacje": "{}", "Portfel.Pozycje": "{zepsute"}""");
        Assert.Equal(["Operacje", "Portfel.Pozycje"], grids.Keys.Order(StringComparer.Ordinal));
        Assert.NotNull(GridSettingsStore.Unpack(grids["Operacje"]));
        Assert.Null(GridSettingsStore.Unpack(grids["Portfel.Pozycje"])); // jedna uszkodzona tabela nie psuje pozostałych
    }
}
