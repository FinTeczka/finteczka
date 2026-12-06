using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Utilities;
using Microsoft.EntityFrameworkCore;

namespace FinTeczka.Infrastructure.Persistence.EfCore;

public sealed class EfUtilityRepository(IDbContextFactory<FinTeczkaDbContext> f) : EfRepositoryBase(f), IUtilityRepository
{
    // Nazwa licznika jest w zaszyfrowanym pakiecie - kolumna ma wartość neutralną, więc sortowanie po nazwie odbywa się w pamięci
    // (porządek porządkowy jak domyślne porównanie BINARY w SQLite).
    public Task<IReadOnlyList<UtilityMeter>> GetMetersAsync(Guid ownerUserId, CancellationToken ct = default) =>
        Read<IReadOnlyList<UtilityMeter>>(async db => (await db.UtilityMeters.Where(m => m.OwnerUserId == ownerUserId).ToListAsync(ct))
            .OrderBy(m => m.SortOrder).ThenBy(m => m.Name, StringComparer.Ordinal).ToList(), ct);

    public Task UpsertMeterAsync(UtilityMeter meter, CancellationToken ct = default) => Upsert(async db =>
    {
        var existing = await db.UtilityMeters.FirstOrDefaultAsync(m => m.Id == meter.Id, ct);
        if (existing is null)
        {
            db.UtilityMeters.Add(meter);
        }
        else
        {
            db.Entry(existing).CurrentValues.SetValues(meter);
        }
    }, ct);

    public Task DeleteMeterAsync(Guid ownerUserId, Guid meterId, CancellationToken ct = default) => Write(async db =>
    {
        await db.UtilityReadings.Where(r => r.OwnerUserId == ownerUserId && r.MeterId == meterId).ExecuteDeleteAsync(ct);
        await db.UtilityMeters.Where(m => m.OwnerUserId == ownerUserId && m.Id == meterId).ExecuteDeleteAsync(ct);
    }, ct);

    public Task<IReadOnlyList<UtilityReading>> GetReadingsAsync(Guid ownerUserId, CancellationToken ct = default) =>
        Read<IReadOnlyList<UtilityReading>>(async db => await db.UtilityReadings.Where(r => r.OwnerUserId == ownerUserId).OrderBy(r => r.Date).ToListAsync(ct), ct);

    public Task UpsertReadingsAsync(IReadOnlyCollection<UtilityReading> readings, CancellationToken ct = default) =>
        Upsert(db => ApplyAsync(db, readings, ct), ct);

    public Task ReplaceReadingsAsync(Guid ownerUserId, IReadOnlyCollection<Guid> removedIds, IReadOnlyCollection<UtilityReading> readings,
        CancellationToken ct = default) => Upsert(async db =>
    {
        var removed = removedIds.ToList();
        db.UtilityReadings.RemoveRange(await db.UtilityReadings.AsTracking().Where(r => r.OwnerUserId == ownerUserId && removed.Contains(r.Id)).ToListAsync(ct));
        await ApplyAsync(db, readings, ct);
    }, ct);

    private static async Task ApplyAsync(FinTeczkaDbContext db, IReadOnlyCollection<UtilityReading> readings, CancellationToken ct)
    {
        var ids = readings.Select(r => r.Id).ToList();
        var existing = await db.UtilityReadings.AsTracking().Where(r => ids.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);
        foreach (var reading in readings)
        {
            if (existing.TryGetValue(reading.Id, out var stored))
            {
                db.Entry(stored).CurrentValues.SetValues(reading);
            }
            else
            {
                db.UtilityReadings.Add(reading);
            }
        }
    }

    public Task DeleteReadingAsync(Guid ownerUserId, Guid readingId, CancellationToken ct = default) =>
        Write(db => db.UtilityReadings.Where(r => r.OwnerUserId == ownerUserId && r.Id == readingId).ExecuteDeleteAsync(ct), ct);
}
