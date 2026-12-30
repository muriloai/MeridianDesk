using MeridianDesk.Core.People;

namespace MeridianDesk.Core.Sync;

/// <summary>
/// OAuth client configuration shared by the Google accounts of one person.
/// </summary>
public sealed class GoogleOAuthProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string EncryptedClientId { get; set; } = string.Empty;
    public string? EncryptedClientSecret { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

/// <summary>
/// Local cursor for the encrypted Meridian-only appDataFolder copy.
/// </summary>
public sealed class PrivateVaultSyncState
{
    public Guid ConnectedAccountId { get; set; }
    public string? RemoteFileId { get; set; }
    public string? KeyFileId { get; set; }
    public Guid? KeyId { get; set; }
    public Guid? LocalDeviceId { get; set; }
    public string? RemoteRevision { get; set; }
    /// <summary>
    /// Account encryption key protected by the local vault key.
    /// </summary>
    public string? EncryptedAccountKey { get; set; }
    /// <summary>
    /// Last fully acknowledged record map, used for three-way reconciliation.
    /// </summary>
    public string? LastKnownSnapshotJson { get; set; }
    public string? LastKnownCommitIdsJson { get; set; }
    public string? RemoteConflictSnapshotJson { get; set; }
    public string? ConflictSummary { get; set; }
    public DateTimeOffset? LastDownloadedAtUtc { get; set; }
    public DateTimeOffset? LastUploadedAtUtc { get; set; }
    public int RemoteSchemaVersion { get; set; } = 1;
    public string? LastAcceptedSegmentGenerationId { get; set; }
    public DateTimeOffset? LastSyncedWriteAtUtc { get; set; }
    public string? LastError { get; set; }
}

public enum TransferRecordKind { Contact = 0, Event = 1, Task = 2, Finance = 3, Subscription = 4, Note = 5 }
public enum TransferOperationState { Deferred = 0, Validating = 1, ReadyToApply = 2, DestinationApplied = 3, Conflict = 4, Completed = 5, Cancelled = 6, Failed = 7 }

/// <summary>
/// Durable owner-change journal. SnapshotJson is the exact local state to restore on cancellation;
/// remote side effects are advanced one idempotent step at a time.
/// </summary>
public sealed class RecordTransferOperation
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public TransferRecordKind RecordKind { get; set; }
    public Guid RecordId { get; set; }
    public Guid? SourceAccountId { get; set; }
    public Guid? DestinationAccountId { get; set; }
    public Guid? DestinationContainerId { get; set; }
    public TransferOperationState State { get; set; } = TransferOperationState.Deferred;
    public Guid IdempotencyKey { get; set; } = Guid.NewGuid();
    public string SnapshotJson { get; set; } = "{}";
    /// <summary>
    /// Immutable encrypted-vault representation of private source records at transfer start.
    /// </summary>
    public string? SourceBundleJson { get; set; }
    /// <summary>
    /// Current owner-remapped private data checkpoint used by transfer retry and cancellation preview.
    /// </summary>
    public string? DestinationBundleJson { get; set; }
    public string? DestinationSnapshotJson { get; set; }
    public string? SourceRemoteVersion { get; set; }
    public string? RemoteSourceSnapshotJson { get; set; }
    public string? DestinationRemoteRecordId { get; set; }
    public string? DestinationRemoteVersion { get; set; }
    public bool SourceDeleteConfirmed { get; set; }
    /// <summary>
    /// Persisted before the first source deletion request, protecting cancel from an ambiguous response.
    /// </summary>
    public DateTimeOffset? SourceDeleteAttemptedAtUtc { get; set; }
    /// <summary>
    /// Timestamp persisted before the first destination mutation attempt.
    /// </summary>
    public DateTimeOffset? DestinationApplyAttemptedAtUtc { get; set; }
    public int DestinationApplyAttemptCount { get; set; }
    /// <summary>
    /// Remote candidate IDs observed before the first create, used only to exclude pre-existing matches on retry.
    /// </summary>
    public string? DestinationCandidatesBeforeApplyJson { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public DateTimeOffset? CompletedAtUtc { get; set; }
}

public enum GoogleRecordDeletionState
{
    AwaitingCloudReview = 0,
    NeedsRestoreConfirmation = 1,
    NeedsFinalConfirmation = 2,
    PendingConnectivity = 3,
    RemoteResultUnknown = 4,
    BlockedByTransfer = 5,
    Completed = 6,
    Cancelled = 7
}

public sealed record RecordDeletionReview(
    Guid OperationId,
    TransferRecordKind RecordKind,
    Guid RecordId,
    Guid ConnectedAccountId,
    string Title,
    GoogleRecordDeletionState State,
    string ConfirmationFingerprint,
    IReadOnlyList<SyncFieldDiff> Differences,
    string Message)
{
    public bool NeedsRestoreConfirmation => State == GoogleRecordDeletionState.NeedsRestoreConfirmation;
    public bool NeedsFinalConfirmation => State == GoogleRecordDeletionState.NeedsFinalConfirmation;
    public bool IsPending => State is GoogleRecordDeletionState.PendingConnectivity or GoogleRecordDeletionState.RemoteResultUnknown or GoogleRecordDeletionState.BlockedByTransfer;
    public bool IsComplete => State == GoogleRecordDeletionState.Completed;
}

/// <summary>
/// Durable local intent to remove a Google-native record after a fresh review.
/// </summary>
public sealed class GoogleRecordDeletionOperation
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public TransferRecordKind RecordKind { get; set; }
    public Guid RecordId { get; set; }
    public Guid ConnectedAccountId { get; set; }
    public string ContainerExternalId { get; set; } = string.Empty;
    public string ExternalRecordId { get; set; } = string.Empty;
    public string? BaseSnapshotJson { get; set; }
    public string LocalSnapshotJson { get; set; } = "{}";
    public string? ExpectedRemoteSnapshotJson { get; set; }
    public string? ExpectedRemoteETag { get; set; }
    public string? ConfirmationFingerprint { get; set; }
    public SyncState OriginalSyncState { get; set; } = SyncState.Synced;
    public string? OriginalConflictSummary { get; set; }
    public GoogleRecordDeletionState State { get; set; } = GoogleRecordDeletionState.AwaitingCloudReview;
    public int AttemptCount { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public DateTimeOffset? CompletedAtUtc { get; set; }
}

public enum ChangeHistoryKind { Created = 0, Updated = 1, Deleted = 2, ConflictDiscarded = 3, Transfer = 4 }

/// <summary>
/// One-month recovery history for Meridian record changes.
/// </summary>
public sealed class ChangeHistoryEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? OwnerAccountId { get; set; }
    public TransferRecordKind RecordKind { get; set; }
    public Guid RecordId { get; set; }
    public ChangeHistoryKind ChangeKind { get; set; }
    public string? ChangeOrigin { get; set; }
    public string SnapshotJson { get; set; } = "{}";
    public int PayloadSchemaVersion { get; set; } = 1;
    public DateTimeOffset OccurredAtUtc { get; set; }
    public DateTimeOffset ExpiresAtUtc { get; set; }
}
