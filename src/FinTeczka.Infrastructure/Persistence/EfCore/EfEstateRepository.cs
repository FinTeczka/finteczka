using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.Estates;
using Microsoft.EntityFrameworkCore;

namespace FinTeczka.Infrastructure.Persistence.EfCore;

public sealed class EfEstateRepository(IDbContextFactory<FinTeczkaDbContext> f) : EfRepositoryBase(f), IEstateRepository
{
    // Nazwy i kwoty są w zaszyfrowanych pakietach - kolumny mają wartości neutralne, więc porządek po nazwie powstaje w pamięci
    // (porządek porządkowy jak domyślne porównanie BINARY w SQLite).
    public Task<IReadOnlyList<Estate>> GetEstatesAsync(Guid ownerUserId, CancellationToken ct = default) =>
        Read<IReadOnlyList<Estate>>(async db => (await db.Estates.Where(e => e.OwnerUserId == ownerUserId).ToListAsync(ct))
            .OrderBy(e => e.SortOrder).ThenBy(e => e.Name, StringComparer.Ordinal).ToList(), ct);

    public Task<Estate?> GetEstateAsync(Guid id, CancellationToken ct = default) => Read(db => db.Estates.FirstOrDefaultAsync(e => e.Id == id, ct), ct);

    public Task UpsertEstateAsync(Estate estate, CancellationToken ct = default) => Upsert(async db =>
    {
        var existing = await db.Estates.FirstOrDefaultAsync(e => e.Id == estate.Id, ct);
        if (existing is null)
        {
            db.Estates.Add(estate);
        }
        else
        {
            db.Entry(existing).CurrentValues.SetValues(estate);
        }
    }, ct);

    public Task DeleteEstateAsync(Guid ownerUserId, Guid estateId, CancellationToken ct = default) => Upsert(async db =>
    {
        var meters = await db.UtilityMeters.Where(m => m.OwnerUserId == ownerUserId && m.EstateId == estateId).Select(m => m.Id).ToListAsync(ct);
        await db.UtilityReadings.Where(r => r.OwnerUserId == ownerUserId && meters.Contains(r.MeterId)).ExecuteDeleteAsync(ct);
        await db.UtilityMeters.Where(m => m.OwnerUserId == ownerUserId && m.EstateId == estateId).ExecuteDeleteAsync(ct);
        await db.EstateInspections.Where(i => i.OwnerUserId == ownerUserId && i.EstateId == estateId).ExecuteDeleteAsync(ct);
        await db.EstateInsurances.Where(i => i.OwnerUserId == ownerUserId && i.EstateId == estateId).ExecuteDeleteAsync(ct);
        await db.EstateEntries.Where(e => e.OwnerUserId == ownerUserId && e.EstateId == estateId).ExecuteDeleteAsync(ct);
        await db.Estates.Where(e => e.OwnerUserId == ownerUserId && e.Id == estateId).ExecuteDeleteAsync(ct);
    }, ct);

    public async Task<int> AdoptOrphanMetersAsync(Guid ownerUserId, DateTime nowUtc, CancellationToken ct = default)
    {
        // Zwykle (każde wejście w Nieruchomości) nie ma czego przypisywać - sprawdzenie bez transakcji blokującej zapisy.
        if (!await Read(db => db.UtilityMeters.AnyAsync(m => m.OwnerUserId == ownerUserId && m.EstateId == null, ct), ct))
        {
            return 0;
        }

        var adopted = 0;
        await Upsert(async db =>
        {
            // Wiersz bez danych wrażliwych zapisany jawnie (także przy zamkniętych kluczach) - szyfruje go pierwsze otwarcie kluczy właściciela.
            db.RawSealing = true;
            var target = await db.Estates.Where(e => e.OwnerUserId == ownerUserId).OrderBy(e => e.SortOrder).ThenBy(e => e.CreatedAtUtc)
                .Select(e => (Guid?)e.Id).FirstOrDefaultAsync(ct);
            if (target is null)
            {
                var estate = new Estate { OwnerUserId = ownerUserId, Name = Estate.DefaultName, Kind = EstateKind.House, CreatedAtUtc = nowUtc };
                db.Estates.Add(estate);
                await db.SaveChangesAsync(ct);
                target = estate.Id;
            }

            adopted = await db.UtilityMeters.Where(m => m.OwnerUserId == ownerUserId && m.EstateId == null)
                .ExecuteUpdateAsync(u => u.SetProperty(m => m.EstateId, target), ct);
        }, ct);
        return adopted;
    }

