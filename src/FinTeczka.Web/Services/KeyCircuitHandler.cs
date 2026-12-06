using FinTeczka.Application.Security;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server.Circuits;

namespace FinTeczka.Web.Services;

/// <summary>
/// Otwarte okno aplikacji (obwód Blazor) trzyma klucze danych użytkownika otwarte, dopóki jest połączone, a każde zdarzenie w nim przedłuża
/// ich ważność. Po zamknięciu ostatniego okna klucze zamykają się po <see cref="UserKeyStore.IdleTimeout"/> bez aktywności.
/// </summary>
public sealed class KeyCircuitHandler(AuthenticationStateProvider auth, UserKeyStore store) : CircuitHandler
{
    private Guid? _pinned;

    public override async Task OnConnectionUpAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        if (_pinned is null && (await auth.GetAuthenticationStateAsync()).User.GetUserId() is { } userId && store.IsUnlocked(userId))
        {
            store.Pin(userId);
            _pinned = userId;
        }
    }

    public override Task OnConnectionDownAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        Unpin();
        return Task.CompletedTask;
    }

    public override Task OnCircuitClosedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        Unpin();
        return Task.CompletedTask;
    }

    public override Func<CircuitInboundActivityContext, Task> CreateInboundActivityHandler(Func<CircuitInboundActivityContext, Task> next) =>
        context =>
        {
            if (_pinned is { } userId)
            {
                store.Touch(userId);
            }

            return next(context);
        };

    private void Unpin()
    {
        if (_pinned is { } userId)
        {
            store.Unpin(userId);
            _pinned = null;
        }
    }
}
