using MeridianDesk.Core.Common;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Sync;
using MeridianDesk.Core.Vault;

namespace MeridianDesk.Core.Ports;

// =========================================================================
// 1. Deployment & Portability Environment Seam
// =========================================================================

public enum DeploymentMode
{
    PortableZeroResidue = 0,
    Installed = 1
}

public sealed record AppDeploymentInfo(
    DeploymentMode Mode,
    string ExecutablePath,
    string DefaultVaultsDirectory,
    string? InstalledDirectory,
    string? ExistingInstalledVersion,
    bool IsRunningFromRemovableMedia);

public sealed record InstallResult(
    bool Succeeded,
    bool ReplacedPreviousVersion,
    string InstalledExecutablePath,
    string DefaultVaultsDirectory,
    string Message);

public interface IAppDeploymentEnvironment
{
    DeploymentMode Mode { get; }
    bool IsZeroResidueActive(string? activeVaultPath = null);
    bool IsRemovableMediaPath(string? path);
    AppDeploymentInfo GetInfo();
    string GetDefaultVaultsDirectory();
    IReadOnlyList<string> GetVaultDiscoveryDirectories(string? currentVaultPath = null);
    string GetVaultSelectionPreferencesPath();
    Task<InstallResult> InstallToUserAsync(bool replaceExistingIfNewer, CancellationToken cancellationToken = default);
    Task<Result> UninstallFromUserAsync(bool removeUserVaults = false, CancellationToken cancellationToken = default);
    Task<Result<string>> ImportVaultFileAsync(string sourceVaultPath, string? targetDirectory = null, CancellationToken cancellationToken = default);
}

// =========================================================================
// 2. Vault Inspection, Upgrade & Restore Seams (Public Pre-Login Safe)
// =========================================================================

public enum VaultInspectionStatus
{
    NotFound = 0,
    ValidCompatible = 1,
    NeedsUpgrade = 2,
    NewerThanApp = 3,
    NotMeridianVault = 4,
    CorruptedHeader = 5
}

public sealed record VaultInspectionResult(
    VaultInspectionStatus Status,
    string FilePath,
    string FileName,
    int FileSchemaVersion,
    string FileSeriesLabel,
    int AppSupportedSchemaVersion,
    string AppSeriesLabel,
    Guid? VaultId,
    DateTimeOffset? LastDataWriteAtUtc,
    DateTimeOffset? CreatedAtUtc,
    string? UiLanguage,
    long FileSizeBytes,
    string? ErrorMessage = null,
    string? CurrencyCode = null,
    string? DefaultPhoneCountryCode = null,
    string? DisplayName = null,
    ushort? ContainerFormatVersion = null,
    string? MinAppVersion = null);

public sealed record VaultBackupDiscoveryItem(
    string FilePath,
    string FileName,
    bool IsBackupFile,
    bool IsValidMeridianFile,
    Guid? VaultId,
    int SchemaVersion,
    string SeriesLabel,
    DateTimeOffset? LastDataWriteAtUtc,
    long FileSizeBytes,
    bool IsCompatibleWithCurrentApp,
    bool NeedsUpgradeInCurrentApp,
    bool IsNewerThanCurrentApp,
    string? ComparisonSummary,
    ushort? ContainerFormatVersion = null,
    string? MinAppVersion = null,
    DateTimeOffset? CreatedAtUtc = null,
    string? DisplayName = null,
    VaultInspectionStatus InspectionStatus = VaultInspectionStatus.NotFound,
    string? InspectionErrorMessage = null,
    VaultBackupComparisonKind ComparisonKind = VaultBackupComparisonKind.NotCompared)
{
    public string RecognizableVaultId => VaultId is { } id ? id.ToString("N")[..8] : "—";
}

public enum VaultBackupComparisonKind
{
    NotCompared = 0,
    SameTimestamp = 1,
    OlderThanPrincipal = 2,
    NewerThanPrincipal = 3,
    DifferentLineage = 4,
    TimestampUnavailable = 5,
    InvalidFile = 6
}

public enum VaultRecordComparisonDomain
{
    Contacts = 0,
    Events = 1,
    Tasks = 2,
    Focus = 3,
    Finance = 4,
    Subscriptions = 5,
    Notes = 6,
    Alerts = 7,
    ChangeHistory = 8
}

