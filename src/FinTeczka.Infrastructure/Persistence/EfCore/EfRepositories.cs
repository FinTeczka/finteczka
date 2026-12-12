using FinTeczka.Application.Abstractions;
using FinTeczka.Application.Services;
using FinTeczka.Domain.Accounts;
using FinTeczka.Domain.Bonds;
using FinTeczka.Domain.Budget;
using FinTeczka.Domain.Instruments;
using FinTeczka.Domain.Market;
using FinTeczka.Domain.RedFolder;
using FinTeczka.Domain.Settings;
using FinTeczka.Domain.Tax;
using FinTeczka.Domain.Transactions;
using FinTeczka.Domain.Users;
using FinTeczka.Domain.Valuation;
using Microsoft.EntityFrameworkCore;

namespace FinTeczka.Infrastructure.Persistence.EfCore;

// Repozytoria EF Core: każda metoda tworzy krótkotrwały kontekst (bezpieczne w Blazor Server
// i w usługach działających w tle) i zwraca obiekty nieśledzone.

public abstract class EfRepositoryBase(IDbContextFactory<FinTeczkaDbContext> factory)
{
    protected async Task<T> Read<T>(Func<FinTeczkaDbContext, Task<T>> action, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        return await action(db);
    }

    protected async Task Write(Func<FinTeczkaDbContext, Task> action, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await action(db);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Upsert: odczyt istniejących wierszy i zapis w jednej transakcji (SQLite: BEGIN IMMEDIATE - blokada zapisu od początku).
    /// Równoległy zapis tego samego nowego klucza (odświeżanie notowań i doczytanie historii) czeka na blokadę, zamiast kończyć się
    /// naruszeniem klucza głównego i wycofaniem całej paczki.
    /// </summary>
    protected async Task Upsert(Func<FinTeczkaDbContext, Task> action, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await action(db);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }
}

public sealed class EfUserRepository(IDbContextFactory<FinTeczkaDbContext> f) : EfRepositoryBase(f), IUserRepository
{
    public Task<User?> GetByIdAsync(Guid id, CancellationToken ct = default) => Read(db => db.Users.FirstOrDefaultAsync(u => u.Id == id, ct), ct);
    public Task<User?> GetByUserNameAsync(string userName, CancellationToken ct = default) =>
        Read(db => db.Users.FirstOrDefaultAsync(u => u.UserName == userName, ct), ct);
    public Task<IReadOnlyList<User>> GetAllAsync(CancellationToken ct = default) =>
        Read<IReadOnlyList<User>>(async db => await db.Users.OrderBy(u => u.UserName).ToListAsync(ct), ct);
    public Task<int> CountAsync(CancellationToken ct = default) => Read(db => db.Users.CountAsync(ct), ct);
    public Task AddAsync(User user, CancellationToken ct = default) => Write(db => { db.Users.Add(user); return Task.CompletedTask; }, ct);
    public Task UpdateAsync(User user, CancellationToken ct = default) => Write(db => { db.Users.Update(user); return Task.CompletedTask; }, ct);
    public Task PatchAsync(Guid id, Action<User> change, CancellationToken ct = default) => Write(async db =>
    {
        if (await db.Users.AsTracking().FirstOrDefaultAsync(u => u.Id == id, ct) is { } user)
        {
            change(user); // śledzone - zapisane zostaną tylko zmienione kolumny
        }
    }, ct);
}

public sealed class EfShareRepository(IDbContextFactory<FinTeczkaDbContext> f) : EfRepositoryBase(f), IShareRepository
{
    public Task<IReadOnlyList<PortfolioShare>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
        Read<IReadOnlyList<PortfolioShare>>(async db => await db.Shares.Where(s => s.OwnerUserId == ownerUserId).ToListAsync(ct), ct);
    public Task<IReadOnlyList<PortfolioShare>> GetByGranteeAsync(Guid granteeUserId, CancellationToken ct = default) =>
        Read<IReadOnlyList<PortfolioShare>>(async db => await db.Shares.Where(s => s.GranteeUserId == granteeUserId).ToListAsync(ct), ct);
    public Task AddAsync(PortfolioShare share, CancellationToken ct = default) => Write(db => { db.Shares.Add(share); return Task.CompletedTask; }, ct);
    public Task DeleteAsync(Guid id, CancellationToken ct = default) => Write(db => db.Shares.Where(s => s.Id == id).ExecuteDeleteAsync(ct), ct);
}

public sealed class EfWatchlistRepository(IDbContextFactory<FinTeczkaDbContext> f) : EfRepositoryBase(f), IWatchlistRepository
{
    public Task<IReadOnlyList<WatchlistItem>> GetByUserAsync(Guid userId, CancellationToken ct = default) =>
        Read<IReadOnlyList<WatchlistItem>>(async db => await db.Watchlist.Where(w => w.UserId == userId).OrderBy(w => w.Order).ToListAsync(ct), ct);
    public Task<IReadOnlySet<Guid>> GetWatchedInstrumentIdsAsync(CancellationToken ct = default) =>
        Read<IReadOnlySet<Guid>>(async db => (await db.Watchlist.Select(w => w.InstrumentId).Distinct().ToListAsync(ct)).ToHashSet(), ct);
    public Task AddAsync(WatchlistItem item, CancellationToken ct = default) => Write(db => { db.Watchlist.Add(item); return Task.CompletedTask; }, ct);
    public Task DeleteAsync(Guid userId, Guid instrumentId, CancellationToken ct = default) =>
        Write(db => db.Watchlist.Where(w => w.UserId == userId && w.InstrumentId == instrumentId).ExecuteDeleteAsync(ct), ct);
    public Task DeleteByInstrumentAsync(Guid instrumentId, CancellationToken ct = default) =>
        Write(db => db.Watchlist.Where(w => w.InstrumentId == instrumentId).ExecuteDeleteAsync(ct), ct);

    public Task ReassignInstrumentAsync(Guid fromInstrumentId, Guid toInstrumentId, CancellationToken ct = default) => Upsert(async db =>
    {
        var watchingTarget = (await db.Watchlist.Where(w => w.InstrumentId == toInstrumentId).Select(w => w.UserId).ToListAsync(ct)).ToHashSet();
        foreach (var item in await db.Watchlist.AsTracking().Where(w => w.InstrumentId == fromInstrumentId).ToListAsync(ct))
        {
            if (watchingTarget.Contains(item.UserId))
            {
                db.Watchlist.Remove(item);
            }
            else
            {
                item.InstrumentId = toInstrumentId;
            }
        }
    }, ct);
}

public sealed class EfBrokerAccountRepository(IDbContextFactory<FinTeczkaDbContext> f) : EfRepositoryBase(f), IBrokerAccountRepository
{
    public async Task<BrokerAccount?> GetByIdAsync(Guid id, CancellationToken ct = default) =>
        Ordered(await Read(db => db.BrokerAccounts.FirstOrDefaultAsync(a => a.Id == id, ct), ct));
    // Nazwa konta jest w zaszyfrowanym pakiecie (kolumna ma wartość neutralną) - kolejność ustala się w pamięci, po odszyfrowaniu.
    public Task<IReadOnlyList<BrokerAccount>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
        Read<IReadOnlyList<BrokerAccount>>(async db => Ordered((await db.BrokerAccounts.Where(a => a.OwnerUserId == ownerUserId).ToListAsync(ct))
            .OrderBy(a => a.SortOrder).ThenBy(a => a.CreatedAtUtc).ThenBy(a => a.Name, StringComparer.Ordinal).ThenBy(a => a.Id).ToList()), ct);
    public Task<IReadOnlyList<BrokerAccount>> GetByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default) =>
        Read<IReadOnlyList<BrokerAccount>>(async db => Ordered(await db.BrokerAccounts.Where(a => ids.Contains(a.Id)).ToListAsync(ct)), ct);
    public Task<IReadOnlyList<BrokerAccount>> GetAllAsync(CancellationToken ct = default) =>
        Read<IReadOnlyList<BrokerAccount>>(async db => Ordered(await db.BrokerAccounts.ToListAsync(ct)), ct);
    public Task AddAsync(BrokerAccount account, CancellationToken ct = default) => Write(db => { db.BrokerAccounts.Add(account); return Task.CompletedTask; }, ct);

