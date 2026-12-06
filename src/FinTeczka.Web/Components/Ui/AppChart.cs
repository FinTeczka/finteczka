using Microsoft.AspNetCore.Components;
using Radzen.Blazor;

namespace FinTeczka.Web.Components.Ui;

/// <summary>
/// <see cref="RadzenChart"/> z szerokością zmierzoną w przeglądarce - do tego, co zależy od gęstości podziałki, np. formatu etykiet osi dat
/// (krok osi dat Radzen wybiera z szerokości obszaru wykresu) albo szerokości świec. Radzen trzyma szerokość jako właściwość chronioną.
/// </summary>
public class AppChart : RadzenChart
{
    private double? notified;

    /// <summary>Szerokość wykresu w pikselach; null przed pierwszym pomiarem.</summary>
    public double? MeasuredChartWidth => Width;

    /// <summary>Nowa zmierzona szerokość (pierwszy pomiar albo zmiana okna) - strona przelicza to, co od niej zależy.</summary>
    [Parameter] public EventCallback<double> Measured { get; set; }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        await base.OnAfterRenderAsync(firstRender);
        if (Width is { } width && width != notified && Measured.HasDelegate)
        {
            notified = width;
            await Measured.InvokeAsync(width);
        }
    }
}
