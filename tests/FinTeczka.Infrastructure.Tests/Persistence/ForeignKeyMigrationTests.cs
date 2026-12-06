using FinTeczka.Domain.Instruments;
using FinTeczka.Infrastructure.Persistence.EfCore;
using FinTeczka.Infrastructure.Tests.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace FinTeczka.Infrastructure.Tests.Persistence;

/// <summary>
/// Migracja z kluczami obcymi: odwołanie do nieistniejącego wiersza zatrzymuje ją zamiast cichego usunięcia danych,
/// a dane sprzed migracji dostają pochodzenie <see cref="DataOrigin.Local"/>.
/// </summary>
public sealed class ForeignKeyMigrationTests : IDisposable
{
    private const string BeforeForeignKeys = "20261115151612_InstrumentLogoInLogosTable";
    private const string ForeignKeys = "InstrumentsDataServiceAndForeignKeys";

    private readonly TempDirectory _dir = new("finteczka-fk");
    private readonly DbContextOptions<FinTeczkaDbContext> _options;

    public ForeignKeyMigrationTests() =>
        _options = new DbContextOptionsBuilder<FinTeczkaDbContext>().UseSqlite($"Data Source={Path.Combine(_dir.Path, "fk.db")};Pooling=False").Options;

    [Fact]
    public async Task An_orphan_stops_the_migration_and_stays_where_it_was()
    {
        var instrument = Guid.NewGuid();
        await using (var db = new FinTeczkaDbContext(_options))
        {
            await db.GetService<IMigrator>().MigrateAsync(BeforeForeignKeys);
            await InsertAsync(db, "Instruments", instrument, ("Symbol", "PKN"), ("Name", "Orlen"), ("Currency", "PLN"), ("CreatedAtUtc", "2025-01-01 00:00:00"));
            await InsertAsync(db, "Prices", null, ("InstrumentId", instrument.ToString().ToUpperInvariant()), ("Date", "2025-01-02"), ("Close", "60.5"));
            await InsertAsync(db, "Prices", null, ("InstrumentId", Guid.NewGuid().ToString().ToUpperInvariant()), ("Date", "2025-01-02"), ("Close", "1.0"));
        }

        await using (var db = new FinTeczkaDbContext(_options))
        {
            // Zatrzymuje SQLite przy przepisywaniu tabeli z kluczem obcym; cała migracja się cofa.
            var error = await Assert.ThrowsAnyAsync<SqliteException>(() => db.Database.MigrateAsync());
            Assert.Contains("FOREIGN KEY constraint failed", error.Message, StringComparison.Ordinal);
        }

        await using (var db = new FinTeczkaDbContext(_options))
        {
            Assert.DoesNotContain(await db.Database.GetAppliedMigrationsAsync(), m => m.EndsWith(ForeignKeys, StringComparison.Ordinal));
            Assert.Equal(2, await CountAsync(db, "Prices")); // sierota została - nic nie zniknęło po cichu

            // Po usunięciu sieroty migracja przechodzi, a istniejące notowania i walor mają pochodzenie z wbudowanych źródeł.
            await db.Database.ExecuteSqlRawAsync("DELETE FROM \"Prices\" WHERE \"Close\" = '1.0'");
            await db.Database.MigrateAsync();
            var price = await db.Prices.SingleAsync();
            Assert.Equal((instrument, 60.5m, DataOrigin.Local), (price.InstrumentId, price.Close, price.Origin));
            var stored = await db.Instruments.SingleAsync();
            Assert.Equal(DataOrigin.Local, stored.QuoteOrigin);
        }
    }

    [Fact]
    public async Task Import_batches_of_accounts_deleted_by_older_versions_are_cleaned_before_the_foreign_keys()
    {
        // Paczka importu rachunku usuniętego przez starszą wersję (sprzątanie było dotąd po migracjach) nie zatrzymuje startu aplikacji.
        var account = Guid.NewGuid();
        await using (var db = new FinTeczkaDbContext(_options))
        {
            await db.GetService<IMigrator>().MigrateAsync(BeforeForeignKeys);
            await InsertAsync(db, "BrokerAccounts", account, ("OwnerUserId", Guid.NewGuid().ToString().ToUpperInvariant()), ("Name", "XTB"),
                ("BaseCurrency", "PLN"), ("CreatedAtUtc", "2025-01-01 00:00:00"));
            var owner = ("OwnerUserId", Guid.NewGuid().ToString().ToUpperInvariant());
            await InsertAsync(db, "ImportBatches", Guid.NewGuid(), ("BrokerAccountId", Guid.NewGuid().ToString().ToUpperInvariant()), ("FileName", "stary.csv"),
                ("ImportedAtUtc", "2025-01-02 00:00:00"), owner);
            await InsertAsync(db, "ImportBatches", Guid.NewGuid(), ("BrokerAccountId", account.ToString().ToUpperInvariant()), ("FileName", "biezacy.csv"),
                ("ImportedAtUtc", "2025-01-03 00:00:00"), owner);
        }

        await new EfDataStoreInitializer(new Factory(_options)).InitializeAsync();

        await using (var db = new FinTeczkaDbContext(_options))
        {
            Assert.Contains(await db.Database.GetAppliedMigrationsAsync(), m => m.EndsWith(ForeignKeys, StringComparison.Ordinal));
            Assert.Equal([account], await db.ImportBatches.Select(b => b.BrokerAccountId).ToListAsync());
        }
    }

    private sealed class Factory(DbContextOptions<FinTeczkaDbContext> options) : IDbContextFactory<FinTeczkaDbContext>
    {
        public FinTeczkaDbContext CreateDbContext() => new(options);
    }

    /// <summary>Wiersz w schemacie sprzed migracji: podane kolumny, a pozostałe wymagane - zero albo pusty tekst.</summary>
    private static async Task InsertAsync(FinTeczkaDbContext db, string table, Guid? id, params (string Column, string Value)[] values)
    {
        var given = values.ToDictionary(v => v.Column, v => v.Value);
        if (id is { } key)
        {
            given["Id"] = key.ToString().ToUpperInvariant();
        }

        var connection = db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync();
        var columns = new List<(string Name, string Value)>();
        await using (var info = connection.CreateCommand())
        {
            info.CommandText = $"PRAGMA table_info(\"{table}\")";
            await using var reader = await info.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var (name, type, notNull, hasDefault) = (reader.GetString(1), reader.GetString(2), reader.GetInt32(3) == 1, !reader.IsDBNull(4));
                if (given.TryGetValue(name, out var value))
                {
                    columns.Add((name, value));
                }
                else if (notNull && !hasDefault)
                {
                    columns.Add((name, type.Equals("TEXT", StringComparison.OrdinalIgnoreCase) ? "" : "0"));
                }
            }
        }

        await using var insert = connection.CreateCommand();
        insert.CommandText = $"INSERT INTO \"{table}\" ({string.Join(", ", columns.Select(c => $"\"{c.Name}\""))}) " +
                             $"VALUES ({string.Join(", ", columns.Select((_, i) => $"$p{i}"))})";
        for (var i = 0; i < columns.Count; i++)
        {
            var parameter = insert.CreateParameter();
            parameter.ParameterName = $"$p{i}";
            parameter.Value = columns[i].Value;
            insert.Parameters.Add(parameter);
        }

        await insert.ExecuteNonQueryAsync();
    }

    private static async Task<long> CountAsync(FinTeczkaDbContext db, string table)
    {
        var connection = db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM \"{table}\"";
        return (long)(await command.ExecuteScalarAsync())!;
    }

    public void Dispose() => _dir.Dispose();
}