    public Task UpdateAsync(BrokerAccount account, CancellationToken ct = default) => Write(async db =>
    {
        var existing = await db.BrokerAccounts.FirstOrDefaultAsync(a => a.Id == account.Id, ct)
                       ?? throw new InvalidOperationException("Konto nie istnieje.");
        db.Entry(existing).CurrentValues.SetValues(account);
        Sync(db, existing.CashAccounts, account.CashAccounts);
        Sync(db, existing.SecuritiesAccounts, account.SecuritiesAccounts);
    }, ct);

    public Task DeleteAsync(Guid id, CancellationToken ct = default) => Write(async db =>
    {
        var existing = await db.BrokerAccounts.FirstOrDefaultAsync(a => a.Id == id, ct);
        if (existing is not null)
        {
            db.BrokerAccounts.Remove(existing);
        }
    }, ct);

    /// <summary>
    /// Stała kolejność rachunków: baza zwraca je w kolejności losowych identyfikatorów, a wybór domyślnego rachunku (pierwszy aktywny)
    /// i listy w interfejsie zakładają, że rachunek w walucie bazowej jest pierwszy, a pozostałe alfabetycznie.
    /// </summary>
    private static BrokerAccount? Ordered(BrokerAccount? account)
    {
        if (account is not null)
        {
            account.CashAccounts.Sort((a, b) => (a.Currency != account.BaseCurrency).CompareTo(b.Currency != account.BaseCurrency) is var byBase and not 0
                ? byBase
                : string.CompareOrdinal(a.Currency, b.Currency) is var byCurrency and not 0 ? byCurrency : string.CompareOrdinal(a.Name, b.Name));
            account.SecuritiesAccounts.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        }

        return account;
    }

    private static List<BrokerAccount> Ordered(List<BrokerAccount> accounts)
    {
        accounts.ForEach(a => Ordered(a));
        return accounts;
    }

    private static void Sync<T>(FinTeczkaDbContext db, List<T> tracked, List<T> desired) where T : Domain.Common.Entity
    {
        foreach (var removed in tracked.Where(t => desired.All(d => d.Id != t.Id)).ToList())
        {
            tracked.Remove(removed);
            db.Remove(removed);
        }

        foreach (var item in desired)
        {
            var current = tracked.FirstOrDefault(t => t.Id == item.Id);
            if (current is null)
            {
                tracked.Add(item);
                db.Entry(item).State = EntityState.Added;
            }
            else
            {
                db.Entry(current).CurrentValues.SetValues(item);
            }
        }
    }
}

public sealed class EfTransactionRepository(IDbContextFactory<FinTeczkaDbContext> f, TransactionReadCache? readCache = null) : EfRepositoryBase(f), ITransactionRepository
{
    public Task<Transaction?> GetByIdAsync(Guid id, CancellationToken ct = default) => Read(db => db.Transactions.FirstOrDefaultAsync(t => t.Id == id, ct), ct);

    public Task<IReadOnlyList<Transaction>> GetByBrokerAccountsAsync(IReadOnlyCollection<Guid> brokerAccountIds, CancellationToken ct = default) =>
        Read<IReadOnlyList<Transaction>>(async db => await db.Transactions
            .Where(t => brokerAccountIds.Contains(t.BrokerAccountId) || (t.CounterBrokerAccountId != null && brokerAccountIds.Contains(t.CounterBrokerAccountId.Value)))
            .ToListAsync(ct), ct);

    public Task<IReadOnlyList<Transaction>> GetRecentByBrokerAccountsAsync(IReadOnlyCollection<Guid> brokerAccountIds, int limit, CancellationToken ct = default) =>
        brokerAccountIds.Count == 0 || limit <= 0
            ? Task.FromResult<IReadOnlyList<Transaction>>([])
            : Read<IReadOnlyList<Transaction>>(async db => await db.Transactions
                .Where(t => brokerAccountIds.Contains(t.BrokerAccountId) || (t.CounterBrokerAccountId != null && brokerAccountIds.Contains(t.CounterBrokerAccountId.Value)))
                .OrderByDescending(t => t.Date)
                .ThenByDescending(t => t.CreatedAtUtc)
                .ThenByDescending(t => t.Id)
                .Take(limit)
                .ToListAsync(ct), ct);

    // Odciski są w zaszyfrowanych pakietach - zbiór powstaje w pamięci, po odszyfrowaniu.
    public Task<IReadOnlySet<string>> GetExternalIdsAsync(Guid brokerAccountId, CancellationToken ct = default) =>
        Read<IReadOnlySet<string>>(async db => (await db.Transactions.Where(t => t.BrokerAccountId == brokerAccountId).ToListAsync(ct))
            .Where(t => t.ExternalId is not null).Select(t => t.ExternalId!).ToHashSet(StringComparer.Ordinal), ct);

    public Task<IReadOnlyList<Guid>> GetInstrumentIdsInUseAsync(CancellationToken ct = default) =>
        Read<IReadOnlyList<Guid>>(async db => await db.Transactions.Where(t => t.InstrumentId != null).Select(t => t.InstrumentId!.Value).Distinct().ToListAsync(ct), ct);

    public Task<IReadOnlyList<Guid>> GetInstrumentIdsInUseAsync(Guid ownerUserId, CancellationToken ct = default) =>
        Read<IReadOnlyList<Guid>>(async db =>
        {
            var own = db.Transactions.Where(t => t.OwnerUserId == ownerUserId);
            return await own.Where(t => t.InstrumentId != null).Select(t => t.InstrumentId!.Value)
                .Union(own.Where(t => t.RelatedInstrumentId != null).Select(t => t.RelatedInstrumentId!.Value)).ToListAsync(ct);
        }, ct);

    public Task<bool> AnyForInstrumentAsync(Guid instrumentId, CancellationToken ct = default) =>
        Read(db => db.Transactions.AnyAsync(t => t.InstrumentId == instrumentId || t.RelatedInstrumentId == instrumentId, ct), ct);

    public Task<IReadOnlyList<Transaction>> GetByInstrumentAsync(Guid instrumentId, CancellationToken ct = default) =>
        Read<IReadOnlyList<Transaction>>(async db => await db.Transactions.Where(t => t.InstrumentId == instrumentId).ToListAsync(ct), ct);

    public async Task AddAsync(Transaction transaction, CancellationToken ct = default)
    {
        await Write(db => { db.Transactions.Add(transaction); return Task.CompletedTask; }, ct);
        readCache?.MarkMutated();
    }

    public async Task AddRangeAsync(IReadOnlyCollection<Transaction> transactions, CancellationToken ct = default)
    {
        await Write(db => { db.Transactions.AddRange(transactions); return Task.CompletedTask; }, ct);
        readCache?.MarkMutated();
    }

    public async Task UpdateAsync(Transaction transaction, CancellationToken ct = default)
    {
        await Write(db => { db.Transactions.Update(transaction); return Task.CompletedTask; }, ct);
        readCache?.MarkMutated();
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await Write(db => db.Transactions.Where(t => t.Id == id).ExecuteDeleteAsync(ct), ct);
        readCache?.MarkMutated();
    }

    // Jedno SaveChanges = jedna transakcja bazy danych (bez ExecuteDelete, który wykonuje się od razu, poza nią).
    public async Task ApplyChangesAsync(IReadOnlyCollection<Guid> delete, IReadOnlyCollection<Transaction> update, IReadOnlyCollection<Transaction> add,
        CancellationToken ct = default)
    {
        await Write(async db =>
        {
            if (delete.Count > 0)
            {
                var ids = delete.ToList();
                db.Transactions.RemoveRange(await db.Transactions.Where(t => ids.Contains(t.Id)).ToListAsync(ct));
            }

            db.Transactions.UpdateRange(update);
            db.Transactions.AddRange(add);
        }, ct);
        readCache?.MarkMutated();
    }

    public async Task<int> DeleteByImportBatchAsync(Guid importBatchId, CancellationToken ct = default)
    {
        var deleted = await Read(db => db.Transactions.Where(t => t.ImportBatchId == importBatchId).ExecuteDeleteAsync(ct), ct);
        readCache?.MarkMutated();
        return deleted;
    }

