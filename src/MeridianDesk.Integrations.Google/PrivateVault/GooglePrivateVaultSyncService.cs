using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Focus;
using MeridianDesk.Core.Notes;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Subscriptions;
using MeridianDesk.Core.Sync;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Sync;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Integrations.Google;

/// <summary>
/// Synchronizes Meridian-only records as one encrypted, account-owned archive in Drive appDataFolder.
/// Native Contacts, Calendar and Tasks are deliberately excluded.
/// </summary>
public sealed class GooglePrivateVaultSyncService(
    IGooglePrivateVaultDrivePort drivePort,
    IVaultSession vaultSession,
    TimeProvider timeProvider,
    IRecordVersionedCodec? recordCodec = null,
    int supportedRemoteSchemaVersion = 1,
    string supportedRemoteSeriesLabel = "v1.0") : IGooglePrivateVaultTransferPort, IPrivateVaultPendingTracker
{
    private const string KeyFileName = "meridian-private-vault-key-v1.json";
    private const string KeyPurpose = VaultCrypto.PrivateArchiveKeyPurpose;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IRecordVersionedCodec _recordCodec = recordCodec ?? new RecordVersionedCodec();

    public int CurrentRemoteSchemaVersion => supportedRemoteSchemaVersion;
    public string CurrentRemoteSeriesLabel => supportedRemoteSeriesLabel;
    private string DataFileName => GoogleRemoteManifestCodec.GetStreamPrefixForSchema(CurrentRemoteSchemaVersion);

    public async Task<int> CountLocalPendingRecordsAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        return (await GetLocalPendingKeysAsync(db, accountId, cancellationToken)).Count;
    }

    /// <summary>
    /// Strictly read-only remote inspection: reads Drive metadata/commits and compares with local state
    /// without writing to the local database, creating keys, or uploading/deleting any Drive files.
    /// </summary>
    public async Task<PrivateVaultInspectionReport> InspectRemoteAsync(
        MeridianDeskDbContext db,
        ConnectedAccount account,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        var enabledDomains = GetEnabledPrivateDomains(account);
        var localRecords = await BuildLocalRecordsAsync(db, account.Id, cancellationToken, enabledDomains);

        if (!account.EnableMeridianDataBackup)
        {
            return new PrivateVaultInspectionReport(
                false, CurrentRemoteSchemaVersion, CurrentRemoteSeriesLabel, [], false,
                localRecords.Count, 0, 0, 0, [], Strings.PrivateVault_DisabledOnAccount);
        }

        if (!account.GrantedScopes.Contains("drive.appdata", StringComparison.OrdinalIgnoreCase))
        {
            return new PrivateVaultInspectionReport(
                false, CurrentRemoteSchemaVersion, CurrentRemoteSeriesLabel, [], false,
                localRecords.Count, 0, 0, 0, [], Strings.PrivateVault_NotAuthorized);
        }

        var state = await db.PrivateVaultSyncStates.AsNoTracking()
            .FirstOrDefaultAsync(s => s.ConnectedAccountId == account.Id, cancellationToken);

        var keyFile = await drivePort.FindAsync(accessToken, KeyFileName, cancellationToken);
        var commitFiles = await drivePort.FindAllAsync(accessToken, DataFileName, cancellationToken);
        var manifestFile = await drivePort.FindAsync(accessToken, GoogleRemoteManifestCodec.ManifestFileName, cancellationToken);
        var key = TryUnprotectLocalKey(state?.EncryptedAccountKey);
        try
        {
            if (key is null && keyFile is not null)
                key = await DownloadRecoveryKeyAsync(accessToken, keyFile.Id, account.ExternalAccountId, cancellationToken);

            if (key is null)
            {
                var snapshotKeyFile = commitFiles.FirstOrDefault(file => file.Name.EndsWith(".key.json", StringComparison.Ordinal));
                if (snapshotKeyFile is not null)
                    key = await DownloadRecoveryKeyAsync(accessToken, snapshotKeyFile.Id, account.ExternalAccountId, cancellationToken);
            }

            if (key is not null && manifestFile is not null)
            {
                var manifestBytes = await drivePort.DownloadAsync(accessToken, manifestFile.Id, cancellationToken);
                var existingManifest = GoogleRemoteManifestCodec.TryDecryptManifest(account.ExternalAccountId, key, manifestBytes);
                if (existingManifest is not null && existingManifest.ActiveRemoteSchemaVersion > CurrentRemoteSchemaVersion)
                {
                    var newerMsg = Strings.Format(
                        Strings.GoogleCompat_RemoteSchemaNewerShort,
                        existingManifest.ActiveSeriesLabel,
                        existingManifest.LastSyncedWriteAtUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm"),
                        existingManifest.ActiveSeriesLabel);
                    return new PrivateVaultInspectionReport(
                        true,
                        existingManifest.ActiveRemoteSchemaVersion,
                        existingManifest.ActiveSeriesLabel,
                        existingManifest.ActiveHeadCommitId is null ? [] : [existingManifest.ActiveHeadCommitId],
                        false,
                        localRecords.Count, 0, 0, 0, ["remote-schema-newer"], newerMsg);
                }

                if (existingManifest is not null &&
                    !string.IsNullOrWhiteSpace(existingManifest.ActiveSegmentGenerationId) &&
                    !string.IsNullOrWhiteSpace(state?.LastAcceptedSegmentGenerationId) &&
                    !string.Equals(existingManifest.ActiveSegmentGenerationId, state.LastAcceptedSegmentGenerationId, StringComparison.Ordinal))
                {
                    return new PrivateVaultInspectionReport(
                        true,
                        existingManifest.ActiveRemoteSchemaVersion,
                        existingManifest.ActiveSeriesLabel,
                        existingManifest.ActiveHeadCommitId is null ? [] : [existingManifest.ActiveHeadCommitId],
                        false,
                        localRecords.Count, 0, 0, 0, ["active-segment-replaced"], Strings.PrivateVault_ActiveSegmentReplaced);
                }
            }

            var dataCommitFiles = commitFiles
                .Where(file => !file.Name.EndsWith(".key.json", StringComparison.Ordinal) &&
                               !GoogleRemoteManifestCodec.IsProtectedCloudFile(file.Name))
                .ToList();

            if (key is null && dataCommitFiles.Count > 0)
            {
                return new PrivateVaultInspectionReport(
                    true, CurrentRemoteSchemaVersion, CurrentRemoteSeriesLabel, [], false,
                    localRecords.Count, 0, 0, 0, ["missing-key"], Strings.PrivateVault_MissingRecoveryKey);
            }

            if (key is null || dataCommitFiles.Count == 0)
            {
                var previous = DeserializeRecordMap(state?.LastKnownSnapshotJson);
                if (previous.Count > 0)
                {
                    return new PrivateVaultInspectionReport(
                        false, CurrentRemoteSchemaVersion, CurrentRemoteSeriesLabel, [], false,
                        localRecords.Count, 0, localRecords.Count, 0, previous.Keys.ToList(), Strings.PrivateVault_PreviousCopyMissing);
                }

                return new PrivateVaultInspectionReport(
                    false, CurrentRemoteSchemaVersion, CurrentRemoteSeriesLabel, [], false,
                    localRecords.Count, 0, localRecords.Count, 0, [], Strings.PrivateVault_NoCloudCopyYet);
            }

            var commits = new List<(GoogleAppDataFile File, PrivateVaultCommit Commit)>();
            foreach (var file in dataCommitFiles)
            {
                var snapshotKey = commitFiles.FirstOrDefault(item => string.Equals(item.Name, file.Name + ".key.json", StringComparison.Ordinal));
                if (snapshotKey is not null)
                {
                    var recoveredKey = await DownloadRecoveryKeyAsync(accessToken, snapshotKey.Id, account.ExternalAccountId, cancellationToken);
                    var matches = CryptographicOperations.FixedTimeEquals(key, recoveredKey);
                    CryptographicOperations.ZeroMemory(recoveredKey);
                    if (!matches)
                    {
                        return new PrivateVaultInspectionReport(
                            true, CurrentRemoteSchemaVersion, CurrentRemoteSeriesLabel, [], true,
                            localRecords.Count, 0, 0, 0, ["multiple-private-vault-keys"], Strings.PrivateVault_DifferentKeySnapshots);
                    }
                }

                var encrypted = await drivePort.DownloadAsync(accessToken, file.Id, cancellationToken);
                var plaintext = GooglePrivateVaultCipher.Decrypt(account.ExternalAccountId, key, encrypted);
                try
                {
                    var commit = JsonSerializer.Deserialize<PrivateVaultCommit>(plaintext, JsonOptions)
                        ?? throw new InvalidDataException(Strings.PrivateVault_InvalidSnapshot);
                    if (commit.Version != 2 || commit.CommitId.Length == 0 ||
                        !string.Equals(commit.GoogleAccountId, account.ExternalAccountId, StringComparison.Ordinal))
                        throw new InvalidDataException(Strings.PrivateVault_SnapshotWrongAccount);
                    commits.Add((file, commit));
                }
                finally { CryptographicOperations.ZeroMemory(plaintext); }
            }

            var compactedIds = commits.SelectMany(item => item.Commit.CompactedCommitIds ?? []).ToHashSet(StringComparer.Ordinal);
            var activeCommits = commits.Where(item => !compactedIds.Contains(item.Commit.CommitId)).ToList();
            var knownCommitIds = activeCommits.Select(item => item.Commit.CommitId).Concat(compactedIds).ToHashSet(StringComparer.Ordinal);
            var orphanedParent = activeCommits.Any(item => item.Commit.ParentCommitIds.Any(parent => !knownCommitIds.Contains(parent)));
            var duplicateCommitConflict = activeCommits.GroupBy(item => item.Commit.CommitId, StringComparer.Ordinal)
                .Any(group => group.Select(item => JsonSerializer.Serialize(item.Commit.Records, JsonOptions)).Distinct(StringComparer.Ordinal).Skip(1).Any());
            if (orphanedParent || duplicateCommitConflict)
            {
                return new PrivateVaultInspectionReport(
                    true, CurrentRemoteSchemaVersion, CurrentRemoteSeriesLabel, [], true,
                    localRecords.Count, 0, 0, 0, ["invalid-private-snapshot-history"], Strings.PrivateVault_HistoryIncomplete);
            }

            var parentIds = activeCommits.SelectMany(item => item.Commit.ParentCommitIds.Where(parent => !compactedIds.Contains(parent))).ToHashSet(StringComparer.Ordinal);
            var heads = activeCommits.Where(item => !parentIds.Contains(item.Commit.CommitId))
                .GroupBy(item => item.Commit.CommitId, StringComparer.Ordinal).Select(group => group.First()).ToList();
            var headIds = heads.Select(h => h.Commit.CommitId).ToList();
            var identicalHeads = heads.Count > 1 && heads.Skip(1).All(head => MapsEqual(heads[0].Commit.Records, head.Commit.Records));
            if (heads.Count > 1 && !identicalHeads)
            {
                var divergent = GetDivergentRecordKeys(heads.Select(head => head.Commit.Records).ToList());
                return new PrivateVaultInspectionReport(
                    true, CurrentRemoteSchemaVersion, CurrentRemoteSeriesLabel, headIds, true,
                    localRecords.Count, 0, 0, 0, divergent, Strings.Format(Strings.PrivateVault_DivergentRecords, divergent.Count, heads.Count));
            }

            var remoteRecords = heads.Count > 0 ? heads[0].Commit.Records : new Dictionary<string, string>(StringComparer.Ordinal);
            var baseline = DeserializeRecordMap(state?.LastKnownSnapshotJson);
            var enabledBaseline = FilterByDomains(baseline, enabledDomains);
            var enabledRemote = FilterByDomains(remoteRecords, enabledDomains);
            var conflicts = FindConflicts(enabledBaseline, localRecords, enabledRemote);
            if (conflicts.Count > 0)
            {
                return new PrivateVaultInspectionReport(
                    true, CurrentRemoteSchemaVersion, CurrentRemoteSeriesLabel, headIds, false,
                    localRecords.Count, enabledRemote.Count, 0, 0, conflicts,
                    Strings.Format(Strings.PrivateVault_ConflictsLocalAndCloud, conflicts.Count));
            }

            var mergedEnabled = MergeMaps(enabledBaseline, localRecords, enabledRemote);
            var merged = MergeEnabledDomains(remoteRecords, mergedEnabled, enabledDomains);
            var remotePendingApply = CountDifferences(mergedEnabled, localRecords);
            var localPendingUpload = CountDifferences(merged, remoteRecords);

            return new PrivateVaultInspectionReport(
                true, CurrentRemoteSchemaVersion, CurrentRemoteSeriesLabel, headIds, false,
                localRecords.Count, enabledRemote.Count, localPendingUpload, remotePendingApply, [], null);
        }
        finally
        {
            if (key is not null)
                CryptographicOperations.ZeroMemory(key);
        }
    }

    public async Task<PrivateVaultSyncResult> SyncAsync(
        MeridianDeskDbContext db,
        ConnectedAccount account,
        string accessToken,
        bool allowUpload,
        CancellationToken cancellationToken = default)
    {
        if (!account.EnableMeridianDataBackup)
        {
            return new PrivateVaultSyncResult(0, 0, [], Strings.PrivateVault_DisabledOnAccount);
        }
        if (!account.GrantedScopes.Contains("drive.appdata", StringComparison.OrdinalIgnoreCase))
        {
            return new PrivateVaultSyncResult(0, 0, [], Strings.PrivateVault_NotAuthorized);
        }

        var state = await db.PrivateVaultSyncStates.FirstOrDefaultAsync(s => s.ConnectedAccountId == account.Id, cancellationToken);
        if (state is null)
        {
            state = new PrivateVaultSyncState { ConnectedAccountId = account.Id };
            db.PrivateVaultSyncStates.Add(state);
        }

        var keyFile = await drivePort.FindAsync(accessToken, KeyFileName, cancellationToken);
        var commitFiles = await drivePort.FindAllAsync(accessToken, DataFileName, cancellationToken);
        var manifestFile = await drivePort.FindAsync(accessToken, GoogleRemoteManifestCodec.ManifestFileName, cancellationToken);
        var key = TryUnprotectLocalKey(state.EncryptedAccountKey);
        try
        {
            if (key is null && keyFile is not null)
            {
                key = await DownloadRecoveryKeyAsync(accessToken, keyFile.Id, account.ExternalAccountId, cancellationToken);
                state.EncryptedAccountKey = vaultSession.ProtectSecret(Convert.ToBase64String(key), KeyPurpose);
            }

            if (key is null)
            {
                var snapshotKeyFile = commitFiles.FirstOrDefault(file => file.Name.EndsWith(".key.json", StringComparison.Ordinal));
                if (snapshotKeyFile is not null)
                {
                    key = await DownloadRecoveryKeyAsync(accessToken, snapshotKeyFile.Id, account.ExternalAccountId, cancellationToken);
                    state.EncryptedAccountKey = vaultSession.ProtectSecret(Convert.ToBase64String(key), KeyPurpose);
                }
            }

            GoogleRemoteHeadManifest? existingManifest = null;
            if (key is not null && manifestFile is not null)
            {
                var manifestBytes = await drivePort.DownloadAsync(accessToken, manifestFile.Id, cancellationToken);
                existingManifest = GoogleRemoteManifestCodec.TryDecryptManifest(account.ExternalAccountId, key, manifestBytes);
                if (existingManifest is not null)
                {
                    state.RemoteSchemaVersion = existingManifest.ActiveRemoteSchemaVersion;
                    state.LastSyncedWriteAtUtc = existingManifest.LastSyncedWriteAtUtc;

                    if (existingManifest.ActiveRemoteSchemaVersion > CurrentRemoteSchemaVersion)
                    {
                        var newerMsg = Strings.Format(
                            Strings.GoogleCompat_RemoteSchemaNewerShort,
                            existingManifest.ActiveSeriesLabel,
                            existingManifest.LastSyncedWriteAtUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm"),
                            existingManifest.ActiveSeriesLabel);
                        state.LastError = newerMsg;
                        await db.SaveChangesAsync(cancellationToken);
                        return new PrivateVaultSyncResult(0, 0, ["remote-schema-newer"], newerMsg);
                    }

                    if (!string.IsNullOrWhiteSpace(existingManifest.ActiveSegmentGenerationId))
                    {
                        if (!string.IsNullOrWhiteSpace(state.LastAcceptedSegmentGenerationId) &&
                            !string.Equals(existingManifest.ActiveSegmentGenerationId, state.LastAcceptedSegmentGenerationId, StringComparison.Ordinal))
                        {
                            state.ConflictSummary = Strings.PrivateVault_ActiveSegmentReplaced;
                            state.LastError = Strings.PrivateVault_ActiveSegmentReplaced;
                            await db.SaveChangesAsync(cancellationToken);
                            return new PrivateVaultSyncResult(0, 0, ["active-segment-replaced"], Strings.PrivateVault_ActiveSegmentReplaced);
                        }

                        state.LastAcceptedSegmentGenerationId ??= existingManifest.ActiveSegmentGenerationId;
                    }
                }
            }

            if (key is null && commitFiles.Count > 0)
            {
                throw new CryptographicException(Strings.PrivateVault_MissingRecoveryKey);
            }
            if (key is null)
            {
                if (!allowUpload)
                {
                    return new PrivateVaultSyncResult(0, 0, [], Strings.PrivateVault_NoCloudCopyYet);
                }
                key = GooglePrivateVaultCipher.CreateAccountKey();
                state.EncryptedAccountKey = vaultSession.ProtectSecret(Convert.ToBase64String(key), KeyPurpose);
                var recoveryJson = Encoding.UTF8.GetBytes(GooglePrivateVaultCipher.SerializeRecoveryMaterial(account.ExternalAccountId, key));
                try
                { keyFile = await drivePort.UploadAsync(accessToken, KeyFileName, keyFile?.Id, recoveryJson, cancellationToken); }
                finally { CryptographicOperations.ZeroMemory(recoveryJson); }
                state.KeyFileId = keyFile.Id;
            }
            else if (keyFile is null)
            {
                // Repair a missing recovery copy from the locally protected account key.
                if (allowUpload)
                {
                    var recoveryJson = Encoding.UTF8.GetBytes(GooglePrivateVaultCipher.SerializeRecoveryMaterial(account.ExternalAccountId, key));
                    try
                    { keyFile = await drivePort.UploadAsync(accessToken, KeyFileName, null, recoveryJson, cancellationToken); }
                    finally { CryptographicOperations.ZeroMemory(recoveryJson); }
                    state.KeyFileId = keyFile.Id;
                }
            }
            else
            {
                state.KeyFileId = keyFile.Id;
            }

            var commits = new List<(GoogleAppDataFile File, PrivateVaultCommit Commit)>();
            foreach (var file in commitFiles.Where(file => !file.Name.EndsWith(".key.json", StringComparison.Ordinal)))
            {
                var snapshotKey = commitFiles.FirstOrDefault(candidate => candidate.Name == file.Name + ".key.json");
                if (snapshotKey is not null)
                {
                    var recoveredKey = await DownloadRecoveryKeyAsync(accessToken, snapshotKey.Id, account.ExternalAccountId, cancellationToken);
                    var matches = CryptographicOperations.FixedTimeEquals(key, recoveredKey);
                    CryptographicOperations.ZeroMemory(recoveredKey);
                    if (!matches)
                    {
                        string keyConflict = Strings.PrivateVault_DifferentKeySnapshots;
                        state.ConflictSummary = keyConflict;
                        state.LastError = keyConflict;
                        await db.SaveChangesAsync(cancellationToken);
                        return new PrivateVaultSyncResult(0, 0, ["multiple-private-vault-keys"], keyConflict);
                    }
                }
                var encrypted = await drivePort.DownloadAsync(accessToken, file.Id, cancellationToken);
                var plaintext = GooglePrivateVaultCipher.Decrypt(account.ExternalAccountId, key, encrypted);
                try
                {
                    var commit = JsonSerializer.Deserialize<PrivateVaultCommit>(plaintext, JsonOptions)
                        ?? throw new InvalidDataException(Strings.PrivateVault_InvalidSnapshot);
                    if (commit.Version != 2 || commit.CommitId.Length == 0 ||
                        !string.Equals(commit.GoogleAccountId, account.ExternalAccountId, StringComparison.Ordinal))
                        throw new InvalidDataException(Strings.PrivateVault_SnapshotWrongAccount);
                    commits.Add((file, commit));
                }
                finally { CryptographicOperations.ZeroMemory(plaintext); }
            }
            var compactedIds = commits.SelectMany(item => item.Commit.CompactedCommitIds ?? []).ToHashSet(StringComparer.Ordinal);
            var activeCommits = commits.Where(item => !compactedIds.Contains(item.Commit.CommitId)).ToList();
            var knownCommitIds = activeCommits.Select(item => item.Commit.CommitId).Concat(compactedIds).ToHashSet(StringComparer.Ordinal);
            var orphanedParent = activeCommits.Any(item => item.Commit.ParentCommitIds.Any(parent => !knownCommitIds.Contains(parent)));
            var duplicateCommitConflict = activeCommits.GroupBy(item => item.Commit.CommitId, StringComparer.Ordinal)
                .Any(group => group.Select(item => JsonSerializer.Serialize(item.Commit.Records, JsonOptions)).Distinct(StringComparer.Ordinal).Skip(1).Any());
            if (orphanedParent || duplicateCommitConflict)
            {
                state.ConflictSummary = Strings.PrivateVault_HistoryIncomplete;
                state.LastError = state.ConflictSummary;
                await db.SaveChangesAsync(cancellationToken);
                return new PrivateVaultSyncResult(0, 0, ["invalid-private-snapshot-history"], state.ConflictSummary);
            }
            var parentIds = activeCommits.SelectMany(item => item.Commit.ParentCommitIds.Where(parent => !compactedIds.Contains(parent))).ToHashSet(StringComparer.Ordinal);
            var heads = activeCommits.Where(item => !parentIds.Contains(item.Commit.CommitId))
                .GroupBy(item => item.Commit.CommitId, StringComparer.Ordinal).Select(group => group.First()).ToList();
            var currentHeads = heads;
            var identicalHeads = heads.Count > 1 && heads.Skip(1).All(head => MapsEqual(heads[0].Commit.Records, head.Commit.Records));
            var dataFile = heads.Count == 1 || identicalHeads ? heads[0].File : null;
            if (heads.Count > 1 && !identicalHeads)
            {
                var divergent = GetDivergentRecordKeys(heads.Select(head => head.Commit.Records).ToList());
                state.RemoteConflictSnapshotJson = null;
                state.ConflictSummary = Strings.Format(Strings.PrivateVault_DivergentRecords, divergent.Count, heads.Count);
                state.LastError = state.ConflictSummary;
                await db.SaveChangesAsync(cancellationToken);
                return new PrivateVaultSyncResult(0, 0, divergent, state.ConflictSummary);
            }
            if (dataFile is null && !string.IsNullOrWhiteSpace(state.LastKnownSnapshotJson))
            {
                var previous = DeserializeRecordMap(state.LastKnownSnapshotJson);
                var missingArchiveKeys = previous.Keys.ToList();
                if (missingArchiveKeys.Count > 0)
                {
                    state.RemoteConflictSnapshotJson = JsonSerializer.Serialize(new Dictionary<string, string>(), JsonOptions);
                    state.ConflictSummary = Strings.PrivateVault_PreviousCopyMissing;
                    state.LastError = state.ConflictSummary;
                    await db.SaveChangesAsync(cancellationToken);
                    return new PrivateVaultSyncResult(0, 0, missingArchiveKeys, state.ConflictSummary);
                }
            }

            Dictionary<string, string> remoteRecords = new(StringComparer.Ordinal);
            if (dataFile is not null)
            {
                remoteRecords = heads[0].Commit.Records;
            }

            var baseline = DeserializeRecordMap(state.LastKnownSnapshotJson);
            var enabledDomains = GetEnabledPrivateDomains(account);
            var localRecords = await BuildLocalRecordsAsync(db, account.Id, cancellationToken, enabledDomains);
            var enabledBaseline = FilterByDomains(baseline, enabledDomains);
            var enabledRemote = FilterByDomains(remoteRecords, enabledDomains);
            var conflicts = FindConflicts(enabledBaseline, localRecords, enabledRemote);
            if (conflicts.Count > 0)
            {
                state.RemoteFileId = dataFile?.Id;
                state.KeyFileId = keyFile?.Id;
                state.RemoteRevision = dataFile?.Revision;
                state.RemoteConflictSnapshotJson = JsonSerializer.Serialize(remoteRecords, JsonOptions);
                state.ConflictSummary = Strings.Format(Strings.PrivateVault_ConflictsLocalAndCloud, conflicts.Count);
                state.LastError = state.ConflictSummary;
                await db.SaveChangesAsync(cancellationToken);
                return new PrivateVaultSyncResult(0, 0, conflicts, state.ConflictSummary);
            }

            var mergedEnabled = MergeMaps(enabledBaseline, localRecords, enabledRemote);
            var merged = MergeEnabledDomains(remoteRecords, mergedEnabled, enabledDomains);
            var nextBaseline = MergeBaselineForEnabledDomains(baseline, mergedEnabled, enabledDomains);
            await CreateRotatingProtectionBackupIfDeletingAsync(db, account.Id, merged, enabledDomains, cancellationToken);
            await using var applyTransaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var importedOrMerged = await ApplyRecordsAsync(db, account.Id, merged, cancellationToken, enabledDomains);
            var pendingUpload = CountDifferences(merged, remoteRecords);
            state.RemoteFileId = dataFile?.Id;
            state.KeyFileId = keyFile?.Id;
            state.RemoteRevision = dataFile?.Revision;
            state.RemoteConflictSnapshotJson = null;
            state.ConflictSummary = null;
            state.LastError = null;
            state.LastDownloadedAtUtc = timeProvider.GetUtcNow();
            state.LastKnownCommitIdsJson = JsonSerializer.Serialize(heads.Select(item => item.Commit.CommitId).Distinct(StringComparer.Ordinal).ToArray(), JsonOptions);

            if (allowUpload && (pendingUpload > 0 || (identicalHeads && enabledDomains.Count > 0)))
            {
                await db.SaveChangesAsync(cancellationToken);
                await applyTransaction.CommitAsync(cancellationToken);
                var parentCommitIds = heads.Select(item => item.Commit.CommitId).Distinct(StringComparer.Ordinal).ToArray();
                var contentHash = ComputeMapHash(merged);
                // Content-addressed operation identity makes a retry after an uncertain upload recognizable.
                var commitId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                    account.ExternalAccountId + "|" + ComputeKeyFingerprint(key) + "|" + string.Join(",", parentCommitIds.Order(StringComparer.Ordinal)) + "|" + contentHash))).ToLowerInvariant();
                var committedAt = timeProvider.GetUtcNow();
                var newCommit = new PrivateVaultCommit(2, account.ExternalAccountId, commitId, parentCommitIds, commitId, committedAt, merged);
                var packageJson = JsonSerializer.SerializeToUtf8Bytes(newCommit, JsonOptions);
                var encrypted = GooglePrivateVaultCipher.Encrypt(account.ExternalAccountId, key, packageJson);
                GoogleAppDataFile uploaded;
                try
                {
                    await PreserveSnapshotKeyAsync(accessToken, account.ExternalAccountId, key, commitId, cancellationToken);
                    uploaded = await drivePort.UploadAsync(accessToken, DataFileName + commitId, null, encrypted, cancellationToken);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(packageJson);
                    CryptographicOperations.ZeroMemory(encrypted);
                }
                state.RemoteFileId = uploaded.Id;
                currentHeads = [(uploaded, newCommit)];
                state.LastKnownCommitIdsJson = JsonSerializer.Serialize(new[] { commitId }, JsonOptions);
                state.RemoteRevision = uploaded.Revision;
                state.LastUploadedAtUtc = uploaded.ModifiedAtUtc ?? timeProvider.GetUtcNow();
                state.LastKnownSnapshotJson = JsonSerializer.Serialize(nextBaseline, JsonOptions);
                state.RemoteSchemaVersion = CurrentRemoteSchemaVersion;
                state.LastSyncedWriteAtUtc = committedAt;
                state.LastError = null;

                var generationId = !string.IsNullOrWhiteSpace(existingManifest?.ActiveSegmentGenerationId)
                    ? existingManifest.ActiveSegmentGenerationId
                    : (!string.IsNullOrWhiteSpace(state.LastAcceptedSegmentGenerationId)
                        ? state.LastAcceptedSegmentGenerationId
                        : Guid.NewGuid().ToString("N"));
                state.LastAcceptedSegmentGenerationId = generationId;

                var updatedManifest = new GoogleRemoteHeadManifest(
                    ManifestVersion: 1,
                    GoogleAccountId: account.ExternalAccountId,
                    ActiveRemoteSchemaVersion: CurrentRemoteSchemaVersion,
                    ActiveSeriesLabel: CurrentRemoteSeriesLabel,
                    ActiveStreamPrefix: DataFileName,
                    ActiveHeadCommitId: commitId,
                    LastSyncedWriteAtUtc: committedAt,
                    ActiveSegmentGenerationId: generationId);
                await UploadManifestAsync(accessToken, account.ExternalAccountId, key, manifestFile?.Id, updatedManifest, cancellationToken);

                if (enabledDomains.Contains("focus"))
                    MarkFocusSegmentsSynced(db, account.Id);
                pendingUpload = 0;
                await db.SaveChangesAsync(cancellationToken);
            }
            else
            {
                if (pendingUpload == 0)
                {
                    state.LastKnownSnapshotJson = JsonSerializer.Serialize(nextBaseline, JsonOptions);
                    if (dataFile is not null)
                    {
                        state.LastDownloadedAtUtc = dataFile.ModifiedAtUtc ?? timeProvider.GetUtcNow();
                    }
                    if (enabledDomains.Contains("focus"))
                        MarkFocusSegmentsSynced(db, account.Id);
                }
                await db.SaveChangesAsync(cancellationToken);
                await applyTransaction.CommitAsync(cancellationToken);
            }
            if (allowUpload && enabledDomains.Count > 0 && await NoActiveTransfersAsync(db, account.Id, cancellationToken))
            {
                var compacted = await PruneSupersededSnapshotsAsync(account, accessToken, key, commits, currentHeads, merged, cancellationToken);
                if (compacted is not null)
                {
                    state.RemoteFileId = compacted.Value.FileId;
                    state.LastKnownCommitIdsJson = JsonSerializer.Serialize(new[] { compacted.Value.CommitId }, JsonOptions);
                    state.LastUploadedAtUtc = compacted.Value.CreatedAtUtc;
                    await db.SaveChangesAsync(cancellationToken);
                }
            }
            return new PrivateVaultSyncResult(importedOrMerged, pendingUpload, [], null);
        }
        finally
        {
            if (key is not null)
                CryptographicOperations.ZeroMemory(key);
        }
    }

    public async Task<IReadOnlyList<string>> GetLocalPendingKeysAsync(
        MeridianDeskDbContext db,
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        var current = await BuildLocalRecordsAsync(db, accountId, cancellationToken);
        var state = await db.PrivateVaultSyncStates.AsNoTracking().FirstOrDefaultAsync(s => s.ConnectedAccountId == accountId, cancellationToken);
        return CountDifferences(current, DeserializeRecordMap(state?.LastKnownSnapshotJson), listKeys: true);
    }

    public async Task<PrivateVaultConflictPreview> GetMultiHeadConflictPreviewAsync(
        MeridianDeskDbContext db, ConnectedAccount account, string accessToken, CancellationToken cancellationToken = default)
    {
        EnsurePrivateArchiveEnabled(account);
        var archive = await ReadRemoteArchiveAsync(account, accessToken, cancellationToken, allowMultipleHeads: true);
        try
        {
            var local = await BuildLocalRecordsAsync(db, account.Id, cancellationToken);
            var state = await db.PrivateVaultSyncStates.AsNoTracking().FirstOrDefaultAsync(item => item.ConnectedAccountId == account.Id, cancellationToken);
            return BuildMultiHeadConflictPreview(archive, local, DeserializeRecordMap(state?.LastKnownSnapshotJson), GetEnabledPrivateDomains(account));
        }
        finally { CryptographicOperations.ZeroMemory(archive.Key); }
    }

    public async Task<PrivateVaultStatus> GetStatusAsync(
        MeridianDeskDbContext db, ConnectedAccount account, string accessToken, CancellationToken cancellationToken = default)
    {
        var verifiedAt = timeProvider.GetUtcNow();
        var state = await db.PrivateVaultSyncStates.AsNoTracking().FirstOrDefaultAsync(item => item.ConnectedAccountId == account.Id, cancellationToken);
        if (!account.EnableMeridianDataBackup || !account.GrantedScopes.Contains("drive.appdata", StringComparison.OrdinalIgnoreCase))
        {
            var statusLabel = account.EnableMeridianDataBackup ? Strings.PrivateVault_NoAppDataPermission : Strings.PrivateVault_StatusDisabled;
            return new PrivateVaultStatus(account.Id, false, state?.RemoteFileId is not null, state?.LastDownloadedAtUtc,
                state?.LastUploadedAtUtc, null, 0, 0, 0,
                account.EnableMeridianDataBackup ? Strings.PrivateVault_NeedsAppDataAuth : Strings.PrivateVault_DisabledShort,
                verifiedAt, state?.RemoteRevision, null, statusLabel);
        }
        var archive = await ReadRemoteArchiveAsync(account, accessToken, cancellationToken, allowMultipleHeads: true);
        try
        {
            var local = await BuildLocalRecordsAsync(db, account.Id, cancellationToken);
            var baseline = DeserializeRecordMap(state?.LastKnownSnapshotJson);
            var enabled = GetEnabledPrivateDomains(account);
            var remote = archive.Heads.Count == 0 ? new Dictionary<string, string>(StringComparer.Ordinal) : archive.Heads[0].Commit.Records;
            var enabledLocal = FilterByDomains(local, enabled);
            var enabledRemote = FilterByDomains(remote, enabled);
            var localPending = CountDifferences(enabledLocal, FilterByDomains(baseline, enabled));
            var pendingDownload = CountDifferences(enabledRemote, enabledLocal);
            var disabledLocal = local.Keys.Count(key => GetPrivateDomain(key) is string domain && !enabled.Contains(domain));
            var latestHead = archive.Heads.OrderByDescending(head => head.Commit.CreatedAtUtc).FirstOrDefault();
            var revision = latestHead.File?.Revision ?? state?.RemoteRevision;
            var commitId = latestHead.Commit?.CommitId;
            var statusLabel = !string.IsNullOrWhiteSpace(state?.ConflictSummary) || archive.Heads.Count > 1
                ? Strings.PrivateVault_StatusConflict
                : archive.Commits.Count == 0 && localPending == 0 && pendingDownload == 0
                    ? Strings.PrivateVault_StatusNeverSent
                    : localPending > 0 || pendingDownload > 0
                        ? Strings.PrivateVault_StatusPendingChanges
                        : Strings.PrivateVault_StatusUpToDate;
            return new PrivateVaultStatus(account.Id, true, archive.Commits.Count > 0,
                state?.LastDownloadedAtUtc, state?.LastUploadedAtUtc,
                archive.Heads.Select(head => (DateTimeOffset?)head.Commit.CreatedAtUtc).Max(),
                localPending, pendingDownload, disabledLocal, state?.ConflictSummary,
                verifiedAt, revision, commitId, statusLabel);
        }
        finally { CryptographicOperations.ZeroMemory(archive.Key); }
    }

    public async Task<PrivateVaultConflictPreview> GetMultiHeadConflictPreviewAsync(
        MeridianDeskDbContext db, Guid accountId, ConnectedAccount account, string accessToken, CancellationToken cancellationToken = default)
    {
        if (account.Id != accountId)
            throw new UserSafeInvalidOperationException(Strings.PrivateVault_AuditAccountMismatch);
        return await GetMultiHeadConflictPreviewAsync(db, account, accessToken, cancellationToken);
    }

    public async Task<int> ResolveMultiHeadConflictsAsync(
        MeridianDeskDbContext db, ConnectedAccount account, string accessToken,
        IReadOnlyDictionary<string, string> selections, CancellationToken cancellationToken = default)
    {
        EnsurePrivateArchiveEnabled(account);
        if (selections.Count == 0)
            throw new UserSafeInvalidOperationException(Strings.PrivateVault_ChooseVersionEach);
        var archive = await ReadRemoteArchiveAsync(account, accessToken, cancellationToken, allowMultipleHeads: true);
        try
        {
            PrivateVaultCommit? alreadyCommitted = null;
            if (archive.Heads.Count == 1)
            {
                var currentHead = archive.Heads[0].Commit;
                var retriedOperationId = BuildHeadResolutionOperationId(selections, currentHead.ParentCommitIds);
                if (currentHead.OperationId == retriedOperationId)
                    alreadyCommitted = currentHead;
            }
            if (alreadyCommitted is null && archive.Heads.Count < 2)
                throw new UserSafeInvalidOperationException(Strings.PrivateVault_NoMultipleVersions);
            var operationId = alreadyCommitted?.OperationId ??
                BuildHeadResolutionOperationId(selections, archive.Heads.Select(head => head.Commit.CommitId));
            var enabledDomains = GetEnabledPrivateDomains(account);
            var local = await BuildLocalRecordsAsync(db, account.Id, cancellationToken, enabledDomains);
            var state = await db.PrivateVaultSyncStates.AsNoTracking().FirstOrDefaultAsync(item => item.ConnectedAccountId == account.Id, cancellationToken);
            var baseline = DeserializeRecordMap(state?.LastKnownSnapshotJson);
            Dictionary<string, string> chosen;
            PrivateVaultTransferCommit result;
            if (alreadyCommitted is not null)
            {
                chosen = MergeMaps(baseline, local, alreadyCommitted.Records);
                result = new PrivateVaultTransferCommit(alreadyCommitted.CommitId, alreadyCommitted.CreatedAtUtc);
            }
            else
            {
                var preview = BuildMultiHeadConflictPreview(archive, local, baseline, enabledDomains);
                if (!preview.CanResolve)
                    throw new UserSafeInvalidOperationException(Strings.PrivateVault_EnableDomainBeforeResolve);
                var conflictKeys = preview.Records.Select(record => record.Key).ToHashSet(StringComparer.Ordinal);
                if (!conflictKeys.SetEquals(selections.Keys))
                    throw new UserSafeInvalidOperationException(Strings.PrivateVault_SelectionMismatch);

                chosen = MergeMaps(baseline, local, archive.Records);
                foreach (var conflict in preview.Records)
                {
                    var selected = selections[conflict.Key];
                    if (selected == PrivateVaultConstants.LocalVariantId)
                    {
                        if (local.TryGetValue(conflict.Key, out var localValue))
                            chosen[conflict.Key] = localValue;
                        else
                            chosen.Remove(conflict.Key);
                        continue;
                    }
                    var selectedHead = archive.Heads.FirstOrDefault(head => head.Commit.CommitId == selected);
                    if (selectedHead.Commit is null)
                        throw new UserSafeInvalidOperationException(Strings.Format(Strings.PrivateVault_SelectedVersionNotInHistory, selected));
                    if (selectedHead.Commit.Records.TryGetValue(conflict.Key, out var selectedValue))
                        chosen[conflict.Key] = selectedValue;
                    else
                        chosen.Remove(conflict.Key);
                }

                ValidatePrivateArchiveRecords(chosen);
                var appended = await AppendArchiveCommitAsync(account, accessToken, archive, chosen, operationId, [], cancellationToken);
                result = new PrivateVaultTransferCommit(appended.CommitId, appended.CommittedAtUtc);
            }

            ValidatePrivateArchiveRecords(chosen);
            await CreateRotatingProtectionBackupIfDeletingAsync(db, account.Id, chosen, enabledDomains, cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            var applied = await ApplyRecordsAsync(db, account.Id, chosen, cancellationToken, enabledDomains);
            state = await db.PrivateVaultSyncStates.FirstOrDefaultAsync(item => item.ConnectedAccountId == account.Id, cancellationToken)
                ?? new PrivateVaultSyncState { ConnectedAccountId = account.Id };
            if (db.Entry(state).State == EntityState.Detached)
                db.PrivateVaultSyncStates.Add(state);
            var file = await drivePort.FindAsync(accessToken, DataFileName + result.CommitId, cancellationToken);
            state.RemoteFileId = file?.Id;
            state.LastKnownCommitIdsJson = JsonSerializer.Serialize(new[] { result.CommitId }, JsonOptions);
            var synchronizedRemote = alreadyCommitted?.Records ?? chosen;
            state.LastKnownSnapshotJson = JsonSerializer.Serialize(MergeBaselineForEnabledDomains(baseline, FilterByDomains(synchronizedRemote, enabledDomains), enabledDomains), JsonOptions);
            state.RemoteConflictSnapshotJson = null;
            state.ConflictSummary = null;
            state.LastError = null;
            state.LastDownloadedAtUtc = timeProvider.GetUtcNow();
            state.LastUploadedAtUtc = result.CommittedAtUtc;
            if (enabledDomains.Contains("focus"))
                MarkFocusSegmentsSynced(db, account.Id);
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return applied;
        }
        finally { CryptographicOperations.ZeroMemory(archive.Key); }
    }

    public async Task<PrivateVaultTransferCommit> UpsertTransferBundleAsync(
        ConnectedAccount destination, string accessToken, RecordTransferOperation operation, string destinationBundleJson,
        CancellationToken cancellationToken = default)
    {
        var bundle = ParseTransferBundle(destinationBundleJson, operation);
        EnsurePrivateArchiveEnabled(destination, bundle.Kind);
        var result = await AppendTransferCommitAsync(destination, accessToken, bundle, operation, "destination-upsert", cancellationToken);
        return new PrivateVaultTransferCommit(result.CommitId, result.CommittedAtUtc);
    }

    public async Task<GoogleTransferValidation> ValidateTransferBundleAsync(
        ConnectedAccount? source, string? sourceAccessToken, ConnectedAccount? destination, string? destinationAccessToken,
        RecordTransferOperation operation, string sourceBundleJson, string destinationBundleJson, CancellationToken cancellationToken = default)
    {
        var sourceBundle = ParseTransferBundle(sourceBundleJson, operation);
        var destinationBundle = ParseTransferBundle(destinationBundleJson, operation);
        if (source is not null && (!IsArchiveDomainEnabled(source, sourceBundle.Kind) || !source.GrantedScopes.Contains("drive.appdata", StringComparison.OrdinalIgnoreCase)))
            return new GoogleTransferValidation(false, false, false, Strings.PrivateVault_DisabledOnSource);
        if (destination is not null && (!IsArchiveDomainEnabled(destination, destinationBundle.Kind) || !destination.GrantedScopes.Contains("drive.appdata", StringComparison.OrdinalIgnoreCase)))
            return new GoogleTransferValidation(false, false, false, Strings.PrivateVault_DisabledOnDestination);
        RemotePrivateArchive? sourceArchive = null;
        if (source is not null)
        {
            if (string.IsNullOrWhiteSpace(sourceAccessToken))
                throw new UserSafeInvalidOperationException(Strings.PrivateVault_SourceTokenUnavailable);
            sourceArchive = await ReadRemoteArchiveAsync(source, sourceAccessToken, cancellationToken);
            foreach (var (key, value) in sourceBundle.Records)
            {
                if (!sourceArchive.Records.TryGetValue(key, out var current) || !string.Equals(current, value, StringComparison.Ordinal))
                {
                    CryptographicOperations.ZeroMemory(sourceArchive.Key);
                    return new GoogleTransferValidation(false, true, false, Strings.Format(Strings.PrivateVault_SourceChangedSincePrep, key), sourceArchive.Heads.FirstOrDefault().Commit?.CommitId);
                }
            }
        }
        var sourceVersion = sourceArchive?.Heads.FirstOrDefault().Commit?.CommitId;
        if (sourceArchive is not null)
            CryptographicOperations.ZeroMemory(sourceArchive.Key);
        if (destination is null)
            return new GoogleTransferValidation(true, false, false, null, sourceVersion);
        if (string.IsNullOrWhiteSpace(destinationAccessToken))
            throw new UserSafeInvalidOperationException(Strings.PrivateVault_DestTokenUnavailable);
        var destinationArchive = await ReadRemoteArchiveAsync(destination, destinationAccessToken, cancellationToken);
        try
        {
            var collision = destinationBundle.Records.FirstOrDefault(pair => destinationArchive.Records.TryGetValue(pair.Key, out var existing) && !string.Equals(existing, pair.Value, StringComparison.Ordinal));
            if (!string.IsNullOrEmpty(collision.Key))
                return new GoogleTransferValidation(false, false, true, Strings.Format(Strings.PrivateVault_DestCollision, collision.Key), null);
            return new GoogleTransferValidation(true, false, false, null, sourceVersion);
        }
        finally { CryptographicOperations.ZeroMemory(destinationArchive.Key); }
    }

    public async Task<PrivateVaultTransferCommit> DeleteTransferBundleFromSourceAsync(
        ConnectedAccount source, string accessToken, RecordTransferOperation operation, string sourceBundleJson,
        CancellationToken cancellationToken = default)
    {
        var bundle = ParseTransferBundle(sourceBundleJson, operation);
        EnsurePrivateArchiveEnabled(source, bundle.Kind);
        var result = await AppendTransferCommitAsync(source, accessToken, bundle, operation, "source-delete", cancellationToken);
        return new PrivateVaultTransferCommit(result.CommitId, result.CommittedAtUtc);
    }

    public async Task RollbackTransferBundleAsync(
        ConnectedAccount destination, string accessToken, RecordTransferOperation operation,
        CancellationToken cancellationToken = default)
    {
        EnsurePrivateArchiveEnabled(destination);
        var opId = operation.Id.ToString("N");
        var archive = await ReadRemoteArchiveAsync(destination, accessToken, cancellationToken);
        try
        {
            var applied = archive.Commits.Select(item => item.Commit)
                .LastOrDefault(commit => commit.OperationId == opId + ":destination-upsert");
            if (archive.Commits.Any(item => item.Commit.OperationId == opId + ":destination-rollback"))
                return;
            var insertedKeys = applied?.InsertedKeys ?? [];
            if (applied is null || insertedKeys.Length == 0)
                return;
            foreach (var key in insertedKeys)
            {
                if (!archive.Records.TryGetValue(key, out var current) || !applied.Records.TryGetValue(key, out var inserted) || current != inserted)
                    throw new UserSafeInvalidOperationException(Strings.PrivateVault_RollbackRefused);
                archive.Records.Remove(key);
            }
            await AppendArchiveCommitAsync(destination, accessToken, archive, archive.Records,
                opId + ":destination-rollback", insertedKeys, cancellationToken);
        }
        finally { CryptographicOperations.ZeroMemory(archive.Key); }
    }

    private async Task<(string CommitId, DateTimeOffset CommittedAtUtc)> AppendTransferCommitAsync(
        ConnectedAccount account, string accessToken, RecordTransferBundle bundle, RecordTransferOperation operation,
        string action, CancellationToken cancellationToken)
    {
        var archive = await ReadRemoteArchiveAsync(account, accessToken, cancellationToken, createIfMissing: action == "destination-upsert");
        try
        {
            var opId = operation.Id.ToString("N") + ":" + action;
            var prior = archive.Commits.FirstOrDefault(item => item.Commit.OperationId == opId);
            if (prior.Commit is not null)
            {
                foreach (var (key, value) in bundle.Records)
                {
                    var validRetry = action == "destination-upsert"
                        ? prior.Commit.Records.TryGetValue(key, out var appliedValue) && string.Equals(appliedValue, value, StringComparison.Ordinal)
                        : !prior.Commit.Records.ContainsKey(key);
                    if (!validRetry)
                        throw new UserSafeInvalidOperationException(Strings.PrivateVault_RepeatedTransferContentMismatch);
                }
                return (prior.Commit.CommitId, prior.Commit.CreatedAtUtc);
            }
            var inserted = new List<string>();
            if (action == "destination-upsert")
            {
                foreach (var (key, value) in bundle.Records)
                {
                    if (archive.Records.TryGetValue(key, out var existing))
                    {
                        if (!string.Equals(existing, value, StringComparison.Ordinal))
                            throw new UserSafeInvalidOperationException(Strings.Format(Strings.PrivateVault_DestConflictSourcePreserved, key));
                    }
                    else
                    {
                        archive.Records[key] = value;
                        inserted.Add(key);
                    }
                }
            }
            else
            {
                foreach (var (key, value) in bundle.Records)
                {
                    if (!archive.Records.TryGetValue(key, out var existing))
                        throw new UserSafeInvalidOperationException(Strings.Format(Strings.PrivateVault_SourceNotConfirmedInCloud, key), sourceRejectedWithoutMutation: true);
                    if (!string.Equals(existing, value, StringComparison.Ordinal))
                        throw new UserSafeInvalidOperationException(Strings.Format(Strings.PrivateVault_SourceBundleChanged, key), sourceRejectedWithoutMutation: true);
                    archive.Records.Remove(key);
                }
            }
            ValidatePrivateArchiveRecords(archive.Records);
            return await AppendArchiveCommitAsync(account, accessToken, archive, archive.Records, opId, inserted.ToArray(), cancellationToken);
        }
        finally { CryptographicOperations.ZeroMemory(archive.Key); }
    }

    private async Task<RemotePrivateArchive> ReadRemoteArchiveAsync(ConnectedAccount account, string accessToken, CancellationToken cancellationToken,
        bool createIfMissing = false, bool allowMultipleHeads = false)
    {
        var keyFile = await drivePort.FindAsync(accessToken, KeyFileName, cancellationToken);
        byte[] key;
        if (keyFile is null)
        {
            var existingFiles = await drivePort.FindAllAsync(accessToken, DataFileName, cancellationToken);
            var snapshotKeyFile = existingFiles.FirstOrDefault(file => file.Name.EndsWith(".key.json", StringComparison.Ordinal));
            if (snapshotKeyFile is not null)
            {
                key = await DownloadRecoveryKeyAsync(accessToken, snapshotKeyFile.Id, account.ExternalAccountId, cancellationToken);
            }
            else
            {
                if (existingFiles.Any(file => !file.Name.EndsWith(".key.json", StringComparison.Ordinal)))
                    throw new CryptographicException(Strings.PrivateVault_MissingPrivateKeyTransferCancelled);
                if (!createIfMissing)
                    return new RemotePrivateArchive(GooglePrivateVaultCipher.CreateAccountKey(), [], [], new Dictionary<string, string>(StringComparer.Ordinal));
                key = GooglePrivateVaultCipher.CreateAccountKey();
                var recovery = Encoding.UTF8.GetBytes(GooglePrivateVaultCipher.SerializeRecoveryMaterial(account.ExternalAccountId, key));
                try
                { keyFile = await drivePort.UploadAsync(accessToken, KeyFileName, null, recovery, cancellationToken); }
                finally { CryptographicOperations.ZeroMemory(recovery); }
            }
        }
        else
        {
            key = await DownloadRecoveryKeyAsync(accessToken, keyFile.Id, account.ExternalAccountId, cancellationToken);
        }
        try
        {
            var files = await drivePort.FindAllAsync(accessToken, DataFileName, cancellationToken);
            var commits = new List<(GoogleAppDataFile File, PrivateVaultCommit Commit)>();
            foreach (var file in files.Where(file => !file.Name.EndsWith(".key.json", StringComparison.Ordinal)))
            {
                var snapshotKey = files.FirstOrDefault(candidate => candidate.Name == file.Name + ".key.json");
                if (snapshotKey is not null)
                {
                    var recoveredKey = await DownloadRecoveryKeyAsync(accessToken, snapshotKey.Id, account.ExternalAccountId, cancellationToken);
                    var matches = CryptographicOperations.FixedTimeEquals(key, recoveredKey);
                    CryptographicOperations.ZeroMemory(recoveredKey);
                    if (!matches)
                        throw new UserSafeInvalidOperationException(Strings.PrivateVault_DifferentKeysTransferBlocked);
                }
                var encrypted = await drivePort.DownloadAsync(accessToken, file.Id, cancellationToken);
                var plaintext = GooglePrivateVaultCipher.Decrypt(account.ExternalAccountId, key, encrypted);
                try
                {
                    var commit = JsonSerializer.Deserialize<PrivateVaultCommit>(plaintext, JsonOptions)
                        ?? throw new InvalidDataException(Strings.PrivateVault_InvalidSnapshot);
                    if (commit.Version != 2 || commit.GoogleAccountId != account.ExternalAccountId)
                        throw new InvalidDataException(Strings.PrivateVault_SnapshotWrongAccount);
                    commits.Add((file, commit));
                }
                finally { CryptographicOperations.ZeroMemory(plaintext); }
            }
            var compacted = commits.SelectMany(item => item.Commit.CompactedCommitIds ?? []).ToHashSet(StringComparer.Ordinal);
            var active = commits.Where(item => !compacted.Contains(item.Commit.CommitId)).ToList();
            var known = active.Select(item => item.Commit.CommitId).Concat(compacted).ToHashSet(StringComparer.Ordinal);
            if (active.Any(item => item.Commit.ParentCommitIds.Any(parent => !known.Contains(parent))))
                throw new InvalidDataException(Strings.PrivateVault_HistoryIncompleteTransferBlocked);
            var parents = active.SelectMany(item => item.Commit.ParentCommitIds.Where(parent => !compacted.Contains(parent))).ToHashSet(StringComparer.Ordinal);
            var heads = active.Where(item => !parents.Contains(item.Commit.CommitId)).GroupBy(item => item.Commit.CommitId, StringComparer.Ordinal).Select(group => group.First()).ToList();
            if (heads.Count > 1 && !allowMultipleHeads && !heads.Skip(1).All(head => MapsEqual(heads[0].Commit.Records, head.Commit.Records)))
                throw new UserSafeInvalidOperationException(Strings.PrivateVault_DivergentSnapshotsResolveFirst);
            var records = heads.Count == 0 ? new Dictionary<string, string>(StringComparer.Ordinal) : new Dictionary<string, string>(heads[0].Commit.Records, StringComparer.Ordinal);
            return new RemotePrivateArchive(key, commits, heads, records);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(key);
            throw;
        }
    }

    private async Task<(string CommitId, DateTimeOffset CommittedAtUtc)> AppendArchiveCommitAsync(
        ConnectedAccount account, string accessToken, RemotePrivateArchive archive, Dictionary<string, string> records,
        string operationId, string[] insertedKeys, CancellationToken cancellationToken, string[]? compactedCommitIds = null)
    {
        var parentIds = archive.Heads.Select(item => item.Commit.CommitId).Order(StringComparer.Ordinal).ToArray();
        var created = timeProvider.GetUtcNow();
        var canonical = JsonSerializer.Serialize(records, JsonOptions);
        var compactedIds = compactedCommitIds ?? [];
        var commitId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(account.ExternalAccountId + "|" + ComputeKeyFingerprint(archive.Key) + "|" + operationId + "|" + string.Join(",", parentIds) + "|" + string.Join(",", compactedIds.Order(StringComparer.Ordinal)) + "|" + canonical))).ToLowerInvariant();
        var commit = new PrivateVaultCommit(2, account.ExternalAccountId, commitId, parentIds, operationId, created, records, insertedKeys, compactedIds);
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(commit, JsonOptions);
        var encrypted = GooglePrivateVaultCipher.Encrypt(account.ExternalAccountId, archive.Key, plaintext);
        try
        {
            await PreserveSnapshotKeyAsync(accessToken, account.ExternalAccountId, archive.Key, commitId, cancellationToken);
            await drivePort.UploadAsync(accessToken, DataFileName + commitId, null, encrypted, cancellationToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            CryptographicOperations.ZeroMemory(encrypted);
        }
        return (commitId, created);
    }

    private async Task<bool> NoActiveTransfersAsync(MeridianDeskDbContext db, Guid accountId, CancellationToken cancellationToken) =>
        !await db.RecordTransferOperations.AnyAsync(operation =>
            (operation.SourceAccountId == accountId || operation.DestinationAccountId == accountId) &&
            operation.State != TransferOperationState.Completed && operation.State != TransferOperationState.Cancelled,
            cancellationToken);

    private async Task<(string CommitId, DateTimeOffset CreatedAtUtc, string FileId)?> PruneSupersededSnapshotsAsync(
        ConnectedAccount account, string accessToken, byte[] key, List<(GoogleAppDataFile File, PrivateVaultCommit Commit)> commits,
        List<(GoogleAppDataFile File, PrivateVaultCommit Commit)> heads, Dictionary<string, string> currentRecords,
        CancellationToken cancellationToken)
    {
        var plan = PrivateVaultDecisionEngine.PlanRetention(
            commits.Select(item => new PrivateVaultDecisionEngine.CommitRetentionInput(
                item.Commit.CommitId, item.Commit.CreatedAtUtc, item.Commit.CompactedCommitIds)).ToList(),
            timeProvider.GetUtcNow(),
            TimeSpan.FromDays(30));

        (string CommitId, DateTimeOffset CommittedAtUtc)? checkpoint = null;
        if (plan.NewlyExpiredCommitIds.Count > 0 && plan.DeterministicOperationId is not null)
        {
            var archive = new RemotePrivateArchive(key, commits, heads, currentRecords);
            checkpoint = await AppendArchiveCommitAsync(
                account, accessToken, archive, currentRecords, plan.DeterministicOperationId, [], cancellationToken, plan.AllCompactedCommitIds);
        }
        if (plan.CommitIdsToDelete.Count > 0)
        {
            var files = await drivePort.FindAllAsync(accessToken, DataFileName, cancellationToken);
            foreach (var id in plan.CommitIdsToDelete)
                foreach (var file in files.Where(file =>
                             !GoogleRemoteManifestCodec.IsProtectedCloudFile(file.Name) &&
                             (file.Name == DataFileName + id || file.Name == DataFileName + id + ".key.json")))
                    await drivePort.DeleteAsync(accessToken, file.Id, cancellationToken);
        }
        if (checkpoint is null)
            return null;
        var checkpointFile = await drivePort.FindAsync(accessToken, DataFileName + checkpoint.Value.CommitId, cancellationToken);
        return checkpointFile is null ? null : (checkpoint.Value.CommitId, checkpoint.Value.CommittedAtUtc, checkpointFile.Id);
    }

    private async Task PreserveSnapshotKeyAsync(string accessToken, string externalAccountId, byte[] key, string commitId, CancellationToken cancellationToken)
    {
        var name = DataFileName + commitId + ".key.json";
        var existing = await drivePort.FindAsync(accessToken, name, cancellationToken);
        if (existing is not null)
        {
            var existingKey = await DownloadRecoveryKeyAsync(accessToken, existing.Id, externalAccountId, cancellationToken);
            try
            {
                if (!CryptographicOperations.FixedTimeEquals(key, existingKey))
                    throw new UserSafeInvalidOperationException(Strings.PrivateVault_DuplicateSnapshotDifferentKey);
            }
            finally { CryptographicOperations.ZeroMemory(existingKey); }
            return;
        }
        var material = Encoding.UTF8.GetBytes(GooglePrivateVaultCipher.SerializeRecoveryMaterial(externalAccountId, key));
        try
        { await drivePort.UploadAsync(accessToken, name, null, material, cancellationToken); }
        finally { CryptographicOperations.ZeroMemory(material); }
    }

    private async Task<byte[]> DownloadRecoveryKeyAsync(string accessToken, string fileId, string externalAccountId, CancellationToken cancellationToken)
    {
        var recovery = await drivePort.DownloadAsync(accessToken, fileId, cancellationToken);
        try
        { return GooglePrivateVaultCipher.DeserializeRecoveryMaterial(externalAccountId, recovery); }
        finally { CryptographicOperations.ZeroMemory(recovery); }
    }

    private static string ComputeMapHash(Dictionary<string, string> map)
    {
        var canonical = JsonSerializer.SerializeToUtf8Bytes(map, JsonOptions);
        try
        { return Convert.ToHexString(SHA256.HashData(canonical)).ToLowerInvariant(); }
        finally { CryptographicOperations.ZeroMemory(canonical); }
    }

    private static string ComputeKeyFingerprint(byte[] key) => Convert.ToHexString(SHA256.HashData(key)).ToLowerInvariant();

    private static string BuildHeadResolutionOperationId(IReadOnlyDictionary<string, string> selections, IEnumerable<string> parentHeadIds)
    {
        var canonicalSelections = selections.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var identity = new HeadResolutionIdentity(canonicalSelections, parentHeadIds.Order(StringComparer.Ordinal).ToArray());
        var json = JsonSerializer.SerializeToUtf8Bytes(identity, JsonOptions);
        try
        { return "resolve-heads:" + Convert.ToHexString(SHA256.HashData(json)).ToLowerInvariant(); }
        finally { CryptographicOperations.ZeroMemory(json); }
    }

    private static bool MapsEqual(IReadOnlyDictionary<string, string> left, IReadOnlyDictionary<string, string> right) =>
        left.Count == right.Count && left.All(pair => right.TryGetValue(pair.Key, out var value) && string.Equals(pair.Value, value, StringComparison.Ordinal));

    private static List<string> GetDivergentRecordKeys(IReadOnlyList<Dictionary<string, string>> branches)
    {
        return branches.SelectMany(branch => branch.Keys).Distinct(StringComparer.Ordinal)
            .Where(key => branches.Skip(1).Any(branch =>
            {
                branches[0].TryGetValue(key, out var first);
                branch.TryGetValue(key, out var other);
                return !string.Equals(first, other, StringComparison.Ordinal);
            })).ToList();
    }

    private static HashSet<string> GetEnabledPrivateDomains(ConnectedAccount account)
    {
        var domains = new HashSet<string>(StringComparer.Ordinal);
        if (account.EnableFinanceBackup)
            domains.Add("finance");
        if (account.EnableSubscriptionsBackup)
            domains.Add("subscriptions");
        if (account.EnableNotesBackup)
            domains.Add("notes");
        if (account.EnableFocusTimeBackup)
            domains.Add("focus");
        return domains;
    }

    private static string? GetPrivateDomain(string recordKey)
    {
        var separator = recordKey.IndexOf('/');
        if (separator <= 0)
            return null;
        return recordKey[..separator] switch
        {
            "payment-account" or "purchase" or "obligation" or "balance" or "income" or "settlement" => "finance",
            "subscription" or "subscription-note" => "subscriptions",
            "note-group" or "note" => "notes",
            "focus-segment" => "focus",
            _ => null
        };
    }

    private static bool IsPrivateDomainEnabled(IReadOnlySet<string>? enabledDomains, string domain) =>
        enabledDomains is null || enabledDomains.Contains(domain);

    private static Dictionary<string, string> FilterByDomains(IReadOnlyDictionary<string, string> records, IReadOnlySet<string> enabledDomains) =>
        records.Where(pair => GetPrivateDomain(pair.Key) is string domain && enabledDomains.Contains(domain))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

    private static Dictionary<string, string> MergeEnabledDomains(
        IReadOnlyDictionary<string, string> remote, IReadOnlyDictionary<string, string> mergedEnabled, IReadOnlySet<string> enabledDomains)
    {
        var result = remote.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        foreach (var key in result.Keys.Where(key => GetPrivateDomain(key) is string domain && enabledDomains.Contains(domain)).ToList())
            result.Remove(key);
        foreach (var (key, value) in mergedEnabled)
            result[key] = value;
        return result;
    }

    private static Dictionary<string, string> MergeBaselineForEnabledDomains(
        IReadOnlyDictionary<string, string> previous, IReadOnlyDictionary<string, string> mergedEnabled, IReadOnlySet<string> enabledDomains)
    {
        var result = previous.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        foreach (var key in result.Keys.Where(key => GetPrivateDomain(key) is string domain && enabledDomains.Contains(domain)).ToList())
            result.Remove(key);
        foreach (var (key, value) in mergedEnabled)
            result[key] = value;
        return result;
    }

    private static PrivateVaultConflictPreview BuildMultiHeadConflictPreview(
        RemotePrivateArchive archive, IReadOnlyDictionary<string, string> local, IReadOnlyDictionary<string, string> baseline,
        IReadOnlySet<string> enabledDomains)
    {
        var heads = archive.Heads.Select(head => new PrivateVaultConflictHead(
            head.Commit.CommitId,
            Strings.Format(Strings.PrivateVault_SnapshotLabelFormat, head.Commit.CreatedAtUtc.ToLocalTime(), head.Commit.CommitId[..Math.Min(8, head.Commit.CommitId.Length)]),
            head.Commit.CreatedAtUtc)).ToList();
        var conflicts = new List<PrivateVaultRecordConflict>();
        foreach (var key in archive.Heads.SelectMany(head => head.Commit.Records.Keys).Concat(local.Keys).Distinct(StringComparer.Ordinal))
        {
            var values = archive.Heads.Select(head => head.Commit.Records.TryGetValue(key, out var value) ? value : null).ToList();
            var remoteDiverges = values.Skip(1).Any(value => !string.Equals(values[0], value, StringComparison.Ordinal));
            local.TryGetValue(key, out var localValue);
            baseline.TryGetValue(key, out var oldValue);
            var localChanged = !string.Equals(oldValue, localValue, StringComparison.Ordinal);
            var remoteChanged = values.Any(value => !string.Equals(oldValue, value, StringComparison.Ordinal));
            var localConflict = localChanged && remoteChanged && values.Any(value => !string.Equals(value, localValue, StringComparison.Ordinal));
            if (!remoteDiverges && !localConflict)
                continue;
            var separator = key.IndexOf('/');
            var displayName = values.Where(value => value is not null).Select(value => GetRecordDisplayName(value!)).FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)) ?? key;
            var variants = archive.Heads.Select((head, index) => new PrivateVaultConflictVariant(
                head.Commit.CommitId, heads[index].Label, values[index] is not null, false,
                values[index] is null ? Strings.PrivateVault_RemovedInVersion : GetRecordPreviewText(values[index]!))).ToList();
            variants.Add(new PrivateVaultConflictVariant(PrivateVaultConstants.LocalVariantId, Strings.PrivateVault_CurrentLocalState, localValue is not null, true,
                localValue is null ? Strings.PrivateVault_MissingInLocalContext : GetRecordPreviewText(localValue)));
            conflicts.Add(new PrivateVaultRecordConflict(
                key, separator < 0 ? key : key[..separator], separator < 0 ? key : key[(separator + 1)..], displayName,
                GetPrivateDomain(key) is string domain && enabledDomains.Contains(domain), variants));
        }
        var canResolve = conflicts.All(record => record.DomainSyncEnabled);
        return new PrivateVaultConflictPreview(heads, conflicts, canResolve,
            canResolve
                ? Strings.PrivateVault_ChooseVersionNotice
                : Strings.PrivateVault_DisabledDomainsNotice);
    }

    private static string GetRecordDisplayName(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            foreach (var property in new[] { "title", "serviceName", "name", "description", "fullName" })
                if (doc.RootElement.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()))
                    return value.GetString()!;
        }
        catch (JsonException) { }
        return Strings.PrivateVault_UntitledRecord;
    }

    private static string GetRecordPreviewText(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var fields = document.RootElement.EnumerateObject()
                .Where(property => property.Name is not "ownerAccountId" and not "id" and not "taskId" and not "syncState" and not "remoteETag")
                .Select(property =>
                {
                    var value = property.Value.ValueKind switch
                    {
                        JsonValueKind.String => property.Value.GetString(),
                        JsonValueKind.Number => property.Value.ToString(),
                        JsonValueKind.True => Strings.Common_Yes,
                        JsonValueKind.False => Strings.Common_No,
                        JsonValueKind.Null => null,
                        _ => null
                    };
                    return string.IsNullOrWhiteSpace(value) ? null : $"{property.Name}: {value}";
                })
                .Where(value => value is not null)
                .Take(6)
                .ToList();
            if (fields.Count == 0)
                return Strings.PrivateVault_NoPreviewFields;
            var preview = string.Join(" · ", fields);
            return preview.Length <= 320 ? preview : preview[..320] + "…";
        }
        catch (JsonException) { return Strings.PrivateVault_InvalidRecordContent; }
    }

    private static void ValidatePrivateArchiveRecords(IReadOnlyDictionary<string, string> records)
    {
        var idsByType = records.Keys.Select(key => (Key: key, Separator: key.IndexOf('/')))
            .Where(item => item.Separator > 0)
            .GroupBy(item => item.Key[..item.Separator], StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(item => Guid.Parse(item.Key[(item.Separator + 1)..])).ToHashSet(), StringComparer.Ordinal);
        bool Has(string type, Guid id) => idsByType.TryGetValue(type, out var ids) && ids.Contains(id);
        foreach (var (key, json) in records)
        {
            var separator = key.IndexOf('/');
            if (separator <= 0 || !Guid.TryParse(key[(separator + 1)..], out var id))
                throw new InvalidDataException(Strings.Format(Strings.PrivateVault_InvalidRecordKey, key));
            switch (key[..separator])
            {
                case "payment-account":
                    if (JsonSerializer.Deserialize<PaymentAccount>(json, JsonOptions)?.Id != id)
                        throw new InvalidDataException(Strings.Format(Strings.PrivateVault_InvalidPaymentAccount, key));
                    break;
                case "purchase":
                    var purchase = JsonSerializer.Deserialize<Purchase>(json, JsonOptions) ?? throw new InvalidDataException(Strings.Format(Strings.PrivateVault_InvalidPurchase, key));
                    if (purchase.Id != id || !Has("payment-account", purchase.PaymentAccountId))
                        throw new InvalidDataException(Strings.Format(Strings.PrivateVault_PurchaseMissingPaymentAccount, id));
                    break;
                case "obligation":
                    var obligation = JsonSerializer.Deserialize<FinancialObligation>(json, JsonOptions) ?? throw new InvalidDataException(Strings.Format(Strings.PrivateVault_InvalidObligation, key));
                    if (obligation.Id != id || !Has("purchase", obligation.PurchaseId) || !Has("payment-account", obligation.PaymentAccountId))
                        throw new InvalidDataException(Strings.Format(Strings.PrivateVault_ObligationMissingDeps, id));
                    break;
                case "settlement":
                    var settlement = JsonSerializer.Deserialize<SettlementEntry>(json, JsonOptions) ?? throw new InvalidDataException(Strings.Format(Strings.PrivateVault_InvalidSettlement, key));
                    if (settlement.Id != id || (settlement.FinancialObligationId.HasValue && !Has("obligation", settlement.FinancialObligationId.Value)) ||
                        (settlement.ExpectedIncomeId.HasValue && !Has("income", settlement.ExpectedIncomeId.Value)) || settlement.BatchInvoicePaymentId.HasValue)
                        throw new InvalidDataException(Strings.Format(Strings.PrivateVault_SettlementMissingData, id));
                    break;
                case "subscription":
                    if (JsonSerializer.Deserialize<SubscriptionItem>(json, JsonOptions)?.Id != id)
                        throw new InvalidDataException(Strings.Format(Strings.PrivateVault_InvalidSubscription, key));
                    break;
                case "subscription-note":
                    var subNote = JsonSerializer.Deserialize<SubscriptionNote>(json, JsonOptions) ?? throw new InvalidDataException(Strings.Format(Strings.PrivateVault_InvalidSubscriptionNote, key));
                    if (subNote.Id != id || !Has("subscription", subNote.SubscriptionItemId))
                        throw new InvalidDataException(Strings.Format(Strings.PrivateVault_SubNoteMissingSub, id));
                    break;
                case "note-group":
                    if (JsonSerializer.Deserialize<NoteGroup>(json, JsonOptions)?.Id != id)
                        throw new InvalidDataException(Strings.Format(Strings.PrivateVault_InvalidNoteGroup, key));
                    break;
                case "note":
                    var note = JsonSerializer.Deserialize<NoteItem>(json, JsonOptions) ?? throw new InvalidDataException(Strings.Format(Strings.PrivateVault_InvalidNote, key));
                    if (note.Id != id || (note.GroupId.HasValue && !Has("note-group", note.GroupId.Value)))
                        throw new InvalidDataException(Strings.Format(Strings.PrivateVault_NoteMissingGroup, id));
                    break;
            }
        }
    }

    private static RecordTransferBundle ParseTransferBundle(string json, RecordTransferOperation operation)
    {
        var bundle = JsonSerializer.Deserialize<RecordTransferBundle>(json, JsonOptions)
            ?? throw new InvalidDataException(Strings.PrivateVault_InvalidTransferBundle);
        if (bundle.OperationId != operation.Id.ToString("N") || bundle.Records.Count == 0)
            throw new InvalidDataException(Strings.PrivateVault_TransferBundleMismatch);
        var normalized = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in bundle.Records)
        {
            var separator = key.IndexOf('/');
            if (separator <= 0 || separator == key.Length - 1)
                throw new InvalidDataException(Strings.PrivateVault_InvalidKeyInBundle);
            var kind = key[..separator] switch
            {
                "PaymentAccount" => "payment-account",
                "Purchase" => "purchase",
                "FinancialObligation" => "obligation",
                "SettlementEntry" => "settlement",
                "SubscriptionItem" => "subscription",
                "SubscriptionNote" => "subscription-note",
                "NoteGroup" => "note-group",
                "NoteItem" => "note",
                _ => throw new InvalidDataException(Strings.PrivateVault_UnsupportedTypeInBundle)
            };
            var id = Guid.Parse(key[(separator + 1)..]);
            normalized[$"{kind}/{id:D}"] = RemoveLocalOwnerIds(value);
        }
        return bundle with { Records = normalized };
    }

    private static void EnsurePrivateArchiveEnabled(ConnectedAccount account, string? bundleKind = null)
    {
        if (!account.EnableMeridianDataBackup)
            throw new UserSafeInvalidOperationException(Strings.PrivateVault_DisabledOnAccountTransferBlocked);
        if (bundleKind is not null && !IsArchiveDomainEnabled(account, bundleKind))
            throw new UserSafeInvalidOperationException(Strings.PrivateVault_DomainDisabledTransferBlocked);
        if (!account.GrantedScopes.Contains("drive.appdata", StringComparison.OrdinalIgnoreCase))
            throw new UserSafeInvalidOperationException(Strings.PrivateVault_DriveAuthRequiredForTransfer);
    }

    private static bool IsArchiveDomainEnabled(ConnectedAccount account, string kind) => kind switch
    {
        "Finance" => account.EnableFinanceBackup,
        "Subscription" => account.EnableSubscriptionsBackup,
        "Note" => account.EnableNotesBackup,
        _ => false
    };

    public async Task<int> ResolveConflictsUseGoogleAsync(
        MeridianDeskDbContext db,
        Guid accountId,
        IReadOnlyCollection<string> recordKeys,
        CancellationToken cancellationToken = default)
    {
        var state = await db.PrivateVaultSyncStates.FirstOrDefaultAsync(s => s.ConnectedAccountId == accountId, cancellationToken)
            ?? throw new UserSafeInvalidOperationException(Strings.PrivateVault_NoStateForAccount);
        var account = await db.ConnectedAccounts.FirstOrDefaultAsync(item => item.Id == accountId, cancellationToken)
            ?? throw new UserSafeInvalidOperationException(Strings.PrivateVault_GoogleAccountNotFound);
        var enabledDomains = GetEnabledPrivateDomains(account);
        var remote = DeserializeRecordMap(state.RemoteConflictSnapshotJson);
        var local = await BuildLocalRecordsAsync(db, accountId, cancellationToken, enabledDomains);
        var baseline = DeserializeRecordMap(state.LastKnownSnapshotJson);
        var enabledRemote = FilterByDomains(remote, enabledDomains);
        var enabledBaseline = FilterByDomains(baseline, enabledDomains);
        if (recordKeys.Any(key => GetPrivateDomain(key) is string domain && !enabledDomains.Contains(domain)))
            throw new UserSafeInvalidOperationException(Strings.PrivateVault_DomainBackupDisabled);
        var initialConflicts = FindConflicts(enabledBaseline, local, enabledRemote);
        var merged = MergeMaps(enabledBaseline, local, enabledRemote);
        foreach (var recordKey in recordKeys)
        {
            merged.Remove(recordKey);
            if (enabledRemote.TryGetValue(recordKey, out var remoteJson))
                merged[recordKey] = remoteJson;
        }
        var applied = await ApplyRecordsAsync(db, accountId, merged, cancellationToken, enabledDomains);
        var unresolved = initialConflicts.Where(key => !recordKeys.Contains(key, StringComparer.Ordinal)).ToList();
        state.LastKnownSnapshotJson = JsonSerializer.Serialize(MergeBaselineForEnabledDomains(baseline, BuildResolvedBaseline(enabledBaseline, enabledRemote, unresolved), enabledDomains), JsonOptions);
        state.RemoteConflictSnapshotJson = unresolved.Count == 0 ? null : JsonSerializer.Serialize(remote, JsonOptions);
        state.ConflictSummary = unresolved.Count == 0 ? null : Strings.Format(Strings.PrivateVault_UnresolvedConflictsRemaining, unresolved.Count);
        state.LastError = state.ConflictSummary;
        await db.SaveChangesAsync(cancellationToken);
        return applied;
    }

    public async Task ResolveConflictsKeepLocalAsync(
        MeridianDeskDbContext db,
        Guid accountId,
        IReadOnlyCollection<string> recordKeys,
        CancellationToken cancellationToken = default)
    {
        var state = await db.PrivateVaultSyncStates.FirstOrDefaultAsync(s => s.ConnectedAccountId == accountId, cancellationToken)
            ?? throw new UserSafeInvalidOperationException(Strings.PrivateVault_NoStateForAccount);
        var account = await db.ConnectedAccounts.FirstOrDefaultAsync(item => item.Id == accountId, cancellationToken)
            ?? throw new UserSafeInvalidOperationException(Strings.PrivateVault_GoogleAccountNotFound);
        var enabledDomains = GetEnabledPrivateDomains(account);
        var remote = DeserializeRecordMap(state.RemoteConflictSnapshotJson);
        var fullBaseline = DeserializeRecordMap(state.LastKnownSnapshotJson);
        var baseline = FilterByDomains(fullBaseline, enabledDomains);
        var local = await BuildLocalRecordsAsync(db, accountId, cancellationToken, enabledDomains);
        var enabledRemote = FilterByDomains(remote, enabledDomains);
        if (recordKeys.Any(key => GetPrivateDomain(key) is string domain && !enabledDomains.Contains(domain)))
            throw new UserSafeInvalidOperationException(Strings.PrivateVault_DomainBackupDisabled);
        var initialConflicts = FindConflicts(baseline, local, enabledRemote);
        var merged = MergeMaps(baseline, local, enabledRemote);
        await ApplyRecordsAsync(db, accountId, merged, cancellationToken, enabledDomains);
        var unresolved = initialConflicts.Where(key => !recordKeys.Contains(key, StringComparer.Ordinal)).ToList();
        state.LastKnownSnapshotJson = JsonSerializer.Serialize(MergeBaselineForEnabledDomains(fullBaseline, BuildResolvedBaseline(baseline, enabledRemote, unresolved), enabledDomains), JsonOptions);
        state.RemoteConflictSnapshotJson = unresolved.Count == 0 ? null : JsonSerializer.Serialize(remote, JsonOptions);
        state.ConflictSummary = unresolved.Count == 0 ? null : Strings.Format(Strings.PrivateVault_UnresolvedConflictsRemaining, unresolved.Count);
        state.LastError = state.ConflictSummary;
        await db.SaveChangesAsync(cancellationToken);
    }

    private byte[]? TryUnprotectLocalKey(string? encryptedKey)
    {
        if (string.IsNullOrWhiteSpace(encryptedKey))
            return null;
        var clear = vaultSession.UnprotectSecret(encryptedKey, KeyPurpose);
        if (string.IsNullOrWhiteSpace(clear))
            return null;
        try
        {
            var key = Convert.FromBase64String(clear);
            if (key.Length == 32)
                return key;
            CryptographicOperations.ZeroMemory(key);
            return null;
        }
        catch (FormatException) { return null; }
    }

    private static List<string> FindConflicts(
        IReadOnlyDictionary<string, string> baseline,
        IReadOnlyDictionary<string, string> local,
        IReadOnlyDictionary<string, string> remote) =>
        PrivateVaultDecisionEngine.FindConflicts(baseline, local, remote);

    private static Dictionary<string, string> MergeMaps(
        IReadOnlyDictionary<string, string> baseline,
        IReadOnlyDictionary<string, string> local,
        IReadOnlyDictionary<string, string> remote) =>
        PrivateVaultDecisionEngine.MergeMaps(baseline, local, remote);

    private static int CountDifferences(
        IReadOnlyDictionary<string, string> left,
        IReadOnlyDictionary<string, string> right) =>
        left.Keys.Concat(right.Keys).Distinct(StringComparer.Ordinal).Count(key =>
        {
            left.TryGetValue(key, out var a);
            right.TryGetValue(key, out var b);
            return !string.Equals(a, b, StringComparison.Ordinal);
        });

    private static IReadOnlyList<string> CountDifferences(
        IReadOnlyDictionary<string, string> left,
        IReadOnlyDictionary<string, string> right,
        bool listKeys) =>
        left.Keys.Concat(right.Keys).Distinct(StringComparer.Ordinal).Where(key =>
        {
            left.TryGetValue(key, out var a);
            right.TryGetValue(key, out var b);
            return !string.Equals(a, b, StringComparison.Ordinal);
        }).ToList();

    private static Dictionary<string, string> DeserializeRecordMap(string? json) =>
        string.IsNullOrWhiteSpace(json)
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonOptions) ?? new Dictionary<string, string>(StringComparer.Ordinal);

    private static Dictionary<string, string> BuildResolvedBaseline(
        IReadOnlyDictionary<string, string> previous,
        IReadOnlyDictionary<string, string> remote,
        IReadOnlyCollection<string> unresolvedConflicts) =>
        PrivateVaultDecisionEngine.BuildResolvedBaseline(previous, remote, unresolvedConflicts);

    private async Task<Dictionary<string, string>> BuildLocalRecordsAsync(
        MeridianDeskDbContext db,
        Guid accountId,
        CancellationToken cancellationToken,
        IReadOnlySet<string>? enabledDomains = null)
    {
        var records = new Dictionary<string, string>(StringComparer.Ordinal);
        await AddRecordsAsync(db.PaymentAccounts, records, "payment-account", accountId, x => x.Id, cancellationToken);
        await AddRecordsAsync(db.Purchases, records, "purchase", accountId, x => x.Id, cancellationToken);
        await AddRecordsAsync(db.FinancialObligations, records, "obligation", accountId, x => x.Id, cancellationToken);
        await AddRecordsAsync(db.BalanceSnapshots, records, "balance", accountId, x => x.Id, cancellationToken);
        await AddRecordsAsync(db.ExpectedIncomes, records, "income", accountId, x => x.Id, cancellationToken);
        await AddRecordsAsync(db.SettlementEntries, records, "settlement", accountId, x => x.Id, cancellationToken);
        await AddRecordsAsync(db.Subscriptions, records, "subscription", accountId, x => x.Id, cancellationToken);
        await AddRecordsAsync(db.SubscriptionNotes, records, "subscription-note", accountId, x => x.Id, cancellationToken);
        await AddRecordsAsync(db.NoteGroups, records, "note-group", accountId, x => x.Id, cancellationToken);
        await AddRecordsAsync(db.Notes, records, "note", accountId, x => x.Id, cancellationToken);
        await AddRecordsAsync(db.FocusTimeSegments, records, "focus-segment", accountId, x => x.Id, cancellationToken);
        return enabledDomains is null ? records : FilterByDomains(records, enabledDomains);
    }

    private async Task AddRecordsAsync<T>(
        DbSet<T> set,
        Dictionary<string, string> target,
        string kind,
        Guid accountId,
        Func<T, Guid> getId,
        CancellationToken cancellationToken) where T : class, IOwnedRecord
    {
        var rows = await set.AsNoTracking().Where(row => row.OwnerAccountId == accountId).ToListAsync(cancellationToken);
        foreach (var row in rows)
        {
            if (row is ISyncExcludableRecord excludable && excludable.ExcludeFromGoogleSync)
                continue;
            var json = _recordCodec.SerializeEntity(row);
            target[$"{kind}/{getId(row):D}"] = RemoveLocalOwnerIds(json);
        }
    }

    private static string RemoveLocalOwnerIds(string json)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(json);
        RemoveOwnerProperties(node);
        RemoveLocalTaskIds(node);
        return node?.ToJsonString(JsonOptions) ?? "{}";
    }

    private static void RemoveLocalTaskIds(System.Text.Json.Nodes.JsonNode? node)
    {
        if (node is System.Text.Json.Nodes.JsonObject obj)
        {
            obj.Remove("taskId");
            foreach (var property in obj.ToList())
                RemoveLocalTaskIds(property.Value);
        }
        else if (node is System.Text.Json.Nodes.JsonArray array)
        {
            foreach (var child in array)
                RemoveLocalTaskIds(child);
        }
    }

    private static void RemoveOwnerProperties(System.Text.Json.Nodes.JsonNode? node)
    {
        if (node is System.Text.Json.Nodes.JsonObject obj)
        {
            obj.Remove("ownerAccountId");
            foreach (var property in obj.ToList())
                RemoveOwnerProperties(property.Value);
        }
        else if (node is System.Text.Json.Nodes.JsonArray array)
        {
            foreach (var child in array)
                RemoveOwnerProperties(child);
        }
    }

    private async Task<int> ApplyRecordsAsync(
        MeridianDeskDbContext db,
        Guid accountId,
        Dictionary<string, string> records,
        CancellationToken cancellationToken,
        IReadOnlySet<string>? enabledDomains = null)
    {
        var changed = 0;
        var affectedTaskIds = IsPrivateDomainEnabled(enabledDomains, "focus") ? (await db.FocusTimeSegments
            .Where(s => s.OwnerAccountId == accountId && s.TaskId.HasValue)
            .Select(s => s.TaskId!.Value)
            .Distinct()
            .ToListAsync(cancellationToken)).ToHashSet() : new HashSet<Guid>();
        if (IsPrivateDomainEnabled(enabledDomains, "focus"))
        {
            foreach (var record in records.Where(pair => pair.Key.StartsWith("focus-segment/", StringComparison.Ordinal))
                         .Select(pair => JsonSerializer.Deserialize<FocusTimeSegment>(pair.Value, JsonOptions)))
            {
                if (record?.TaskId is Guid taskId)
                    affectedTaskIds.Add(taskId);
            }
        }
        if (IsPrivateDomainEnabled(enabledDomains, "finance"))
        {
            changed += await ApplyRecordsAsync(db.PaymentAccounts, db, records, "payment-account", accountId, x => x.Id, cancellationToken);
            changed += await ApplyRecordsAsync(db.Purchases, db, records, "purchase", accountId, x => x.Id, cancellationToken);
            changed += await ApplyRecordsAsync(db.FinancialObligations, db, records, "obligation", accountId, x => x.Id, cancellationToken);
            changed += await ApplyRecordsAsync(db.BalanceSnapshots, db, records, "balance", accountId, x => x.Id, cancellationToken);
            changed += await ApplyRecordsAsync(db.ExpectedIncomes, db, records, "income", accountId, x => x.Id, cancellationToken);
            changed += await ApplyRecordsAsync(db.SettlementEntries, db, records, "settlement", accountId, x => x.Id, cancellationToken);
        }
        if (IsPrivateDomainEnabled(enabledDomains, "subscriptions"))
        {
            changed += await ApplyRecordsAsync(db.Subscriptions, db, records, "subscription", accountId, x => x.Id, cancellationToken);
            changed += await ApplyRecordsAsync(db.SubscriptionNotes, db, records, "subscription-note", accountId, x => x.Id, cancellationToken);
        }
        if (IsPrivateDomainEnabled(enabledDomains, "notes"))
        {
            changed += await ApplyRecordsAsync(db.NoteGroups, db, records, "note-group", accountId, x => x.Id, cancellationToken);
            changed += await ApplyRecordsAsync(db.Notes, db, records, "note", accountId, x => x.Id, cancellationToken);
        }
        if (IsPrivateDomainEnabled(enabledDomains, "focus"))
            changed += await ApplyRecordsAsync(db.FocusTimeSegments, db, records, "focus-segment", accountId, x => x.Id, cancellationToken);

        if (IsPrivateDomainEnabled(enabledDomains, "focus"))
            await RebindFocusSegmentsAsync(db, accountId, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        foreach (var taskId in affectedTaskIds)
        {
            var segments = await db.FocusTimeSegments.Where(s => s.TaskId == taskId).ToListAsync(cancellationToken);
            var totalTicks = segments.Aggregate(0L, (sum, segment) => AddSignedTicks(sum, segment.ElapsedTicks));
            var entry = await db.FocusTimeEntries.FirstOrDefaultAsync(e => e.TaskId == taskId, cancellationToken);
            if (entry is null)
            {
                entry = new FocusTimeEntry { TaskId = taskId };
                db.FocusTimeEntries.Add(entry);
            }
            entry.ElapsedTicks = totalTicks;
            entry.TaskTitle = segments.OrderByDescending(s => s.UpdatedAtUtc).FirstOrDefault()?.TaskTitle ?? entry.TaskTitle;
            entry.UpdatedAtUtc = timeProvider.GetUtcNow();
        }
        return changed;
    }

    private static long AddSignedTicks(long current, long addition)
    {
        if (addition > 0 && current > long.MaxValue - addition)
            return long.MaxValue;
        if (addition < 0 && current < long.MinValue - addition)
            return long.MinValue;
        return current + addition;
    }

    private static void MarkFocusSegmentsSynced(MeridianDeskDbContext db, Guid accountId)
    {
        foreach (var segment in db.FocusTimeSegments.Local.Where(s => s.OwnerAccountId == accountId))
        {
            segment.SyncState = SyncState.Synced;
        }
    }

    private static async Task<int> ApplyRecordsAsync<T>(
        DbSet<T> set,
        MeridianDeskDbContext db,
        IReadOnlyDictionary<string, string> records,
        string kind,
        Guid accountId,
        Func<T, Guid> getId,
        CancellationToken cancellationToken) where T : class, IOwnedRecord
    {
        var prefix = kind + "/";
        var incoming = records.Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(pair => Guid.Parse(pair.Key.AsSpan(prefix.Length)), pair => JsonSerializer.Deserialize<T>(pair.Value, JsonOptions)!, EqualityComparer<Guid>.Default);
        var existing = await set.Where(row => row.OwnerAccountId == accountId).ToListAsync(cancellationToken);
        var byId = existing.ToDictionary(getId);
        var changed = 0;
        foreach (var row in existing.Where(row => !incoming.ContainsKey(getId(row))))
        {
            if (row is ISyncExcludableRecord excludable && excludable.ExcludeFromGoogleSync)
                continue;
            set.Remove(row);
            changed++;
        }
        foreach (var (id, row) in incoming)
        {
            if (row is null)
                throw new InvalidDataException(Strings.Format(Strings.PrivateVault_InvalidRecordInBundle, kind, id));
            row.OwnerAccountId = accountId;
            if (row is FocusTimeSegment segment)
                segment.TaskId = await ResolveTaskIdAsync(db, accountId, segment, cancellationToken);
            if (byId.TryGetValue(id, out var current))
            {
                if (current is ISyncExcludableRecord excludable && excludable.ExcludeFromGoogleSync)
                    continue;
                db.Entry(current).CurrentValues.SetValues(row);
            }
            else
            {
                set.Add(row);
            }
            changed++;
        }
        return changed;
    }

    private static async Task<Guid?> ResolveTaskIdAsync(MeridianDeskDbContext db, Guid ownerAccountId, FocusTimeSegment segment, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(segment.TaskExternalId) || string.IsNullOrWhiteSpace(segment.TaskListExternalId))
            return null;
        var ownerExternalId = await db.ConnectedAccounts.AsNoTracking().Where(account => account.Id == ownerAccountId)
            .Select(account => account.ExternalAccountId).FirstOrDefaultAsync(cancellationToken);
        if (!string.IsNullOrWhiteSpace(segment.TaskSourceAccountExternalId) &&
            !string.Equals(ownerExternalId, segment.TaskSourceAccountExternalId, StringComparison.Ordinal))
            return null;
        var list = await db.TaskListSources.AsNoTracking()
            .Where(x => x.ConnectedAccountId == ownerAccountId && x.ExternalTaskListId == segment.TaskListExternalId)
            .Select(x => (Guid?)x.Id).FirstOrDefaultAsync(cancellationToken);
        if (list is null)
            return null;
        return await db.TodoTasks.AsNoTracking()
            .Where(task => task.OwnerAccountId == ownerAccountId && task.TaskListSourceId == list && task.ExternalTaskId == segment.TaskExternalId)
            .Select(task => (Guid?)task.Id).FirstOrDefaultAsync(cancellationToken);
    }

    private static async Task RebindFocusSegmentsAsync(MeridianDeskDbContext db, Guid ownerAccountId, CancellationToken cancellationToken)
    {
        var segments = await db.FocusTimeSegments.Where(segment => segment.OwnerAccountId == ownerAccountId).ToListAsync(cancellationToken);
        foreach (var segment in segments)
        {
            if (!string.IsNullOrWhiteSpace(segment.TaskExternalId))
                segment.TaskId = await ResolveTaskIdAsync(db, ownerAccountId, segment, cancellationToken);
        }
    }

    public async Task<RemoteCompatibilityResult> CheckRemoteCompatibilityAsync(
        MeridianDeskDbContext db,
        ConnectedAccount account,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        var state = await db.PrivateVaultSyncStates.AsNoTracking()
            .FirstOrDefaultAsync(s => s.ConnectedAccountId == account.Id, cancellationToken);

        var keyFile = await drivePort.FindAsync(accessToken, KeyFileName, cancellationToken);
        var manifestFile = await drivePort.FindAsync(accessToken, GoogleRemoteManifestCodec.ManifestFileName, cancellationToken);
        var key = TryUnprotectLocalKey(state?.EncryptedAccountKey);
        try
        {
            if (key is null && keyFile is not null)
                key = await DownloadRecoveryKeyAsync(accessToken, keyFile.Id, account.ExternalAccountId, cancellationToken);

            if (key is null)
            {
                var currentFiles = await drivePort.FindAllAsync(accessToken, DataFileName, cancellationToken);
                var snapKey = currentFiles.FirstOrDefault(f => f.Name.EndsWith(".key.json", StringComparison.Ordinal));
                if (snapKey is not null)
                    key = await DownloadRecoveryKeyAsync(accessToken, snapKey.Id, account.ExternalAccountId, cancellationToken);
            }

            if (key is not null && manifestFile is not null)
            {
                var encryptedManifest = await drivePort.DownloadAsync(accessToken, manifestFile.Id, cancellationToken);
                var manifest = GoogleRemoteManifestCodec.TryDecryptManifest(account.ExternalAccountId, key, encryptedManifest);
                if (manifest is not null)
                {
                    if (manifest.ActiveRemoteSchemaVersion > CurrentRemoteSchemaVersion)
                    {
                        return new RemoteCompatibilityResult(
                            SyncHealthStatus.RemoteSchemaNewer,
                            manifest.ActiveRemoteSchemaVersion,
                            manifest.ActiveSeriesLabel,
                            manifest.LastSyncedWriteAtUtc,
                            Strings.Format(
                                Strings.GoogleCompat_RemoteSchemaNewerShort,
                                manifest.ActiveSeriesLabel,
                                manifest.LastSyncedWriteAtUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm"),
                                manifest.ActiveSeriesLabel));
                    }

                    return new RemoteCompatibilityResult(
                        SyncHealthStatus.Healthy,
                        manifest.ActiveRemoteSchemaVersion,
                        manifest.ActiveSeriesLabel,
                        manifest.LastSyncedWriteAtUtc,
                        null);
                }
            }

            return new RemoteCompatibilityResult(SyncHealthStatus.Healthy, CurrentRemoteSchemaVersion, CurrentRemoteSeriesLabel, null, null);
        }
        finally
        {
            if (key is not null)
                CryptographicOperations.ZeroMemory(key);
        }
    }

    public async Task<ManualCloudBackupInfo> CreateManualCloudBackupAsync(
        MeridianDeskDbContext db,
        ConnectedAccount account,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        EnsurePrivateArchiveEnabled(account);
        var enabledDomains = GetEnabledPrivateDomains(account);
        var localRecords = await BuildLocalRecordsAsync(db, account.Id, cancellationToken, enabledDomains);
        var pendingKeys = (await GetLocalPendingKeysAsync(db, account.Id, cancellationToken))
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToArray();

        var state = await db.PrivateVaultSyncStates.AsNoTracking()
            .FirstOrDefaultAsync(s => s.ConnectedAccountId == account.Id, cancellationToken);
        var key = await ResolveKeyForManualBackupAsync(account, accessToken, state, createIfMissing: true, cancellationToken);
        try
        {
            var now = timeProvider.GetUtcNow();
            var backupId = Guid.NewGuid().ToString("N")[..12];
            var fileName = GoogleRemoteManifestCodec.BuildManualBackupFileName(CurrentRemoteSchemaVersion, now, backupId);
            var keyFileName = GoogleRemoteManifestCodec.BuildManualBackupKeyFileName(fileName);

            var payload = new ManualCloudBackupPayload(
                BackupFormatVersion: 1,
                BackupId: backupId,
                GoogleAccountId: account.ExternalAccountId,
                SchemaVersion: CurrentRemoteSchemaVersion,
                SeriesLabel: CurrentRemoteSeriesLabel,
                CreatedAtUtc: now,
                IncludedDomains: enabledDomains.OrderBy(d => d, StringComparer.Ordinal).ToArray(),
                Records: localRecords,
                PendingKeys: pendingKeys);

            var (encryptedPayload, sha256Hex) = GoogleRemoteManifestCodec.EncryptManualBackup(account.ExternalAccountId, key, payload);
            var keyMaterial = Encoding.UTF8.GetBytes(GooglePrivateVaultCipher.SerializeRecoveryMaterial(account.ExternalAccountId, key));
            GoogleAppDataFile uploadedData;
            try
            {
                await drivePort.UploadAsync(accessToken, keyFileName, null, keyMaterial, cancellationToken);
                uploadedData = await drivePort.UploadAsync(accessToken, fileName, null, encryptedPayload, cancellationToken);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(encryptedPayload);
                CryptographicOperations.ZeroMemory(keyMaterial);
            }

            // Re-download and verify integrity before returning success.
            var verifyEncrypted = await drivePort.DownloadAsync(accessToken, uploadedData.Id, cancellationToken);
            var (verifiedPayload, verifiedSha) = GoogleRemoteManifestCodec.DecryptManualBackup(
                account.ExternalAccountId, key, verifyEncrypted, sha256Hex);

            return new ManualCloudBackupInfo(
                verifiedPayload.BackupId,
                fileName,
                keyFileName,
                verifiedPayload.SchemaVersion,
                verifiedPayload.SeriesLabel,
                verifiedPayload.CreatedAtUtc,
                verifiedSha,
                verifiedPayload.IncludedDomains,
                verifiedPayload.Records.Count,
                verifiedPayload.PendingKeys.Count);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public async Task<IReadOnlyList<ManualCloudBackupInfo>> ListManualCloudBackupsAsync(
        ConnectedAccount account,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        EnsurePrivateArchiveEnabled(account);
        var backupFiles = await drivePort.FindAllAsync(accessToken, GoogleRemoteManifestCodec.BackupFilePrefix, cancellationToken);
        var dataFiles = backupFiles
            .Where(f => !f.Name.EndsWith(".key.json", StringComparison.Ordinal))
            .ToList();
        var keyByName = backupFiles
            .Where(f => f.Name.EndsWith(".key.json", StringComparison.Ordinal))
            .ToDictionary(f => f.Name, StringComparer.Ordinal);

        var results = new List<ManualCloudBackupInfo>();
        foreach (var dataFile in dataFiles)
        {
            var keyFileName = GoogleRemoteManifestCodec.BuildManualBackupKeyFileName(dataFile.Name);
            byte[]? key = null;
            try
            {
                if (keyByName.TryGetValue(keyFileName, out var dedicatedKeyFile))
                {
                    key = await DownloadRecoveryKeyAsync(accessToken, dedicatedKeyFile.Id, account.ExternalAccountId, cancellationToken);
                }
                else
                {
                    var fallbackKeyFile = await drivePort.FindAsync(accessToken, KeyFileName, cancellationToken);
                    if (fallbackKeyFile is not null)
                        key = await DownloadRecoveryKeyAsync(accessToken, fallbackKeyFile.Id, account.ExternalAccountId, cancellationToken);
                }

                if (key is null)
                    continue;

                var encrypted = await drivePort.DownloadAsync(accessToken, dataFile.Id, cancellationToken);
                var (payload, sha) = GoogleRemoteManifestCodec.DecryptManualBackup(account.ExternalAccountId, key, encrypted);
                results.Add(new ManualCloudBackupInfo(
                    payload.BackupId,
                    dataFile.Name,
                    keyFileName,
                    payload.SchemaVersion,
                    payload.SeriesLabel,
                    payload.CreatedAtUtc,
                    sha,
                    payload.IncludedDomains,
                    payload.Records.Count,
                    payload.PendingKeys.Count));
            }
            finally
            {
                if (key is not null)
                    CryptographicOperations.ZeroMemory(key);
            }
        }

        return results.OrderByDescending(b => b.CreatedAtUtc).ThenByDescending(b => b.BackupId, StringComparer.Ordinal).ToList();
    }

    public async Task<bool> DeleteManualCloudBackupAsync(
        ConnectedAccount account,
        string accessToken,
        string backupId,
        CancellationToken cancellationToken = default)
    {
        EnsurePrivateArchiveEnabled(account);
        if (string.IsNullOrWhiteSpace(backupId))
            return false;

        var backupFiles = await drivePort.FindAllAsync(accessToken, GoogleRemoteManifestCodec.BackupFilePrefix, cancellationToken);
        var suffix = $"-{backupId}.json";
        var targetData = backupFiles.FirstOrDefault(f => f.Name.EndsWith(suffix, StringComparison.Ordinal));
        if (targetData is null)
            return false;

        var targetKeyName = GoogleRemoteManifestCodec.BuildManualBackupKeyFileName(targetData.Name);
        var targetKey = backupFiles.FirstOrDefault(f => string.Equals(f.Name, targetKeyName, StringComparison.Ordinal));

        // Delete data first, then its dedicated key file so no unreadable orphan remains on partial failure.
        await drivePort.DeleteAsync(accessToken, targetData.Id, cancellationToken);
        if (targetKey is not null)
            await drivePort.DeleteAsync(accessToken, targetKey.Id, cancellationToken);

        return true;
    }

    public async Task<ManualCloudBackupRestorePreview> PreviewManualCloudBackupRestoreAsync(
        MeridianDeskDbContext db,
        ConnectedAccount account,
        string accessToken,
        string backupId,
        CancellationToken cancellationToken = default)
    {
        EnsurePrivateArchiveEnabled(account);
        var (info, payload) = await DownloadSingleManualBackupIsolatedAsync(account, accessToken, backupId, cancellationToken);

        var enabledDomains = GetEnabledPrivateDomains(account);
        var localRecords = await BuildLocalRecordsAsync(db, account.Id, cancellationToken, enabledDomains);
        var backupEnabledRecords = FilterByDomains(payload.Records, enabledDomains);

        var newInBackup = backupEnabledRecords.Keys.Count(k => !localRecords.ContainsKey(k));
        var changedInBackup = backupEnabledRecords.Count(kv => localRecords.TryGetValue(kv.Key, out var cur) && !string.Equals(cur, kv.Value, StringComparison.Ordinal));
        var localOnly = localRecords.Keys.Count(k => !backupEnabledRecords.ContainsKey(k));

        return new ManualCloudBackupRestorePreview(
            info,
            localRecords.Count,
            backupEnabledRecords.Count,
            newInBackup,
            changedInBackup,
            localOnly,
            payload.IncludedDomains,
            payload.PendingKeys);
    }

    public async Task<PrivateVaultSyncResult> RestoreManualCloudBackupLocallyAsync(
        MeridianDeskDbContext db,
        ConnectedAccount account,
        string accessToken,
        string backupId,
        CancellationToken cancellationToken = default)
    {
        EnsurePrivateArchiveEnabled(account);
        var (_, payload) = await DownloadSingleManualBackupIsolatedAsync(account, accessToken, backupId, cancellationToken);

        var enabledDomains = GetEnabledPrivateDomains(account);
        await CreateRotatingProtectionBackupIfDeletingAsync(db, account.Id, payload.Records, enabledDomains, cancellationToken);
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        var applied = await ApplyRecordsAsync(db, account.Id, payload.Records, cancellationToken, enabledDomains);
        await db.SaveChangesAsync(cancellationToken);
        await tx.CommitAsync(cancellationToken);

        // Strictly local restore: never pushes to Drive or overwrites the active cloud stream.
        return new PrivateVaultSyncResult(applied, payload.PendingKeys.Count, [], null);
    }

    public async Task<ManualCloudBackupPromoteResult> PromoteManualCloudBackupToActiveAsync(
        MeridianDeskDbContext db,
        ConnectedAccount account,
        string accessToken,
        string backupId,
        CancellationToken cancellationToken = default)
    {
        EnsurePrivateArchiveEnabled(account);
        var (_, payload) = await DownloadSingleManualBackupIsolatedAsync(account, accessToken, backupId, cancellationToken);

        var state = await db.PrivateVaultSyncStates.FirstOrDefaultAsync(s => s.ConnectedAccountId == account.Id, cancellationToken);
        if (state is null)
        {
            state = new PrivateVaultSyncState { ConnectedAccountId = account.Id };
            db.PrivateVaultSyncStates.Add(state);
        }

        var key = await ResolveKeyForManualBackupAsync(account, accessToken, state, createIfMissing: true, cancellationToken);
        try
        {
            state.EncryptedAccountKey = vaultSession.ProtectSecret(Convert.ToBase64String(key), KeyPurpose);

            var keyFile = await drivePort.FindAsync(accessToken, KeyFileName, cancellationToken);
            if (keyFile is null)
            {
                var recoveryJson = Encoding.UTF8.GetBytes(GooglePrivateVaultCipher.SerializeRecoveryMaterial(account.ExternalAccountId, key));
                try { keyFile = await drivePort.UploadAsync(accessToken, KeyFileName, null, recoveryJson, cancellationToken); }
                finally { CryptographicOperations.ZeroMemory(recoveryJson); }
            }
            state.KeyFileId = keyFile.Id;

            // Inspect current active stream so we preserve it as a recoverable manual backup BEFORE promoting.
            var existingStreamFiles = await drivePort.FindAllAsync(accessToken, DataFileName, cancellationToken);
            var existingCommits = new List<(GoogleAppDataFile File, PrivateVaultCommit Commit)>();
            foreach (var file in existingStreamFiles.Where(f => !f.Name.EndsWith(".key.json", StringComparison.Ordinal)))
            {
                try
                {
                    var encrypted = await drivePort.DownloadAsync(accessToken, file.Id, cancellationToken);
                    var plaintext = GooglePrivateVaultCipher.Decrypt(account.ExternalAccountId, key, encrypted);
                    try
                    {
                        var commit = JsonSerializer.Deserialize<PrivateVaultCommit>(plaintext, JsonOptions);
                        if (commit is not null && string.Equals(commit.GoogleAccountId, account.ExternalAccountId, StringComparison.Ordinal))
                            existingCommits.Add((file, commit));
                    }
                    finally { CryptographicOperations.ZeroMemory(plaintext); }
                }
                catch
                {
                    // Continue inspecting other commits even if one legacy file is unreadable.
                }
            }

            string? preservedBackupId = null;
            var priorHeadIds = Array.Empty<string>();
            var allPriorCommitIds = existingCommits.Select(c => c.Commit.CommitId).Distinct(StringComparer.Ordinal).ToArray();
            if (existingCommits.Count > 0)
            {
                var compacted = existingCommits.SelectMany(c => c.Commit.CompactedCommitIds ?? []).ToHashSet(StringComparer.Ordinal);
                var active = existingCommits.Where(c => !compacted.Contains(c.Commit.CommitId)).ToList();
                var parents = active.SelectMany(c => c.Commit.ParentCommitIds.Where(p => !compacted.Contains(p))).ToHashSet(StringComparer.Ordinal);
                var heads = active.Where(c => !parents.Contains(c.Commit.CommitId))
                    .GroupBy(c => c.Commit.CommitId, StringComparer.Ordinal).Select(g => g.First()).ToList();
                priorHeadIds = heads.Select(h => h.Commit.CommitId).Order(StringComparer.Ordinal).ToArray();

                if (heads.Count > 0 && heads[0].Commit.Records.Count > 0)
                {
                    var preserveNow = timeProvider.GetUtcNow();
                    preservedBackupId = Guid.NewGuid().ToString("N")[..12];
                    var preserveFileName = GoogleRemoteManifestCodec.BuildManualBackupFileName(CurrentRemoteSchemaVersion, preserveNow, preservedBackupId);
                    var preserveKeyName = GoogleRemoteManifestCodec.BuildManualBackupKeyFileName(preserveFileName);
                    var preservePayload = new ManualCloudBackupPayload(
                        BackupFormatVersion: 1,
                        BackupId: preservedBackupId,
                        GoogleAccountId: account.ExternalAccountId,
                        SchemaVersion: CurrentRemoteSchemaVersion,
                        SeriesLabel: CurrentRemoteSeriesLabel,
                        CreatedAtUtc: preserveNow,
                        IncludedDomains: ["finance", "focus", "notes", "subscriptions"],
                        Records: new Dictionary<string, string>(heads[0].Commit.Records, StringComparer.Ordinal),
                        PendingKeys: []);
                    var (encPreserve, preserveSha) = GoogleRemoteManifestCodec.EncryptManualBackup(account.ExternalAccountId, key, preservePayload);
                    var keyMat = Encoding.UTF8.GetBytes(GooglePrivateVaultCipher.SerializeRecoveryMaterial(account.ExternalAccountId, key));
                    GoogleAppDataFile uploadedPreserve;
                    try
                    {
                        await drivePort.UploadAsync(accessToken, preserveKeyName, null, keyMat, cancellationToken);
                        uploadedPreserve = await drivePort.UploadAsync(accessToken, preserveFileName, null, encPreserve, cancellationToken);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(encPreserve);
                        CryptographicOperations.ZeroMemory(keyMat);
                    }
                    var verifyPreserve = await drivePort.DownloadAsync(accessToken, uploadedPreserve.Id, cancellationToken);
                    GoogleRemoteManifestCodec.DecryptManualBackup(account.ExternalAccountId, key, verifyPreserve, preserveSha);
                }
            }

            var newGenerationId = Guid.NewGuid().ToString("N");
            var promotedAt = timeProvider.GetUtcNow();
            var promotedRecords = new Dictionary<string, string>(payload.Records, StringComparer.Ordinal);
            var operationId = $"promote-backup:{backupId}:{newGenerationId}";
            var contentHash = ComputeMapHash(promotedRecords);
            var newCommitId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                account.ExternalAccountId + "|" + ComputeKeyFingerprint(key) + "|" + operationId + "|" +
                string.Join(",", priorHeadIds) + "|" + string.Join(",", allPriorCommitIds.Order(StringComparer.Ordinal)) + "|" + contentHash))).ToLowerInvariant();

            var newCommit = new PrivateVaultCommit(
                2,
                account.ExternalAccountId,
                newCommitId,
                priorHeadIds,
                operationId,
                promotedAt,
                promotedRecords,
                [],
                allPriorCommitIds);

            var packageJson = JsonSerializer.SerializeToUtf8Bytes(newCommit, JsonOptions);
            var encryptedCommit = GooglePrivateVaultCipher.Encrypt(account.ExternalAccountId, key, packageJson);
            GoogleAppDataFile uploadedCommit;
            try
            {
                await PreserveSnapshotKeyAsync(accessToken, account.ExternalAccountId, key, newCommitId, cancellationToken);
                uploadedCommit = await drivePort.UploadAsync(accessToken, DataFileName + newCommitId, null, encryptedCommit, cancellationToken);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(packageJson);
                CryptographicOperations.ZeroMemory(encryptedCommit);
            }

            // Re-read the promoted commit to verify integrity before moving the remote head pointer.
            var verifyCommitBytes = await drivePort.DownloadAsync(accessToken, uploadedCommit.Id, cancellationToken);
            var verifyCommitPlain = GooglePrivateVaultCipher.Decrypt(account.ExternalAccountId, key, verifyCommitBytes);
            try
            {
                var verified = JsonSerializer.Deserialize<PrivateVaultCommit>(verifyCommitPlain, JsonOptions);
                if (verified is null || !string.Equals(verified.CommitId, newCommitId, StringComparison.Ordinal))
                    throw new InvalidDataException(Strings.PrivateVault_InvalidSnapshot);
            }
            finally { CryptographicOperations.ZeroMemory(verifyCommitPlain); }

            var manifestFile = await drivePort.FindAsync(accessToken, GoogleRemoteManifestCodec.ManifestFileName, cancellationToken);
            var newManifest = new GoogleRemoteHeadManifest(
                ManifestVersion: 1,
                GoogleAccountId: account.ExternalAccountId,
                ActiveRemoteSchemaVersion: CurrentRemoteSchemaVersion,
                ActiveSeriesLabel: CurrentRemoteSeriesLabel,
                ActiveStreamPrefix: DataFileName,
                ActiveHeadCommitId: newCommitId,
                LastSyncedWriteAtUtc: promotedAt,
                ActiveSegmentGenerationId: newGenerationId);
            await UploadManifestAsync(accessToken, account.ExternalAccountId, key, manifestFile?.Id, newManifest, cancellationToken);

            // Verify manifest on Drive after upload.
            var verifyManifestFile = await drivePort.FindAsync(accessToken, GoogleRemoteManifestCodec.ManifestFileName, cancellationToken)
                ?? throw new InvalidDataException(Strings.PrivateVault_InvalidSnapshot);
            var verifyManifestBytes = await drivePort.DownloadAsync(accessToken, verifyManifestFile.Id, cancellationToken);
            var verifiedManifest = GoogleRemoteManifestCodec.TryDecryptManifest(account.ExternalAccountId, key, verifyManifestBytes);
            if (verifiedManifest is null || !string.Equals(verifiedManifest.ActiveSegmentGenerationId, newGenerationId, StringComparison.Ordinal))
                throw new InvalidDataException(Strings.PrivateVault_InvalidSnapshot);

            // Prune superseded active stream files (manual backups are untouched).
            foreach (var oldFile in existingStreamFiles.Where(f =>
                         !GoogleRemoteManifestCodec.IsProtectedCloudFile(f.Name) &&
                         !string.Equals(f.Name, DataFileName + newCommitId, StringComparison.Ordinal) &&
                         !string.Equals(f.Name, DataFileName + newCommitId + ".key.json", StringComparison.Ordinal)))
            {
                await drivePort.DeleteAsync(accessToken, oldFile.Id, cancellationToken);
            }

            state.RemoteFileId = uploadedCommit.Id;
            state.RemoteRevision = uploadedCommit.Revision;
            state.LastKnownCommitIdsJson = JsonSerializer.Serialize(new[] { newCommitId }, JsonOptions);
            state.LastKnownSnapshotJson = JsonSerializer.Serialize(promotedRecords, JsonOptions);
            state.LastAcceptedSegmentGenerationId = newGenerationId;
            state.RemoteSchemaVersion = CurrentRemoteSchemaVersion;
            state.LastSyncedWriteAtUtc = promotedAt;
            state.LastUploadedAtUtc = promotedAt;
            state.RemoteConflictSnapshotJson = null;
            state.ConflictSummary = null;
            state.LastError = null;
            await db.SaveChangesAsync(cancellationToken);

            return new ManualCloudBackupPromoteResult(true, newCommitId, newGenerationId, preservedBackupId, null);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public async Task<DriveDeletionPreview> PreviewFullDriveDeletionAsync(
        ConnectedAccount account,
        string accessToken,
        CancellationToken cancellationToken = default)
    {
        EnsurePrivateArchiveEnabled(account);
        var allPrivateFiles = await drivePort.FindAllAsync(accessToken, "meridian-private-vault-", cancellationToken);
        var manifestFile = await drivePort.FindAsync(accessToken, GoogleRemoteManifestCodec.ManifestFileName, cancellationToken);

        var manualBackupFiles = allPrivateFiles.Count(f => f.Name.StartsWith(GoogleRemoteManifestCodec.BackupFilePrefix, StringComparison.Ordinal));
        var keyAndManifestFiles = (manifestFile is not null ? 1 : 0) +
                                  allPrivateFiles.Count(f => string.Equals(f.Name, KeyFileName, StringComparison.Ordinal) ||
                                                             f.Name.EndsWith(".key.json", StringComparison.Ordinal));
        var activeStreamFiles = allPrivateFiles.Count(f =>
            !f.Name.StartsWith(GoogleRemoteManifestCodec.BackupFilePrefix, StringComparison.Ordinal) &&
            !string.Equals(f.Name, KeyFileName, StringComparison.Ordinal) &&
            !f.Name.EndsWith(".key.json", StringComparison.Ordinal));
        var totalFiles = allPrivateFiles.Count + (manifestFile is not null ? 1 : 0);

        return new DriveDeletionPreview(
            account.Id,
            account.Email,
            totalFiles,
            activeStreamFiles,
            manualBackupFiles,
            keyAndManifestFiles,
            BuildFullDriveDeletionPhrase(account.Email));
    }

    public async Task<DriveDeletionResult> DeleteAllMeridianDriveDataAsync(
        MeridianDeskDbContext db,
        ConnectedAccount account,
        string accessToken,
        string typedConfirmationPhrase,
        CancellationToken cancellationToken = default)
    {
        EnsurePrivateArchiveEnabled(account);
        var expectedPhrase = BuildFullDriveDeletionPhrase(account.Email);
        if (!string.Equals(typedConfirmationPhrase?.Trim(), expectedPhrase, StringComparison.OrdinalIgnoreCase))
        {
            return new DriveDeletionResult(false, 0, Strings.PrivateVault_DeletePhraseMismatch);
        }

        var allPrivateFiles = await drivePort.FindAllAsync(accessToken, "meridian-private-vault-", cancellationToken);
        var manifestFile = await drivePort.FindAsync(accessToken, GoogleRemoteManifestCodec.ManifestFileName, cancellationToken);

        var allToDelete = new List<GoogleAppDataFile>(allPrivateFiles);
        if (manifestFile is not null && allToDelete.All(f => !string.Equals(f.Id, manifestFile.Id, StringComparison.Ordinal)))
            allToDelete.Add(manifestFile);

        // Delete data and manifest files FIRST, then key files LAST.
        var nonKeyFiles = allToDelete
            .Where(f => !string.Equals(f.Name, KeyFileName, StringComparison.Ordinal) &&
                        !f.Name.EndsWith(".key.json", StringComparison.Ordinal))
            .ToList();
        var keyFiles = allToDelete
            .Where(f => string.Equals(f.Name, KeyFileName, StringComparison.Ordinal) ||
                        f.Name.EndsWith(".key.json", StringComparison.Ordinal))
            .ToList();

        var deleted = 0;
        foreach (var file in nonKeyFiles)
        {
            await drivePort.DeleteAsync(accessToken, file.Id, cancellationToken);
            deleted++;
        }
        foreach (var file in keyFiles)
        {
            await drivePort.DeleteAsync(accessToken, file.Id, cancellationToken);
            deleted++;
        }

        // Verify Drive is completely empty of Meridian files before clearing local state.
        var remainingPrivate = await drivePort.FindAllAsync(accessToken, "meridian-private-vault-", cancellationToken);
        var remainingManifest = await drivePort.FindAsync(accessToken, GoogleRemoteManifestCodec.ManifestFileName, cancellationToken);
        if (remainingPrivate.Count > 0 || remainingManifest is not null)
        {
            return new DriveDeletionResult(false, deleted, Strings.PrivateVault_DeleteVerificationFailed);
        }

        var state = await db.PrivateVaultSyncStates.FirstOrDefaultAsync(s => s.ConnectedAccountId == account.Id, cancellationToken);
        if (state is not null)
        {
            state.RemoteFileId = null;
            state.KeyFileId = null;
            state.EncryptedAccountKey = null;
            state.RemoteRevision = null;
            state.LastKnownCommitIdsJson = null;
            state.LastKnownSnapshotJson = null;
            state.LastAcceptedSegmentGenerationId = null;
            state.RemoteConflictSnapshotJson = null;
            state.ConflictSummary = null;
            state.LastError = null;
            await db.SaveChangesAsync(cancellationToken);
        }

        return new DriveDeletionResult(true, deleted, null);
    }

    public static string BuildFullDriveDeletionPhrase(string accountEmail) =>
        $"APAGAR BACKUPS DE {accountEmail.Trim()}";

    private async Task CreateRotatingProtectionBackupIfDeletingAsync(
        MeridianDeskDbContext db,
        Guid accountId,
        IReadOnlyDictionary<string, string> incomingRecords,
        IReadOnlySet<string>? enabledDomains,
        CancellationToken cancellationToken)
    {
        if (vaultSession is not VaultSessionService sessionService || !sessionService.IsVaultOpened)
            return;

        var localRecords = await BuildLocalRecordsAsync(db, accountId, cancellationToken, enabledDomains);
        var willDeleteAny = localRecords.Keys.Any(k => !incomingRecords.ContainsKey(k));
        if (!willDeleteAny)
            return;

        var settings = await db.Settings.AsNoTracking().FirstOrDefaultAsync(cancellationToken);
        var limit = settings?.RotatingBackupLimit ?? 3;
        await sessionService.CreateRotatingProtectionBackupAsync(limit, cancellationToken: cancellationToken);
    }

    private async Task<(ManualCloudBackupInfo Info, ManualCloudBackupPayload Payload)> DownloadSingleManualBackupIsolatedAsync(
        ConnectedAccount account,
        string accessToken,
        string backupId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(backupId))
            throw new UserSafeInvalidOperationException(Strings.PrivateVault_NoCloudCopyYet);

        var backupFiles = await drivePort.FindAllAsync(accessToken, GoogleRemoteManifestCodec.BackupFilePrefix, cancellationToken);
        var suffix = $"-{backupId}.json";
        var targetData = backupFiles.FirstOrDefault(f => f.Name.EndsWith(suffix, StringComparison.Ordinal))
            ?? throw new UserSafeInvalidOperationException(Strings.PrivateVault_NoCloudCopyYet);

        var keyFileName = GoogleRemoteManifestCodec.BuildManualBackupKeyFileName(targetData.Name);
        var targetKeyFile = backupFiles.FirstOrDefault(f => string.Equals(f.Name, keyFileName, StringComparison.Ordinal));
        byte[]? key = null;
        try
        {
            if (targetKeyFile is not null)
            {
                key = await DownloadRecoveryKeyAsync(accessToken, targetKeyFile.Id, account.ExternalAccountId, cancellationToken);
            }
            else
            {
                var fallbackKeyFile = await drivePort.FindAsync(accessToken, KeyFileName, cancellationToken)
                    ?? throw new CryptographicException(Strings.PrivateVault_MissingRecoveryKey);
                key = await DownloadRecoveryKeyAsync(accessToken, fallbackKeyFile.Id, account.ExternalAccountId, cancellationToken);
            }

            var encrypted = await drivePort.DownloadAsync(accessToken, targetData.Id, cancellationToken);
            var (payload, sha) = GoogleRemoteManifestCodec.DecryptManualBackup(account.ExternalAccountId, key, encrypted);
            var info = new ManualCloudBackupInfo(
                payload.BackupId,
                targetData.Name,
                keyFileName,
                payload.SchemaVersion,
                payload.SeriesLabel,
                payload.CreatedAtUtc,
                sha,
                payload.IncludedDomains,
                payload.Records.Count,
                payload.PendingKeys.Count);
            return (info, payload);
        }
        finally
        {
            if (key is not null)
                CryptographicOperations.ZeroMemory(key);
        }
    }

    private async Task<byte[]> ResolveKeyForManualBackupAsync(
        ConnectedAccount account,
        string accessToken,
        PrivateVaultSyncState? state,
        bool createIfMissing,
        CancellationToken cancellationToken)
    {
        var key = TryUnprotectLocalKey(state?.EncryptedAccountKey);
        if (key is not null)
            return key;

        var keyFile = await drivePort.FindAsync(accessToken, KeyFileName, cancellationToken);
        if (keyFile is not null)
            return await DownloadRecoveryKeyAsync(accessToken, keyFile.Id, account.ExternalAccountId, cancellationToken);

        var commitFiles = await drivePort.FindAllAsync(accessToken, DataFileName, cancellationToken);
        var snapKey = commitFiles.FirstOrDefault(f => f.Name.EndsWith(".key.json", StringComparison.Ordinal));
        if (snapKey is not null)
            return await DownloadRecoveryKeyAsync(accessToken, snapKey.Id, account.ExternalAccountId, cancellationToken);

        if (!createIfMissing)
            throw new CryptographicException(Strings.PrivateVault_MissingRecoveryKey);

        return GooglePrivateVaultCipher.CreateAccountKey();
    }

    private async Task UploadManifestAsync(
        string accessToken,
        string externalAccountId,
        byte[] key,
        string? existingManifestFileId,
        GoogleRemoteHeadManifest manifest,
        CancellationToken cancellationToken)
    {
        var encrypted = GoogleRemoteManifestCodec.EncryptManifest(externalAccountId, key, manifest);
        try
        {
            await drivePort.UploadAsync(accessToken, GoogleRemoteManifestCodec.ManifestFileName, existingManifestFileId, encrypted, cancellationToken);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encrypted);
        }
    }

    private sealed record RecordTransferBundle(string OperationId, string Kind, string RootRecordId, Dictionary<string, string> Records);
    private sealed record PrivateVaultCommit(int Version, string GoogleAccountId, string CommitId, string[] ParentCommitIds, string OperationId, DateTimeOffset CreatedAtUtc, Dictionary<string, string> Records, string[]? InsertedKeys = null, string[]? CompactedCommitIds = null);
    private sealed record HeadResolutionIdentity(Dictionary<string, string> Selections, string[] ParentHeadIds);
    private sealed record RemotePrivateArchive(byte[] Key, List<(GoogleAppDataFile File, PrivateVaultCommit Commit)> Commits,
        List<(GoogleAppDataFile File, PrivateVaultCommit Commit)> Heads, Dictionary<string, string> Records);
}
