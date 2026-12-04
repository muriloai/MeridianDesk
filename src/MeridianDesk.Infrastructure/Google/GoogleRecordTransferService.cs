using System.Text.Json;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Subscriptions;
using MeridianDesk.Core.Notes;
using MeridianDesk.Core.Sync;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.Google;

public sealed record TransferCancellationPreview(
    Guid OperationId,
    TransferOperationState State,
    bool LocalEditsWouldBeDiscarded,
    string OriginalSnapshotJson,
    string CurrentRecordJson);

public sealed record TransferActionResult(bool Succeeded, bool NeedsUserChoice, Guid? OperationId, string Message, IReadOnlyList<string>? MatchingHints = null);

/// <summary>
/// Journals owner changes separately from ordinary edits. The remote port must implement idempotent
/// writes and revalidate source versions at deletion time; no partial clone is treated as complete.
/// </summary>
public sealed class GoogleRecordTransferService(
    IVaultSession vaultSession,
    IGoogleRecordTransferPort remoteTransferPort,
    TimeProvider timeProvider,
    GoogleAccountOperationCoordinator? operationCoordinator = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<TransferActionResult> StartDeferredAsync(
        TransferRecordKind kind,
        Guid recordId,
        Guid? destinationAccountId,
        Guid? destinationContainerId,
        CancellationToken cancellationToken = default)
    {
        var sourceOwnerForLock = await GetOwnerAsync(kind, recordId, cancellationToken);
        await using var accountOperations = await (operationCoordinator ?? new GoogleAccountOperationCoordinator())
            .AcquireAsync(new[] { destinationAccountId, sourceOwnerForLock }.Where(id => id.HasValue).Select(id => id!.Value), cancellationToken);
        using var db = vaultSession.CreateDbContext();
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        var loaded = await LoadRecordAsync(db, kind, recordId, cancellationToken);
        if (loaded is null) return new TransferActionResult(false, false, null, "Registro não encontrado.");
        var record = (MeridianDesk.Core.Contexts.IOwnedRecord)loaded;
        if (record.OwnerAccountId == destinationAccountId)
            return new TransferActionResult(false, false, null, "O registro já pertence ao destino selecionado.");
        var containerError = await ValidateDestinationContainerAsync(db, kind, destinationAccountId, destinationContainerId, cancellationToken);
        if (containerError is not null) return new TransferActionResult(false, false, null, containerError);
        if (loaded is ScheduleEvent ev && ev.RecurringEventId is not null)
            return new TransferActionResult(false, false, null, "Esta primeira versão bloqueia a transferência de eventos recorrentes para preservar a série.");
        if (await db.RecordTransferOperations.AnyAsync(o => o.RecordKind == kind && o.RecordId == recordId &&
                o.State != TransferOperationState.Completed && o.State != TransferOperationState.Cancelled, cancellationToken))
            return new TransferActionResult(false, false, null, "Este registro já tem uma transferência pendente. Resolva-a na Auditoria antes de iniciar outra.");

        var now = timeProvider.GetUtcNow();
        var sourceOwner = record.OwnerAccountId;
        var snapshot = await SerializeRecordAsync(db, kind, loaded, cancellationToken);
        var operation = new RecordTransferOperation
        {
            RecordKind = kind,
            RecordId = recordId,
            SourceAccountId = sourceOwner,
            DestinationAccountId = destinationAccountId,
            DestinationContainerId = destinationContainerId,
            State = TransferOperationState.Deferred,
            SnapshotJson = snapshot,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
        db.RecordTransferOperations.Add(operation);
        await ChangeOwnerAsync(db, kind, loaded, destinationAccountId, destinationContainerId, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return new TransferActionResult(true, false, operation.Id, "Transferência registrada no cofre. A cópia de destino e a remoção da origem continuam pendentes.");
    }

    public async Task<TransferActionResult> StartOnlineAsync(
        TransferRecordKind kind,
        Guid recordId,
        Guid? destinationAccountId,
        Guid? destinationContainerId,
        bool proceedDespitePossibleDuplicate = false,
        CancellationToken cancellationToken = default)
    {
        var start = await CreateOperationWithoutChangingOwnerAsync(kind, recordId, destinationAccountId, destinationContainerId, cancellationToken);
        if (!start.Succeeded || start.OperationId is null) return start;
        return await CompleteOnlineAsync(start.OperationId.Value, proceedDespitePossibleDuplicate, cancellationToken);
    }

    public async Task<TransferActionResult> CompleteOnlineAsync(
        Guid operationId,
        bool proceedDespitePossibleDuplicate = false,
        CancellationToken cancellationToken = default)
    {
        RecordTransferOperation operation;
        string originalJson;
        string destinationJson;
        using (var db = vaultSession.CreateDbContext())
        {
            operation = await db.RecordTransferOperations.FirstOrDefaultAsync(o => o.Id == operationId, cancellationToken)
                ?? throw new InvalidOperationException("Transferência não encontrada.");
            if (operation.State == TransferOperationState.Completed)
                return new TransferActionResult(true, false, operation.Id, "Transferência já concluída.");
            if (operation.State is TransferOperationState.Cancelled or TransferOperationState.Failed)
                return new TransferActionResult(false, false, operation.Id, "Esta transferência não pode mais ser concluída.");
            var entity = await LoadRecordAsync(db, operation.RecordKind, operation.RecordId, cancellationToken)
                ?? throw new InvalidOperationException("O registro local da transferência não foi encontrado.");
            originalJson = operation.SnapshotJson;
            destinationJson = await SerializeRecordAsync(db, operation.RecordKind, entity, cancellationToken);
        }

        await using var accountOperations = await (operationCoordinator ?? new GoogleAccountOperationCoordinator())
            .AcquireAsync(new[] { operation.SourceAccountId, operation.DestinationAccountId }.Where(id => id.HasValue).Select(id => id!.Value), cancellationToken);

        // Reload state after obtaining the per-account lease. Sync, account removal and another
        // transfer cannot race the remote validation/apply/delete sequence.
        using (var db = vaultSession.CreateDbContext())
        {
            operation = await db.RecordTransferOperations.AsNoTracking().FirstAsync(o => o.Id == operationId, cancellationToken);
            var entity = await LoadRecordAsync(db, operation.RecordKind, operation.RecordId, cancellationToken)
                ?? throw new InvalidOperationException("O registro local da transferência não foi encontrado.");
            originalJson = operation.SnapshotJson;
            destinationJson = await SerializeRecordAsync(db, operation.RecordKind, entity, cancellationToken);
        }

        if (operation.State != TransferOperationState.DestinationApplied)
        {
            var validation = await remoteTransferPort.ReceiveAndValidateAsync(
                operation, originalJson, destinationJson, proceedDespitePossibleDuplicate, cancellationToken);
            if (!validation.CanProceed || validation.PossibleDuplicate && !proceedDespitePossibleDuplicate)
            {
                using var validationDb = vaultSession.CreateDbContext();
                var current = await validationDb.RecordTransferOperations.FirstAsync(o => o.Id == operationId, cancellationToken);
                current.State = TransferOperationState.Conflict;
                current.SourceRemoteVersion = validation.SourceVersion;
                if (current.DestinationCandidatesBeforeApplyJson is null && validation.DestinationCandidateIds is not null)
                    current.DestinationCandidatesBeforeApplyJson = JsonSerializer.Serialize(validation.DestinationCandidateIds, JsonOptions);
                current.LastError = validation.Message ?? (validation.PossibleDuplicate
                    ? "Foi encontrada uma possível correspondência no destino; confirme se deseja continuar."
                    : "Validação remota bloqueou a transferência.");
                current.UpdatedAtUtc = timeProvider.GetUtcNow();
                await validationDb.SaveChangesAsync(cancellationToken);
                return new TransferActionResult(false, validation.PossibleDuplicate, operationId, current.LastError);
            }

            if (operation.DestinationCandidatesBeforeApplyJson is null && validation.DestinationCandidateIds is not null)
                operation.DestinationCandidatesBeforeApplyJson = JsonSerializer.Serialize(validation.DestinationCandidateIds, JsonOptions);

            if (validation.SourceChanged)
            {
                using var conflictDb = vaultSession.CreateDbContext();
                var current = await conflictDb.RecordTransferOperations.FirstAsync(o => o.Id == operationId, cancellationToken);
                current.State = TransferOperationState.Conflict;
                current.SourceRemoteVersion = validation.SourceVersion;
                if (current.DestinationCandidatesBeforeApplyJson is null && validation.DestinationCandidateIds is not null)
                    current.DestinationCandidatesBeforeApplyJson = JsonSerializer.Serialize(validation.DestinationCandidateIds, JsonOptions);
                current.LastError = validation.Message ?? "O registro de origem mudou na nuvem. Sincronize e revise antes de tentar a transferência novamente.";
                current.UpdatedAtUtc = timeProvider.GetUtcNow();
                await conflictDb.SaveChangesAsync(cancellationToken);
                return new TransferActionResult(false, false, operationId, current.LastError);
            }
        }
        else
        {
            var revalidation = await remoteTransferPort.ReceiveAndValidateAsync(
                operation, originalJson, destinationJson, proceedDespitePossibleDuplicate: true, cancellationToken);
            if (!revalidation.CanProceed || revalidation.SourceChanged)
            {
                using var conflictDb = vaultSession.CreateDbContext();
                var current = await conflictDb.RecordTransferOperations.FirstAsync(o => o.Id == operationId, cancellationToken);
                current.State = TransferOperationState.Conflict;
                current.SourceRemoteVersion = revalidation.SourceVersion;
                current.LastError = revalidation.Message ?? "A origem mudou após a cópia ao destino; revise antes de remover a origem.";
                current.UpdatedAtUtc = timeProvider.GetUtcNow();
                await conflictDb.SaveChangesAsync(cancellationToken);
                return new TransferActionResult(false, false, operationId, current.LastError);
            }

            if (!string.Equals(ComparableContent(operation.RecordKind, destinationJson),
                                ComparableContent(operation.RecordKind, operation.DestinationSnapshotJson ?? operation.SnapshotJson),
                                StringComparison.Ordinal))
            {
                try
                {
                    await MarkDestinationAttemptAsync(operationId, validation, cancellationToken);
                    operation.DestinationApplyAttemptedAtUtc ??= timeProvider.GetUtcNow();
                    operation.DestinationApplyAttemptCount++;
                    var refreshed = await remoteTransferPort.ApplyDestinationAsync(operation, destinationJson, cancellationToken);
                    using var refreshDb = vaultSession.CreateDbContext();
                    var current = await refreshDb.RecordTransferOperations.FirstAsync(o => o.Id == operationId, cancellationToken);
                    current.DestinationRemoteRecordId = refreshed.DestinationRecordId;
                    current.DestinationRemoteVersion = refreshed.DestinationVersion;
                    current.DestinationSnapshotJson = destinationJson;
                    current.LastError = null;
                    current.UpdatedAtUtc = timeProvider.GetUtcNow();
                    await refreshDb.SaveChangesAsync(cancellationToken);
                    operation = current;
                }
                catch (Exception ex)
                {
                    using var failedDb = vaultSession.CreateDbContext();
                    var failed = await failedDb.RecordTransferOperations.FirstAsync(o => o.Id == operationId, cancellationToken);
                    failed.State = TransferOperationState.DestinationApplied;
                    failed.LastError = ex.Message;
                    failed.UpdatedAtUtc = timeProvider.GetUtcNow();
                    await failedDb.SaveChangesAsync(cancellationToken);
                    return new TransferActionResult(false, false, operationId, "As alterações mais recentes ainda não chegaram ao destino. A origem permanece preservada.");
                }
            }
        }

        if (operation.State != TransferOperationState.DestinationApplied)
        {
            try
            {
                if (operation.DestinationApplyAttemptedAtUtc is null)
                {
                    await MarkDestinationAttemptAsync(operationId, validation: null, cancellationToken);
                    operation.DestinationApplyAttemptedAtUtc = timeProvider.GetUtcNow();
                    operation.DestinationApplyAttemptCount++;
                }
                var copied = await remoteTransferPort.ApplyDestinationAsync(operation, destinationJson, cancellationToken);
                using var stageDb = vaultSession.CreateDbContext();
                var staged = await stageDb.RecordTransferOperations.FirstAsync(o => o.Id == operationId, cancellationToken);
                staged.DestinationRemoteVersion = copied.DestinationVersion;
                staged.DestinationRemoteRecordId = copied.DestinationRecordId;
                staged.DestinationSnapshotJson = destinationJson;
                staged.SourceRemoteVersion ??= operation.SourceRemoteVersion;
                staged.State = TransferOperationState.DestinationApplied;
                staged.LastError = null;
                staged.UpdatedAtUtc = timeProvider.GetUtcNow();
                // Destination identifiers are also persisted so a retry never creates a second copy.
                await stageDb.SaveChangesAsync(cancellationToken);
                operation = staged;
            }
            catch (Exception ex)
            {
                using var failedDb = vaultSession.CreateDbContext();
                var failed = await failedDb.RecordTransferOperations.FirstAsync(o => o.Id == operationId, cancellationToken);
                failed.State = TransferOperationState.ReadyToApply;
                failed.LastError = ex.Message;
                failed.State = TransferOperationState.Conflict;
                failed.UpdatedAtUtc = timeProvider.GetUtcNow();
                await failedDb.SaveChangesAsync(cancellationToken);
                return new TransferActionResult(false, false, operationId, "A cópia de destino falhou. A origem foi preservada; tente novamente após corrigir a conexão ou credencial.");
            }
        }

        try
        {
            await remoteTransferPort.DeleteOriginAsync(operation, originalJson, cancellationToken);
        }
        catch (Exception ex)
        {
            using var retryDb = vaultSession.CreateDbContext();
            var retry = await retryDb.RecordTransferOperations.FirstAsync(o => o.Id == operationId, cancellationToken);
            retry.State = TransferOperationState.DestinationApplied;
            retry.LastError = ex.Message;
            retry.UpdatedAtUtc = timeProvider.GetUtcNow();
            await retryDb.SaveChangesAsync(cancellationToken);
            return new TransferActionResult(false, false, operationId, "O destino foi confirmado, mas a remoção da origem falhou. O Meridian manterá o diário para repetir com segurança.");
        }

        using (var finalDb = vaultSession.CreateDbContext())
        {
            await using var tx = await finalDb.Database.BeginTransactionAsync(cancellationToken);
            var finalOperation = await finalDb.RecordTransferOperations.FirstAsync(o => o.Id == operationId, cancellationToken);
            var entity = await LoadRecordAsync(finalDb, finalOperation.RecordKind, finalOperation.RecordId, cancellationToken)
                ?? throw new InvalidOperationException("Registro desapareceu antes de finalizar a transferência.");
            await FinalizeRecordAsync(finalDb, finalOperation, entity, cancellationToken);
            finalOperation.State = TransferOperationState.Completed;
            finalOperation.CompletedAtUtc = timeProvider.GetUtcNow();
            finalOperation.UpdatedAtUtc = finalOperation.CompletedAtUtc.Value;
            finalOperation.LastError = null;
            await finalDb.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
        }
        return new TransferActionResult(true, false, operationId, "Transferência concluída: destino confirmado e origem removida.");
    }

    private async Task<Guid?> GetOwnerAsync(TransferRecordKind kind, Guid recordId, CancellationToken cancellationToken)
    {
        using var db = vaultSession.CreateDbContext();
        var loaded = await LoadRecordAsync(db, kind, recordId, cancellationToken);
        return (loaded as MeridianDesk.Core.Contexts.IOwnedRecord)?.OwnerAccountId;
    }

    private async Task MarkDestinationAttemptAsync(Guid operationId, GoogleTransferValidation? validation, CancellationToken cancellationToken)
    {
        using var db = vaultSession.CreateDbContext();
        var operation = await db.RecordTransferOperations.FirstAsync(o => o.Id == operationId, cancellationToken);
        operation.DestinationApplyAttemptedAtUtc ??= timeProvider.GetUtcNow();
        operation.DestinationApplyAttemptCount++;
        if (validation?.DestinationCandidateIds is not null)
            operation.DestinationCandidatesBeforeApplyJson ??= JsonSerializer.Serialize(validation.DestinationCandidateIds, JsonOptions);
        operation.UpdatedAtUtc = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<TransferCancellationPreview> PreviewCancellationAsync(Guid operationId, CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        var operation = await db.RecordTransferOperations.FirstAsync(o => o.Id == operationId, cancellationToken);
        var current = await LoadRecordAsync(db, operation.RecordKind, operation.RecordId, cancellationToken)
            ?? throw new InvalidOperationException("O registro local da transferência não foi encontrado.");
        var currentJson = await SerializeRecordAsync(db, operation.RecordKind, current, cancellationToken);
        return new TransferCancellationPreview(
            operation.Id,
            operation.State,
            !string.Equals(ComparableContent(operation.RecordKind, currentJson), ComparableContent(operation.RecordKind, operation.SnapshotJson), StringComparison.Ordinal),
            operation.SnapshotJson,
            currentJson);
    }

    public async Task<TransferActionResult> CancelAsync(
        Guid operationId,
        bool discardEditedDestinationData,
        CancellationToken cancellationToken = default)
    {
        var preview = await PreviewCancellationAsync(operationId, cancellationToken);
        if (preview.LocalEditsWouldBeDiscarded && !discardEditedDestinationData)
            return new TransferActionResult(false, true, operationId, "A transferência tem alterações no destino local. Revise a prévia e confirme o descarte dessas alterações.");
        if (preview.State is not (TransferOperationState.Deferred or TransferOperationState.Conflict or TransferOperationState.ReadyToApply or TransferOperationState.DestinationApplied))
            return new TransferActionResult(false, false, operationId, "Esta transferência não pode ser cancelada no estado atual.");

        if (preview.State == TransferOperationState.DestinationApplied)
        {
            await remoteTransferPort.RollbackDestinationAsync(
                await LoadOperationAsync(operationId, cancellationToken), cancellationToken);
        }

        using var db = vaultSession.CreateDbContext();
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        var operation = await db.RecordTransferOperations.FirstAsync(o => o.Id == operationId, cancellationToken);
        var restored = await RestoreRecordAsync(db, operation.RecordKind, operation.SnapshotJson, cancellationToken);
        if (restored is null) return new TransferActionResult(false, false, operationId, "A cópia original não pôde ser restaurada; transferência preservada para auditoria.");
        operation.State = TransferOperationState.Cancelled;
        operation.CompletedAtUtc = timeProvider.GetUtcNow();
        operation.UpdatedAtUtc = operation.CompletedAtUtc.Value;
        operation.LastError = null;
        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return new TransferActionResult(true, false, operationId, "Transferência cancelada; o registro original foi restaurado e as alterações do destino foram descartadas.");
    }

    private async Task<TransferActionResult> CreateOperationWithoutChangingOwnerAsync(
        TransferRecordKind kind,
        Guid recordId,
        Guid? destinationAccountId,
        Guid? destinationContainerId,
        CancellationToken cancellationToken)
    {
        using var db = vaultSession.CreateDbContext();
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        var loaded = await LoadRecordAsync(db, kind, recordId, cancellationToken);
        if (loaded is null) return new TransferActionResult(false, false, null, "Registro não encontrado.");
        var record = (MeridianDesk.Core.Contexts.IOwnedRecord)loaded;
        if (record.OwnerAccountId == destinationAccountId)
            return new TransferActionResult(false, false, null, "O registro já pertence ao destino selecionado.");
        var containerError = await ValidateDestinationContainerAsync(db, kind, destinationAccountId, destinationContainerId, cancellationToken);
        if (containerError is not null) return new TransferActionResult(false, false, null, containerError);
        if (loaded is ScheduleEvent ev && ev.RecurringEventId is not null)
            return new TransferActionResult(false, false, null, "Esta primeira versão bloqueia a transferência de eventos recorrentes para preservar a série.");

        var now = timeProvider.GetUtcNow();
        var operation = new RecordTransferOperation
        {
            RecordKind = kind,
            RecordId = recordId,
            SourceAccountId = record.OwnerAccountId,
            DestinationAccountId = destinationAccountId,
            DestinationContainerId = destinationContainerId,
            State = TransferOperationState.ReadyToApply,
            SnapshotJson = await SerializeRecordAsync(db, kind, loaded, cancellationToken),
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
        db.RecordTransferOperations.Add(operation);
        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return new TransferActionResult(true, false, operation.Id, "Transferência online preparada; o serviço validará a origem e o destino antes de efetuar alterações remotas.");
    }

    private async Task<RecordTransferOperation> LoadOperationAsync(Guid id, CancellationToken cancellationToken)
    {
        using var db = vaultSession.CreateDbContext();
        return await db.RecordTransferOperations.AsNoTracking().FirstAsync(o => o.Id == id, cancellationToken);
    }

    private async Task FinalizeRecordAsync(MeridianDeskDbContext db, RecordTransferOperation operation, object entity, CancellationToken cancellationToken)
    {
        var owned = (MeridianDesk.Core.Contexts.IOwnedRecord)entity;
        owned.OwnerAccountId = operation.DestinationAccountId;
        switch (entity)
        {
            case ScheduleEvent ev:
                ev.CalendarSourceId = operation.DestinationContainerId;
                ev.ExternalEventId = operation.DestinationRemoteRecordId;
                ev.RemoteETag = operation.DestinationRemoteVersion;
                ev.SyncState = SyncState.Synced;
                break;
            case TodoTask task:
                task.TaskListSourceId = operation.DestinationContainerId;
                task.ExternalTaskId = operation.DestinationRemoteRecordId;
                task.RemoteETag = operation.DestinationRemoteVersion;
                task.SyncState = SyncState.Synced;
                foreach (var segment in await db.FocusTimeSegments.Where(s => s.TaskId == task.Id).ToListAsync(cancellationToken))
                {
                    segment.OwnerAccountId = operation.DestinationAccountId;
                }
                break;
            case Person person:
            {
                var sourceExternal = operation.SourceAccountId?.ToString();
                if (sourceExternal is not null)
                {
                    db.PersonProvenances.RemoveRange(person.Provenances.Where(p => p.SourceKind == ContactSourceKind.GooglePeople && p.ExternalAccountId == sourceExternal));
                }
                if (operation.DestinationAccountId is Guid destination)
                {
                    person.Provenances.Add(new PersonProvenance
                    {
                        PersonId = person.Id,
                        SourceKind = ContactSourceKind.GooglePeople,
                        ExternalAccountId = destination.ToString(),
                        ExternalRecordId = operation.DestinationRemoteRecordId ?? string.Empty,
                        RemoteETag = operation.DestinationRemoteVersion,
                        BaseSnapshotJson = ContactAuditSnapshot.FromPerson(person).Serialize(),
                        SyncState = SyncState.Synced,
                        LastSyncedAtUtc = timeProvider.GetUtcNow()
                    });
                }
                break;
            }
        }
    }

    private static async Task<string?> ValidateDestinationContainerAsync(
        MeridianDeskDbContext db,
        TransferRecordKind kind,
        Guid? destinationAccountId,
        Guid? destinationContainerId,
        CancellationToken cancellationToken)
    {
        if (destinationAccountId is null) return destinationContainerId is null ? null : "Destino Local não aceita contêiner Google.";
        if (kind == TransferRecordKind.Event)
        {
            if (destinationContainerId is null) return "Selecione uma agenda do destino antes de transferir o evento.";
            return await db.CalendarSources.AnyAsync(c => c.Id == destinationContainerId && c.ConnectedAccountId == destinationAccountId && !c.IsReadOnly, cancellationToken)
                ? null : "Agenda de destino indisponível ou somente leitura.";
        }
        if (kind == TransferRecordKind.Task)
        {
            if (destinationContainerId is null) return "Selecione uma lista de tarefas do destino antes de transferir.";
            return await db.TaskListSources.AnyAsync(l => l.Id == destinationContainerId && l.ConnectedAccountId == destinationAccountId, cancellationToken)
                ? null : "Lista de destino não pertence à conta selecionada.";
        }
        if (kind == TransferRecordKind.Note)
        {
            if (destinationContainerId is null) return "Selecione um agrupamento do destino antes de transferir a nota.";
            return await db.NoteGroups.AnyAsync(g => g.Id == destinationContainerId && g.OwnerAccountId == destinationAccountId, cancellationToken)
                ? null : "Agrupamento de destino não pertence à conta selecionada.";
        }
        return await db.ConnectedAccounts.AnyAsync(a => a.Id == destinationAccountId, cancellationToken)
            ? null : "Conta de destino não está conectada.";
    }

    private async Task ChangeOwnerAsync(
        MeridianDeskDbContext db,
        TransferRecordKind kind,
        object entity,
        Guid? destinationAccountId,
        Guid? destinationContainerId,
        CancellationToken cancellationToken)
    {
        ((MeridianDesk.Core.Contexts.IOwnedRecord)entity).OwnerAccountId = destinationAccountId;
        if (entity is ScheduleEvent ev) ev.CalendarSourceId = destinationContainerId;
        if (entity is TodoTask task)
        {
            task.TaskListSourceId = destinationContainerId;
            foreach (var segment in await db.FocusTimeSegments.Where(s => s.TaskId == task.Id).ToListAsync(cancellationToken))
            {
                segment.OwnerAccountId = destinationAccountId;
                segment.SyncState = SyncState.Pending;
            }
        }
        if (entity is NoteItem note) note.GroupId = destinationContainerId;
        if (entity is SubscriptionItem subscription)
        {
            foreach (var item in await db.SubscriptionNotes.Where(n => n.SubscriptionItemId == subscription.Id).ToListAsync(cancellationToken))
            {
                item.OwnerAccountId = destinationAccountId;
            }
        }
    }

    private static async Task<object?> LoadRecordAsync(MeridianDeskDbContext db, TransferRecordKind kind, Guid id, CancellationToken cancellationToken) => kind switch
    {
        TransferRecordKind.Contact => await db.People.Include(p => p.Phones).Include(p => p.Emails).Include(p => p.Addresses).Include(p => p.SocialProfiles).Include(p => p.Provenances).FirstOrDefaultAsync(x => x.Id == id, cancellationToken),
        TransferRecordKind.Event => await db.ScheduleEvents.FirstOrDefaultAsync(x => x.Id == id, cancellationToken),
        TransferRecordKind.Task => await db.TodoTasks.FirstOrDefaultAsync(x => x.Id == id, cancellationToken),
        TransferRecordKind.Finance => await db.FinancialObligations.FirstOrDefaultAsync(x => x.Id == id, cancellationToken),
        TransferRecordKind.Subscription => await db.Subscriptions.Include(x => x.History).FirstOrDefaultAsync(x => x.Id == id, cancellationToken),
        TransferRecordKind.Note => await db.Notes.FirstOrDefaultAsync(x => x.Id == id, cancellationToken),
        _ => null
    };

    private static Task<string> SerializeRecordAsync(MeridianDeskDbContext db, TransferRecordKind kind, object entity, CancellationToken cancellationToken) =>
        Task.FromResult(JsonSerializer.Serialize(entity, JsonOptions));

    private static async Task<object?> RestoreRecordAsync(MeridianDeskDbContext db, TransferRecordKind kind, string json, CancellationToken cancellationToken)
    {
        switch (kind)
        {
            case TransferRecordKind.Contact:
            {
                var saved = JsonSerializer.Deserialize<Person>(json, JsonOptions);
                if (saved is null) return null;
                var current = await db.People.Include(p => p.Phones).Include(p => p.Emails).Include(p => p.Addresses).Include(p => p.SocialProfiles).Include(p => p.Provenances).FirstOrDefaultAsync(p => p.Id == saved.Id, cancellationToken);
                if (current is null) db.People.Add(saved);
                else
                {
                    db.Entry(current).CurrentValues.SetValues(saved);
                    db.PersonPhones.RemoveRange(current.Phones);
                    db.PersonEmails.RemoveRange(current.Emails);
                    db.PersonAddresses.RemoveRange(current.Addresses);
                    db.PersonSocialProfiles.RemoveRange(current.SocialProfiles);
                    db.PersonProvenances.RemoveRange(current.Provenances);
                    current.Phones = saved.Phones;
                    current.Emails = saved.Emails;
                    current.Addresses = saved.Addresses;
                    current.SocialProfiles = saved.SocialProfiles;
                    current.Provenances = saved.Provenances;
                }
                return saved;
            }
            case TransferRecordKind.Event:
            {
                var saved = JsonSerializer.Deserialize<ScheduleEvent>(json, JsonOptions);
                if (saved is null) return null;
                var current = await db.ScheduleEvents.FirstOrDefaultAsync(x => x.Id == saved.Id, cancellationToken);
                if (current is null) db.ScheduleEvents.Add(saved); else db.Entry(current).CurrentValues.SetValues(saved);
                return saved;
            }
            case TransferRecordKind.Task:
            {
                var saved = JsonSerializer.Deserialize<TodoTask>(json, JsonOptions);
                if (saved is null) return null;
                var current = await db.TodoTasks.FirstOrDefaultAsync(x => x.Id == saved.Id, cancellationToken);
                if (current is null) db.TodoTasks.Add(saved); else db.Entry(current).CurrentValues.SetValues(saved);
                foreach (var segment in await db.FocusTimeSegments.Where(s => s.TaskId == saved.Id).ToListAsync(cancellationToken))
                {
                    segment.OwnerAccountId = saved.OwnerAccountId;
                }
                return saved;
            }
            case TransferRecordKind.Finance:
            {
                var saved = JsonSerializer.Deserialize<FinancialObligation>(json, JsonOptions);
                if (saved is null) return null;
                var current = await db.FinancialObligations.FirstOrDefaultAsync(x => x.Id == saved.Id, cancellationToken);
                if (current is null) db.FinancialObligations.Add(saved); else db.Entry(current).CurrentValues.SetValues(saved);
                return saved;
            }
            case TransferRecordKind.Subscription:
            {
                var saved = JsonSerializer.Deserialize<SubscriptionItem>(json, JsonOptions);
                if (saved is null) return null;
                var current = await db.Subscriptions.FirstOrDefaultAsync(x => x.Id == saved.Id, cancellationToken);
                if (current is null) db.Subscriptions.Add(saved); else db.Entry(current).CurrentValues.SetValues(saved);
                return saved;
            }
            case TransferRecordKind.Note:
            {
                var saved = JsonSerializer.Deserialize<NoteItem>(json, JsonOptions);
                if (saved is null) return null;
                var current = await db.Notes.FirstOrDefaultAsync(x => x.Id == saved.Id, cancellationToken);
                if (current is null) db.Notes.Add(saved); else db.Entry(current).CurrentValues.SetValues(saved);
                return saved;
            }
            default: return null;
        }
    }

    private static string ComparableContent(TransferRecordKind kind, string json)
    {
        using var document = JsonDocument.Parse(json);
        var properties = document.RootElement.EnumerateObject()
            .Where(p => p.Name is not "ownerAccountId" and not "calendarSourceId" and not "taskListSourceId")
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .ToDictionary(p => p.Name, p => p.Value.Clone());
        return JsonSerializer.Serialize(properties, JsonOptions);
    }
}
