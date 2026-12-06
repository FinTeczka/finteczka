using System.Runtime.CompilerServices;
using FinTeczka.Application.Security;
using FinTeczka.Domain.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;

namespace FinTeczka.Infrastructure.Persistence.EfCore.Sealing;

/// <summary>
/// Szyfrowanie wierszy w warstwie danych (<see cref="ISealedEntity"/>), niezależne od dostawcy bazy:
/// <list type="bullet">
/// <item>odczyt (<see cref="Open"/>, wołane z <see cref="SealingMaterializerSource"/>) - pakiet z kolumny <c>Sealed</c> odszyfrowany kluczem
/// właściciela trafia do zwykłych właściwości encji; bez klucza (właściciel bez aktywnej sesji, np. zadanie w tle) encja zostaje z wartościami
/// neutralnymi i jest oznaczona jako zamknięta;</item>
/// <item>zapis - wrażliwe pola idą do pakietu, a ich kolumny dostają wartości neutralne; po zapisie encja w pamięci znów ma prawdziwe wartości.</item>
/// </list>
/// Zamknięta encja nie może zmienić wrażliwych pól - zapis wartości neutralnych zamiast danych byłby ich utratą.
/// Kontekst z <see cref="FinTeczkaDbContext.RawSealing"/> (kopia zapasowa) przenosi pakiety bez odszyfrowywania.
/// </summary>
internal sealed class SealingInterceptor : ISaveChangesInterceptor
{
    /// <summary>
    /// Jedna bezstanowa instancja dla wszystkich kontekstów - EF buduje wewnętrzny kontener usług dla każdego zestawu przechwytywań, więc
    /// osobna instancja na kontener aplikacji (np. w testach) mnożyłaby je. Klucze pochodzą z kontenera aplikacji danego kontekstu.
    /// </summary>
    public static readonly SealingInterceptor Instance = new();

    private SealingInterceptor()
    {
    }

    // Encje krążą między kontekstami (odczyt w jednym, zapis w drugim), więc stan „zamknięta” jest związany z obiektem, nie z kontekstem.
    private static readonly ConditionalWeakTable<object, object> LockedEntities = new();
    private static readonly object LockedMarker = new();

    public static bool IsLocked(object entity) => LockedEntities.TryGetValue(entity, out _);

    /// <summary>Odszyfrowanie świeżo utworzonej encji - po ustawieniu wszystkich właściwości z kolumn (<see cref="SealingMaterializerSource"/>).</summary>
    internal static object Open(object entity, MaterializationContext context)
    {
        if (entity is not ISealedEntity { Sealed: { } sealedValue } || context.Context is not FinTeczkaDbContext { RawSealing: false } db
            || !SealedEntities.All.TryGetValue(entity.GetType(), out var spec))
        {
            return entity;
        }

        if (SealedValue.TryGetKeyId(sealedValue, out var keyId) && db.SealingKeys?.ForRead(spec.AreaOf(entity), spec.Owner(entity), keyId) is { } key
            && SealedValue.TryOpen(sealedValue, key, spec.Aad(entity), out var json))
        {
            spec.Apply(entity, json);
            LockedEntities.Remove(entity);
        }
        else
        {
            LockedEntities.AddOrUpdate(entity, LockedMarker);
        }

        return entity;
    }

