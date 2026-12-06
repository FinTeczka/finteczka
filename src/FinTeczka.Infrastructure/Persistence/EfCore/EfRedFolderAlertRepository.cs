using FinTeczka.Application.Abstractions;
using FinTeczka.Domain.RedFolder;
using Microsoft.EntityFrameworkCore;

namespace FinTeczka.Infrastructure.Persistence.EfCore;

public sealed class EfRedFolderAlertRepository(IDbContextFactory<FinTeczkaDbContext> f) : EfRepositoryBase(f), IRedFolderAlertRepository
{
    public Task<RedFolderAlert?> GetAlertAsync(Guid ownerUserId, CancellationToken ct = default) =>
        Read(db => db.RedFolderAlerts.FirstOrDefaultAsync(a => a.OwnerUserId == ownerUserId, ct), ct);

    public Task<IReadOnlyList<RedFolderAlert>> GetEnabledAlertsAsync(CancellationToken ct = default) =>
        Read<IReadOnlyList<RedFolderAlert>>(async db => await db.RedFolderAlerts.Where(a => a.Enabled).ToListAsync(ct), ct);

    public Task<RedFolderAlert?> FindAlertByCheckInTokenAsync(string tokenHash, CancellationToken ct = default) =>
        Read(db => db.RedFolderAlerts.FirstOrDefaultAsync(a => a.CheckInTokenHash == tokenHash, ct), ct);

    public Task UpsertAlertAsync(RedFolderAlert alert, CancellationToken ct = default) => Upsert(async db =>
    {
        var existing = await db.RedFolderAlerts.AsTracking().FirstOrDefaultAsync(a => a.Id == alert.Id, ct);
        if (existing is null)
        {
            db.RedFolderAlerts.Add(alert);
        }
        else
        {
            db.Entry(existing).CurrentValues.SetValues(alert);
        }
    }, ct);

    public Task UpdateAlertAsync(Guid alertId, Action<RedFolderAlert> change, CancellationToken ct = default) => Upsert(async db =>
    {
        if (await db.RedFolderAlerts.AsTracking().FirstOrDefaultAsync(a => a.Id == alertId, ct) is { } current)
        {
            change(current);
        }
    }, ct);

    public Task<IReadOnlyList<RedFolderRecipient>> GetRecipientsAsync(Guid ownerUserId, CancellationToken ct = default) =>
        Read<IReadOnlyList<RedFolderRecipient>>(async db => Ordered(await db.RedFolderRecipients.Where(r => r.OwnerUserId == ownerUserId).ToListAsync(ct)), ct);

    public Task<IReadOnlyList<RedFolderRecipient>> GetRecipientsWithProtectedAnswersAsync(CancellationToken ct = default) =>
        Read<IReadOnlyList<RedFolderRecipient>>(async db => Ordered(await db.RedFolderRecipients.Where(r => r.AnswersProtected != "").ToListAsync(ct)), ct);

    // Imię osoby jest w zaszyfrowanym pakiecie - kolumna ma wartość neutralną, więc porządek po imieniu ustala się w pamięci.
    private static List<RedFolderRecipient> Ordered(List<RedFolderRecipient> recipients) =>
        recipients.OrderBy(r => r.SortOrder).ThenBy(r => r.Name, StringComparer.Ordinal).ToList();

    public Task<RedFolderRecipient?> FindRecipientByAccessTokenAsync(string tokenHash, CancellationToken ct = default) =>
        Read(db => db.RedFolderRecipients.FirstOrDefaultAsync(r => r.AccessTokenHash == tokenHash, ct), ct);

    public Task<RedFolderRecipient?> FindRecipientByBlockTokenAsync(string tokenHash, CancellationToken ct = default) =>
        Read(db => db.RedFolderRecipients.FirstOrDefaultAsync(r => r.BlockTokenHash == tokenHash, ct), ct);

    public Task UpsertRecipientAsync(RedFolderRecipient recipient, CancellationToken ct = default) => Upsert(async db =>
    {
        var existing = await db.RedFolderRecipients.AsTracking().FirstOrDefaultAsync(r => r.Id == recipient.Id, ct);
        if (existing is null)
        {
            db.RedFolderRecipients.Add(recipient);
        }
        else
        {
            db.Entry(existing).CurrentValues.SetValues(recipient);
        }
    }, ct);

