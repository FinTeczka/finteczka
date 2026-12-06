using System.Security.Claims;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Services;
using FinTeczka.Domain.Users;
using FinTeczka.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace FinTeczka.Web.Tests;

/// <summary>
/// Adres powrotu po logowaniu tylko w obrębie aplikacji - jedna funkcja dla logowania, passkeys, otwarcia danych i kodu odzyskiwania -
/// ponowne zalogowanie po otwarciu danych z wyborem „Zapamiętaj mnie” z bieżącego logowania oraz drugi składnik przerwany zmianą hasła.
/// </summary>
public sealed class SignInFlowTests
{
    [Theory]
    [InlineData("/portfel?x=1", "/portfel?x=1")]
    [InlineData("/", "/")]
    [InlineData("/szyfrowanie/kod?returnUrl=%2Fportfel", "/szyfrowanie/kod?returnUrl=%2Fportfel")]
    [InlineData("/\\evil.com", "/")] // przeglądarka czyta „\” jak „/”
    [InlineData("/\t/evil.com", "/")] // przeglądarka usuwa tabulator - zostałoby „//evil.com”
    [InlineData("/\r\n/evil.com", "/")]
    [InlineData("//evil.com", "/")]
    [InlineData("https://evil.com", "/")]
    [InlineData(" /portfel", "/")]
    [InlineData("portfel", "/")]
    [InlineData("", "/")]
    [InlineData(null, "/")]
    public void Return_address_stays_inside_the_application(string? url, string expected) =>
        Assert.Equal(expected, SignInFlow.SafeReturnUrl(url));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Signing_in_again_after_opening_the_data_keeps_the_remember_me_choice_of_the_current_sign_in(bool remembered)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddAuthentication(AuthConstants.Scheme).AddCookie();
        using var provider = services.BuildServiceProvider();
        using var signInRequest = provider.CreateScope(); // jak w aplikacji - każde żądanie ma własny zakres usług
        var signIn = new DefaultHttpContext { RequestServices = signInRequest.ServiceProvider };
        await signIn.SignInAsync(AuthConstants.Scheme, new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "jan")], AuthConstants.Scheme)),
            new AuthenticationProperties { IsPersistent = remembered });

        // Kolejne żądanie z ciasteczkiem tego logowania (np. otwarcie danych kodem odzyskiwania) - wybór z biletu, a nie zawsze 14 dni.
        using var nextRequest = provider.CreateScope();
        var next = new DefaultHttpContext { RequestServices = nextRequest.ServiceProvider };
        next.Request.Headers.Cookie = signIn.Response.Headers.SetCookie.ToString().Split(';')[0];

        Assert.Equal(remembered, await SignInFlow.IsRememberedAsync(next));
        Assert.True((await next.AuthenticateAsync(AuthConstants.Scheme)).Succeeded); // bilet odczytany, a nie brak logowania
    }

    [Fact]
    public async Task Second_factor_after_a_password_reset_or_another_security_stamp_change_asks_to_sign_in_again()
    {
        var services = new ServiceCollection();
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        using var provider = services.BuildServiceProvider();
        var store = new PendingSignIns(TimeProvider.System, provider.GetRequiredService<IDataProtectionProvider>());
        var jan = new User { UserName = "jan", DisplayName = "Jan" };
        // Odmowa zapada przed otwarciem kluczy danych i zapisem logowania - potrzebny jest tylko odczyt użytkownika, reszta zależności nieużywana.
        var users = new UserService(new OneUser(jan), null!, null!, null!, null!, null!, null!);

        // Hasło przyjęte - logowanie czeka na drugi składnik ze znacznikiem bezpieczeństwa konta z tej chwili.
        var (first, firstCookie) = Start(store, jan);
        Assert.Equal(jan.SecurityStamp, first.SecurityStamp);
        Assert.True(first.IsCurrent(jan));
        Assert.Same(jan, await SignInFlow.PendingUserAsync(Request(firstCookie), first, store, users));

        // Reset hasła przez administratora (nowy znacznik) przed podaniem kodu: drugi składnik nie kończy logowania, a oczekujące logowanie znika.
        jan.SecurityStamp = Guid.NewGuid().ToString("N");
        var complete = Request(firstCookie);
        Assert.Null(await SignInFlow.CompleteAsync(complete, first, store, users, null!));
        Assert.Null(store.Find(Request(firstCookie)));
        Assert.StartsWith(PendingSignIns.CookieName + "=;", complete.Response.Headers.SetCookie.ToString(), StringComparison.Ordinal);

        // To samo przed zużyciem kodu (strona potwierdzenia, passkey jako drugi składnik) - także po blokadzie konta.
        var (second, secondCookie) = Start(store, jan);
        jan.SecurityStamp = Guid.NewGuid().ToString("N");
        Assert.Null(await SignInFlow.PendingUserAsync(Request(secondCookie), second, store, users));
        Assert.Null(store.Find(Request(secondCookie)));
        var (third, _) = Start(store, jan);
        jan.IsActive = false;
        Assert.False(third.IsCurrent(jan));
    }

    private static (PendingSignIn Pending, string Cookie) Start(PendingSignIns store, User user)
    {
        var login = new DefaultHttpContext();
        store.Start(login, user, "Haslo-1234", rememberMe: false, "/portfel");
        var cookie = login.Response.Headers.SetCookie.ToString().Split(';')[0];
        return (store.Find(Request(cookie)) ?? throw new InvalidOperationException("Brak oczekującego logowania."), cookie);
    }

    private static DefaultHttpContext Request(string cookie)
    {
        var http = new DefaultHttpContext();
        http.Request.Headers.Cookie = cookie;
        return http;
    }

    private sealed class OneUser(User user) : IUserRepository
    {
        public Task<User?> GetByIdAsync(Guid id, CancellationToken ct = default) => Task.FromResult(id == user.Id ? user : null);
        public Task<User?> GetByUserNameAsync(string userName, CancellationToken ct = default) => Task.FromResult(userName == user.UserName ? user : null);
        public Task<IReadOnlyList<User>> GetAllAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<User>>([user]);
        public Task<int> CountAsync(CancellationToken ct = default) => Task.FromResult(1);
        public Task AddAsync(User added, CancellationToken ct = default) => throw new NotSupportedException();
        public Task UpdateAsync(User updated, CancellationToken ct = default) => throw new NotSupportedException();
        public Task PatchAsync(Guid id, Action<User> change, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
