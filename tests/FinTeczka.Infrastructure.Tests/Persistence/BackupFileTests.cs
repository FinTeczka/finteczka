using System.Security.Cryptography;
using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.Users;
using FinTeczka.Infrastructure.Backup;
using FinTeczka.Infrastructure.Persistence.EfCore;
using FinTeczka.Infrastructure.Tests.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace FinTeczka.Infrastructure.Tests.Persistence;

public sealed class BackupFileTests : IDisposable
{
    private const string Password = "Haslo-do-kopii-ąę";
    private readonly TempDirectory _dir = new("finteczka-backup");

    [Fact]
    public async Task Round_trip_keeps_entities_nested_accounts_and_binary_data_across_many_chunks()
    {
        var snapshot = Sample(out var account, out var logo);
        var file = await WriteAsync(snapshot);

        Assert.True(file.Length > 2 * 1024 * 1024, "dane mają zająć kilka porcji po 1 MiB");
        var (manifest, read) = await new BackupFile().ReadAsync(new MemoryStream(file), Password);

        Assert.Equal("test", manifest.CreatedBy);
        Assert.Equal(3000, manifest.Counts.Single(c => c.Name == "prices").Count);
        var restored = Assert.Single(read.BrokerAccounts);
        Assert.Equal(account.Id, restored.Id);
        Assert.Equal(account.CashAccounts.Select(c => (c.Id, c.Currency)), restored.CashAccounts.Select(c => (c.Id, c.Currency)));
        Assert.Equal(account.SecuritiesAccounts[0].DefaultCashAccountId, restored.SecuritiesAccounts[0].DefaultCashAccountId);
        Assert.Equal(logo, Assert.Single(read.Logos).Data);
        Assert.Equal(snapshot.Prices.Select(p => (p.InstrumentId, p.Date, p.Close)), read.Prices.Select(p => (p.InstrumentId, p.Date, p.Close)));
        Assert.Equal("sekret", Assert.Single(read.Secrets).Value);
    }

    [Fact]
    public async Task Wrong_password_tampering_truncation_and_foreign_files_are_rejected()
    {
        var file = await WriteAsync(Sample(out _, out _));
        var reader = new BackupFile();

        var wrong = await Assert.ThrowsAsync<DomainException>(() => reader.ReadManifestAsync(new MemoryStream(file), "Inne-haslo-do-kopii"));
        Assert.Equal("Nieprawidłowe hasło do kopii.", wrong.Message);

        var tampered = file.ToArray();
        tampered[^100] ^= 0x01;
        var corrupt = await Assert.ThrowsAsync<DomainException>(() => reader.ReadManifestAsync(new MemoryStream(tampered), Password));
        Assert.Contains("uszkodzony", corrupt.Message);

        // Ucięcie pliku na granicy porcji - bez znacznika ostatniej porcji odczyt się nie udaje
        var truncated = file[..(71 + (1024 * 1024 + 16))];
        await Assert.ThrowsAsync<DomainException>(() => reader.ReadManifestAsync(new MemoryStream(truncated), Password));

        var foreign = await Assert.ThrowsAsync<DomainException>(() => reader.ReadManifestAsync(new MemoryStream("PK\u0003\u0004 zwykły zip"u8.ToArray()), Password));
        Assert.Equal("To nie jest plik kopii FinTeczki.", foreign.Message);
    }

    [Fact]
    public async Task Store_replaces_the_whole_database_and_reads_it_back()
    {
        var path = Path.Combine(_dir.Path, "finteczka.db");
        var options = new DbContextOptionsBuilder<FinTeczkaDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options;
        var factory = new Factory(options);
        await new EfDataStoreInitializer(factory).InitializeAsync();
        var store = new EfBackupStore(factory);

        await using (var db = factory.CreateDbContext())
        {
            db.Users.Add(new User { UserName = "stary", PasswordHash = "x", SecurityStamp = "s" });
            await db.SaveChangesAsync();
        }

        var snapshot = Sample(out var account, out _);
        snapshot.Secrets.Clear();
        await store.ReplaceAllAsync(snapshot);
        var read = await store.ReadAllAsync();

        Assert.Equal("jan", Assert.Single(read.Users).UserName); // dotychczasowe dane usunięte
        var restored = Assert.Single(read.BrokerAccounts);
        Assert.Equal(account.CashAccounts.Count, restored.CashAccounts.Count);
        Assert.Equal(3000, read.Prices.Count);
        Assert.False(string.IsNullOrEmpty(await store.GetSchemaVersionAsync()));
        Assert.True(store.IsKnownSchemaVersion(await store.GetSchemaVersionAsync()));
        Assert.False(store.IsKnownSchemaVersion("29991231000000_Przyszla"));
    }