    public async Task<int> DeleteByBrokerAccountAsync(Guid brokerAccountId, CancellationToken ct = default)
    {
        var deleted = await Read(db => db.Transactions.Where(t => t.BrokerAccountId == brokerAccountId).ExecuteDeleteAsync(ct), ct);
        readCache?.MarkMutated();
        return deleted;
    }

    public async Task<int> ReassignInstrumentAsync(Guid fromInstrumentId, Guid toInstrumentId, CancellationToken ct = default)
    {
        var moved = 0;
        await Upsert(async db =>
        {
            moved = await db.Transactions.Where(t => t.InstrumentId == fromInstrumentId)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.InstrumentId, toInstrumentId), ct);
            await db.Transactions.Where(t => t.RelatedInstrumentId == fromInstrumentId)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.RelatedInstrumentId, toInstrumentId), ct);
            // Operacje zapamiętane do wycofania importu są zaszyfrowane kluczami właścicieli - zamiast ich podmiany alias, który wycofanie
            // importu zastosuje (wcześniejsze aliasy scalanego waloru wskazują od razu nowy cel).
            await db.InstrumentAliases.Where(a => a.TargetInstrumentId == fromInstrumentId)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.TargetInstrumentId, toInstrumentId), ct);
            if (await db.InstrumentAliases.AsTracking().FirstOrDefaultAsync(a => a.Id == fromInstrumentId, ct) is { } alias)
            {
                alias.TargetInstrumentId = toInstrumentId;
            }
            else
            {
                db.InstrumentAliases.Add(new InstrumentAlias { Id = fromInstrumentId, TargetInstrumentId = toInstrumentId });
            }
        }, ct);
        readCache?.MarkMutated();
        return moved;
    }

    public Task<IReadOnlyDictionary<Guid, Guid>> GetInstrumentAliasesAsync(CancellationToken ct = default) =>
        Read<IReadOnlyDictionary<Guid, Guid>>(async db => await db.InstrumentAliases.ToDictionaryAsync(a => a.Id, a => a.TargetInstrumentId, ct), ct);
}

public sealed class EfInstitutionRepository(IDbContextFactory<FinTeczkaDbContext> f) : EfRepositoryBase(f), IInstitutionRepository
{
    public Task<IReadOnlyList<Institution>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
        Read<IReadOnlyList<Institution>>(async db => await db.Institutions.Where(i => i.OwnerUserId == ownerUserId).ToListAsync(ct), ct);

    public Task UpsertAsync(Institution institution, CancellationToken ct = default) => Upsert(async db =>
    {
        var existing = await db.Institutions.FirstOrDefaultAsync(i => i.Id == institution.Id, ct);
        if (existing is null)
        {
            db.Institutions.Add(institution);
        }
        else
        {
            db.Entry(existing).CurrentValues.SetValues(institution);
        }
    }, ct);

    public Task DeleteAsync(Guid ownerUserId, Guid id, CancellationToken ct = default) =>
        Write(db => db.Institutions.Where(i => i.OwnerUserId == ownerUserId && i.Id == id).ExecuteDeleteAsync(ct), ct);
}

public sealed class EfImportBatchRepository(IDbContextFactory<FinTeczkaDbContext> f) : EfRepositoryBase(f), IImportBatchRepository
{
    public Task<IReadOnlyList<ImportBatch>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
        Read<IReadOnlyList<ImportBatch>>(async db => await db.ImportBatches.Where(b => b.OwnerUserId == ownerUserId).OrderByDescending(b => b.ImportedAtUtc).ToListAsync(ct), ct);
    public Task<ImportBatch?> GetByIdAsync(Guid id, CancellationToken ct = default) => Read(db => db.ImportBatches.FirstOrDefaultAsync(b => b.Id == id, ct), ct);
    public Task AddAsync(ImportBatch batch, CancellationToken ct = default) => Write(db => { db.ImportBatches.Add(batch); return Task.CompletedTask; }, ct);
    public Task DeleteAsync(Guid id, CancellationToken ct = default) => Write(db => db.ImportBatches.Where(b => b.Id == id).ExecuteDeleteAsync(ct), ct);

    public Task DetachBrokerAccountAsync(Guid brokerAccountId, CancellationToken ct = default) =>
        Write(db => DetachBrokerAccountsAsync(db, [brokerAccountId], ct), ct);

    /// <summary>
    /// Paczki rachunków, których już nie ma: z operacjami innych rachunków - na rachunek pierwszej z nich, bez operacji - usunięte.
    /// Kolumny rachunku i paczki są jawne, więc działa też bez kluczy właściciela (porządki przy starcie, <see cref="LegacyDataUpgrade"/>).
    /// </summary>
    internal static async Task DetachBrokerAccountsAsync(FinTeczkaDbContext db, IReadOnlyCollection<Guid> brokerAccountIds, CancellationToken ct)
    {
        foreach (var batchId in await db.ImportBatches.Where(b => brokerAccountIds.Contains(b.BrokerAccountId)).Select(b => b.Id).ToListAsync(ct))
        {
            var other = await db.Transactions.Where(t => t.ImportBatchId == batchId && !brokerAccountIds.Contains(t.BrokerAccountId))
                .Select(t => (Guid?)t.BrokerAccountId).FirstOrDefaultAsync(ct);
            if (other is { } accountId)
            {
                await db.ImportBatches.Where(b => b.Id == batchId).ExecuteUpdateAsync(u => u.SetProperty(b => b.BrokerAccountId, accountId), ct);
            }
            else
            {
                await db.ImportBatches.Where(b => b.Id == batchId).ExecuteDeleteAsync(ct);
            }
        }
    }
}

public sealed class EfInstrumentRepository(IDbContextFactory<FinTeczkaDbContext> f) : EfRepositoryBase(f), IInstrumentRepository
{
    public Task<Instrument?> GetByIdAsync(Guid id, CancellationToken ct = default) => Read(db => db.Instruments.FirstOrDefaultAsync(i => i.Id == id, ct), ct);
    /// <summary>Baza główna (bez użytkownika) albo baza główna i prywatne walory użytkownika - baza główna pierwsza.</summary>
    private static IOrderedQueryable<Instrument> Visible(IQueryable<Instrument> query, Guid? visibleTo) => visibleTo is { } user
        ? query.Where(i => i.OwnerUserId == null || i.OwnerUserId == user).OrderBy(i => i.OwnerUserId == null ? 0 : 1)
        : query.Where(i => i.OwnerUserId == null).OrderBy(i => 0);

    public Task<Instrument?> GetByQuoteSymbolAsync(string quoteSymbol, CancellationToken ct = default) => ByQuoteSymbol(quoteSymbol, null, ct);
    public Task<Instrument?> GetByQuoteSymbolAsync(string quoteSymbol, Guid visibleTo, CancellationToken ct = default) => ByQuoteSymbol(quoteSymbol, visibleTo, ct);

    private Task<Instrument?> ByQuoteSymbol(string quoteSymbol, Guid? visibleTo, CancellationToken ct)
    {
        var s = quoteSymbol.Trim().ToUpperInvariant();
        return Read(db => Visible(db.Instruments.Where(i => i.QuoteSymbol == s), visibleTo).FirstOrDefaultAsync(ct), ct);
    }

    public Task<Instrument?> GetBySymbolAsync(string symbol, string? exchange, CancellationToken ct = default) => BySymbol(symbol, exchange, null, ct);
    public Task<Instrument?> GetBySymbolAsync(string symbol, string? exchange, Guid visibleTo, CancellationToken ct = default) => BySymbol(symbol, exchange, visibleTo, ct);

    private Task<Instrument?> BySymbol(string symbol, string? exchange, Guid? visibleTo, CancellationToken ct)
    {
        var s = symbol.Trim().ToUpperInvariant();
        var ex = exchange?.Trim().ToUpperInvariant();
        return Read(db => Visible(db.Instruments.Where(i => i.Symbol == s && (ex == null || i.Exchange == ex)), visibleTo).ThenBy(i => i.CreatedAtUtc).FirstOrDefaultAsync(ct), ct);
    }

    public Task<Instrument?> GetBySymbolOfTypeAsync(string symbol, IReadOnlyCollection<InstrumentType> types, CancellationToken ct = default) =>
        BySymbolOfType(symbol, types, null, ct);
    public Task<Instrument?> GetBySymbolOfTypeAsync(string symbol, IReadOnlyCollection<InstrumentType> types, Guid visibleTo, CancellationToken ct = default) =>
        BySymbolOfType(symbol, types, visibleTo, ct);

