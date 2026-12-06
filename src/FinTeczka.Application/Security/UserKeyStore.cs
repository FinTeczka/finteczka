using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Users;

namespace FinTeczka.Application.Security;

/// <summary>Klucz obszaru danych: identyfikator zapisywany w pakiecie i 32 bajty klucza AES-256.</summary>
public sealed record SealingKey(Guid Id, byte[] Value);

/// <summary>Zapis zaszyfrowanych danych odmówiony - właściciel szyfruje dane, a jego klucze są zamknięte (np. zadanie w tle bez jego sesji).</summary>
public sealed class KeysLockedException(string message) : InvalidOperationException(message);

/// <summary>Klucze dla warstwy danych, która szyfruje i odszyfrowuje wiersze (<see cref="ISealedEntity"/>).</summary>
public interface ISealingKeyProvider
{
    /// <summary>
    /// Klucz do zaszyfrowania wiersza właściciela; null - wiersz zostaje jawny (właściciel nie szyfruje danych: konto demonstracyjne albo
    /// szyfrowanie jeszcze niewłączone; dla <see cref="KeyArea.Server"/> - klucz serwera jeszcze niedostępny).
    /// </summary>
    /// <exception cref="KeysLockedException">Właściciel szyfruje dane, ale jego klucze są zamknięte.</exception>
    SealingKey? ForWrite(KeyArea area, Guid ownerId);

    /// <summary>Klucz o identyfikatorze z pakietu; null - zamknięty (właściciel nie ma aktywnej sesji) albo nieznany.</summary>
    byte[]? ForRead(KeyArea area, Guid ownerId, Guid keyId);
}

/// <summary>
/// Otwarte klucze w pamięci serwera (docs/szyfrowanie-danych.md, punkt 5.2): klucz serwera i klucze użytkowników z aktywną sesją.
/// Klucze użytkownika trafiają tu po zalogowaniu albo z ciasteczka sesji i znikają po wylogowaniu, zmianie hasła albo
/// <see cref="IdleTimeout"/> bez aktywności (otwarte okno aplikacji przedłuża je samo). Po restarcie serwera wracają z ciasteczka przy pierwszym żądaniu.
/// </summary>
public sealed class UserKeyStore(TimeProvider time) : ISealingKeyProvider
{
    public static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Jak długo sesja kluczy sprawdzona w bazie wystarcza bez ponownego odczytu (<see cref="IsSessionVerified"/>) - żądania z tym samym ciasteczkiem,
    /// także pliki statyczne, nie czytają wtedy sesji z bazy. Wylogowanie i koniec wszystkich sesji usuwają ją z pamięci od razu.
    /// </summary>
    public static readonly TimeSpan VerifiedSessionLifetime = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan RecoveryCodeLifetime = TimeSpan.FromMinutes(30);

    private readonly ConcurrentDictionary<Guid, UnlockedUser> _unlocked = new();
    private readonly ConcurrentDictionary<Guid, byte> _enabled = new();
    private readonly ConcurrentDictionary<Guid, (string Code, DateTimeOffset Until)> _recoveryCodes = new();
    private readonly ConcurrentDictionary<Guid, SharedKey> _shared = new();

    /// <summary>Sesje kluczy sprawdzone w bazie (identyfikator sesji → właściciel, skrót klucza z ciasteczka, ważność w pamięci).</summary>
    private readonly ConcurrentDictionary<Guid, VerifiedSession> _verifiedSessions = new();

    /// <summary>
    /// Licznik zakończonych sesji i zamknięć kluczy (wszystkich użytkowników, także <see cref="LockAll"/>) - sesja odczytana z bazy przed taką
    /// zmianą nie trafia do pamięci; najwyżej zostanie sprawdzona w bazie jeszcze raz.
    /// </summary>
    private long _sessionChanges;

    /// <summary>Licznik otwarć kluczy (wszystkich użytkowników) - każde otwarcie ma własny znacznik (<see cref="UnlockStamp"/>).</summary>
    private long _unlocks;

    private volatile SealingKey? _serverKey;