public sealed record VaultRecordComparisonGroup(
    VaultRecordComparisonDomain Domain,
    int PrincipalRecordCount,
    int SourceRecordCount,
    int IdenticalRecords,
    int ChangedRecords,
    int PrincipalOnlyRecords,
    int SourceOnlyRecords,
    int PossibleDuplicateSourceRecords);

public sealed record VaultRecordComparisonReport(
    Guid PrincipalVaultId,
    Guid SourceVaultId,
    DateTimeOffset? PrincipalLastDataWriteAtUtc,
    DateTimeOffset? SourceLastDataWriteAtUtc,
    IReadOnlyList<VaultRecordComparisonGroup> Groups,
    string PrincipalDisplayName = "",
    string PrincipalFilePath = "",
    string SourceDisplayName = "",
    string SourceFilePath = "");

public sealed record VaultDiscoveryReport(
    IReadOnlyList<VaultBackupDiscoveryItem> MainVaults,
    IReadOnlyList<VaultBackupDiscoveryItem> BackupFiles);

public sealed record VaultSelectionReference(string FilePath, Guid ExpectedVaultId);

public interface IVaultSelectionPreferences
{
    VaultSelectionReference? GetSelectedVault();
    IReadOnlyList<VaultSelectionReference> GetPinnedVaults();
    void SetSelectedVault(VaultSelectionReference reference);
    void PinVault(VaultSelectionReference reference);
    bool UnpinVault(VaultSelectionReference reference);
    bool ReplacePinnedVault(VaultSelectionReference previous, VaultSelectionReference replacement);
}

public enum VaultUpgradePhase
{
    ValidatingPassword = 0,
    CreatingAndVerifyingBackup = 1,
    MigratingSchema = 2,
    AuditingIntegrity = 3,
    ActivatingNewVault = 4,
    Completed = 5
}

public sealed record VaultUpgradeProgress(VaultUpgradePhase Phase, string Message);

public sealed record VaultUpgradeCollisionPreview(
    VaultInspectionResult Source,
    VaultInspectionResult Destination,
    bool DestinationExists,
    string? DestinationSha256,
    bool DestinationChangedSinceReview = false)
{
    public string SourceDisplayName =>
        string.IsNullOrWhiteSpace(Source.DisplayName) ? Source.FileName : Source.DisplayName!;

    public string DestinationDisplayName =>
        string.IsNullOrWhiteSpace(Destination.DisplayName) ? Destination.FileName : Destination.DisplayName!;

    public VaultPromotionConfirmation ToConfirmation() =>
        new(Destination.FilePath, DestinationExists, DestinationSha256);
}

public sealed record VaultPromotionConfirmation(
    string DestinationPath,
    bool DestinationExists,
    string? DestinationSha256);

public sealed record VaultUpgradeResult(
    bool Succeeded,
    string? NewVaultFilePath,
    string? SiblingBackupFilePath,
    int FromSchemaVersion,
    int ToSchemaVersion,
    string? FromSeriesLabel,
    string? ToSeriesLabel,
    int VerifiedTableCount,
    string? ErrorMessage,
    VaultUpgradeCollisionPreview? CollisionPreview = null,
    string? DestinationBackupFilePath = null);

public sealed record VaultRestoreResult(
    bool Succeeded,
    bool RequiresUpgrade,
    string? RestoredVaultFilePath,
    int SchemaVersion,
    string? SeriesLabel,
    DateTimeOffset? LastDataWriteAtUtc,
    string? ErrorMessage);

public sealed record VaultSchemaHistoryEntry(
    long Id,
    int FromSchemaVersion,
    int ToSchemaVersion,
    string SeriesLabel,
    string AppVersion,
    string EngineUsed,
    string StepKey,
    DateTimeOffset AppliedAtUtc,
    long DurationMs,
    int VerifiedTablesCount,
    string SchemaSignatureSha256);

