using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Sync;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.Sync;

/// <summary>
/// Short-lived recovery history for user data changes; entries expire after one calendar month.
/// </summary>
public sealed class ChangeHistoryService(IVaultSession vaultSession, TimeProvider timeProvider)
{
    public async Task<ChangeHistoryEntry> RecordAsync(
        Guid? ownerAccountId,
        TransferRecordKind recordKind,
        Guid recordId,
        ChangeHistoryKind changeKind,
        string snapshotJson,
        CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        return await RecordAsync(db, ownerAccountId, recordKind, recordId, changeKind, snapshotJson, cancellationToken);
    }

    public async Task<ChangeHistoryEntry> RecordAsync(
        MeridianDeskDbContext db,
        Guid? ownerAccountId,
        TransferRecordKind recordKind,
        Guid recordId,
        ChangeHistoryKind changeKind,
        string snapshotJson,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(snapshotJson);
        var now = timeProvider.GetUtcNow();
        var entry = new ChangeHistoryEntry
        {
            OwnerAccountId = ownerAccountId,
            RecordKind = recordKind,
            RecordId = recordId,
            ChangeKind = changeKind,
            SnapshotJson = snapshotJson,
            PayloadSchemaVersion = RecordVersionedCodec.DefaultPayloadSchemaVersion,
            OccurredAtUtc = now,
            ExpiresAtUtc = now.AddMonths(1)
        };
        db.ChangeHistoryEntries.Add(entry);
        await PruneExpiredCoreAsync(db, now, saveChanges: false, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return entry;
    }

    public async Task<IReadOnlyList<ChangeHistoryEntry>> ListAsync(
        OwnerContext context,
        TransferRecordKind? kind = null,
        Guid? recordId = null,
        DateTimeOffset? fromUtc = null,
        DateTimeOffset? toUtc = null,
        CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        var now = timeProvider.GetUtcNow();
        await PruneExpiredCoreAsync(db, now, saveChanges: true, cancellationToken);
        IQueryable<ChangeHistoryEntry> query = db.ChangeHistoryEntries.AsNoTracking();
        query = context.Kind switch
        {
            OwnerContextKind.Local => query.Where(entry => entry.OwnerAccountId == null),
            OwnerContextKind.Account when context.AccountId.HasValue => query.Where(entry => entry.OwnerAccountId == context.AccountId),
            OwnerContextKind.All => query,
            _ => query.Where(_ => false)
        };
        if (kind.HasValue)
            query = query.Where(entry => entry.RecordKind == kind.Value);
        if (recordId.HasValue)
            query = query.Where(entry => entry.RecordId == recordId.Value);

        var items = await query.ToListAsync(cancellationToken);
        return items
            .Where(entry =>
                entry.ExpiresAtUtc > now &&
                (!fromUtc.HasValue || entry.OccurredAtUtc >= fromUtc.Value) &&
                (!toUtc.HasValue || entry.OccurredAtUtc <= toUtc.Value))
            .OrderByDescending(entry => entry.OccurredAtUtc)
            .ToList();
    }

    public async Task<int> PruneExpiredAsync(CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        return await PruneExpiredAsync(db, cancellationToken);
    }

    public Task<int> PruneExpiredAsync(MeridianDeskDbContext db, CancellationToken cancellationToken = default) =>
        PruneExpiredCoreAsync(db, timeProvider.GetUtcNow(), saveChanges: true, cancellationToken);

    private static async Task<int> PruneExpiredCoreAsync(
        MeridianDeskDbContext db,
        DateTimeOffset now,
        bool saveChanges,
        CancellationToken cancellationToken)
    {
        // SQLite EF Core cannot translate DateTimeOffset inequality comparisons; evaluate in memory.
        var all = await db.ChangeHistoryEntries.ToListAsync(cancellationToken);
        var expired = all.Where(entry => entry.ExpiresAtUtc <= now).ToList();
        if (expired.Count == 0)
            return 0;
        db.ChangeHistoryEntries.RemoveRange(expired);
        if (saveChanges)
            await db.SaveChangesAsync(cancellationToken);
        return expired.Count;
    }
}