    /// <summary>
    /// Zmiana kluczy użytkownika (otwarcie, zamknięcie, otrzymanie albo utrata klucza udostępnionego) - pamięci podręczne z danymi odszyfrowanymi
    /// (albo zbudowanymi bez kluczy) dla tego użytkownika jako widza lub właściciela trzeba wtedy porzucić.
    /// </summary>
    public event Action<Guid>? KeysChanged;

    public SealingKey? ServerKey => _serverKey;

    public void SetServerKey(SealingKey? key) => _serverKey = key;

    public void SetEnabledUsers(IEnumerable<Guid> userIds)
    {
        _enabled.Clear();
        foreach (var id in userIds)
        {
            _enabled[id] = 0;
        }
    }

    public void MarkEnabled(Guid userId) => _enabled[userId] = 0;

    public bool IsEnabled(Guid userId) => _enabled.ContainsKey(userId);

    public bool IsUnlocked(Guid userId) => _unlocked.ContainsKey(userId);

    /// <summary>Dane użytkownika da się teraz odczytać i zapisać: nie szyfruje ich albo ma otwarte klucze (zadania w tle pytają o to przed pracą).</summary>
    public bool CanRead(Guid userId) => !IsEnabled(userId) || IsUnlocked(userId);

    /// <summary>
    /// Znacznik otwarcia kluczy użytkownika (null - zamknięte), inny po każdym otwarciu. Ten sam przed dłuższą operacją i po niej - klucze były
    /// otwarte przez cały czas, więc żaden odczyt nie dał wartości neutralnych (np. PDF czerwonej teczki przygotowywany zawczasu).
    /// </summary>
    public long? UnlockStamp(Guid userId) => _unlocked.TryGetValue(userId, out var user) ? user.Stamp : null;

    /// <summary>
    /// Zmiany danych właściciela, który szyfruje dane, gdy jego klucze są zamknięte (np. zalogowany bez otwartych danych po resecie hasła albo
    /// przy zamkniętym sejfie): odczyt daje wtedy wartości neutralne, więc przeliczenia i kasowanie na ich podstawie gubiłyby dane na stałe
    /// (kopia operacji zastąpionych importem, ręczne powiązania zwrotów, odciski skasowanych operacji) - odmowa z wyjaśnieniem.
    /// </summary>
    public void EnsureOpen(Guid ownerId)
    {
        if (IsEnabled(ownerId) && !IsUnlocked(ownerId))
        {
            throw new DomainException("Twoje zaszyfrowane dane są teraz zamknięte - najpierw je otwórz (zaloguj się ponownie albo podaj kod odzyskiwania).");
        }
    }

    /// <summary>Otwiera klucze użytkownika: klucz główny i klucze obszarów (wszystkie wersje - do odczytu, najnowsza w obszarze - do zapisu).</summary>
    public void Unlock(Guid userId, byte[] masterKey, IReadOnlyCollection<(KeyArea Area, SealingKey Key, DateTime CreatedAtUtc)> areaKeys)
    {
        var current = areaKeys.GroupBy(k => k.Area).ToDictionary(g => g.Key, g => g.MaxBy(k => k.CreatedAtUtc).Key);
        var all = areaKeys.ToDictionary(k => k.Key.Id, k => k.Key.Value);
        var unlocked = new UnlockedUser(masterKey, current, all) { LastActivity = time.GetUtcNow(), Stamp = Interlocked.Increment(ref _unlocks) };
        _unlocked.AddOrUpdate(userId, unlocked, (_, previous) =>
        {
            // Ponowne otwarcie (np. nowe klucze obszarów) nie gubi otwartych okien aplikacji ani aktywnych sesji.
            unlocked.Pins = Volatile.Read(ref previous.Pins);
            foreach (var (session, lastSeen) in previous.Sessions)
            {
                unlocked.Sessions[session] = lastSeen;
            }

            return unlocked;
        });
        KeysChanged?.Invoke(userId);
    }