    public async Task<RedFolderRecipient?> UpdateRecipientAsync(Guid recipientId, Action<RedFolderRecipient> change, CancellationToken ct = default)
    {
        RedFolderRecipient? current = null;
        await Upsert(async db =>
        {
            current = await db.RedFolderRecipients.AsTracking().FirstOrDefaultAsync(r => r.Id == recipientId, ct);
            if (current is not null)
            {
                change(current);
            }
        }, ct);
        return current;
    }

    public Task DeleteRecipientAsync(Guid ownerUserId, Guid recipientId, CancellationToken ct = default) => Write(async db =>
    {
        await db.RedFolderPreparedPdfs.Where(d => d.OwnerUserId == ownerUserId && d.Id == recipientId).ExecuteDeleteAsync(ct);
        await db.RedFolderTestPdfs.Where(d => d.OwnerUserId == ownerUserId && d.Id == recipientId).ExecuteDeleteAsync(ct);
        await db.RedFolderRecipients.Where(r => r.OwnerUserId == ownerUserId && r.Id == recipientId).ExecuteDeleteAsync(ct);
    }, ct);

    public Task<RedFolderTestPdf?> GetTestPdfAsync(Guid recipientId, CancellationToken ct = default) =>
        Read(db => db.RedFolderTestPdfs.FirstOrDefaultAsync(d => d.Id == recipientId, ct), ct);

    public Task UpsertTestPdfAsync(RedFolderTestPdf testPdf, CancellationToken ct = default) => Upsert(async db =>
    {
        if (await db.RedFolderTestPdfs.AsTracking().FirstOrDefaultAsync(d => d.Id == testPdf.Id, ct) is { } existing)
        {
            db.Entry(existing).CurrentValues.SetValues(testPdf);
        }
        else
        {
            db.RedFolderTestPdfs.Add(testPdf);
        }
    }, ct);

    public Task<IReadOnlyList<RedFolderRecipient>> GetDueTestsAsync(DateTime nowUtc, CancellationToken ct = default) =>
        Read<IReadOnlyList<RedFolderRecipient>>(async db => await db.RedFolderRecipients.Where(r => r.TestScheduledAtUtc != null && r.TestScheduledAtUtc <= nowUtc)
            .ToListAsync(ct), ct);

    public Task<RedFolderPreparedPdf?> GetDeliveryAsync(Guid recipientId, CancellationToken ct = default) =>
        Read(db => db.RedFolderPreparedPdfs.FirstOrDefaultAsync(d => d.Id == recipientId, ct), ct);

    public Task<IReadOnlyList<(Guid RecipientId, string SourceStamp, DateTime PreparedAtUtc)>> GetDeliveryStampsAsync(Guid ownerUserId, CancellationToken ct = default) =>
        Read<IReadOnlyList<(Guid, string, DateTime)>>(async db => (await db.RedFolderPreparedPdfs.Where(d => d.OwnerUserId == ownerUserId)
            .Select(d => new { d.Id, d.SourceStamp, d.PreparedAtUtc }).ToListAsync(ct)).Select(d => (d.Id, d.SourceStamp, d.PreparedAtUtc)).ToList(), ct);

    public Task UpsertDeliveryAsync(RedFolderPreparedPdf delivery, CancellationToken ct = default) => Upsert(async db =>
    {
        if (await db.RedFolderPreparedPdfs.AsTracking().FirstOrDefaultAsync(d => d.Id == delivery.Id, ct) is { } existing)
        {
            db.Entry(existing).CurrentValues.SetValues(delivery);
        }
        else
        {
            db.RedFolderPreparedPdfs.Add(delivery);
        }
    }, ct);

    public Task DeleteDeliveriesAsync(Guid ownerUserId, IReadOnlyCollection<Guid> keepRecipientIds, CancellationToken ct = default)
    {
        var keep = keepRecipientIds.ToList();
        return Write(db => db.RedFolderPreparedPdfs.Where(d => d.OwnerUserId == ownerUserId && !keep.Contains(d.Id)).ExecuteDeleteAsync(ct), ct);
    }

    public Task AddEventAsync(RedFolderAlertEvent alertEvent, CancellationToken ct = default) =>
        Write(db => { db.RedFolderAlertEvents.Add(alertEvent); return Task.CompletedTask; }, ct);

    public Task<IReadOnlyList<RedFolderAlertEvent>> GetEventsAsync(Guid ownerUserId, int take, CancellationToken ct = default) =>
        Read<IReadOnlyList<RedFolderAlertEvent>>(async db =>
            await db.RedFolderAlertEvents.Where(e => e.OwnerUserId == ownerUserId).OrderByDescending(e => e.AtUtc).Take(take).ToListAsync(ct), ct);
}
