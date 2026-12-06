using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Users;
using Microsoft.EntityFrameworkCore;

namespace FinTeczka.Infrastructure.Persistence.EfCore;

public sealed class EfUserKeyRepository(IDbContextFactory<FinTeczkaDbContext> f) : EfRepositoryBase(f), IUserKeyRepository
{
    public Task<UserKeySet?> GetKeySetAsync(Guid userId, CancellationToken ct = default) =>
        Read(db => db.UserKeySets.FirstOrDefaultAsync(k => k.UserId == userId, ct), ct);

    public Task<IReadOnlyList<Guid>> GetEnabledUserIdsAsync(CancellationToken ct = default) =>
        Read<IReadOnlyList<Guid>>(async db => await db.UserKeySets.Select(k => k.UserId).ToListAsync(ct), ct);

    public Task<IReadOnlyList<UserKeySet>> GetEmergencyKeySetsAsync(CancellationToken ct = default) =>
        Read<IReadOnlyList<UserKeySet>>(async db => await db.UserKeySets.Where(k => k.EmergencyWrap != null && k.EmergencyWrap != "").ToListAsync(ct), ct);

    public Task SaveKeySetAsync(UserKeySet keySet, CancellationToken ct = default) => Upsert(async db =>
    {
        if (await db.UserKeySets.AsTracking().FirstOrDefaultAsync(k => k.UserId == keySet.UserId, ct) is { } existing)
        {
            db.Entry(existing).CurrentValues.SetValues(keySet);
        }
        else
        {
            db.UserKeySets.Add(keySet);
        }
    }, ct);

    public Task<IReadOnlyList<UserAreaKey>> GetAreaKeysAsync(Guid userId, CancellationToken ct = default) =>
        Read<IReadOnlyList<UserAreaKey>>(async db => await db.UserAreaKeys.Where(k => k.UserId == userId).ToListAsync(ct), ct);

    public Task AddAreaKeysAsync(IReadOnlyCollection<UserAreaKey> keys, CancellationToken ct = default) =>
        Write(db => { db.UserAreaKeys.AddRange(keys); return Task.CompletedTask; }, ct);

    public Task AddSessionAsync(UserKeySession session, CancellationToken ct = default) =>
        Write(db => { db.UserKeySessions.Add(session); return Task.CompletedTask; }, ct);

    public Task<UserKeySession?> GetSessionAsync(Guid sessionId, CancellationToken ct = default) =>
        Read(db => db.UserKeySessions.FirstOrDefaultAsync(s => s.Id == sessionId, ct), ct);

    public Task ExtendSessionAsync(Guid sessionId, DateTime expiresAtUtc, CancellationToken ct = default) =>
        Write(db => db.UserKeySessions.Where(s => s.Id == sessionId).ExecuteUpdateAsync(s => s.SetProperty(x => x.ExpiresAtUtc, expiresAtUtc), ct), ct);

    public Task DeleteSessionAsync(Guid sessionId, CancellationToken ct = default) =>
        Write(db => db.UserKeySessions.Where(s => s.Id == sessionId).ExecuteDeleteAsync(ct), ct);

    public Task DeleteSessionsAsync(Guid userId, CancellationToken ct = default) =>
        Write(db => db.UserKeySessions.Where(s => s.UserId == userId).ExecuteDeleteAsync(ct), ct);

    public Task<int> DeleteExpiredSessionsAsync(DateTime nowUtc, CancellationToken ct = default) =>
        Read(db => db.UserKeySessions.Where(s => s.ExpiresAtUtc <= nowUtc).ExecuteDeleteAsync(ct), ct);

    public Task<IReadOnlyDictionary<Guid, string>> GetPublicKeysAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct = default)
    {
        var ids = userIds.ToList();
        return Read<IReadOnlyDictionary<Guid, string>>(async db => await db.UserKeySets.Where(k => ids.Contains(k.UserId) && k.PublicKey != null)
            .ToDictionaryAsync(k => k.UserId, k => k.PublicKey!, ct), ct);
    }

    public Task<IReadOnlyList<ShareKey>> GetShareKeysForOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
        Read<IReadOnlyList<ShareKey>>(async db => await db.ShareKeys.Where(k => k.OwnerUserId == ownerUserId).ToListAsync(ct), ct);

    public Task<IReadOnlyList<ShareKey>> GetShareKeysForGranteeAsync(Guid granteeUserId, CancellationToken ct = default) =>
        Read<IReadOnlyList<ShareKey>>(async db => await db.ShareKeys.Where(k => k.GranteeUserId == granteeUserId).ToListAsync(ct), ct);

    public Task AddShareKeysAsync(IReadOnlyCollection<ShareKey> keys, CancellationToken ct = default) =>
        Write(db => { db.ShareKeys.AddRange(keys); return Task.CompletedTask; }, ct);

    public Task DeleteShareKeysAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
    {
        var list = ids.ToList();
        return Write(db => db.ShareKeys.Where(k => list.Contains(k.Id)).ExecuteDeleteAsync(ct), ct);
    }

    public Task DeleteAllKeysAsync(Guid userId, CancellationToken ct = default) => Upsert(async db =>
    {
        await db.ShareKeys.Where(k => k.OwnerUserId == userId || k.GranteeUserId == userId).ExecuteDeleteAsync(ct);
        await db.UserKeySessions.Where(s => s.UserId == userId).ExecuteDeleteAsync(ct);
        await db.UserAreaKeys.Where(k => k.UserId == userId).ExecuteDeleteAsync(ct);
        await db.UserKeySets.Where(k => k.UserId == userId).ExecuteDeleteAsync(ct);
    }, ct);
}
