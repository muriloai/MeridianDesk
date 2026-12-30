using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Schedule;

namespace MeridianDesk.Core.Sync;

public static class PrivateVaultConstants
{
    public const string LocalVariantId = "local";
}

public sealed record PrivateVaultSyncResult(
    int ImportedOrMerged,
    int PendingUpload,
    IReadOnlyList<string> Conflicts,
    string? Notice)
{
    public bool HasConflicts => Conflicts.Count > 0;
}

public sealed record PrivateVaultInspectionReport(
    bool HasRemoteCopy,
    int RemoteSchemaVersion,
    string RemoteSeriesLabel,
    IReadOnlyList<string> RemoteHeadCommitIds,
    bool HasDivergentHeads,
    int LocalRecordCount,
    int RemoteRecordCount,
    int LocalPendingUploadCount,
    int RemotePendingApplyCount,
    IReadOnlyList<string> ConflictKeys,
    string? Notice)
{
    public bool HasConflicts => ConflictKeys.Count > 0;
}

public sealed record ManualCloudBackupInfo(
    string BackupId,
    string FileName,
    string KeyFileName,
    int SchemaVersion,
    string SeriesLabel,
    DateTimeOffset CreatedAtUtc,
    string Sha256,
    IReadOnlyList<string> IncludedDomains,
    int RecordCount,
    int PendingRecordCount);

public sealed record ManualCloudBackupRestorePreview(
    ManualCloudBackupInfo Backup,
    int LocalRecordCount,
    int BackupRecordCount,
    int NewRecordsInBackup,
    int ChangedRecordsInBackup,
    int LocalOnlyRecords,
    IReadOnlyList<string> IncludedDomains,
    IReadOnlyList<string> PendingOperationKeys);

public sealed record ManualCloudBackupPromoteResult(
    bool Promoted,
    string NewHeadCommitId,
    string NewGenerationId,
    string? PreservedPreviousBackupId,
    string? Message);

public sealed record DriveDeletionPreview(
    Guid AccountId,
    string Email,
    int TotalFiles,
    int ActiveStreamFiles,
    int ManualBackupFiles,
    int KeyAndManifestFiles,
    string RequiredConfirmationPhrase);

public sealed record DriveDeletionResult(
    bool Deleted,
    int FilesDeleted,
    string? Message);

public sealed record PrivateVaultConflictHead(string CommitId, string Label, DateTimeOffset CreatedAtUtc);

public sealed record PrivateVaultConflictAccount(Guid AccountId, string Email, string Summary);

public sealed record PrivateVaultStatus(
    Guid AccountId,
    bool BackupEnabled,
    bool RemoteArchiveExists,
    DateTimeOffset? LastLocalDownloadAtUtc,
    DateTimeOffset? LastPublishedAtUtc,
    DateTimeOffset? LatestRemoteSnapshotAtUtc,
    int PendingLocalRecords,
    int PendingDownloadRecords,
    int LocalRecordsWithBackupDisabled,
    string? Notice,
    DateTimeOffset? LastVerifiedAtUtc = null,
    string? CurrentRevision = null,
    string? LatestCommitId = null,
    string StatusLabel = "");

public sealed record PrivateVaultConflictVariant(
    string HeadCommitId,
    string Label,
    bool Exists,
    bool IsLocal,
    string PreviewText);

public sealed record PrivateVaultRecordConflict(
    string Key,
    string RecordType,
    string RecordId,
    string DisplayName,
    bool DomainSyncEnabled,
    IReadOnlyList<PrivateVaultConflictVariant> Variants);

public sealed record PrivateVaultConflictPreview(
    IReadOnlyList<PrivateVaultConflictHead> Heads,
    IReadOnlyList<PrivateVaultRecordConflict> Records,
    bool CanResolve,
    string? Notice);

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

public sealed record AccountRemovalReport(
    Guid AccountId,
    string Email,
    bool ContactsSyncEnabled,
    bool CalendarSyncEnabled,
    bool TasksSyncEnabled,
    bool PrivateBackupEnabled,
    bool DriveAppDataScopeGranted,
    int OwnedContacts,
    int PendingContacts,
    int OwnedEvents,
    int PendingEvents,
    int OwnedTasks,
    int PendingTasks,
    int MeridianOnlyRecords,
    int PendingPrivateRecords,
    int FocusTimeSegments,
    int PendingFocusTimeSegments,
    int PendingTransfers,
    int PendingOutboxItems,
    int PendingRecordDeletions)
{
    public int PendingCount =>
        PendingContacts + PendingEvents + PendingTasks + PendingFocusTimeSegments +
        PendingPrivateRecords + PendingTransfers + PendingOutboxItems + PendingRecordDeletions;
}

public sealed record AccountRemovalResult(
    bool Removed,
    bool NeedsDiscardConfirmation,
    AccountRemovalReport? Report,
    string? Message);

public sealed record TransferCancellationPreview(
    Guid OperationId,
    TransferOperationState State,
    bool LocalEditsWouldBeDiscarded,
    string OriginalSnapshotJson,
    string CurrentRecordJson,
    string Fingerprint);

public sealed record TransferActionResult(
    bool Succeeded,
    bool NeedsUserChoice,
    Guid? OperationId,
    string Message,
    IReadOnlyList<string>? MatchingHints = null);

public sealed record OAuthProfileSummary(
    Guid Id,
    string Name,
    string MaskedClientId,
    int ConnectedAccounts);

public sealed record AccountConnectionRequest(
    AccountProviderKind Provider,
    bool SyncContacts,
    bool SyncCalendar,
    bool SyncTasks,
    bool EnablePrivateVaultBackup = true,
    string ColorHex = "#2563EB",
    OAuthClientCredentials? PendingCredentials = null,
    Guid? OAuthProfileId = null);