public interface IVaultInspector
{
    VaultInspectionResult InspectFile(string filePath);
    VaultDiscoveryReport DiscoverAroundApplication(IEnumerable<string> searchDirectories, string? principalVaultFilePath = null);
    VaultBackupDiscoveryItem InspectBackupAgainstPrincipal(string backupFilePath, string? principalVaultFilePath = null);
    bool TryVerifyCredentialsReadOnly(string filePath, string passwordOrRecoveryKey, bool isRecoveryKey, out byte[]? masterKey);
}

public interface IVaultUpgrader
{
    int CurrentSchemaVersion { get; }
    string CurrentSeriesLabel { get; }
    Task<VaultUpgradeResult> UpgradeVaultAsync(
        string sourceVaultFilePath,
        string secret,
        bool isRecoveryKey,
        IProgress<VaultUpgradeProgress>? progress = null,
        CancellationToken cancellationToken = default,
        VaultPromotionConfirmation? promotionConfirmation = null);

    Task<VaultUpgradeCollisionPreview?> PreviewUpgradeCollisionAsync(
        string sourceVaultFilePath,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<VaultUpgradeCollisionPreview?>(null);

    Task<VaultRestoreResult> RestoreFromBackupAsync(
        string backupFilePath,
        string destinationDirectory,
        string? secret = null,
        bool isRecoveryKey = false,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Public pre-login facade exposed to VaultGateViewModel.
/// Contains zero access to unlocked database contexts, OAuth tokens, or restricted settings.
/// </summary>
public interface IVaultGateFacade
{
    VaultPaths CurrentPaths { get; }
    bool VaultExists { get; }
    VaultInspectionResult InspectCurrent();
    VaultInspectionResult InspectFile(string filePath);
    VaultDiscoveryReport DiscoverVaultsAndBackups();
    VaultBackupDiscoveryItem InspectBackupAgainstPrincipal(string backupFilePath)
    {
        var inspected = InspectFile(backupFilePath);
        return new VaultBackupDiscoveryItem(
            inspected.FilePath,
            inspected.FileName,
            IsBackupFile: true,
            IsValidMeridianFile: inspected.Status is VaultInspectionStatus.ValidCompatible
                or VaultInspectionStatus.NeedsUpgrade
                or VaultInspectionStatus.NewerThanApp,
            inspected.VaultId,
            inspected.FileSchemaVersion,
            string.IsNullOrWhiteSpace(inspected.FileSeriesLabel) ? "-" : inspected.FileSeriesLabel,
            inspected.LastDataWriteAtUtc,
            inspected.FileSizeBytes,
            inspected.Status == VaultInspectionStatus.ValidCompatible,
            inspected.Status == VaultInspectionStatus.NeedsUpgrade,
            inspected.Status == VaultInspectionStatus.NewerThanApp,
            ComparisonSummary: null,
            ContainerFormatVersion: inspected.ContainerFormatVersion,
            MinAppVersion: inspected.MinAppVersion,
            CreatedAtUtc: inspected.CreatedAtUtc,
            DisplayName: inspected.DisplayName,
            InspectionStatus: inspected.Status,
            InspectionErrorMessage: inspected.ErrorMessage);
    }
    Task<Result<VaultRecordComparisonReport>> CompareVaultRecordsAsync(
        Guid expectedPrincipalVaultId,
        string principalSecret,
        bool principalUsesRecoveryKey,
        string sourceVaultFilePath,
        Guid expectedSourceVaultId,
        string sourceSecret,
        bool sourceUsesRecoveryKey,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(Result<VaultRecordComparisonReport>.Fail(Strings.Gate_CompareUnavailable));
    void SelectVaultPath(VaultPaths paths);
    Task<Result<string>> CreateVaultAsync(string password, string? vaultName = null, Argon2Parameters? kdfOverride = null, string? uiLanguage = null, string? currencyCode = null, string? defaultPhoneCountryCode = null, CancellationToken cancellationToken = default);
    Task<Result> UnlockWithPasswordAsync(string password, CancellationToken cancellationToken = default);
    Task<Result> UnlockWithRecoveryKeyAsync(string recoveryKey, string newPassword, Argon2Parameters? kdfOverride = null, CancellationToken cancellationToken = default);
    Task<VaultUpgradeResult> UpgradeAndOpenAsync(
        string sourceVaultPath,
        string secret,
        bool isRecoveryKey,
        IProgress<VaultUpgradeProgress>? progress = null,
        CancellationToken cancellationToken = default,
        VaultPromotionConfirmation? promotionConfirmation = null);
    Task<VaultUpgradeCollisionPreview?> PreviewUpgradeCollisionAsync(
        string sourceVaultPath,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<VaultUpgradeCollisionPreview?>(null);
    Task<VaultRestoreResult> RestoreBackupAsync(string backupFilePath, string? secret = null, bool isRecoveryKey = false, CancellationToken cancellationToken = default);
}

/// <summary>
/// Restricted post-login session capability exposed only inside authenticated workspace flows.
/// </summary>
public interface IUnlockedVaultSession
{
    string ProtectSecret(string plaintext, string purpose);
    string? UnprotectSecret(string? protectedValue, string purpose);
    Task<IReadOnlyList<VaultSchemaHistoryEntry>> GetSchemaHistoryAsync(CancellationToken cancellationToken = default);
    Task<Result> ChangePasswordAsync(string currentPassword, string newPassword, Argon2Parameters? kdfOverride = null, CancellationToken cancellationToken = default);
    Task<Result<string>> CreateEncryptedBackupAsync(string? destinationDirectory = null, CancellationToken cancellationToken = default);
    void LockUi();
    void CloseVault();
}

// =========================================================================
// 3. Versioned Canonical Record Codec Seam
// =========================================================================

public interface IRecordVersionedCodec
{
    int CurrentPayloadSchemaVersion { get; }
    string SerializeEntity(object entity, int? targetSchemaVersion = null);
    T? DeserializeEntity<T>(string json, int payloadSchemaVersion = 1) where T : class;
    string NormalizeCanonicalJson(string json, params string[] propertiesToStrip);
}

// =========================================================================
// 4. Remote Account & Compatibility Probe Seams (Provider-Agnostic)
// =========================================================================

public enum SyncHealthStatus
{
    Unknown = 0,
    Healthy = 1,
    Offline = 2,
    RequiresAppUpdate = 3,
    RemoteSchemaNewer = 4,
    RemoteNeedsUpgrade = 5
}

public sealed record RemoteCloudBackupInfo(
    int SchemaVersion,
    string SeriesLabel,
    string BackupFileName,
    string? SourceCommitId,
    string Sha256,
    DateTimeOffset CreatedAtUtc);

public sealed record RemoteCompatibilityResult(
    SyncHealthStatus Status,
    int? RemoteSchemaVersion,
    string? RemoteSeriesLabel,
    DateTimeOffset? LastRemoteWriteAtUtc,
    string? Message,
    bool CanReadFrozenCloudBackup = false,
    RemoteCloudBackupInfo? LatestCompatibleBackup = null);

public sealed record RemoteUpgradePreview(
    Guid AccountId,
    string AccountEmail,
    int FromRemoteSchemaVersion,
    string FromSeriesLabel,
    int ToRemoteSchemaVersion,
    string ToSeriesLabel,
    int LocalRecordsCount,
    int RemoteRecordsCount,
    string CloudBackupFileName);

public interface IRemoteCompatibilityProbe
{
    AccountProviderKind Provider { get; }
    Task<RemoteCompatibilityResult> CheckPreConnectCompatibilityAsync(CancellationToken cancellationToken = default);
    Task<RemoteCompatibilityResult> CheckAccountCompatibilityAsync(Guid accountId, CancellationToken cancellationToken = default);
}

public interface IRemoteAccountFacade
{
    Task<RemoteCompatibilityResult> CheckPreConnectAsync(AccountProviderKind provider, CancellationToken cancellationToken = default);
    Task<IReadOnlyDictionary<Guid, RemoteCompatibilityResult>> CheckAllConnectedAccountsAsync(CancellationToken cancellationToken = default);
    Task<RemoteUpgradePreview?> PreviewRemoteUpgradeAsync(Guid accountId, CancellationToken cancellationToken = default);
    Task<PrivateVaultSyncResult> UpgradeRemoteAccountAsync(Guid accountId, CancellationToken cancellationToken = default);
    Task<PrivateVaultSyncResult> ImportCompatibleCloudBackupLocallyAsync(Guid accountId, CancellationToken cancellationToken = default);
}