    public InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Seal(eventData.Context);
        return result;
    }

    public ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Seal(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        Restore(eventData.Context, saved: true);
        return result;
    }

    public ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        Restore(eventData.Context, saved: true);
        return ValueTask.FromResult(result);
    }

    public void SaveChangesFailed(DbContextErrorEventData eventData) => Restore(eventData.Context, saved: false);

    public Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Restore(eventData.Context, saved: false);
        return Task.CompletedTask;
    }

    /// <summary>Po odczycie ze śledzeniem: odszyfrowane wartości są wartościami pierwotnymi (inaczej każdy zapis uznałby je za zmienione).</summary>
    public static void OnTracked(EntityTrackedEventArgs e)
    {
        if (e.FromQuery && e.Entry.Entity is ISealedEntity { Sealed: not null } && !IsLocked(e.Entry.Entity)
            && SealedEntities.All.TryGetValue(e.Entry.Entity.GetType(), out var spec))
        {
            foreach (var property in spec.Properties)
            {
                var entry = e.Entry.Property(property.Name);
                entry.OriginalValue = entry.CurrentValue;
            }
        }
    }

    private static void Seal(DbContext? context)
    {
        if (context is not FinTeczkaDbContext db || db.RawSealing)
        {
            return;
        }

        var keys = db.SealingKeys ?? throw new InvalidOperationException("Kontekst bazy nie ma dostępu do kluczy danych (ISealingKeyProvider).");

        db.ChangeTracker.DetectChanges();
        List<PendingValue>? pending = null;
        foreach (var entry in db.ChangeTracker.Entries())
        {
            // Zmieniony sam pakiet (np. SetValues z obiektu bez pakietu albo ze starym pakietem przy niezmienionych polach) też wymaga
            // zaszyfrowania bieżących wartości od nowa - inaczej do bazy trafiłby pusty albo nieaktualny pakiet obok neutralnych kolumn.
            if (entry.State is not (EntityState.Added or EntityState.Modified) || entry.Entity is not ISealedEntity
                || !SealedEntities.All.TryGetValue(entry.Entity.GetType(), out var spec)
                || (entry.State == EntityState.Modified && !spec.Properties.Any(p => entry.Property(p.Name).IsModified)
                    && !entry.Property(nameof(ISealedEntity.Sealed)).IsModified))
            {
                continue; // tylko jawne kolumny - pakiet bez zmian
            }

            if (IsLocked(entry.Entity))
            {
                throw new KeysLockedException($"Nie można zapisać zmian w zaszyfrowanych danych ({spec.Name}) - klucze właściciela są zamknięte.");
            }

            var sealedProperty = entry.Property(nameof(ISealedEntity.Sealed));
            if (keys.ForWrite(spec.AreaOf(entry.Entity), spec.Owner(entry.Entity)) is not { } key)
            {
                if (sealedProperty.CurrentValue is not null)
                {
                    throw new KeysLockedException($"Wiersz {spec.Name} jest zaszyfrowany, a klucz do zapisu jest niedostępny.");
                }

                continue; // właściciel nie szyfruje danych - wiersz jawny
            }

            sealedProperty.CurrentValue = SealedValue.Seal(key.Id, key.Value, spec.Serialize(entry.Entity), spec.Aad(entry.Entity));
            foreach (var property in spec.Properties)
            {
                var value = entry.Property(property.Name);
                (pending ??= []).Add(new PendingValue(entry, property.Name, value.CurrentValue, value.OriginalValue));
                value.CurrentValue = property.Neutral;
                if (entry.State == EntityState.Modified)
                {
                    value.IsModified = true; // także jawna dotąd kolumna dostaje wartość neutralną
                }
            }
        }

        db.PendingSealedValues = pending;
    }

    private static void Restore(DbContext? context, bool saved)
    {
        if (context is not FinTeczkaDbContext { PendingSealedValues: { } pending } db)
        {
            return;
        }

        db.PendingSealedValues = null;
        foreach (var item in pending)
        {
            var value = item.Entry.Property(item.Property);
            value.CurrentValue = item.Current;
            // Po zapisie wartości w pamięci są zgodne z pakietem w bazie - encja zostaje niezmieniona; po błędzie wraca stan sprzed próby.
            if (saved)
            {
                value.OriginalValue = item.Current;
            }
            else if (item.Entry.State != EntityState.Added)
            {
                value.OriginalValue = item.Original;
            }
        }
    }

    internal sealed record PendingValue(EntityEntry Entry, string Property, object? Current, object? Original);
}