    public bool TryGetMasterKey(Guid userId, out byte[] masterKey)
    {
        if (_unlocked.TryGetValue(userId, out var user))
        {
            user.LastActivity = time.GetUtcNow();
            masterKey = user.MasterKey;
            return true;
        }

        masterKey = [];
        return false;
    }

    /// <summary>Aktywność użytkownika (żądanie, zdarzenie w oknie aplikacji) - przedłuża otwarcie kluczy; z sesją - zapamiętuje ją jako aktywną.</summary>
    public void Touch(Guid userId, Guid? sessionId = null)
    {
        if (_unlocked.TryGetValue(userId, out var user))
        {
            var now = time.GetUtcNow();
            user.LastActivity = now;
            if (sessionId is { } session)
            {
                user.Sessions[session] = now;
            }
        }
    }

    /// <summary>
    /// Koniec sesji (wylogowanie): sesja znika z pamięci od razu, a klucze zamykają się, jeśli w ciągu <see cref="IdleTimeout"/> nie było innej
    /// aktywnej sesji tego użytkownika (np. na drugim urządzeniu). Wynik - czy zamknięto klucze.
    /// </summary>
    public bool EndSession(Guid userId, Guid sessionId)
    {
        ForgetSessions(userId, sessionId);
        if (!_unlocked.TryGetValue(userId, out var user))
        {
            return false;
        }

        user.Sessions.TryRemove(sessionId, out _);
        var now = time.GetUtcNow();
        if (user.Sessions.Values.Any(lastSeen => now - lastSeen <= IdleTimeout))
        {
            return false;
        }

        Lock(userId);
        return true;
    }

    /// <summary>Otwarte okno aplikacji (obwód Blazor) - klucze nie wygasają, dopóki jest otwarte.</summary>
    public void Pin(Guid userId)
    {
        if (_unlocked.TryGetValue(userId, out var user))
        {
            Interlocked.Increment(ref user.Pins);
            user.LastActivity = time.GetUtcNow();
        }
    }

    public void Unpin(Guid userId)
    {
        if (_unlocked.TryGetValue(userId, out var user) && Interlocked.Decrement(ref user.Pins) < 0)
        {
            Interlocked.Exchange(ref user.Pins, 0);
        }
    }

    /// <summary>
    /// Zamyka klucze użytkownika (wylogowanie ostatniej sesji, koniec wszystkich sesji, brak aktywności) razem z jego sesjami zapamiętanymi
    /// po sprawdzeniu w bazie. Kod odzyskiwania czekający na pokazanie też znika - inaczej po zakończeniu sesji (np. zmiana hasła, reset
    /// przez administratora) leżałby w pamięci jeszcze do 30 minut.
    /// </summary>
    public void Lock(Guid userId)
    {
        ForgetSessions(userId, null);
        _recoveryCodes.TryRemove(userId, out _);

        // Klucze udostępnione temu użytkownikowi przez innych też przestają być dostępne (jego sesja się skończyła).
        foreach (var (keyId, shared) in _shared)
        {
            if (shared.Holders.TryRemove(userId, out _) && shared.Holders.IsEmpty)
            {
                _shared.TryRemove(keyId, out _);
            }
        }

        if (_unlocked.TryRemove(userId, out _))
        {
            KeysChanged?.Invoke(userId);
        }
    }

    /// <summary>Użytkownicy z otwartymi kluczami (np. do przygotowania PDF teczek, dopóki właściciel jest aktywny).</summary>
    public IReadOnlyList<Guid> UnlockedUserIds => _unlocked.Keys.ToList();

    /// <summary>Bieżący klucz obszaru otwartego użytkownika (do zawinięcia dla odbiorcy udostępnienia).</summary>
    public bool TryGetCurrentKey(Guid userId, KeyArea area, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out SealingKey? key)
    {
        key = null;
        return _unlocked.TryGetValue(userId, out var user) && user.Current.TryGetValue(area, out key);
    }

