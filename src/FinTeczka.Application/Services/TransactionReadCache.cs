using System.Collections.Concurrent;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Common;
using FinTeczka.Domain.Transactions;

namespace FinTeczka.Application.Services;

/// <summary>
/// Pamięć podręczna list transakcji tylko do odczytu dla usług analitycznych (<see cref="PortfolioService"/>, <see cref="PerformanceService"/>,
/// <see cref="BondService"/> oraz kalkulatora podatku) - jedna na proces (singleton). Oszczędza wielokrotny odczyt SQLite i wielokrotne
/// odszyfrowywanie podczas jednego otwarcia Pulpitu oraz przy odświeżeniu samych kursów (gdy transakcje się nie zmieniły). Równoległe
/// żądania tego samego zakresu dzielą jeden odczyt z bazy. Wywołujący nie mogą modyfikować zwróconych encji w miejscu.
/// </summary>
public sealed class TransactionReadCache(AppEvents events, IAppClock clock)
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);
    private long _writeVersion;
    private long _forgetVersion;

    internal ConcurrentDictionary<string, (string Version, DateTime At, IReadOnlyList<Transaction> Items)> Entries { get; } = new();
    private readonly ConcurrentDictionary<string, Lazy<Task<IReadOnlyList<Transaction>>>> _inFlight = new();

    public long WriteVersion => Interlocked.Read(ref _writeVersion);

    /// <summary>Wywoływane po każdym zapisie w repozytorium transakcji (także bezpośrednim, bez zdarzenia PortfolioChanged).</summary>
    public void MarkMutated() => Interlocked.Increment(ref _writeVersion);

    public async Task<IReadOnlyList<Transaction>> GetByBrokerAccountsAsync(
        Guid viewerId,
        Guid ownerId,
        IReadOnlyCollection<Guid> brokerAccountIds,
        ITransactionRepository repository,
        CancellationToken ct = default)
    {
        if (brokerAccountIds.Count == 0)
        {
            return [];
        }

        var sorted = brokerAccountIds.Distinct().Order().ToList();
        var key = $"{viewerId:N}:{ownerId:N}:{string.Join(',', sorted)}";
        var version = CurrentVersion();
        if (Entries.TryGetValue(key, out var hit) && hit.Version == version && clock.UtcNow - hit.At < CacheTtl)
        {
            return hit.Items;
        }

        var flightKey = $"{key}#{version}";
        var lazy = _inFlight.GetOrAdd(flightKey, _ =>
        {
            Lazy<Task<IReadOnlyList<Transaction>>> entry = null!;
            entry = new Lazy<Task<IReadOnlyList<Transaction>>>(() => LoadAsync(flightKey, key, version, sorted, repository, entry));
            return entry;
        });
        return await lazy.Value.WaitAsync(ct);
    }

    private async Task<IReadOnlyList<Transaction>> LoadAsync(
        string flightKey,
        string key,
        string version,
        IReadOnlyList<Guid> sortedAccountIds,
        ITransactionRepository repository,
        Lazy<Task<IReadOnlyList<Transaction>>> self)
    {
        try
        {
            // Współdzielony odczyt bez CancellationToken pojedynczego wywołującego - anulowanie jednego nie przerywa pozostałym;
            // wywołujący i tak respektuje własny token przez WaitAsync(ct).
            var list = await repository.GetByBrokerAccountsAsync(sortedAccountIds, CancellationToken.None);
            var now = clock.UtcNow;
            var currentVersion = CurrentVersion();
            foreach (var entry in Entries)
            {
                if (entry.Value.Version != currentVersion || now - entry.Value.At >= CacheTtl)
                {
                    Entries.TryRemove(entry);
                }
            }

            // Zapisujemy wyłącznie, jeśli w trakcie odczytu nie nastąpił zapis ani zmiana kluczy użytkownika.
            if (currentVersion == version)
            {
                Entries[key] = (version, now, list);
            }

            return list;
        }
        finally
        {
            _inFlight.TryRemove(new KeyValuePair<string, Lazy<Task<IReadOnlyList<Transaction>>>>(flightKey, self));
        }
    }

    private string CurrentVersion() => $"{events.DataVersion}:{WriteVersion}:{Interlocked.Read(ref _forgetVersion)}";

    /// <summary>Usuwa wpisy, w których użytkownik jest widzem albo właścicielem (wylogowanie, zmiana lub zamknięcie kluczy danych).</summary>
    public void Forget(Guid userId)
    {
        Interlocked.Increment(ref _forgetVersion);
        var id = userId.ToString("N");
        foreach (var key in Entries.Keys.Where(k => k.Split(':') is [var viewer, var owner, ..] && (viewer == id || owner == id)))
        {
            Entries.TryRemove(key, out _);
        }
    }

    /// <summary>Liczba zapamiętanych list transakcji widza dla portfela właściciela - do testów.</summary>
    internal int Count(Guid viewerId, Guid ownerId) =>
        Entries.Keys.Count(k => k.StartsWith($"{viewerId:N}:{ownerId:N}:", StringComparison.Ordinal));
}
