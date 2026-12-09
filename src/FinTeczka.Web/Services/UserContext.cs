using FinTeczka.Application.Services;
using Microsoft.AspNetCore.Components.Authorization;

namespace FinTeczka.Web.Services;

/// <summary>
/// Kontekst bieżącego obwodu Blazor: zalogowany użytkownik oraz portfel, który ogląda
/// (własny albo udostępniony mu do podglądu - wtedy tryb tylko do odczytu).
/// </summary>
public sealed class UserContext(AuthenticationStateProvider auth, UserService users, AccessService access) : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool? _initialDark;

    public bool IsInitialized { get; private set; }
    public Guid UserId { get; private set; }
    public string UserName { get; private set; } = string.Empty;
    public string DisplayName { get; private set; } = string.Empty;
    public bool IsAdmin { get; private set; }
    /// <summary>Konto demonstracyjne - wszystko tylko do podglądu (jak udostępniony portfel).</summary>
    public bool IsDemo { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }
    public string Theme { get; private set; } = "auto";

    /// <summary>
    /// Czy faktycznie wyświetlany jest motyw ciemny: od startu obwodu z zapisanego motywu, dla „auto” ustalane przez JS
    /// (<see cref="SetTheme"/>).
    /// </summary>
    public bool IsDark { get; private set; }

    /// <summary>
    /// Pełna szerokość strony (bez marginesów po bokach na dużych monitorach) - ustawienie tej przeglądarki (ciasteczko), odczytane przez JS
    /// po pierwszym renderze (<see cref="SetWideLayout"/>).
    /// </summary>
    public bool WideLayout { get; private set; }

    /// <summary>Kolory wykresów zgodne z motywem - w ciemnych (także „auto” przy ciemnym systemie) te same zdesaturowane barwy co tekst.</summary>
    public ChartColors Colors => IsDark ? ChartColors.Dark : ChartColors.Standard;

    public Guid OwnerId { get; private set; }
    public string OwnerName { get; private set; } = string.Empty;
    public bool IsReadOnly => OwnerId != UserId || IsDemo;
    /// <summary>Podgląd cudzego portfela (udostępnienie) - przyciski zmian są wtedy ukryte.</summary>
    public bool IsViewingShared => OwnerId != UserId;
    /// <summary>
    /// Przyciski zmian na stronie: właściciel - aktywne, konto demonstracyjne - widoczne, ale wyłączone (<c>EditLock</c>), żeby wygląd
    /// aplikacji dało się ocenić w całości; podgląd cudzego portfela - ukryte.
    /// </summary>
    public bool ShowEditControls => !IsViewingShared;
    public IReadOnlyList<SharedPortfolio> SharedWithMe { get; private set; } = [];

    public event Action? Changed;

    /// <summary>Zmiana samego wyglądu (kolory wykresów) - wystarczy ponowny render, bez przeładowania danych stron.</summary>
    public event Action? ThemeChanged;

    /// <summary>Stan przeglądarki z ciasteczek pierwszego żądania (ciemny wygląd przy „auto”, szerokość) - przed pierwszym renderem wykresów.</summary>
    public void ApplyInitialBrowserState(bool isDark, bool wide)
    {
        if (IsInitialized)
        {
            return;
        }

        _initialDark = isDark;
        IsDark = isDark;
        WideLayout = wide;
    }

    public async Task InitializeAsync()
    {
        if (IsInitialized)
        {
            return;
        }

        await _gate.WaitAsync();
        try
        {
            if (IsInitialized)
            {
                return;
            }

            var state = await auth.GetAuthenticationStateAsync();
            var id = state.User.GetUserId() ?? throw new InvalidOperationException("Brak zalogowanego użytkownika.");
            var user = await users.GetAsync(id) ?? throw new InvalidOperationException("Użytkownik nie istnieje.");
            UserId = user.Id;
            UserName = user.UserName;
            DisplayName = string.IsNullOrWhiteSpace(user.DisplayName) ? user.UserName : user.DisplayName;
            IsAdmin = user.IsAdmin;
            IsDemo = user.IsDemo;
            CreatedAtUtc = user.CreatedAtUtc;
            Theme = UserService.NormalizeTheme(user.Theme);
            IsDark = Theme == "dark" || (Theme == "auto" && _initialDark == true);
            OwnerId = user.Id;
            OwnerName = DisplayName;
            SharedWithMe = await access.GetSharedWithMeAsync(user.Id);
            IsInitialized = true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SwitchOwnerAsync(Guid ownerId)
    {
        if (ownerId == UserId)
        {
            OwnerId = UserId;
            OwnerName = DisplayName;
        }
        else
        {
            SharedWithMe = await access.GetSharedWithMeAsync(UserId);
            var shared = SharedWithMe.FirstOrDefault(s => s.OwnerUserId == ownerId)
                ?? throw new FinTeczka.Application.Common.AccessDeniedException("Ten portfel nie jest Ci udostępniony.");
            OwnerId = shared.OwnerUserId;
            OwnerName = shared.OwnerDisplayName;
        }

        Changed?.Invoke();
    }

    public async Task ReloadProfileAsync()
    {
        var user = await users.GetAsync(UserId);
        if (user is null)
        {
            return;
        }

        DisplayName = string.IsNullOrWhiteSpace(user.DisplayName) ? user.UserName : user.DisplayName;
        Theme = UserService.NormalizeTheme(user.Theme);
        IsAdmin = user.IsAdmin;
        IsDemo = user.IsDemo;
        SharedWithMe = await access.GetSharedWithMeAsync(UserId);
        if (OwnerId == UserId)
        {
            OwnerName = DisplayName;
        }

        Changed?.Invoke();
    }

    /// <summary>Motyw wybrany przez użytkownika (null - bez zmiany) i to, czy wyświetla się ciemny.</summary>
    public void SetTheme(string? theme, bool isDark)
    {
        if ((theme is null || theme == Theme) && isDark == IsDark)
        {
            return;
        }

        Theme = theme ?? Theme;
        IsDark = isDark;
        ThemeChanged?.Invoke();
    }

    public void SetWideLayout(bool wide)
    {
        if (wide == WideLayout)
        {
            return;
        }

        WideLayout = wide;
        ThemeChanged?.Invoke();
    }

    public void Dispose() => _gate.Dispose();
}