    public Task<IReadOnlyList<EstateInspection>> GetInspectionsAsync(Guid ownerUserId, CancellationToken ct = default) =>
        Read<IReadOnlyList<EstateInspection>>(async db => await db.EstateInspections.Where(i => i.OwnerUserId == ownerUserId).OrderByDescending(i => i.Date)
            .ToListAsync(ct), ct);

    public Task UpsertInspectionAsync(EstateInspection inspection, CancellationToken ct = default) => Upsert(async db =>
    {
        var existing = await db.EstateInspections.FirstOrDefaultAsync(i => i.Id == inspection.Id, ct);
        if (existing is null)
        {
            db.EstateInspections.Add(inspection);
        }
        else
        {
            db.Entry(existing).CurrentValues.SetValues(inspection);
        }
    }, ct);

    public Task DeleteInspectionAsync(Guid ownerUserId, Guid inspectionId, CancellationToken ct = default) =>
        Write(db => db.EstateInspections.Where(i => i.OwnerUserId == ownerUserId && i.Id == inspectionId).ExecuteDeleteAsync(ct), ct);

    public Task<IReadOnlyList<EstateInsurance>> GetInsurancesAsync(Guid ownerUserId, CancellationToken ct = default) =>
        Read<IReadOnlyList<EstateInsurance>>(async db => await db.EstateInsurances.Where(i => i.OwnerUserId == ownerUserId).OrderByDescending(i => i.EndDate)
            .ToListAsync(ct), ct);

    public Task UpsertInsuranceAsync(EstateInsurance insurance, CancellationToken ct = default) => Upsert(async db =>
    {
        var existing = await db.EstateInsurances.FirstOrDefaultAsync(i => i.Id == insurance.Id, ct);
        if (existing is null)
        {
            db.EstateInsurances.Add(insurance);
        }
        else
        {
            db.Entry(existing).CurrentValues.SetValues(insurance);
        }
    }, ct);

    public Task DeleteInsuranceAsync(Guid ownerUserId, Guid insuranceId, CancellationToken ct = default) =>
        Write(db => db.EstateInsurances.Where(i => i.OwnerUserId == ownerUserId && i.Id == insuranceId).ExecuteDeleteAsync(ct), ct);

    public Task<IReadOnlyList<EstateEntry>> GetEntriesAsync(Guid ownerUserId, CancellationToken ct = default) =>
        Read<IReadOnlyList<EstateEntry>>(async db => await db.EstateEntries.Where(e => e.OwnerUserId == ownerUserId).OrderByDescending(e => e.Date)
            .ToListAsync(ct), ct);

    public Task UpsertEntryAsync(EstateEntry entry, CancellationToken ct = default) => Upsert(async db =>
    {
        var existing = await db.EstateEntries.FirstOrDefaultAsync(e => e.Id == entry.Id, ct);
        if (existing is null)
        {
            db.EstateEntries.Add(entry);
        }
        else
        {
            db.Entry(existing).CurrentValues.SetValues(entry);
        }
    }, ct);

    public Task DeleteEntryAsync(Guid ownerUserId, Guid entryId, CancellationToken ct = default) =>
        Write(db => db.EstateEntries.Where(e => e.OwnerUserId == ownerUserId && e.Id == entryId).ExecuteDeleteAsync(ct), ct);
}
