using MeridianDesk.Core.Common;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Sync;

namespace MeridianDesk.Core.Ports;

/// <summary>
/// Common provider identity implemented by segregated account provider capabilities.
/// </summary>
public interface IAccountProviderCapability
{
    AccountProviderKind Provider { get; }
}

/// <summary>
/// Synchronization, audit, and conflict-resolution capability for an account provider.
/// </summary>
public interface IAccountSyncProvider : IAccountProviderCapability
{

    bool TryParseClientSecretsJson(string json, out string clientId, out string? clientSecret);

    Task<Result<ConnectedAccount>> ConnectAccountAsync(
        AccountConnectionRequest request,
        CancellationToken cancellationToken = default);

    Task RemoveOAuthCredentialsAsync(CancellationToken cancellationToken = default);

    Task<AccountSyncReport> SyncSingleAccountAsync(
        Guid accountId,
        CancellationToken cancellationToken = default);

    Task<AccountSyncReport> SyncDomainForAccountAsync(
        Guid accountId,
        SyncAuditDomainKind domain,
        CancellationToken cancellationToken = default);

    Task<AccountSyncReport> CheckAccountCloudUpdatesOnlyAsync(
        Guid accountId,
        CancellationToken cancellationToken = default);

    Task<AccountSyncReport> SyncContactsForAccountAsync(
        Guid accountId,
        bool pushUnlinkedLocals = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes pull or full sync assuming the caller already holds <see cref="AccountOperationCoordinator"/> lock for <paramref name="accountId"/>.
    /// </summary>
    Task<AccountSyncReport> SyncSingleAccountUnderLockAsync(
        Guid accountId,
        bool pullOnly,
        SyncAuditDomainKind? domainFilter = null,
        CancellationToken cancellationToken = default);

    Task<SyncAuditOverview> BuildAuditOverviewAsync(
        Guid accountId,
        CancellationToken cancellationToken = default);

    Task<SyncAuditOverview> BuildProviderAuditOverviewAsync(
        CancellationToken cancellationToken = default);

    Task<Result> ResolveConflictKeepLocalAsync(
        SyncAuditDomainKind domain,
        Guid entityId,
        Guid accountId,
        CancellationToken cancellationToken = default);

    Task<Result> ResolveConflictUseRemoteAsync(
        SyncAuditDomainKind domain,
        Guid entityId,
        Guid accountId,
        CancellationToken cancellationToken = default);

    Task<Result> ResolveConflictMergeAsync(
        SyncAuditDomainKind domain,
        Guid entityId,
        Guid accountId,
        CancellationToken cancellationToken = default);

    Task<Result> RevertLocalChangesToBaseAsync(
        SyncAuditDomainKind domain,
        Guid entityId,
        Guid accountId,
        CancellationToken cancellationToken = default);

    Task<Result> SetContactExcludeFromSyncAsync(
        Guid personId,
        bool exclude,
        CancellationToken cancellationToken = default);

    Task<Result> PushSingleAuditEntryAsync(
        SyncAuditEntry entry,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Remote record deletion review capability for an account provider.
/// </summary>
public interface IAccountRecordDeletionProvider : IAccountProviderCapability
{
    Task<RecordDeletionReview?> BeginRecordDeletionAsync(
        TransferRecordKind kind,
        Guid recordId,
        CancellationToken cancellationToken = default);

    Task<RecordDeletionReview?> RefreshRecordDeletionAsync(
        Guid operationId,
        CancellationToken cancellationToken = default);

    Task<RecordDeletionReview?> AcceptRemoteVersionForDeletionAsync(
        Guid operationId,
        string confirmationFingerprint,
        CancellationToken cancellationToken = default);

    Task<RecordDeletionReview?> ConfirmRecordDeletionAsync(
        Guid operationId,
        string confirmationFingerprint,
        CancellationToken cancellationToken = default);

    Task CancelRecordDeletionAsync(
        Guid operationId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Encrypted private archive synchronization capability for an account provider.
/// </summary>
public interface IPrivateVaultBackupProvider : IAccountProviderCapability
{
    Task<PrivateVaultConflictPreview> GetPrivateVaultConflictPreviewAsync(
        Guid accountId,
        CancellationToken cancellationToken = default);

    Task<PrivateVaultStatus> GetPrivateVaultStatusAsync(
        Guid accountId,
        CancellationToken cancellationToken = default);

    Task<PrivateVaultInspectionReport> InspectPrivateVaultAsync(
        Guid accountId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new PrivateVaultInspectionReport(false, 1, "v1.0", [], false, 0, 0, 0, 0, [], null));

    Task<ManualCloudBackupInfo> CreateManualCloudBackupAsync(
        Guid accountId,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<IReadOnlyList<ManualCloudBackupInfo>> ListManualCloudBackupsAsync(
        Guid accountId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ManualCloudBackupInfo>>([]);

    Task<bool> DeleteManualCloudBackupAsync(
        Guid accountId,
        string backupId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    Task<ManualCloudBackupRestorePreview> PreviewManualCloudBackupRestoreAsync(
        Guid accountId,
        string backupId,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<PrivateVaultSyncResult> RestoreManualCloudBackupLocallyAsync(
        Guid accountId,
        string backupId,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<ManualCloudBackupPromoteResult> PromoteManualCloudBackupToActiveAsync(
        Guid accountId,
        string backupId,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<DriveDeletionPreview> PreviewFullDriveDeletionAsync(
        Guid accountId,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<DriveDeletionResult> DeleteAllMeridianDriveDataAsync(
        Guid accountId,
        string typedConfirmationPhrase,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<PrivateVaultSyncResult> SyncPrivateVaultNowAsync(
        Guid accountId,
        CancellationToken cancellationToken = default);

    Task<int> ResolvePrivateVaultConflictsAsync(
        Guid accountId,
        IReadOnlyDictionary<string, string> selections,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Provider-specific integration plugin registered per <see cref="AccountProviderKind"/>.
/// Combines sync, deletion review, and private backup capabilities while allowing callers
/// to depend on segregated capability interfaces.
/// </summary>
public interface IAccountProviderIntegration :
    IAccountSyncProvider,
    IAccountRecordDeletionProvider,
    IPrivateVaultBackupProvider
{
}

/// <summary>
/// Provider-agnostic sync, audit, conflict resolution, and deletion facade consumed by UI/ViewModels.
/// </summary>
public interface IAccountSyncService
{
    bool TryParseClientSecretsJson(
        AccountProviderKind provider,
        string json,
        out string clientId,
        out string? clientSecret);

    Task<Result<ConnectedAccount>> ConnectAccountAsync(
        AccountConnectionRequest request,
        CancellationToken cancellationToken = default);

    Task RemoveOAuthCredentialsAsync(
        AccountProviderKind provider = AccountProviderKind.Google,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AccountSyncReport>> SyncAllAccountsAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AccountSyncReport>> SyncDomainAsync(
        SyncAuditDomainKind domain,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AccountSyncReport>> CheckCloudUpdatesOnlyAsync(CancellationToken cancellationToken = default);

    Task<AccountSyncReport> SyncSingleAccountAsync(
        Guid accountId,
        CancellationToken cancellationToken = default);

    Task<AccountSyncReport> SyncDomainForAccountAsync(
        Guid accountId,
        SyncAuditDomainKind domain,
        CancellationToken cancellationToken = default);

    Task<AccountSyncReport> CheckAccountCloudUpdatesOnlyAsync(
        Guid accountId,
        CancellationToken cancellationToken = default);

    Task<AccountSyncReport> SyncContactsForAccountAsync(
        Guid accountId,
        bool pushUnlinkedLocals = false,
        CancellationToken cancellationToken = default);

    Task<SyncAuditOverview> BuildAuditOverviewAsync(CancellationToken cancellationToken = default);

    Task<SyncAuditOverview> BuildAuditOverviewAsync(
        Guid accountId,
        CancellationToken cancellationToken = default);

    Task<Result> ResolveConflictKeepLocalAsync(
        SyncAuditDomainKind domain,
        Guid entityId,
        Guid accountId,
        CancellationToken cancellationToken = default);

    Task<Result> ResolveConflictUseRemoteAsync(
        SyncAuditDomainKind domain,
        Guid entityId,
        Guid accountId,
        CancellationToken cancellationToken = default);

    Task<Result> ResolveConflictMergeAsync(
        SyncAuditDomainKind domain,
        Guid entityId,
        Guid accountId,
        CancellationToken cancellationToken = default);

    Task<Result> RevertLocalChangesToBaseAsync(
        SyncAuditDomainKind domain,
        Guid entityId,
        Guid accountId,
        CancellationToken cancellationToken = default);

    Task<Result> SetContactExcludeFromSyncAsync(
        Guid personId,
        bool exclude,
        CancellationToken cancellationToken = default);

    Task<Result> PushSingleAuditEntryAsync(
        SyncAuditEntry entry,
        CancellationToken cancellationToken = default);

    Task<RecordDeletionReview?> BeginRecordDeletionAsync(
        TransferRecordKind kind,
        Guid recordId,
        CancellationToken cancellationToken = default);

    Task<RecordDeletionReview?> RefreshRecordDeletionAsync(
        Guid operationId,
        CancellationToken cancellationToken = default);

    Task<RecordDeletionReview?> AcceptRemoteVersionForDeletionAsync(
        Guid operationId,
        string confirmationFingerprint,
        CancellationToken cancellationToken = default);

    Task<RecordDeletionReview?> ConfirmRecordDeletionAsync(
        Guid operationId,
        string confirmationFingerprint,
        CancellationToken cancellationToken = default);

    Task CancelRecordDeletionAsync(
        Guid operationId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<PrivateVaultConflictAccount>> GetPrivateVaultConflictAccountsAsync(CancellationToken cancellationToken = default);

    Task<PrivateVaultConflictPreview> GetPrivateVaultConflictPreviewAsync(
        Guid accountId,
        CancellationToken cancellationToken = default);

    Task<PrivateVaultStatus> GetPrivateVaultStatusAsync(
        Guid accountId,
        CancellationToken cancellationToken = default);

    Task<PrivateVaultInspectionReport> InspectPrivateVaultAsync(
        Guid accountId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new PrivateVaultInspectionReport(false, 1, "v1.0", [], false, 0, 0, 0, 0, [], null));

    Task<ManualCloudBackupInfo> CreateManualCloudBackupAsync(
        Guid accountId,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<IReadOnlyList<ManualCloudBackupInfo>> ListManualCloudBackupsAsync(
        Guid accountId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ManualCloudBackupInfo>>([]);

    Task<bool> DeleteManualCloudBackupAsync(
        Guid accountId,
        string backupId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    Task<ManualCloudBackupRestorePreview> PreviewManualCloudBackupRestoreAsync(
        Guid accountId,
        string backupId,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<PrivateVaultSyncResult> RestoreManualCloudBackupLocallyAsync(
        Guid accountId,
        string backupId,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<ManualCloudBackupPromoteResult> PromoteManualCloudBackupToActiveAsync(
        Guid accountId,
        string backupId,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<DriveDeletionPreview> PreviewFullDriveDeletionAsync(
        Guid accountId,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<DriveDeletionResult> DeleteAllMeridianDriveDataAsync(
        Guid accountId,
        string typedConfirmationPhrase,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    Task<PrivateVaultSyncResult> SyncPrivateVaultNowAsync(
        Guid accountId,
        CancellationToken cancellationToken = default);

    Task<int> ResolvePrivateVaultConflictsAsync(
        Guid accountId,
        IReadOnlyDictionary<string, string> selections,
        CancellationToken cancellationToken = default);
}

public interface IAccountRemovalService
{
    Task<AccountRemovalReport?> PreviewAsync(Guid accountId, CancellationToken cancellationToken = default);

    Task<AccountRemovalResult> RemoveLocallyAsync(
        Guid accountId,
        bool discardPending = false,
        AccountRemovalReport? approvedReport = null,
        CancellationToken cancellationToken = default);
}

public interface IRecordTransferService
{
    Task<TransferActionResult> StartDeferredAsync(
        TransferRecordKind kind,
        Guid recordId,
        Guid? destinationAccountId,
        Guid? destinationContainerId,
        CancellationToken cancellationToken = default);

    Task<TransferActionResult> StartOnlineAsync(
        TransferRecordKind kind,
        Guid recordId,
        Guid? destinationAccountId,
        Guid? destinationContainerId,
        bool proceedDespitePossibleDuplicate = false,
        CancellationToken cancellationToken = default);

    Task<TransferActionResult> CompleteOnlineAsync(
        Guid operationId,
        bool proceedDespitePossibleDuplicate = false,
        CancellationToken cancellationToken = default);

    Task<TransferCancellationPreview> PreviewCancellationAsync(
        Guid operationId,
        CancellationToken cancellationToken = default);

    Task<TransferActionResult> CancelAsync(
        Guid operationId,
        bool discardEditedDestinationData = false,
        string? expectedPreviewFingerprint = null,
        CancellationToken cancellationToken = default);
}

public interface IOAuthProfileService
{
    Task<IReadOnlyList<OAuthProfileSummary>> ListAsync(CancellationToken cancellationToken = default);

    Task<OAuthProfileSummary> SaveAsync(
        string name,
        OAuthClientCredentials credentials,
        CancellationToken cancellationToken = default);

    Task RenameAsync(Guid profileId, string name, CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid profileId, CancellationToken cancellationToken = default);

    Task<OAuthClientCredentials> GetCredentialsAsync(Guid profileId, CancellationToken cancellationToken = default);
}

public interface IPrivateVaultPendingTracker
{
    Task<int> CountLocalPendingRecordsAsync(Guid accountId, CancellationToken cancellationToken = default);
}
