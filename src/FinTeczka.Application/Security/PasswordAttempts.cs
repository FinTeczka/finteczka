using System.Collections.Concurrent;
using FinTeczka.Domain.Common;
using Microsoft.Extensions.Logging;

namespace FinTeczka.Application.Security;

/// <summary>
/// Błędne hasła z rzędu - jedna blokada konta dla logowania i dla potwierdzania hasła przez zalogowanego użytkownika (Ustawienia: kody
/// z aplikacji, kody zapasowe, kod odzyskiwania, klucz awaryjny, passkeys, zmiana hasła). Po 5 błędach hasło przez chwilę nie przechodzi,
/// także poprawne (1 minuta, każda kolejna seria dwa razy dłużej, najwyżej 30 minut): przejęte ciasteczko sesji nie pozwala zgadywać hasła
/// w Ustawieniach, a seria złych haseł w Ustawieniach blokuje też logowanie i odwrotnie. Stan w pamięci procesu (aplikacja działa w jednym procesie).
/// Osobne liczniki tej samej budowy chronią hasło odzyskiwania sejfu kluczy serwera (<see cref="ConfirmVaultPasswordAsync{T}"/>) i kody drugiego
/// składnika przy logowaniu (<see cref="SecondFactorKey"/>, <see cref="TwoFactorService"/>).
/// </summary>
public sealed class PasswordAttempts(TimeProvider time, ILogger<PasswordAttempts> logger)
{
    /// <summary>Błędne hasła z rzędu, po których hasło jest czasowo blokowane (kolejne serie podwajają blokadę, najwyżej 30 min).</summary>
    public const int FailuresBeforeLockout = 5;

    /// <summary>
    /// Po takim czasie bez błędnego hasła (i po końcu blokady) licznik zaczyna od nowa - pojedyncze pomyłki sprzed dni nie sumują się
    /// w blokadę, a blokada po dawnej serii nie trwa od razu 30 minut.
    /// </summary>
    public static readonly TimeSpan FailureMemory = TimeSpan.FromHours(1);

    /// <summary>
    /// Najwięcej śledzonych loginów: powyżej tej liczby znikają wpisy bez blokady sprzed godziny, a gdy to nie wystarczy (masowe próby
    /// nieistniejących loginów), nowe nieistniejące loginy nie są już zapamiętywane - pamięć procesu się nie wyczerpie.
    /// </summary>
    private const int MaxTracked = 10_000;

    private readonly ConcurrentDictionary<string, (int Failures, DateTime LockedUntilUtc, DateTime LastFailureUtc)> _failures = new();

    /// <summary>
    /// Potwierdzenia hasła jednego użytkownika po kolei (blokada, sprawdzenie, licznik) - równoległe żądania z tym samym ciasteczkiem
    /// nie sprawdzą więcej haseł, niż pozwala limit.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _gates = new();

    /// <summary>Sprawdzenia hasła odzyskiwania sejfu jednego administratora po kolei (<see cref="ConfirmVaultPasswordAsync{T}"/>).</summary>
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _vaultGates = new();

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>Klucz istniejącego konta - ten sam przy logowaniu i przy potwierdzaniu hasła w Ustawieniach.</summary>
    internal static string AccountKey(Guid userId) => userId.ToString("N");

    /// <summary>
    /// Klucz licznika błędnych kodów drugiego składnika (i haseł sejfu wpisanych na tym kroku) - inny niż klucz konta: seria błędnych kodów
    /// nie blokuje hasła, a seria błędnych haseł - kodów.
    /// </summary>
    internal static string SecondFactorKey(Guid userId) => "2fa:" + userId.ToString("N");

    internal bool IsLocked(string key) => LockedFor(key) is not null;

    /// <summary>
    /// Błędne hasło. Wynik - długość blokady, gdy zaczęła ją ta próba. Nieistniejącego loginu nie zapamiętuje, gdy śledzonych jest już najwięcej.
    /// </summary>
    internal TimeSpan? CountFailure(string key, bool existingAccount)
    {
        var now = Now;
        if (_failures.Count >= MaxTracked && !_failures.ContainsKey(key))
        {
            Prune(now);
            if (!existingAccount && _failures.Count >= MaxTracked)
            {
                return null;
            }
        }

        var entry = _failures.AddOrUpdate(key, _ => (1, DateTime.MinValue, now), (_, f) =>
        {
            var failures = f.LockedUntilUtc <= now && now - f.LastFailureUtc > FailureMemory ? 1 : f.Failures + 1;
            return failures < FailuresBeforeLockout
                ? (failures, DateTime.MinValue, now)
                : (failures, now.AddMinutes(Math.Min(30, Math.Pow(2, failures - FailuresBeforeLockout))), now);
        });
        return entry.LockedUntilUtc > now ? entry.LockedUntilUtc - now : null;
    }

