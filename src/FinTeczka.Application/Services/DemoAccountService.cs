using System.Security.Cryptography;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Users;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Application.Services;

/// <summary>Podsumowanie odwiedzin i logowań na konto demonstracyjne - bez IP, ciasteczek ani danych osobowych.</summary>
public sealed record DemoUsageStats(
    int TotalLogins,
    int TodayLogins,
    int Last7DaysLogins,
    int Last30DaysLogins,
    int TotalLoginPageViews,
    int TodayLoginPageViews,
    DateTime? LastLoginAtUtc);

/// <summary>
/// Konto demonstracyjne (login demo, hasło demo) z fikcyjnymi danymi - żeby zobaczyć, jak wygląda aplikacja. Włącza je administrator
/// w Ustawieniach (domyślnie wyłączone). Służy tylko do podglądu (<see cref="DemoGuard"/>) i nigdy nie jest administratorem. Dane liczą się
/// od dnia założenia (bieżący rok w Podatkach, trwające lokaty, ostatnie miesiące wydatków), więc co <see cref="DataLifetime"/> są zakładane
/// od nowa (<see cref="RefreshStaleDataAsync"/>).
/// </summary>
public sealed class DemoAccountService(
    IUserRepository users,
    IBrokerAccountRepository accounts,
    ITransactionRepository transactions,
    IPasswordHasher hasher,
    SettingsService settings,
    IDemoDataSeeder seeder,
    IDemoDataRemover remover,
    DemoUsageTracker usage,
    IAppClock clock,
    ILogger<DemoAccountService> logger)
{
    public const string UserName = "demo";
    public const string Password = "demo";

    /// <summary>Po tylu dniach (albo po zmianie roku) dane konta demonstracyjnego są zakładane od nowa.</summary>
    public static readonly TimeSpan DataLifetime = TimeSpan.FromDays(7);

    /// <summary>
    /// Początek loginu konta roboczego, na którym powstają nowe dane demo. Znaku „#” nie przyjmuje rejestracja ani zakładanie kont przez
    /// administratora, więc takiego loginu nie ma żadne zwykłe konto.
    /// </summary>
    public const string PendingUserPrefix = "demo#";

    /// <summary>Jedno zakładanie danych naraz (zadanie w tle i włączenie konta przez administratora).</summary>
    private static readonly SemaphoreSlim DataGate = new(1, 1);

    /// <summary>Konto demonstracyjne albo konto robocze z jego nowymi danymi - tylko takie konto wolno usunąć razem z danymi.</summary>
    public static bool IsDemoOwned(User user) => user.IsDemo || user.UserName.StartsWith(PendingUserPrefix, StringComparison.Ordinal);

    public Task<bool> IsEnabledAsync(CancellationToken ct = default) => settings.IsDemoEnabledAsync(ct);

    /// <summary>Dolicza udane logowanie na konto demonstracyjne (bez zapisywania IP ani danych odwiedzającego; zapis do bazy - po chwili, zbiorczo).</summary>
    public void RecordLogin() => usage.RecordLogin();

    /// <summary>Dolicza otwarcie ekranu logowania, gdy konto demonstracyjne jest włączone.</summary>
    public void RecordLoginPageView() => usage.RecordLoginPageView();

    /// <summary>Statystyki wejść i logowań na konto demonstracyjne - dostępne wyłącznie dla administratora.</summary>
    public async Task<DemoUsageStats> GetUsageStatsAsync(Guid adminId, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, adminId, ct);
        return await usage.GetStatsAsync(ct);
    }

    /// <summary>Zeruje liczniki odwiedzin i logowań na konto demonstracyjne (tylko administrator).</summary>
    public async Task ResetUsageStatsAsync(Guid adminId, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, adminId, ct);
        await usage.ResetAsync(ct);
    }

    /// <summary>
    /// Włączenie zakłada konto z danymi (pierwszy raz trwa chwilę; dane starsze niż <see cref="DataLifetime"/> - np. po dłuższym wyłączeniu -
    /// zakłada od nowa), wyłączenie blokuje logowanie i kończy otwarte sesje demo.
    /// </summary>
    public async Task SetEnabledAsync(Guid adminId, bool enabled, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, adminId, ct);
        if (enabled)
        {
            await EnsureUserAsync(convertExisting: false, ct);
        }

        await settings.SetDemoEnabledAsync(enabled, ct);
        if (enabled)
        {
            await RefreshStaleDataAsync(quietHours: true, ct);
        }
        else if (await FindAsync(ct) is { } demo)
        {
            var stamp = Guid.NewGuid().ToString("N");
            await users.PatchAsync(demo.Id, u => u.SecurityStamp = stamp, ct);
        }
    }

    /// <summary>Dzień założenia obecnych danych konta demonstracyjnego (UTC); null - konta nie ma. Tylko administrator.</summary>
    public async Task<DateTime?> GetDataCreatedAtAsync(Guid adminId, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, adminId, ct);
        return (await FindAsync(ct))?.CreatedAtUtc;
    }

    /// <summary>Zakłada dane włączonego konta demonstracyjnego od nowa na żądanie administratora - bez czekania na termin; kończy otwarte sesje demo.</summary>
    public async Task RefreshDataNowAsync(Guid adminId, CancellationToken ct = default)
    {
        await AdminGuard.EnsureAsync(users, adminId, ct);
        if (!await settings.IsDemoEnabledAsync(ct))
        {
            throw new DomainException("Konto demonstracyjne jest wyłączone - włącz je, a dane powstaną od nowa.");
        }

        await DataGate.WaitAsync(ct);
        try
        {
            // Konto mogło zniknąć (przerwana podmiana) - wtedy powstaje od nowa, o ile loginu nie zajmuje zwykłe konto.
            var demo = await FindAsync(ct);
            if (demo is null && await users.GetByUserNameAsync(UserName, ct) is not null)
            {
                throw new DomainException("Login „demo” należy już do zwykłego konta - konto demonstracyjne nie może go przejąć.");
            }

            await CreateSeededAsync(replaced: demo, ct);
            logger.LogInformation("Dane konta demonstracyjnego założono od nowa na żądanie administratora");
        }
        finally
        {
            DataGate.Release();
        }
    }

    /// <summary>
    /// Zakłada dane włączonego konta demonstracyjnego od nowa, gdy są nieaktualne. Od razu - gdy powstały z innego zestawu danych niż ma
    /// program (<see cref="IDemoDataSeeder.DataVersion"/>; aktualizacja programu nie może zostawić starego zestawu do końca tygodnia).
    /// W terminie - gdy są starsze niż <see cref="DataLifetime"/> albo z poprzedniego roku (wtedy „bieżący rok” w Podatkach i limitach
    /// IKE/IKZE byłby pusty): podmiana konta kończy otwarte sesje demo, dlatego zadanie w tle robi ją w godzinach nocnych
    /// (<paramref name="quietHours"/>); o innej porze - dopiero dane starsze niż dwa takie okresy (serwer wyłączany na noc).
    /// Zwraca true, gdy dane założono od nowa.
    /// </summary>
    public async Task<bool> RefreshStaleDataAsync(bool quietHours, CancellationToken ct = default)
    {
        if (!await settings.IsDemoEnabledAsync(ct))
        {
            return false;
        }

        await DataGate.WaitAsync(ct);
        try
        {
            if (await FindAsync(ct) is not { } demo)
            {
                // Konto włączone, a użytkownika nie ma: podmianę przerwało zatrzymanie programu między usunięciem starego konta a nadaniem
                // loginu nowemu - zakładamy konto od nowa (pozostałość po przerwanej podmianie usuwa CreateSeededAsync).
                if (await users.GetByUserNameAsync(UserName, ct) is not null)
                {
                    return false;
                }

                await CreateSeededAsync(replaced: null, ct);
                logger.LogWarning("Konto demonstracyjne było włączone, ale nie istniało - założono je od nowa");
                return true;
            }

            var age = clock.UtcNow - demo.CreatedAtUtc;
            var stale = age >= DataLifetime || clock.ToLocal(demo.CreatedAtUtc).Year != clock.Today.Year;
            var otherDataSet = await settings.GetDemoDataVersionAsync(ct) != seeder.DataVersion;
            if (!otherDataSet && (!stale || (!quietHours && age < DataLifetime * 2)))
            {
                return false;
            }

            await CreateSeededAsync(replaced: demo, ct);
            logger.LogInformation("Dane konta demonstracyjnego założono od nowa (poprzednie z {Created:yyyy-MM-dd}{Reason})", clock.ToLocal(demo.CreatedAtUtc),
                otherDataSet ? ", z innego zestawu danych" : string.Empty);
            return true;
        }
        finally
        {
            DataGate.Release();
        }
    }

    /// <summary>
    /// Środowisko deweloperskie: konto demo włączone; dawny użytkownik „demo” (dane demonstracyjne, dotąd administrator) staje się kontem demo,
    /// a jego puste konta (np. założone do prób importu) znikają - konto demo tylko do podglądu nie mogłoby ich już usunąć.
    /// </summary>
    public async Task EnsureForDevelopmentAsync(CancellationToken ct = default)
    {
        await EnsureUserAsync(convertExisting: true, ct);
        await settings.SetDemoEnabledAsync(true, ct);
    }

    /// <summary>Konta bez żadnej operacji (także jako strona przeniesienia z innego konta); zwraca ich nazwy.</summary>
    private async Task<List<string>> DeleteEmptyAccountsAsync(Guid ownerId, CancellationToken ct)
    {
        var removed = new List<string>();
        foreach (var account in await accounts.GetByOwnerAsync(ownerId, ct))
        {
            if ((await transactions.GetByBrokerAccountsAsync([account.Id], ct)).Count == 0)
            {
                await accounts.DeleteAsync(account.Id, ct);
                removed.Add(account.Name);
            }
        }

        return removed;
    }

    private async Task<User?> FindAsync(CancellationToken ct) => (await users.GetAllAsync(ct)).FirstOrDefault(u => u.IsDemo);

    private async Task EnsureUserAsync(bool convertExisting, CancellationToken ct)
    {
        if (await FindAsync(ct) is { } demo)
        {
            if (!demo.IsActive || demo.IsAdmin)
            {
                await users.PatchAsync(demo.Id, u => (u.IsActive, u.IsAdmin) = (true, false), ct);
            }

            return;
        }

        var hash = hasher.Hash(Password);
        if (await users.GetByUserNameAsync(UserName, ct) is { } existing)
        {
            if (!convertExisting)
            {
                throw new DomainException("Login „demo” należy już do zwykłego konta - konto demonstracyjne nie może go przejąć.");
            }

            var removed = await DeleteEmptyAccountsAsync(existing.Id, ct);
            var stamp = Guid.NewGuid().ToString("N");
            await users.PatchAsync(existing.Id, u => (u.IsDemo, u.IsAdmin, u.PasswordHash, u.SecurityStamp) = (true, false, hash, stamp), ct);
            logger.LogWarning("Użytkownik {User} stał się kontem demonstracyjnym (tylko podgląd, hasło demo, bez roli administratora); usunięte puste konta: {Removed}",
                existing.UserName, removed.Count == 0 ? "brak" : string.Join(", ", removed));
            return;
        }

        await DataGate.WaitAsync(ct);
        try
        {
            if (await FindAsync(ct) is null)
            {
                await CreateSeededAsync(replaced: null, ct);
            }
        }
        finally
        {
            DataGate.Release();
        }
    }

    /// <summary>
    /// Nowe konto demonstracyjne z danymi; <paramref name="replaced"/> - dotychczasowe, które znika razem ze swoimi danymi. Dane powstają
    /// na koncie roboczym: zwykłym (blokada zapisu obejmuje konto demo), z losowym hasłem i loginem nie do wpisania - konto ze znanym hasłem
    /// nie ma prawa zapisu nawet na chwilę. Login i hasło demo dostaje dopiero gotowe; błąd w trakcie usuwa konto robocze, więc nie zostaje
    /// konto demo z połową danych, a dotychczasowe działa dalej.
    /// </summary>
    private async Task CreateSeededAsync(User? replaced, CancellationToken ct)
    {
        // Pozostałość po zakładaniu przerwanym zatrzymaniem programu.
        foreach (var leftover in (await users.GetAllAsync(ct)).Where(u => !u.IsDemo && IsDemoOwned(u)))
        {
            await remover.RemoveAsync(leftover.Id, ct);
        }

        var pending = new User
        {
            UserName = PendingUserPrefix + Guid.NewGuid().ToString("N"),
            DisplayName = "Jan Demo",
            PasswordHash = hasher.Hash(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))),
            CreatedAtUtc = clock.UtcNow,
        };
        await users.AddAsync(pending, ct);
        try
        {
            await seeder.SeedAsync(pending.Id, ct);
        }
        catch
        {
            await remover.RemoveAsync(pending.Id, CancellationToken.None);
            throw;
        }

        if (replaced is not null)
        {
            await remover.RemoveAsync(replaced.Id, ct); // jego otwarte sesje kończą się - użytkownika już nie ma
        }

        var hash = hasher.Hash(Password);
        var theme = replaced?.Theme;
        await users.PatchAsync(pending.Id, u =>
        {
            (u.UserName, u.PasswordHash, u.IsDemo, u.SecurityStamp) = (UserName, hash, true, Guid.NewGuid().ToString("N"));
            u.Theme = theme ?? u.Theme;
        }, ct);
        await settings.SetDemoDataVersionAsync(seeder.DataVersion, ct);
    }
}
