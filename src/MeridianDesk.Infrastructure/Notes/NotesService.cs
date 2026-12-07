using MeridianDesk.Core.Notes;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Sync;
using MeridianDesk.Infrastructure.Contexts;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.Notes;

public sealed class NotesService(
    IVaultSession vaultSession,
    TimeProvider timeProvider,
    IContextService? contexts = null,
    AccountOperationCoordinator? operationCoordinator = null,
    RecordMutationCoordinator? mutationCoordinator = null)
{
    private readonly SessionLockCoordinators _locks = new(operationCoordinator, mutationCoordinator);
    private OwnerContext Scope => contexts?.CurrentContext ?? OwnerContext.Local;

    private Task<IAsyncDisposable> AcquireNoteMutationAsync(
        Guid noteId, Guid? targetGroupId, bool includeSiblings, CancellationToken cancellationToken) =>
        _locks.AcquireVerifiedAsync(
            async ct =>
            {
                using var db = vaultSession.CreateDbContext();
                var note = await db.Notes.InContext(Scope).AsNoTracking()
                    .Where(item => item.Id == noteId)
                    .Select(item => new { item.OwnerAccountId, item.GroupId })
                    .FirstOrDefaultAsync(ct);
                var transferAccounts = await db.RecordTransferOperations.AsNoTracking()
                    .Where(op => op.RecordKind == TransferRecordKind.Note && op.RecordId == noteId &&
                                 op.State != TransferOperationState.Completed && op.State != TransferOperationState.Cancelled)
                    .Select(op => new { op.SourceAccountId, op.DestinationAccountId })
                    .ToListAsync(ct);
                var accountIds = transferAccounts.SelectMany(op => new[] { op.SourceAccountId, op.DestinationAccountId })
                    .Where(id => id.HasValue).Select(id => id!.Value).ToHashSet();
                if (note?.OwnerAccountId is Guid ownerId)
                    accountIds.Add(ownerId);

                var groups = new[] { note?.GroupId, targetGroupId }.Where(id => id.HasValue)
                    .Select(id => id!.Value).Distinct().OrderBy(id => id).ToArray();
                var recordIds = new List<Guid> { noteId };
                recordIds.AddRange(groups);
                if (includeSiblings && groups.Length > 0)
                {
                    recordIds.AddRange(await db.Notes.InContext(Scope).AsNoTracking()
                        .Where(item => item.GroupId.HasValue && groups.Contains(item.GroupId.Value))
                        .Select(item => item.Id).ToListAsync(ct));
                }

                var keys = recordIds.Distinct().OrderBy(id => id)
                    .Select(id => (TransferRecordKind.Note, id)).ToArray();
                return new MutationLockPlan<(Guid? OwnerId, Guid? GroupId)>(
                    accountIds, keys, (note?.OwnerAccountId, note?.GroupId));
            },
            (expected, current) =>
                expected.Snapshot.OwnerId == current.Snapshot.OwnerId &&
                expected.Snapshot.GroupId == current.Snapshot.GroupId &&
                expected.RecordKeys.SequenceEqual(current.RecordKeys) &&
                current.AccountIds.IsSubsetOf(expected.AccountIds),
            MeridianDesk.Core.Resources.Strings.Notes_NoteOrGroupChanged,
            cancellationToken: cancellationToken);

    private Task<IAsyncDisposable> AcquireNoteGroupMutationAsync(Guid groupId, CancellationToken cancellationToken) =>
        _locks.AcquireVerifiedAsync(
            async ct =>
            {
                using var db = vaultSession.CreateDbContext();
                var owner = await db.NoteGroups.InContext(Scope).AsNoTracking().Where(item => item.Id == groupId)
                    .Select(item => (Guid?)item.OwnerAccountId).FirstOrDefaultAsync(ct);
                var noteIds = await db.Notes.InContext(Scope).AsNoTracking().Where(item => item.GroupId == groupId)
                    .Select(item => item.Id).OrderBy(id => id).ToListAsync(ct);
                HashSet<Guid> accountIds = owner is Guid id ? [id] : [];
                var keys = noteIds.Append(groupId).Distinct().OrderBy(x => x)
                    .Select(x => (TransferRecordKind.Note, x)).ToArray();
                return new MutationLockPlan<(Guid? OwnerId, List<Guid> NoteIds)>(
                    accountIds, keys, (owner, noteIds));
            },
            (expected, current) =>
                expected.Snapshot.OwnerId == current.Snapshot.OwnerId &&
                expected.Snapshot.NoteIds.SequenceEqual(current.Snapshot.NoteIds),
            MeridianDesk.Core.Resources.Strings.Notes_GroupChanged,
            cancellationToken: cancellationToken);
    public async Task<NoteGroup> CreateGroupAsync(
        string name,
        CancellationToken cancellationToken = default,
        OwnerSelection? ownerSelection = null)
    {
        using var db = vaultSession.CreateDbContext();
        var maxOrder = await db.NoteGroups.InContext(Scope).Select(g => (int?)g.SortOrder).MaxAsync(cancellationToken) ?? -1;
        var ownerId = contexts is null ? null : await contexts.GetCreationOwnerAsync(ownerSelection, cancellationToken);
        var group = new NoteGroup
        {
            OwnerAccountId = ownerId,
            Name = name.Trim(),
            SortOrder = maxOrder + 1
        };
        db.NoteGroups.Add(group);
        await db.SaveChangesAsync(cancellationToken);
        return group;
    }

    public async Task<NoteItem> CreateNoteAsync(
        string title,
        string body,
        Guid? groupId = null,
        CancellationToken cancellationToken = default,
        OwnerSelection? ownerSelection = null)
    {
        var now = timeProvider.GetUtcNow();
        using var db = vaultSession.CreateDbContext();
        var ownerId = contexts is null ? null : await contexts.GetCreationOwnerAsync(ownerSelection, cancellationToken);
        if (groupId is not null)
        {
            var group = await db.NoteGroups.InContext(Scope).FirstOrDefaultAsync(g => g.Id == groupId, cancellationToken);
            if (group is null || group.OwnerAccountId != ownerId)
                throw new MeridianDesk.Core.Common.UserSafeException(MeridianDesk.Core.Resources.Strings.Notes_GroupBelongsToOtherOwner);
        }
        var maxOrder = await db.Notes.InContext(Scope)
            .Where(n => n.GroupId == groupId)
            .Select(n => (int?)n.SortOrder)
            .MaxAsync(cancellationToken) ?? -1;

        var note = new NoteItem
        {
            OwnerAccountId = ownerId,
            GroupId = groupId,
            Title = title.Trim(),
            Body = body,
            SortOrder = maxOrder + 1,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
        db.Notes.Add(note);
        await db.SaveChangesAsync(cancellationToken);
        return note;
    }

    public async Task UpdateNoteAsync(
        Guid noteId,
        string title,
        string body,
        DateTimeOffset? expectedUpdatedAtUtc = null,
        CancellationToken cancellationToken = default)
    {
        await using var mutation = await AcquireNoteMutationAsync(noteId, null, false, cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var note = await db.Notes.InContext(Scope).FirstOrDefaultAsync(n => n.Id == noteId, cancellationToken);
        if (note is null)
            throw new MeridianDesk.Core.Common.UserSafeException(MeridianDesk.Core.Resources.Strings.Notes_NoLongerAvailable);
        if (expectedUpdatedAtUtc.HasValue && note.UpdatedAtUtc != expectedUpdatedAtUtc.Value)
            throw new MeridianDesk.Core.Common.UserSafeException(MeridianDesk.Core.Resources.Strings.Notes_ChangedSinceLoaded);

        note.Title = title.Trim();
        note.Body = body;
        note.UpdatedAtUtc = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task MoveAndReorderNoteAsync(
        Guid noteId,
        Guid? targetGroupId,
        int targetIndex,
        CancellationToken cancellationToken = default)
    {
        await using var mutation = await AcquireNoteMutationAsync(noteId, targetGroupId, true, cancellationToken);
        using var db = vaultSession.CreateDbContext();
        using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

        var note = await db.Notes.InContext(Scope).FirstOrDefaultAsync(n => n.Id == noteId, cancellationToken);
        if (note is null)
            return;

        if (targetGroupId is not null)
        {
            var targetGroup = await db.NoteGroups.InContext(Scope).FirstOrDefaultAsync(g => g.Id == targetGroupId, cancellationToken);
            if (targetGroup is null || targetGroup.OwnerAccountId != note.OwnerAccountId)
                throw new MeridianDesk.Core.Common.UserSafeException(MeridianDesk.Core.Resources.Strings.Notes_CannotMoveToOtherOwnerGroup);
        }

        var siblings = (await db.Notes.InContext(Scope)
            .Where(n => n.GroupId == targetGroupId && n.Id != noteId)
            .OrderBy(n => n.SortOrder)
            .ToListAsync(cancellationToken))
            .OrderBy(n => n.SortOrder)
            .ThenBy(n => n.CreatedAtUtc)
            .ToList();

        var clampedIndex = Math.Clamp(targetIndex, 0, siblings.Count);
        note.GroupId = targetGroupId;
        note.UpdatedAtUtc = timeProvider.GetUtcNow();
        siblings.Insert(clampedIndex, note);

        for (var i = 0; i < siblings.Count; i++)
        {
            siblings[i].SortOrder = i;
        }

        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<NoteGroup>> GetGroupsAsync(CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        return await db.NoteGroups.InContext(Scope)
            .AsNoTracking()
            .OrderBy(g => g.SortOrder)
            .ToListAsync(cancellationToken);
    }

    public async Task<int> CountGroupNotesAsync(Guid groupId, Guid? ownerAccountId, CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        return await db.Notes.InContext(Scope)
            .CountAsync(n => n.GroupId == groupId && n.OwnerAccountId == ownerAccountId, cancellationToken);
    }

    public async Task<IReadOnlyList<NoteItem>> SearchAsync(string? query, Guid? groupId = null, CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        var items = (await db.Notes.InContext(Scope)
            .AsNoTracking()
            .Where(n => !groupId.HasValue || n.GroupId == groupId)
            .OrderBy(n => n.SortOrder)
            .ToListAsync(cancellationToken))
            .OrderBy(n => n.SortOrder)
            .ThenByDescending(n => n.UpdatedAtUtc)
            .ToList();

        if (string.IsNullOrWhiteSpace(query))
        {
            return items;
        }

        return items
            .Where(n => n.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                        n.Body.Contains(query, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public async Task<Core.Common.Result> DeleteNoteAsync(Guid noteId, CancellationToken cancellationToken = default)
    {
        await using var mutation = await AcquireNoteMutationAsync(noteId, null, false, cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var note = await db.Notes.InContext(Scope).FirstOrDefaultAsync(n => n.Id == noteId, cancellationToken);
        if (note is null)
        {
            return Core.Common.Result.Fail(MeridianDesk.Core.Resources.Strings.Notes_NotFound);
        }

        db.Notes.Remove(note);
        await db.SaveChangesAsync(cancellationToken);
        return Core.Common.Result.Ok();
    }

    public async Task<Core.Common.Result> DeleteGroupAsync(Guid groupId, CancellationToken cancellationToken = default)
    {
        await using var mutation = await AcquireNoteGroupMutationAsync(groupId, cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var group = await db.NoteGroups.InContext(Scope).FirstOrDefaultAsync(g => g.Id == groupId, cancellationToken);
        if (group is null)
        {
            return Core.Common.Result.Fail(MeridianDesk.Core.Resources.Strings.Notes_GroupNotFound);
        }

        var noteCount = await db.Notes.InContext(Scope)
            .CountAsync(n => n.GroupId == groupId && n.OwnerAccountId == group.OwnerAccountId, cancellationToken);
        if (noteCount > 0)
        {
            return Core.Common.Result.Fail(
                MeridianDesk.Core.Resources.Strings.Format(MeridianDesk.Core.Resources.Strings.Notes_GroupHasNotesDeleteBlocked, group.Name, noteCount));
        }

        db.NoteGroups.Remove(group);
        await db.SaveChangesAsync(cancellationToken);
        return Core.Common.Result.Ok();
    }
}