    private Task<Instrument?> BySymbolOfType(string symbol, IReadOnlyCollection<InstrumentType> types, Guid? visibleTo, CancellationToken ct)
    {
        var s = symbol.Trim().ToUpperInvariant();
        var list = types.ToList();
        return Read(db => Visible(db.Instruments.Where(i => i.Symbol == s && list.Contains(i.Type)), visibleTo).ThenBy(i => i.CreatedAtUtc).FirstOrDefaultAsync(ct), ct);
    }

    public Task<Instrument?> GetByIsinAsync(string isin, CancellationToken ct = default) => ByIsin(isin, null, ct);
    public Task<Instrument?> GetByIsinAsync(string isin, Guid visibleTo, CancellationToken ct = default) => ByIsin(isin, visibleTo, ct);

    public Task<IReadOnlyList<Instrument>> GetAllByIsinAsync(string isin, Guid visibleTo, CancellationToken ct = default)
    {
        var s = isin.Trim().ToUpperInvariant();
        return Read<IReadOnlyList<Instrument>>(async db => await Visible(db.Instruments.Where(i => i.Isin == s), visibleTo).ThenBy(i => i.CreatedAtUtc).ToListAsync(ct), ct);
    }

    private Task<Instrument?> ByIsin(string isin, Guid? visibleTo, CancellationToken ct)
    {
        var s = isin.Trim().ToUpperInvariant();
        return Read(db => Visible(db.Instruments.Where(i => i.Isin == s), visibleTo).FirstOrDefaultAsync(ct), ct);
    }

    public Task<IReadOnlyList<Instrument>> GetAllAsync(CancellationToken ct = default) =>
        Read<IReadOnlyList<Instrument>>(async db => await db.Instruments.OrderBy(i => i.Symbol).ToListAsync(ct), ct);
    public Task<IReadOnlyList<Instrument>> GetByIdsAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default) =>
        Read<IReadOnlyList<Instrument>>(async db => await db.Instruments.Where(i => ids.Contains(i.Id)).ToListAsync(ct), ct);
    public Task<IReadOnlyList<Instrument>> GetWatchedAsync(CancellationToken ct = default) =>
        Read<IReadOnlyList<Instrument>>(async db => await db.Instruments.Where(i => i.IsWatched).OrderBy(i => i.WatchOrder).ThenBy(i => i.Symbol).ToListAsync(ct), ct);

    public Task<IReadOnlyList<Instrument>> SearchAsync(string text, int maxResults, CancellationToken ct = default) => Search(text, maxResults, null, ct);
    public Task<IReadOnlyList<Instrument>> SearchAsync(string text, int maxResults, Guid visibleTo, CancellationToken ct = default) => Search(text, maxResults, visibleTo, ct);

    private Task<IReadOnlyList<Instrument>> Search(string text, int maxResults, Guid? visibleTo, CancellationToken ct)
    {
        var t = (text ?? string.Empty).Trim().ToUpperInvariant();
        // Filtr po stronie aplikacji: upper() w SQLite zmienia wielkość wyłącznie liter ASCII, więc zapytanie
        // "MIEDŹ" nie pasowało do nazwy "Miedź" (katalog instrumentów jest niewielki).
        return Read<IReadOnlyList<Instrument>>(async db => (await db.Instruments.Where(i => i.OwnerUserId == null || i.OwnerUserId == visibleTo).OrderBy(i => i.Symbol).ToListAsync(ct))
            .Where(i => t.Length == 0 || i.Symbol.ToUpperInvariant().Contains(t, StringComparison.Ordinal)
                        || i.Name.ToUpperInvariant().Contains(t, StringComparison.Ordinal)
                        || (i.Isin != null && i.Isin.Contains(t, StringComparison.Ordinal)))
            .Take(maxResults).ToList(), ct);
    }

    public Task AddAsync(Instrument instrument, CancellationToken ct = default) => Write(db => { db.Instruments.Add(instrument); return Task.CompletedTask; }, ct);
    public Task UpdateAsync(Instrument instrument, CancellationToken ct = default) => Write(db => { db.Instruments.Update(instrument); return Task.CompletedTask; }, ct);
    public Task UpdateRangeAsync(IReadOnlyCollection<Instrument> instruments, CancellationToken ct = default) =>
        Write(db => { db.Instruments.UpdateRange(instruments); return Task.CompletedTask; }, ct);

    public Task PatchAsync(IReadOnlyDictionary<Guid, Action<Instrument>> changes, CancellationToken ct = default) => Write(async db =>
    {
        var ids = changes.Keys.ToList();
        foreach (var entity in await db.Instruments.AsTracking().Where(i => ids.Contains(i.Id)).ToListAsync(ct))
        {
            changes[entity.Id](entity); // śledzone - zapisane zostaną tylko zmienione kolumny
        }
    }, ct);
    public Task DeleteAsync(Guid id, CancellationToken ct = default) => Write(db => db.Instruments.Where(i => i.Id == id).ExecuteDeleteAsync(ct), ct);
}

public sealed class EfPriceHistoryRepository(IDbContextFactory<FinTeczkaDbContext> f) : EfRepositoryBase(f), IPriceHistoryRepository
{
    public Task<IReadOnlyList<PricePoint>> GetAsync(Guid instrumentId, DateOnly? from = null, DateOnly? to = null, CancellationToken ct = default) =>
        Read<IReadOnlyList<PricePoint>>(async db => await db.Prices
            .Where(p => p.InstrumentId == instrumentId && (from == null || p.Date >= from) && (to == null || p.Date <= to))
            .OrderBy(p => p.Date).ToListAsync(ct), ct);

    public Task<IReadOnlyDictionary<Guid, IReadOnlyList<PricePoint>>> GetForInstrumentsAsync(IReadOnlyCollection<Guid> instrumentIds, DateOnly? from = null,
        CancellationToken ct = default) =>
        Read<IReadOnlyDictionary<Guid, IReadOnlyList<PricePoint>>>(async db =>
        {
            var list = await db.Prices.Where(p => instrumentIds.Contains(p.InstrumentId) && (from == null || p.Date >= from)).ToListAsync(ct);
            return list.GroupBy(p => p.InstrumentId).ToDictionary(g => g.Key, g => (IReadOnlyList<PricePoint>)g.OrderBy(p => p.Date).ToList());
        }, ct);

    public Task<DateOnly?> GetLastDateAsync(Guid instrumentId, CancellationToken ct = default) =>
        Read(db => db.Prices.Where(p => p.InstrumentId == instrumentId).MaxAsync(p => (DateOnly?)p.Date, ct), ct);

    public Task UpsertAsync(IReadOnlyCollection<PricePoint> points, CancellationToken ct = default) => Upsert(async db =>
    {
        foreach (var group in points.GroupBy(p => p.InstrumentId))
        {
            var min = group.Min(p => p.Date);
            var max = group.Max(p => p.Date);
            var existing = await db.Prices.Where(p => p.InstrumentId == group.Key && p.Date >= min && p.Date <= max)
                .ToDictionaryAsync(p => p.Date, ct);
            foreach (var point in group.GroupBy(p => p.Date).Select(g => g.Last()))
            {
                if (existing.TryGetValue(point.Date, out var current) && current.Origin != point.Origin)
                {
                    // Inne pochodzenie: cały dzień z nowego źródła - bez pól starego, które zostałyby pod cudzym pochodzeniem.
                    (current.Close, current.Origin, current.Open, current.High, current.Low, current.Volume) =
                        (point.Close, point.Origin, point.Open, point.High, point.Low, point.Volume);
                }
                else if (current is not null)
                {
                    current.Close = point.Close;
                    current.Open = point.Open ?? current.Open;
                    current.High = point.High ?? current.High;
                    current.Low = point.Low ?? current.Low;
                    current.Volume = point.Volume ?? current.Volume;
                }
                else
                {
                    db.Prices.Add(point);
                }
            }
        }
    }, ct);

    public Task DeleteForInstrumentAsync(Guid instrumentId, CancellationToken ct = default) =>
        Write(db => db.Prices.Where(p => p.InstrumentId == instrumentId).ExecuteDeleteAsync(ct), ct);
}

