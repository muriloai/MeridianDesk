using System.Text.Json;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Subscriptions;
using MeridianDesk.Core.Notes;
using MeridianDesk.Core.Sync;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Vault;
using MeridianDesk.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Integrations.Google;

/// <summary>
/// Journals owner changes separately from ordinary edits. The remote port must implement idempotent
/// writes and revalidate source versions at deletion time; no partial clone is treated as complete.
/// </summary>
public sealed class GoogleRecordTransferService(
    IVaultSession vaultSession,
    IGoogleRecordTransferPort remoteTransferPort,
    TimeProvider timeProvider,
    AccountOperationCoordinator? operationCoordinator = null,
    TransferDiagnosticLog? diagnosticLog = null,
    RecordMutationCoordinator? mutationCoordinator = null) : IRecordTransferService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly AccountOperationCoordinator _operationCoordinator = operationCoordinator ?? new AccountOperationCoordinator();
    private readonly TransferDiagnosticLog _diagnosticLog = diagnosticLog ?? new TransferDiagnosticLog();
    private readonly RecordMutationCoordinator _mutationCoordinator = mutationCoordinator ?? new RecordMutationCoordinator();

    public async Task<TransferActionResult> StartDeferredAsync(
        TransferRecordKind kind,
        Guid recordId,
        Guid? destinationAccountId,
        Guid? destinationContainerId,
        CancellationToken cancellationToken = default)
    {
        var correlation = new RecordTransferOperation { RecordKind = kind, RecordId = recordId, State = TransferOperationState.Deferred };
        try
        {
            var sourceOwnerForLock = await GetOwnerAsync(kind, recordId, cancellationToken);
            await using var accountOperations = await _operationCoordinator
                .AcquireAsync(new[] { destinationAccountId, sourceOwnerForLock }.Where(id => id.HasValue).Select(id => id!.Value), cancellationToken);
            await using var recordMutation = await AcquireTransferRecordMutationAsync(kind, recordId, null, destinationContainerId, cancellationToken);
            using var db = vaultSession.CreateDbContext();
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
            var loaded = await LoadRecordAsync(db, kind, recordId, cancellationToken);
            if (loaded is null)
                return new TransferActionResult(false, false, null, "Registro não encontrado.");
            if (await db.GoogleRecordDeletionOperations.AnyAsync(item => item.RecordKind == kind && item.RecordId == recordId &&
                    item.State != GoogleRecordDeletionState.Completed && item.State != GoogleRecordDeletionState.Cancelled, cancellationToken))
                return new TransferActionResult(false, false, null, "Este registro tem uma exclusão Google pendente. Resolva-a na Auditoria antes de transferir o dono.");
            var record = (MeridianDesk.Core.Contexts.IOwnedRecord)loaded;
            if (record.OwnerAccountId == destinationAccountId)
                return new TransferActionResult(false, false, null, "O registro já pertence ao destino selecionado.");
            var containerError = await ValidateDestinationContainerAsync(db, kind, destinationAccountId, destinationContainerId, cancellationToken);
            if (containerError is not null)
                return new TransferActionResult(false, false, null, containerError);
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
            correlation = operation;
            operation.SourceBundleJson = await SerializePrivateBundleAsync(db, operation, loaded, cancellationToken);
            db.RecordTransferOperations.Add(operation);
            await ChangeOwnerAsync(db, kind, loaded, destinationAccountId, destinationContainerId, cancellationToken);
            operation.DestinationSnapshotJson = await SerializeRecordAsync(db, kind, loaded, cancellationToken);
            operation.DestinationBundleJson = await SerializePrivateBundleAsync(db, operation, loaded, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            var deferredMessage = kind == TransferRecordKind.Finance
                ? "Transferência registrada. O pacote inclui a compra, todas as obrigações e pagamentos relacionados; a conta de pagamento de destino foi mapeada. A cópia remota continua pendente."
                : "Transferência registrada no cofre. A cópia de destino e a remoção aplicável da origem continuam pendentes.";
            return new TransferActionResult(true, false, operation.Id, deferredMessage);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            var failure = await DescribeFailureAsync(correlation, "iniciar-transferencia-local", ex, cancellationToken);
            return new TransferActionResult(false, false, correlation.Id, failure);
        }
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
        if (!start.Succeeded || start.OperationId is null)
            return start;
        return await CompleteOnlineAsync(start.OperationId.Value, proceedDespitePossibleDuplicate, cancellationToken);
    }

    public async Task<TransferActionResult> CompleteOnlineAsync(
        Guid operationId,
        bool proceedDespitePossibleDuplicate = false,
        CancellationToken cancellationToken = default)
    {
        var diagnosticOp = new RecordTransferOperation { Id = operationId };
        try
        {
            RecordTransferOperation operation;
            string originalJson;
            string destinationJson;
            using (var db = vaultSession.CreateDbContext())
            {
                operation = await db.RecordTransferOperations.FirstOrDefaultAsync(o => o.Id == operationId, cancellationToken)
                    ?? throw new InvalidOperationException("Transferência não encontrada.");
                diagnosticOp = operation;
                if (operation.State == TransferOperationState.Completed)
                    return new TransferActionResult(true, false, operation.Id, "Transferência já concluída.");
                if (operation.State is TransferOperationState.Cancelled or TransferOperationState.Failed)
                    return new TransferActionResult(false, false, operation.Id, "Esta transferência não pode mais ser concluída.");
                var entity = await LoadRecordAsync(db, operation.RecordKind, operation.RecordId, cancellationToken)
                    ?? throw new InvalidOperationException("O registro local da transferência não foi encontrado.");
                originalJson = operation.SnapshotJson;
                destinationJson = await SerializeRecordAsync(db, operation.RecordKind, entity, cancellationToken);
            }

            await using var accountOperations = await _operationCoordinator
                .AcquireAsync(new[] { operation.SourceAccountId, operation.DestinationAccountId }.Where(id => id.HasValue).Select(id => id!.Value), cancellationToken);
            await using var recordMutation = await AcquireTransferRecordMutationAsync(
                operation.RecordKind, operation.RecordId, operation.SnapshotJson, operation.DestinationContainerId, cancellationToken);

            // Reload state after obtaining the per-account lease. Sync, account removal and another
            // transfer cannot race the remote validation/apply/delete sequence.
            using (var db = vaultSession.CreateDbContext())
            {
                operation = await db.RecordTransferOperations.AsNoTracking().FirstAsync(o => o.Id == operationId, cancellationToken);
                diagnosticOp = operation;
                if (operation.State == TransferOperationState.Completed)
                    return new TransferActionResult(true, false, operation.Id, "Transferência já concluída.");
                if (operation.State is TransferOperationState.Cancelled or TransferOperationState.Failed)
                    return new TransferActionResult(false, false, operation.Id, "Esta transferência não pode mais ser concluída.");
                if (await db.GoogleRecordDeletionOperations.AnyAsync(item => item.RecordKind == operation.RecordKind && item.RecordId == operation.RecordId &&
                        item.State != GoogleRecordDeletionState.Completed && item.State != GoogleRecordDeletionState.Cancelled, cancellationToken))
                    return new TransferActionResult(false, false, operation.Id, "Este registro tem uma exclusão Google pendente. Resolva-a na Auditoria antes de continuar a transferência.");
                var entity = await LoadRecordAsync(db, operation.RecordKind, operation.RecordId, cancellationToken)
                    ?? throw new InvalidOperationException("O registro local da transferência não foi encontrado.");
                originalJson = operation.SnapshotJson;
                destinationJson = await SerializeRecordAsync(db, operation.RecordKind, entity, cancellationToken);
            }

            GoogleTransferValidation? destinationValidation = null;
            if (operation.State != TransferOperationState.DestinationApplied)
            {
                GoogleTransferValidation validation;
                try
                {
                    validation = await remoteTransferPort.ReceiveAndValidateAsync(
                        operation, originalJson, destinationJson, proceedDespitePossibleDuplicate, cancellationToken);
                }
                catch (Exception ex)
                {
                    return await SaveTransferFailureAsync(operationId, operation, "validar-origem-destino", ex, cancellationToken);
                }
                destinationValidation = validation;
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
            else if (!operation.SourceDeleteConfirmed && !operation.SourceDeleteAttemptedAtUtc.HasValue)
            {
                GoogleTransferValidation revalidation;
                try
                {
                    revalidation = await remoteTransferPort.ReceiveAndValidateAsync(
                        operation, originalJson, destinationJson, proceedDespitePossibleDuplicate: true, cancellationToken);
                }
                catch (Exception ex)
                {
                    return await SaveTransferFailureAsync(operationId, operation, "revalidar-origem-destino", ex, cancellationToken);
                }
                destinationValidation = revalidation;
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
                        await MarkDestinationAttemptAsync(operationId, destinationValidation, cancellationToken);
                        operation.DestinationApplyAttemptedAtUtc ??= timeProvider.GetUtcNow();
                        var refreshed = await remoteTransferPort.ApplyDestinationAsync(operation, destinationJson, cancellationToken);
                        using var refreshDb = vaultSession.CreateDbContext();
                        var current = await refreshDb.RecordTransferOperations.FirstAsync(o => o.Id == operationId, cancellationToken);
                        current.DestinationRemoteRecordId = refreshed.DestinationRecordId;
                        current.DestinationRemoteVersion = refreshed.DestinationVersion;
                        current.DestinationSnapshotJson = destinationJson;
                        var refreshedEntity = await LoadRecordAsync(refreshDb, current.RecordKind, current.RecordId, cancellationToken);
                        if (refreshedEntity is not null)
                            current.DestinationBundleJson = await SerializePrivateBundleAsync(refreshDb, current, refreshedEntity, cancellationToken);
                        current.LastError = null;
                        current.UpdatedAtUtc = timeProvider.GetUtcNow();
                        await refreshDb.SaveChangesAsync(cancellationToken);
                        operation = current;
                    }
                    catch (Exception ex)
                    {
                        var failure = await DescribeFailureAsync(operation, "atualizar-destino", ex, cancellationToken);
                        using var failedDb = vaultSession.CreateDbContext();
                        var failed = await failedDb.RecordTransferOperations.FirstAsync(o => o.Id == operationId, cancellationToken);
                        failed.State = TransferOperationState.DestinationApplied;
                        failed.LastError = failure;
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
                    await MarkDestinationAttemptAsync(operationId, destinationValidation, cancellationToken);
                    var copied = await remoteTransferPort.ApplyDestinationAsync(operation, destinationJson, cancellationToken);
                    using var stageDb = vaultSession.CreateDbContext();
                    var staged = await stageDb.RecordTransferOperations.FirstAsync(o => o.Id == operationId, cancellationToken);
                    staged.DestinationRemoteVersion = copied.DestinationVersion;
                    staged.DestinationRemoteRecordId = copied.DestinationRecordId;
                    staged.DestinationSnapshotJson = destinationJson;
                    var stagedEntity = await LoadRecordAsync(stageDb, staged.RecordKind, staged.RecordId, cancellationToken);
                    if (stagedEntity is not null)
                        staged.DestinationBundleJson = await SerializePrivateBundleAsync(stageDb, staged, stagedEntity, cancellationToken);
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
                    var failure = await DescribeFailureAsync(operation, "criar-destino", ex, cancellationToken);
                    using var failedDb = vaultSession.CreateDbContext();
                    var failed = await failedDb.RecordTransferOperations.FirstAsync(o => o.Id == operationId, cancellationToken);
                    failed.State = TransferOperationState.ReadyToApply;
                    failed.LastError = failure;
                    failed.State = TransferOperationState.Conflict;
                    failed.UpdatedAtUtc = timeProvider.GetUtcNow();
                    await failedDb.SaveChangesAsync(cancellationToken);
                    return new TransferActionResult(false, false, operationId, failure);
                }
            }

            // The editor and Dock remain usable while a transfer is pending. If the record changed
            // during the remote copy, bring that newer state to the destination before deleting source.
            using (var freshnessDb = vaultSession.CreateDbContext())
            {
                var currentEntity = await LoadRecordAsync(freshnessDb, operation.RecordKind, operation.RecordId, cancellationToken)
                    ?? throw new InvalidOperationException("O registro local da transferência não foi encontrado.");
                var latestJson = await SerializeRecordAsync(freshnessDb, operation.RecordKind, currentEntity, cancellationToken);
                var stagedJson = operation.DestinationSnapshotJson ?? operation.SnapshotJson;
                if (!string.Equals(ComparableContent(operation.RecordKind, latestJson),
                                   ComparableContent(operation.RecordKind, stagedJson), StringComparison.Ordinal))
                {
                    try
                    {
                        await MarkDestinationAttemptAsync(operationId, validation: null, cancellationToken);
                        var refreshed = await remoteTransferPort.ApplyDestinationAsync(operation, latestJson, cancellationToken);
                        using var refreshedDb = vaultSession.CreateDbContext();
                        var current = await refreshedDb.RecordTransferOperations.FirstAsync(o => o.Id == operationId, cancellationToken);
                        current.DestinationRemoteRecordId = refreshed.DestinationRecordId ?? current.DestinationRemoteRecordId;
                        current.DestinationRemoteVersion = refreshed.DestinationVersion ?? current.DestinationRemoteVersion;
                        current.DestinationSnapshotJson = latestJson;
                        var refreshedEntity = await LoadRecordAsync(refreshedDb, current.RecordKind, current.RecordId, cancellationToken);
                        if (refreshedEntity is not null)
                            current.DestinationBundleJson = await SerializePrivateBundleAsync(refreshedDb, current, refreshedEntity, cancellationToken);
                        current.LastError = "O registro foi alterado durante a transferência. A versão atual chegou ao destino; confirme novamente para concluir a remoção da origem.";
                        current.UpdatedAtUtc = timeProvider.GetUtcNow();
                        await refreshedDb.SaveChangesAsync(cancellationToken);
                        return new TransferActionResult(false, false, operationId, current.LastError);
                    }
                    catch (Exception ex)
                    {
                        var failure = await DescribeFailureAsync(operation, "atualizar-destino-antes-da-origem", ex, cancellationToken);
                        using var failedDb = vaultSession.CreateDbContext();
                        var failed = await failedDb.RecordTransferOperations.FirstAsync(o => o.Id == operationId, cancellationToken);
                        failed.LastError = failure;
                        failed.UpdatedAtUtc = timeProvider.GetUtcNow();
                        await failedDb.SaveChangesAsync(cancellationToken);
                        return new TransferActionResult(false, false, operationId, failure);
                    }
                }
            }

            try
            {
                if (!operation.SourceDeleteConfirmed)
                {
                    await MarkSourceDeleteAttemptAsync(operationId, cancellationToken);
                    await remoteTransferPort.DeleteOriginAsync(operation, originalJson, cancellationToken);
                    using var deletedDb = vaultSession.CreateDbContext();
                    var deleted = await deletedDb.RecordTransferOperations.FirstAsync(o => o.Id == operationId, cancellationToken);
                    deleted.SourceDeleteConfirmed = true;
                    deleted.UpdatedAtUtc = timeProvider.GetUtcNow();
                    await deletedDb.SaveChangesAsync(cancellationToken);
                    operation.SourceDeleteConfirmed = true;
                }
            }
            catch (Exception ex)
            {
                var failure = await DescribeFailureAsync(operation, "remover-origem", ex, cancellationToken);
                using var retryDb = vaultSession.CreateDbContext();
                var retry = await retryDb.RecordTransferOperations.FirstAsync(o => o.Id == operationId, cancellationToken);
                retry.State = ex is HttpRequestException { StatusCode: HttpStatusCode.PreconditionFailed } ||
                              SourceDeleteRejectedWithoutMutation(ex)
                    ? TransferOperationState.Conflict : TransferOperationState.DestinationApplied;
                if (SourceDeleteRejectedWithoutMutation(ex))
                    retry.SourceDeleteAttemptedAtUtc = null;
                retry.LastError = failure;
                retry.UpdatedAtUtc = timeProvider.GetUtcNow();
                await retryDb.SaveChangesAsync(cancellationToken);
                return new TransferActionResult(false, false, operationId, failure);
            }

            using (var finalDb = vaultSession.CreateDbContext())
            {
                await using var tx = await finalDb.Database.BeginTransactionAsync(cancellationToken);
                var finalOperation = await finalDb.RecordTransferOperations.FirstAsync(o => o.Id == operationId, cancellationToken);
                var entity = await LoadRecordAsync(finalDb, finalOperation.RecordKind, finalOperation.RecordId, cancellationToken)
                    ?? throw new InvalidOperationException("Registro desapareceu antes de finalizar a transferência.");
                var latestJson = await SerializeRecordAsync(finalDb, finalOperation.RecordKind, entity, cancellationToken);
                if (!string.Equals(ComparableContent(finalOperation.RecordKind, latestJson),
                                   ComparableContent(finalOperation.RecordKind, finalOperation.DestinationSnapshotJson ?? finalOperation.SnapshotJson), StringComparison.Ordinal))
                {
                    finalOperation.State = TransferOperationState.DestinationApplied;
                    finalOperation.LastError = "O registro mudou durante a finalização. A origem já foi removida; atualize o destino antes de concluir.";
                    finalOperation.UpdatedAtUtc = timeProvider.GetUtcNow();
                    await finalDb.SaveChangesAsync(cancellationToken);
                    await tx.CommitAsync(cancellationToken);
                    return new TransferActionResult(false, false, operationId, finalOperation.LastError);
                }
                await FinalizeRecordAsync(finalDb, finalOperation, entity, cancellationToken);
                finalOperation.State = TransferOperationState.Completed;
                finalOperation.CompletedAtUtc = timeProvider.GetUtcNow();
                finalOperation.UpdatedAtUtc = finalOperation.CompletedAtUtc.Value;
                finalOperation.LastError = null;
                await finalDb.SaveChangesAsync(cancellationToken);
                await tx.CommitAsync(cancellationToken);
            }
            var completionMessage = operation.RecordKind == TransferRecordKind.Finance
                ? "Pacote financeiro transferido: conta de pagamento mapeada, compra, obrigações relacionadas e pagamentos."
                : "Transferência concluída. O destino foi confirmado e as referências de dono foram atualizadas conforme as opções de sincronização.";
            return new TransferActionResult(true, false, operationId, completionMessage);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            var failure = await DescribeFailureAsync(diagnosticOp, "concluir-transferencia", ex, cancellationToken);
            await TryPersistUnexpectedErrorAsync(operationId, failure);
            return new TransferActionResult(false, false, operationId, failure);
        }
    }

    private async Task<IAsyncDisposable> AcquireTransferRecordMutationAsync(
        TransferRecordKind kind, Guid recordId, string? originalSnapshotJson, Guid? destinationContainerId, CancellationToken cancellationToken)
    {
        if (kind == TransferRecordKind.Note)
        {
            var originalNote = string.IsNullOrWhiteSpace(originalSnapshotJson)
                ? null
                : JsonSerializer.Deserialize<NoteItem>(originalSnapshotJson, JsonOptions);
            for (var attempt = 0; attempt < 4; attempt++)
            {
                Guid? currentGroupId;
                List<Guid> expectedIds;
                using (var lookup = vaultSession.CreateDbContext())
                {
                    var current = await lookup.Notes.AsNoTracking().FirstOrDefaultAsync(item => item.Id == recordId, cancellationToken);
                    currentGroupId = current?.GroupId;
                    expectedIds = new[] { recordId, originalNote?.GroupId, currentGroupId, destinationContainerId }
                        .Where(id => id.HasValue).Select(id => id!.Value).Distinct().OrderBy(id => id).ToList();
                }
                var lease = await _mutationCoordinator.AcquireManyAsync(
                    expectedIds.Select(id => (TransferRecordKind.Note, id)), cancellationToken);
                using var verify = vaultSession.CreateDbContext();
                var latest = await verify.Notes.AsNoTracking().FirstOrDefaultAsync(item => item.Id == recordId, cancellationToken);
                var latestIds = new[] { recordId, originalNote?.GroupId, latest?.GroupId, destinationContainerId }
                    .Where(id => id.HasValue).Select(id => id!.Value).Distinct().OrderBy(id => id).ToList();
                if (currentGroupId == latest?.GroupId && expectedIds.SequenceEqual(latestIds))
                    return lease;
                await lease.DisposeAsync();
            }
            throw new InvalidOperationException("A nota ou o grupo mudou durante a transferência. Reabra a operação e tente novamente.");
        }
        if (kind != TransferRecordKind.Finance)
            return await _mutationCoordinator.AcquireAsync(kind, recordId, cancellationToken);

        var original = string.IsNullOrWhiteSpace(originalSnapshotJson)
            ? null
            : JsonSerializer.Deserialize<FinancialObligation>(originalSnapshotJson, JsonOptions);
        for (var attempt = 0; attempt < 4; attempt++)
        {
            List<Guid> purchaseIds;
            List<Guid> expectedIds;
            using (var lookup = vaultSession.CreateDbContext())
            {
                var current = await lookup.FinancialObligations.AsNoTracking()
                    .FirstOrDefaultAsync(item => item.Id == recordId, cancellationToken);
                purchaseIds = new[] { original?.PurchaseId, current?.PurchaseId }
                    .Where(id => id.HasValue).Select(id => id!.Value).Distinct().OrderBy(id => id).ToList();
                List<FinancialObligation> related = purchaseIds.Count == 0
                    ? []
                    : await lookup.FinancialObligations.AsNoTracking()
                        .Where(item => purchaseIds.Contains(item.PurchaseId)).ToListAsync(cancellationToken);
                expectedIds = related.Select(item => item.Id)
                    .Concat(related.Select(item => item.PaymentAccountId))
                    .Concat(new[] { original?.PaymentAccountId, current?.PaymentAccountId, destinationContainerId }.Where(id => id.HasValue).Select(id => id!.Value))
                    .Concat(purchaseIds)
                    .Append(recordId)
                    .Distinct().OrderBy(id => id).ToList();
            }

            var lease = await _mutationCoordinator.AcquireManyAsync(
                expectedIds.Select(id => (TransferRecordKind.Finance, id)), cancellationToken);
            using var verify = vaultSession.CreateDbContext();
            var currentRoot = await verify.FinancialObligations.AsNoTracking()
                .FirstOrDefaultAsync(item => item.Id == recordId, cancellationToken);
            var currentPurchaseIds = new[] { original?.PurchaseId, currentRoot?.PurchaseId }
                .Where(id => id.HasValue).Select(id => id!.Value).Distinct().OrderBy(id => id).ToList();
            List<FinancialObligation> currentRelated = currentPurchaseIds.Count == 0
                ? []
                : await verify.FinancialObligations.AsNoTracking()
                    .Where(item => currentPurchaseIds.Contains(item.PurchaseId)).ToListAsync(cancellationToken);
            var currentIds = currentRelated.Select(item => item.Id)
                .Concat(currentRelated.Select(item => item.PaymentAccountId))
                .Concat(new[] { original?.PaymentAccountId, currentRoot?.PaymentAccountId, destinationContainerId }.Where(id => id.HasValue).Select(id => id!.Value))
                .Concat(currentPurchaseIds)
                .Append(recordId)
                .Distinct().OrderBy(id => id).ToList();
            if (expectedIds.SequenceEqual(currentIds))
                return lease;
            await lease.DisposeAsync();
        }
        throw new InvalidOperationException("O pacote financeiro mudou durante a transferência. Reabra a operação e tente novamente.");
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

    private async Task MarkSourceDeleteAttemptAsync(Guid operationId, CancellationToken cancellationToken)
    {
        using var db = vaultSession.CreateDbContext();
        var operation = await db.RecordTransferOperations.FirstAsync(o => o.Id == operationId, cancellationToken);
        operation.SourceDeleteAttemptedAtUtc ??= timeProvider.GetUtcNow();
        operation.UpdatedAtUtc = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
    }

    private static bool SourceDeleteRejectedWithoutMutation(Exception exception) =>
        exception is HttpRequestException { StatusCode: HttpStatusCode.PreconditionFailed } ||
        exception is InvalidOperationException &&
        (exception.Message.Contains("origem do pacote privado mudou", StringComparison.OrdinalIgnoreCase) ||
         exception.Message.Contains("registro privado de origem não está confirmado", StringComparison.OrdinalIgnoreCase) ||
         exception.Message.Contains("origem mudou", StringComparison.OrdinalIgnoreCase) ||
         exception.Message.Contains("contato de origem contém campos", StringComparison.OrdinalIgnoreCase) ||
         exception.Message.Contains("evento de origem mudou", StringComparison.OrdinalIgnoreCase) ||
         exception.Message.Contains("versão base para exclusão condicional", StringComparison.OrdinalIgnoreCase));

    private async Task<string> DescribeFailureAsync(RecordTransferOperation operation, string stage, Exception exception, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return "A operação foi interrompida. O diário foi preservado para conferência e retomada segura.";
        if (exception is HttpRequestException { StatusCode: HttpStatusCode.PreconditionFailed })
            return "O evento de origem mudou entre a validação e a remoção. Resolva a sincronização na Auditoria antes de tentar novamente.";
        if (exception is HttpRequestException or TaskCanceledException)
            return $"Falha de rede ou credencial ao {stage}. A origem foi preservada; corrija o acesso e tente novamente pela Auditoria.";
        if (exception is NotSupportedException || exception is InvalidOperationException &&
            (exception.Message.Contains("origem mudou", StringComparison.OrdinalIgnoreCase) ||
             exception.Message.Contains("condicional", StringComparison.OrdinalIgnoreCase) ||
             exception.Message.Contains("ambíguo", StringComparison.OrdinalIgnoreCase) ||
             exception.Message.Contains("recorrente", StringComparison.OrdinalIgnoreCase)))
            return exception.Message;

        await _diagnosticLog.TryWriteAsync(operation, stage, exception, cancellationToken);
        return $"Falha inesperada na transferência {operation.Id:N}. O diário foi preservado. Consulte o log em {_diagnosticLog.PathName}.";
    }

    private async Task<TransferActionResult> SaveTransferFailureAsync(
        Guid operationId,
        RecordTransferOperation operation,
        string stage,
        Exception exception,
        CancellationToken cancellationToken)
    {
        var failure = await DescribeFailureAsync(operation, stage, exception, cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var current = await db.RecordTransferOperations.FirstAsync(o => o.Id == operationId, cancellationToken);
        current.LastError = failure;
        current.UpdatedAtUtc = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        return new TransferActionResult(false, false, operationId, failure);
    }

    public async Task<TransferCancellationPreview> PreviewCancellationAsync(Guid operationId, CancellationToken cancellationToken = default)
    {
        var operationHeader = await LoadOperationAsync(operationId, cancellationToken);
        await using var accountOperations = await _operationCoordinator
            .AcquireAsync(new[] { operationHeader.SourceAccountId, operationHeader.DestinationAccountId }.Where(id => id.HasValue).Select(id => id!.Value), cancellationToken);
        await using var recordMutation = await AcquireTransferRecordMutationAsync(
            operationHeader.RecordKind, operationHeader.RecordId, operationHeader.SnapshotJson, operationHeader.DestinationContainerId, cancellationToken);
        return await CreateCancellationPreviewAsync(operationId, cancellationToken);
    }

    private async Task<TransferCancellationPreview> CreateCancellationPreviewAsync(Guid operationId, CancellationToken cancellationToken)
    {
        using var db = vaultSession.CreateDbContext();
        var operation = await db.RecordTransferOperations.FirstAsync(o => o.Id == operationId, cancellationToken);
        var current = await LoadRecordAsync(db, operation.RecordKind, operation.RecordId, cancellationToken)
            ?? throw new InvalidOperationException("O registro local da transferência não foi encontrado.");
        var currentJson = await SerializeRecordAsync(db, operation.RecordKind, current, cancellationToken);
        var originalPreview = operation.SnapshotJson;
        var currentPreview = currentJson;
        var editsWouldBeDiscarded = !string.Equals(ComparableContent(operation.RecordKind, currentJson),
            ComparableContent(operation.RecordKind, operation.DestinationSnapshotJson ?? operation.SnapshotJson), StringComparison.Ordinal);
        if (operation.RecordKind == TransferRecordKind.Finance)
        {
            originalPreview = operation.SourceBundleJson ?? operation.SnapshotJson;
            currentPreview = await SerializePrivateBundleAsync(db, operation, current, cancellationToken) ?? currentJson;
            editsWouldBeDiscarded = HasFinancialEdits(operation.DestinationBundleJson ?? originalPreview, currentPreview);
        }
        var fingerprint = CancellationFingerprint(operation, currentJson, currentPreview);
        return new TransferCancellationPreview(
            operation.Id,
            operation.State,
            editsWouldBeDiscarded,
            originalPreview,
            currentPreview,
            fingerprint);
    }

    private async Task TryPersistUnexpectedErrorAsync(Guid operationId, string failure)
    {
        try
        {
            using var db = vaultSession.CreateDbContext();
            var op = await db.RecordTransferOperations.FirstOrDefaultAsync(o => o.Id == operationId);
            if (op is null)
                return;
            op.LastError = failure;
            op.UpdatedAtUtc = timeProvider.GetUtcNow();
            await db.SaveChangesAsync();
        }
        catch
        {
            // Keep diagnostic error response even if the vault DB rejects persisting LastError.
        }
    }

    public async Task<TransferActionResult> CancelAsync(
        Guid operationId,
        bool discardEditedDestinationData,
        string? expectedPreviewFingerprint = null,
        CancellationToken cancellationToken = default)
    {
        var diagnosticOp = new RecordTransferOperation { Id = operationId };
        try
        {
            var cancellationHeader = await LoadOperationAsync(operationId, cancellationToken);
            diagnosticOp = cancellationHeader;
            await using var accountOperations = await _operationCoordinator
                .AcquireAsync(new[] { cancellationHeader.SourceAccountId, cancellationHeader.DestinationAccountId }.Where(id => id.HasValue).Select(id => id!.Value), cancellationToken);
            await using var recordMutation = await AcquireTransferRecordMutationAsync(
                cancellationHeader.RecordKind, cancellationHeader.RecordId, cancellationHeader.SnapshotJson, cancellationHeader.DestinationContainerId, cancellationToken);
            var preview = await CreateCancellationPreviewAsync(operationId, cancellationToken);
            if (preview.LocalEditsWouldBeDiscarded && !discardEditedDestinationData)
                return new TransferActionResult(false, true, operationId, "A transferência tem alterações no destino local. Revise a prévia e confirme o descarte dessas alterações.");
            if (preview.LocalEditsWouldBeDiscarded && !string.Equals(expectedPreviewFingerprint, preview.Fingerprint, StringComparison.Ordinal))
                return new TransferActionResult(false, true, operationId, "O registro mudou depois da prévia. Atualize a prévia e confirme o descarte da versão atual.");
            if (preview.State is not (TransferOperationState.Deferred or TransferOperationState.Conflict or TransferOperationState.ReadyToApply or TransferOperationState.DestinationApplied))
                return new TransferActionResult(false, false, operationId, "Esta transferência não pode ser cancelada no estado atual.");

            var cancellationOperation = await LoadOperationAsync(operationId, cancellationToken);
            diagnosticOp = cancellationOperation;
            if (cancellationOperation.SourceDeleteConfirmed || cancellationOperation.SourceDeleteAttemptedAtUtc.HasValue)
                return new TransferActionResult(false, false, operationId, "A remoção da origem já foi confirmada ou pode ter sido efetivada sem resposta. Retome a operação pela Auditoria antes de cancelar.");
            if (cancellationOperation.DestinationApplyAttemptedAtUtc is not null && cancellationOperation.DestinationRemoteRecordId is null)
                return new TransferActionResult(false, false, operationId, "A resposta da criação no destino pode ter sido perdida. Reconcilie a tentativa na Auditoria antes de cancelar para evitar deixar uma cópia remota órfã.");

            if (preview.State == TransferOperationState.DestinationApplied)
            {
                try
                {
                    await remoteTransferPort.RollbackDestinationAsync(cancellationOperation, cancellationToken);
                }
                catch (Exception ex)
                {
                    var failure = await DescribeFailureAsync(cancellationOperation, "reverter-destino", ex, cancellationToken);
                    return new TransferActionResult(false, false, operationId, failure);
                }
            }

            using var db = vaultSession.CreateDbContext();
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
            var operation = await db.RecordTransferOperations.FirstAsync(o => o.Id == operationId, cancellationToken);
            var restored = await RestoreRecordAsync(db, operation.RecordKind, operation.SnapshotJson, cancellationToken);
            if (restored is null)
                return new TransferActionResult(false, false, operationId, "A cópia original não pôde ser restaurada; transferência preservada para auditoria.");
            if (operation.RecordKind == TransferRecordKind.Finance && operation.SourceBundleJson is not null)
                await RestoreFinanceBundleAsync(db, operation.SourceBundleJson, cancellationToken);
            if (operation.RecordKind == TransferRecordKind.Subscription && operation.SourceBundleJson is not null)
                await RestoreSubscriptionHistoryAsync(db, operation.SourceBundleJson, cancellationToken);
            operation.State = TransferOperationState.Cancelled;
            operation.CompletedAtUtc = timeProvider.GetUtcNow();
            operation.UpdatedAtUtc = operation.CompletedAtUtc.Value;
            operation.LastError = null;
            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return new TransferActionResult(true, false, operationId, "Transferência cancelada; o registro original foi restaurado e as alterações do destino foram descartadas.");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            var failure = await DescribeFailureAsync(diagnosticOp, "cancelar-transferencia", ex, cancellationToken);
            await TryPersistUnexpectedErrorAsync(operationId, failure);
            return new TransferActionResult(false, false, operationId, failure);
        }
    }

    private async Task<TransferActionResult> CreateOperationWithoutChangingOwnerAsync(
        TransferRecordKind kind,
        Guid recordId,
        Guid? destinationAccountId,
        Guid? destinationContainerId,
        CancellationToken cancellationToken)
    {
        var correlation = new RecordTransferOperation { RecordKind = kind, RecordId = recordId, State = TransferOperationState.ReadyToApply };
        try
        {
            var sourceOwnerForLock = await GetOwnerAsync(kind, recordId, cancellationToken);
            await using var accountOperations = await _operationCoordinator
                .AcquireAsync(new[] { destinationAccountId, sourceOwnerForLock }.Where(id => id.HasValue).Select(id => id!.Value), cancellationToken);
            await using var recordMutation = await AcquireTransferRecordMutationAsync(kind, recordId, null, destinationContainerId, cancellationToken);
            using var db = vaultSession.CreateDbContext();
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
            var loaded = await LoadRecordAsync(db, kind, recordId, cancellationToken);
            if (loaded is null)
                return new TransferActionResult(false, false, null, "Registro não encontrado.");
            if (await db.GoogleRecordDeletionOperations.AnyAsync(item => item.RecordKind == kind && item.RecordId == recordId &&
                    item.State != GoogleRecordDeletionState.Completed && item.State != GoogleRecordDeletionState.Cancelled, cancellationToken))
                return new TransferActionResult(false, false, null, "Este registro tem uma exclusão Google pendente. Resolva-a na Auditoria antes de transferir o dono.");
            var record = (MeridianDesk.Core.Contexts.IOwnedRecord)loaded;
            if (record.OwnerAccountId == destinationAccountId)
                return new TransferActionResult(false, false, null, "O registro já pertence ao destino selecionado.");
            var containerError = await ValidateDestinationContainerAsync(db, kind, destinationAccountId, destinationContainerId, cancellationToken);
            if (containerError is not null)
                return new TransferActionResult(false, false, null, containerError);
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
            correlation = operation;
            operation.SourceBundleJson = await SerializePrivateBundleAsync(db, operation, loaded, cancellationToken);
            db.RecordTransferOperations.Add(operation);
            await db.SaveChangesAsync(cancellationToken);
            await tx.CommitAsync(cancellationToken);
            return new TransferActionResult(true, false, operation.Id, "Transferência online preparada; o serviço validará a origem e o destino antes de efetuar alterações remotas.");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            var failure = await DescribeFailureAsync(correlation, "preparar-transferencia-online", ex, cancellationToken);
            return new TransferActionResult(false, false, correlation.Id, failure);
        }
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
        var now = timeProvider.GetUtcNow();
        switch (entity)
        {
            case ScheduleEvent ev:
                ev.CalendarSourceId = operation.DestinationContainerId;
                ev.ExternalEventId = operation.DestinationRemoteRecordId;
                ev.RemoteETag = operation.DestinationRemoteVersion;
                ev.SyncState = SyncState.Synced;
                ev.UpdatedAtUtc = now;
                break;
            case TodoTask task:
                task.TaskListSourceId = operation.DestinationContainerId;
                task.ExternalTaskId = operation.DestinationRemoteRecordId;
                task.RemoteETag = operation.DestinationRemoteVersion;
                task.SyncState = SyncState.Synced;
                task.UpdatedAtUtc = now;
                string? destinationExternalAccountId = null;
                string? destinationExternalListId = null;
                if (operation.DestinationAccountId is Guid taskDestination && operation.DestinationContainerId is Guid taskListId)
                {
                    destinationExternalAccountId = await db.ConnectedAccounts.Where(a => a.Id == taskDestination)
                        .Select(a => a.ExternalAccountId).FirstAsync(cancellationToken);
                    destinationExternalListId = await db.TaskListSources.Where(l => l.Id == taskListId)
                        .Select(l => l.ExternalTaskListId).FirstAsync(cancellationToken);
                }
                foreach (var segment in await db.FocusTimeSegments.Where(s => s.TaskId == task.Id).ToListAsync(cancellationToken))
                {
                    segment.OwnerAccountId = operation.DestinationAccountId;
                    segment.TaskSourceAccountExternalId = destinationExternalAccountId;
                    segment.TaskListExternalId = destinationExternalListId;
                    segment.TaskExternalId = operation.DestinationAccountId is null ? null : operation.DestinationRemoteRecordId;
                }
                break;
            case Person person:
                {
                    person.UpdatedAtUtc = now;
                    var sourceExternal = operation.SourceAccountId is Guid sourceId
                        ? await db.ConnectedAccounts.Where(a => a.Id == sourceId).Select(a => a.ExternalAccountId).FirstOrDefaultAsync(cancellationToken)
                        : null;
                    if (sourceExternal is not null)
                    {
                        db.PersonProvenances.RemoveRange(person.Provenances.Where(p => p.SourceKind == ContactSourceKind.GooglePeople && p.ExternalAccountId == sourceExternal));
                    }
                    if (operation.DestinationAccountId is Guid destination)
                    {
                        var destinationExternal = await db.ConnectedAccounts.Where(a => a.Id == destination)
                            .Select(a => a.ExternalAccountId).FirstAsync(cancellationToken);
                        person.Provenances.Add(new PersonProvenance
                        {
                            PersonId = person.Id,
                            SourceKind = ContactSourceKind.GooglePeople,
                            ExternalAccountId = destinationExternal,
                            ExternalRecordId = operation.DestinationRemoteRecordId ?? string.Empty,
                            RemoteETag = operation.DestinationRemoteVersion,
                            BaseSnapshotJson = ContactAuditSnapshot.FromPerson(person).Serialize(),
                            SyncState = SyncState.Synced,
                            LastSyncedAtUtc = timeProvider.GetUtcNow()
                        });
                    }
                    break;
                }
            case FinancialObligation:
                await ChangeOwnerAsync(db, operation.RecordKind, entity, operation.DestinationAccountId, operation.DestinationContainerId, cancellationToken);
                break;
            case NoteItem note:
                note.GroupId = operation.DestinationContainerId;
                note.UpdatedAtUtc = now;
                break;
            case SubscriptionItem subscription:
                subscription.UpdatedAtUtc = now;
                foreach (var history in await db.SubscriptionNotes.Where(n => n.SubscriptionItemId == subscription.Id).ToListAsync(cancellationToken))
                    history.OwnerAccountId = operation.DestinationAccountId;
                break;
        }
    }

    private static async Task<string?> ValidateDestinationContainerAsync(
        MeridianDeskDbContext db,
        TransferRecordKind kind,
        Guid? destinationAccountId,
        Guid? destinationContainerId,
        CancellationToken cancellationToken)
    {
        if (kind == TransferRecordKind.Note)
        {
            if (destinationContainerId is null)
                return "Selecione um agrupamento de destino para a nota.";
            return await db.NoteGroups.AnyAsync(g => g.Id == destinationContainerId && g.OwnerAccountId == destinationAccountId, cancellationToken)
                ? null : "Agrupamento de destino não pertence ao dono selecionado.";
        }
        if (kind == TransferRecordKind.Finance)
        {
            if (destinationContainerId is null)
                return "Selecione a conta de pagamento de destino para remapear o conjunto financeiro.";
            return await db.PaymentAccounts.AnyAsync(p => p.Id == destinationContainerId && p.OwnerAccountId == destinationAccountId, cancellationToken)
                ? null : "A conta de pagamento selecionada não pertence ao dono de destino.";
        }
        if (kind == TransferRecordKind.Event)
        {
            if (destinationContainerId is null)
                return "Selecione uma agenda do destino antes de transferir o evento.";
            return await db.CalendarSources.AnyAsync(c => c.Id == destinationContainerId && c.ConnectedAccountId == destinationAccountId && !c.IsReadOnly, cancellationToken)
                ? null : "Agenda de destino não pertence ao dono selecionado, está indisponível ou somente leitura.";
        }
        if (kind == TransferRecordKind.Task)
        {
            if (destinationContainerId is null)
                return "Selecione uma lista de tarefas do destino antes de transferir.";
            return await db.TaskListSources.AnyAsync(l => l.Id == destinationContainerId && l.ConnectedAccountId == destinationAccountId, cancellationToken)
                ? null : "Lista de destino não pertence ao dono selecionado.";
        }
        if (destinationAccountId is null)
            return destinationContainerId is null ? null : "Destino Local não aceita contêiner para este tipo de registro.";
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
        var now = timeProvider.GetUtcNow();
        if (entity is ScheduleEvent ev)
        {
            ev.CalendarSourceId = destinationContainerId;
            ev.UpdatedAtUtc = now;
        }
        if (entity is TodoTask task)
        {
            task.TaskListSourceId = destinationContainerId;
            task.UpdatedAtUtc = now;
            foreach (var segment in await db.FocusTimeSegments.Where(s => s.TaskId == task.Id).ToListAsync(cancellationToken))
            {
                segment.OwnerAccountId = destinationAccountId;
                segment.SyncState = SyncState.Pending;
            }
        }
        if (entity is NoteItem note)
        {
            note.GroupId = destinationContainerId;
            note.UpdatedAtUtc = now;
        }
        if (entity is SubscriptionItem subscription)
        {
            subscription.UpdatedAtUtc = now;
            foreach (var item in await db.SubscriptionNotes.Where(n => n.SubscriptionItemId == subscription.Id).ToListAsync(cancellationToken))
            {
                item.OwnerAccountId = destinationAccountId;
            }
        }
        if (entity is FinancialObligation obligation)
        {
            if (destinationContainerId is not Guid destinationPaymentAccountId)
                throw new InvalidOperationException("A transferência financeira exige uma conta de pagamento de destino.");
            var purchase = await db.Purchases.FirstAsync(p => p.Id == obligation.PurchaseId, cancellationToken);
            purchase.OwnerAccountId = destinationAccountId;
            purchase.PaymentAccountId = destinationPaymentAccountId;
            var obligations = await db.FinancialObligations.Where(o => o.PurchaseId == purchase.Id).ToListAsync(cancellationToken);
            var ids = obligations.Select(o => o.Id).ToArray();
            foreach (var item in obligations)
            {
                item.OwnerAccountId = destinationAccountId;
                item.PaymentAccountId = destinationPaymentAccountId;
                item.UpdatedAtUtc = now;
            }
            var settlements = await db.SettlementEntries.Where(s => s.FinancialObligationId.HasValue && ids.Contains(s.FinancialObligationId.Value)).ToListAsync(cancellationToken);
            foreach (var item in settlements)
                item.OwnerAccountId = destinationAccountId;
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

    private static async Task<string?> SerializePrivateBundleAsync(
        MeridianDeskDbContext db,
        RecordTransferOperation operation,
        object entity,
        CancellationToken cancellationToken)
    {
        var records = new Dictionary<string, string>(StringComparer.Ordinal);
        string bundleKind;
        switch (entity)
        {
            case SubscriptionItem subscription:
                bundleKind = "Subscription";
                var history = await db.SubscriptionNotes.AsNoTracking()
                    .Where(n => n.SubscriptionItemId == subscription.Id).ToListAsync(cancellationToken);
                subscription.History = history;
                records[$"SubscriptionItem/{subscription.Id:D}"] = JsonSerializer.Serialize(subscription, JsonOptions);
                foreach (var note in history)
                    records[$"SubscriptionNote/{note.Id:D}"] = JsonSerializer.Serialize(note, JsonOptions);
                break;
            case NoteItem note:
                bundleKind = "Note";
                records[$"NoteItem/{note.Id:D}"] = JsonSerializer.Serialize(note, JsonOptions);
                break;
            case FinancialObligation obligation:
                {
                    bundleKind = "Finance";
                    var purchase = await db.Purchases.AsNoTracking().FirstAsync(p => p.Id == obligation.PurchaseId, cancellationToken);
                    var account = await db.PaymentAccounts.AsNoTracking().FirstAsync(p => p.Id == obligation.PaymentAccountId, cancellationToken);
                    var obligations = await db.FinancialObligations.AsNoTracking().Where(o => o.PurchaseId == purchase.Id).ToListAsync(cancellationToken);
                    var ids = obligations.Select(o => o.Id).ToArray();
                    var settlements = await db.SettlementEntries.AsNoTracking()
                        .Where(s => s.FinancialObligationId.HasValue && ids.Contains(s.FinancialObligationId.Value)).ToListAsync(cancellationToken);
                    records[$"PaymentAccount/{account.Id:D}"] = JsonSerializer.Serialize(account, JsonOptions);
                    records[$"Purchase/{purchase.Id:D}"] = JsonSerializer.Serialize(purchase, JsonOptions);
                    foreach (var item in obligations)
                        records[$"FinancialObligation/{item.Id:D}"] = JsonSerializer.Serialize(item, JsonOptions);
                    foreach (var item in settlements)
                        records[$"SettlementEntry/{item.Id:D}"] = JsonSerializer.Serialize(item, JsonOptions);
                    break;
                }
            default:
                return null;
        }

        return JsonSerializer.Serialize(new PrivateTransferBundle(
            operation.Id.ToString("N"), bundleKind, operation.RecordId.ToString("D"), records), JsonOptions);
    }

    private sealed record PrivateTransferBundle(string OperationId, string Kind, string RootRecordId, Dictionary<string, string> Records);

    private static async Task<object?> RestoreRecordAsync(MeridianDeskDbContext db, TransferRecordKind kind, string json, CancellationToken cancellationToken)
    {
        switch (kind)
        {
            case TransferRecordKind.Contact:
                {
                    var saved = JsonSerializer.Deserialize<Person>(json, JsonOptions);
                    if (saved is null)
                        return null;
                    var current = await db.People.Include(p => p.Phones).Include(p => p.Emails).Include(p => p.Addresses).Include(p => p.SocialProfiles).Include(p => p.Provenances).FirstOrDefaultAsync(p => p.Id == saved.Id, cancellationToken);
                    if (current is null)
                        db.People.Add(saved);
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
                    if (saved is null)
                        return null;
                    var current = await db.ScheduleEvents.FirstOrDefaultAsync(x => x.Id == saved.Id, cancellationToken);
                    if (current is null)
                        db.ScheduleEvents.Add(saved);
                    else
                        db.Entry(current).CurrentValues.SetValues(saved);
                    return saved;
                }
            case TransferRecordKind.Task:
                {
                    var saved = JsonSerializer.Deserialize<TodoTask>(json, JsonOptions);
                    if (saved is null)
                        return null;
                    var current = await db.TodoTasks.FirstOrDefaultAsync(x => x.Id == saved.Id, cancellationToken);
                    if (current is null)
                        db.TodoTasks.Add(saved);
                    else
                        db.Entry(current).CurrentValues.SetValues(saved);
                    foreach (var segment in await db.FocusTimeSegments.Where(s => s.TaskId == saved.Id).ToListAsync(cancellationToken))
                    {
                        segment.OwnerAccountId = saved.OwnerAccountId;
                    }
                    return saved;
                }
            case TransferRecordKind.Finance:
                {
                    var saved = JsonSerializer.Deserialize<FinancialObligation>(json, JsonOptions);
                    if (saved is null)
                        return null;
                    var current = await db.FinancialObligations.FirstOrDefaultAsync(x => x.Id == saved.Id, cancellationToken);
                    if (current is null)
                        db.FinancialObligations.Add(saved);
                    else
                        db.Entry(current).CurrentValues.SetValues(saved);
                    return saved;
                }
            case TransferRecordKind.Subscription:
                {
                    var saved = JsonSerializer.Deserialize<SubscriptionItem>(json, JsonOptions);
                    if (saved is null)
                        return null;
                    var current = await db.Subscriptions.FirstOrDefaultAsync(x => x.Id == saved.Id, cancellationToken);
                    if (current is null)
                        db.Subscriptions.Add(saved);
                    else
                        db.Entry(current).CurrentValues.SetValues(saved);
                    return saved;
                }
            case TransferRecordKind.Note:
                {
                    var saved = JsonSerializer.Deserialize<NoteItem>(json, JsonOptions);
                    if (saved is null)
                        return null;
                    var current = await db.Notes.FirstOrDefaultAsync(x => x.Id == saved.Id, cancellationToken);
                    if (current is null)
                        db.Notes.Add(saved);
                    else
                        db.Entry(current).CurrentValues.SetValues(saved);
                    return saved;
                }
            default:
                return null;
        }
    }

    private static async Task RestoreFinanceBundleAsync(MeridianDeskDbContext db, string bundleJson, CancellationToken cancellationToken)
    {
        var bundle = JsonSerializer.Deserialize<PrivateTransferBundle>(bundleJson, JsonOptions)
            ?? throw new InvalidDataException("Snapshot financeiro da transferência inválido.");
        foreach (var (key, json) in bundle.Records)
        {
            var separator = key.IndexOf('/');
            if (separator <= 0 || !Guid.TryParse(key[(separator + 1)..], out var id))
                continue;
            switch (key[..separator])
            {
                case "PaymentAccount":
                    await RestoreOneAsync<PaymentAccount>(db, id, json, db.PaymentAccounts, cancellationToken);
                    break;
                case "Purchase":
                    await RestoreOneAsync<Purchase>(db, id, json, db.Purchases, cancellationToken);
                    break;
                case "FinancialObligation":
                    await RestoreOneAsync<FinancialObligation>(db, id, json, db.FinancialObligations, cancellationToken);
                    break;
                case "SettlementEntry":
                    await RestoreOneAsync<SettlementEntry>(db, id, json, db.SettlementEntries, cancellationToken);
                    break;
            }
        }
    }

    private static async Task RestoreSubscriptionHistoryAsync(MeridianDeskDbContext db, string bundleJson, CancellationToken cancellationToken)
    {
        var bundle = JsonSerializer.Deserialize<PrivateTransferBundle>(bundleJson, JsonOptions)
            ?? throw new InvalidDataException("Snapshot do histórico de assinatura inválido.");
        foreach (var (key, json) in bundle.Records.Where(pair => pair.Key.StartsWith("SubscriptionNote/", StringComparison.Ordinal)))
        {
            var separator = key.IndexOf('/');
            if (separator <= 0 || !Guid.TryParse(key[(separator + 1)..], out var id))
                continue;
            var saved = JsonSerializer.Deserialize<SubscriptionNote>(json, JsonOptions);
            if (saved is null)
                continue;
            var current = await db.SubscriptionNotes.FirstOrDefaultAsync(n => n.Id == id, cancellationToken);
            if (current is null)
                db.SubscriptionNotes.Add(saved);
            else
                db.Entry(current).CurrentValues.SetValues(saved);
        }
    }

    private static async Task RestoreOneAsync<TEntity>(
        MeridianDeskDbContext db,
        Guid id,
        string json,
        DbSet<TEntity> set,
        CancellationToken cancellationToken) where TEntity : class
    {
        var saved = JsonSerializer.Deserialize<TEntity>(json, JsonOptions);
        if (saved is null)
            return;
        var current = await set.FindAsync([id], cancellationToken);
        if (current is null)
            set.Add(saved);
        else
            db.Entry(current).CurrentValues.SetValues(saved);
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

    private static string CancellationFingerprint(RecordTransferOperation operation, string recordJson, string bundleJson)
    {
        var material = string.Join("\n", operation.Id.ToString("N"), operation.State.ToString(),
            operation.SnapshotJson, operation.DestinationSnapshotJson ?? string.Empty,
            operation.SourceBundleJson ?? string.Empty, operation.DestinationBundleJson ?? string.Empty,
            recordJson, bundleJson);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material)));
    }

    private static bool HasFinancialEdits(string originalBundleJson, string currentBundleJson)
    {
        var original = JsonSerializer.Deserialize<PrivateTransferBundle>(originalBundleJson, JsonOptions)?.Records;
        var current = JsonSerializer.Deserialize<PrivateTransferBundle>(currentBundleJson, JsonOptions)?.Records;
        if (original is null || current is null)
            return true;
        var originalRecords = original.Where(pair => !pair.Key.StartsWith("PaymentAccount/", StringComparison.Ordinal))
            .ToDictionary(pair => pair.Key, pair => NormalizeFinancialRecord(pair.Value), StringComparer.Ordinal);
        var currentRecords = current.Where(pair => !pair.Key.StartsWith("PaymentAccount/", StringComparison.Ordinal))
            .ToDictionary(pair => pair.Key, pair => NormalizeFinancialRecord(pair.Value), StringComparer.Ordinal);
        return originalRecords.Count != currentRecords.Count || originalRecords.Any(pair =>
            !currentRecords.TryGetValue(pair.Key, out var value) || !string.Equals(pair.Value, value, StringComparison.Ordinal));
    }

    private static string NormalizeFinancialRecord(string json)
    {
        using var document = JsonDocument.Parse(json);
        var properties = document.RootElement.EnumerateObject()
            .Where(property => property.Name is not "ownerAccountId" and not "paymentAccountId" and not "updatedAtUtc")
            .OrderBy(property => property.Name, StringComparer.Ordinal)
            .ToDictionary(property => property.Name, property => property.Value.Clone());
        return JsonSerializer.Serialize(properties, JsonOptions);
    }
}
