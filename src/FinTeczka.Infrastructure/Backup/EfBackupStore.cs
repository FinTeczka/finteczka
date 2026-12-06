using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Infrastructure.Persistence.EfCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace FinTeczka.Infrastructure.Backup;

/// <summary>Odczyt i podmiana całej bazy przez EF Core - działa tak samo dla każdego dostawcy bazy.</summary>
public sealed class EfBackupStore(IDbContextFactory<FinTeczkaDbContext> factory) : IBackupStore
{
    private readonly Lazy<HashSet<string>> _migrations = new(() =>
    {
        using var db = factory.CreateDbContext();
        return db.Database.GetMigrations().ToHashSet(StringComparer.Ordinal);
    });

    public async Task<BackupSnapshot> ReadAllAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        db.RawSealing = true; // zaszyfrowane wiersze trafiają do kopii jako szyfrogramy - bez odszyfrowywania
        // Jedna transakcja - spójny stan wszystkich tabel, nawet gdy w tle zapisują się notowania.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var snapshot = new BackupSnapshot();
        foreach (var collection in BackupCollections.Stored)
        {
            await collection.LoadAsync(db, snapshot, ct);
        }

        return snapshot;
    }

    public async Task ReplaceAllAsync(BackupSnapshot snapshot, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        db.RawSealing = true; // szyfrogramy z kopii wracają do bazy bez zmian
        db.ChangeTracker.AutoDetectChangesEnabled = false;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // Klucze obce sprawdzane przy zatwierdzeniu - tabele wracają w kolejności listy, nie rodzice przed dziećmi; sieroty
        // ze starszych kopii sprząta przed zatwierdzeniem LegacyDataUpgrade.
        await db.Database.ExecuteSqlRawAsync("PRAGMA defer_foreign_keys = ON;", ct);

        // Najpierw rachunki - mają klucz obcy do konta maklerskiego. Sesje kluczy nie przeżywają przywrócenia (wszyscy są wylogowani).
        await db.Set<CashAccount>().ExecuteDeleteAsync(ct);
        await db.Set<SecuritiesAccount>().ExecuteDeleteAsync(ct);
        await db.Set<Domain.Users.UserKeySession>().ExecuteDeleteAsync(ct);
        foreach (var collection in BackupCollections.Stored)
        {
            await collection.DeleteAllAsync(db, ct);
        }

        foreach (var collection in BackupCollections.Stored)
        {
            await collection.InsertAsync(db, snapshot, ct);
        }

        await LegacyDataUpgrade.RunAsync(db, ct); // kopia ze starszej wersji: ustawienia użytkowników i właściciele rachunków
        if (db.Database.IsSqlite())
        {
            await RepairOrphansAsync(db, ct);
        }

        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// Kopia sprzed kluczy obcych bywa z sierotami - wiersze, których rodzica starsza wersja już usunęła. Naprawiane jak przy
    /// usunięciu rodzica dziś: kaskada - wiersz znika (np. notowania usuniętego waloru), zerowanie - odwołanie znika; odwołanie, które blokuje
    /// usunięcie (operacje rachunku, waloru) - odmowa z wyjaśnieniem zamiast nieudanego zatwierdzenia bez opisu.
    /// </summary>
    private static async Task RepairOrphansAsync(FinTeczkaDbContext db, CancellationToken ct)
    {
        var connection = db.Database.GetDbConnection();
        // Kilka przejść: usunięty wiersz bywa rodzicem kolejnych (najwyżej tyle poziomów, ile ma schemat).
        for (var pass = 0; pass < 5; pass++)
        {
            if (!await RepairOrphansOnceAsync(db, connection, ct))
            {
                return;
            }
        }
    }

    private static async Task<bool> RepairOrphansOnceAsync(FinTeczkaDbContext db, System.Data.Common.DbConnection connection, CancellationToken ct)
    {
        var violations = new List<(string Table, long RowId, long ForeignKey)>();
        await using (var check = connection.CreateCommand())
        {
            check.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            check.CommandText = "PRAGMA foreign_key_check";
            await using var reader = await check.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                violations.Add((reader.GetString(0), reader.IsDBNull(1) ? -1 : reader.GetInt64(1), reader.GetInt64(3)));
            }
        }

        foreach (var group in violations.Where(v => v.RowId >= 0).GroupBy(v => (v.Table, v.ForeignKey)))
        {
            var column = await ForeignKeyColumnAsync(connection, db, group.Key.Table, group.Key.ForeignKey, ct);
            var foreignKey = db.Model.GetEntityTypes().Where(e => e.GetTableName() == group.Key.Table).SelectMany(e => e.GetForeignKeys())
                .FirstOrDefault(fk => fk.Properties.Count == 1 && fk.Properties[0].GetColumnName() == column);
            var rowIds = string.Join(",", group.Select(v => v.RowId));
            var table = group.Key.Table.Replace("\"", "\"\"", StringComparison.Ordinal);
            switch (foreignKey?.DeleteBehavior)
            {
                case DeleteBehavior.Cascade:
#pragma warning disable EF1002 // nazwy tabel i kolumn z modelu bazy, identyfikatory wierszy z PRAGMA - bez danych z kopii
                    await db.Database.ExecuteSqlRawAsync($"DELETE FROM \"{table}\" WHERE rowid IN ({rowIds})", ct);
                    break;
                case DeleteBehavior.SetNull or DeleteBehavior.ClientSetNull when column is not null:
                    await db.Database.ExecuteSqlRawAsync($"UPDATE \"{table}\" SET \"{column.Replace("\"", "\"\"", StringComparison.Ordinal)}\" = NULL WHERE rowid IN ({rowIds})", ct);
#pragma warning restore EF1002
                    break;
                default:
                    throw new DomainException($"Kopia ma w tabeli {group.Key.Table} {group.Count()} wierszy odwołujących się do usuniętych danych ({column}) - " +
                                              "nie da się jej odtworzyć bez utraty danych. Zrób kopię w aktualnej wersji programu.");
            }
        }

        return violations.Count > 0;
    }

    private static async Task<string?> ForeignKeyColumnAsync(System.Data.Common.DbConnection connection, FinTeczkaDbContext db, string table, long id, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandText = "SELECT \"from\" FROM pragma_foreign_key_list($table) WHERE id = $id";
        var tableParameter = command.CreateParameter();
        (tableParameter.ParameterName, tableParameter.Value) = ("$table", table);
        var idParameter = command.CreateParameter();
        (idParameter.ParameterName, idParameter.Value) = ("$id", id);
        command.Parameters.Add(tableParameter);
        command.Parameters.Add(idParameter);
        return await command.ExecuteScalarAsync(ct) as string;
    }

    public async Task<string> GetSchemaVersionAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return (await db.Database.GetAppliedMigrationsAsync(ct)).LastOrDefault() ?? string.Empty;
    }

    public bool IsKnownSchemaVersion(string schemaVersion) => schemaVersion.Length == 0 || _migrations.Value.Contains(schemaVersion);
}