public sealed class EfFxRateRepository(IDbContextFactory<FinTeczkaDbContext> f, FxDownloadState? fxState = null) : EfRepositoryBase(f), IFxRateRepository
{
    public Task<IReadOnlyList<FxRate>> GetAsync(IReadOnlyCollection<string> currencies, DateOnly from, DateOnly to, CancellationToken ct = default) =>
        Read<IReadOnlyList<FxRate>>(async db => await db.FxRates.Where(r => currencies.Contains(r.Currency) && r.Date >= from && r.Date <= to).ToListAsync(ct), ct);

    public Task<IReadOnlyList<FxRate>> GetLatestAsync(CancellationToken ct = default) =>
        Read<IReadOnlyList<FxRate>>(async db =>
        {
            var latest = await db.FxRates.GroupBy(r => r.Currency).Select(g => new { Currency = g.Key, Date = g.Max(r => r.Date) }).ToListAsync(ct);
            var result = new List<FxRate>();
            foreach (var l in latest)
            {
                var rate = await db.FxRates.FirstOrDefaultAsync(r => r.Currency == l.Currency && r.Date == l.Date, ct);
                if (rate is not null)
                {
                    result.Add(rate);
                }
            }

            return result;
        }, ct);

    public Task<(DateOnly First, DateOnly Last)?> GetRangeAsync(string currency, CancellationToken ct = default) =>
        Read<(DateOnly, DateOnly)?>(async db =>
        {
            var q = db.FxRates.Where(r => r.Currency == currency);
            if (!await q.AnyAsync(ct))
            {
                return null;
            }

            return (await q.MinAsync(r => r.Date, ct), await q.MaxAsync(r => r.Date, ct));
        }, ct);

    public async Task UpsertAsync(IReadOnlyCollection<FxRate> rates, CancellationToken ct = default)
    {
        await Upsert(async db =>
        {
            foreach (var group in rates.GroupBy(r => r.Currency))
            {
                var min = group.Min(r => r.Date);
                var max = group.Max(r => r.Date);
                var existing = await db.FxRates.Where(r => r.Currency == group.Key && r.Date >= min && r.Date <= max).ToDictionaryAsync(r => r.Date, ct);
                foreach (var rate in group.GroupBy(r => r.Date).Select(g => g.Last()))
                {
                    if (existing.TryGetValue(rate.Date, out var current))
                    {
                        current.Rate = rate.Rate;
                        current.TableNumber = rate.TableNumber;
                    }
                    else
                    {
                        db.FxRates.Add(rate);
                    }
                }
            }
        }, ct);
        fxState?.MarkRatesChanged();
    }
}

public sealed class EfInflationRepository(IDbContextFactory<FinTeczkaDbContext> f) : EfRepositoryBase(f), IInflationRepository
{
    public Task<IReadOnlyList<InflationRate>> GetAllAsync(CancellationToken ct = default) =>
        Read<IReadOnlyList<InflationRate>>(async db => await db.Inflation.ToListAsync(ct), ct);

    public Task UpsertAsync(IReadOnlyCollection<InflationRate> rates, CancellationToken ct = default) => Upsert(async db =>
    {
        var existing = await db.Inflation.ToDictionaryAsync(r => (r.Year, r.Month), ct);
        foreach (var r in rates)
        {
            if (existing.TryGetValue((r.Year, r.Month), out var current))
            {
                current.CpiIndex = r.CpiIndex;
                current.MonthIndex = r.MonthIndex ?? current.MonthIndex;
            }
            else
            {
                db.Inflation.Add(r);
                existing[(r.Year, r.Month)] = r;
            }
        }
    }, ct);
}

public sealed class EfBondSeriesRepository(IDbContextFactory<FinTeczkaDbContext> f) : EfRepositoryBase(f), IBondSeriesRepository
{
    public Task<IReadOnlyList<TreasuryBondSeries>> GetAllAsync(CancellationToken ct = default) =>
        Read<IReadOnlyList<TreasuryBondSeries>>(async db => await db.BondSeries.OrderBy(s => s.Series).ToListAsync(ct), ct);
    public Task<TreasuryBondSeries?> GetBySeriesAsync(string series, CancellationToken ct = default)
    {
        var s = series.Trim().ToUpperInvariant();
        return Read(db => db.BondSeries.FirstOrDefaultAsync(x => x.Series == s, ct), ct);
    }

    public Task UpsertAsync(TreasuryBondSeries series, CancellationToken ct = default) => Upsert(async db =>
    {
        var existing = await db.BondSeries.FirstOrDefaultAsync(x => x.Id == series.Id || x.Series == series.Series, ct);
        if (existing is null)
        {
            db.BondSeries.Add(series);
        }
        else
        {
            series.Id = existing.Id;
            db.Entry(existing).CurrentValues.SetValues(series);
        }
    }, ct);

    public Task DeleteAsync(Guid id, CancellationToken ct = default) => Write(db => db.BondSeries.Where(s => s.Id == id).ExecuteDeleteAsync(ct), ct);
}

public sealed class EfLogoRepository(IDbContextFactory<FinTeczkaDbContext> f) : EfRepositoryBase(f), ILogoRepository
{
    public Task<InstrumentLogo?> GetAsync(Guid instrumentId, CancellationToken ct = default) =>
        Read(db => db.Logos.FirstOrDefaultAsync(l => l.InstrumentId == instrumentId, ct), ct);

    public Task<string?> GetSourceAsync(Guid instrumentId, CancellationToken ct = default) =>
        Read(db => db.Logos.Where(l => l.InstrumentId == instrumentId).Select(l => (string?)l.Source).FirstOrDefaultAsync(ct), ct);

    public Task<IReadOnlyDictionary<Guid, string>> GetSourcesAsync(CancellationToken ct = default) =>
        Read<IReadOnlyDictionary<Guid, string>>(async db => await db.Logos.ToDictionaryAsync(l => l.InstrumentId, l => l.Source, ct), ct);

    public Task SaveAsync(InstrumentLogo logo, CancellationToken ct = default) => Upsert(async db =>
    {
        var existing = await db.Logos.FirstOrDefaultAsync(l => l.InstrumentId == logo.InstrumentId, ct);
        if (existing is null)
        {
            db.Logos.Add(logo);
        }
        else
        {
            db.Entry(existing).CurrentValues.SetValues(logo);
        }
    }, ct);

    public Task DeleteAsync(Guid instrumentId, CancellationToken ct = default) =>
        Write(db => db.Logos.Where(l => l.InstrumentId == instrumentId).ExecuteDeleteAsync(ct), ct);
}

public sealed class EfRedFolderRepository(IDbContextFactory<FinTeczkaDbContext> f) : EfRepositoryBase(f), IRedFolderRepository
{
    public Task<IReadOnlyList<RedFolderEntry>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
        Read<IReadOnlyList<RedFolderEntry>>(async db => await db.RedFolder.Where(e => e.OwnerUserId == ownerUserId).ToListAsync(ct), ct);
    public Task<RedFolderEntry?> GetByIdAsync(Guid id, CancellationToken ct = default) => Read(db => db.RedFolder.FirstOrDefaultAsync(e => e.Id == id, ct), ct);
    public Task AddAsync(RedFolderEntry entry, CancellationToken ct = default) => Write(db => { db.RedFolder.Add(entry); return Task.CompletedTask; }, ct);
    public Task UpdateAsync(RedFolderEntry entry, CancellationToken ct = default) => Write(db => { db.RedFolder.Update(entry); return Task.CompletedTask; }, ct);
    public Task DeleteAsync(Guid id, CancellationToken ct = default) => Write(db => db.RedFolder.Where(e => e.Id == id).ExecuteDeleteAsync(ct), ct);
}

