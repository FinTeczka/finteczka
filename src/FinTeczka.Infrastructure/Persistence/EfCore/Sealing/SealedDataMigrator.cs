using System.Reflection;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Settings;
using FinTeczka.Domain.Users;
using Microsoft.EntityFrameworkCore;

namespace FinTeczka.Infrastructure.Persistence.EfCore.Sealing;

/// <summary>
/// Pierwsze szyfrowanie jawnych wierszy: po włączeniu szyfrowania użytkownika (i przy każdym otwarciu jego kluczy - dla obszarów dodanych
/// w nowszej wersji aplikacji) oraz kluczem serwera dla adresów e-mail i nazw. Każdy typ encji z jawnymi wierszami w osobnej transakcji, a przed
/// zatwierdzeniem zaszyfrowane wiersze są odczytywane z bazy i porównywane z jawnymi wartościami - błąd wycofuje zmiany zamiast zgubić dane.
/// </summary>
internal sealed class SealedDataMigrator(IDbContextFactory<FinTeczkaDbContext> factory) : ISealedDataMigrator
{
    private static readonly MethodInfo SealTypeMethod = typeof(SealedDataMigrator).GetMethod(nameof(SealTypeAsync), BindingFlags.NonPublic | BindingFlags.Instance)!;
    private static readonly MethodInfo DiscardTypeMethod = typeof(SealedDataMigrator).GetMethod(nameof(DiscardTypeAsync), BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly MethodInfo AnySealedMethod = typeof(SealedDataMigrator).GetMethod(nameof(AnySealedAsync), BindingFlags.NonPublic | BindingFlags.Static)!;

    public async Task<int> SealOwnerAsync(Guid ownerId, CancellationToken ct = default)
    {
        var count = 0;
        foreach (var spec in SealedEntities.All.Values.Where(s => s.Area != KeyArea.Server))
        {
            count += await SealAsync(spec, ownerId, ct);
        }

        return await AfterSealingAsync(count, ct);
    }

    public async Task<bool> HasSealedOwnerRowsAsync(Guid ownerId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        foreach (var spec in SealedEntities.All.Values.Where(s => s.Area != KeyArea.Server))
        {
            if (spec.ClrType == typeof(UserSetting) ? await OwnerSettings(db, ownerId).AnyAsync(ct)
                : await (Task<bool>)AnySealedMethod.MakeGenericMethod(spec.ClrType).Invoke(null, [db, spec, ownerId, ct])!)
            {
                return true;
            }
        }

        return false;
    }

    public async Task<int> SealServerAreaAsync(CancellationToken ct = default)
    {
        var count = 0;
        foreach (var spec in SealedEntities.All.Values.Where(s => s.Area == KeyArea.Server))
        {
            count += await SealAsync(spec, null, ct);
        }

        return await AfterSealingAsync(count, ct);
    }

    public async Task<int> DiscardOwnerAsync(Guid ownerId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // Tabele po kolei według specyfikacji, nie rodzice po dzieciach - klucze obce sprawdzane przy zatwierdzeniu.
        await db.Database.ExecuteSqlRawAsync("PRAGMA defer_foreign_keys = ON;", ct);
        var count = 0;
        foreach (var spec in SealedEntities.All.Values.Where(s => s.Area != KeyArea.Server))
        {
            count += spec.ClrType == typeof(UserSetting)
                ? await OwnerSettings(db, ownerId).ExecuteDeleteAsync(ct)
                : await (Task<int>)DiscardTypeMethod.MakeGenericMethod(spec.ClrType).Invoke(null, [db, spec, ownerId, ct])!;
        }

        // Odpowiedzi bliskich do hasła PDF teczki - osobna kolumna zaszyfrowana kluczem teczki. Weryfikator odpowiedzi i PDF przygotowane
        // zawczasu są kluczem serwera i zostają: bliscy dostaną ostatnią przygotowaną teczkę, dopóki właściciel nie wpisze odpowiedzi ponownie.
        await db.RedFolderRecipients.Where(r => r.OwnerUserId == ownerId && r.AnswersSealed != null)
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.AnswersSealed, (string?)null), ct);
        await transaction.CommitAsync(ct);
        return count;
    }

    public async Task<ServerAreaReset> ResetServerAreaAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // Sekret kodów z aplikacji i kody zapasowe też przepadły - logowanie dwuskładnikowe kodami trzeba włączyć od nowa (passkeys zostają).
        var users = await db.Users.Where(u => u.Sealed != null).ExecuteUpdateAsync(u => u
            .SetProperty(x => x.DisplayName, x => x.UserName).SetProperty(x => x.Email, (string?)null)
            .SetProperty(x => x.TotpSecret, (string?)null).SetProperty(x => x.TotpEnabledAtUtc, (DateTime?)null).SetProperty(x => x.TotpLastStep, 0L)
            .SetProperty(x => x.BackupCodes, (string?)null).SetProperty(x => x.Sealed, (string?)null), ct);
        await db.UserPasskeys.Where(p => p.Sealed != null)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.Name, "Passkey").SetProperty(x => x.Sealed, (string?)null), ct);
        var recipients = await db.RedFolderRecipients.Where(r => r.Sealed != null).Select(r => r.Id).ToListAsync(ct);
        await db.RedFolderPreparedPdfs.Where(p => p.Sealed != null || recipients.Contains(p.Id)).ExecuteDeleteAsync(ct);
        await db.RedFolderTestPdfs.Where(p => p.Sealed != null || recipients.Contains(p.Id)).ExecuteDeleteAsync(ct);
        await db.RedFolderRecipients.Where(r => recipients.Contains(r.Id)).ExecuteDeleteAsync(ct);
        // Ustawienia użytkowników kluczem serwera (powiadomienia, licencja) - nieczytelne nowym kluczem: od nowa.
        var serverSettings = await db.UserSettings.Where(s => s.Sealed != null && SettingKeys.ServerAreaKeys.Contains(s.Key)).ExecuteDeleteAsync(ct);
        var other = serverSettings + await db.RedFolderAlerts.Where(a => a.Sealed != null)
                        .ExecuteUpdateAsync(u => u.SetProperty(x => x.Message, (string?)null).SetProperty(x => x.Sealed, (string?)null), ct)
                    + await db.RedFolderAlertEvents.Where(e => e.Sealed != null)
                        .ExecuteUpdateAsync(u => u.SetProperty(x => x.Detail, (string?)null).SetProperty(x => x.Sealed, (string?)null), ct);
        await transaction.CommitAsync(ct);
        return new ServerAreaReset(users, recipients.Count, other);
    }

    /// <summary>
    /// Zaszyfrowane ustawienia właściciela jego kluczami - bez ustawień obszaru klucza serwera (plan powiadomień, licencja):
    /// te nie przepadają razem z jego kluczami i nie świadczą o jego zaszyfrowanych danych.
    /// </summary>
    private static IQueryable<UserSetting> OwnerSettings(FinTeczkaDbContext db, Guid ownerId) =>
        db.UserSettings.Where(s => s.Sealed != null && s.OwnerUserId == ownerId && !SettingKeys.ServerAreaKeys.Contains(s.Key));

    // Konto maklerskie usuwa razem z nim jego rachunki (klucz obcy z kaskadą), także jawne - bez konta byłyby bezużyteczne.
    private static Task<int> DiscardTypeAsync<T>(FinTeczkaDbContext db, SealedEntitySpec spec, Guid ownerId, CancellationToken ct) where T : Entity, ISealedEntity =>
        db.Set<T>().Where(e => e.Sealed != null && EF.Property<Guid>(e, spec.OwnerProperty) == ownerId).ExecuteDeleteAsync(ct);

    private static Task<bool> AnySealedAsync<T>(FinTeczkaDbContext db, SealedEntitySpec spec, Guid ownerId, CancellationToken ct) where T : Entity, ISealedEntity =>
        db.Set<T>().AnyAsync(e => e.Sealed != null && EF.Property<Guid>(e, spec.OwnerProperty) == ownerId, ct);

    /// <summary>
    /// SQLite: po zaszyfrowaniu przenosi zmiany z dziennika WAL do pliku bazy i przycina dziennik do zera - starsze ramki dziennika mogły
    /// zawierać jawne wartości. Stare miejsce w pliku bazy zeruje PRAGMA secure_delete (<see cref="SqliteSecureDeleteInterceptor"/>).
    /// </summary>
    private async Task<int> AfterSealingAsync(int count, CancellationToken ct)
    {
        if (count > 0)
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            if (db.Database.IsSqlite())
            {
                await db.Database.ExecuteSqlRawAsync("PRAGMA wal_checkpoint(TRUNCATE);", ct);
            }
        }

        return count;
    }

    private Task<int> SealAsync(SealedEntitySpec spec, Guid? ownerId, CancellationToken ct) =>
        (Task<int>)SealTypeMethod.MakeGenericMethod(spec.ClrType).Invoke(this, [spec, ownerId, ct])!;

    private async Task<int> SealTypeAsync<T>(SealedEntitySpec spec, Guid? ownerId, CancellationToken ct) where T : Entity, ISealedEntity
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var query = db.Set<T>().AsTracking().Where(e => e.Sealed == null);
        if (ownerId is { } owner)
        {
            query = query.Where(e => EF.Property<Guid>(e, spec.OwnerProperty) == owner);
        }

        // Zwykle (każde kolejne otwarcie kluczy: logowanie, wznowienie sesji) jawnych wierszy już nie ma - sprawdzenie bez transakcji.
        // Transakcja w SQLite (BEGIN IMMEDIATE) blokowałaby zapisy wszystkich na czas przeglądania tabeli (np. transakcje bez indeksu po
        // właścicielu), a otwarcie kluczy przechodzi tak przez kilkanaście typów.
        if (!await query.AnyAsync(ct))
        {
            return 0;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var rows = await query.ToListAsync(ct);
        if (rows.Count == 0)
        {
            return 0;
        }

        var plain = rows.ToDictionary(r => r.Id, r => spec.Serialize(r));
        foreach (var row in rows)
        {
            foreach (var property in spec.Properties)
            {
                db.Entry(row).Property(property.Name).IsModified = true;
            }
        }

        await db.SaveChangesAsync(ct);

        var ids = plain.Keys.ToList();
        var stored = await db.Set<T>().AsNoTracking().Where(e => ids.Contains(e.Id)).ToListAsync(ct);
        var wrong = stored.Count(s => s.Sealed is null || SealingInterceptor.IsLocked(s) || !spec.Serialize(s).AsSpan().SequenceEqual(plain[s.Id]));
        if (stored.Count != rows.Count || wrong > 0)
        {
            throw new InvalidOperationException(
                $"Szyfrowanie wierszy {spec.Name} nie przeszło sprawdzenia ({wrong} niezgodnych z {rows.Count}) - zmiany wycofane, dane zostają jawne.");
        }

        await transaction.CommitAsync(ct);
        return rows.Count;
    }
}