    /// <summary>
    /// Klucz obszaru właściciela udostępniony odbiorcy (otwarty jego kluczem prywatnym albo przekazany przez zalogowanego właściciela) -
    /// dostępny do odczytu, dopóki odbiorca ma otwarte klucze.
    /// </summary>
    public void AddSharedKey(Guid ownerId, Guid keyId, byte[] key, Guid holderId)
    {
        var shared = _shared.GetOrAdd(keyId, _ => new SharedKey(ownerId, key));
        if (shared.OwnerId == ownerId && shared.Holders.TryAdd(holderId, 0))
        {
            KeysChanged?.Invoke(holderId);
        }
    }

    /// <summary>Cofnięcie udostępnienia: odbiorca traci klucze obszarów właściciela od razu, także w otwartej sesji.</summary>
    public void RemoveSharedKey(Guid ownerId, Guid keyId, Guid holderId)
    {
        if (_shared.TryGetValue(keyId, out var shared) && shared.OwnerId == ownerId && shared.Holders.TryRemove(holderId, out _))
        {
            if (shared.Holders.IsEmpty)
            {
                _shared.TryRemove(keyId, out _);
            }

            KeysChanged?.Invoke(holderId);
        }
    }

    public void LockAll()
    {
        foreach (var userId in _unlocked.Keys.ToList())
        {
            Lock(userId);
        }

        _recoveryCodes.Clear();
        Interlocked.Increment(ref _sessionChanges);
        _verifiedSessions.Clear();
    }

    /// <summary>Zamyka klucze użytkowników bez otwartego okna aplikacji i bez aktywności od <see cref="IdleTimeout"/>. Wynik - liczba zamkniętych.</summary>
    public int Sweep()
    {
        var now = time.GetUtcNow();
        var idle = _unlocked.Where(u => Volatile.Read(ref u.Value.Pins) <= 0 && now - u.Value.LastActivity > IdleTimeout).Select(u => u.Key).ToList();
        idle.ForEach(Lock);
        foreach (var expired in _recoveryCodes.Where(c => c.Value.Until < now).Select(c => c.Key).ToList())
        {
            _recoveryCodes.TryRemove(expired, out _);
        }

        foreach (var expired in _verifiedSessions.Where(s => s.Value.Until <= now).Select(s => s.Key).ToList())
        {
            _verifiedSessions.TryRemove(expired, out _);
        }

        return idle.Count;
    }

    /// <summary>Stan do <see cref="RememberSession"/> - odczytany przed sprawdzeniem sesji w bazie.</summary>
    public long SessionChanges => Interlocked.Read(ref _sessionChanges);

    /// <summary>
    /// Sesja kluczy niedawno sprawdzona w bazie (<see cref="VerifiedSessionLifetime"/>): klucze użytkownika są otwarte, a klucz z ciasteczka jest ten
    /// sam (skrót SHA-256 porównany w stałym czasie) - wtedy żądanie nie musi czytać sesji z bazy.
    /// </summary>
    public bool IsSessionVerified(Guid userId, Guid sessionId, string sessionKey) =>
        IsUnlocked(userId) && _verifiedSessions.TryGetValue(sessionId, out var verified) && verified.UserId == userId
        && verified.Until > time.GetUtcNow() && CryptographicOperations.FixedTimeEquals(verified.KeyHash, SessionKeyHash(sessionKey));

    /// <summary>
    /// Zapamiętuje sesję sprawdzoną w bazie - na <see cref="VerifiedSessionLifetime"/>, najwyżej do jej wygaśnięcia. Gdy od odczytu
    /// <paramref name="changesBefore"/> (<see cref="SessionChanges"/>) jakaś sesja się skończyła albo klucze się zamknęły, nic nie zostaje -
    /// sesja zakończona w trakcie sprawdzania nie wraca do pamięci.
    /// </summary>
    public void RememberSession(Guid userId, Guid sessionId, string sessionKey, DateTimeOffset expiresAt, long changesBefore)
    {
        var until = time.GetUtcNow() + VerifiedSessionLifetime;
        _verifiedSessions[sessionId] = new VerifiedSession(userId, SessionKeyHash(sessionKey), until < expiresAt ? until : expiresAt);
        if (SessionChanges != changesBefore || !IsUnlocked(userId))
        {
            _verifiedSessions.TryRemove(sessionId, out _);
        }
    }

