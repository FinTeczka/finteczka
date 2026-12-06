using System.Text;
using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Import;
using FinTeczka.Application.Security;
using FinTeczka.Application.Tests.TestSupport;
using FinTeczka.Domain.Common;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Tax;
using FinTeczka.Domain.Transactions;
using FinTeczka.Infrastructure.Persistence.EfCore;
using Microsoft.EntityFrameworkCore;

namespace FinTeczka.Application.Tests.Security;

/// <summary>
/// Portfel z szyfrowaniem danych (etap 2, krok 4): konta maklerskie, transakcje, straty podatkowe i kopie operacji do wycofania importu - kluczem
/// portfela właściciela; odbiorca udostępnienia czyta je kluczem zawiniętym ECDH, także pod nieobecność właściciela.
/// </summary>
public sealed class PortfolioEncryptionTests
{
    private static async Task<(TestHost Host, Domain.Users.User Jan, Domain.Users.User Ewa, Instrument Instrument)> SetupAsync()
    {
        var host = new TestHost();
        var jan = await host.Users.RegisterAsync("jan", "Jan", TestHost.Password);
        var ewa = await host.Users.RegisterAsync("ewa", "Ewa", TestHost.Password);
        var account = await host.CreateAccountAsync(jan.Id, "XTB rachunek emerytalny");
        await host.DepositAsync(jan.Id, account, 10_000m, new DateTime(2025, 9, 1));
        var instrument = await host.AddInstrumentAsync("PKN.WA", 60m, "PLN", exchange: "WSE");
        await host.TradeAsync(jan.Id, account, instrument, TransactionType.Buy, 37, 52.5m, new DateTime(2025, 9, 2));
        await host.Get<ITaxLossRepository>().AddAsync(new TaxLoss { OwnerUserId = jan.Id, Year = 2023, Amount = 45_678m, Note = "Strata z kryptowalut" });
        await host.Shares.ShareAsync(jan.Id, "ewa", includeRedFolder: false); // udostępnienie sprzed szyfrowania
        return (host, jan, ewa, instrument);
    }

    [Fact]
    public async Task Portfolio_is_encrypted_after_the_first_login_and_stays_correct_for_the_owner_and_a_grantee_while_the_owner_is_away()
    {
        var (host, jan, ewa, instrument) = await SetupAsync();
        using var _ = host;
        var before = await host.Portfolio.GetSnapshotAsync(jan.Id, jan.Id);
        Assert.Equal(37m * 60m, before.Holdings.Single().ValuePln);

        await host.OpenKeysAsync(ewa);
        await host.OpenKeysAsync(jan); // pierwsze logowanie: szyfrowanie portfela i zawinięcie klucza portfela dla Ewy

        await using (var db = await host.Get<IDbContextFactory<FinTeczkaDbContext>>().CreateDbContextAsync())
        {
            db.RawSealing = true;
            Assert.All(await db.Transactions.AsNoTracking().ToListAsync(), t =>
            {
                Assert.True(SealedValue.IsSealed(t.Sealed));
                Assert.Equal((0m, 0m, 0m), (t.Quantity, t.Price, t.GrossAmount));
            });
            var storedAccount = await db.BrokerAccounts.AsNoTracking().SingleAsync();
            Assert.Equal((string.Empty, true), (storedAccount.Name, SealedValue.IsSealed(storedAccount.Sealed)));
            Assert.Equal((0m, null), ((await db.TaxLosses.AsNoTracking().SingleAsync()).Amount, (await db.TaxLosses.AsNoTracking().SingleAsync()).Note));
            var file = File.ReadAllBytes(db.Database.GetDbConnection().DataSource);
            foreach (var secret in new[] { "XTB rachunek emerytalny", "Strata z kryptowalut", "45678" })
            {
                Assert.Equal(-1, file.AsSpan().IndexOf(Encoding.UTF8.GetBytes(secret)));
            }
        }

        // Właściciel widzi to samo co przed szyfrowaniem; zadania w tle dalej znają walory w portfelach (identyfikatory są jawne).
        var owner = await host.Portfolio.GetSnapshotAsync(jan.Id, jan.Id);
        Assert.Equal((37m, 37m * 60m), (owner.Holdings.Single().Quantity, owner.Holdings.Single().ValuePln));
        Assert.Equal(45_678m, (await host.Get<ITaxLossRepository>().GetByOwnerAsync(jan.Id)).Single().Amount);
        Assert.Contains(instrument.Id, await host.Get<ITransactionRepository>().GetInstrumentIdsInUseAsync());

        // Jana nie ma: Ewa widzi jego portfel kluczem zawiniętym dla niej; bez jej kluczy - wartości nieczytelne, po zalogowaniu znów poprawne
        // (pamięć podręczna migawek znika przy zmianie kluczy, więc nie podaje danych zbudowanych bez nich).
        var store = host.Get<UserKeyStore>();
        store.Lock(jan.Id);
        Assert.Equal(37m * 60m, (await host.Portfolio.GetSnapshotAsync(ewa.Id, jan.Id)).Holdings.Single().ValuePln);
        store.Lock(ewa.Id);
        Assert.DoesNotContain((await host.Portfolio.GetSnapshotAsync(ewa.Id, jan.Id)).Holdings, h => h.Quantity != 0);
        await host.OpenKeysAsync(ewa);
        Assert.Equal((37m, "XTB rachunek emerytalny"), ((await host.Portfolio.GetSnapshotAsync(ewa.Id, jan.Id)).Holdings.Single().Quantity,
            (await host.Access.GetVisibleAccountsAsync(ewa.Id, jan.Id)).Single().Name));
    }

