using System.Globalization;
using FinTeczka.Web.Services;

namespace FinTeczka.Web.Tests;

/// <summary>Radzen w barwach i języku aplikacji (docs/plan-migracji-radzen.md, etap 0): polskie teksty komponentów i kolory serii wykresów.</summary>
public class RadzenThemeTests
{
    [Fact]
    public void Every_translated_key_exists_in_radzen_resources_and_grid_and_pager_texts_are_polish()
    {
        var localizer = new RadzenLocalizer();
        foreach (var key in RadzenLocalizer.Keys)
        {
            Assert.True(Radzen.Blazor.RadzenStrings.ResourceManager.GetString(key, CultureInfo.InvariantCulture) is not null, $"Radzen nie zna klucza {key}");
        }

        Assert.Equal("Strona {0} z {1} (pozycji: {2})", localizer.Get("Pager_PagingSummaryFormat", CultureInfo.GetCultureInfo("pl-PL")));
        Assert.Equal("Wyczyść", localizer.Get("DataGrid_ClearFilterText", CultureInfo.GetCultureInfo("pl-PL")));
        Assert.Null(localizer.Get("Spreadsheet_FileTab", CultureInfo.GetCultureInfo("pl-PL"))); // komponent nieużywany - tekst wbudowany
    }

    [Fact]
    public void Chart_series_colors_become_24_radzen_theme_variables_in_palette_order()
    {
        var css = ChartColors.Standard.CssVariables;

        Assert.Equal(24, css.Split(';', StringSplitOptions.RemoveEmptyEntries).Length);
        Assert.StartsWith($"--rz-series-1:{ChartColors.Standard.At(0)};--rz-series-2:{ChartColors.Standard.At(1)};", css, StringComparison.Ordinal);
        Assert.Contains($"--rz-series-24:{ChartColors.Standard.At(23)};", css, StringComparison.Ordinal);
    }
}
