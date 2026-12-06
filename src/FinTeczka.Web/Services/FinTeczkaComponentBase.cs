using FinTeczka.Application.Common;
using FinTeczka.Domain.Common;
using Microsoft.AspNetCore.Components;

namespace FinTeczka.Web.Services;

/// <summary>
/// Bazowy komponent strony: inicjalizacja kontekstu użytkownika, obsługa błędów biznesowych (toast)
/// i automatyczne przeładowanie danych po odświeżeniu notowań w tle lub zmianie danych portfela.
/// </summary>
public abstract class FinTeczkaComponentBase : ComponentBase, IDisposable
{
    private int _reloadPending;
    private bool _disposed;

    [Inject] protected UserContext Ctx { get; set; } = default!;
    [Inject] protected ToastService Toast { get; set; } = default!;
    [Inject] protected AppEvents Events { get; set; } = default!;
    [Inject] protected NavigationManager Nav { get; set; } = default!;
    [Inject] protected ILogger<FinTeczkaComponentBase> Logger { get; set; } = default!;

    protected bool Loading { get; set; } = true;

    protected virtual bool ReloadOnMarketData => true;

    /// <summary>
    /// Parametry z adresu, od których zależą dane (np. identyfikator instrumentu). Przejście z /instruments/A na /instruments/B zostawia
    /// tę samą instancję strony i zmienia tylko parametr - wtedy dane trzeba wczytać od nowa, inaczej ekran pokazuje A, a akcje działają na B.
    /// </summary>
    protected virtual object? RouteKey => null;

    private object? _loadedRouteKey;
    private bool _initialized;

    protected override async Task OnInitializedAsync()
    {
        await Ctx.InitializeAsync();
        Events.MarketDataUpdated += OnMarketData;
        Events.PortfolioChanged += OnPortfolioChanged;
        Ctx.Changed += OnContextChanged;
        Ctx.ThemeChanged += OnThemeChanged;
        _loadedRouteKey = RouteKey;
        await LoadSafeAsync();
        _initialized = true;
    }

    protected override async Task OnParametersSetAsync()
    {
        if (_initialized && !Equals(RouteKey, _loadedRouteKey))
        {
            _loadedRouteKey = RouteKey;
            await LoadSafeAsync();
        }
    }

    protected abstract Task LoadAsync();

    protected async Task LoadSafeAsync()
    {
        try
        {
            Loading = true;
            await LoadAsync();
        }
        catch (Exception ex) when (ex is DomainException or AccessDeniedException)
        {
            Toast.Error(ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || ex.InnerException is TimeoutException)
        {
            Logger.LogError(ex, "Błąd ładowania danych");
            Toast.Error("Nie udało się wczytać danych: " + ex.Message);
        }
        finally
        {
            Loading = false;
        }
    }

    /// <summary>Wykonuje akcję użytkownika z obsługą błędów; zwraca true, gdy się powiodła.</summary>
    protected async Task<bool> RunAsync(Func<Task> action, string? successMessage = null)
    {
        try
        {
            await action();
            if (successMessage is not null)
            {
                Toast.Success(successMessage);
            }

            return true;
        }
        catch (Exception ex) when (ex is DomainException or AccessDeniedException)
        {
            Toast.Error(ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || ex.InnerException is TimeoutException)
        {
            Logger.LogError(ex, "Błąd operacji");
            Toast.Error("Wystąpił nieoczekiwany błąd: " + ex.Message);
        }

        return false;
    }

    private void OnMarketData()
    {
        if (ReloadOnMarketData)
        {
            ScheduleReload();
        }
    }

    private void OnPortfolioChanged(Guid ownerId)
    {
        if (ownerId == Ctx.OwnerId || ownerId == Ctx.UserId)
        {
            ScheduleReload();
        }
    }

    private void OnContextChanged() => ScheduleReload();

    /// <summary>Nowy motyw - wykresy w nowych kolorach po samym renderze, bez ponownego liczenia danych.</summary>
    private void OnThemeChanged() => InvokeAsync(StateHasChanged);

    private void ScheduleReload()
    {
        if (_disposed || Interlocked.Exchange(ref _reloadPending, 1) == 1)
        {
            return;
        }

        _ = InvokeAsync(async () =>
        {
            await Task.Delay(400);
            Interlocked.Exchange(ref _reloadPending, 0);
            if (_disposed)
            {
                return;
            }

            await LoadSafeAsync();
            StateHasChanged();
        });
    }

    public void Dispose()
    {
        _disposed = true;
        Events.MarketDataUpdated -= OnMarketData;
        Events.PortfolioChanged -= OnPortfolioChanged;
        Ctx.Changed -= OnContextChanged;
        Ctx.ThemeChanged -= OnThemeChanged;
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
    }
}