public sealed class EfTaxLossRepository(IDbContextFactory<FinTeczkaDbContext> f) : EfRepositoryBase(f), ITaxLossRepository
{
    public Task<IReadOnlyList<TaxLoss>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
        Read<IReadOnlyList<TaxLoss>>(async db => await db.TaxLosses.Where(l => l.OwnerUserId == ownerUserId).OrderBy(l => l.Year).ToListAsync(ct), ct);
    public Task AddAsync(TaxLoss loss, CancellationToken ct = default) => Write(db => { db.TaxLosses.Add(loss); return Task.CompletedTask; }, ct);
    public Task UpdateAsync(TaxLoss loss, CancellationToken ct = default) => Write(db => { db.TaxLosses.Update(loss); return Task.CompletedTask; }, ct);
    public Task DeleteAsync(Guid id, CancellationToken ct = default) => Write(db => db.TaxLosses.Where(l => l.Id == id).ExecuteDeleteAsync(ct), ct);
}

public sealed class EfTaxTreatyRateRepository(IDbContextFactory<FinTeczkaDbContext> f) : EfRepositoryBase(f), ITaxTreatyRateRepository
{
    public Task<IReadOnlyList<TaxTreatyRate>> GetAllAsync(CancellationToken ct = default) =>
        Read<IReadOnlyList<TaxTreatyRate>>(async db => await db.TaxTreatyRates.OrderBy(r => r.CountryCode).ToListAsync(ct), ct);

    public Task UpsertAsync(TaxTreatyRate rate, CancellationToken ct = default) => Upsert(async db =>
    {
        var existing = await db.TaxTreatyRates.FirstOrDefaultAsync(r => r.CountryCode == rate.CountryCode, ct);
        if (existing is null)
        {
            db.TaxTreatyRates.Add(rate);
        }
        else
        {
            rate.Id = existing.Id;
            db.Entry(existing).CurrentValues.SetValues(rate);
        }
    }, ct);

    public Task DeleteAsync(string countryCode, CancellationToken ct = default) =>
        Write(db => db.TaxTreatyRates.Where(r => r.CountryCode == countryCode).ExecuteDeleteAsync(ct), ct);
}

public sealed class EfInstrumentOverrideRepository(IDbContextFactory<FinTeczkaDbContext> f) : EfRepositoryBase(f), IInstrumentOverrideRepository
{
    public Task<IReadOnlyList<InstrumentOverride>> GetForUserAsync(Guid userId, CancellationToken ct = default) =>
        Read<IReadOnlyList<InstrumentOverride>>(async db => await db.InstrumentOverrides.Where(o => o.UserId == userId).ToListAsync(ct), ct);

    public Task<InstrumentOverride?> GetAsync(Guid userId, Guid instrumentId, CancellationToken ct = default) =>
        Read(db => db.InstrumentOverrides.FirstOrDefaultAsync(o => o.UserId == userId && o.InstrumentId == instrumentId, ct), ct);

    public Task UpsertAsync(InstrumentOverride item, CancellationToken ct = default) => Upsert(async db =>
    {
        var existing = await db.InstrumentOverrides.FirstOrDefaultAsync(o => o.UserId == item.UserId && o.InstrumentId == item.InstrumentId, ct);
        if (existing is null)
        {
            db.InstrumentOverrides.Add(item);
        }
        else
        {
            item.Id = existing.Id;
            db.Entry(existing).CurrentValues.SetValues(item);
        }
    }, ct);

    public Task DeleteAsync(Guid userId, Guid instrumentId, CancellationToken ct = default) =>
        Write(db => db.InstrumentOverrides.Where(o => o.UserId == userId && o.InstrumentId == instrumentId).ExecuteDeleteAsync(ct), ct);

    public Task<IReadOnlyList<Guid>> GetQuoteInstrumentIdsAsync(CancellationToken ct = default) =>
        Read<IReadOnlyList<Guid>>(async db => await db.InstrumentOverrides.Where(o => o.QuoteInstrumentId != null).Select(o => o.QuoteInstrumentId!.Value).Distinct().ToListAsync(ct), ct);

    public Task DeleteForInstrumentAsync(Guid instrumentId, CancellationToken ct = default) => Write(async db =>
    {
        await db.InstrumentOverrides.Where(o => o.InstrumentId == instrumentId).ExecuteDeleteAsync(ct);
        foreach (var o in await db.InstrumentOverrides.AsTracking().Where(o => o.QuoteInstrumentId == instrumentId).ToListAsync(ct))
        {
            o.QuoteInstrumentId = null; // źródło notowań zniknęło - kursy znów z bazy głównej
        }
    }, ct);

    public Task ReassignInstrumentAsync(Guid fromInstrumentId, Guid toInstrumentId, CancellationToken ct = default) => Upsert(async db =>
    {
        var withTarget = (await db.InstrumentOverrides.Where(o => o.InstrumentId == toInstrumentId).Select(o => o.UserId).ToListAsync(ct)).ToHashSet();
        foreach (var o in await db.InstrumentOverrides.AsTracking().Where(o => o.InstrumentId == fromInstrumentId).ToListAsync(ct))
        {
            if (withTarget.Contains(o.UserId))
            {
                db.InstrumentOverrides.Remove(o);
            }
            else
            {
                o.InstrumentId = toInstrumentId;
            }
        }

        foreach (var o in await db.InstrumentOverrides.AsTracking().Where(o => o.QuoteInstrumentId == fromInstrumentId).ToListAsync(ct))
        {
            o.QuoteInstrumentId = o.InstrumentId == toInstrumentId ? null : toInstrumentId;
        }
    }, ct);
}

public sealed class EfBankRepository(IDbContextFactory<FinTeczkaDbContext> f) : EfRepositoryBase(f), IBankRepository
{
    // Nazwy, numery, opisy, kwoty i odciski operacji są w zaszyfrowanych pakietach (kolumny mają wartości neutralne) - sortowanie po nazwie
    // i zbiór odcisków powstają w pamięci, po odszyfrowaniu (porządek porządkowy jak domyślne porównanie BINARY w SQLite).
    public Task<IReadOnlyList<BankAccount>> GetAccountsAsync(Guid ownerUserId, CancellationToken ct = default) =>
        Read<IReadOnlyList<BankAccount>>(async db => (await db.BankAccounts.Where(a => a.OwnerUserId == ownerUserId).ToListAsync(ct))
            .OrderBy(a => a.Name, StringComparer.Ordinal).ToList(), ct);

    public Task<BankAccount?> GetAccountAsync(Guid id, CancellationToken ct = default) => Read(db => db.BankAccounts.FirstOrDefaultAsync(a => a.Id == id, ct), ct);

    public Task UpsertAccountAsync(BankAccount account, CancellationToken ct = default) => Upsert(async db =>
    {
        var existing = await db.BankAccounts.FirstOrDefaultAsync(a => a.Id == account.Id, ct);
        if (existing is null)
        {
            db.BankAccounts.Add(account);
        }
        else
        {
            db.Entry(existing).CurrentValues.SetValues(account);
        }
    }, ct);

    public Task DeleteAccountAsync(Guid id, CancellationToken ct = default) => Write(async db =>
    {
        await db.BankTransactions.Where(t => t.BankAccountId == id).ExecuteDeleteAsync(ct);
        await db.BankAccounts.Where(a => a.Id == id).ExecuteDeleteAsync(ct);
    }, ct);

    public Task<IReadOnlyList<BankTransaction>> GetTransactionsAsync(Guid ownerUserId, CancellationToken ct = default) =>
        Read<IReadOnlyList<BankTransaction>>(async db => await db.BankTransactions.Where(t => t.OwnerUserId == ownerUserId)
            .OrderByDescending(t => t.Date).ThenBy(t => t.ImportedAtUtc).ToListAsync(ct), ct);

    public Task<IReadOnlySet<string>> GetExternalIdsAsync(Guid bankAccountId, CancellationToken ct = default) =>
        Read<IReadOnlySet<string>>(async db => (await db.BankTransactions.Where(t => t.BankAccountId == bankAccountId).ToListAsync(ct))
            .Select(t => t.ExternalId).ToHashSet(), ct);

    public Task AddTransactionsAsync(IReadOnlyCollection<BankTransaction> transactions, CancellationToken ct = default) =>
        Write(db => { db.BankTransactions.AddRange(transactions); return Task.CompletedTask; }, ct);

    public Task UpsertTransactionAsync(BankTransaction transaction, CancellationToken ct = default) => Upsert(async db =>
    {
        var existing = await db.BankTransactions.FirstOrDefaultAsync(t => t.Id == transaction.Id, ct);
        if (existing is null)
        {
            db.BankTransactions.Add(transaction);
        }
        else
        {
            db.Entry(existing).CurrentValues.SetValues(transaction);
        }
    }, ct);

