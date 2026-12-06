using FinTeczka.Web.Components.Ui;

namespace FinTeczka.Web.Tests;

/// <summary>Zaznaczenie wierszy tabeli do działania na wielu naraz (kolumna SelectColumn, pasek SelectionBar).</summary>
public sealed class GridSelectionTests
{
    private sealed record Row(int Id, string Text);

    private static readonly Row[] Rows = [new(1, "a"), new(2, "b"), new(3, "c"), new(4, "d")];

    [Fact]
    public void Selection_follows_the_row_key_and_reports_only_real_changes()
    {
        var selection = new GridSelection<Row>(r => r.Id);
        var changes = 0;
        selection.Changed += () => changes++;

        selection.Set(Rows[0], true);
        selection.Set(Rows[0], true); // już zaznaczony - bez zdarzenia
        selection.Set(Rows[2], false); // nie był zaznaczony - bez zdarzenia
        Assert.Equal((1, 1), (selection.Count, changes));

        // Wiersz zbudowany od nowa po wczytaniu danych (inna treść, ten sam klucz) zostaje zaznaczony.
        Assert.True(selection.Contains(new Row(1, "po zmianie")));
        Assert.False(selection.Contains(Rows[1]));

        selection.SetAll(Rows, true); // jedno zdarzenie na wszystkie wiersze
        Assert.Equal((4, 2), (selection.Count, changes));
        Assert.Equal(Rows, selection.Of(Rows));

        selection.SetAll(Rows.Take(2), false);
        Assert.Equal([Rows[2], Rows[3]], selection.Of(Rows));
        Assert.Equal(3, changes);

        selection.Clear();
        selection.Clear(); // pusty - bez zdarzenia
        Assert.Equal((0, 4), (selection.Count, changes));
    }

    [Fact]
    public void Rows_that_left_the_table_or_the_filter_are_no_longer_selected()
    {
        var selection = new GridSelection<Row>(r => r.Id);
        selection.SetAll(Rows, true);
        var changes = 0;
        selection.Changed += () => changes++;

        selection.KeepOnly(Rows); // wszystkie nadal w tabeli - bez zmiany
        Assert.Equal((4, 0), (selection.Count, changes));

        selection.KeepOnly([Rows[1], Rows[3], new Row(9, "nowy")]); // filtr zostawił dwa wiersze, nowy nie zaznacza się sam
        Assert.Equal((2, 1), (selection.Count, changes));
        Assert.Equal([Rows[1], Rows[3]], selection.Of(Rows));

        selection.KeepOnly([]);
        Assert.Equal((0, 2), (selection.Count, changes));
        selection.KeepOnly([]); // puste zaznaczenie - nic do zrobienia
        Assert.Equal(2, changes);
    }
}
