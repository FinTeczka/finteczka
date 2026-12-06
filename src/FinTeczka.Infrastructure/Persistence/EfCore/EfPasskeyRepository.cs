using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Users;
using Microsoft.EntityFrameworkCore;

namespace FinTeczka.Infrastructure.Persistence.EfCore;

public sealed class EfPasskeyRepository(IDbContextFactory<FinTeczkaDbContext> f) : EfRepositoryBase(f), IPasskeyRepository
{
    public Task<IReadOnlyList<UserPasskey>> GetByUserAsync(Guid userId, CancellationToken ct = default) =>
        Read<IReadOnlyList<UserPasskey>>(async db => await db.UserPasskeys.Where(p => p.UserId == userId).ToListAsync(ct), ct);

    public Task<UserPasskey?> FindByCredentialIdAsync(string credentialId, CancellationToken ct = default) =>
        Read(db => db.UserPasskeys.FirstOrDefaultAsync(p => p.CredentialId == credentialId, ct), ct);

    public Task<int> CountAsync(Guid userId, CancellationToken ct = default) => Read(db => db.UserPasskeys.CountAsync(p => p.UserId == userId, ct), ct);

    public Task<IReadOnlyCollection<Guid>> GetUserIdsAsync(CancellationToken ct = default) =>
        Read<IReadOnlyCollection<Guid>>(async db => await db.UserPasskeys.Select(p => p.UserId).Distinct().ToListAsync(ct), ct);

    public Task AddAsync(UserPasskey passkey, CancellationToken ct = default) => Write(db => { db.UserPasskeys.Add(passkey); return Task.CompletedTask; }, ct);

    public async Task<UserPasskey?> UpdateAsync(Guid id, Action<UserPasskey> change, CancellationToken ct = default)
    {
        UserPasskey? updated = null;
        await Upsert(async db =>
        {
            if (await db.UserPasskeys.FirstOrDefaultAsync(p => p.Id == id, ct) is { } passkey)
            {
                change(passkey);
                updated = passkey;
            }
        }, ct);
        return updated;
    }

    public Task DeleteAsync(Guid userId, Guid id, CancellationToken ct = default) =>
        Write(db => db.UserPasskeys.Where(p => p.UserId == userId && p.Id == id).ExecuteDeleteAsync(ct), ct);

    public Task DeleteAllAsync(Guid userId, CancellationToken ct = default) =>
        Write(db => db.UserPasskeys.Where(p => p.UserId == userId).ExecuteDeleteAsync(ct), ct);

    public Task ClearPrfWrapsAsync(Guid userId, CancellationToken ct = default) =>
        Write(db => db.UserPasskeys.Where(p => p.UserId == userId && p.PrfWrap != null)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.PrfWrap, (string?)null), ct), ct);
}
