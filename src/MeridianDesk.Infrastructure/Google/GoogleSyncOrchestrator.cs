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
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.Google;

public sealed record AccountSyncReport(
    Guid AccountId,
    string Email,
    int OutboxProcessed,
    int ContactsPulled,
    int EventsPulled,
    int TasksPulled,
    int ConflictsFlagged,
    AccountStatus Status,
    string? ErrorMessage,
    bool BlockedByConflicts = false,
    int PrivateVaultConflicts = 0,
    int PrivateVaultPendingUpload = 0,
    string? PrivateVaultNotice = null,
    int PendingTransfers = 0);

public sealed class GoogleSyncOrchestrator(
    IVaultSession vaultSession,
    IGoogleAuthPort authPort,
    IGoogleSyncPort syncPort,
    TimeProvider timeProvider,
    GooglePrivateVaultSyncService? privateVaultSync = null,
    GoogleAccountAccessTokenProvider? accessTokenProvider = null,
    GoogleAccountOperationCoordinator? operationCoordinator = null,
    RecordMutationCoordinator? recordMutationCoordinator = null,
    TransferDiagnosticLog? diagnosticLog = null)
{
    private static readonly JsonSerializerOptions TransferSnapshotJsonOptions = new(JsonSerializerDefaults.Web);
    private readonly GoogleAccountOperationCoordinator _operationCoordinator = operationCoordinator ?? new GoogleAccountOperationCoordinator();
    private readonly RecordMutationCoordinator _recordMutationCoordinator = recordMutationCoordinator ?? new RecordMutationCoordinator();
    private readonly TransferDiagnosticLog _diagnosticLog = diagnosticLog ?? new TransferDiagnosticLog();
    private sealed record DeletionRecordDetails(Guid? OwnerAccountId, string ContainerExternalId, string ExternalRecordId,
        string? BaseSnapshotJson, string LocalSnapshotJson, string FullSnapshotJson, string Title,
        SyncState OriginalSyncState, string? OriginalConflictSummary);
    private sealed record RemoteDeletionSnapshot(string Json, string ETag, string Title);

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
        if (details is null || !details.OwnerAccountId.HasValue || string.IsNullOrWhiteSpace(details.ExternalRecordId)) return null;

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
        if (details is null || !details.OwnerAccountId.HasValue || string.IsNullOrWhiteSpace(details.ExternalRecordId)) return null;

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
        if (identity is null) return null;
        await using var accounts = await _operationCoordinator
            .AcquireAsync([identity.ConnectedAccountId], cancellationToken);
        await using var record = await _recordMutationCoordinator.AcquireAsync(identity.RecordKind, identity.RecordId, cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var operation = await db.GoogleRecordDeletionOperations.FirstOrDefaultAsync(item => item.Id == operationId, cancellationToken);
        if (operation is null) return null;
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
        if (identity is null) return null;
        await using var accounts = await _operationCoordinator
            .AcquireAsync([identity.ConnectedAccountId], cancellationToken);
        await using var record = await _recordMutationCoordinator.AcquireAsync(identity.RecordKind, identity.RecordId, cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var operation = await db.GoogleRecordDeletionOperations.FirstOrDefaultAsync(item => item.Id == operationId, cancellationToken);
        if (operation is null) return null;
        var details = await FindDeletionRecordAsync(db, operation.RecordKind, operation.RecordId, cancellationToken);
        if (details is null) return BuildDeletionReview(operation, "Registro indisponível", [], "O registro local não foi encontrado; nenhum dado foi excluído.");
        var review = await RefreshDeletionReviewCoreAsync(db, operation, details.Title, cancellationToken);
        if (review.IsPending || review.IsComplete || !review.NeedsRestoreConfirmation) return review;
        if (!FixedFingerprintEquals(expectedFingerprint, review.ConfirmationFingerprint)) return review;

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
        if (identity is null) return null;
        await using var accounts = await _operationCoordinator
            .AcquireAsync([identity.ConnectedAccountId], cancellationToken);
        await using var record = await _recordMutationCoordinator.AcquireAsync(identity.RecordKind, identity.RecordId, cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var operation = await db.GoogleRecordDeletionOperations.FirstOrDefaultAsync(item => item.Id == operationId, cancellationToken);
        if (operation is null) return null;
        var details = await FindDeletionRecordAsync(db, operation.RecordKind, operation.RecordId, cancellationToken);
        if (details is null) return BuildDeletionReview(operation, "Registro indisponível", [], "O registro local não foi encontrado; nenhum dado foi excluído.");

        var currentReview = await RefreshDeletionReviewCoreAsync(db, operation, details.Title, cancellationToken);
        if (currentReview.IsPending || currentReview.IsComplete || currentReview.NeedsRestoreConfirmation) return currentReview;
        if (!FixedFingerprintEquals(expectedFingerprint, currentReview.ConfirmationFingerprint)) return currentReview;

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
        if (identity is null) return;
        await using var accounts = await _operationCoordinator
            .AcquireAsync([identity.ConnectedAccountId], cancellationToken);
        await using var record = await _recordMutationCoordinator.AcquireAsync(identity.RecordKind, identity.RecordId, cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var operation = await db.GoogleRecordDeletionOperations.FirstOrDefaultAsync(item => item.Id == operationId, cancellationToken);
        if (operation is null || operation.State is GoogleRecordDeletionState.Completed or GoogleRecordDeletionState.Cancelled) return;
        if (operation.State == GoogleRecordDeletionState.RemoteResultUnknown)
            throw new InvalidOperationException("Consulte a origem no Google antes de cancelar uma exclusão com resultado remoto incerto.");
        await RestoreDeletionMarkerAsync(db, operation, cancellationToken);
        operation.State = GoogleRecordDeletionState.Cancelled;
        operation.UpdatedAtUtc = timeProvider.GetUtcNow();
        operation.LastError = null;
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task ApplyPendingDeletionMarkersAsync(
        Persistence.MeridianDeskDbContext db, Guid accountId, CancellationToken cancellationToken)
    {
        var operations = await db.GoogleRecordDeletionOperations
            .Where(item => item.ConnectedAccountId == accountId &&
                           item.State != GoogleRecordDeletionState.Completed && item.State != GoogleRecordDeletionState.Cancelled)
            .ToListAsync(cancellationToken);
        foreach (var operation in operations)
            await ApplyDeletionMarkerAsync(db, operation, cancellationToken);
    }

    private async Task ApplyDeletionMarkerAsync(
        Persistence.MeridianDeskDbContext db, GoogleRecordDeletionOperation operation, CancellationToken cancellationToken)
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
                if (provenance is null) return;
                provenance.SyncState = state;
                provenance.ConflictSummary = summary;
                break;
            }
            case TransferRecordKind.Event:
            {
                var entity = await db.ScheduleEvents.FirstOrDefaultAsync(item => item.Id == operation.RecordId, cancellationToken);
                if (entity is null) return;
                entity.SyncState = state;
                entity.ConflictSummary = summary;
                break;
            }
            case TransferRecordKind.Task:
            {
                var entity = await db.TodoTasks.FirstOrDefaultAsync(item => item.Id == operation.RecordId, cancellationToken);
                if (entity is null) return;
                entity.SyncState = state;
                entity.ConflictSummary = summary;
                break;
            }
        }
    }

    private static async Task RestoreDeletionMarkerAsync(
        Persistence.MeridianDeskDbContext db, GoogleRecordDeletionOperation operation, CancellationToken cancellationToken)
    {
        switch (operation.RecordKind)
        {
            case TransferRecordKind.Contact:
            {
                var provenance = await db.PersonProvenances.FirstOrDefaultAsync(item =>
                    item.PersonId == operation.RecordId && item.SourceKind == ContactSourceKind.GooglePeople &&
                    item.ExternalAccountId == operation.ConnectedAccountId.ToString(), cancellationToken);
                if (provenance is null) return;
                provenance.SyncState = operation.OriginalSyncState;
                provenance.ConflictSummary = operation.OriginalConflictSummary;
                break;
            }
            case TransferRecordKind.Event:
            {
                var entity = await db.ScheduleEvents.FirstOrDefaultAsync(item => item.Id == operation.RecordId, cancellationToken);
                if (entity is null) return;
                entity.SyncState = operation.OriginalSyncState;
                entity.ConflictSummary = operation.OriginalConflictSummary;
                break;
            }
            case TransferRecordKind.Task:
            {
                var entity = await db.TodoTasks.FirstOrDefaultAsync(item => item.Id == operation.RecordId, cancellationToken);
                if (entity is null) return;
                entity.SyncState = operation.OriginalSyncState;
                entity.ConflictSummary = operation.OriginalConflictSummary;
                break;
            }
        }
    }

    private async Task<DeletionRecordDetails?> FindDeletionRecordAsync(
        Persistence.MeridianDeskDbContext db, TransferRecordKind kind, Guid recordId, CancellationToken cancellationToken)
    {
        switch (kind)
        {
            case TransferRecordKind.Contact:
            {
                var person = await db.People.Include(item => item.Phones).Include(item => item.Emails)
                    .Include(item => item.Addresses).Include(item => item.SocialProfiles).Include(item => item.Provenances)
                    .FirstOrDefaultAsync(item => item.Id == recordId, cancellationToken);
                if (person is null) return null;
                var provenance = person.Provenances.FirstOrDefault(item => item.SourceKind == ContactSourceKind.GooglePeople &&
                    item.ExternalAccountId == person.OwnerAccountId.ToString());
                return new DeletionRecordDetails(person.OwnerAccountId, string.Empty, provenance?.ExternalRecordId ?? string.Empty,
                    provenance?.BaseSnapshotJson, ContactAuditSnapshot.FromPerson(person).Serialize(), JsonSerializer.Serialize(person), person.FullName,
                    provenance?.SyncState ?? SyncState.Pending, provenance?.ConflictSummary);
            }
            case TransferRecordKind.Event:
            {
                var ev = await db.ScheduleEvents.FirstOrDefaultAsync(item => item.Id == recordId, cancellationToken);
                if (ev is null) return null;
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
                if (task is null) return null;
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
        Persistence.MeridianDeskDbContext db, GoogleRecordDeletionOperation operation, string title, CancellationToken cancellationToken)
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
                if (remote is null || remote.IsDeleted) return null;
                return new RemoteDeletionSnapshot(ContactAuditSnapshot.FromRemote(remote).Serialize(), remote.ETag, remote.FullName);
            }
            case TransferRecordKind.Event:
            {
                var page = await syncPort.FetchEventsAsync(accessToken, operation.ContainerExternalId, null, cancellationToken);
                var remote = page.Items.FirstOrDefault(item => item.ExternalEventId == operation.ExternalRecordId);
                if (remote is null || remote.IsCancelled) return null;
                return new RemoteDeletionSnapshot(EventAuditSnapshot.FromRemote(remote).Serialize(), remote.ETag, remote.Title);
            }
            case TransferRecordKind.Task:
            {
                var remoteTasks = await syncPort.FetchTasksAsync(accessToken, operation.ContainerExternalId, cancellationToken);
                var remote = remoteTasks.FirstOrDefault(item => item.ExternalTaskId == operation.ExternalRecordId);
                if (remote is null) return null;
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
        Persistence.MeridianDeskDbContext db, GoogleRecordDeletionOperation operation, GoogleRecordDeletionReview review, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(operation.ExpectedRemoteSnapshotJson)) return false;
        switch (operation.RecordKind)
        {
            case TransferRecordKind.Contact:
            {
                var person = db.People.Include(item => item.Phones).Include(item => item.Emails).Include(item => item.Addresses)
                    .Include(item => item.Provenances).FirstOrDefault(item => item.Id == operation.RecordId);
                var snapshot = ContactAuditSnapshot.TryDeserialize(operation.ExpectedRemoteSnapshotJson);
                if (person is null || snapshot is null) return false;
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
                if (entity is null || snapshot is null) return false;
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
                if (entity is null || snapshot is null) return false;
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
        Persistence.MeridianDeskDbContext db, GoogleRecordDeletionOperation operation, string previousSnapshotJson,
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
        Persistence.MeridianDeskDbContext db, GoogleRecordDeletionOperation operation, string snapshot, ChangeHistoryKind kind,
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

    public async Task<Result<ConnectedAccount>> ConnectAccountAsync(
        IReadOnlyList<string> scopes,
        string colorHex = "#2563EB",
        bool? enableContacts = null,
        bool? enableCalendar = null,
        bool? enableTasks = null,
        GoogleOAuthClientCredentials? pendingCredentials = null,
        bool enableMeridianDataBackup = true,
        Guid? oauthProfileId = null,
        CancellationToken cancellationToken = default)
    {
        using var dbCheck = vaultSession.CreateDbContext();
        var currentCount = await dbCheck.ConnectedAccounts.CountAsync(
            a => a.Provider == AccountProviderKind.Google, cancellationToken);

        if (currentCount >= ConnectedAccount.MaxGoogleAccountsPerVault)
        {
            return Result<ConnectedAccount>.Fail(
                $"Limite de {ConnectedAccount.MaxGoogleAccountsPerVault} contas Google por cofre atingido.");
        }

        GoogleOAuthClientCredentials? selectedCredentials = pendingCredentials;
        if (oauthProfileId.HasValue)
        {
            if (pendingCredentials is not null)
            {
                return Result<ConnectedAccount>.Fail("Escolha um perfil OAuth salvo ou forneça novas credenciais, não ambos.");
            }
            var profile = await dbCheck.GoogleOAuthProfiles.AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == oauthProfileId.Value, cancellationToken);
            if (profile is null) return Result<ConnectedAccount>.Fail("Perfil OAuth não encontrado.");
            var profileClientId = vaultSession.UnprotectSecret(profile.EncryptedClientId, VaultCrypto.GoogleOAuthClientIdPurpose);
            var profileClientSecret = vaultSession.UnprotectSecret(profile.EncryptedClientSecret, VaultCrypto.GoogleOAuthClientSecretPurpose);
            if (string.IsNullOrWhiteSpace(profileClientId)) return Result<ConnectedAccount>.Fail("Credenciais do perfil OAuth não puderam ser lidas.");
            selectedCredentials = new GoogleOAuthClientCredentials(profileClientId, profileClientSecret);
        }

        var requestedScopes = scopes.ToList();
        const string appDataScope = "https://www.googleapis.com/auth/drive.appdata";
        if (enableMeridianDataBackup && !requestedScopes.Contains(appDataScope, StringComparer.OrdinalIgnoreCase))
        {
            requestedScopes.Add(appDataScope);
        }
        var tokenResult = selectedCredentials is not null
            ? await authPort.AuthorizeInteractiveAsync(requestedScopes, selectedCredentials, cancellationToken)
            : await authPort.AuthorizeInteractiveAsync(requestedScopes, cancellationToken);

        var hasContactsScope = scopes.Any(s => s.Contains("contacts", StringComparison.OrdinalIgnoreCase));
        var hasCalendarScope = scopes.Any(s => s.Contains("calendar", StringComparison.OrdinalIgnoreCase));
        var hasTasksScope = scopes.Any(s => s.Contains("tasks", StringComparison.OrdinalIgnoreCase));

        var wantContacts = enableContacts ?? hasContactsScope;
        var wantCalendar = enableCalendar ?? hasCalendarScope;
        var wantTasks = enableTasks ?? hasTasksScope;

        var resolvedOAuthProfileId = await ResolveOrCreateOAuthProfileAsync(
            dbCheck,
            selectedCredentials,
            cancellationToken);

        var encryptedAccess = string.IsNullOrWhiteSpace(tokenResult.AccessToken)
            ? null
            : vaultSession.ProtectSecret(tokenResult.AccessToken, VaultCrypto.GoogleAccountAccessTokenPurpose);
        var encryptedRefresh = string.IsNullOrWhiteSpace(tokenResult.RefreshToken)
            ? null
            : vaultSession.ProtectSecret(tokenResult.RefreshToken, VaultCrypto.GoogleAccountRefreshTokenPurpose);

        var existing = await dbCheck.ConnectedAccounts.FirstOrDefaultAsync(
            a => a.Provider == AccountProviderKind.Google && a.ExternalAccountId == tokenResult.ExternalAccountId,
            cancellationToken);

        if (existing is not null)
        {
            existing.Email = tokenResult.Email;
            existing.DisplayName = tokenResult.DisplayName;
            existing.EncryptedAccessToken = encryptedAccess;
            if (!string.IsNullOrWhiteSpace(encryptedRefresh))
            {
                existing.EncryptedRefreshToken = encryptedRefresh;
            }
            existing.TokenExpiresAtUtc = tokenResult.ExpiresAtUtc;
            existing.GrantedScopes = tokenResult.GrantedScopes;
            existing.OAuthProfileId = resolvedOAuthProfileId ?? existing.OAuthProfileId;
            existing.EnableContactsSync = enableContacts ?? (existing.EnableContactsSync && hasContactsScope) || wantContacts;
            existing.EnableCalendarSync = enableCalendar ?? (existing.EnableCalendarSync && hasCalendarScope) || wantCalendar;
            existing.EnableTasksSync = enableTasks ?? (existing.EnableTasksSync && hasTasksScope) || wantTasks;
            existing.EnableMeridianDataBackup = enableMeridianDataBackup;
            existing.Status = AccountStatus.Active;
            existing.LastError = null;
            await SyncPrimaryContactsAccountSettingAsync(dbCheck, existing, cancellationToken);
            await dbCheck.SaveChangesAsync(cancellationToken);
            return Result<ConnectedAccount>.Ok(existing);
        }

        var account = new ConnectedAccount
        {
            Provider = AccountProviderKind.Google,
            ExternalAccountId = tokenResult.ExternalAccountId,
            Email = tokenResult.Email,
            DisplayName = tokenResult.DisplayName,
            ColorHex = colorHex,
            EncryptedAccessToken = encryptedAccess,
            EncryptedRefreshToken = encryptedRefresh,
            TokenExpiresAtUtc = tokenResult.ExpiresAtUtc,
            GrantedScopes = tokenResult.GrantedScopes,
            OAuthProfileId = resolvedOAuthProfileId,
            EnableContactsSync = wantContacts,
            EnableCalendarSync = wantCalendar,
            EnableTasksSync = wantTasks,
            EnableMeridianDataBackup = enableMeridianDataBackup,
            Status = AccountStatus.Active,
            LastSyncOutcome = SyncOutcomeKind.Never,
            LastSyncSummary = "Conectada · aguardando sincronização manual"
        };

        dbCheck.ConnectedAccounts.Add(account);
        await SyncPrimaryContactsAccountSettingAsync(dbCheck, account, cancellationToken);
        await dbCheck.SaveChangesAsync(cancellationToken);
        return Result<ConnectedAccount>.Ok(account);
    }

    private async Task<Guid?> ResolveOrCreateOAuthProfileAsync(
        Persistence.MeridianDeskDbContext db,
        GoogleOAuthClientCredentials? credentials,
        CancellationToken cancellationToken)
    {
        string? clientId = credentials?.ClientId;
        string? clientSecret = credentials?.ClientSecret;
        if (string.IsNullOrWhiteSpace(clientId))
        {
            var settings = await db.Settings.AsNoTracking().FirstOrDefaultAsync(cancellationToken);
            clientId = vaultSession.UnprotectSecret(settings?.EncryptedGoogleOAuthClientId, VaultCrypto.GoogleOAuthClientIdPurpose);
            clientSecret = vaultSession.UnprotectSecret(settings?.EncryptedGoogleOAuthClientSecret, VaultCrypto.GoogleOAuthClientSecretPurpose);
        }
        if (string.IsNullOrWhiteSpace(clientId)) return null;

        // Reuse an identical profile across this person's Google accounts, avoiding duplicate secrets.
        var profiles = await db.GoogleOAuthProfiles.ToListAsync(cancellationToken);
        foreach (var profile in profiles)
        {
            var existingId = vaultSession.UnprotectSecret(profile.EncryptedClientId, VaultCrypto.GoogleOAuthClientIdPurpose);
            var existingSecret = vaultSession.UnprotectSecret(profile.EncryptedClientSecret, VaultCrypto.GoogleOAuthClientSecretPurpose);
            if (string.Equals(existingId, clientId.Trim(), StringComparison.Ordinal) &&
                string.Equals(existingSecret, string.IsNullOrWhiteSpace(clientSecret) ? null : clientSecret.Trim(), StringComparison.Ordinal))
            {
                return profile.Id;
            }
        }

        var now = timeProvider.GetUtcNow();
        var created = new GoogleOAuthProfile
        {
            Name = $"OAuth {profiles.Count + 1}",
            EncryptedClientId = vaultSession.ProtectSecret(clientId.Trim(), VaultCrypto.GoogleOAuthClientIdPurpose),
            EncryptedClientSecret = string.IsNullOrWhiteSpace(clientSecret)
                ? null
                : vaultSession.ProtectSecret(clientSecret.Trim(), VaultCrypto.GoogleOAuthClientSecretPurpose),
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
        db.GoogleOAuthProfiles.Add(created);
        return created.Id;
    }

    public async Task RemoveOAuthCredentialsAsync(CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        if (await db.ConnectedAccounts.AnyAsync(a => a.Provider == AccountProviderKind.Google, cancellationToken))
        {
            throw new InvalidOperationException("Há contas Google conectadas. Remova cada conta pelo fluxo de remoção local para revisar pendências e limpar os dados com segurança.");
        }
        var settings = await db.Settings.FirstOrDefaultAsync(cancellationToken);
        if (settings is not null)
        {
            settings.EncryptedGoogleOAuthClientId = null;
            settings.EncryptedGoogleOAuthClientSecret = null;
            settings.GoogleContactsAccountId = null;
        }
        db.GoogleOAuthProfiles.RemoveRange(await db.GoogleOAuthProfiles.ToListAsync(cancellationToken));
        await db.SaveChangesAsync(cancellationToken);
    }

    private static async Task SyncPrimaryContactsAccountSettingAsync(
        Persistence.MeridianDeskDbContext db,
        ConnectedAccount account,
        CancellationToken cancellationToken)
    {
        var settings = await db.Settings.FirstOrDefaultAsync(cancellationToken);
        if (settings is null) return;

        if (account.EnableContactsSync && !settings.GoogleContactsAccountId.HasValue)
        {
            settings.GoogleContactsAccountId = account.Id;
        }
        else if (!account.EnableContactsSync && settings.GoogleContactsAccountId == account.Id)
        {
            settings.GoogleContactsAccountId = null;
        }
    }

    public async Task<IReadOnlyList<AccountSyncReport>> SyncAllAccountsAsync(CancellationToken cancellationToken = default) =>
        await RunAllAccountsAsync(pullOnly: false, pushUnlinkedLocals: false, domainFilter: null, cancellationToken);

    public async Task<IReadOnlyList<AccountSyncReport>> SyncDomainAsync(
        SyncAuditDomainKind domain,
        CancellationToken cancellationToken = default) =>
        await RunAllAccountsAsync(pullOnly: false, pushUnlinkedLocals: false, domainFilter: domain, cancellationToken);

    public async Task<IReadOnlyList<AccountSyncReport>> CheckCloudUpdatesOnlyAsync(CancellationToken cancellationToken = default) =>
        await RunAllAccountsAsync(pullOnly: true, pushUnlinkedLocals: false, domainFilter: null, cancellationToken);

    private async Task<IReadOnlyList<AccountSyncReport>> RunAllAccountsAsync(
        bool pullOnly,
        bool pushUnlinkedLocals,
        SyncAuditDomainKind? domainFilter,
        CancellationToken cancellationToken)
    {
        List<Guid> accountIds;
        using (var db = vaultSession.CreateDbContext())
        {
            accountIds = await db.ConnectedAccounts
                .AsNoTracking()
                .Where(a => a.Provider == AccountProviderKind.Google)
                .Select(a => a.Id)
                .ToListAsync(cancellationToken);
        }

        await using var accountOperations = await _operationCoordinator
            .AcquireAsync(accountIds, cancellationToken);

        if (!pullOnly)
        {
            // Bring every enabled account current before the first outbound operation. A failed
            // receive or unresolved conflict anywhere blocks the outbound phase for all accounts.
            var preflight = new List<AccountSyncReport>(accountIds.Count);
            foreach (var id in accountIds)
            {
                preflight.Add(await SyncSingleAccountInternalAsync(id, pullOnly: true, pushUnlinkedLocals: false, domainFilter, cancellationToken));
            }
            if (preflight.Any(r => r.ErrorMessage is not null || r.BlockedByConflicts || r.Status != AccountStatus.Active))
            {
                return preflight;
            }

            var outbound = new List<AccountSyncReport>(accountIds.Count);
            foreach (var id in accountIds)
            {
                // This second receive is a cheap cursor check and preserves SyncSingle's safety
                // contract if the remote changed between preflight and send.
                outbound.Add(await SyncSingleAccountInternalAsync(id, pullOnly: false, pushUnlinkedLocals: false, domainFilter, cancellationToken));
            }
            return outbound;
        }

        var reports = new List<AccountSyncReport>(accountIds.Count);
        foreach (var id in accountIds)
        {
            reports.Add(await SyncSingleAccountInternalAsync(id, pullOnly, pushUnlinkedLocals, domainFilter, cancellationToken));
        }
        return reports;
    }

    public async Task<AccountSyncReport> SyncSingleAccountAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        await using var accountOperation = await _operationCoordinator
            .AcquireAsync([accountId], cancellationToken);
        return await SyncSingleAccountInternalAsync(accountId, pullOnly: false, pushUnlinkedLocals: false, domainFilter: null, cancellationToken);
    }

    public async Task<GooglePrivateVaultConflictPreview> GetPrivateVaultConflictPreviewAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        if (privateVaultSync is null) throw new InvalidOperationException("A auditoria do cofre privado não está disponível.");
        await using var accountOperation = await _operationCoordinator
            .AcquireAsync([accountId], cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var account = await db.ConnectedAccounts.FirstOrDefaultAsync(item => item.Id == accountId, cancellationToken)
            ?? throw new InvalidOperationException("Conta Google não encontrada.");
        var accessToken = await EnsureValidAccessTokenAsync(account, cancellationToken);
        return await privateVaultSync.GetMultiHeadConflictPreviewAsync(db, account, accessToken, cancellationToken);
    }

    public async Task<IReadOnlyList<GooglePrivateVaultConflictAccount>> GetPrivateVaultConflictAccountsAsync(CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        return await (from state in db.PrivateVaultSyncStates.AsNoTracking()
                      join account in db.ConnectedAccounts.AsNoTracking() on state.ConnectedAccountId equals account.Id
                      where state.ConflictSummary != null
                      orderby account.Email
                      select new GooglePrivateVaultConflictAccount(account.Id, account.Email, state.ConflictSummary!))
            .ToListAsync(cancellationToken);
    }

    public async Task<GooglePrivateVaultStatus> GetPrivateVaultStatusAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        if (privateVaultSync is null) throw new InvalidOperationException("O estado do cofre privado não está disponível.");
        await using var accountOperation = await _operationCoordinator
            .AcquireAsync([accountId], cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var account = await db.ConnectedAccounts.FirstOrDefaultAsync(item => item.Id == accountId, cancellationToken)
            ?? throw new InvalidOperationException("Conta Google não encontrada.");
        if (!account.EnableMeridianDataBackup || !account.GrantedScopes.Contains("drive.appdata", StringComparison.OrdinalIgnoreCase))
            return await privateVaultSync.GetStatusAsync(db, account, string.Empty, cancellationToken);
        var accessToken = await EnsureValidAccessTokenAsync(account, cancellationToken);
        return await privateVaultSync.GetStatusAsync(db, account, accessToken, cancellationToken);
    }

    public async Task<GooglePrivateVaultSyncResult> SyncPrivateVaultNowAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        if (privateVaultSync is null) throw new InvalidOperationException("A sincronização da cópia privada não está disponível.");
        await using var accountOperation = await _operationCoordinator.AcquireAsync([accountId], cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var account = await db.ConnectedAccounts.FirstOrDefaultAsync(item => item.Id == accountId, cancellationToken)
            ?? throw new InvalidOperationException("Conta Google não encontrada.");
        if (!account.EnableMeridianDataBackup)
            return new GooglePrivateVaultSyncResult(0, 0, [], "A cópia privada está desativada nesta conta.");
        if (await db.RecordTransferOperations.AnyAsync(operation =>
                (operation.SourceAccountId == accountId || operation.DestinationAccountId == accountId) &&
                operation.State != TransferOperationState.Completed && operation.State != TransferOperationState.Cancelled,
                cancellationToken))
            return new GooglePrivateVaultSyncResult(0, 0, [], "Conclua ou cancele as transferências pendentes antes de atualizar a cópia privada.");
        var accessToken = await EnsureValidAccessTokenAsync(account, cancellationToken);
        return await privateVaultSync.SyncAsync(db, account, accessToken, allowUpload: true, cancellationToken);
    }

    public async Task<int> ResolvePrivateVaultConflictsAsync(
        Guid accountId, IReadOnlyDictionary<string, string> selections, CancellationToken cancellationToken = default)
    {
        if (privateVaultSync is null) throw new InvalidOperationException("A resolução do cofre privado não está disponível.");
        await using var accountOperation = await _operationCoordinator
            .AcquireAsync([accountId], cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var account = await db.ConnectedAccounts.FirstOrDefaultAsync(item => item.Id == accountId, cancellationToken)
            ?? throw new InvalidOperationException("Conta Google não encontrada.");
        if (await db.RecordTransferOperations.AnyAsync(operation =>
                (operation.SourceAccountId == accountId || operation.DestinationAccountId == accountId) &&
                operation.State != TransferOperationState.Completed && operation.State != TransferOperationState.Cancelled,
                cancellationToken))
            throw new InvalidOperationException("Resolva a transferência de dono pendente antes dos conflitos da cópia privada.");
        var accessToken = await EnsureValidAccessTokenAsync(account, cancellationToken);
        return await privateVaultSync.ResolveMultiHeadConflictsAsync(db, account, accessToken, selections, cancellationToken);
    }

    public async Task<AccountSyncReport> SyncDomainForAccountAsync(
        Guid accountId,
        SyncAuditDomainKind domain,
        CancellationToken cancellationToken = default)
    {
        await using var accountOperation = await _operationCoordinator
            .AcquireAsync([accountId], cancellationToken);
        return await SyncSingleAccountInternalAsync(accountId, pullOnly: false, pushUnlinkedLocals: false, domainFilter: domain, cancellationToken);
    }

    public async Task<AccountSyncReport> CheckAccountCloudUpdatesOnlyAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        await using var accountOperation = await _operationCoordinator
            .AcquireAsync([accountId], cancellationToken);
        return await SyncSingleAccountInternalAsync(accountId, pullOnly: true, pushUnlinkedLocals: false, domainFilter: null, cancellationToken);
    }

    private async Task<AccountSyncReport> SyncSingleAccountInternalAsync(
        Guid accountId,
        bool pullOnly,
        bool pushUnlinkedLocals,
        SyncAuditDomainKind? domainFilter,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        using var db = vaultSession.CreateDbContext();
        var account = await db.ConnectedAccounts.FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken);
        if (account is null)
        {
            return new AccountSyncReport(accountId, "", 0, 0, 0, 0, 0, AccountStatus.Revoked, "Conta não encontrada.");
        }

        var outboxCount = 0;
        var contactsCount = 0;
        var eventsCount = 0;
        var tasksCount = 0;
        var newlyFlaggedConflicts = 0;
        GooglePrivateVaultSyncResult? privateVaultResult = null;

        var isContactsEnabledForAccount =
            (domainFilter is null or SyncAuditDomainKind.Contact) &&
            account.EnableContactsSync &&
            HasScopeOrEmpty(account.GrantedScopes, "contacts");
        var isCalendarEnabledForAccount =
            (domainFilter is null or SyncAuditDomainKind.Event) &&
            account.EnableCalendarSync &&
            HasScopeOrEmpty(account.GrantedScopes, "calendar");
        var isTasksEnabledForAccount =
            (domainFilter is null or SyncAuditDomainKind.Task) &&
            account.EnableTasksSync &&
            HasScopeOrEmpty(account.GrantedScopes, "tasks");
        var isPrivateBackupEnabledForAccount = domainFilter is null && privateVaultSync is not null &&
            account.EnableMeridianDataBackup &&
            account.GrantedScopes.Contains("drive.appdata", StringComparison.OrdinalIgnoreCase);

        var selectedDomainIsEnabled = domainFilter switch
        {
            SyncAuditDomainKind.Contact => isContactsEnabledForAccount,
            SyncAuditDomainKind.Event => isCalendarEnabledForAccount,
            SyncAuditDomainKind.Task => isTasksEnabledForAccount,
            null => true,
            _ => false
        };
        if (domainFilter.HasValue && !selectedDomainIsEnabled)
        {
            return new AccountSyncReport(account.Id, account.Email, 0, 0, 0, 0, 0, AccountStatus.Active,
                $"A sincronização de {domainFilter.Value} está desabilitada para esta conta.");
        }

        if (!isContactsEnabledForAccount && !isCalendarEnabledForAccount && !isTasksEnabledForAccount && !isPrivateBackupEnabledForAccount)
        {
            return new AccountSyncReport(account.Id, account.Email, 0, 0, 0, 0, 0, AccountStatus.Active,
                "Nenhum serviço Google está habilitado para sincronização nesta conta.");
        }

        try
        {
            var accessToken = await EnsureValidAccessTokenAsync(account, cancellationToken);

            var activeTransferOperations = await db.RecordTransferOperations
                .Where(operation => (operation.SourceAccountId == account.Id || operation.DestinationAccountId == account.Id) &&
                                    operation.State != TransferOperationState.Completed && operation.State != TransferOperationState.Cancelled)
                .ToListAsync(cancellationToken);

            // 1. PULL FIRST (detect remote changes & 3-way conflicts BEFORE pushing anything)
            if (isContactsEnabledForAccount)
            {
                var peopleRes = await syncPort.FetchContactsAsync(accessToken, account.PeopleSyncToken, cancellationToken);
                if (peopleRes.SyncTokenExpired)
                {
                    account.PeopleSyncToken = null;
                    peopleRes = await syncPort.FetchContactsAsync(accessToken, null, cancellationToken);
                }

                foreach (var remote in peopleRes.Items)
                {
                    if (remote.IsDeleted)
                    {
                        if (await ApplyRemoteContactDeletionAsync(db, account, activeTransferOperations, remote, now, cancellationToken))
                            newlyFlaggedConflicts++;
                        contactsCount++;
                        continue;
                    }
                    var transferResult = await HandleTransferredContactPullAsync(db, account, activeTransferOperations, remote, now, cancellationToken);
                    if (transferResult.Handled)
                    {
                        if (transferResult.Conflict) newlyFlaggedConflicts++;
                        contactsCount++;
                        continue;
                    }
                    var conflict = await ReconcileRemoteContactAsync(db, account, remote, now, cancellationToken);
                    if (conflict) newlyFlaggedConflicts++;
                    contactsCount++;
                }
                account.PeopleSyncToken = peopleRes.NextSyncToken ?? account.PeopleSyncToken;
            }

            if (isCalendarEnabledForAccount)
            {
                var remoteCalendars = await syncPort.ListCalendarsAsync(accessToken, cancellationToken);
                foreach (var rc in remoteCalendars)
                {
                    var cal = await db.CalendarSources.FirstOrDefaultAsync(
                        c => c.ConnectedAccountId == account.Id && c.ExternalCalendarId == rc.ExternalCalendarId,
                        cancellationToken);

                    if (cal is null)
                    {
                        cal = new CalendarSource
                        {
                            ConnectedAccountId = account.Id,
                            ExternalCalendarId = rc.ExternalCalendarId,
                            Name = rc.Name,
                            ColorHex = rc.ColorHex,
                            IsReadOnly = rc.IsReadOnly,
                            AccessRole = rc.AccessRole,
                            DataOwner = rc.DataOwner,
                            IsPrimary = rc.IsPrimary,
                            IsDefault = rc.IsPrimary
                        };
                        db.CalendarSources.Add(cal);
                        await db.SaveChangesAsync(cancellationToken);
                    }
                    else
                    {
                        cal.Name = rc.Name;
                        cal.IsReadOnly = rc.IsReadOnly;
                        cal.AccessRole = rc.AccessRole;
                        cal.DataOwner = rc.DataOwner;
                        cal.IsPrimary = rc.IsPrimary;
                        cal.IsDefault = rc.IsPrimary;
                    }

                    var evPage = await syncPort.FetchEventsAsync(accessToken, cal.ExternalCalendarId, cal.SyncToken, cancellationToken);
                    if (evPage.SyncTokenExpired)
                    {
                        cal.SyncToken = null;
                        evPage = await syncPort.FetchEventsAsync(accessToken, cal.ExternalCalendarId, null, cancellationToken);
                    }

                    foreach (var re in evPage.Items)
                    {
                        if (re.IsCancelled)
                        {
                            if (await ApplyRemoteEventDeletionAsync(db, account, cal, activeTransferOperations, re, now, cancellationToken))
                                newlyFlaggedConflicts++;
                            eventsCount++;
                            continue;
                        }
                        var transferResult = await HandleTransferredEventPullAsync(db, account, cal, activeTransferOperations, re, now, cancellationToken);
                        if (transferResult.Handled)
                        {
                            if (transferResult.Conflict) newlyFlaggedConflicts++;
                            eventsCount++;
                            continue;
                        }
                        var conflict = await ReconcileRemoteEventAsync(db, cal, re, now, cancellationToken);
                        if (conflict) newlyFlaggedConflicts++;
                        eventsCount++;
                    }
                    cal.SyncToken = evPage.NextSyncToken ?? cal.SyncToken;
                }
            }

            if (isTasksEnabledForAccount)
            {
                var remoteLists = await syncPort.ListTaskListsAsync(accessToken, cancellationToken);
                foreach (var rl in remoteLists)
                {
                    var list = await db.TaskListSources.FirstOrDefaultAsync(
                        l => l.ConnectedAccountId == account.Id && l.ExternalTaskListId == rl.ExternalTaskListId,
                        cancellationToken);

                    if (list is null)
                    {
                        list = new TaskListSource
                        {
                            ConnectedAccountId = account.Id,
                            ExternalTaskListId = rl.ExternalTaskListId,
                            Name = rl.Name
                        };
                        db.TaskListSources.Add(list);
                        await db.SaveChangesAsync(cancellationToken);
                    }
                    else
                    {
                        list.Name = rl.Name;
                    }

                    var remoteTasks = await syncPort.FetchTasksAsync(accessToken, list.ExternalTaskListId, cancellationToken);
                    foreach (var rt in remoteTasks)
                    {
                        var transferResult = await HandleTransferredTaskPullAsync(db, account, list, activeTransferOperations, rt, now, cancellationToken);
                        if (transferResult.Handled)
                        {
                            if (transferResult.Conflict) newlyFlaggedConflicts++;
                            tasksCount++;
                            continue;
                        }
                        var conflict = await ReconcileRemoteTaskAsync(db, list, rt, now, cancellationToken);
                        if (conflict) newlyFlaggedConflicts++;
                        tasksCount++;
                    }

                    var remoteTaskIds = remoteTasks.Select(task => task.ExternalTaskId).ToHashSet(StringComparer.Ordinal);
                    var missingTasks = await db.TodoTasks
                        .Where(task => task.TaskListSourceId == list.Id && task.ExternalTaskId != null)
                        .ToListAsync(cancellationToken);
                    var missingTaskIds = missingTasks.Where(task => !remoteTaskIds.Contains(task.ExternalTaskId!))
                        .Select(task => task.Id).ToHashSet();
                    foreach (var transfer in activeTransferOperations.Where(operation =>
                                 operation.RecordKind == TransferRecordKind.Task && operation.SourceAccountId == account.Id && IsActiveTransfer(operation.State)))
                    {
                        var sourceSnapshot = TryDeserializeTransferSnapshot<TodoTask>(transfer.SnapshotJson);
                        if (sourceSnapshot?.TaskListSourceId == list.Id && !string.IsNullOrWhiteSpace(sourceSnapshot.ExternalTaskId) &&
                            !remoteTaskIds.Contains(sourceSnapshot.ExternalTaskId))
                            missingTaskIds.Add(transfer.RecordId);
                    }
                    foreach (var missingId in missingTaskIds)
                    {
                        var missing = missingTasks.FirstOrDefault(task => task.Id == missingId) ??
                            await db.TodoTasks.FirstOrDefaultAsync(task => task.Id == missingId, cancellationToken);
                        if (missing is null) continue;
                        if (await ApplyRemoteTaskDeletionAsync(db, account, list, activeTransferOperations, missing, now, cancellationToken))
                            newlyFlaggedConflicts++;
                    }
                }
            }

            await db.SaveChangesAsync(cancellationToken);

            if (privateVaultSync is not null && activeTransferOperations.Count == 0)
            {
                privateVaultResult = await privateVaultSync.SyncAsync(db, account, accessToken, allowUpload: false, cancellationToken);
                newlyFlaggedConflicts += privateVaultResult.Conflicts.Count;
            }
            else if (activeTransferOperations.Count > 0)
            {
                privateVaultResult = new GooglePrivateVaultSyncResult(0, 0, [], "Leitura do cofre privado pausada enquanto há transferência de dono pendente.");
            }

            await ApplyPendingDeletionMarkersAsync(db, account.Id, cancellationToken);

            // 2. GATE: Block push if ANY unresolved conflict exists on this account's enabled services
            var totalAccountConflicts = await CountAccountOpenConflictsAsync(
                db, account.Id, isContactsEnabledForAccount, isCalendarEnabledForAccount, isTasksEnabledForAccount, cancellationToken);
            var effectiveConflicts = Math.Max(newlyFlaggedConflicts, totalAccountConflicts);

            if (effectiveConflicts > 0)
            {
                account.Status = AccountStatus.Active;
                account.LastSyncAtUtc = now;
                account.LastError = null;
                account.LastSyncOutcome = SyncOutcomeKind.BlockedByConflict;
                account.LastSyncSummary =
                    $"Sincronização bloqueada: {effectiveConflicts} conflito(s) pendente(s) entre cofre local e nuvem Google.";
                await db.SaveChangesAsync(cancellationToken);

                return new AccountSyncReport(
                    account.Id, account.Email, 0, contactsCount, eventsCount, tasksCount, effectiveConflicts,
                    AccountStatus.Active, null, BlockedByConflicts: true,
                    PrivateVaultConflicts: privateVaultResult?.Conflicts.Count ?? 0,
                    PrivateVaultPendingUpload: privateVaultResult?.PendingUpload ?? 0,
                    PrivateVaultNotice: privateVaultResult?.Notice);
            }

            var pendingTransfers = activeTransferOperations.Count;
            if (pendingTransfers > 0)
            {
                account.Status = AccountStatus.Active;
                account.LastSyncAtUtc = now;
                account.LastSyncOutcome = SyncOutcomeKind.BlockedByConflict;
                account.LastError = null;
                account.LastSyncSummary = $"Entrada concluída; saída bloqueada por {pendingTransfers} transferência(s) de dono pendente(s). Resolva a transferência na Auditoria.";
                await db.SaveChangesAsync(cancellationToken);
                return new AccountSyncReport(account.Id, account.Email, 0, contactsCount, eventsCount, tasksCount, 0,
                    AccountStatus.Active, null, BlockedByConflicts: true,
                    PrivateVaultPendingUpload: privateVaultResult?.PendingUpload ?? 0,
                    PrivateVaultNotice: privateVaultResult?.Notice,
                    PendingTransfers: pendingTransfers);
            }

            if (pullOnly)
            {
                account.Status = AccountStatus.Active;
                account.LastSyncAtUtc = now;
                account.LastError = null;
                account.LastSyncOutcome = SyncOutcomeKind.Success;
                account.LastSyncSummary =
                    $"Verificação na nuvem concluída em {now.ToLocalTime():dd/MM/yyyy HH:mm} (sem conflitos).";
                await db.SaveChangesAsync(cancellationToken);

                return new AccountSyncReport(
                    account.Id, account.Email, 0, contactsCount, eventsCount, tasksCount, 0,
                    AccountStatus.Active, null,
                    PrivateVaultPendingUpload: privateVaultResult?.PendingUpload ?? 0,
                    PrivateVaultNotice: privateVaultResult?.Notice);
            }

            if (privateVaultSync is not null && activeTransferOperations.Count == 0)
            {
                privateVaultResult = await privateVaultSync.SyncAsync(db, account, accessToken, allowUpload: true, cancellationToken);
                if (privateVaultResult.HasConflicts)
                {
                    account.LastSyncAtUtc = now;
                    account.LastSyncOutcome = SyncOutcomeKind.BlockedByConflict;
                    account.LastSyncSummary = $"Sincronização bloqueada: {privateVaultResult.Conflicts.Count} conflito(s) no cofre Meridian privado.";
                    await db.SaveChangesAsync(cancellationToken);
                    return new AccountSyncReport(
                        account.Id, account.Email, 0, contactsCount, eventsCount, tasksCount, privateVaultResult.Conflicts.Count,
                        AccountStatus.Active, null, BlockedByConflicts: true,
                        PrivateVaultConflicts: privateVaultResult.Conflicts.Count,
                        PrivateVaultPendingUpload: privateVaultResult.PendingUpload,
                        PrivateVaultNotice: privateVaultResult.Notice);
                }
            }

            // 3. PUSH PENDING OUTBOX ITEMS
            var outboxItems = await db.SyncOutboxItems
                .Where(o => o.ConnectedAccountId == account.Id && o.Status == OutboxStatus.Pending)
                .ToListAsync(cancellationToken);

            foreach (var item in outboxItems.OrderBy(o => o.CreatedAtUtc))
            {
                if (!IsOperationAllowedForAccount(item.OperationKind, isContactsEnabledForAccount, isCalendarEnabledForAccount, isTasksEnabledForAccount))
                {
                    continue;
                }
                if (await HasActiveDeletionAsync(db, account.Id, item.EntityId, cancellationToken)) continue;

                try
                {
                    await ProcessOutboxItemAsync(db, account, accessToken, item, now, cancellationToken);
                    outboxCount++;
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
                {
                    throw;
                }
                catch (TimeoutException)
                {
                    item.Status = OutboxStatus.AmbiguousNeedsReview;
                    item.LastError = "Resposta de criação ou envio perdida. Revise antes de repetir.";
                    item.UpdatedAtUtc = now;
                }
                catch (Exception ex)
                {
                    item.AttemptCount++;
                    item.LastError = ex.Message;
                    item.UpdatedAtUtc = now;
                }
            }

            // 4. PUSH DIRECTLY MODIFIED / NEW LOCAL ITEMS (not already covered by Outbox)
            if (isContactsEnabledForAccount)
            {
                outboxCount += await PushPendingContactsDirectAsync(db, account, accessToken, false, now, cancellationToken);
            }

            if (isCalendarEnabledForAccount)
            {
                outboxCount += await PushPendingEventsDirectAsync(db, account, accessToken, pushUnlinkedLocals, now, cancellationToken);
            }

            if (isTasksEnabledForAccount)
            {
                outboxCount += await PushPendingTasksDirectAsync(db, account, accessToken, pushUnlinkedLocals, now, cancellationToken);
            }

            account.Status = AccountStatus.Active;
            account.LastSyncAtUtc = now;
            account.LastError = null;
            account.LastSyncOutcome = SyncOutcomeKind.Success;
            account.LastSyncSummary =
                $"Sucesso em {now.ToLocalTime():dd/MM/yyyy HH:mm} · {outboxCount} enviado(s), {contactsCount + eventsCount + tasksCount} verificado(s).";
            await db.SaveChangesAsync(cancellationToken);

            return new AccountSyncReport(
                account.Id, account.Email, outboxCount, contactsCount, eventsCount, tasksCount, 0,
                AccountStatus.Active, null,
                PrivateVaultPendingUpload: privateVaultResult?.PendingUpload ?? 0,
                PrivateVaultNotice: privateVaultResult?.Notice);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            account.Status = AccountStatus.Revoked;
            account.LastError = "Credencial revogada ou expirada. Reautorize a conta.";
            account.LastSyncOutcome = SyncOutcomeKind.Failed;
            account.LastSyncSummary = account.LastError;
            await db.SaveChangesAsync(cancellationToken);
            return new AccountSyncReport(
                account.Id, account.Email, outboxCount, contactsCount, eventsCount, tasksCount, newlyFlaggedConflicts,
                AccountStatus.Revoked, account.LastError);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == (HttpStatusCode)429)
        {
            account.Status = AccountStatus.RateLimited;
            account.LastError = "Limite de requisições da API Google atingido para esta conta.";
            account.LastSyncOutcome = SyncOutcomeKind.Failed;
            account.LastSyncSummary = account.LastError;
            await db.SaveChangesAsync(cancellationToken);
            return new AccountSyncReport(
                account.Id, account.Email, outboxCount, contactsCount, eventsCount, tasksCount, newlyFlaggedConflicts,
                AccountStatus.RateLimited, account.LastError);
        }
        catch (Exception ex)
        {
            account.LastError = ex.Message;
            account.LastSyncOutcome = SyncOutcomeKind.Failed;
            account.LastSyncSummary = $"Falha: {ex.Message}";
            await db.SaveChangesAsync(cancellationToken);
            return new AccountSyncReport(
                account.Id, account.Email, outboxCount, contactsCount, eventsCount, tasksCount, newlyFlaggedConflicts,
                account.Status, ex.Message);
        }
    }

    public async Task<AccountSyncReport> SyncContactsForAccountAsync(
        Guid accountId,
        IReadOnlyCollection<Guid>? specificPersonIds = null,
        bool pushPending = true,
        bool pullFromGoogle = true,
        CancellationToken cancellationToken = default)
    {
        await using var accountOperation = await _operationCoordinator
            .AcquireAsync([accountId], cancellationToken);
        var now = timeProvider.GetUtcNow();
        using var db = vaultSession.CreateDbContext();
        var account = await db.ConnectedAccounts.FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken);
        if (account is null)
        {
            return new AccountSyncReport(accountId, "", 0, 0, 0, 0, 0, AccountStatus.Revoked, "Conta não encontrada.");
        }
        if (!account.EnableContactsSync)
        {
            return new AccountSyncReport(account.Id, account.Email, 0, 0, 0, 0, 0, account.Status,
                "A sincronização de contatos está desabilitada para esta conta.");
        }

        var pushed = 0;
        var pulled = 0;
        var conflicts = 0;
        var accIdStr = account.Id.ToString();

        try
        {
            var accessToken = await EnsureValidAccessTokenAsync(account, cancellationToken);

            // Always pull before push when pullFromGoogle is enabled, or check open conflicts
            if (pullFromGoogle && HasScopeOrEmpty(account.GrantedScopes, "contacts"))
            {
                var peopleRes = await syncPort.FetchContactsAsync(accessToken, account.PeopleSyncToken, cancellationToken);
                if (peopleRes.SyncTokenExpired)
                {
                    account.PeopleSyncToken = null;
                    peopleRes = await syncPort.FetchContactsAsync(accessToken, null, cancellationToken);
                }

                foreach (var remote in peopleRes.Items)
                {
                    if (remote.IsDeleted)
                    {
                        if (await ApplyRemoteContactDeletionAsync(db, account, [], remote, now, cancellationToken)) conflicts++;
                        pulled++;
                        continue;
                    }
                    var conflict = await ReconcileRemoteContactAsync(db, account, remote, now, cancellationToken);
                    if (conflict) conflicts++;
                    pulled++;
                }

                account.PeopleSyncToken = peopleRes.NextSyncToken ?? account.PeopleSyncToken;
                await db.SaveChangesAsync(cancellationToken);
            }

            await ApplyPendingDeletionMarkersAsync(db, account.Id, cancellationToken);
            var deletionPersonIds = await db.GoogleRecordDeletionOperations.AsNoTracking()
                .Where(item => item.ConnectedAccountId == account.Id && item.RecordKind == TransferRecordKind.Contact &&
                               item.State != GoogleRecordDeletionState.Completed && item.State != GoogleRecordDeletionState.Cancelled)
                .Select(item => item.RecordId)
                .ToListAsync(cancellationToken);
            var openContactConflictIds = await db.PersonProvenances.AsNoTracking()
                .Where(p => p.SourceKind == ContactSourceKind.GooglePeople &&
                            p.ExternalAccountId == accIdStr &&
                            p.SyncState == SyncState.NeedsAttention &&
                            (specificPersonIds == null || specificPersonIds.Contains(p.PersonId)))
                .Select(p => p.PersonId)
                .ToListAsync(cancellationToken);
            var openContactConflicts = openContactConflictIds.Count(id => !deletionPersonIds.Contains(id));

            if (openContactConflicts > 0 && pushPending)
            {
                account.LastSyncAtUtc = now;
                account.LastSyncOutcome = SyncOutcomeKind.BlockedByConflict;
                account.LastSyncSummary = $"Envio bloqueado: {openContactConflicts} contato(s) em conflito.";
                await db.SaveChangesAsync(cancellationToken);
                return new AccountSyncReport(
                    account.Id, account.Email, 0, pulled, 0, 0, Math.Max(conflicts, openContactConflicts),
                    AccountStatus.Active, null, BlockedByConflicts: true);
            }

            if (pushPending)
            {
                var allPeople = await db.People
                    .Include(p => p.Phones)
                    .Include(p => p.Emails)
                    .Include(p => p.Addresses)
                    .Include(p => p.Provenances)
                    .ToListAsync(cancellationToken);

                var ownedPeople = allPeople.Where(person => person.OwnerAccountId == account.Id);
                var targets = specificPersonIds is { Count: > 0 }
                    ? ownedPeople.Where(p => specificPersonIds.Contains(p.Id) && !deletionPersonIds.Contains(p.Id)).ToList()
                    : ownedPeople.Where(p =>
                    {
                        if (p.ExcludeFromGoogleSync || deletionPersonIds.Contains(p.Id)) return false;
                        var prov = p.Provenances.FirstOrDefault(pr =>
                            pr.SourceKind == ContactSourceKind.GooglePeople &&
                            pr.ExternalAccountId == accIdStr);
                        return prov is null || prov.SyncState == SyncState.Pending;
                    }).ToList();

                foreach (var person in targets)
                {
                    var prov = person.Provenances.FirstOrDefault(p =>
                        p.SourceKind == ContactSourceKind.GooglePeople &&
                        p.ExternalAccountId == accIdStr);

                    if (prov?.SyncState == SyncState.NeedsAttention)
                    {
                        conflicts++;
                        continue;
                    }

                    await using var recordMutation = await _recordMutationCoordinator.AcquireAsync(TransferRecordKind.Contact, person.Id, cancellationToken);
                    await PushSinglePersonAsync(db, account, accessToken, person, prov, now, cancellationToken);
                    pushed++;
                }

                await db.SaveChangesAsync(cancellationToken);
            }

            account.Status = AccountStatus.Active;
            account.LastSyncAtUtc = now;
            account.LastError = null;
            account.LastSyncOutcome = conflicts > 0 ? SyncOutcomeKind.BlockedByConflict : SyncOutcomeKind.Success;
            account.LastSyncSummary = conflicts > 0
                ? $"Concluído com {conflicts} conflito(s) pendente(s)."
                : $"Contatos sincronizados em {now.ToLocalTime():dd/MM/yyyy HH:mm} ({pushed} enviado(s), {pulled} recebido(s)).";
            await db.SaveChangesAsync(cancellationToken);

            return new AccountSyncReport(
                account.Id, account.Email, pushed, pulled, 0, 0, conflicts,
                AccountStatus.Active, null, BlockedByConflicts: conflicts > 0);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            account.Status = AccountStatus.Revoked;
            account.LastError = "Credencial revogada ou expirada. Reautorize a conta.";
            account.LastSyncOutcome = SyncOutcomeKind.Failed;
            account.LastSyncSummary = account.LastError;
            await db.SaveChangesAsync(cancellationToken);
            return new AccountSyncReport(account.Id, account.Email, pushed, pulled, 0, 0, conflicts, AccountStatus.Revoked, account.LastError);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == (HttpStatusCode)429)
        {
            account.Status = AccountStatus.RateLimited;
            account.LastError = "Limite de requisições da API Google atingido para esta conta.";
            account.LastSyncOutcome = SyncOutcomeKind.Failed;
            account.LastSyncSummary = account.LastError;
            await db.SaveChangesAsync(cancellationToken);
            return new AccountSyncReport(account.Id, account.Email, pushed, pulled, 0, 0, conflicts, AccountStatus.RateLimited, account.LastError);
        }
        catch (Exception ex)
        {
            account.LastError = ex.Message;
            account.LastSyncOutcome = SyncOutcomeKind.Failed;
            account.LastSyncSummary = $"Falha: {ex.Message}";
            await db.SaveChangesAsync(cancellationToken);
            return new AccountSyncReport(account.Id, account.Email, pushed, pulled, 0, 0, conflicts, account.Status, ex.Message);
        }
    }

    // =========================================================================
    // AUDITORIA 3-WAY (BASE vs LOCAL vs NUVEM) & RESOLUÇÃO DE CONFLITOS
    // =========================================================================

    public Task<SyncAuditOverview> BuildAuditOverviewAsync(CancellationToken cancellationToken = default) =>
        BuildAuditOverviewCoreAsync(null, cancellationToken);

    public Task<SyncAuditOverview> BuildAuditOverviewAsync(Guid accountId, CancellationToken cancellationToken = default) =>
        BuildAuditOverviewCoreAsync(accountId, cancellationToken);

    private async Task<SyncAuditOverview> BuildAuditOverviewCoreAsync(Guid? accountId, CancellationToken cancellationToken)
    {
        using var db = vaultSession.CreateDbContext();
        var accounts = await db.ConnectedAccounts
            .AsNoTracking()
            .Where(a => a.Provider == AccountProviderKind.Google)
            .Where(a => !accountId.HasValue || a.Id == accountId.Value)
            .OrderBy(a => a.Email)
            .ToListAsync(cancellationToken);

        var accountsById = accounts.ToDictionary(a => a.Id);
        var deletionOperations = await db.GoogleRecordDeletionOperations.AsNoTracking()
            .Where(item => accountsById.Keys.Contains(item.ConnectedAccountId) &&
                           item.State != GoogleRecordDeletionState.Completed && item.State != GoogleRecordDeletionState.Cancelled)
            .ToListAsync(cancellationToken);
        deletionOperations = deletionOperations.OrderBy(item => item.UpdatedAtUtc).ToList();
        var deletingContactIds = deletionOperations.Where(item => item.RecordKind == TransferRecordKind.Contact).Select(item => item.RecordId).ToHashSet();
        var deletingEventIds = deletionOperations.Where(item => item.RecordKind == TransferRecordKind.Event).Select(item => item.RecordId).ToHashSet();
        var deletingTaskIds = deletionOperations.Where(item => item.RecordKind == TransferRecordKind.Task).Select(item => item.RecordId).ToHashSet();
        var contactsAccounts = accounts.Where(a => a.EnableContactsSync && HasScopeOrEmpty(a.GrantedScopes, "contacts")).ToList();

        var calendarAccounts = accounts.Where(a => a.EnableCalendarSync && HasScopeOrEmpty(a.GrantedScopes, "calendar")).ToList();
        var taskAccounts = accounts.Where(a => a.EnableTasksSync && HasScopeOrEmpty(a.GrantedScopes, "tasks")).ToList();

        var entries = new List<SyncAuditEntry>();

        // --- 1. CONTATOS ---
        int contactCreates = 0, contactUpdates = 0, contactDeletes = 0, contactConflicts = 0, contactSynced = 0;
        foreach (var contactsAccount in contactsAccounts)
        {
            var accIdStr = contactsAccount.Id.ToString();
            var people = await db.People
                .Include(p => p.Phones)
                .Include(p => p.Emails)
                .Include(p => p.Addresses)
                .Include(p => p.Provenances)
                .AsNoTracking()
                .Where(p => p.OwnerAccountId == contactsAccount.Id)
                .OrderBy(p => p.FullName)
                .ToListAsync(cancellationToken);
            people = people.Where(person => !deletingContactIds.Contains(person.Id)).ToList();

            foreach (var p in people)
            {
                var prov = p.Provenances.FirstOrDefault(pr =>
                    pr.SourceKind == ContactSourceKind.GooglePeople &&
                    pr.ExternalAccountId == accIdStr);

                if (prov is null)
                {
                    if (p.ExcludeFromGoogleSync) continue;

                    var localSnap = ContactAuditSnapshot.FromPerson(p);
                    var diffs = ContactAuditSnapshot.ComputeDiffs(null, localSnap, null);
                    contactCreates++;
                    entries.Add(new SyncAuditEntry(
                        p.Id,
                        contactsAccount.Id,
                        contactsAccount.Email,
                        SyncAuditDomainKind.Contact,
                        "Contatos",
                        p.FullName,
                        $"Novo contato local · {diffs.Count} campo(s) preenchido(s)",
                        SyncAuditItemState.PendingCreate,
                        "Novo local (Subir)",
                        $"Criado localmente e ainda inexistente no Google Contatos ({contactsAccount.Email}).",
                        p.UpdatedAtUtc,
                        null,
                        diffs,
                        CanRevertToGoogleBase: false,
                        CanKeepLocalOnly: true));
                }
                else if (prov.SyncState == SyncState.NeedsAttention)
                {
                    var baseSnap = ContactAuditSnapshot.TryDeserialize(prov.BaseSnapshotJson);
                    var localSnap = ContactAuditSnapshot.FromPerson(p);
                    var remoteSnap = ContactAuditSnapshot.TryDeserialize(prov.RemoteConflictSnapshotJson);
                    var diffs = ContactAuditSnapshot.ComputeDiffs(baseSnap, localSnap, remoteSnap);
                    var conflictFields = diffs.Where(d => d.IsConflictingPoint).Select(d => d.FieldName).ToList();
                    var subtitle = conflictFields.Count > 0
                        ? $"Conflito em: {string.Join(", ", conflictFields)}"
                        : prov.ConflictSummary ?? "Alterado localmente e na nuvem Google.";

                    contactConflicts++;
                    entries.Add(new SyncAuditEntry(
                        p.Id,
                        contactsAccount.Id,
                        contactsAccount.Email,
                        SyncAuditDomainKind.Contact,
                        "Contatos",
                        p.FullName,
                        subtitle,
                        SyncAuditItemState.Conflict,
                        "Conflito bloqueante",
                        "Este contato foi alterado localmente sem antes baixar uma nova versão modificada na nuvem Google. Escolha abaixo qual versão prevalece ou mescle os dados.",
                        p.UpdatedAtUtc,
                        prov.LastSyncedAtUtc,
                        diffs,
                        CanRevertToGoogleBase: false,
                        CanKeepLocalOnly: false));
                }
                else if (prov.SyncState == SyncState.Pending)
                {
                    var baseSnap = ContactAuditSnapshot.TryDeserialize(prov.BaseSnapshotJson);
                    var localSnap = ContactAuditSnapshot.FromPerson(p);
                    var diffs = ContactAuditSnapshot.ComputeDiffs(baseSnap, localSnap, null);
                    var changedNames = diffs.Select(d => d.FieldName).ToList();
                    var subtitle = changedNames.Count > 0
                        ? $"Alterado: {string.Join(", ", changedNames)}"
                        : "Marcado para atualização no Google";

                    contactUpdates++;
                    entries.Add(new SyncAuditEntry(
                        p.Id,
                        contactsAccount.Id,
                        contactsAccount.Email,
                        SyncAuditDomainKind.Contact,
                        "Contatos",
                        p.FullName,
                        subtitle,
                        SyncAuditItemState.PendingUpdate,
                        "Alterado local (Subir)",
                        baseSnap is not null
                            ? $"Comparação entre o dado original vindo do Google ({contactsAccount.Email}) e a sua edição local pendente de envio."
                            : $"Registro vinculado a {contactsAccount.Email} modificado localmente e pronto para atualização.",
                        p.UpdatedAtUtc,
                        prov.LastSyncedAtUtc,
                        diffs,
                        CanRevertToGoogleBase: baseSnap is not null,
                        CanKeepLocalOnly: false));
                }
                else
                {
                    contactSynced++;
                    entries.Add(new SyncAuditEntry(
                        p.Id,
                        contactsAccount.Id,
                        contactsAccount.Email,
                        SyncAuditDomainKind.Contact,
                        "Contatos",
                        p.FullName,
                        $"Em dia · último sync {prov.LastSyncedAtUtc.ToLocalTime():dd/MM/yyyy HH:mm}",
                        SyncAuditItemState.Synced,
                        "Sincronizado",
                        $"Contato idêntico à última revisão sincronizada com {contactsAccount.Email}.",
                        p.UpdatedAtUtc,
                        prov.LastSyncedAtUtc,
                        [],
                        CanRevertToGoogleBase: false,
                        CanKeepLocalOnly: false));
                }
            }
        }

        // --- 2. AGENDA (EVENTOS) ---
        int eventCreates = 0, eventUpdates = 0, eventDeletes = 0, eventConflicts = 0, eventSynced = 0;
        if (calendarAccounts.Count > 0)
        {
            var calAccountIds = calendarAccounts.Select(a => a.Id).ToHashSet();
            var calendars = await db.CalendarSources.AsNoTracking()
                .Where(c => c.ConnectedAccountId.HasValue && calAccountIds.Contains(c.ConnectedAccountId.Value))
                .ToListAsync(cancellationToken);
            var calById = calendars.ToDictionary(c => c.Id);
            var events = (await db.ScheduleEvents.AsNoTracking()
                .Where(e => !e.IsCancelled && e.OwnerAccountId.HasValue && calAccountIds.Contains(e.OwnerAccountId.Value))
                .ToListAsync(cancellationToken))
                .Where(ev => !deletingEventIds.Contains(ev.Id))
                .OrderBy(e => e.StartAtUtc)
                .ToList();

            foreach (var ev in events)
            {
                if (ev.OwnerAccountId is not Guid eventOwnerId) continue;
                ConnectedAccount? ownerAcc = null;
                accountsById.TryGetValue(eventOwnerId, out ownerAcc);
                if (ev.CalendarSourceId.HasValue && calById.TryGetValue(ev.CalendarSourceId.Value, out var calSrc))
                {
                    if (calSrc.IsReadOnly || calSrc.ConnectedAccountId != eventOwnerId) continue;
                }
                else continue;

                if (ownerAcc is null) continue;

                if (string.IsNullOrWhiteSpace(ev.ExternalEventId))
                {
                    var localSnap = EventAuditSnapshot.FromEntity(ev);
                    var diffs = EventAuditSnapshot.ComputeDiffs(null, localSnap, null);
                    eventCreates++;
                    entries.Add(new SyncAuditEntry(
                        ev.Id,
                        ownerAcc.Id,
                        ownerAcc.Email,
                        SyncAuditDomainKind.Event,
                        "Agenda",
                        ev.Title,
                        $"Novo compromisso local · {localSnap.FormatScheduleWindow()}",
                        SyncAuditItemState.PendingCreate,
                        "Novo local (Subir)",
                        $"Compromisso criado offline e pronto para envio à agenda de {ownerAcc.Email}.",
                        ev.UpdatedAtUtc,
                        null,
                        diffs,
                        CanRevertToGoogleBase: false,
                        CanKeepLocalOnly: false));
                }
                else if (ev.SyncState == SyncState.NeedsAttention)
                {
                    var baseSnap = EventAuditSnapshot.TryDeserialize(ev.BaseSnapshotJson);
                    var localSnap = EventAuditSnapshot.FromEntity(ev);
                    var remoteSnap = EventAuditSnapshot.TryDeserialize(ev.RemoteConflictSnapshotJson);
                    var diffs = EventAuditSnapshot.ComputeDiffs(baseSnap, localSnap, remoteSnap);
                    var conflictFields = diffs.Where(d => d.IsConflictingPoint).Select(d => d.FieldName).ToList();
                    eventConflicts++;
                    entries.Add(new SyncAuditEntry(
                        ev.Id,
                        ownerAcc.Id,
                        ownerAcc.Email,
                        SyncAuditDomainKind.Event,
                        "Agenda",
                        ev.Title,
                        conflictFields.Count > 0 ? $"Conflito em: {string.Join(", ", conflictFields)}" : (ev.ConflictSummary ?? "Conflito na Agenda"),
                        SyncAuditItemState.Conflict,
                        "Conflito bloqueante",
                        "Compromisso editado localmente enquanto outra alteração ocorreu no Google Calendar.",
                        ev.UpdatedAtUtc,
                        null,
                        diffs,
                        CanRevertToGoogleBase: false,
                        CanKeepLocalOnly: false));
                }
                else if (ev.SyncState == SyncState.Pending)
                {
                    var baseSnap = EventAuditSnapshot.TryDeserialize(ev.BaseSnapshotJson);
                    var localSnap = EventAuditSnapshot.FromEntity(ev);
                    var diffs = EventAuditSnapshot.ComputeDiffs(baseSnap, localSnap, null);
                    var changed = diffs.Select(d => d.FieldName).ToList();
                    eventUpdates++;
                    entries.Add(new SyncAuditEntry(
                        ev.Id,
                        ownerAcc.Id,
                        ownerAcc.Email,
                        SyncAuditDomainKind.Event,
                        "Agenda",
                        ev.Title,
                        changed.Count > 0 ? $"Alterado: {string.Join(", ", changed)}" : "Alterado localmente",
                        SyncAuditItemState.PendingUpdate,
                        "Alterado local (Subir)",
                        $"Compromisso modificado localmente perante o Google Calendar ({ownerAcc.Email}).",
                        ev.UpdatedAtUtc,
                        null,
                        diffs,
                        CanRevertToGoogleBase: baseSnap is not null,
                        CanKeepLocalOnly: false));
                }
                else
                {
                    eventSynced++;
                    entries.Add(new SyncAuditEntry(
                        ev.Id,
                        ownerAcc.Id,
                        ownerAcc.Email,
                        SyncAuditDomainKind.Event,
                        "Agenda",
                        ev.Title,
                        $"Em dia · {EventAuditSnapshot.FromEntity(ev).FormatScheduleWindow()}",
                        SyncAuditItemState.Synced,
                        "Sincronizado",
                        $"Sincronizado com Google Calendar ({ownerAcc.Email}).",
                        ev.UpdatedAtUtc,
                        null,
                        [],
                        CanRevertToGoogleBase: false,
                        CanKeepLocalOnly: false));
                }
            }

            var pendingEventDeletes = await db.SyncOutboxItems.AsNoTracking()
                .Where(o => calAccountIds.Contains(o.ConnectedAccountId) &&
                            o.OperationKind == OutboxOperationKind.DeleteEvent &&
                            o.Status == OutboxStatus.Pending)
                .ToListAsync(cancellationToken);

            foreach (var del in pendingEventDeletes)
            {
                if (!accountsById.TryGetValue(del.ConnectedAccountId, out var acc)) continue;
                eventDeletes++;
                var label = TryExtractTitleFromDeleteJson(del.PayloadJson) ?? "Compromisso excluído localmente";
                entries.Add(new SyncAuditEntry(
                    del.Id,
                    acc.Id,
                    acc.Email,
                    SyncAuditDomainKind.Event,
                    "Agenda",
                    label,
                    "Remoção pendente no Google Calendar",
                    SyncAuditItemState.PendingDelete,
                    "Exclusão pendente",
                    $"Excluído no cofre local; será removido do Google Calendar ({acc.Email}) ao sincronizar.",
                    del.UpdatedAtUtc,
                    null,
                    [new SyncFieldDiff("Registro", "Existente no Google", "Excluído localmente", null, true, false, false)],
                    CanRevertToGoogleBase: false,
                    CanKeepLocalOnly: false));
            }
        }

        // --- 3. TAREFAS ---
        int taskCreates = 0, taskUpdates = 0, taskDeletes = 0, taskConflicts = 0, taskSynced = 0;
        if (taskAccounts.Count > 0)
        {
            var taskAccountIds = taskAccounts.Select(a => a.Id).ToHashSet();
            var lists = await db.TaskListSources.AsNoTracking()
                .Where(l => l.ConnectedAccountId.HasValue && taskAccountIds.Contains(l.ConnectedAccountId.Value))
                .ToListAsync(cancellationToken);
            var listById = lists.ToDictionary(l => l.Id);
            var tasks = await db.TodoTasks.AsNoTracking()
                .Where(t => t.OwnerAccountId.HasValue && taskAccountIds.Contains(t.OwnerAccountId.Value))
                .OrderBy(t => t.IsCompleted)
                .ThenBy(t => t.Title)
                .ToListAsync(cancellationToken);
            var visibleTasks = tasks.Where(task => !deletingTaskIds.Contains(task.Id)).ToList();

            foreach (var task in visibleTasks)
            {
                if (task.OwnerAccountId is not Guid taskOwnerId) continue;
                ConnectedAccount? ownerAcc = null;
                accountsById.TryGetValue(taskOwnerId, out ownerAcc);
                if (task.TaskListSourceId.HasValue && listById.TryGetValue(task.TaskListSourceId.Value, out var tList))
                {
                    if (tList.ConnectedAccountId != taskOwnerId) continue;
                }
                else continue;

                if (ownerAcc is null) continue;

                if (string.IsNullOrWhiteSpace(task.ExternalTaskId))
                {
                    var localSnap = TaskAuditSnapshot.FromEntity(task);
                    var diffs = TaskAuditSnapshot.ComputeDiffs(null, localSnap, null);
                    taskCreates++;
                    entries.Add(new SyncAuditEntry(
                        task.Id,
                        ownerAcc.Id,
                        ownerAcc.Email,
                        SyncAuditDomainKind.Task,
                        "Tarefas",
                        task.Title,
                        $"Nova tarefa local · Lista '{task.ListName}'",
                        SyncAuditItemState.PendingCreate,
                        "Novo local (Subir)",
                        $"Tarefa criada localmente e pronta para envio ao Google Tasks ({ownerAcc.Email}).",
                        task.UpdatedAtUtc,
                        null,
                        diffs,
                        CanRevertToGoogleBase: false,
                        CanKeepLocalOnly: false));
                }
                else if (task.SyncState == SyncState.NeedsAttention)
                {
                    var baseSnap = TaskAuditSnapshot.TryDeserialize(task.BaseSnapshotJson);
                    var localSnap = TaskAuditSnapshot.FromEntity(task);
                    var remoteSnap = TaskAuditSnapshot.TryDeserialize(task.RemoteConflictSnapshotJson);
                    var diffs = TaskAuditSnapshot.ComputeDiffs(baseSnap, localSnap, remoteSnap);
                    var conflictFields = diffs.Where(d => d.IsConflictingPoint).Select(d => d.FieldName).ToList();
                    taskConflicts++;
                    entries.Add(new SyncAuditEntry(
                        task.Id,
                        ownerAcc.Id,
                        ownerAcc.Email,
                        SyncAuditDomainKind.Task,
                        "Tarefas",
                        task.Title,
                        conflictFields.Count > 0 ? $"Conflito em: {string.Join(", ", conflictFields)}" : (task.ConflictSummary ?? "Conflito em Tarefa"),
                        SyncAuditItemState.Conflict,
                        "Conflito bloqueante",
                        "Tarefa alterada localmente e também modificada no Google Tasks antes da sincronização.",
                        task.UpdatedAtUtc,
                        null,
                        diffs,
                        CanRevertToGoogleBase: false,
                        CanKeepLocalOnly: false));
                }
                else if (task.SyncState == SyncState.Pending)
                {
                    var baseSnap = TaskAuditSnapshot.TryDeserialize(task.BaseSnapshotJson);
                    var localSnap = TaskAuditSnapshot.FromEntity(task);
                    var diffs = TaskAuditSnapshot.ComputeDiffs(baseSnap, localSnap, null);
                    var changed = diffs.Select(d => d.FieldName).ToList();
                    taskUpdates++;
                    entries.Add(new SyncAuditEntry(
                        task.Id,
                        ownerAcc.Id,
                        ownerAcc.Email,
                        SyncAuditDomainKind.Task,
                        "Tarefas",
                        task.Title,
                        changed.Count > 0 ? $"Alterado: {string.Join(", ", changed)}" : "Alterada localmente",
                        SyncAuditItemState.PendingUpdate,
                        "Alterado local (Subir)",
                        $"Tarefa modificada localmente perante o Google Tasks ({ownerAcc.Email}).",
                        task.UpdatedAtUtc,
                        null,
                        diffs,
                        CanRevertToGoogleBase: baseSnap is not null,
                        CanKeepLocalOnly: false));
                }
                else
                {
                    taskSynced++;
                    entries.Add(new SyncAuditEntry(
                        task.Id,
                        ownerAcc.Id,
                        ownerAcc.Email,
                        SyncAuditDomainKind.Task,
                        "Tarefas",
                        task.Title,
                        $"Em dia · {(task.IsCompleted ? "Concluída" : "Pendente")}",
                        SyncAuditItemState.Synced,
                        "Sincronizado",
                        $"Sincronizada com Google Tasks ({ownerAcc.Email}).",
                        task.UpdatedAtUtc,
                        null,
                        [],
                        CanRevertToGoogleBase: false,
                        CanKeepLocalOnly: false));
                }
            }

            var pendingTaskDeletes = await db.SyncOutboxItems.AsNoTracking()
                .Where(o => taskAccountIds.Contains(o.ConnectedAccountId) &&
                            o.OperationKind == OutboxOperationKind.DeleteTask &&
                            o.Status == OutboxStatus.Pending)
                .ToListAsync(cancellationToken);

            foreach (var del in pendingTaskDeletes)
            {
                if (!accountsById.TryGetValue(del.ConnectedAccountId, out var acc)) continue;
                taskDeletes++;
                var label = TryExtractTitleFromDeleteJson(del.PayloadJson) ?? "Tarefa excluída localmente";
                entries.Add(new SyncAuditEntry(
                    del.Id,
                    acc.Id,
                    acc.Email,
                    SyncAuditDomainKind.Task,
                    "Tarefas",
                    label,
                    "Remoção pendente no Google Tasks",
                    SyncAuditItemState.PendingDelete,
                    "Exclusão pendente",
                    $"Excluída no cofre local; será removida do Google Tasks ({acc.Email}) ao sincronizar.",
                    del.UpdatedAtUtc,
                    null,
                    [new SyncFieldDiff("Registro", "Existente no Google", "Excluído localmente", null, true, false, false)],
                    CanRevertToGoogleBase: false,
                    CanKeepLocalOnly: false));
            }
        }

        foreach (var deletion in deletionOperations)
        {
            if (!accountsById.TryGetValue(deletion.ConnectedAccountId, out var ownerAccount)) continue;
            var title = GetDeletionOperationTitle(deletion);
            var isConflict = deletion.State is GoogleRecordDeletionState.NeedsRestoreConfirmation or GoogleRecordDeletionState.BlockedByTransfer;
            var entryState = isConflict ? SyncAuditItemState.Conflict : SyncAuditItemState.PendingDelete;
            var domain = deletion.RecordKind switch
            {
                TransferRecordKind.Contact => SyncAuditDomainKind.Contact,
                TransferRecordKind.Event => SyncAuditDomainKind.Event,
                _ => SyncAuditDomainKind.Task
            };
            var diffs = string.IsNullOrWhiteSpace(deletion.ExpectedRemoteSnapshotJson)
                ? []
                : ComputeDeletionDifferences(deletion, deletion.LocalSnapshotJson, deletion.ExpectedRemoteSnapshotJson);
            var reason = deletion.LastError ?? (deletion.State switch
            {
                GoogleRecordDeletionState.NeedsRestoreConfirmation => "A versão local diverge do Google. Confira os campos, aceite restaurar a versão da nuvem e depois confirme a exclusão.",
                GoogleRecordDeletionState.NeedsFinalConfirmation => "A versão local foi conferida. Confirme a exclusão no Google para concluir.",
                GoogleRecordDeletionState.RemoteResultUnknown => "O resultado remoto ainda precisa ser consultado antes de qualquer nova tentativa.",
                _ => "A exclusão está pendente. Consulte a versão atual do Google pela Auditoria para continuar."
            });
            entries.Add(new SyncAuditEntry(
                deletion.RecordId, ownerAccount.Id, ownerAccount.Email, domain,
                domain switch { SyncAuditDomainKind.Contact => "Contatos", SyncAuditDomainKind.Event => "Agenda", _ => "Tarefas" },
                title, "Exclusão Google precisa de revisão", entryState,
                isConflict ? "Revisar antes de excluir" : "Exclusão pendente", reason,
                deletion.UpdatedAtUtc, null, diffs, false, false, deletion.Id,
                deletion.State != GoogleRecordDeletionState.RemoteResultUnknown));
            switch (domain)
            {
                case SyncAuditDomainKind.Contact:
                    contactDeletes++;
                    if (isConflict) contactConflicts++;
                    break;
                case SyncAuditDomainKind.Event:
                    eventDeletes++;
                    if (isConflict) eventConflicts++;
                    break;
                case SyncAuditDomainKind.Task:
                    taskDeletes++;
                    if (isConflict) taskConflicts++;
                    break;
            }
        }

        var moduleRows = new List<SyncModulePublicSummary>
        {
            new(
                SyncAuditDomainKind.Contact,
                "Contatos",
                contactsAccounts.Count > 0 ? string.Join(", ", contactsAccounts.Select(a => a.Email)) : "Desativado",
                contactCreates,
                contactUpdates,
                contactDeletes,
                contactCreates + contactUpdates + contactDeletes,
                contactConflicts,
                contactSynced,
                contactsAccounts.Count > 0),
            new(
                SyncAuditDomainKind.Event,
                "Agenda",
                calendarAccounts.Count > 0 ? string.Join(", ", calendarAccounts.Select(a => a.Email)) : "Desativado",
                eventCreates,
                eventUpdates,
                eventDeletes,
                eventCreates + eventUpdates + eventDeletes,
                eventConflicts,
                eventSynced,
                calendarAccounts.Count > 0),
            new(
                SyncAuditDomainKind.Task,
                "Tarefas",
                taskAccounts.Count > 0 ? string.Join(", ", taskAccounts.Select(a => a.Email)) : "Desativado",
                taskCreates,
                taskUpdates,
                taskDeletes,
                taskCreates + taskUpdates + taskDeletes,
                taskConflicts,
                taskSynced,
                taskAccounts.Count > 0)
        };

        var totalReady = moduleRows.Sum(r => r.TotalReadyToPush);
        var totalConflicts = moduleRows.Sum(r => r.ConflictCount);
        var totalSynced = moduleRows.Sum(r => r.SyncedCount);

        var latestSync = accounts
            .Where(a => a.LastSyncAtUtc.HasValue)
            .OrderByDescending(a => a.LastSyncAtUtc)
            .FirstOrDefault();

        var lastSyncSummary = accounts.Count == 0
            ? "Nenhuma conta Google conectada (modo 100% offline)."
            : latestSync is not null
                ? $"Última operação: {latestSync.LastSyncAtUtc!.Value.ToLocalTime():dd/MM/yyyy HH:mm} ({latestSync.Email})"
                : "Contas conectadas · aguardando primeira sincronização manual.";

        var orderedEntries = entries
            .OrderBy(e => e.State switch
            {
                SyncAuditItemState.Conflict => 0,
                SyncAuditItemState.PendingUpdate => 1,
                SyncAuditItemState.PendingCreate => 2,
                SyncAuditItemState.PendingDelete => 3,
                _ => 4
            })
            .ThenBy(e => e.Domain)
            .ThenBy(e => e.Title)
            .ToList();

        return new SyncAuditOverview(
            totalReady,
            totalConflicts,
            totalSynced,
            accounts.Count > 0,
            IsSyncBlocked: totalConflicts > 0,
            BlockReason: totalConflicts > 0
                ? $"A sincronização com o Google está bloqueada por {totalConflicts} conflito(s) pendente(s). Resolva cada conflito abaixo para liberar o envio."
                : null,
            lastSyncSummary,
            moduleRows,
            orderedEntries);
    }

    public async Task<Result> ResolveConflictKeepLocalAsync(
        SyncAuditDomainKind domain,
        Guid entityId,
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        await using var accountOperation = await _operationCoordinator
            .AcquireAsync([accountId], cancellationToken);
        await using var recordMutation = await _recordMutationCoordinator
            .AcquireAsync(ToTransferKind(domain), entityId, cancellationToken);
        var now = timeProvider.GetUtcNow();
        using var db = vaultSession.CreateDbContext();

        switch (domain)
        {
            case SyncAuditDomainKind.Contact:
            {
                var accIdStr = accountId.ToString();
                var prov = await db.PersonProvenances.FirstOrDefaultAsync(
                    p => p.PersonId == entityId && p.SourceKind == ContactSourceKind.GooglePeople && p.ExternalAccountId == accIdStr,
                    cancellationToken);
                if (prov is null) return Result.Fail("Vínculo de contato não encontrado.");

                if (!string.IsNullOrWhiteSpace(prov.RemoteConflictETag))
                {
                    prov.RemoteETag = prov.RemoteConflictETag;
                }
                if (!string.IsNullOrWhiteSpace(prov.RemoteConflictSnapshotJson))
                {
                    prov.BaseSnapshotJson = prov.RemoteConflictSnapshotJson;
                }
                prov.RemoteConflictETag = null;
                prov.RemoteConflictSnapshotJson = null;
                prov.ConflictSummary = null;
                prov.SyncState = SyncState.Pending;
                break;
            }
            case SyncAuditDomainKind.Event:
            {
                var ev = await db.ScheduleEvents.FirstOrDefaultAsync(e => e.Id == entityId, cancellationToken);
                if (ev is null) return Result.Fail("Compromisso não encontrado.");

                if (!string.IsNullOrWhiteSpace(ev.RemoteConflictETag)) ev.RemoteETag = ev.RemoteConflictETag;
                if (!string.IsNullOrWhiteSpace(ev.RemoteConflictSnapshotJson)) ev.BaseSnapshotJson = ev.RemoteConflictSnapshotJson;
                ev.RemoteConflictETag = null;
                ev.RemoteConflictSnapshotJson = null;
                ev.ConflictSummary = null;
                ev.SyncState = SyncState.Pending;
                ev.UpdatedAtUtc = now;
                break;
            }
            case SyncAuditDomainKind.Task:
            {
                var task = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == entityId, cancellationToken);
                if (task is null) return Result.Fail("Tarefa não encontrada.");

                if (!string.IsNullOrWhiteSpace(task.RemoteConflictETag)) task.RemoteETag = task.RemoteConflictETag;
                if (!string.IsNullOrWhiteSpace(task.RemoteConflictSnapshotJson)) task.BaseSnapshotJson = task.RemoteConflictSnapshotJson;
                task.RemoteConflictETag = null;
                task.RemoteConflictSnapshotJson = null;
                task.ConflictSummary = null;
                task.SyncState = SyncState.Pending;
                task.UpdatedAtUtc = now;
                break;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        return Result.Ok();
    }

    public async Task<Result> ResolveConflictUseRemoteAsync(
        SyncAuditDomainKind domain,
        Guid entityId,
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        await using var accountOperation = await _operationCoordinator
            .AcquireAsync([accountId], cancellationToken);
        await using var recordMutation = await _recordMutationCoordinator
            .AcquireAsync(ToTransferKind(domain), entityId, cancellationToken);
        var now = timeProvider.GetUtcNow();
        using var db = vaultSession.CreateDbContext();

        switch (domain)
        {
            case SyncAuditDomainKind.Contact:
            {
                var accIdStr = accountId.ToString();
                var person = await db.People
                    .Include(p => p.Phones)
                    .Include(p => p.Emails)
                    .Include(p => p.Addresses)
                    .Include(p => p.Provenances)
                    .FirstOrDefaultAsync(p => p.Id == entityId, cancellationToken);
                var prov = person?.Provenances.FirstOrDefault(
                    p => p.SourceKind == ContactSourceKind.GooglePeople && p.ExternalAccountId == accIdStr);
                if (person is null || prov is null) return Result.Fail("Contato não encontrado.");

                var remoteSnap = ContactAuditSnapshot.TryDeserialize(prov.RemoteConflictSnapshotJson);
                if (remoteSnap is null) return Result.Fail("Snapshot remoto do conflito indisponível. Clique em 'Verificar nuvem' novamente.");

                ApplyContactSnapshotToPerson(person, remoteSnap, now);
                if (!string.IsNullOrWhiteSpace(prov.RemoteConflictETag)) prov.RemoteETag = prov.RemoteConflictETag;
                prov.BaseSnapshotJson = remoteSnap.Serialize();
                prov.RemoteConflictETag = null;
                prov.RemoteConflictSnapshotJson = null;
                prov.ConflictSummary = null;
                prov.SyncState = SyncState.Synced;
                prov.LastSyncedAtUtc = now;

                await CompletePendingOutboxForEntityAsync(db, accountId, entityId, now, cancellationToken);
                break;
            }
            case SyncAuditDomainKind.Event:
            {
                var ev = await db.ScheduleEvents.FirstOrDefaultAsync(e => e.Id == entityId, cancellationToken);
                if (ev is null) return Result.Fail("Compromisso não encontrado.");

                var remoteSnap = EventAuditSnapshot.TryDeserialize(ev.RemoteConflictSnapshotJson);
                if (remoteSnap is null) return Result.Fail("Snapshot remoto do conflito indisponível.");

                ApplyEventSnapshot(ev, remoteSnap, now);
                if (!string.IsNullOrWhiteSpace(ev.RemoteConflictETag)) ev.RemoteETag = ev.RemoteConflictETag;
                ev.BaseSnapshotJson = remoteSnap.Serialize();
                ev.RemoteConflictETag = null;
                ev.RemoteConflictSnapshotJson = null;
                ev.ConflictSummary = null;
                ev.SyncState = SyncState.Synced;

                await CompletePendingOutboxForEntityAsync(db, accountId, entityId, now, cancellationToken);
                break;
            }
            case SyncAuditDomainKind.Task:
            {
                var task = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == entityId, cancellationToken);
                if (task is null) return Result.Fail("Tarefa não encontrada.");

                var remoteSnap = TaskAuditSnapshot.TryDeserialize(task.RemoteConflictSnapshotJson);
                if (remoteSnap is null) return Result.Fail("Snapshot remoto do conflito indisponível.");

                ApplyTaskSnapshot(task, remoteSnap, now);
                if (!string.IsNullOrWhiteSpace(task.RemoteConflictETag)) task.RemoteETag = task.RemoteConflictETag;
                task.BaseSnapshotJson = remoteSnap.Serialize();
                task.RemoteConflictETag = null;
                task.RemoteConflictSnapshotJson = null;
                task.ConflictSummary = null;
                task.SyncState = SyncState.Synced;

                await CompletePendingOutboxForEntityAsync(db, accountId, entityId, now, cancellationToken);
                break;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        return Result.Ok();
    }

    public async Task<Result> ResolveConflictMergeAsync(
        SyncAuditDomainKind domain,
        Guid entityId,
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        await using var accountOperation = await _operationCoordinator
            .AcquireAsync([accountId], cancellationToken);
        await using var recordMutation = await _recordMutationCoordinator
            .AcquireAsync(ToTransferKind(domain), entityId, cancellationToken);
        var now = timeProvider.GetUtcNow();
        using var db = vaultSession.CreateDbContext();

        switch (domain)
        {
            case SyncAuditDomainKind.Contact:
            {
                var accIdStr = accountId.ToString();
                var person = await db.People
                    .Include(p => p.Phones)
                    .Include(p => p.Emails)
                    .Include(p => p.Addresses)
                    .Include(p => p.Provenances)
                    .FirstOrDefaultAsync(p => p.Id == entityId, cancellationToken);
                var prov = person?.Provenances.FirstOrDefault(
                    p => p.SourceKind == ContactSourceKind.GooglePeople && p.ExternalAccountId == accIdStr);
                if (person is null || prov is null) return Result.Fail("Contato não encontrado.");

                var remoteSnap = ContactAuditSnapshot.TryDeserialize(prov.RemoteConflictSnapshotJson);
                if (remoteSnap is null) return Result.Fail("Snapshot remoto indisponível.");

                if (string.IsNullOrWhiteSpace(person.Nickname) && !string.IsNullOrWhiteSpace(remoteSnap.Nickname))
                {
                    person.Nickname = remoteSnap.Nickname;
                }
                if (!person.BirthdayDay.HasValue && remoteSnap.BirthdayDay.HasValue && remoteSnap.BirthdayMonth.HasValue)
                {
                    person.BirthdayDay = remoteSnap.BirthdayDay;
                    person.BirthdayMonth = remoteSnap.BirthdayMonth;
                    person.BirthdayYear = remoteSnap.BirthdayYear;
                }

                // Union phones by normalized digits
                var existingDigits = person.Phones
                    .Select(p => PhoneNormalizer.ExtractDigits(p.NormalizedE164 ?? p.RawNumber))
                    .Where(d => d.Length > 0)
                    .ToHashSet(StringComparer.Ordinal);

                foreach (var rp in remoteSnap.Phones)
                {
                    var (norm, fix) = PhoneNormalizer.Normalize(rp.Value);
                    var digits = PhoneNormalizer.ExtractDigits(norm ?? rp.Value);
                    if (digits.Length > 0 && existingDigits.Add(digits))
                    {
                        person.Phones.Add(new PersonPhone
                        {
                            PersonId = person.Id,
                            RawNumber = rp.Value,
                            NormalizedE164 = norm,
                            Label = rp.Label,
                            IsWhatsApp = string.Equals(rp.Label, "Celular", StringComparison.OrdinalIgnoreCase),
                            NeedsRegionCorrection = fix
                        });
                    }
                }

                // Union emails
                var existingEmails = person.Emails
                    .Select(e => e.NormalizedEmail)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                foreach (var re in remoteSnap.Emails)
                {
                    var normEmail = PhoneNormalizer.NormalizeEmail(re.Value);
                    if (!string.IsNullOrWhiteSpace(normEmail) && existingEmails.Add(normEmail))
                    {
                        person.Emails.Add(new PersonEmail
                        {
                            PersonId = person.Id,
                            Email = re.Value.Trim(),
                            NormalizedEmail = normEmail,
                            Label = re.Label
                        });
                    }
                }

                // Union addresses
                foreach (var ra in remoteSnap.Addresses)
                {
                    if (!person.Addresses.Any(a => string.Equals(a.AddressText.Trim(), ra.Value.Trim(), StringComparison.OrdinalIgnoreCase)))
                    {
                        person.Addresses.Add(new PersonAddress
                        {
                            PersonId = person.Id,
                            AddressText = ra.Value.Trim(),
                            Label = ra.Label
                        });
                    }
                }

                // Merge notes if different
                if (!string.IsNullOrWhiteSpace(remoteSnap.Notes))
                {
                    if (string.IsNullOrWhiteSpace(person.Notes))
                    {
                        person.Notes = remoteSnap.Notes;
                    }
                    else if (!person.Notes.Contains(remoteSnap.Notes, StringComparison.OrdinalIgnoreCase))
                    {
                        person.Notes = $"{person.Notes.Trim()}\n\n[Nuvem Google]: {remoteSnap.Notes.Trim()}";
                    }
                }

                person.UpdatedAtUtc = now;
                if (!string.IsNullOrWhiteSpace(prov.RemoteConflictETag)) prov.RemoteETag = prov.RemoteConflictETag;
                prov.BaseSnapshotJson = remoteSnap.Serialize();
                prov.RemoteConflictETag = null;
                prov.RemoteConflictSnapshotJson = null;
                prov.ConflictSummary = null;
                prov.SyncState = SyncState.Pending;
                break;
            }
            case SyncAuditDomainKind.Event:
            {
                var ev = await db.ScheduleEvents.FirstOrDefaultAsync(e => e.Id == entityId, cancellationToken);
                if (ev is null) return Result.Fail("Compromisso não encontrado.");
                var remoteSnap = EventAuditSnapshot.TryDeserialize(ev.RemoteConflictSnapshotJson);
                if (remoteSnap is null) return Result.Fail("Snapshot remoto indisponível.");

                if (string.IsNullOrWhiteSpace(ev.Location) && !string.IsNullOrWhiteSpace(remoteSnap.Location))
                {
                    ev.Location = remoteSnap.Location;
                }
                if (!string.IsNullOrWhiteSpace(remoteSnap.Description))
                {
                    ev.Description = string.IsNullOrWhiteSpace(ev.Description)
                        ? remoteSnap.Description
                        : ev.Description.Contains(remoteSnap.Description, StringComparison.OrdinalIgnoreCase)
                            ? ev.Description
                            : $"{ev.Description.Trim()}\n\n[Nuvem Google]: {remoteSnap.Description.Trim()}";
                }
                if (!string.IsNullOrWhiteSpace(ev.RemoteConflictETag)) ev.RemoteETag = ev.RemoteConflictETag;
                ev.BaseSnapshotJson = remoteSnap.Serialize();
                ev.RemoteConflictETag = null;
                ev.RemoteConflictSnapshotJson = null;
                ev.ConflictSummary = null;
                ev.SyncState = SyncState.Pending;
                ev.UpdatedAtUtc = now;
                break;
            }
            case SyncAuditDomainKind.Task:
            {
                var task = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == entityId, cancellationToken);
                if (task is null) return Result.Fail("Tarefa não encontrada.");
                var remoteSnap = TaskAuditSnapshot.TryDeserialize(task.RemoteConflictSnapshotJson);
                if (remoteSnap is null) return Result.Fail("Snapshot remoto indisponível.");

                if (!task.DueDate.HasValue && remoteSnap.DueDate.HasValue)
                {
                    task.DueDate = remoteSnap.DueDate;
                }
                if (!string.IsNullOrWhiteSpace(remoteSnap.Notes))
                {
                    task.Notes = string.IsNullOrWhiteSpace(task.Notes)
                        ? remoteSnap.Notes
                        : task.Notes.Contains(remoteSnap.Notes, StringComparison.OrdinalIgnoreCase)
                            ? task.Notes
                            : $"{task.Notes.Trim()}\n\n[Nuvem Google]: {remoteSnap.Notes.Trim()}";
                }
                if (!string.IsNullOrWhiteSpace(task.RemoteConflictETag)) task.RemoteETag = task.RemoteConflictETag;
                task.BaseSnapshotJson = remoteSnap.Serialize();
                task.RemoteConflictETag = null;
                task.RemoteConflictSnapshotJson = null;
                task.ConflictSummary = null;
                task.SyncState = SyncState.Pending;
                task.UpdatedAtUtc = now;
                break;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        return Result.Ok();
    }

    public async Task<Result> RevertLocalChangesToBaseAsync(
        SyncAuditDomainKind domain,
        Guid entityId,
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        await using var accountOperation = await _operationCoordinator
            .AcquireAsync([accountId], cancellationToken);
        await using var recordMutation = await _recordMutationCoordinator
            .AcquireAsync(ToTransferKind(domain), entityId, cancellationToken);
        var now = timeProvider.GetUtcNow();
        using var db = vaultSession.CreateDbContext();

        switch (domain)
        {
            case SyncAuditDomainKind.Contact:
            {
                var accIdStr = accountId.ToString();
                var person = await db.People
                    .Include(p => p.Phones)
                    .Include(p => p.Emails)
                    .Include(p => p.Addresses)
                    .Include(p => p.Provenances)
                    .FirstOrDefaultAsync(p => p.Id == entityId, cancellationToken);
                var prov = person?.Provenances.FirstOrDefault(
                    p => p.SourceKind == ContactSourceKind.GooglePeople && p.ExternalAccountId == accIdStr);
                if (person is null || prov is null) return Result.Fail("Contato não encontrado.");

                var baseSnap = ContactAuditSnapshot.TryDeserialize(prov.BaseSnapshotJson);
                if (baseSnap is null) return Result.Fail("Snapshot original do Google não encontrado para este item.");

                ApplyContactSnapshotToPerson(person, baseSnap, now);
                prov.SyncState = SyncState.Synced;
                prov.ConflictSummary = null;
                await CompletePendingOutboxForEntityAsync(db, accountId, entityId, now, cancellationToken);
                break;
            }
            case SyncAuditDomainKind.Event:
            {
                var ev = await db.ScheduleEvents.FirstOrDefaultAsync(e => e.Id == entityId, cancellationToken);
                if (ev is null) return Result.Fail("Compromisso não encontrado.");
                var baseSnap = EventAuditSnapshot.TryDeserialize(ev.BaseSnapshotJson);
                if (baseSnap is null) return Result.Fail("Snapshot original do Google não encontrado.");

                ApplyEventSnapshot(ev, baseSnap, now);
                ev.SyncState = SyncState.Synced;
                ev.ConflictSummary = null;
                await CompletePendingOutboxForEntityAsync(db, accountId, entityId, now, cancellationToken);
                break;
            }
            case SyncAuditDomainKind.Task:
            {
                var task = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == entityId, cancellationToken);
                if (task is null) return Result.Fail("Tarefa não encontrada.");
                var baseSnap = TaskAuditSnapshot.TryDeserialize(task.BaseSnapshotJson);
                if (baseSnap is null) return Result.Fail("Snapshot original do Google não encontrado.");

                ApplyTaskSnapshot(task, baseSnap, now);
                task.SyncState = SyncState.Synced;
                task.ConflictSummary = null;
                await CompletePendingOutboxForEntityAsync(db, accountId, entityId, now, cancellationToken);
                break;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        return Result.Ok();
    }

    public async Task<Result> SetContactExcludeFromGoogleAsync(
        Guid personId,
        bool exclude,
        CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            HashSet<Guid> expectedAccounts;
            using (var lookupDb = vaultSession.CreateDbContext())
            {
                var owner = await lookupDb.People.AsNoTracking().Where(p => p.Id == personId)
                    .Select(p => p.OwnerAccountId).FirstOrDefaultAsync(cancellationToken);
                var transferAccounts = await lookupDb.RecordTransferOperations.AsNoTracking()
                    .Where(op => op.RecordKind == TransferRecordKind.Contact && op.RecordId == personId &&
                                 op.State != TransferOperationState.Completed && op.State != TransferOperationState.Cancelled)
                    .Select(op => new { op.SourceAccountId, op.DestinationAccountId })
                    .ToListAsync(cancellationToken);
                expectedAccounts = transferAccounts.SelectMany(op => new[] { op.SourceAccountId, op.DestinationAccountId })
                    .Where(id => id.HasValue).Select(id => id!.Value).ToHashSet();
                if (owner is Guid ownerId) expectedAccounts.Add(ownerId);
            }
            await using var accountOperation = await _operationCoordinator.AcquireAsync(expectedAccounts, cancellationToken);
            await using var recordMutation = await _recordMutationCoordinator.AcquireAsync(TransferRecordKind.Contact, personId, cancellationToken);
            using var db = vaultSession.CreateDbContext();
            var currentTransferAccounts = await db.RecordTransferOperations.AsNoTracking()
                .Where(op => op.RecordKind == TransferRecordKind.Contact && op.RecordId == personId &&
                             op.State != TransferOperationState.Completed && op.State != TransferOperationState.Cancelled)
                .Select(op => new { op.SourceAccountId, op.DestinationAccountId })
                .ToListAsync(cancellationToken);
            var currentAccounts = currentTransferAccounts.SelectMany(op => new[] { op.SourceAccountId, op.DestinationAccountId })
                .Where(id => id.HasValue).Select(id => id!.Value).ToHashSet();
            var person = await db.People.FirstOrDefaultAsync(p => p.Id == personId, cancellationToken);
            if (person?.OwnerAccountId is Guid currentOwner) currentAccounts.Add(currentOwner);
            if (!currentAccounts.IsSubsetOf(expectedAccounts)) continue;
            if (person is null) return Result.Fail("Contato não encontrado.");
            person.ExcludeFromGoogleSync = exclude;
            await db.SaveChangesAsync(cancellationToken);
            return Result.Ok();
        }
        return Result.Fail("O dono do contato mudou durante a atualização de sincronização. Tente novamente.");
    }

    public async Task<Result> PushSingleAuditEntryAsync(
        SyncAuditEntry entry,
        CancellationToken cancellationToken = default)
    {
        await using var accountOperation = await _operationCoordinator
            .AcquireAsync([entry.ConnectedAccountId], cancellationToken);
        if (entry.IsConflict)
        {
            return Result.Fail("Este registro possui conflito pendente. Resolva o conflito antes de enviar.");
        }

        // First fetch latest from cloud to ensure no unseen remote change occurred
        var preflight = await SyncSingleAccountInternalAsync(entry.ConnectedAccountId, pullOnly: true, pushUnlinkedLocals: false, entry.Domain, cancellationToken);
        if (preflight.ErrorMessage is not null)
        {
            return Result.Fail(preflight.ErrorMessage);
        }
        if (preflight.BlockedByConflicts || preflight.ConflictsFlagged > 0)
        {
            return Result.Fail("Sincronização bloqueada: foi detectado conflito com uma versão mais nova na nuvem Google. Revise os pontos de conflito.");
        }

        var now = timeProvider.GetUtcNow();

        if (entry.State == SyncAuditItemState.PendingDelete)
        {
            using var deleteDb = vaultSession.CreateDbContext();
            var deleteAccount = await deleteDb.ConnectedAccounts.FirstOrDefaultAsync(a => a.Id == entry.ConnectedAccountId, cancellationToken);
            if (deleteAccount is null) return Result.Fail("Conta Google não encontrada.");
            var deleteToken = await EnsureValidAccessTokenAsync(deleteAccount, cancellationToken);
            var ob = await deleteDb.SyncOutboxItems.FirstOrDefaultAsync(o => o.Id == entry.EntityId, cancellationToken);
            if (ob is not null && ob.Status == OutboxStatus.Pending)
            {
                await ProcessOutboxItemAsync(deleteDb, deleteAccount, deleteToken, ob, now, cancellationToken);
                await deleteDb.SaveChangesAsync(cancellationToken);
            }
            return Result.Ok();
        }

        await using var recordMutation = await _recordMutationCoordinator
            .AcquireAsync(ToTransferKind(entry.Domain), entry.EntityId, cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var account = await db.ConnectedAccounts.FirstOrDefaultAsync(a => a.Id == entry.ConnectedAccountId, cancellationToken);
        if (account is null) return Result.Fail("Conta Google não encontrada.");

        var accessToken = await EnsureValidAccessTokenAsync(account, cancellationToken);

        switch (entry.Domain)
        {
            case SyncAuditDomainKind.Contact:
            {
                var person = await db.People
                    .Include(p => p.Phones)
                    .Include(p => p.Emails)
                    .Include(p => p.Addresses)
                    .Include(p => p.Provenances)
                    .FirstOrDefaultAsync(p => p.Id == entry.EntityId, cancellationToken);
                if (person is null) return Result.Fail("Contato não encontrado.");
                var prov = person.Provenances.FirstOrDefault(
                    p => p.SourceKind == ContactSourceKind.GooglePeople && p.ExternalAccountId == account.Id.ToString());
                await PushSinglePersonAsync(db, account, accessToken, person, prov, now, cancellationToken);
                break;
            }
            case SyncAuditDomainKind.Event:
            {
                var ev = await db.ScheduleEvents.FirstOrDefaultAsync(e => e.Id == entry.EntityId, cancellationToken);
                if (ev is null) return Result.Fail("Compromisso não encontrado.");
                await PushSingleEventAsync(db, account, accessToken, ev, now, cancellationToken);
                break;
            }
            case SyncAuditDomainKind.Task:
            {
                var task = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == entry.EntityId, cancellationToken);
                if (task is null) return Result.Fail("Tarefa não encontrada.");
                await PushSingleTaskAsync(db, account, accessToken, task, now, cancellationToken);
                break;
            }
        }

        account.LastSyncAtUtc = now;
        account.LastSyncOutcome = SyncOutcomeKind.Success;
        account.LastSyncSummary = $"Item '{entry.Title}' sincronizado em {now.ToLocalTime():dd/MM/yyyy HH:mm}.";
        await db.SaveChangesAsync(cancellationToken);
        return Result.Ok();
    }

    // =========================================================================
    // INTERNAL HELPERS
    // =========================================================================

    private static TransferRecordKind ToTransferKind(SyncAuditDomainKind domain) => domain switch
    {
        SyncAuditDomainKind.Contact => TransferRecordKind.Contact,
        SyncAuditDomainKind.Event => TransferRecordKind.Event,
        SyncAuditDomainKind.Task => TransferRecordKind.Task,
        _ => TransferRecordKind.Contact
    };

    private static TransferRecordKind ToTransferKind(OutboxOperationKind operationKind) => operationKind switch
    {
        OutboxOperationKind.UpsertContact => TransferRecordKind.Contact,
        OutboxOperationKind.UpsertEvent or OutboxOperationKind.DeleteEvent => TransferRecordKind.Event,
        OutboxOperationKind.UpsertTask or OutboxOperationKind.DeleteTask => TransferRecordKind.Task,
        _ => TransferRecordKind.Contact
    };

    private static bool HasScopeOrEmpty(string? grantedScopes, string keyword) =>
        string.IsNullOrWhiteSpace(grantedScopes) ||
        grantedScopes.Contains(keyword, StringComparison.OrdinalIgnoreCase);

    private static bool IsOperationAllowedForAccount(
        OutboxOperationKind kind,
        bool contacts,
        bool calendar,
        bool tasks) =>
        kind switch
        {
            OutboxOperationKind.UpsertContact => contacts,
            OutboxOperationKind.UpsertEvent or OutboxOperationKind.DeleteEvent => calendar,
            OutboxOperationKind.UpsertTask or OutboxOperationKind.DeleteTask => tasks,
            _ => false
        };

    private static async Task<Guid?> ResolvePrimaryContactsAccountIdAsync(
        Persistence.MeridianDeskDbContext db,
        MeridianDesk.Core.Settings.VaultSettings? settings,
        CancellationToken cancellationToken)
    {
        var enabledAccounts = await db.ConnectedAccounts
            .AsNoTracking()
            .Where(a => a.Provider == AccountProviderKind.Google && a.EnableContactsSync)
            .OrderBy(a => a.Email)
            .ToListAsync(cancellationToken);

        if (enabledAccounts.Count == 0) return null;

        if (settings?.GoogleContactsAccountId is Guid preferred &&
            enabledAccounts.Any(a => a.Id == preferred && HasScopeOrEmpty(a.GrantedScopes, "contacts")))
        {
            return preferred;
        }

        return enabledAccounts.FirstOrDefault(a => HasScopeOrEmpty(a.GrantedScopes, "contacts"))?.Id;
    }

    private static async Task<int> CountAccountOpenConflictsAsync(
        Persistence.MeridianDeskDbContext db,
        Guid accountId,
        bool contactsEnabled,
        bool calendarEnabled,
        bool tasksEnabled,
        CancellationToken cancellationToken)
    {
        var total = 0;
        if (contactsEnabled)
        {
            var accIdStr = accountId.ToString();
            var conflictIds = await db.PersonProvenances.AsNoTracking()
                .Where(p => p.SourceKind == ContactSourceKind.GooglePeople &&
                            p.ExternalAccountId == accIdStr &&
                            p.SyncState == SyncState.NeedsAttention)
                .Select(p => p.PersonId)
                .ToListAsync(cancellationToken);
            var deletionIds = await db.GoogleRecordDeletionOperations.AsNoTracking()
                .Where(item => item.ConnectedAccountId == accountId && item.RecordKind == TransferRecordKind.Contact &&
                               item.State != GoogleRecordDeletionState.Completed && item.State != GoogleRecordDeletionState.Cancelled)
                .Select(item => item.RecordId)
                .ToListAsync(cancellationToken);
            total += conflictIds.Count(id => !deletionIds.Contains(id));
        }

        if (calendarEnabled)
        {
            var calIds = await db.CalendarSources
                .Where(c => c.ConnectedAccountId == accountId)
                .Select(c => (Guid?)c.Id)
                .ToListAsync(cancellationToken);
            if (calIds.Count > 0)
            {
                var conflictIds = await db.ScheduleEvents.AsNoTracking()
                    .Where(e => calIds.Contains(e.CalendarSourceId) && e.SyncState == SyncState.NeedsAttention)
                    .Select(e => e.Id)
                    .ToListAsync(cancellationToken);
                var deletionIds = await db.GoogleRecordDeletionOperations.AsNoTracking()
                    .Where(item => item.ConnectedAccountId == accountId && item.RecordKind == TransferRecordKind.Event &&
                                   item.State != GoogleRecordDeletionState.Completed && item.State != GoogleRecordDeletionState.Cancelled)
                    .Select(item => item.RecordId)
                    .ToListAsync(cancellationToken);
                total += conflictIds.Count(id => !deletionIds.Contains(id));
            }
        }

        if (tasksEnabled)
        {
            var listIds = await db.TaskListSources
                .Where(l => l.ConnectedAccountId == accountId)
                .Select(l => (Guid?)l.Id)
                .ToListAsync(cancellationToken);
            if (listIds.Count > 0)
            {
                var conflictIds = await db.TodoTasks.AsNoTracking()
                    .Where(t => listIds.Contains(t.TaskListSourceId) && t.SyncState == SyncState.NeedsAttention)
                    .Select(t => t.Id)
                    .ToListAsync(cancellationToken);
                var deletionIds = await db.GoogleRecordDeletionOperations.AsNoTracking()
                    .Where(item => item.ConnectedAccountId == accountId && item.RecordKind == TransferRecordKind.Task &&
                                   item.State != GoogleRecordDeletionState.Completed && item.State != GoogleRecordDeletionState.Cancelled)
                    .Select(item => item.RecordId)
                    .ToListAsync(cancellationToken);
                total += conflictIds.Count(id => !deletionIds.Contains(id));
            }
        }

        return total;
    }

    private async Task<int> PushPendingContactsDirectAsync(
        Persistence.MeridianDeskDbContext db,
        ConnectedAccount account,
        string accessToken,
        bool includeNewUnlinkedLocals,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var accIdStr = account.Id.ToString();
        var people = await db.People
            .Include(p => p.Phones)
            .Include(p => p.Emails)
            .Include(p => p.Addresses)
            .Include(p => p.Provenances)
            .Where(p => p.OwnerAccountId == account.Id)
            .ToListAsync(cancellationToken);

        var pushed = 0;
        foreach (var person in people)
        {
            if (person.ExcludeFromGoogleSync) continue;

            var prov = person.Provenances.FirstOrDefault(
                p => p.SourceKind == ContactSourceKind.GooglePeople && p.ExternalAccountId == accIdStr);

            var shouldPush = prov is not null
                ? prov.SyncState == SyncState.Pending
                : person.OwnerAccountId == account.Id;

            if (!shouldPush) continue;

            await using var recordMutation = await _recordMutationCoordinator.AcquireAsync(TransferRecordKind.Contact, person.Id, cancellationToken);
            await PushSinglePersonAsync(db, account, accessToken, person, prov, now, cancellationToken);
            pushed++;
        }

        return pushed;
    }

    private static Task<bool> HasActiveDeletionAsync(
        Persistence.MeridianDeskDbContext db, Guid accountId, Guid recordId, CancellationToken cancellationToken) =>
        db.GoogleRecordDeletionOperations.AsNoTracking().AnyAsync(item =>
            item.ConnectedAccountId == accountId && item.RecordId == recordId &&
            item.State != GoogleRecordDeletionState.Completed && item.State != GoogleRecordDeletionState.Cancelled,
            cancellationToken);

    private async Task PushSinglePersonAsync(
        Persistence.MeridianDeskDbContext db,
        ConnectedAccount account,
        string accessToken,
        Person person,
        PersonProvenance? prov,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (person.OwnerAccountId != account.Id)
            throw new InvalidOperationException("O contato não pertence à conta Google de destino; envio bloqueado para evitar promover dados Local ou cruzar contas.");
        var accIdStr = account.Id.ToString();
        var payload = new RemoteContactPayload(
            prov?.ExternalRecordId ?? "",
            prov?.RemoteETag ?? "",
            person.FullName,
            person.Nickname,
            person.BirthdayMonth,
            person.BirthdayDay,
            person.BirthdayYear,
            person.Phones.Select(p => (p.NormalizedE164 ?? p.RawNumber, p.Label)).ToList(),
            person.Emails.Select(e => (e.Email, e.Label)).ToList(),
            person.Addresses.Select(a => (a.AddressText, a.Label)).ToList(),
            person.Notes);

        var (extId, newEtag) = await syncPort.UpsertContactAsync(
            accessToken, prov?.ExternalRecordId, prov?.RemoteETag, payload, cancellationToken);

        var syncedSnapshotJson = ContactAuditSnapshot.FromPerson(person).Serialize();

        if (prov is null)
        {
            person.Provenances.Add(new PersonProvenance
            {
                PersonId = person.Id,
                SourceKind = ContactSourceKind.GooglePeople,
                ExternalAccountId = accIdStr,
                ExternalRecordId = extId,
                RemoteETag = newEtag,
                BaseSnapshotJson = syncedSnapshotJson,
                SyncState = SyncState.Synced,
                LastSyncedAtUtc = now
            });
        }
        else
        {
            prov.ExternalRecordId = extId;
            prov.RemoteETag = newEtag;
            prov.BaseSnapshotJson = syncedSnapshotJson;
            prov.RemoteConflictSnapshotJson = null;
            prov.RemoteConflictETag = null;
            prov.SyncState = SyncState.Synced;
            prov.ConflictSummary = null;
            prov.LastSyncedAtUtc = now;
        }

        await CompletePendingOutboxForEntityAsync(db, account.Id, person.Id, now, cancellationToken);
    }

    private async Task<int> PushPendingEventsDirectAsync(
        Persistence.MeridianDeskDbContext db,
        ConnectedAccount account,
        string accessToken,
        bool includeNewUnlinkedLocals,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var writableCal = await db.CalendarSources.FirstOrDefaultAsync(
            c => c.ConnectedAccountId == account.Id && !c.IsReadOnly,
            cancellationToken);
        if (writableCal is null) return 0;

        var accountCalIds = await db.CalendarSources
            .Where(c => c.ConnectedAccountId == account.Id && !c.IsReadOnly)
            .Select(c => c.Id)
            .ToListAsync(cancellationToken);

        var events = await db.ScheduleEvents
            .Where(e => e.OwnerAccountId == account.Id && !e.IsCancelled &&
                        e.CalendarSourceId.HasValue && accountCalIds.Contains(e.CalendarSourceId.Value) && e.SyncState == SyncState.Pending)
            .ToListAsync(cancellationToken);

        var pushed = 0;
        foreach (var ev in events)
        {
            await using var recordMutation = await _recordMutationCoordinator.AcquireAsync(TransferRecordKind.Event, ev.Id, cancellationToken);
            ev.CalendarSourceId ??= writableCal.Id;
            await PushSingleEventAsync(db, account, accessToken, ev, now, cancellationToken);
            pushed++;
        }
        return pushed;
    }

    private async Task PushSingleEventAsync(
        Persistence.MeridianDeskDbContext db,
        ConnectedAccount account,
        string accessToken,
        ScheduleEvent ev,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (ev.OwnerAccountId != account.Id)
            throw new InvalidOperationException("O compromisso não pertence à conta Google de destino; envio bloqueado.");
        CalendarSource? cal = null;
        if (ev.CalendarSourceId.HasValue)
        {
            cal = await db.CalendarSources.FirstOrDefaultAsync(c => c.Id == ev.CalendarSourceId.Value, cancellationToken);
        }
        cal ??= await db.CalendarSources.FirstOrDefaultAsync(c => c.ConnectedAccountId == account.Id && !c.IsReadOnly, cancellationToken);
        if (cal is null || cal.IsReadOnly)
        {
            throw new InvalidOperationException("Nenhuma agenda Google com permissão de escrita encontrada para esta conta.");
        }
        if (cal.ConnectedAccountId != account.Id)
            throw new InvalidOperationException("A agenda selecionada pertence a outra conta Google; envio bloqueado.");

        ev.CalendarSourceId = cal.Id;
        var (extId, etag) = await syncPort.UpsertEventAsync(
            accessToken,
            cal.ExternalCalendarId,
            ev.ExternalEventId,
            new RemoteEventPayload(
                ev.ExternalEventId ?? "", ev.RecurringEventId, ev.RemoteETag ?? "",
                ev.Title, ev.Description, ev.Location, ev.StartAtUtc, ev.EndAtUtc, ev.TimeZoneId,
                ev.IsAllDay, ev.AllDayStartDate, ev.AllDayEndDate, ev.IsCancelled),
            cancellationToken);

        ev.ExternalEventId = extId;
        ev.RemoteETag = etag;
        ev.BaseSnapshotJson = EventAuditSnapshot.FromEntity(ev).Serialize();
        ev.RemoteConflictSnapshotJson = null;
        ev.RemoteConflictETag = null;
        ev.ConflictSummary = null;
        ev.SyncState = SyncState.Synced;
        await CompletePendingOutboxForEntityAsync(db, account.Id, ev.Id, now, cancellationToken);
    }

    private async Task<int> PushPendingTasksDirectAsync(
        Persistence.MeridianDeskDbContext db,
        ConnectedAccount account,
        string accessToken,
        bool includeNewUnlinkedLocals,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var defaultList = await db.TaskListSources.FirstOrDefaultAsync(
            l => l.ConnectedAccountId == account.Id,
            cancellationToken);
        if (defaultList is null) return 0;

        var accountListIds = await db.TaskListSources
            .Where(l => l.ConnectedAccountId == account.Id)
            .Select(l => l.Id)
            .ToListAsync(cancellationToken);

        var tasks = await db.TodoTasks
            .Where(t => t.OwnerAccountId == account.Id && t.TaskListSourceId.HasValue && accountListIds.Contains(t.TaskListSourceId.Value) && t.SyncState == SyncState.Pending)
            .ToListAsync(cancellationToken);

        var pushed = 0;
        foreach (var task in tasks)
        {
            await using var recordMutation = await _recordMutationCoordinator.AcquireAsync(TransferRecordKind.Task, task.Id, cancellationToken);
            task.TaskListSourceId ??= defaultList.Id;
            await PushSingleTaskAsync(db, account, accessToken, task, now, cancellationToken);
            pushed++;
        }
        return pushed;
    }

    private async Task PushSingleTaskAsync(
        Persistence.MeridianDeskDbContext db,
        ConnectedAccount account,
        string accessToken,
        TodoTask task,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (task.OwnerAccountId != account.Id)
            throw new InvalidOperationException("A tarefa não pertence à conta Google de destino; envio bloqueado.");
        TaskListSource? list = null;
        if (task.TaskListSourceId.HasValue)
        {
            list = await db.TaskListSources.FirstOrDefaultAsync(l => l.Id == task.TaskListSourceId.Value, cancellationToken);
        }
        list ??= await db.TaskListSources.FirstOrDefaultAsync(l => l.ConnectedAccountId == account.Id, cancellationToken);
        if (list is null)
        {
            throw new InvalidOperationException("Nenhuma lista do Google Tasks encontrada para esta conta.");
        }
        if (list.ConnectedAccountId != account.Id)
            throw new InvalidOperationException("A lista selecionada pertence a outra conta Google; envio bloqueado.");

        task.TaskListSourceId = list.Id;
        var (extId, etag) = await syncPort.UpsertTaskAsync(
            accessToken,
            list.ExternalTaskListId,
            task.ExternalTaskId,
            new RemoteTaskPayload(
                task.ExternalTaskId ?? "", task.RemoteETag ?? "",
                task.Title, task.Notes, task.DueDate, task.IsCompleted, task.CompletedAtUtc),
            cancellationToken);

        task.ExternalTaskId = extId;
        task.RemoteETag = etag;
        task.BaseSnapshotJson = TaskAuditSnapshot.FromEntity(task).Serialize();
        task.RemoteConflictSnapshotJson = null;
        task.RemoteConflictETag = null;
        task.ConflictSummary = null;
        task.SyncState = SyncState.Synced;
        await CompletePendingOutboxForEntityAsync(db, account.Id, task.Id, now, cancellationToken);
    }

    private static async Task CompletePendingOutboxForEntityAsync(
        Persistence.MeridianDeskDbContext db,
        Guid accountId,
        Guid entityId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var pending = await db.SyncOutboxItems
            .Where(o => o.ConnectedAccountId == accountId &&
                        o.EntityId == entityId &&
                        o.Status == OutboxStatus.Pending)
            .ToListAsync(cancellationToken);

        foreach (var item in pending)
        {
            item.Status = OutboxStatus.Completed;
            item.UpdatedAtUtc = now;
        }
    }

    private async Task<string> EnsureValidAccessTokenAsync(ConnectedAccount account, CancellationToken cancellationToken)
    {
        var provider = accessTokenProvider ?? new GoogleAccountAccessTokenProvider(vaultSession, authPort, timeProvider);
        return await provider.GetValidAccessTokenAsync(account, cancellationToken);
    }

    private async Task ProcessOutboxItemAsync(
        Persistence.MeridianDeskDbContext db,
        ConnectedAccount account,
        string accessToken,
        SyncOutboxItem item,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var recordMutation = await _recordMutationCoordinator
            .AcquireAsync(ToTransferKind(item.OperationKind), item.EntityId, cancellationToken);
        switch (item.OperationKind)
        {
            case OutboxOperationKind.UpsertContact:
            {
                var person = await db.People
                    .Include(p => p.Phones)
                    .Include(p => p.Emails)
                    .Include(p => p.Addresses)
                    .Include(p => p.Provenances)
                    .FirstOrDefaultAsync(p => p.Id == item.EntityId, cancellationToken);

                if (person is null)
                {
                    item.Status = OutboxStatus.Completed;
                    return;
                }

                var prov = person.Provenances.FirstOrDefault(p =>
                    p.SourceKind == ContactSourceKind.GooglePeople &&
                    p.ExternalAccountId == account.Id.ToString());

                await PushSinglePersonAsync(db, account, accessToken, person, prov, now, cancellationToken);
                item.Status = OutboxStatus.Completed;
                item.UpdatedAtUtc = now;
                break;
            }
            case OutboxOperationKind.UpsertEvent:
            {
                var ev = await db.ScheduleEvents.FirstOrDefaultAsync(e => e.Id == item.EntityId, cancellationToken);
                if (ev?.CalendarSourceId is null) { item.Status = OutboxStatus.Completed; return; }
                var cal = await db.CalendarSources.FirstAsync(c => c.Id == ev.CalendarSourceId, cancellationToken);
                if (cal.IsReadOnly) { item.Status = OutboxStatus.Failed; item.LastError = "Agenda somente leitura."; return; }

                await PushSingleEventAsync(db, account, accessToken, ev, now, cancellationToken);
                item.Status = OutboxStatus.Completed;
                item.UpdatedAtUtc = now;
                break;
            }
            case OutboxOperationKind.DeleteEvent:
            {
                item.Status = OutboxStatus.AmbiguousNeedsReview;
                item.LastError = "Exclusão antiga sem prévia/versionamento foi bloqueada. Confira o registro pela Auditoria antes de agir.";
                item.UpdatedAtUtc = now;
                break;
            }
            case OutboxOperationKind.UpsertTask:
            {
                var task = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == item.EntityId, cancellationToken);
                if (task?.TaskListSourceId is null) { item.Status = OutboxStatus.Completed; return; }

                await PushSingleTaskAsync(db, account, accessToken, task, now, cancellationToken);
                item.Status = OutboxStatus.Completed;
                item.UpdatedAtUtc = now;
                break;
            }
            case OutboxOperationKind.DeleteTask:
            {
                item.Status = OutboxStatus.AmbiguousNeedsReview;
                item.LastError = "Exclusão antiga sem prévia/versionamento foi bloqueada. Confira o registro pela Auditoria antes de agir.";
                item.UpdatedAtUtc = now;
                break;
            }
        }
    }

    private async Task<bool> ApplyRemoteContactDeletionAsync(
        Persistence.MeridianDeskDbContext db, ConnectedAccount account,
        IReadOnlyList<RecordTransferOperation> knownTransfers, RemoteContactPayload remote,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var provenance = await db.PersonProvenances.FirstOrDefaultAsync(item => item.SourceKind == ContactSourceKind.GooglePeople &&
            item.ExternalAccountId == account.Id.ToString() && item.ExternalRecordId == remote.ExternalRecordId, cancellationToken);
        if (provenance is null) return false;
        var transfer = knownTransfers.FirstOrDefault(item => item.RecordKind == TransferRecordKind.Contact &&
            item.RecordId == provenance.PersonId && item.SourceAccountId == account.Id &&
            item.State != TransferOperationState.Completed && item.State != TransferOperationState.Cancelled);
        transfer ??= await db.RecordTransferOperations.FirstOrDefaultAsync(item => item.RecordKind == TransferRecordKind.Contact &&
            item.RecordId == provenance.PersonId && item.SourceAccountId == account.Id &&
            item.State != TransferOperationState.Completed && item.State != TransferOperationState.Cancelled, cancellationToken);
        var person = await db.People.Include(item => item.Phones).Include(item => item.Emails).Include(item => item.Addresses)
            .Include(item => item.SocialProfiles).Include(item => item.Provenances)
            .FirstOrDefaultAsync(item => item.Id == provenance.PersonId, cancellationToken);
        if (person is null) return false;
        if (transfer is not null)
        {
            transfer.State = TransferOperationState.Conflict;
            transfer.RemoteSourceSnapshotJson = JsonSerializer.Serialize(remote);
            transfer.LastError = "A origem Google foi removida durante a transferência. Resolva esta operação na Auditoria; o registro local foi preservado.";
            transfer.UpdatedAtUtc = now;
            provenance.SyncState = SyncState.NeedsAttention;
            provenance.ConflictSummary = transfer.LastError;
            return true;
        }

        var pendingDeletion = await db.GoogleRecordDeletionOperations.FirstOrDefaultAsync(item =>
            item.RecordKind == TransferRecordKind.Contact && item.RecordId == person.Id &&
            item.State != GoogleRecordDeletionState.Completed && item.State != GoogleRecordDeletionState.Cancelled, cancellationToken);
        await RecordGoogleOriginDeletionAsync(db, account.Id, TransferRecordKind.Contact, person.Id, JsonSerializer.Serialize(person),
            pendingDeletion, now, cancellationToken);
        var alerts = await db.AlertItems.Where(item => item.SourceKind == AlertSourceKind.Birthday && item.SourceEntityId == person.Id).ToListAsync(cancellationToken);
        db.AlertItems.RemoveRange(alerts);
        db.People.Remove(person);
        return false;
    }

    private async Task<bool> ApplyRemoteEventDeletionAsync(
        Persistence.MeridianDeskDbContext db, ConnectedAccount account, CalendarSource calendar,
        IReadOnlyList<RecordTransferOperation> transfers, RemoteEventPayload remote,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var transfer = transfers.FirstOrDefault(operation => operation.RecordKind == TransferRecordKind.Event &&
            operation.SourceAccountId == account.Id && IsActiveTransfer(operation.State) &&
            TryDeserializeTransferSnapshot<ScheduleEvent>(operation.SnapshotJson) is { } sourceSnapshot &&
            sourceSnapshot.CalendarSourceId == calendar.Id && sourceSnapshot.ExternalEventId == remote.ExternalEventId);
        var ev = transfer is null
            ? await db.ScheduleEvents.FirstOrDefaultAsync(item => item.CalendarSourceId == calendar.Id &&
                item.ExternalEventId == remote.ExternalEventId, cancellationToken)
            : await db.ScheduleEvents.FirstOrDefaultAsync(item => item.Id == transfer.RecordId, cancellationToken);
        if (ev is null) return false;
        transfer ??= transfers.FirstOrDefault(item => item.RecordKind == TransferRecordKind.Event && item.RecordId == ev.Id &&
            item.SourceAccountId == account.Id && IsActiveTransfer(item.State));
        if (transfer is not null)
        {
            transfer.State = TransferOperationState.Conflict;
            transfer.RemoteSourceSnapshotJson = JsonSerializer.Serialize(remote);
            transfer.LastError = "A origem Google foi removida durante a transferência. Resolva esta operação na Auditoria; o registro local foi preservado.";
            transfer.UpdatedAtUtc = now;
            ev.SyncState = SyncState.NeedsAttention;
            ev.ConflictSummary = transfer.LastError;
            return true;
        }
        var pendingDeletion = await db.GoogleRecordDeletionOperations.FirstOrDefaultAsync(item =>
            item.RecordKind == TransferRecordKind.Event && item.RecordId == ev.Id &&
            item.State != GoogleRecordDeletionState.Completed && item.State != GoogleRecordDeletionState.Cancelled, cancellationToken);
        await RecordGoogleOriginDeletionAsync(db, account.Id, TransferRecordKind.Event, ev.Id, JsonSerializer.Serialize(ev),
            pendingDeletion, now, cancellationToken);
        var alerts = await db.AlertItems.Where(item => item.SourceKind == AlertSourceKind.Event && item.SourceEntityId == ev.Id).ToListAsync(cancellationToken);
        db.AlertItems.RemoveRange(alerts);
        db.ScheduleEvents.Remove(ev);
        return false;
    }

    private async Task<bool> ApplyRemoteTaskDeletionAsync(
        Persistence.MeridianDeskDbContext db, ConnectedAccount account, TaskListSource list,
        IReadOnlyList<RecordTransferOperation> transfers, TodoTask task, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var transfer = transfers.FirstOrDefault(item => item.RecordKind == TransferRecordKind.Task && item.RecordId == task.Id &&
            item.SourceAccountId == account.Id && item.State != TransferOperationState.Completed && item.State != TransferOperationState.Cancelled);
        if (transfer is not null)
        {
            transfer.State = TransferOperationState.Conflict;
            transfer.RemoteSourceSnapshotJson = "{\"deleted\":true}";
            transfer.LastError = "A origem Google foi removida durante a transferência. Resolva esta operação na Auditoria; o registro local foi preservado.";
            transfer.UpdatedAtUtc = now;
            task.SyncState = SyncState.NeedsAttention;
            task.ConflictSummary = transfer.LastError;
            return true;
        }
        var pendingDeletion = await db.GoogleRecordDeletionOperations.FirstOrDefaultAsync(item =>
            item.RecordKind == TransferRecordKind.Task && item.RecordId == task.Id &&
            item.State != GoogleRecordDeletionState.Completed && item.State != GoogleRecordDeletionState.Cancelled, cancellationToken);
        await RecordGoogleOriginDeletionAsync(db, account.Id, TransferRecordKind.Task, task.Id, JsonSerializer.Serialize(task),
            pendingDeletion, now, cancellationToken);
        var alerts = await db.AlertItems.Where(item => item.SourceKind == AlertSourceKind.Task && item.SourceEntityId == task.Id).ToListAsync(cancellationToken);
        db.AlertItems.RemoveRange(alerts);
        db.TodoTasks.Remove(task);
        return false;
    }

    private static T? TryDeserializeTransferSnapshot<T>(string snapshotJson) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(snapshotJson, TransferSnapshotJsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task RecordGoogleOriginDeletionAsync(
        Persistence.MeridianDeskDbContext db, Guid accountId, TransferRecordKind kind, Guid recordId, string snapshot,
        GoogleRecordDeletionOperation? operation, DateTimeOffset now, CancellationToken cancellationToken)
    {
        db.ChangeHistoryEntries.Add(new ChangeHistoryEntry
        {
            OwnerAccountId = accountId,
            RecordKind = kind,
            RecordId = recordId,
            ChangeKind = ChangeHistoryKind.Deleted,
            ChangeOrigin = operation is null ? "Google (removido no Google)" : "Google (solicitação confirmada pela sincronização)",
            SnapshotJson = snapshot,
            OccurredAtUtc = now,
            ExpiresAtUtc = now.AddMonths(1)
        });
        if (operation is not null)
        {
            operation.State = GoogleRecordDeletionState.Completed;
            operation.CompletedAtUtc = now;
            operation.UpdatedAtUtc = now;
            operation.LastError = null;
        }
        var pendingOutbox = await db.SyncOutboxItems.Where(item => item.EntityId == recordId && item.ConnectedAccountId == accountId &&
            (item.OperationKind == OutboxOperationKind.DeleteEvent || item.OperationKind == OutboxOperationKind.DeleteTask)).ToListAsync(cancellationToken);
        db.SyncOutboxItems.RemoveRange(pendingOutbox);
    }

    private static async Task<bool> ReconcileRemoteContactAsync(
        Persistence.MeridianDeskDbContext db,
        ConnectedAccount account,
        RemoteContactPayload remote,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var accIdStr = account.Id.ToString();
        var prov = await db.PersonProvenances.FirstOrDefaultAsync(
            p => p.SourceKind == ContactSourceKind.GooglePeople &&
                 p.ExternalAccountId == accIdStr &&
                 p.ExternalRecordId == remote.ExternalRecordId,
            cancellationToken);

        var remoteSnap = ContactAuditSnapshot.FromRemote(remote);

        if (prov is null)
        {
            var newPerson = new Person
            {
                OwnerAccountId = account.Id,
                FullName = string.IsNullOrWhiteSpace(remote.FullName) ? "Sem nome" : remote.FullName,
                Nickname = remote.Nickname,
                BirthdayMonth = remote.BirthdayMonth,
                BirthdayDay = remote.BirthdayDay,
                BirthdayYear = remote.BirthdayYear,
                Notes = remote.Notes,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };
            foreach (var (num, label) in remote.Phones)
            {
                var (norm, fix) = PhoneNormalizer.Normalize(num);
                newPerson.Phones.Add(new PersonPhone
                {
                    PersonId = newPerson.Id,
                    RawNumber = num,
                    NormalizedE164 = norm,
                    Label = label,
                    IsWhatsApp = string.Equals(label, "Celular", StringComparison.OrdinalIgnoreCase),
                    NeedsRegionCorrection = fix
                });
            }
            foreach (var (email, label) in remote.Emails)
            {
                newPerson.Emails.Add(new PersonEmail
                {
                    PersonId = newPerson.Id,
                    Email = email,
                    NormalizedEmail = PhoneNormalizer.NormalizeEmail(email),
                    Label = label
                });
            }
            foreach (var (addr, label) in remote.Addresses)
            {
                newPerson.Addresses.Add(new PersonAddress { PersonId = newPerson.Id, AddressText = addr, Label = label });
            }
            newPerson.Provenances.Add(new PersonProvenance
            {
                PersonId = newPerson.Id,
                SourceKind = ContactSourceKind.GooglePeople,
                ExternalAccountId = accIdStr,
                ExternalRecordId = remote.ExternalRecordId,
                RemoteETag = remote.ETag,
                BaseSnapshotJson = remoteSnap.Serialize(),
                SyncState = SyncState.Synced,
                LastSyncedAtUtc = now
            });
            db.People.Add(newPerson);
            return false;
        }

        var person = await db.People
            .Include(p => p.Phones)
            .Include(p => p.Emails)
            .Include(p => p.Addresses)
            .FirstAsync(p => p.Id == prov.PersonId, cancellationToken);

        // Simultaneous local edit + remote cloud change (Git-style 3-way conflict)
        if (prov.SyncState is SyncState.Pending or SyncState.NeedsAttention &&
            !string.Equals(prov.RemoteETag, remote.ETag, StringComparison.Ordinal))
        {
            var localSnap = ContactAuditSnapshot.FromPerson(person);
            var diffs = ContactAuditSnapshot.ComputeDiffs(localSnap, localSnap, remoteSnap);
            if (diffs.Count == 0)
            {
                prov.RemoteETag = remote.ETag;
                prov.BaseSnapshotJson = remoteSnap.Serialize();
                prov.RemoteConflictSnapshotJson = null;
                prov.RemoteConflictETag = null;
                prov.ConflictSummary = null;
                prov.SyncState = SyncState.Synced;
                prov.LastSyncedAtUtc = now;
                return false;
            }

            prov.SyncState = SyncState.NeedsAttention;
            prov.RemoteConflictSnapshotJson = remoteSnap.Serialize();
            prov.RemoteConflictETag = remote.ETag;
            prov.ConflictSummary = $"Alteração simultânea no Google ({remote.FullName}). Edição local preservada.";
            return true;
        }

        if (prov.SyncState == SyncState.Synced && !string.Equals(prov.RemoteETag, remote.ETag, StringComparison.Ordinal))
        {
            ApplyContactSnapshotToPerson(person, remoteSnap, now);
            prov.RemoteETag = remote.ETag;
            prov.BaseSnapshotJson = remoteSnap.Serialize();
            prov.LastSyncedAtUtc = now;
        }
        else if (prov.SyncState == SyncState.Synced && string.IsNullOrWhiteSpace(prov.BaseSnapshotJson))
        {
            prov.BaseSnapshotJson = ContactAuditSnapshot.FromPerson(person).Serialize();
        }

        return false;
    }

    private static async Task<(bool Handled, bool Conflict)> HandleTransferredContactPullAsync(
        Persistence.MeridianDeskDbContext db, ConnectedAccount account,
        IReadOnlyList<RecordTransferOperation> operations, RemoteContactPayload remote,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var candidates = operations.Where(o => o.RecordKind == TransferRecordKind.Contact && o.SourceAccountId == account.Id && IsActiveTransfer(o.State)).ToList();
        if (candidates.Count == 0) return (false, false);
        var provenance = await db.PersonProvenances.FirstOrDefaultAsync(p => p.SourceKind == ContactSourceKind.GooglePeople &&
            p.ExternalAccountId == account.Id.ToString() && p.ExternalRecordId == remote.ExternalRecordId, cancellationToken);
        var operation = provenance is null ? null : candidates.FirstOrDefault(o => o.RecordId == provenance.PersonId);
        if (operation is null) return (false, false);
        return await FlagTransferSourceChangeAsync(db, operation, provenance!.RemoteETag ?? operation.SourceRemoteVersion, remote.ETag,
            JsonSerializer.Serialize(remote), now, cancellationToken);
    }

    private static async Task<(bool Handled, bool Conflict)> HandleTransferredEventPullAsync(
        Persistence.MeridianDeskDbContext db, ConnectedAccount account, CalendarSource calendar,
        IReadOnlyList<RecordTransferOperation> operations, RemoteEventPayload remote,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var operation = operations.FirstOrDefault(candidate => candidate.RecordKind == TransferRecordKind.Event &&
            candidate.SourceAccountId == account.Id && IsActiveTransfer(candidate.State) &&
            TryDeserializeTransferSnapshot<ScheduleEvent>(candidate.SnapshotJson) is { } sourceSnapshot &&
            sourceSnapshot.CalendarSourceId == calendar.Id && sourceSnapshot.ExternalEventId == remote.ExternalEventId);
        if (operation is null) return (false, false);
        var sourceSnapshotForVersion = TryDeserializeTransferSnapshot<ScheduleEvent>(operation.SnapshotJson);
        return await FlagTransferSourceChangeAsync(db, operation, sourceSnapshotForVersion?.RemoteETag ?? operation.SourceRemoteVersion, remote.ETag,
            JsonSerializer.Serialize(remote), now, cancellationToken);
    }

    private static async Task<(bool Handled, bool Conflict)> HandleTransferredTaskPullAsync(
        Persistence.MeridianDeskDbContext db, ConnectedAccount account, TaskListSource list,
        IReadOnlyList<RecordTransferOperation> operations, RemoteTaskPayload remote,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var operation = operations.FirstOrDefault(candidate => candidate.RecordKind == TransferRecordKind.Task &&
            candidate.SourceAccountId == account.Id && IsActiveTransfer(candidate.State) &&
            TryDeserializeTransferSnapshot<TodoTask>(candidate.SnapshotJson) is { } sourceSnapshot &&
            sourceSnapshot.TaskListSourceId == list.Id && sourceSnapshot.ExternalTaskId == remote.ExternalTaskId);
        if (operation is null) return (false, false);
        var sourceSnapshotForVersion = TryDeserializeTransferSnapshot<TodoTask>(operation.SnapshotJson);
        return await FlagTransferSourceChangeAsync(db, operation, sourceSnapshotForVersion?.RemoteETag ?? operation.SourceRemoteVersion, remote.ETag,
            JsonSerializer.Serialize(remote), now, cancellationToken);
    }

    private static bool IsActiveTransfer(TransferOperationState state) =>
        state is TransferOperationState.Deferred or TransferOperationState.Validating or TransferOperationState.ReadyToApply or TransferOperationState.DestinationApplied or TransferOperationState.Conflict;

    private static async Task<(bool Handled, bool Conflict)> FlagTransferSourceChangeAsync(
        Persistence.MeridianDeskDbContext db, RecordTransferOperation operation, string? baselineVersion, string remoteVersion,
        string remoteSnapshotJson, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var expectedVersion = operation.SourceRemoteVersion ?? baselineVersion;
        var changed = !string.IsNullOrWhiteSpace(expectedVersion) &&
            !string.Equals(expectedVersion, remoteVersion, StringComparison.Ordinal);
        if (changed)
        {
            operation.State = TransferOperationState.Conflict;
            operation.RemoteSourceSnapshotJson = remoteSnapshotJson;
            operation.LastError = "A origem Google mudou durante a transferência. O pull foi retido; audite a origem antes de continuar.";
            operation.UpdatedAtUtc = now;
            await db.SaveChangesAsync(cancellationToken);
        }
        // While transfer owns the source identity, never reconcile the same remote item into
        // the local draft. A changed ETag remains available in the journal for audit.
        return (true, changed);
    }

    private static async Task<bool> ReconcileRemoteEventAsync(
        Persistence.MeridianDeskDbContext db,
        CalendarSource cal,
        RemoteEventPayload remote,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var ev = await db.ScheduleEvents.FirstOrDefaultAsync(
            e => e.CalendarSourceId == cal.Id && e.ExternalEventId == remote.ExternalEventId,
            cancellationToken);

        var remoteSnap = EventAuditSnapshot.FromRemote(remote);

        if (ev is null)
        {
            db.ScheduleEvents.Add(new ScheduleEvent
            {
                OwnerAccountId = cal.ConnectedAccountId,
                CalendarSourceId = cal.Id,
                ExternalEventId = remote.ExternalEventId,
                RecurringEventId = remote.RecurringEventId,
                RemoteETag = remote.ETag,
                BaseSnapshotJson = remoteSnap.Serialize(),
                Title = remote.Title,
                Description = remote.Description,
                Location = remote.Location,
                StartAtUtc = remote.StartAtUtc,
                EndAtUtc = remote.EndAtUtc,
                TimeZoneId = remote.TimeZoneId,
                IsAllDay = remote.IsAllDay,
                AllDayStartDate = remote.AllDayStartDate,
                AllDayEndDate = remote.AllDayEndDate,
                IsCancelled = remote.IsCancelled,
                SyncState = SyncState.Synced,
                UpdatedAtUtc = now
            });
            return false;
        }

        if (ev.SyncState is SyncState.Pending or SyncState.NeedsAttention &&
            !string.Equals(ev.RemoteETag, remote.ETag, StringComparison.Ordinal))
        {
            var localSnap = EventAuditSnapshot.FromEntity(ev);
            var diffs = EventAuditSnapshot.ComputeDiffs(localSnap, localSnap, remoteSnap);
            if (diffs.Count == 0)
            {
                ev.RemoteETag = remote.ETag;
                ev.BaseSnapshotJson = remoteSnap.Serialize();
                ev.RemoteConflictSnapshotJson = null;
                ev.RemoteConflictETag = null;
                ev.ConflictSummary = null;
                ev.SyncState = SyncState.Synced;
                return false;
            }

            ev.SyncState = SyncState.NeedsAttention;
            ev.RemoteConflictSnapshotJson = remoteSnap.Serialize();
            ev.RemoteConflictETag = remote.ETag;
            ev.ConflictSummary = "Compromisso alterado localmente e no Google Calendar. Edição local preservada.";
            return true;
        }

        if (ev.SyncState == SyncState.Synced && !string.Equals(ev.RemoteETag, remote.ETag, StringComparison.Ordinal))
        {
            ApplyEventSnapshot(ev, remoteSnap, now);
            ev.RemoteETag = remote.ETag;
            ev.BaseSnapshotJson = remoteSnap.Serialize();
        }
        else if (ev.SyncState == SyncState.Synced && string.IsNullOrWhiteSpace(ev.BaseSnapshotJson))
        {
            ev.BaseSnapshotJson = EventAuditSnapshot.FromEntity(ev).Serialize();
        }

        return false;
    }

    private static async Task<bool> ReconcileRemoteTaskAsync(
        Persistence.MeridianDeskDbContext db,
        TaskListSource list,
        RemoteTaskPayload remote,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var task = await db.TodoTasks.FirstOrDefaultAsync(
            t => t.TaskListSourceId == list.Id && t.ExternalTaskId == remote.ExternalTaskId,
            cancellationToken);

        var remoteSnap = TaskAuditSnapshot.FromRemote(remote);

        if (task is null)
        {
            db.TodoTasks.Add(new TodoTask
            {
                OwnerAccountId = list.ConnectedAccountId,
                TaskListSourceId = list.Id,
                ExternalTaskId = remote.ExternalTaskId,
                RemoteETag = remote.ETag,
                BaseSnapshotJson = remoteSnap.Serialize(),
                ListName = list.Name,
                Title = remote.Title,
                Notes = remote.Notes,
                DueDate = remote.DueDate,
                IsCompleted = remote.IsCompleted,
                CompletedAtUtc = remote.CompletedAtUtc,
                SyncState = SyncState.Synced,
                UpdatedAtUtc = now
            });
            return false;
        }

        if (task.SyncState is SyncState.Pending or SyncState.NeedsAttention &&
            !string.Equals(task.RemoteETag, remote.ETag, StringComparison.Ordinal))
        {
            var localSnap = TaskAuditSnapshot.FromEntity(task);
            var diffs = TaskAuditSnapshot.ComputeDiffs(localSnap, localSnap, remoteSnap);
            if (diffs.Count == 0)
            {
                task.RemoteETag = remote.ETag;
                task.BaseSnapshotJson = remoteSnap.Serialize();
                task.RemoteConflictSnapshotJson = null;
                task.RemoteConflictETag = null;
                task.ConflictSummary = null;
                task.SyncState = SyncState.Synced;
                return false;
            }

            task.SyncState = SyncState.NeedsAttention;
            task.RemoteConflictSnapshotJson = remoteSnap.Serialize();
            task.RemoteConflictETag = remote.ETag;
            task.ConflictSummary = "Tarefa alterada localmente e no Google Tasks. Edição local preservada.";
            return true;
        }

        if (task.SyncState == SyncState.Synced && !string.Equals(task.RemoteETag, remote.ETag, StringComparison.Ordinal))
        {
            ApplyTaskSnapshot(task, remoteSnap, now);
            task.RemoteETag = remote.ETag;
            task.BaseSnapshotJson = remoteSnap.Serialize();
        }
        else if (task.SyncState == SyncState.Synced && string.IsNullOrWhiteSpace(task.BaseSnapshotJson))
        {
            task.BaseSnapshotJson = TaskAuditSnapshot.FromEntity(task).Serialize();
        }

        return false;
    }

    private static void ApplyContactSnapshotToPerson(Person person, ContactAuditSnapshot snap, DateTimeOffset now)
    {
        person.FullName = string.IsNullOrWhiteSpace(snap.FullName) ? person.FullName : snap.FullName;
        person.Nickname = snap.Nickname;
        person.BirthdayMonth = snap.BirthdayMonth;
        person.BirthdayDay = snap.BirthdayDay;
        person.BirthdayYear = snap.BirthdayYear;
        person.Notes = snap.Notes;

        person.Phones.Clear();
        foreach (var p in snap.Phones)
        {
            var (norm, fix) = PhoneNormalizer.Normalize(p.Value);
            person.Phones.Add(new PersonPhone
            {
                PersonId = person.Id,
                RawNumber = p.Value,
                NormalizedE164 = norm,
                Label = p.Label,
                IsWhatsApp = string.Equals(p.Label, "Celular", StringComparison.OrdinalIgnoreCase),
                NeedsRegionCorrection = fix
            });
        }

        person.Emails.Clear();
        foreach (var e in snap.Emails)
        {
            person.Emails.Add(new PersonEmail
            {
                PersonId = person.Id,
                Email = e.Value,
                NormalizedEmail = PhoneNormalizer.NormalizeEmail(e.Value),
                Label = e.Label
            });
        }

        person.Addresses.Clear();
        foreach (var a in snap.Addresses)
        {
            person.Addresses.Add(new PersonAddress
            {
                PersonId = person.Id,
                AddressText = a.Value,
                Label = a.Label
            });
        }

        person.UpdatedAtUtc = now;
    }

    private static void ApplyEventSnapshot(ScheduleEvent ev, EventAuditSnapshot snap, DateTimeOffset now)
    {
        ev.Title = snap.Title;
        ev.Description = snap.Description;
        ev.Location = snap.Location;
        ev.StartAtUtc = snap.StartAtUtc;
        ev.EndAtUtc = snap.EndAtUtc;
        ev.TimeZoneId = snap.TimeZoneId;
        ev.IsAllDay = snap.IsAllDay;
        ev.AllDayStartDate = snap.AllDayStartDate;
        ev.AllDayEndDate = snap.AllDayEndDate;
        ev.IsCancelled = snap.IsCancelled;
        ev.UpdatedAtUtc = now;
    }

    private static void ApplyTaskSnapshot(TodoTask task, TaskAuditSnapshot snap, DateTimeOffset now)
    {
        task.Title = snap.Title;
        task.Notes = snap.Notes;
        task.DueDate = snap.DueDate;
        task.IsCompleted = snap.IsCompleted;
        task.CompletedAtUtc = snap.IsCompleted ? (task.CompletedAtUtc ?? now) : null;
        task.UpdatedAtUtc = now;
    }

    private static string? TryExtractTitleFromDeleteJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("Title", out var t))
            {
                return t.GetString();
            }
        }
        catch
        {
            // ignore
        }
        return null;
    }

    public sealed record DeleteRemoteRef(string ContainerExternalId, string ItemExternalId, string? Title = null);
}
