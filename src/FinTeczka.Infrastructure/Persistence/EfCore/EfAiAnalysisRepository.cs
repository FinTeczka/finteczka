using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Ai;
using Microsoft.EntityFrameworkCore;

namespace FinTeczka.Infrastructure.Persistence.EfCore;

public sealed class EfAiAnalysisRepository(IDbContextFactory<FinTeczkaDbContext> f) : EfRepositoryBase(f), IAiAnalysisRepository
{
    public Task<IReadOnlyList<AiAnalysis>> GetForInstrumentAsync(Guid ownerId, Guid instrumentId, CancellationToken ct = default) =>
        Read<IReadOnlyList<AiAnalysis>>(async db => await db.AiAnalyses.Where(a => a.OwnerUserId == ownerId && a.InstrumentId == instrumentId)
            .OrderByDescending(a => a.CreatedAtUtc).ToListAsync(ct), ct);

    public Task<AiAnalysis?> GetAsync(Guid ownerId, Guid id, CancellationToken ct = default) =>
        Read(db => db.AiAnalyses.FirstOrDefaultAsync(a => a.OwnerUserId == ownerId && a.Id == id, ct), ct);

    public Task AddAsync(AiAnalysis analysis, int keepPerInstrument, CancellationToken ct = default) => Upsert(async db =>
    {
        var older = await db.AiAnalyses.Where(a => a.OwnerUserId == analysis.OwnerUserId && a.InstrumentId == analysis.InstrumentId)
            .OrderByDescending(a => a.CreatedAtUtc).Skip(Math.Max(0, keepPerInstrument - 1)).Select(a => a.Id).ToListAsync(ct);
        if (older.Count > 0)
        {
            await db.AiAnalyses.Where(a => older.Contains(a.Id)).ExecuteDeleteAsync(ct);
        }

        db.AiAnalyses.Add(analysis);
    }, ct);

    public Task DeleteAsync(Guid ownerId, Guid id, CancellationToken ct = default) =>
        Write(db => db.AiAnalyses.Where(a => a.OwnerUserId == ownerId && a.Id == id).ExecuteDeleteAsync(ct), ct);

    public Task DeleteForInstrumentAsync(Guid instrumentId, CancellationToken ct = default) =>
        Write(db => db.AiAnalyses.Where(a => a.InstrumentId == instrumentId).ExecuteDeleteAsync(ct), ct);

    public Task ReassignInstrumentAsync(Guid fromInstrumentId, Guid toInstrumentId, CancellationToken ct = default) =>
        Write(db => db.AiAnalyses.Where(a => a.InstrumentId == fromInstrumentId)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.InstrumentId, toInstrumentId), ct), ct);
}
