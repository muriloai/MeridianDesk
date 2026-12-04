using MeridianDesk.Core.Notes;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Infrastructure.Contexts;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.Notes;

public sealed class NotesService(IVaultSession vaultSession, TimeProvider timeProvider, IContextService? contexts = null)
{
    private OwnerContext Scope => contexts?.CurrentContext ?? OwnerContext.Local;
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
                throw new InvalidOperationException("O grupo selecionado pertence a outro dono ou não está disponível neste contexto.");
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

    public async Task UpdateNoteAsync(Guid noteId, string title, string body, CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        var note = await db.Notes.InContext(Scope).FirstOrDefaultAsync(n => n.Id == noteId, cancellationToken);
        if (note is null) return;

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
        using var db = vaultSession.CreateDbContext();
        using var tx = await db.Database.BeginTransactionAsync(cancellationToken);

        var note = await db.Notes.InContext(Scope).FirstOrDefaultAsync(n => n.Id == noteId, cancellationToken);
        if (note is null) return;

        if (targetGroupId is not null)
        {
            var targetGroup = await db.NoteGroups.InContext(Scope).FirstOrDefaultAsync(g => g.Id == targetGroupId, cancellationToken);
            if (targetGroup is null || targetGroup.OwnerAccountId != note.OwnerAccountId)
                throw new InvalidOperationException("Não é possível mover a nota para um grupo de outro dono.");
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
        using var db = vaultSession.CreateDbContext();
        var note = await db.Notes.InContext(Scope).FirstOrDefaultAsync(n => n.Id == noteId, cancellationToken);
        if (note is null)
        {
            return Core.Common.Result.Fail("Nota não encontrada.");
        }

        db.Notes.Remove(note);
        await db.SaveChangesAsync(cancellationToken);
        return Core.Common.Result.Ok();
    }

    public async Task<Core.Common.Result> DeleteGroupAsync(Guid groupId, CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        var group = await db.NoteGroups.InContext(Scope).FirstOrDefaultAsync(g => g.Id == groupId, cancellationToken);
        if (group is null)
        {
            return Core.Common.Result.Fail("Grupo não encontrado.");
        }

        var noteCount = await db.Notes.InContext(Scope)
            .CountAsync(n => n.GroupId == groupId && n.OwnerAccountId == group.OwnerAccountId, cancellationToken);
        if (noteCount > 0)
        {
            return Core.Common.Result.Fail(
                $"O grupo '{group.Name}' possui {noteCount} nota(s) vinculada(s). Mova ou exclua as notas antes de apagar o grupo.");
        }

        db.NoteGroups.Remove(group);
        await db.SaveChangesAsync(cancellationToken);
        return Core.Common.Result.Ok();
    }
}