    [Fact]
    public void Every_table_of_the_database_is_in_the_backup()
    {
        using var db = new FinTeczkaDbContext(new DbContextOptionsBuilder<FinTeczkaDbContext>().UseSqlite("Data Source=:memory:").Options);
        var tables = db.Model.GetEntityTypes().Select(t => t.ClrType).Except(BackupCollections.NestedEntityTypes).Except(BackupCollections.TransientEntityTypes).ToHashSet();
        var backedUp = BackupCollections.Stored.Select(c => c.EntityType).ToHashSet();

        Assert.Empty(tables.Except(backedUp).Select(t => t.Name));
        Assert.Empty(backedUp.Except(tables).Select(t => t.Name));
    }

    [Fact]
    public void Instruments_from_a_backup_of_an_older_version_are_read_without_the_retired_data_service_id()
    {
        // Kopie sprzed wycofania usługi danych rynkowych (6.12.2026) mają przy walorze element DataServiceId - kolumny już nie ma,
        // a odczyt pomija nieznany element zamiast odrzucać plik.
        var instrument = new Instrument { Symbol = "PKN", Name = "Orlen", Currency = "PLN", QuoteSymbol = "PKN.WA", Country = "PL" };
        var instruments = BackupCollections.All.Single(c => c.Name == "instruments");
        using var written = new MemoryStream();
        instruments.Serialize(new BackupSnapshot { Instruments = [instrument] }, written);
        var older = System.Text.Encoding.UTF8.GetString(written.ToArray())
            .Replace("</QuoteSymbol>", $"</QuoteSymbol><DataServiceId>{Guid.NewGuid()}</DataServiceId>", StringComparison.Ordinal);
        Assert.Contains("<DataServiceId>", older, StringComparison.Ordinal);

        var read = new BackupSnapshot();
        instruments.Deserialize(read, new MemoryStream(System.Text.Encoding.UTF8.GetBytes(older)));

        var restored = Assert.Single(read.Instruments);
        Assert.Equal((instrument.Id, "PKN", "PKN.WA", "PL"), (restored.Id, restored.Symbol, restored.QuoteSymbol, restored.Country)); // także pola po nim
    }

    private static async Task<byte[]> WriteAsync(BackupSnapshot snapshot)
    {
        using var output = new MemoryStream();
        await new BackupFile().WriteAsync(snapshot, new BackupManifest { FormatVersion = 1, CreatedBy = "test" }, Password, output);
        return output.ToArray();
    }

    private static BackupSnapshot Sample(out BrokerAccount account, out byte[] logo)
    {
        var user = new User { UserName = "jan", PasswordHash = "hash", SecurityStamp = "stamp" };
        account = new BrokerAccount { OwnerUserId = user.Id, Name = "XTB", BaseCurrency = "PLN" };
        var pln = new CashAccount { BrokerAccountId = account.Id, Name = "Środki PLN", Currency = "PLN" };
        account.CashAccounts.Add(pln);
        account.CashAccounts.Add(new CashAccount { BrokerAccountId = account.Id, Name = "Środki USD", Currency = "USD" });
        account.SecuritiesAccounts.Add(new SecuritiesAccount { BrokerAccountId = account.Id, Name = "Papiery", DefaultCashAccountId = pln.Id });
        var instrument = new Instrument { Symbol = "PKN", Name = "Orlen", Currency = "PLN" };
        // Losowe bajty logo nie kompresują się - plik zajmie kilka porcji szyfrowania.
        logo = RandomNumberGenerator.GetBytes(3 * 1024 * 1024);
        return new BackupSnapshot
        {
            Users = [user],
            BrokerAccounts = [account],
            Instruments = [instrument],
            Logos = [new InstrumentLogo { InstrumentId = instrument.Id, Data = logo, ContentType = "image/png" }],
            Prices = Enumerable.Range(0, 3000).Select(i => new PricePoint { InstrumentId = instrument.Id, Date = new DateOnly(2015, 1, 1).AddDays(i), Close = 50m + i / 100m }).ToList(),
            Secrets = [new BackupSecret { Kind = "ustawienie", Key = "Mail.SmtpPassword", Value = "sekret" }],
        };
    }

    public void Dispose() => _dir.Dispose();

    private sealed class Factory(DbContextOptions<FinTeczkaDbContext> options) : IDbContextFactory<FinTeczkaDbContext>
    {
        public FinTeczkaDbContext CreateDbContext() => new(options);
    }
}