    public Task UpdateKindsAsync(IReadOnlyDictionary<Guid, (BankTransactionKind Kind, bool SetByUser)> changes, CancellationToken ct = default) => Write(async db =>
    {
        var ids = changes.Keys.ToList();
        foreach (var t in await db.BankTransactions.AsTracking().Where(t => ids.Contains(t.Id)).ToListAsync(ct))
        {
            (t.Kind, t.KindSetByUser) = changes[t.Id];
        }
    }, ct);

    public Task<bool> DeleteTransactionAsync(Guid ownerUserId, Guid transactionId, CancellationToken ct = default) =>
        Read(async db => await db.BankTransactions.Where(t => t.OwnerUserId == ownerUserId && t.Id == transactionId).ExecuteDeleteAsync(ct) > 0, ct);

    public Task UpdateDetailsAsync(Guid transactionId, decimal? coveredAmount, string? note, CancellationToken ct = default) => Write(async db =>
    {
        foreach (var t in await db.BankTransactions.AsTracking().Where(t => t.Id == transactionId).ToListAsync(ct))
        {
            (t.CoveredAmount, t.Note) = (coveredAmount, note);
        }
    }, ct);

    public Task UpdateRefundsAsync(IReadOnlyDictionary<Guid, (Guid? RefundOfId, decimal? RefundedAmount)> changes, CancellationToken ct = default) => Write(async db =>
    {
        var ids = changes.Keys.ToList();
        foreach (var t in await db.BankTransactions.AsTracking().Where(t => ids.Contains(t.Id)).ToListAsync(ct))
        {
            (t.RefundOfId, t.RefundedAmount) = changes[t.Id];
        }
    }, ct);

    public Task<int> DeleteBatchAsync(Guid ownerUserId, Guid batchId, CancellationToken ct = default) => Read(async db =>
    {
        var removed = await db.BankTransactions.Where(t => t.OwnerUserId == ownerUserId && t.ImportBatchId == batchId).ExecuteDeleteAsync(ct);
        await db.BankImportBatches.Where(b => b.OwnerUserId == ownerUserId && b.Id == batchId).ExecuteDeleteAsync(ct);
        return removed;
    }, ct);

    public Task<IReadOnlyList<BankImportBatch>> GetBatchesAsync(Guid ownerUserId, CancellationToken ct = default) =>
        Read<IReadOnlyList<BankImportBatch>>(async db => await db.BankImportBatches.Where(b => b.OwnerUserId == ownerUserId)
            .OrderByDescending(b => b.ImportedAtUtc).ToListAsync(ct), ct);

    public Task AddBatchAsync(BankImportBatch batch, CancellationToken ct = default) =>
        Write(db => { db.BankImportBatches.Add(batch); return Task.CompletedTask; }, ct);

    public Task<IReadOnlyList<BankRule>> GetRulesAsync(Guid ownerUserId, CancellationToken ct = default) =>
        Read<IReadOnlyList<BankRule>>(async db => await db.BankRules.Where(r => r.OwnerUserId == ownerUserId).OrderByDescending(r => r.CreatedAtUtc).ToListAsync(ct), ct);

    public Task UpsertRuleAsync(BankRule rule, CancellationToken ct = default) => Upsert(async db =>
    {
        var existing = await db.BankRules.FirstOrDefaultAsync(r => r.Id == rule.Id, ct);
        if (existing is null)
        {
            db.BankRules.Add(rule);
        }
        else
        {
            db.Entry(existing).CurrentValues.SetValues(rule);
        }
    }, ct);

    public Task DeleteRuleAsync(Guid ownerUserId, Guid ruleId, CancellationToken ct = default) =>
        Write(db => db.BankRules.Where(r => r.OwnerUserId == ownerUserId && r.Id == ruleId).ExecuteDeleteAsync(ct), ct);

    public Task UpdateCategoriesAsync(IReadOnlyDictionary<Guid, (string? Key, bool SetByUser)> changes, CancellationToken ct = default) => Write(async db =>
    {
        var ids = changes.Keys.ToList();
        foreach (var t in await db.BankTransactions.AsTracking().Where(t => ids.Contains(t.Id)).ToListAsync(ct))
        {
            (t.CategoryKey, t.CategorySetByUser) = changes[t.Id];
        }
    }, ct);

    public Task<IReadOnlyList<BankCategory>> GetCategoriesAsync(Guid ownerUserId, CancellationToken ct = default) =>
        Read<IReadOnlyList<BankCategory>>(async db => (await db.BankCategories.Where(c => c.OwnerUserId == ownerUserId).ToListAsync(ct))
            .OrderBy(c => c.Name, StringComparer.Ordinal).ToList(), ct);

    public Task UpsertCategoryAsync(BankCategory category, CancellationToken ct = default) => Upsert(async db =>
    {
        var existing = await db.BankCategories.FirstOrDefaultAsync(c => c.Id == category.Id, ct);
        if (existing is null)
        {
            db.BankCategories.Add(category);
        }
        else
        {
            db.Entry(existing).CurrentValues.SetValues(category);
        }
    }, ct);

    public Task DeleteCategoryAsync(Guid ownerUserId, Guid categoryId, CancellationToken ct = default) =>
        Write(db => db.BankCategories.Where(c => c.OwnerUserId == ownerUserId && c.Id == categoryId).ExecuteDeleteAsync(ct), ct);

    public Task<IReadOnlyList<BankCategoryRule>> GetCategoryRulesAsync(Guid ownerUserId, CancellationToken ct = default) =>
        Read<IReadOnlyList<BankCategoryRule>>(async db => await db.BankCategoryRules.Where(r => r.OwnerUserId == ownerUserId)
            .OrderByDescending(r => r.CreatedAtUtc).ToListAsync(ct), ct);

    public Task UpsertCategoryRuleAsync(BankCategoryRule rule, CancellationToken ct = default) => Upsert(async db =>
    {
        var existing = await db.BankCategoryRules.FirstOrDefaultAsync(r => r.Id == rule.Id, ct);
        if (existing is null)
        {
            db.BankCategoryRules.Add(rule);
        }
        else
        {
            db.Entry(existing).CurrentValues.SetValues(rule);
        }
    }, ct);

    public Task DeleteCategoryRuleAsync(Guid ownerUserId, Guid ruleId, CancellationToken ct = default) =>
        Write(db => db.BankCategoryRules.Where(r => r.OwnerUserId == ownerUserId && r.Id == ruleId).ExecuteDeleteAsync(ct), ct);
}

public sealed class EfValuationRepository(IDbContextFactory<FinTeczkaDbContext> f) : EfRepositoryBase(f), IValuationRepository
{
    public Task<InstrumentFundamentals?> GetFundamentalsAsync(Guid instrumentId, CancellationToken ct = default) =>
        Read(db => db.Fundamentals.FirstOrDefaultAsync(x => x.InstrumentId == instrumentId, ct), ct);

    public Task UpsertFundamentalsAsync(InstrumentFundamentals fundamentals, CancellationToken ct = default) => Upsert(async db =>
    {
        var existing = await db.Fundamentals.FirstOrDefaultAsync(x => x.InstrumentId == fundamentals.InstrumentId, ct);
        if (existing is null)
        {
            db.Fundamentals.Add(fundamentals);
        }
        else
        {
            fundamentals.Id = existing.Id;
            db.Entry(existing).CurrentValues.SetValues(fundamentals);
        }
    }, ct);

    public Task<TargetPriceAssumption?> GetAssumptionAsync(Guid userId, Guid instrumentId, CancellationToken ct = default) =>
        Read(db => db.TargetPriceAssumptions.FirstOrDefaultAsync(x => x.UserId == userId && x.InstrumentId == instrumentId, ct), ct);

    public Task UpsertAssumptionAsync(TargetPriceAssumption assumption, CancellationToken ct = default) => Upsert(async db =>
    {
        var existing = await db.TargetPriceAssumptions.FirstOrDefaultAsync(x => x.UserId == assumption.UserId && x.InstrumentId == assumption.InstrumentId, ct);
        if (existing is null)
        {
            db.TargetPriceAssumptions.Add(assumption);
        }
        else
        {
            assumption.Id = existing.Id;
            db.Entry(existing).CurrentValues.SetValues(assumption);
        }
    }, ct);