    [Fact]
    public async Task Undoing_an_import_after_merging_instruments_restores_encrypted_copies_onto_the_target_instrument()
    {
        var (host, jan, _, _) = await SetupAsync();
        using var __ = host;
        var admin = jan; // pierwszy zarejestrowany - administrator
        await host.OpenKeysAsync(jan);
        var account = Assert.Single(await host.Get<IBrokerAccountRepository>().GetByOwnerAsync(jan.Id));
        var duplicate = await host.AddInstrumentAsync("CDR", 300m, "PLN", exchange: "WSE");
        var target = await host.AddInstrumentAsync("CDR.WA", 300m, "PLN", exchange: "WSE");

        // Paczka importu, który zastąpił wcześniejszy zakup duplikatu - kopia zakupu jest w zaszyfrowanym pakiecie paczki.
        var replaced = new Transaction
        {
            OwnerUserId = jan.Id, BrokerAccountId = account.Id, CashAccountId = account.CashAccounts[0].Id, SecuritiesAccountId = account.SecuritiesAccounts[0].Id,
            Type = TransactionType.Buy, Date = new DateTime(2025, 9, 3), InstrumentId = duplicate.Id, Quantity = 3, Price = 290m, GrossAmount = 870m,
            Currency = "PLN", Source = "Test",
        };
        var batch = new ImportBatch
        {
            OwnerUserId = jan.Id, BrokerAccountId = account.Id, Source = "Test", FileName = "zastepujacy.csv",
            ReplacedTransactions = new ImportBatchSnapshot([replaced], []).Write(),
        };
        await host.Get<IImportBatchRepository>().AddAsync(batch);
        await using (var db = await host.Get<IDbContextFactory<FinTeczkaDbContext>>().CreateDbContextAsync())
        {
            db.RawSealing = true;
            Assert.Null((await db.ImportBatches.AsNoTracking().SingleAsync()).ReplacedTransactions); // w bazie tylko szyfrogram
        }

        // Administrator scala walory bez kluczy Jana (nie może zmienić jego zaszyfrowanych kopii) - zostaje alias.
        host.Get<UserKeyStore>().Lock(jan.Id);
        await host.Instruments.MergeAsync(admin.Id, duplicate.Id, target.Id);

        // Wycofanie importu bez kluczy Jana usunęłoby paczkę razem z (nieczytelną) kopią zastąpionych operacji - odmowa, paczka zostaje.
        await Assert.ThrowsAsync<DomainException>(() => host.Import.UndoAsync(jan.Id, batch.Id));
        Assert.NotNull(await host.Get<IImportBatchRepository>().GetByIdAsync(batch.Id));
        await host.OpenKeysAsync(jan);

        await host.Import.UndoAsync(jan.Id, batch.Id);

        var restored = (await host.Transactions.GetAsync(jan.Id, jan.Id)).Single(t => t.Transaction.Id == replaced.Id).Transaction;
        Assert.Equal((target.Id, 3m, 290m), (restored.InstrumentId, restored.Quantity, restored.Price));
    }
}
