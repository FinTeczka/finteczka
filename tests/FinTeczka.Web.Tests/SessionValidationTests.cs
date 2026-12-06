using System.Reflection;
using System.Security.Claims;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Application.Services;
using FinTeczka.Domain.Users;
using FinTeczka.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace FinTeczka.Web.Tests;

/// <summary>
/// Sesja logowania sprawdzana jednym sprawdzeniem przy każdym żądaniu z ciasteczkiem i okresowo w otwartym oknie aplikacji (obwód Blazora):
/// aktywny użytkownik, znacznik bezpieczeństwa z chwili logowania i informacja o kluczach danych.
/// </summary>
public sealed class SessionValidationTests
{
    [Fact]
    public async Task Cookie_and_open_application_window_accept_and_reject_the_same_sessions()
    {
        var jan = new User { UserName = "jan", DisplayName = "Jan" };
        var demo = new User { UserName = "demo", DisplayName = "Demo", IsDemo = true };
        var ewa = new User { UserName = "ewa", DisplayName = "Ewa", IsActive = false };
        var users = new Users(jan, demo, ewa);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddAuthentication(AuthConstants.Scheme).AddCookie();
        services.AddSingleton<IUserRepository>(users);
        // Sprawdzenie i zapis aktywności potrzebują tylko użytkowników i zegara - pozostałe zależności nieużywane (bez sesji kluczy w ciasteczkach).
        services.AddSingleton(new UserService(users, null!, null!, null!, null!, null!, new AppClock(TimeProvider.System)));
        using var provider = services.BuildServiceProvider();

        var cases = new (ClaimsPrincipal Principal, bool Valid)[]
        {
            // Ciasteczko bez informacji o kluczach (sprzed szyfrowania danych) - wcześniej odrzucało je tylko sprawdzenie ciasteczka.
            (Principal(jan), false),
            (Principal(jan, AuthConstants.KeysNeedRecovery), true), // dane otworzy kod odzyskiwania
            (Principal(jan, AuthConstants.KeysUnavailable), true), // zamknięty sejf kluczy serwera
            (Principal(demo), true), // konto demonstracyjne nie szyfruje danych
            (Principal(jan, AuthConstants.KeysNeedRecovery, stamp: Guid.NewGuid().ToString("N")), false), // zmiana hasła po logowaniu
            (Principal(ewa, AuthConstants.KeysNeedRecovery), false), // konto zablokowane
            (new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "jan")], AuthConstants.Scheme)), false), // bez identyfikatora
        };

        foreach (var (principal, valid) in cases)
        {
            Assert.Equal(valid, await CookieAcceptsAsync(provider, principal));
            Assert.Equal(valid, await WindowAcceptsAsync(provider, principal));
        }

        // Samo otwarte okno, jego połączenie i obrazki nie są aktywnością (czerwona teczka) - dopiero przejście wywołane przez człowieka.
        Assert.Null(jan.LastSeenAtUtc);
        Assert.True(await CookieAcceptsAsync(provider, Principal(jan, AuthConstants.KeysNeedRecovery), userNavigation: true));
        Assert.NotNull(jan.LastSeenAtUtc);
    }

    private static ClaimsPrincipal Principal(User user, string? keys = null, string? stamp = null)
    {
        var principal = AuthConstants.CreatePrincipal(user);
        var identity = (ClaimsIdentity)principal.Identity!;
        if (stamp is not null)
        {
            identity.RemoveClaim(identity.FindFirst(AuthConstants.SecurityStampClaim));
            identity.AddClaim(new Claim(AuthConstants.SecurityStampClaim, stamp));
        }

        if (keys is not null)
        {
            identity.AddClaim(new Claim(AuthConstants.KeySessionClaim, keys));
        }

        return principal;
    }

    /// <summary>Żądanie z ciasteczkiem logowania - <see cref="CookieValidation.ValidateAsync"/> jak w zdarzeniu OnValidatePrincipal.</summary>
    private static async Task<bool> CookieAcceptsAsync(ServiceProvider provider, ClaimsPrincipal principal, bool userNavigation = false)
    {
        using var request = provider.CreateScope();
        var http = new DefaultHttpContext { RequestServices = request.ServiceProvider };
        if (userNavigation)
        {
            http.Request.Headers["Sec-Fetch-User"] = "?1";
        }

        var options = request.ServiceProvider.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(AuthConstants.Scheme);
        var context = new CookieValidatePrincipalContext(http, new AuthenticationScheme(AuthConstants.Scheme, null, typeof(CookieAuthenticationHandler)),
            options, new AuthenticationTicket(principal, AuthConstants.Scheme));
        await CookieValidation.ValidateAsync(context);
        return context.Principal is not null;
    }

    /// <summary>Okresowe sprawdzenie w obwodzie Blazora - metoda chroniona, wywoływana przez Blazor co kilka minut, tu wprost.</summary>
    private static async Task<bool> WindowAcceptsAsync(ServiceProvider provider, ClaimsPrincipal principal)
    {
        using var window = new RevalidatingAuthStateProvider(provider.GetRequiredService<ILoggerFactory>(), provider.GetRequiredService<IServiceScopeFactory>());
        var validate = typeof(RevalidatingAuthStateProvider).GetMethod("ValidateAuthenticationStateAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return await (Task<bool>)validate.Invoke(window, [new AuthenticationState(principal), CancellationToken.None])!;
    }

    private sealed class Users(params User[] all) : IUserRepository
    {
        public Task<User?> GetByIdAsync(Guid id, CancellationToken ct = default) => Task.FromResult(all.FirstOrDefault(u => u.Id == id));
        public Task<User?> GetByUserNameAsync(string userName, CancellationToken ct = default) => Task.FromResult(all.FirstOrDefault(u => u.UserName == userName));
        public Task<IReadOnlyList<User>> GetAllAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<User>>(all);
        public Task<int> CountAsync(CancellationToken ct = default) => Task.FromResult(all.Length);
        public Task AddAsync(User added, CancellationToken ct = default) => throw new NotSupportedException();
        public Task UpdateAsync(User updated, CancellationToken ct = default) => throw new NotSupportedException();

        public Task PatchAsync(Guid id, Action<User> change, CancellationToken ct = default)
        {
            change(all.Single(u => u.Id == id));
            return Task.CompletedTask;
        }
    }
}