    public Task DeleteAssumptionAsync(Guid userId, Guid instrumentId, CancellationToken ct = default) =>
        Write(db => db.TargetPriceAssumptions.Where(x => x.UserId == userId && x.InstrumentId == instrumentId).ExecuteDeleteAsync(ct), ct);

    public Task DeleteForInstrumentAsync(Guid instrumentId, CancellationToken ct = default) => Write(async db =>
    {
        await db.TargetPriceAssumptions.Where(x => x.InstrumentId == instrumentId).ExecuteDeleteAsync(ct);
        await db.Fundamentals.Where(x => x.InstrumentId == instrumentId).ExecuteDeleteAsync(ct);
    }, ct);

    public Task ReassignInstrumentAsync(Guid fromInstrumentId, Guid toInstrumentId, CancellationToken ct = default) => Upsert(async db =>
    {
        var withTarget = (await db.TargetPriceAssumptions.Where(x => x.InstrumentId == toInstrumentId).Select(x => x.UserId).ToListAsync(ct)).ToHashSet();
        foreach (var item in await db.TargetPriceAssumptions.AsTracking().Where(x => x.InstrumentId == fromInstrumentId).ToListAsync(ct))
        {
            if (withTarget.Contains(item.UserId))
            {
                db.TargetPriceAssumptions.Remove(item);
            }
            else
            {
                item.InstrumentId = toInstrumentId;
            }
        }

        db.Fundamentals.RemoveRange(await db.Fundamentals.AsTracking().Where(x => x.InstrumentId == fromInstrumentId).ToListAsync(ct));
    }, ct);
}

public sealed class EfSettingsRepository(IDbContextFactory<FinTeczkaDbContext> f) : EfRepositoryBase(f), ISettingsRepository
{
    public Task<string?> GetAsync(string key, CancellationToken ct = default) =>
        Read(db => db.Settings.Where(s => s.Key == key).Select(s => s.Value).FirstOrDefaultAsync(ct), ct);

    public Task<IReadOnlyDictionary<string, string>> GetAllAsync(CancellationToken ct = default) =>
        Read<IReadOnlyDictionary<string, string>>(async db => await db.Settings.ToDictionaryAsync(s => s.Key, s => s.Value, ct), ct);

    public Task SetAsync(string key, string value, CancellationToken ct = default) => Upsert(async db =>
    {
        var existing = await db.Settings.FirstOrDefaultAsync(s => s.Key == key, ct);
        if (existing is null)
        {
            db.Settings.Add(new AppSetting { Key = key, Value = value, UpdatedAtUtc = DateTime.UtcNow });
        }
        else
        {
            existing.Value = value;
            existing.UpdatedAtUtc = DateTime.UtcNow;
        }
    }, ct);

    // Cały wiersz, nie sama kolumna Value - wartość jest w zaszyfrowanym pakiecie, który otwiera się przy materializacji encji.
    public Task<string?> GetForUserAsync(Guid userId, string key, CancellationToken ct = default) => Read(async db =>
        await db.UserSettings.FirstOrDefaultAsync(s => s.OwnerUserId == userId && s.Key == key, ct) is { Value.Length: > 0 } setting ? setting.Value : null, ct);

    public Task SetForUserAsync(Guid userId, string key, string value, CancellationToken ct = default) => Upsert(async db =>
    {
        var existing = await db.UserSettings.FirstOrDefaultAsync(s => s.OwnerUserId == userId && s.Key == key, ct);
        if (existing is null)
        {
            db.UserSettings.Add(new UserSetting { OwnerUserId = userId, Key = key, Value = value, UpdatedAtUtc = DateTime.UtcNow });
        }
        else
        {
            existing.Value = value;
            existing.UpdatedAtUtc = DateTime.UtcNow;
        }
    }, ct);
}

/// <summary>Migracje schematu i tryb WAL (lepsza współbieżność odczytów z zapisem w tle).</summary>
public sealed class EfDataStoreInitializer(IDbContextFactory<FinTeczkaDbContext> factory) : IDataStoreInitializer
{
    private const string BeforeForeignKeysMigration = "20261115151612_InstrumentLogoInLogosTable";
    private const string ForeignKeysMigration = "_InstrumentsDataServiceAndForeignKeys";

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        if (db.Database.IsSqlite())
        {
            var path = db.Database.GetDbConnection().DataSource;
            if (!string.IsNullOrWhiteSpace(path) && Path.GetDirectoryName(Path.GetFullPath(path)) is { } dir)
            {
                Directory.CreateDirectory(dir);
            }
        }

        if (db.Database.IsRelational())
        {
            // Baza sprzed kluczy obcych: najpierw schemat tuż przed nimi, potem paczki importu rachunków usuniętych przez
            // starsze wersje (sprzątane dotąd dopiero po migracjach) - inaczej migracja kluczy obcych zatrzymuje start aplikacji na takiej sierocie.
            if ((await db.Database.GetPendingMigrationsAsync(ct)).Any(m => m.EndsWith(ForeignKeysMigration, StringComparison.Ordinal))
                && (await db.Database.GetAppliedMigrationsAsync(ct)).Any())
            {
                await Microsoft.EntityFrameworkCore.Infrastructure.AccessorExtensions.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrator>(db)
                    .MigrateAsync(BeforeForeignKeysMigration, ct);
                await LegacyDataUpgrade.DetachDeletedAccountsAsync(db, ct);
            }

            await db.Database.MigrateAsync(ct);
            if (db.Database.IsSqlite())
            {
                await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct);
            }

            await LegacyDataUpgrade.RunAsync(db, ct);
        }
        else
        {
            await db.Database.EnsureCreatedAsync(ct);
        }
    }
}

/// <summary>Dane pobrane dawniej z usługi danych - sprawdzenie i usunięcie przez administratora.</summary>
public sealed class EfHubDataStore(IDbContextFactory<FinTeczkaDbContext> f) : EfRepositoryBase(f), IHubDataStore
{
    public Task<bool> AnyAsync(CancellationToken ct = default) => Read(async db =>
        await db.Prices.AnyAsync(p => p.Origin == DataOrigin.Hub, ct) || await db.Instruments.AnyAsync(i => i.QuoteOrigin == DataOrigin.Hub, ct)
        || await db.Logos.AnyAsync(l => l.Origin == DataOrigin.Hub, ct) || await db.Fundamentals.AnyAsync(x => x.Origin == DataOrigin.Hub, ct), ct);

    public async Task<int> DeleteAllAsync(CancellationToken ct = default)
    {
        var deleted = 0;
        await Write(async db =>
        {
            // Walory, którym znikają kursy z usługi, pobierają historię od nowa z wbudowanych źródeł - znacznik pobranej historii
            // zostawiłby w niej trwałą dziurę (przeglądarka uzupełnia tylko dni po HistoryLoadedUntil).
            var withHubPrices = await InstrumentsWithHubPrices(db).ToListAsync(ct);
            deleted = await db.Prices.Where(p => p.Origin == DataOrigin.Hub).ExecuteDeleteAsync(ct);
            await db.Instruments.Where(i => withHubPrices.Contains(i.Id)).ExecuteUpdateAsync(u => u
                .SetProperty(i => i.HistoryLoadedFrom, (DateOnly?)null)
                .SetProperty(i => i.HistoryLoadedUntil, (DateOnly?)null), ct);
            await db.Logos.Where(l => l.Origin == DataOrigin.Hub).ExecuteDeleteAsync(ct);
            await db.Fundamentals.Where(x => x.Origin == DataOrigin.Hub).ExecuteDeleteAsync(ct);
            foreach (var instrument in await db.Instruments.Where(i => i.QuoteOrigin == DataOrigin.Hub).ToListAsync(ct))
            {
                instrument.ClearQuote();
            }
        }, ct);
        return deleted;
    }

    /// <summary>Walory z kursami z usługi danych - po ich usunięciu (także w kopii zapasowej) historia pobiera się od nowa.</summary>
    internal static IQueryable<Guid> InstrumentsWithHubPrices(FinTeczkaDbContext db) =>
        db.Prices.Where(p => p.Origin == DataOrigin.Hub).Select(p => p.InstrumentId).Distinct();
}