    /// <summary>Koniec sesji (albo wszystkich sesji użytkownika - <paramref name="sessionId"/> null): znikają z pamięci od razu.</summary>
    private void ForgetSessions(Guid userId, Guid? sessionId)
    {
        Interlocked.Increment(ref _sessionChanges);
        if (sessionId is { } ended)
        {
            _verifiedSessions.TryRemove(ended, out _);
            return;
        }

        foreach (var (id, verified) in _verifiedSessions)
        {
            if (verified.UserId == userId)
            {
                _verifiedSessions.TryRemove(id, out _);
            }
        }
    }

    private static byte[] SessionKeyHash(string sessionKey) => SHA256.HashData(Encoding.UTF8.GetBytes(sessionKey));

    /// <summary>Kod odzyskiwania do jednorazowego pokazania po włączeniu szyfrowania albo wygenerowaniu nowego kodu.</summary>
    public void SetPendingRecoveryCode(Guid userId, string code) => _recoveryCodes[userId] = (code, time.GetUtcNow() + RecoveryCodeLifetime);

    public bool HasPendingRecoveryCode(Guid userId) => PeekPendingRecoveryCode(userId) is not null;

    /// <summary>Kod do pokazania bez zdejmowania (odświeżenie strony nie gubi kodu, zanim użytkownik potwierdzi, że go zapisał).</summary>
    public string? PeekPendingRecoveryCode(Guid userId) =>
        _recoveryCodes.TryGetValue(userId, out var pending) && pending.Until >= time.GetUtcNow() ? pending.Code : null;

    public string? TakePendingRecoveryCode(Guid userId) =>
        _recoveryCodes.TryRemove(userId, out var pending) && pending.Until >= time.GetUtcNow() ? pending.Code : null;

    public SealingKey? ForWrite(KeyArea area, Guid ownerId)
    {
        if (area == KeyArea.Server)
        {
            return _serverKey;
        }

        if (_unlocked.TryGetValue(ownerId, out var user) && user.Current.TryGetValue(area, out var key))
        {
            return key;
        }

        return _enabled.ContainsKey(ownerId)
            ? throw new KeysLockedException("Dane są zaszyfrowane kluczem właściciela, a jego klucze są teraz zamknięte - zaloguj się ponownie.")
            : null;
    }

    public byte[]? ForRead(KeyArea area, Guid ownerId, Guid keyId)
    {
        if (area == KeyArea.Server)
        {
            return _serverKey is { } server && server.Id == keyId ? server.Value : null;
        }

        if (_unlocked.TryGetValue(ownerId, out var user) && user.All.TryGetValue(keyId, out var key))
        {
            return key;
        }

        return _shared.TryGetValue(keyId, out var shared) && shared.OwnerId == ownerId && !shared.Holders.IsEmpty ? shared.Key : null;
    }

    private sealed class SharedKey(Guid ownerId, byte[] key)
    {
        public Guid OwnerId { get; } = ownerId;
        public byte[] Key { get; } = key;
        public ConcurrentDictionary<Guid, byte> Holders { get; } = new();
    }

    /// <param name="KeyHash">Skrót SHA-256 klucza sesji z ciasteczka - sam klucz nie zostaje w pamięci.</param>
    private sealed record VerifiedSession(Guid UserId, byte[] KeyHash, DateTimeOffset Until);

    private sealed class UnlockedUser(byte[] masterKey, Dictionary<KeyArea, SealingKey> current, Dictionary<Guid, byte[]> all)
    {
        public int Pins;

        public byte[] MasterKey { get; } = masterKey;
        public Dictionary<KeyArea, SealingKey> Current { get; } = current;
        public Dictionary<Guid, byte[]> All { get; } = all;
        public ConcurrentDictionary<Guid, DateTimeOffset> Sessions { get; } = new();
        public DateTimeOffset LastActivity { get; set; }
        public long Stamp { get; init; }
    }
}
