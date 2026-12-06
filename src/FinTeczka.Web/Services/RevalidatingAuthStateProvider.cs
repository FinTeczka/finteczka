using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;

namespace FinTeczka.Web.Services;

/// <summary>
/// Okresowo sprawdza w aktywnym obwodzie Blazor, czy użytkownik wciąż ma ważną sesję - tym samym sprawdzeniem co ciasteczko przy każdym żądaniu
/// (<see cref="CookieValidation.IsSessionValidAsync"/>), więc okno aplikacji kończy pracę z tych samych powodów (np. wylogowanie w innej karcie,
/// zmiana hasła).
/// </summary>
public sealed class RevalidatingAuthStateProvider(ILoggerFactory loggerFactory, IServiceScopeFactory scopes)
    : RevalidatingServerAuthenticationStateProvider(loggerFactory)
{
    /// <summary>
    /// Co ile otwarte okno sprawdza sesję - po wylogowaniu w innej karcie albo zmianie hasła okno kończy pracę najpóźniej po tym czasie
    /// (sprawdzenie to jeden odczyt użytkownika i sesji kluczy).
    /// </summary>
    protected override TimeSpan RevalidationInterval => TimeSpan.FromMinutes(2);

    protected override async Task<bool> ValidateAuthenticationStateAsync(AuthenticationState authenticationState, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await CookieValidation.IsSessionValidAsync(authenticationState.User, scope.ServiceProvider, cancellationToken);
    }
}
