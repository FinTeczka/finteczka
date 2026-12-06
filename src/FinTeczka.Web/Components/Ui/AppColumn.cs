using Microsoft.AspNetCore.Components;
using Radzen;
using Radzen.Blazor;

namespace FinTeczka.Web.Components.Ui;

/// <summary>Rodzaj filtra w nagłówku kolumny - jak dotąd w <c>GridFilters</c>.</summary>
public enum ColumnFilter
{
    /// <summary>Lista wartości z wyszukiwaniem (konto, rodzaj, kategoria, waluta) - domyślny.</summary>
    List,
    /// <summary>Warunek (większe niż, przed datą) - liczby i daty.</summary>
    Condition,
    /// <summary>Warunek od razu „zawiera” - opisy, notatki, symbole (domyślne „zaczyna się od” nie znajduje słowa ze środka).</summary>
    Text,
    /// <summary>Bez filtra - kolumny z przyciskami.</summary>
    None,
}

/// <summary>Wyrównanie zawartości kolumny (liczby - do prawej, krojem o stałej szerokości jak w SfGrid).</summary>
public enum ColumnAlign
{
    Left,
    Right,
    Center,
}

/// <summary>Kolumna tabeli <see cref="AppGrid{TItem}"/> (zamiennik GridColumn): filtr według <see cref="ColumnFilter"/>, wyrównanie <see cref="ColumnAlign"/>.</summary>
public class AppColumn<TItem> : RadzenDataGridColumn<TItem>
    where TItem : notnull
{
    [Parameter] public ColumnFilter Filter { get; set; } = ColumnFilter.List;
    [Parameter] public ColumnAlign Align { get; set; } = ColumnAlign.Left;

    // Rodzaj filtra ustawiany przed inicjalizacją kolumny Radzen - ta na jego podstawie wybiera typ wartości filtra (lista wartości to
    // IEnumerable<T>); ustawiony dopiero w OnParametersSet zostawiał typ listy przy filtrze warunkiem i okienko filtra liczby rzucało wyjątek.
    protected override void OnInitialized()
    {
        Apply();
        if (Filter == ColumnFilter.Text)
        {
            // Tylko na starcie - później operator wybiera użytkownik w okienku filtra.
            FilterOperator = FilterOperator.Contains;
        }

        base.OnInitialized();
    }

    protected override void OnParametersSet()
    {
        Apply();
        base.OnParametersSet();
    }

    private void Apply()
    {
        switch (Filter)
        {
            case ColumnFilter.List:
                FilterMode = Radzen.FilterMode.CheckBoxList;
                // Lista wartości w całości: wirtualizowana wczytuje tylko widoczny fragment, a „zaznacz wszystko” w Radzen bierze wczytane
                // pozycje - po wpisaniu szukanego tekstu zaznaczało kilkanaście pierwszych zamiast wszystkich znalezionych.
                AllowCheckBoxListVirtualization = false;
                break;
            case ColumnFilter.Condition:
            case ColumnFilter.Text:
                FilterMode = Radzen.FilterMode.Advanced;
                break;
            case ColumnFilter.None:
                Filterable = false;
                break;
        }

        TextAlign = Align switch { ColumnAlign.Right => TextAlign.Right, ColumnAlign.Center => TextAlign.Center, _ => TextAlign.Left };
        // Zapamiętany wygląd tabeli (AppGrid SettingsKey) wiąże ustawienia z kolumną po identyfikatorze - bez niego kolumny z samym szablonem
        // nie miałyby swojej szerokości i kolejności. Kolumny bez tytułu (przyciski) nie trafiają do wyboru widocznych kolumn.
        UniqueID ??= Property ?? Title;
        if (string.IsNullOrEmpty(Title))
        {
            Pickable = false;
        }
    }
}
