using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MeridianDesk.Core.Alerts;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Sync;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Sync;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Integrations.Google;

public sealed partial class GoogleSyncOrchestrator
{
    public async Task<GoogleRecordDeletionReview?> BeginRecordDeletionAsync(
        TransferRecordKind kind, Guid recordId, CancellationToken cancellationToken = default)
    {
        using var lookup = vaultSession.CreateDbContext();
        var existingTransfer = await lookup.RecordTransferOperations.AsNoTracking().FirstOrDefaultAsync(item =>
            item.RecordKind == kind && item.RecordId == recordId && item.State != TransferOperationState.Completed &&
            item.State != TransferOperationState.Cancelled, cancellationToken);
        if (existingTransfer is not null)
            return BuildTransferBlockedDeletionReview(kind, recordId, existingTransfer);
        var details = await FindDeletionRecordAsync(lookup, kind, recordId, cancellationToken);
        if (details is null || !details.OwnerAccountId.HasValue || string.IsNullOrWhiteSpace(details.ExternalRecordId))
            return null;

        await using var accounts = await _operationCoordinator
            .AcquireAsync([details.OwnerAccountId.Value], cancellationToken);
        await using var record = await _recordMutationCoordinator.AcquireAsync(kind, recordId, cancellationToken);
        using var db = vaultSession.CreateDbContext();
        existingTransfer = await db.RecordTransferOperations.AsNoTracking().FirstOrDefaultAsync(item =>
            item.RecordKind == kind && item.RecordId == recordId && item.State != TransferOperationState.Completed &&
            item.State != TransferOperationState.Cancelled, cancellationToken);
        if (existingTransfer is not null)
            return BuildTransferBlockedDeletionReview(kind, recordId, existingTransfer);
        details = await FindDeletionRecordAsync(db, kind, recordId, cancellationToken);
        if (details is null || !details.OwnerAccountId.HasValue || string.IsNullOrWhiteSpace(details.ExternalRecordId))
            return null;

        var operation = await db.GoogleRecordDeletionOperations.FirstOrDefaultAsync(
            item => item.RecordKind == kind && item.RecordId == recordId &&
                item.State != GoogleRecordDeletionState.Completed && item.State != GoogleRecordDeletionState.Cancelled,
            cancellationToken);
        if (operation is null)
        {
            operation = new GoogleRecordDeletionOperation
            {
                RecordKind = kind,
                RecordId = recordId,
                ConnectedAccountId = details.OwnerAccountId.Value,
                ContainerExternalId = details.ContainerExternalId,
                ExternalRecordId = details.ExternalRecordId,
                BaseSnapshotJson = details.BaseSnapshotJson,
                LocalSnapshotJson = details.LocalSnapshotJson,
                OriginalSyncState = details.OriginalSyncState,
                OriginalConflictSummary = details.OriginalConflictSummary,
                CreatedAtUtc = timeProvider.GetUtcNow(),
                UpdatedAtUtc = timeProvider.GetUtcNow()
            };
            db.GoogleRecordDeletionOperations.Add(operation);
        }
        else if (operation.ConnectedAccountId != details.OwnerAccountId.Value ||
                 operation.ExternalRecordId != details.ExternalRecordId ||
                 operation.ContainerExternalId != details.ContainerExternalId)
        {
            operation.State = GoogleRecordDeletionState.BlockedByTransfer;
            operation.LastError = "A identidade ou o dono do registro mudou durante a solicitação. Revise a transferência antes de excluir.";
            operation.UpdatedAtUtc = timeProvider.GetUtcNow();
            await ApplyDeletionMarkerAsync(db, operation, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return BuildDeletionReview(operation, details.Title, [], operation.LastError);
        }

        var activeTransfer = await db.RecordTransferOperations.AnyAsync(item => item.RecordKind == kind && item.RecordId == recordId &&
            item.State != TransferOperationState.Completed && item.State != TransferOperationState.Cancelled, cancellationToken);
        if (activeTransfer)
        {
            operation.State = GoogleRecordDeletionState.BlockedByTransfer;
            operation.LastError = "Este registro está em transferência de dono. Conclua ou cancele a transferência antes de solicitar a exclusão.";
            operation.UpdatedAtUtc = timeProvider.GetUtcNow();
            await ApplyDeletionMarkerAsync(db, operation, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return BuildDeletionReview(operation, details.Title, [], operation.LastError);
        }

        await db.SaveChangesAsync(cancellationToken);
        return await RefreshDeletionReviewCoreAsync(db, operation, details.Title, cancellationToken);
    }

    public async Task<GoogleRecordDeletionReview?> RefreshRecordDeletionAsync(Guid operationId, CancellationToken cancellationToken = default)
    {
        using var lookup = vaultSession.CreateDbContext();
        var identity = await lookup.GoogleRecordDeletionOperations.AsNoTracking().FirstOrDefaultAsync(item => item.Id == operationId, cancellationToken);
        if (identity is null)
            return null;
        await using var accounts = await _operationCoordinator
            .AcquireAsync([identity.ConnectedAccountId], cancellationToken);
        await using var record = await _recordMutationCoordinator.AcquireAsync(identity.RecordKind, identity.RecordId, cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var operation = await db.GoogleRecordDeletionOperations.FirstOrDefaultAsync(item => item.Id == operationId, cancellationToken);
        if (operation is null)
            return null;
        var details = await FindDeletionRecordAsync(db, operation.RecordKind, operation.RecordId, cancellationToken);
        if (details is null)
        {
            operation.State = GoogleRecordDeletionState.RemoteResultUnknown;
            operation.LastError = "O registro local não está disponível. Nenhuma nova exclusão foi enviada; revise o histórico e a transferência.";
            operation.UpdatedAtUtc = timeProvider.GetUtcNow();
            await db.SaveChangesAsync(cancellationToken);
            return BuildDeletionReview(operation, "Registro indisponível", [], operation.LastError);
        }
        return await RefreshDeletionReviewCoreAsync(db, operation, details.Title, cancellationToken);
    }

    public async Task<GoogleRecordDeletionReview?> AcceptRemoteVersionForDeletionAsync(
        Guid operationId, string expectedFingerprint, CancellationToken cancellationToken = default)
    {
        using var lookup = vaultSession.CreateDbContext();
        var identity = await lookup.GoogleRecordDeletionOperations.AsNoTracking().FirstOrDefaultAsync(item => item.Id == operationId, cancellationToken);
        if (identity is null)
            return null;
        await using var accounts = await _operationCoordinator
            .AcquireAsync([identity.ConnectedAccountId], cancellationToken);
        await using var record = await _recordMutationCoordinator.AcquireAsync(identity.RecordKind, identity.RecordId, cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var operation = await db.GoogleRecordDeletionOperations.FirstOrDefaultAsync(item => item.Id == operationId, cancellationToken);
        if (operation is null)
            return null;
        var details = await FindDeletionRecordAsync(db, operation.RecordKind, operation.RecordId, cancellationToken);
        if (details is null)
            return BuildDeletionReview(operation, "Registro indisponível", [], "O registro local não foi encontrado; nenhum dado foi excluído.");
        var review = await RefreshDeletionReviewCoreAsync(db, operation, details.Title, cancellationToken);
        if (review.IsPending || review.IsComplete || !review.NeedsRestoreConfirmation)
            return review;
        if (!FixedFingerprintEquals(expectedFingerprint, review.ConfirmationFingerprint))
            return review;

        await RecordDeletionHistoryAsync(db, operation, details.FullSnapshotJson, ChangeHistoryKind.ConflictDiscarded,
            "Google (restauração solicitada antes da exclusão)", cancellationToken);
        if (!TryApplyDeletionRemoteSnapshot(db, operation, review, timeProvider.GetUtcNow()))
        {
            operation.State = GoogleRecordDeletionState.PendingConnectivity;
            operation.LastError = "A versão consultada não pôde ser aplicada ao registro local. Revise novamente na Auditoria.";
            operation.UpdatedAtUtc = timeProvider.GetUtcNow();
            await db.SaveChangesAsync(cancellationToken);
            return BuildDeletionReview(operation, details.Title, review.Differences, operation.LastError);
        }
        var refreshedDetails = await FindDeletionRecordAsync(db, operation.RecordKind, operation.RecordId, cancellationToken);
        operation.LocalSnapshotJson = refreshedDetails?.LocalSnapshotJson ?? operation.LocalSnapshotJson;
        operation.OriginalSyncState = SyncState.Synced;
        operation.OriginalConflictSummary = null;
        operation.State = GoogleRecordDeletionState.NeedsFinalConfirmation;
        operation.LastError = null;
        operation.UpdatedAtUtc = timeProvider.GetUtcNow();
        operation.ConfirmationFingerprint = BuildDeletionFingerprint(operation, operation.ExpectedRemoteSnapshotJson, operation.LocalSnapshotJson);
        await ApplyDeletionMarkerAsync(db, operation, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return BuildDeletionReview(operation, refreshedDetails?.Title ?? details.Title, [],
            "O registro local agora corresponde à versão atual do Google. Confirme separadamente a exclusão definitiva na nuvem.");
    }

    public async Task<GoogleRecordDeletionReview?> ConfirmRecordDeletionAsync(
        Guid operationId, string expectedFingerprint, CancellationToken cancellationToken = default)
    {
        using var lookup = vaultSession.CreateDbContext();
        var identity = await lookup.GoogleRecordDeletionOperations.AsNoTracking().FirstOrDefaultAsync(item => item.Id == operationId, cancellationToken);
        if (identity is null)
            return null;
        await using var accounts = await _operationCoordinator
            .AcquireAsync([identity.ConnectedAccountId], cancellationToken);
        await using var record = await _recordMutationCoordinator.AcquireAsync(identity.RecordKind, identity.RecordId, cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var operation = await db.GoogleRecordDeletionOperations.FirstOrDefaultAsync(item => item.Id == operationId, cancellationToken);
        if (operation is null)
            return null;
        var details = await FindDeletionRecordAsync(db, operation.RecordKind, operation.RecordId, cancellationToken);
        if (details is null)
            return BuildDeletionReview(operation, "Registro indisponível", [], "O registro local não foi encontrado; nenhum dado foi excluído.");

        var currentReview = await RefreshDeletionReviewCoreAsync(db, operation, details.Title, cancellationToken);
        if (currentReview.IsPending || currentReview.IsComplete || currentReview.NeedsRestoreConfirmation)
            return currentReview;
        if (!FixedFingerprintEquals(expectedFingerprint, currentReview.ConfirmationFingerprint))
            return currentReview;

        var account = await db.ConnectedAccounts.FirstOrDefaultAsync(item => item.Id == operation.ConnectedAccountId, cancellationToken);
        if (account is null)
        {
            operation.State = GoogleRecordDeletionState.PendingConnectivity;
            operation.LastError = "A conta Google foi desconectada. Reconecte-a ou cancele esta solicitação na Auditoria.";
            operation.UpdatedAtUtc = timeProvider.GetUtcNow();
            await ApplyDeletionMarkerAsync(db, operation, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return BuildDeletionReview(operation, details.Title, [], operation.LastError);
        }
        var enabled = operation.RecordKind switch
        {
            TransferRecordKind.Contact => account.EnableContactsSync,
            TransferRecordKind.Event => account.EnableCalendarSync,
            TransferRecordKind.Task => account.EnableTasksSync,
            _ => false
        };
        if (!enabled)
        {
            operation.State = GoogleRecordDeletionState.PendingConnectivity;
            operation.LastError = "A sincronização deste serviço está desabilitada para a conta. Habilite-a para retomar ou cancele a solicitação.";
            operation.UpdatedAtUtc = timeProvider.GetUtcNow();
            await ApplyDeletionMarkerAsync(db, operation, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return BuildDeletionReview(operation, details.Title, [], operation.LastError);
        }

        operation.AttemptCount++;
        operation.State = GoogleRecordDeletionState.RemoteResultUnknown;
        operation.UpdatedAtUtc = timeProvider.GetUtcNow();
        operation.LastError = "A solicitação remota pode ter sido aceita; a próxima tentativa consultará o estado atual antes de repetir.";
        await ApplyDeletionMarkerAsync(db, operation, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);

        try
        {
            var accessToken = await EnsureValidAccessTokenAsync(account, cancellationToken);
            switch (operation.RecordKind)
            {
                case TransferRecordKind.Contact:
                    await syncPort.DeleteContactAsync(accessToken, operation.ExternalRecordId, cancellationToken);
                    break;
                case TransferRecordKind.Event:
                    if (string.IsNullOrWhiteSpace(operation.ExpectedRemoteETag))
                    {
                        operation.State = GoogleRecordDeletionState.PendingConnectivity;
                        operation.LastError = "O Google não forneceu uma versão verificável para este evento. O registro local foi preservado; consulte novamente pela Auditoria.";
                        operation.UpdatedAtUtc = timeProvider.GetUtcNow();
                        await ApplyDeletionMarkerAsync(db, operation, cancellationToken);
                        await db.SaveChangesAsync(cancellationToken);
                        return BuildDeletionReview(operation, details.Title, [], operation.LastError);
                    }
                    await syncPort.DeleteEventIfMatchAsync(accessToken, operation.ContainerExternalId,
                        operation.ExternalRecordId, operation.ExpectedRemoteETag, cancellationToken);
                    break;
                case TransferRecordKind.Task:
                    await syncPort.DeleteTaskAsync(accessToken, operation.ContainerExternalId,
                        operation.ExternalRecordId, cancellationToken);
                    break;
                default:
                    operation.State = GoogleRecordDeletionState.PendingConnectivity;
                    operation.LastError = "Este tipo de registro não oferece exclusão Google nesta ação.";
                    await ApplyDeletionMarkerAsync(db, operation, cancellationToken);
                    await db.SaveChangesAsync(cancellationToken);
                    return BuildDeletionReview(operation, details.Title, [], operation.LastError);
            }
            await FinalizeRemoteRecordDeletionAsync(db, operation, details.FullSnapshotJson, "Meridian → Google", cancellationToken);
            return BuildDeletionReview(operation, details.Title, [], "O registro foi removido no Google e no Meridian. A versão anterior está no Histórico.");
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            operation.LastError = "O Google informou que o evento mudou entre a conferência e a exclusão. Revise a nova versão.";
            await db.SaveChangesAsync(cancellationToken);
            return await RefreshDeletionReviewCoreAsync(db, operation, details.Title, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or IOException ||
                                   (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            operation.State = GoogleRecordDeletionState.RemoteResultUnknown;
            operation.LastError = "Não foi possível confirmar o resultado remoto. O registro local foi preservado; retome na Auditoria para consultar antes de tentar novamente.";
            operation.UpdatedAtUtc = timeProvider.GetUtcNow();
            await ApplyDeletionMarkerAsync(db, operation, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return BuildDeletionReview(operation, details.Title, [], operation.LastError);
        }
        catch (Exception ex)
        {
            await _diagnosticLog.TryWriteAsync(new RecordTransferOperation
            {
                Id = operation.Id,
                RecordKind = operation.RecordKind,
                RecordId = operation.RecordId,
                SourceAccountId = operation.ConnectedAccountId
            }, "exclusao-google", ex, cancellationToken);
            operation.State = GoogleRecordDeletionState.RemoteResultUnknown;
            operation.LastError = $"Falha inesperada ao confirmar a exclusão. O registro local foi preservado e o resultado será consultado antes de nova tentativa. Diagnóstico: {_diagnosticLog.PathName}";
            operation.UpdatedAtUtc = timeProvider.GetUtcNow();
            await ApplyDeletionMarkerAsync(db, operation, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return BuildDeletionReview(operation, details.Title, [], operation.LastError);
        }
    }

    public async Task CancelRecordDeletionAsync(Guid operationId, CancellationToken cancellationToken = default)
    {
        using var lookup = vaultSession.CreateDbContext();
        var identity = await lookup.GoogleRecordDeletionOperations.AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == operationId, cancellationToken);
        if (identity is null)
            return;
        await using var accounts = await _operationCoordinator
            .AcquireAsync([identity.ConnectedAccountId], cancellationToken);
        await using var record = await _recordMutationCoordinator.AcquireAsync(identity.RecordKind, identity.RecordId, cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var operation = await db.GoogleRecordDeletionOperations.FirstOrDefaultAsync(item => item.Id == operationId, cancellationToken);
        if (operation is null || operation.State is GoogleRecordDeletionState.Completed or GoogleRecordDeletionState.Cancelled)
            return;
        if (operation.State == GoogleRecordDeletionState.RemoteResultUnknown)
            throw new InvalidOperationException("Consulte a origem no Google antes de cancelar uma exclusão com resultado remoto incerto.");
        await RestoreDeletionMarkerAsync(db, operation, cancellationToken);
        operation.State = GoogleRecordDeletionState.Cancelled;
        operation.UpdatedAtUtc = timeProvider.GetUtcNow();
        operation.LastError = null;
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task ApplyPendingDeletionMarkersAsync(
        MeridianDeskDbContext db, Guid accountId, CancellationToken cancellationToken)
    {
        var operations = await db.GoogleRecordDeletionOperations
            .Where(item => item.ConnectedAccountId == accountId &&
                           item.State != GoogleRecordDeletionState.Completed && item.State != GoogleRecordDeletionState.Cancelled)
            .ToListAsync(cancellationToken);
        foreach (var operation in operations)
            await ApplyDeletionMarkerAsync(db, operation, cancellationToken);
    }

    private async Task ApplyDeletionMarkerAsync(
        MeridianDeskDbContext db, GoogleRecordDeletionOperation operation, CancellationToken cancellationToken)
    {
        var requiresAttention = operation.State is GoogleRecordDeletionState.NeedsRestoreConfirmation or
            GoogleRecordDeletionState.RemoteResultUnknown or GoogleRecordDeletionState.BlockedByTransfer ||
            operation.OriginalSyncState == SyncState.NeedsAttention;
        var state = requiresAttention ? SyncState.NeedsAttention : SyncState.Pending;
        var summary = requiresAttention
            ? operation.LastError ?? "Exclusão Google aguardando revisão na Auditoria."
            : operation.OriginalConflictSummary;

        switch (operation.RecordKind)
        {
            case TransferRecordKind.Contact:
                {
                    var provenance = await db.PersonProvenances.FirstOrDefaultAsync(item =>
                        item.PersonId == operation.RecordId && item.SourceKind == ContactSourceKind.GooglePeople &&
                        item.ExternalAccountId == operation.ConnectedAccountId.ToString(), cancellationToken);
                    if (provenance is null)
                        return;
                    provenance.SyncState = state;
                    provenance.ConflictSummary = summary;
                    break;
                }
            case TransferRecordKind.Event:
                {
                    var entity = await db.ScheduleEvents.FirstOrDefaultAsync(item => item.Id == operation.RecordId, cancellationToken);
                    if (entity is null)
                        return;
                    entity.SyncState = state;
                    entity.ConflictSummary = summary;
                    break;
                }
            case TransferRecordKind.Task:
                {
                    var entity = await db.TodoTasks.FirstOrDefaultAsync(item => item.Id == operation.RecordId, cancellationToken);
                    if (entity is null)
                        return;
                    entity.SyncState = state;
                    entity.ConflictSummary = summary;
                    break;
                }
        }
    }

    private static async Task RestoreDeletionMarkerAsync(
        MeridianDeskDbContext db, GoogleRecordDeletionOperation operation, CancellationToken cancellationToken)
    {
        switch (operation.RecordKind)
        {
            case TransferRecordKind.Contact:
                {
                    var provenance = await db.PersonProvenances.FirstOrDefaultAsync(item =>
                        item.PersonId == operation.RecordId && item.SourceKind == ContactSourceKind.GooglePeople &&
                        item.ExternalAccountId == operation.ConnectedAccountId.ToString(), cancellationToken);
                    if (provenance is null)
                        return;
                    provenance.SyncState = operation.OriginalSyncState;
                    provenance.ConflictSummary = operation.OriginalConflictSummary;
                    break;
                }
            case TransferRecordKind.Event:
                {
                    var entity = await db.ScheduleEvents.FirstOrDefaultAsync(item => item.Id == operation.RecordId, cancellationToken);
                    if (entity is null)
                        return;
                    entity.SyncState = operation.OriginalSyncState;
                    entity.ConflictSummary = operation.OriginalConflictSummary;
                    break;
                }
            case TransferRecordKind.Task:
                {
                    var entity = await db.TodoTasks.FirstOrDefaultAsync(item => item.Id == operation.RecordId, cancellationToken);
                    if (entity is null)
                        return;
                    entity.SyncState = operation.OriginalSyncState;
                    entity.ConflictSummary = operation.OriginalConflictSummary;
                    break;
                }
        }
    }

    private async Task<DeletionRecordDetails?> FindDeletionRecordAsync(
        MeridianDeskDbContext db, TransferRecordKind kind, Guid recordId, CancellationToken cancellationToken)
    {
        switch (kind)
        {
            case TransferRecordKind.Contact:
                {
                    var person = await db.People.Include(item => item.Phones).Include(item => item.Emails)
                        .Include(item => item.Addresses).Include(item => item.SocialProfiles).Include(item => item.Provenances)
                        .FirstOrDefaultAsync(item => item.Id == recordId, cancellationToken);
                    if (person is null)
                        return null;
                    var provenance = person.Provenances.FirstOrDefault(item => item.SourceKind == ContactSourceKind.GooglePeople &&
                        item.ExternalAccountId == person.OwnerAccountId.ToString());
                    return new DeletionRecordDetails(person.OwnerAccountId, string.Empty, provenance?.ExternalRecordId ?? string.Empty,
                        provenance?.BaseSnapshotJson, ContactAuditSnapshot.FromPerson(person).Serialize(), JsonSerializer.Serialize(person), person.FullName,
                        provenance?.SyncState ?? SyncState.Pending, provenance?.ConflictSummary);
                }
            case TransferRecordKind.Event:
                {
                    var ev = await db.ScheduleEvents.FirstOrDefaultAsync(item => item.Id == recordId, cancellationToken);
                    if (ev is null)
                        return null;
                    var source = ev.CalendarSourceId.HasValue
                        ? await db.CalendarSources.FirstOrDefaultAsync(item => item.Id == ev.CalendarSourceId.Value, cancellationToken)
                        : null;
                    return new DeletionRecordDetails(source?.ConnectedAccountId, source?.ExternalCalendarId ?? string.Empty,
                        ev.ExternalEventId ?? string.Empty, ev.BaseSnapshotJson, EventAuditSnapshot.FromEntity(ev).Serialize(),
                        JsonSerializer.Serialize(ev), ev.Title, ev.SyncState, ev.ConflictSummary);
                }
            case TransferRecordKind.Task:
                {
                    var task = await db.TodoTasks.FirstOrDefaultAsync(item => item.Id == recordId, cancellationToken);
                    if (task is null)
                        return null;
                    var source = task.TaskListSourceId.HasValue
                        ? await db.TaskListSources.FirstOrDefaultAsync(item => item.Id == task.TaskListSourceId.Value, cancellationToken)
                        : null;
                    return new DeletionRecordDetails(source?.ConnectedAccountId, source?.ExternalTaskListId ?? string.Empty,
                        task.ExternalTaskId ?? string.Empty, task.BaseSnapshotJson, TaskAuditSnapshot.FromEntity(task).Serialize(),
                        JsonSerializer.Serialize(task), task.Title, task.SyncState, task.ConflictSummary);
                }
            default:
                return null;
        }
    }

    private async Task<GoogleRecordDeletionReview> RefreshDeletionReviewCoreAsync(
        MeridianDeskDbContext db, GoogleRecordDeletionOperation operation, string title, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var transferPending = await db.RecordTransferOperations.AnyAsync(item => item.RecordKind == operation.RecordKind &&
            item.RecordId == operation.RecordId && item.State != TransferOperationState.Completed &&
            item.State != TransferOperationState.Cancelled, cancellationToken);
        if (transferPending)
        {
            operation.State = GoogleRecordDeletionState.BlockedByTransfer;
            operation.LastError = "Este registro está em transferência. Resolva a operação na Auditoria antes de continuar a exclusão.";
            operation.UpdatedAtUtc = now;
            await ApplyDeletionMarkerAsync(db, operation, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return BuildDeletionReview(operation, title, [], operation.LastError);
        }

        var details = await FindDeletionRecordAsync(db, operation.RecordKind, operation.RecordId, cancellationToken);
        if (details is null)
        {
            operation.State = GoogleRecordDeletionState.RemoteResultUnknown;
            operation.LastError = "O registro local desapareceu antes da conclusão. Nenhuma nova requisição de exclusão foi enviada.";
            operation.UpdatedAtUtc = now;
            await db.SaveChangesAsync(cancellationToken);
            return BuildDeletionReview(operation, title, [], operation.LastError);
        }

        var account = await db.ConnectedAccounts.FirstOrDefaultAsync(item => item.Id == operation.ConnectedAccountId, cancellationToken);
        if (account is null)
        {
            operation.State = GoogleRecordDeletionState.PendingConnectivity;
            operation.LastError = "A conta Google não está conectada neste cofre. Reconecte-a ou cancele a solicitação.";
            operation.UpdatedAtUtc = now;
            await ApplyDeletionMarkerAsync(db, operation, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return BuildDeletionReview(operation, details.Title, [], operation.LastError);
        }
        var serviceEnabled = operation.RecordKind switch
        {
            TransferRecordKind.Contact => account.EnableContactsSync && HasScopeOrEmpty(account.GrantedScopes, "contacts"),
            TransferRecordKind.Event => account.EnableCalendarSync && HasScopeOrEmpty(account.GrantedScopes, "calendar"),
            TransferRecordKind.Task => account.EnableTasksSync && HasScopeOrEmpty(account.GrantedScopes, "tasks"),
            _ => false
        };
        if (!serviceEnabled)
        {
            operation.State = GoogleRecordDeletionState.PendingConnectivity;
            operation.LastError = "A sincronização deste serviço está desabilitada ou sem autorização. Habilite o serviço para retomar ou cancele a solicitação.";
            operation.UpdatedAtUtc = now;
            await ApplyDeletionMarkerAsync(db, operation, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return BuildDeletionReview(operation, details.Title, [], operation.LastError);
        }

        RemoteDeletionSnapshot? remote;
        try
        {
            var accessToken = await EnsureValidAccessTokenAsync(account, cancellationToken);
            remote = await FetchRemoteDeletionSnapshotAsync(operation, accessToken, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or IOException ||
                                   ex is InvalidOperationException ||
                                   (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            operation.State = GoogleRecordDeletionState.PendingConnectivity;
            operation.LastError = "Não foi possível consultar o Google. O registro local foi preservado; tente novamente pela Auditoria quando a conexão e as credenciais estiverem disponíveis.";
            operation.UpdatedAtUtc = now;
            await ApplyDeletionMarkerAsync(db, operation, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return BuildDeletionReview(operation, details.Title, [], operation.LastError);
        }
        catch (Exception ex)
        {
            await _diagnosticLog.TryWriteAsync(new RecordTransferOperation
            {
                Id = operation.Id,
                RecordKind = operation.RecordKind,
                RecordId = operation.RecordId,
                SourceAccountId = operation.ConnectedAccountId
            }, "revisao-exclusao-google", ex, cancellationToken);
            operation.State = GoogleRecordDeletionState.PendingConnectivity;
            operation.LastError = $"Falha inesperada ao revisar a exclusão. Nenhum dado foi removido; tente novamente pela Auditoria. Diagnóstico: {_diagnosticLog.PathName}";
            operation.UpdatedAtUtc = now;
            await ApplyDeletionMarkerAsync(db, operation, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
            return BuildDeletionReview(operation, details.Title, [], operation.LastError);
        }

        if (remote is null)
        {
            var origin = operation.State == GoogleRecordDeletionState.RemoteResultUnknown
                ? "Google (resultado confirmado após tentativa do Meridian)"
                : "Google (removido no Google)";
            await FinalizeRemoteRecordDeletionAsync(db, operation, details.FullSnapshotJson, origin, cancellationToken);
            return BuildDeletionReview(operation, details.Title, [], "O registro já não existe no Google. A cópia local foi removida e registrada no Histórico como alteração originada no Google.");
        }

        var differences = ComputeDeletionDifferences(operation, details.LocalSnapshotJson, remote.Json);
        var localDiffersFromRemote = ComputeDeletionDifferences(operation, details.LocalSnapshotJson, remote.Json, remote.Json).Count > 0;
        operation.LocalSnapshotJson = details.LocalSnapshotJson;
        operation.ExpectedRemoteSnapshotJson = remote.Json;
        operation.ExpectedRemoteETag = remote.ETag;
        operation.ConfirmationFingerprint = BuildDeletionFingerprint(operation, remote.Json, details.LocalSnapshotJson);
        operation.State = localDiffersFromRemote
            ? GoogleRecordDeletionState.NeedsRestoreConfirmation
            : GoogleRecordDeletionState.NeedsFinalConfirmation;
        operation.LastError = null;
        operation.UpdatedAtUtc = now;
        await ApplyDeletionMarkerAsync(db, operation, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        var message = localDiffersFromRemote
            ? "A versão local diverge do Google. Confira os campos que serão descartados e aceite a restauração antes de confirmar a exclusão."
            : "A versão local corresponde à versão consultada no Google. Confirme a exclusão definitiva na nuvem.";
        return BuildDeletionReview(operation, details.Title, differences, message);
    }

    private async Task<RemoteDeletionSnapshot?> FetchRemoteDeletionSnapshotAsync(
        GoogleRecordDeletionOperation operation, string accessToken, CancellationToken cancellationToken)
    {
        switch (operation.RecordKind)
        {
            case TransferRecordKind.Contact:
                {
                    var page = await syncPort.FetchContactsAsync(accessToken, null, cancellationToken);
                    var remote = page.Items.FirstOrDefault(item => item.ExternalRecordId == operation.ExternalRecordId);
                    if (remote is null || remote.IsDeleted)
                        return null;
                    return new RemoteDeletionSnapshot(ContactAuditSnapshot.FromRemote(remote).Serialize(), remote.ETag, remote.FullName);
                }
            case TransferRecordKind.Event:
                {
                    var page = await syncPort.FetchEventsAsync(accessToken, operation.ContainerExternalId, null, cancellationToken);
                    var remote = page.Items.FirstOrDefault(item => item.ExternalEventId == operation.ExternalRecordId);
                    if (remote is null || remote.IsCancelled)
                        return null;
                    return new RemoteDeletionSnapshot(EventAuditSnapshot.FromRemote(remote).Serialize(), remote.ETag, remote.Title);
                }
            case TransferRecordKind.Task:
                {
                    var remoteTasks = await syncPort.FetchTasksAsync(accessToken, operation.ContainerExternalId, cancellationToken);
                    var remote = remoteTasks.FirstOrDefault(item => item.ExternalTaskId == operation.ExternalRecordId);
                    if (remote is null)
                        return null;
                    return new RemoteDeletionSnapshot(TaskAuditSnapshot.FromRemote(remote).Serialize(), remote.ETag, remote.Title);
                }
            default:
                return null;
        }
    }

    private static IReadOnlyList<SyncFieldDiff> ComputeDeletionDifferences(
        GoogleRecordDeletionOperation operation, string localJson, string remoteJson, string? baseSnapshotOverride = null)
    {
        var baseSnapshot = baseSnapshotOverride ?? operation.BaseSnapshotJson;
        return operation.RecordKind switch
        {
            TransferRecordKind.Contact => ContactAuditSnapshot.ComputeDiffs(
                ContactAuditSnapshot.TryDeserialize(baseSnapshot) ?? ContactAuditSnapshot.TryDeserialize(remoteJson),
                ContactAuditSnapshot.TryDeserialize(localJson) ?? new ContactAuditSnapshot(string.Empty, null, null, null, null, [], [], [], null),
                ContactAuditSnapshot.TryDeserialize(remoteJson)),
            TransferRecordKind.Event => EventAuditSnapshot.ComputeDiffs(
                EventAuditSnapshot.TryDeserialize(baseSnapshot) ?? EventAuditSnapshot.TryDeserialize(remoteJson),
                EventAuditSnapshot.TryDeserialize(localJson) ?? new EventAuditSnapshot(string.Empty, null, null, DateTimeOffset.MinValue, DateTimeOffset.MinValue, "UTC", false, null, null, false),
                EventAuditSnapshot.TryDeserialize(remoteJson)),
            TransferRecordKind.Task => TaskAuditSnapshot.ComputeDiffs(
                TaskAuditSnapshot.TryDeserialize(baseSnapshot) ?? TaskAuditSnapshot.TryDeserialize(remoteJson),
                TaskAuditSnapshot.TryDeserialize(localJson) ?? new TaskAuditSnapshot(string.Empty, null, null, false),
                TaskAuditSnapshot.TryDeserialize(remoteJson)),
            _ => []
        };
    }

    private bool TryApplyDeletionRemoteSnapshot(
        MeridianDeskDbContext db, GoogleRecordDeletionOperation operation, GoogleRecordDeletionReview review, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(operation.ExpectedRemoteSnapshotJson))
            return false;
        switch (operation.RecordKind)
        {
            case TransferRecordKind.Contact:
                {
                    var person = db.People.Include(item => item.Phones).Include(item => item.Emails).Include(item => item.Addresses)
                        .Include(item => item.Provenances).FirstOrDefault(item => item.Id == operation.RecordId);
                    var snapshot = ContactAuditSnapshot.TryDeserialize(operation.ExpectedRemoteSnapshotJson);
                    if (person is null || snapshot is null)
                        return false;
                    ApplyContactSnapshotToPerson(person, snapshot, now);
                    var provenance = person.Provenances.FirstOrDefault(item => item.SourceKind == ContactSourceKind.GooglePeople &&
                        item.ExternalAccountId == operation.ConnectedAccountId.ToString());
                    if (provenance is not null)
                    {
                        provenance.RemoteETag = operation.ExpectedRemoteETag;
                        provenance.BaseSnapshotJson = operation.ExpectedRemoteSnapshotJson;
                        provenance.RemoteConflictSnapshotJson = null;
                        provenance.RemoteConflictETag = null;
                        provenance.ConflictSummary = null;
                        provenance.SyncState = SyncState.Synced;
                    }
                    return true;
                }
            case TransferRecordKind.Event:
                {
                    var entity = db.ScheduleEvents.FirstOrDefault(item => item.Id == operation.RecordId);
                    var snapshot = EventAuditSnapshot.TryDeserialize(operation.ExpectedRemoteSnapshotJson);
                    if (entity is null || snapshot is null)
                        return false;
                    ApplyEventSnapshot(entity, snapshot, now);
                    entity.RemoteETag = operation.ExpectedRemoteETag;
                    entity.BaseSnapshotJson = operation.ExpectedRemoteSnapshotJson;
                    entity.RemoteConflictSnapshotJson = null;
                    entity.RemoteConflictETag = null;
                    entity.ConflictSummary = null;
                    entity.SyncState = SyncState.Synced;
                    return true;
                }
            case TransferRecordKind.Task:
                {
                    var entity = db.TodoTasks.FirstOrDefault(item => item.Id == operation.RecordId);
                    var snapshot = TaskAuditSnapshot.TryDeserialize(operation.ExpectedRemoteSnapshotJson);
                    if (entity is null || snapshot is null)
                        return false;
                    ApplyTaskSnapshot(entity, snapshot, now);
                    entity.RemoteETag = operation.ExpectedRemoteETag;
                    entity.BaseSnapshotJson = operation.ExpectedRemoteSnapshotJson;
                    entity.RemoteConflictSnapshotJson = null;
                    entity.RemoteConflictETag = null;
                    entity.ConflictSummary = null;
                    entity.SyncState = SyncState.Synced;
                    return true;
                }
            default:
                return false;
        }
    }

    private async Task FinalizeRemoteRecordDeletionAsync(
        MeridianDeskDbContext db, GoogleRecordDeletionOperation operation, string previousSnapshotJson,
        string origin, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        db.ChangeHistoryEntries.Add(new ChangeHistoryEntry
        {
            OwnerAccountId = operation.ConnectedAccountId,
            RecordKind = operation.RecordKind,
            RecordId = operation.RecordId,
            ChangeKind = ChangeHistoryKind.Deleted,
            ChangeOrigin = origin,
            SnapshotJson = previousSnapshotJson,
            OccurredAtUtc = now,
            ExpiresAtUtc = now.AddMonths(1)
        });
        switch (operation.RecordKind)
        {
            case TransferRecordKind.Contact:
                {
                    var entity = await db.People.FirstOrDefaultAsync(item => item.Id == operation.RecordId, cancellationToken);
                    if (entity is not null)
                    {
                        var alerts = await db.AlertItems.Where(item => item.SourceKind == AlertSourceKind.Birthday && item.SourceEntityId == entity.Id).ToListAsync(cancellationToken);
                        db.AlertItems.RemoveRange(alerts);
                        db.People.Remove(entity);
                    }
                    break;
                }
            case TransferRecordKind.Event:
                {
                    var entity = await db.ScheduleEvents.FirstOrDefaultAsync(item => item.Id == operation.RecordId, cancellationToken);
                    if (entity is not null)
                    {
                        var alerts = await db.AlertItems.Where(item => item.SourceKind == AlertSourceKind.Event && item.SourceEntityId == entity.Id).ToListAsync(cancellationToken);
                        db.AlertItems.RemoveRange(alerts);
                        db.ScheduleEvents.Remove(entity);
                    }
                    break;
                }
            case TransferRecordKind.Task:
                {
                    var entity = await db.TodoTasks.FirstOrDefaultAsync(item => item.Id == operation.RecordId, cancellationToken);
                    if (entity is not null)
                    {
                        var alerts = await db.AlertItems.Where(item => item.SourceKind == AlertSourceKind.Task && item.SourceEntityId == entity.Id).ToListAsync(cancellationToken);
                        db.AlertItems.RemoveRange(alerts);
                        db.TodoTasks.Remove(entity);
                    }
                    break;
                }
        }
        var oldDeletes = await db.SyncOutboxItems.Where(item => item.EntityId == operation.RecordId &&
            (item.OperationKind == OutboxOperationKind.DeleteEvent || item.OperationKind == OutboxOperationKind.DeleteTask)).ToListAsync(cancellationToken);
        db.SyncOutboxItems.RemoveRange(oldDeletes);
        operation.State = GoogleRecordDeletionState.Completed;
        operation.CompletedAtUtc = now;
        operation.UpdatedAtUtc = now;
        operation.LastError = null;
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task RecordDeletionHistoryAsync(
        MeridianDeskDbContext db, GoogleRecordDeletionOperation operation, string snapshot, ChangeHistoryKind kind,
        string origin, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        db.ChangeHistoryEntries.Add(new ChangeHistoryEntry
        {
            OwnerAccountId = operation.ConnectedAccountId,
            RecordKind = operation.RecordKind,
            RecordId = operation.RecordId,
            ChangeKind = kind,
            ChangeOrigin = origin,
            SnapshotJson = snapshot,
            OccurredAtUtc = now,
            ExpiresAtUtc = now.AddMonths(1)
        });
        await db.SaveChangesAsync(cancellationToken);
    }

    private static string BuildDeletionFingerprint(GoogleRecordDeletionOperation operation, string? remoteJson, string? localJson) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{operation.Id:N}|{operation.RecordKind}|{operation.RecordId:N}|{operation.ConnectedAccountId:N}|{remoteJson}|{localJson}"))).ToLowerInvariant();

    private static bool FixedFingerprintEquals(string? expected, string? actual) =>
        !string.IsNullOrWhiteSpace(expected) && !string.IsNullOrWhiteSpace(actual) &&
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(actual));

    private static GoogleRecordDeletionReview BuildDeletionReview(
        GoogleRecordDeletionOperation operation, string title, IReadOnlyList<SyncFieldDiff> differences, string? message) =>
        new(operation.Id, operation.RecordKind, operation.RecordId, operation.ConnectedAccountId, title, operation.State,
            operation.ConfirmationFingerprint ?? string.Empty, differences, message ?? operation.LastError ?? string.Empty);

    private static GoogleRecordDeletionReview BuildTransferBlockedDeletionReview(
        TransferRecordKind kind, Guid recordId, RecordTransferOperation transfer) =>
        new(Guid.Empty, kind, recordId, transfer.SourceAccountId ?? transfer.DestinationAccountId ?? Guid.Empty,
            "Registro em transferência", GoogleRecordDeletionState.BlockedByTransfer, string.Empty, [],
            "O dono deste registro está mudando. Resolva a transferência na Auditoria e solicite a exclusão novamente; nenhum dado foi alterado.");

    private static string GetDeletionOperationTitle(GoogleRecordDeletionOperation operation)
    {
        var json = operation.ExpectedRemoteSnapshotJson ?? operation.LocalSnapshotJson;
        return operation.RecordKind switch
        {
            TransferRecordKind.Contact => ContactAuditSnapshot.TryDeserialize(json)?.FullName ?? "Contato Google",
            TransferRecordKind.Event => EventAuditSnapshot.TryDeserialize(json)?.Title ?? "Evento Google",
            TransferRecordKind.Task => TaskAuditSnapshot.TryDeserialize(json)?.Title ?? "Tarefa Google",
            _ => "Registro Google"
        };
    }
}
