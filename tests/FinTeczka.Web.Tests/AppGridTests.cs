using FinTeczka.Web.Components.Ui;

namespace FinTeczka.Web.Tests;

/// <summary>Domyślny wybór liczby wierszy tabeli (AppGrid bez własnego PageSizes).</summary>
public sealed class AppGridTests
{
    [Fact]
    public void Default_page_sizes_include_the_table_page_size_and_all_rows()
    {
        Assert.Equal([10, 20, 25, 50, 100, "All"], AppGrid<object>.DefaultPageSizes(20));
        Assert.Equal([10, 25, 50, 100, "All"], AppGrid<object>.DefaultPageSizes(25));
    }
}
