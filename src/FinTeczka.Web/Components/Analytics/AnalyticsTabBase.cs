using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Domain.Common;
using FinTeczka.Web.Services;
using Microsoft.AspNetCore.Components;

namespace FinTeczka.Web.Components.Analytics;

/// <summary>Zakładka analiz na stronie Wskaźniki: dane liczone dla bieżącego okresu i kont, przeliczane po ich zmianie.</summary>
public abstract class AnalyticsTabBase : ComponentBase, IDisposable
{
    [Inject] protected PortfolioAnalyticsService Analytics { get; set; } = default!;
    [Inject] protected UserContext Ctx { get; set; } = default!;
    [Inject] protected ToastService Toast { get; set; } = default!;

    [Parameter, EditorRequired] public PerformanceRequest Request { get; set; } = default!;

    protected bool Loading { get; private set; } = true;
    private PerformanceRequest? _loadedFor;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;

    protected override async Task OnParametersSetAsync()
    {
        if (ReferenceEquals(_loadedFor, Request))
        {
            return;
        }

        var request = Request;
        _loadedFor = request;
        Loading = true;
        // Wyliczenia po kolei: wcześniejsze (np. długi okres MAX z pobieraniem notowań) kończy się przed nowszym, więc jego wynik
        // nie nadpisze nowszego; oczekujące, które w międzyczasie zastąpiło kolejne żądanie, jest pomijane.
        await _gate.WaitAsync();
        try
        {
            if (!ReferenceEquals(_loadedFor, request))
            {
                return;
            }

            await LoadAsync();
        }
        catch (Exception ex) when (ex is DomainException or AccessDeniedException)
        {
            Toast.Error(ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || ex.InnerException is TimeoutException)
        {
            Toast.Error("Nie udało się policzyć analizy: " + ex.Message);
        }
        finally
        {
            if (!_disposed)
            {
                _gate.Release(); // zakładka zamknięta w trakcie wyliczeń - blokada już zwolniona razem z komponentem
            }

            if (ReferenceEquals(_loadedFor, request))
            {
                Loading = false;
            }
        }
    }

    protected abstract Task LoadAsync();

    protected static string Pct(double? value) => value is null ? "—" : Fmt.Pct(value);

    protected static string Pct(decimal? value) => value is null ? "—" : Fmt.Pct((double)value.Value);

    protected static DateTime At(DateOnly date) => date.ToDateTime(TimeOnly.MinValue);

    /// <summary>
    /// Klucz przybliżenia wykresów (ChartZoomArea Key): właściciel, okres i wybrane konta - po ich zmianie wykres wraca do całości. Nie samo
    /// żądanie: powstaje od nowa przy każdym przeliczeniu (także po odświeżeniu notowań), a wtedy przybliżenie ma zostać.
    /// </summary>
    public static object? ZoomKeyOf(PerformanceRequest? request) => request is null ? null
        : (request.OwnerId, request.From, request.AccountIds is { } ids ? string.Join(",", ids.Order()) : "");

    protected object? ZoomKey => ZoomKeyOf(Request);

    public void Dispose()
    {
        _disposed = true;
        _gate.Dispose();
        GC.SuppressFinalize(this);
    }
}