    /// <summary>
    /// Sprawdzenie hasła konta przy logowaniu po kolei z innymi sprawdzeniami tego konta (ta sama bramka co <see cref="ConfirmAsync{T}"/>) -
    /// równoległe żądania nie sprawdzą więcej haseł, niż pozwala limit.
    /// </summary>
    internal async Task<T> ExclusiveAsync<T>(Guid userId, Func<Task<T>> action, CancellationToken ct = default)
    {
        var gate = _gates.GetOrAdd(userId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            return await action();
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Poprawne hasło zeruje licznik.</summary>
    internal void Reset(string key) => _failures.TryRemove(key, out _);

    /// <summary>
    /// Bieżące hasło zalogowanego użytkownika przed zmianą zabezpieczeń konta - jedyna droga takiego potwierdzenia. Przy blokadzie odmowa
    /// z czasem do jej końca, bez sprawdzania hasła; puste hasło nie liczy się jako próba. <paramref name="verify"/> sprawdza hasło (skrótem
    /// albo otwarciem zawinięcia kluczy) i zwraca wynik dla wywołującego; null - złe hasło, liczone do blokady wspólnej z logowaniem.
    /// </summary>
    public async Task<T> ConfirmAsync<T>(Guid userId, string? password, Func<string, T?> verify, string wrongPasswordMessage, CancellationToken ct = default)
        where T : class
    {
        var gate = _gates.GetOrAdd(userId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var key = AccountKey(userId);
            if (LockedFor(key) is { } remaining)
            {
                throw new DomainException(LockedMessage(remaining));
            }

            if (string.IsNullOrEmpty(password))
            {
                throw new DomainException("Podaj swoje hasło - ta zmiana wymaga jego potwierdzenia.");
            }

            if (verify(password) is { } result)
            {
                Reset(key);
                return result;
            }

            if (CountFailure(key, existingAccount: true) is { } lockedFor)
            {
                logger.LogWarning("Hasło użytkownika {UserId} zablokowane na {Minutes} min po serii błędnych potwierdzeń w Ustawieniach (także przy logowaniu)",
                    userId, lockedFor.TotalMinutes);
            }

            throw new DomainException(wrongPasswordMessage);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Hasło odzyskiwania sejfu kluczy serwera (Ustawienia: sprawdzenie i otwarcie sejfu; krok drugiego składnika: otwarcie) - limit prób każdego
    /// administratora, wspólny dla tych miejsc, z tą samą blokadą co hasła kont (po 5 błędach 1 minuta, każda kolejna seria dwa razy dłużej,
    /// najwyżej 30 minut) i sprawdzaniem po kolei: przejęta sesja administratora ani strona logowania nie pozwolą zgadywać hasła sejfu. Licznik
    /// jest osobny od hasła konta - błędne hasło sejfu nie blokuje hasła do konta. Przy blokadzie odmowa z czasem do jej końca, bez sprawdzania hasła.
    /// <paramref name="verify"/> zwraca wynik dla wywołującego i to, czy hasło pasowało: true - tak (licznik od zera), false - nie (liczy się
    /// do blokady), null - nie było czego sprawdzać (np. puste hasło albo sejf otwarty w międzyczasie) - bez liczenia.
    /// </summary>
    public async Task<T> ConfirmVaultPasswordAsync<T>(Guid adminId, Func<Task<(T Result, bool? Matched)>> verify, CancellationToken ct = default)
    {
        var gate = _vaultGates.GetOrAdd(adminId, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var key = VaultKey(adminId);
            if (LockedFor(key) is { } remaining)
            {
                throw new DomainException($"Za dużo błędnych haseł odzyskiwania sejfu - spróbuj ponownie za {Minutes(remaining)} min.");
            }

            var (result, matched) = await verify();
            if (matched == true)
            {
                Reset(key);
            }
            else if (matched == false && CountFailure(key, existingAccount: true) is { } lockedFor)
            {
                logger.LogWarning("Hasło odzyskiwania sejfu kluczy zablokowane dla administratora {UserId} na {Minutes} min po serii błędnych prób",
                    adminId, lockedFor.TotalMinutes);
            }

            return result;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Klucz licznika haseł odzyskiwania sejfu administratora - inny niż klucz jego konta.</summary>
    private static string VaultKey(Guid adminId) => "vault:" + adminId.ToString("N");

    private static int Minutes(TimeSpan remaining) => Math.Max(1, (int)Math.Ceiling(remaining.TotalMinutes));

    /// <summary>Czas do końca blokady; null - hasło można sprawdzić.</summary>
    private TimeSpan? LockedFor(string key)
    {
        var now = Now;
        return _failures.TryGetValue(key, out var entry) && entry.LockedUntilUtc > now ? entry.LockedUntilUtc - now : null;
    }

    private static string LockedMessage(TimeSpan remaining) =>
        $"Za dużo błędnych haseł - spróbuj ponownie za {Minutes(remaining)} min. Do tego czasu hasło nie zadziała też przy logowaniu.";

    /// <summary>Usuwa wpisy bez trwającej blokady, których ostatnia nieudana próba była ponad godzinę temu.</summary>
    private void Prune(DateTime now)
    {
        foreach (var (key, entry) in _failures)
        {
            if (entry.LockedUntilUtc <= now && now - entry.LastFailureUtc > TimeSpan.FromHours(1))
            {
                _failures.TryRemove(key, out _);
            }
        }
    }
}
