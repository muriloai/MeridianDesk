using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Sync;
using Microsoft.Data.Sqlite;

namespace MeridianDesk.Infrastructure.VaultUpgrade;

public sealed class VaultUpgradeService(
    TimeProvider timeProvider,
    IReadOnlyList<IVaultMigrationStep>? customSteps = null,
    int? targetSchemaVersionOverride = null,
    string? targetSeriesLabelOverride = null) : IVaultUpgrader
{
    public const int CurrentSchemaVersionValue = 1;
    public static readonly IReadOnlyList<IVaultMigrationStep> ProductionSteps = [];

    public int CurrentSchemaVersion => targetSchemaVersionOverride ?? CurrentSchemaVersionValue;
    public string CurrentSeriesLabel => targetSeriesLabelOverride ?? VaultPaths.CurrentDefaultSeriesLabel;

    public async Task<VaultUpgradeResult> UpgradeVaultAsync(
        string sourceVaultFilePath,
        string secret,
        bool isRecoveryKey,
        IProgress<VaultUpgradeProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(() => UpgradeVaultCore(sourceVaultFilePath, secret, isRecoveryKey, progress, cancellationToken), cancellationToken);
    }

    public async Task<VaultRestoreResult> RestoreFromBackupAsync(
        string backupFilePath,
        string destinationDirectory,
        string? secret = null,
        bool isRecoveryKey = false,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(() => RestoreFromBackupCore(backupFilePath, destinationDirectory, secret, isRecoveryKey), cancellationToken);
    }

    private VaultUpgradeResult UpgradeVaultCore(
        string sourceVaultFilePath,
        string secret,
        bool isRecoveryKey,
        IProgress<VaultUpgradeProgress>? progress,
        CancellationToken cancellationToken)
    {
        var fullSourcePath = Path.GetFullPath(sourceVaultFilePath);
        var targetDir = Path.GetDirectoryName(fullSourcePath) ?? AppContext.BaseDirectory;
        var inspector = new VaultInspector(CurrentSchemaVersion, CurrentSeriesLabel);
        var inspection = inspector.InspectFile(fullSourcePath);

        if (inspection.Status == VaultInspectionStatus.NotFound)
        {
            return new VaultUpgradeResult(false, null, null, 0, CurrentSchemaVersion, null, CurrentSeriesLabel, 0, Strings.Vault_NoneFoundInSelectedFolder);
        }

        if (inspection.Status is VaultInspectionStatus.NotMeridianVault or VaultInspectionStatus.CorruptedHeader)
        {
            return new VaultUpgradeResult(false, null, null, 0, CurrentSchemaVersion, null, CurrentSeriesLabel, 0,
                inspection.ErrorMessage ?? Strings.Vault_InvalidOrCorruptedMetadata);
        }

        if (inspection.Status == VaultInspectionStatus.NewerThanApp)
        {
            return new VaultUpgradeResult(false, null, null, inspection.FileSchemaVersion, CurrentSchemaVersion,
                inspection.FileSeriesLabel, CurrentSeriesLabel, 0,
                Strings.Format(Strings.Vault_SchemaNewerShort, inspection.FileSeriesLabel,
                    inspection.LastDataWriteAtUtc?.ToLocalTime().ToString("dd/MM/yyyy HH:mm") ?? "-",
                    inspection.FileSeriesLabel));
        }

        var isLegacyFlat = inspection.Status == VaultInspectionStatus.LegacyFlatNeedsUpgrade;
        MdVaultHeaderData sourceHeader;
        if (isLegacyFlat)
        {
            var legacyMeta = VaultCrypto.DeserializeMetadata(File.ReadAllText(Path.Combine(targetDir, "vault.meta.json")))!;
            sourceHeader = new MdVaultHeaderData(
                MdVaultHeader.CurrentContainerFormatVersion,
                1,
                legacyMeta.SchemaVersion,
                legacyMeta.VaultId,
                legacyMeta.CreatedAtUtc,
                legacyMeta.UpdatedAtUtc,
                legacyMeta.UpdatedAtUtc,
                $"v{legacyMeta.SchemaVersion}.0",
                "1.0.0",
                "en",
                legacyMeta.PasswordEnvelope,
                legacyMeta.RecoveryEnvelope,
                DisplayName: legacyMeta.DisplayName);
            fullSourcePath = Path.Combine(targetDir, "vault.db");
        }
        else
        {
            sourceHeader = MdVaultHeader.TryRead(fullSourcePath)!;
        }

        progress?.Report(new VaultUpgradeProgress(VaultUpgradePhase.ValidatingPassword, Strings.Upgrade_ProgressValidating));
        if (!inspector.TryVerifyCredentialsReadOnly(fullSourcePath, secret, isRecoveryKey, out var masterKey) || masterKey is null)
        {
            return new VaultUpgradeResult(false, null, null, sourceHeader.SchemaVersion, CurrentSchemaVersion,
                sourceHeader.SeriesLabel, CurrentSeriesLabel, 0,
                isRecoveryKey ? Strings.Vault_InvalidRecoveryKey : Strings.Vault_IncorrectPassword);
        }

        var stepChain = ResolveMigrationChain(sourceHeader.SchemaVersion, CurrentSchemaVersion);
        if (sourceHeader.SchemaVersion < CurrentSchemaVersion && stepChain is null)
        {
            CryptographicOperations.ZeroMemory(masterKey);
            return new VaultUpgradeResult(false, null, null, sourceHeader.SchemaVersion, CurrentSchemaVersion,
                sourceHeader.SeriesLabel, CurrentSeriesLabel, 0,
                Strings.Format(Strings.Vault_SchemaIncompatible, Path.GetFileName(fullSourcePath), sourceHeader.SchemaVersion, CurrentSchemaVersion));
        }
        stepChain ??= [];

        var fileLength = new FileInfo(fullSourcePath).Length;
        var requiredBytes = Math.Max(16L * 1024 * 1024, (long)(fileLength * 2.5));
        var spaceCheck = ValidateWritableDestinationAndSpace(targetDir, requiredBytes);
        if (!spaceCheck.IsSuccess)
        {
            CryptographicOperations.ZeroMemory(masterKey);
            return new VaultUpgradeResult(false, null, null, sourceHeader.SchemaVersion, CurrentSchemaVersion,
                sourceHeader.SeriesLabel, CurrentSeriesLabel, 0, spaceCheck.ErrorMessage);
        }

        var now = timeProvider.GetUtcNow();
        var siblingBackupPath = VaultPaths.BuildSiblingBackupPath(fullSourcePath, sourceHeader.SeriesLabel, now);
        var siblingBackupTmpPath = siblingBackupPath + ".tmp";
        var baseName = VaultPaths.ExtractBaseName(fullSourcePath);
        var newVaultPath = VaultPaths.BuildVersionedVaultFilePath(targetDir, baseName, CurrentSeriesLabel);
        var upgradingTmpPath = newVaultPath + ".upgrading.tmp";
        var lockPath = fullSourcePath + ".lock";

        FileStream? lockStream = null;
        try
        {
            lockStream = AcquireExclusiveLockOrThrow(lockPath);
        }
        catch (Exception ex)
        {
            CryptographicOperations.ZeroMemory(masterKey);
            return new VaultUpgradeResult(false, null, null, sourceHeader.SchemaVersion, CurrentSchemaVersion,
                sourceHeader.SeriesLabel, CurrentSeriesLabel, 0, MapActionableIoError(ex, targetDir, requiredBytes));
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            // ------------------------------------------------------------------
            // STEP 1: Create and prove sibling .bkp BEFORE touching anything else
            // ------------------------------------------------------------------
            progress?.Report(new VaultUpgradeProgress(VaultUpgradePhase.CreatingAndVerifyingBackup, Strings.Upgrade_ProgressCreatingBackup));
            TryDeleteFileQuietly(siblingBackupTmpPath);

            MdVaultHeader.InitializeNewFileHeader(siblingBackupTmpPath, sourceHeader);

            VaultAuditSnapshot sourceSnapshot;
            using (var sourceConn = SqlCipherConnectionFactory.OpenEncryptedConnection(
                fullSourcePath, masterKey, readOnly: false, useMdVaultVfs: !isLegacyFlat, synchronousFull: true))
            {
                using (var chk = sourceConn.CreateCommand())
                {
                    chk.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                    chk.ExecuteNonQuery();
                }

                VaultIntegrityAuditor.VerifyLowLevelDatabaseIntegrity(sourceConn);
                sourceSnapshot = VaultIntegrityAuditor.CaptureSnapshot(sourceConn);

                using var bkpConn = SqlCipherConnectionFactory.OpenEncryptedConnection(
                    siblingBackupTmpPath, masterKey, readOnly: false, useMdVaultVfs: true, synchronousFull: true);
                sourceConn.BackupDatabase(bkpConn);
            }

            SqlCipherConnectionFactory.CheckpointAndClearPools(siblingBackupTmpPath, masterKey, useMdVaultVfs: true);
            TryDeleteSidecarFiles(siblingBackupTmpPath);
            FlushFileToDisk(siblingBackupTmpPath);

            // Prove the .bkp opens cleanly in ReadOnly and passes all integrity checks
            if (!MdVaultHeader.HasMagic(siblingBackupTmpPath) || MdVaultHeader.TryRead(siblingBackupTmpPath) is null)
                throw new InvalidDataException(Strings.Upgrade_BackupVerificationFailed);

            using (var verifyBkpConn = SqlCipherConnectionFactory.OpenEncryptedConnection(
                siblingBackupTmpPath, masterKey, readOnly: true, useMdVaultVfs: true))
            {
                VaultIntegrityAuditor.VerifyLowLevelDatabaseIntegrity(verifyBkpConn);
                if (sourceHeader.SchemaVersion >= 1)
                {
                    var uv = VaultSchemaSignatureHelper.ReadUserVersion(verifyBkpConn);
                    if (uv != 0 && uv != sourceHeader.SchemaVersion)
                        throw new InvalidDataException(Strings.Upgrade_BackupVerificationFailed);
                }
            }
            SqliteConnection.ClearAllPools();

            if (File.Exists(siblingBackupPath))
                throw new IOException("Backup file already exists; refusing to overwrite.");
            File.Move(siblingBackupTmpPath, siblingBackupPath, overwrite: false);

            // ------------------------------------------------------------------
            // STEP 2: Convert into isolated .upgrading.tmp alongside
            // ------------------------------------------------------------------
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new VaultUpgradeProgress(VaultUpgradePhase.MigratingSchema, Strings.Upgrade_ProgressMigrating));
            TryDeleteFileQuietly(upgradingTmpPath);

            var appVersion = ResolveAppVersion();
            var targetHeader = sourceHeader with
            {
                SequenceNumber = sourceHeader.SequenceNumber + 1,
                SchemaVersion = CurrentSchemaVersion,
                SeriesLabel = CurrentSeriesLabel,
                MinAppVersion = appVersion,
                UpdatedAtUtc = now
            };
            MdVaultHeader.InitializeNewFileHeader(upgradingTmpPath, targetHeader);

            using (var src = SqlCipherConnectionFactory.OpenEncryptedConnection(
                siblingBackupPath, masterKey, readOnly: true, useMdVaultVfs: true))
            using (var dst = SqlCipherConnectionFactory.OpenEncryptedConnection(
                upgradingTmpPath, masterKey, readOnly: false, useMdVaultVfs: true, synchronousFull: true))
            {
                src.BackupDatabase(dst);
            }

            var workConn = SqlCipherConnectionFactory.OpenEncryptedConnection(
                upgradingTmpPath, masterKey, readOnly: false, useMdVaultVfs: true, synchronousFull: true);
            try
            {
                VaultSchemaSignatureHelper.EnsureSchemaHistoryTable(workConn);
                var ctx = new VaultMigrationStepContext(masterKey, siblingBackupPath, upgradingTmpPath, appVersion, now);

                foreach (var step in stepChain)
                {
                    var sw = Stopwatch.StartNew();
                    if (step.IsFullRebuild)
                    {
                        workConn.Dispose();
                        SqlCipherConnectionFactory.CheckpointAndClearPools(upgradingTmpPath, masterKey, useMdVaultVfs: true);
                        TryDeleteSidecarFiles(upgradingTmpPath);

                        var rebuildSrcPath = upgradingTmpPath + ".stage.tmp";
                        TryDeleteFileQuietly(rebuildSrcPath);
                        File.Move(upgradingTmpPath, rebuildSrcPath, overwrite: true);
                        MdVaultHeader.InitializeNewFileHeader(upgradingTmpPath, targetHeader);

                        workConn = SqlCipherConnectionFactory.OpenEncryptedConnection(
                            upgradingTmpPath, masterKey, readOnly: false, useMdVaultVfs: true, synchronousFull: true);
                        try
                        {
                            using (var stageSrc = SqlCipherConnectionFactory.OpenEncryptedConnection(
                                rebuildSrcPath, masterKey, readOnly: true, useMdVaultVfs: true))
                            {
                                step.ApplyFullRebuild(stageSrc, workConn, ctx);
                            }

                            VaultSchemaSignatureHelper.EnsureSchemaHistoryTable(workConn);
                            using var tx = workConn.BeginTransaction();
                            VaultSchemaSignatureHelper.WriteUserVersion(workConn, tx, step.ToVersion);
                            var sig = VaultSchemaSignatureHelper.ComputeSchemaSignature(workConn);
                            var tableCount = VaultIntegrityAuditor.CaptureSnapshot(workConn).Tables.Count;
                            sw.Stop();
                            VaultSchemaSignatureHelper.InsertHistoryEntry(
                                workConn, tx, step.FromVersion, step.ToVersion, step.TargetSeriesLabel,
                                appVersion, "FullRebuild", step.StepKey, now, sw.ElapsedMilliseconds, tableCount, sig);
                            tx.Commit();
                        }
                        finally
                        {
                            SqlCipherConnectionFactory.CheckpointAndClearPools(rebuildSrcPath, masterKey, useMdVaultVfs: true);
                            TryDeleteFileQuietly(rebuildSrcPath);
                            TryDeleteSidecarFiles(rebuildSrcPath);
                        }
                    }
                    else
                    {
                        using var tx = workConn.BeginTransaction();
                        step.ApplySql(workConn, tx, ctx);
                        VaultSchemaSignatureHelper.WriteUserVersion(workConn, tx, step.ToVersion);
                        tx.Commit();

                        sw.Stop();
                        using var histTx = workConn.BeginTransaction();
                        var sig = VaultSchemaSignatureHelper.ComputeSchemaSignature(workConn);
                        var tableCount = VaultIntegrityAuditor.CaptureSnapshot(workConn).Tables.Count;
                        VaultSchemaSignatureHelper.InsertHistoryEntry(
                            workConn, histTx, step.FromVersion, step.ToVersion, step.TargetSeriesLabel,
                            appVersion, "SqlStep", step.StepKey, now, sw.ElapsedMilliseconds, tableCount, sig);
                        histTx.Commit();
                    }
                }

                if (stepChain.Count == 0 && isLegacyFlat)
                {
                    var sw = Stopwatch.StartNew();
                    using var tx = workConn.BeginTransaction();
                    VaultSchemaSignatureHelper.WriteUserVersion(workConn, tx, CurrentSchemaVersion);
                    var sig = VaultSchemaSignatureHelper.ComputeSchemaSignature(workConn);
                    var tableCount = VaultIntegrityAuditor.CaptureSnapshot(workConn).Tables.Count;
                    sw.Stop();
                    VaultSchemaSignatureHelper.InsertHistoryEntry(
                        workConn, tx, sourceHeader.SchemaVersion, CurrentSchemaVersion, CurrentSeriesLabel,
                        appVersion, "ContainerUpgrade", "UpgradeLegacyFlatToSingleFile", now, sw.ElapsedMilliseconds, tableCount, sig);
                    tx.Commit();
                }

                progress?.Report(new VaultUpgradeProgress(VaultUpgradePhase.AuditingIntegrity, Strings.Upgrade_ProgressAuditing));
                var afterSnapshot = VaultIntegrityAuditor.CaptureSnapshot(workConn);
                VaultIntegrityAuditor.VerifyUpgrade(sourceSnapshot, afterSnapshot, workConn, masterKey, stepChain);
            }
            finally
            {
                workConn.Dispose();
            }

            // ------------------------------------------------------------------
            // STEP 3: Checkpoint, verify final candidate, promote, remove old
            // ------------------------------------------------------------------
            progress?.Report(new VaultUpgradeProgress(VaultUpgradePhase.ActivatingNewVault, Strings.Upgrade_ProgressActivating));
            SqlCipherConnectionFactory.CheckpointAndClearPools(upgradingTmpPath, masterKey, useMdVaultVfs: true);
            TryDeleteSidecarFiles(upgradingTmpPath);
            FlushFileToDisk(upgradingTmpPath);

            int verifiedTables;
            using (var finalVerify = SqlCipherConnectionFactory.OpenEncryptedConnection(
                upgradingTmpPath, masterKey, readOnly: true, useMdVaultVfs: true))
            {
                VaultIntegrityAuditor.VerifyLowLevelDatabaseIntegrity(finalVerify);
                var uv = VaultSchemaSignatureHelper.ReadUserVersion(finalVerify);
                if (uv != CurrentSchemaVersion)
                    throw new InvalidOperationException(Strings.Vault_MigrationIntegrityFailed);
                verifiedTables = VaultIntegrityAuditor.CaptureSnapshot(finalVerify).Tables.Count;
            }
            SqliteConnection.ClearAllPools();

            if (!string.Equals(fullSourcePath, newVaultPath, StringComparison.OrdinalIgnoreCase))
            {
                if (File.Exists(newVaultPath))
                    throw new IOException("Destination vault file already exists; refusing to overwrite.");
                File.Move(upgradingTmpPath, newVaultPath, overwrite: false);
                if (!isLegacyFlat && File.Exists(fullSourcePath))
                {
                    SqlCipherConnectionFactory.CheckpointAndClearPools(fullSourcePath, masterKey, useMdVaultVfs: true);
                    TryDeleteSidecarFiles(fullSourcePath);
                    File.Delete(fullSourcePath);
                }
            }
            else
            {
                File.Replace(upgradingTmpPath, newVaultPath, null, ignoreMetadataErrors: true);
            }

            progress?.Report(new VaultUpgradeProgress(VaultUpgradePhase.Completed, Strings.Upgrade_ProgressCompleted));
            return new VaultUpgradeResult(
                Succeeded: true,
                NewVaultFilePath: newVaultPath,
                SiblingBackupFilePath: siblingBackupPath,
                FromSchemaVersion: sourceHeader.SchemaVersion,
                ToSchemaVersion: CurrentSchemaVersion,
                FromSeriesLabel: sourceHeader.SeriesLabel,
                ToSeriesLabel: CurrentSeriesLabel,
                VerifiedTableCount: verifiedTables,
                ErrorMessage: null);
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException(nameof(VaultUpgradeService), "UpgradeVaultCore", ex);
            SqliteConnection.ClearAllPools();
            TryDeleteFileQuietly(upgradingTmpPath);
            TryDeleteSidecarFiles(upgradingTmpPath);
            TryDeleteFileQuietly(siblingBackupTmpPath);

            var msg = MapActionableIoError(ex, targetDir, requiredBytes);
            return new VaultUpgradeResult(false, null, null, sourceHeader.SchemaVersion, CurrentSchemaVersion,
                sourceHeader.SeriesLabel, CurrentSeriesLabel, 0, msg);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(masterKey);
            lockStream?.Dispose();
            TryDeleteFileQuietly(lockPath);
        }
    }

    private VaultRestoreResult RestoreFromBackupCore(
        string backupFilePath,
        string destinationDirectory,
        string? secret,
        bool isRecoveryKey)
    {
        var fullBkp = Path.GetFullPath(backupFilePath);
        if (!File.Exists(fullBkp))
            return new VaultRestoreResult(false, false, null, 0, null, null, Strings.Vault_BackupFileNotFound);

        // Strictly ReadOnly non-destructive inspection: never touches name, extension, or bytes of backupFilePath!
        if (!MdVaultHeader.HasMagic(fullBkp))
        {
            return new VaultRestoreResult(false, false, null, 0, null, null, Strings.Vault_BackupNotValidMeridian);
        }

        var header = MdVaultHeader.TryRead(fullBkp);
        if (header is null)
        {
            return new VaultRestoreResult(false, false, null, 0, null, null, Strings.Vault_BackupCorruptedUntouched);
        }

        if (header.SchemaVersion > CurrentSchemaVersion)
        {
            return new VaultRestoreResult(false, false, null, header.SchemaVersion, header.SeriesLabel, header.LastDataWriteAtUtc,
                Strings.Format(Strings.Vault_BackupNewerThanApp, header.SeriesLabel, CurrentSeriesLabel));
        }

        if (!string.IsNullOrEmpty(secret))
        {
            var inspector = new VaultInspector(CurrentSchemaVersion, CurrentSeriesLabel);
            if (!inspector.TryVerifyCredentialsReadOnly(fullBkp, secret, isRecoveryKey, out var masterKey) || masterKey is null)
            {
                return new VaultRestoreResult(false, false, null, header.SchemaVersion, header.SeriesLabel, header.LastDataWriteAtUtc,
                    isRecoveryKey ? Strings.Vault_InvalidRecoveryKey : Strings.Vault_IncorrectPassword);
            }

            try
            {
                using var conn = SqlCipherConnectionFactory.OpenEncryptedConnection(fullBkp, masterKey, readOnly: true, useMdVaultVfs: true);
                VaultIntegrityAuditor.VerifyLowLevelDatabaseIntegrity(conn);
            }
            catch (Exception ex)
            {
                AppDiagnosticLog.Default.RecordException(nameof(VaultUpgradeService), "RestoreVerifyReadOnly", ex);
                return new VaultRestoreResult(false, false, null, header.SchemaVersion, header.SeriesLabel, header.LastDataWriteAtUtc,
                    Strings.Vault_BackupCorruptedUntouched);
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                CryptographicOperations.ZeroMemory(masterKey);
            }
        }

        var targetDir = Path.GetFullPath(destinationDirectory);
        if (!VaultPaths.CanWriteToDirectory(targetDir))
        {
            return new VaultRestoreResult(false, false, null, header.SchemaVersion, header.SeriesLabel, header.LastDataWriteAtUtc,
                Strings.Vault_NoWritePermissionDestination);
        }

        var restoredPath = VaultPaths.BuildRestoredVaultFilePath(targetDir, Path.GetFileName(fullBkp), header.SeriesLabel, timeProvider.GetUtcNow());
        var restoredTmpPath = restoredPath + ".restore.tmp";
        try
        {
            using (var src = new FileStream(fullBkp, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var dst = new FileStream(restoredTmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                src.CopyTo(dst);
                dst.Flush(flushToDisk: true);
            }

            File.Move(restoredTmpPath, restoredPath, overwrite: false);

            return new VaultRestoreResult(
                Succeeded: true,
                RequiresUpgrade: header.SchemaVersion < CurrentSchemaVersion,
                RestoredVaultFilePath: restoredPath,
                SchemaVersion: header.SchemaVersion,
                SeriesLabel: header.SeriesLabel,
                LastDataWriteAtUtc: header.LastDataWriteAtUtc,
                ErrorMessage: null);
        }
        catch (Exception ex)
        {
            TryDeleteFileQuietly(restoredTmpPath);
            AppDiagnosticLog.Default.RecordException(nameof(VaultUpgradeService), "RestoreCopy", ex);
            return new VaultRestoreResult(false, false, null, header.SchemaVersion, header.SeriesLabel, header.LastDataWriteAtUtc,
                MapActionableIoError(ex, targetDir, new FileInfo(fullBkp).Length));
        }
    }

    private IReadOnlyList<IVaultMigrationStep>? ResolveMigrationChain(int fromVersion, int toVersion)
    {
        if (fromVersion >= toVersion)
            return [];

        var steps = (customSteps ?? ProductionSteps).ToList();
        var chain = new List<IVaultMigrationStep>();
        var cursor = fromVersion;
        while (cursor < toVersion)
        {
            var next = steps.FirstOrDefault(s => s.FromVersion == cursor && s.ToVersion <= toVersion);
            if (next is null)
                return null;
            chain.Add(next);
            cursor = next.ToVersion;
        }
        return chain;
    }

    private static Core.Common.Result ValidateWritableDestinationAndSpace(string directory, long requiredBytes)
    {
        if (!VaultPaths.CanWriteToDirectory(directory))
        {
            return Core.Common.Result.Fail(Strings.Format(Strings.Upgrade_ErrorNoWritePermission, directory));
        }

        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(directory));
            if (!string.IsNullOrEmpty(root))
            {
                var drive = new DriveInfo(root);
                if (drive.IsReady && drive.AvailableFreeSpace < requiredBytes)
                {
                    var neededMb = Math.Max(1, (long)Math.Ceiling(requiredBytes / (1024.0 * 1024.0)));
                    return Core.Common.Result.Fail(Strings.Format(Strings.Upgrade_ErrorInsufficientDiskSpace, neededMb, root));
                }
            }
        }
        catch
        {
            // DriveInfo can throw on UNC paths; write probe already succeeded
        }

        return Core.Common.Result.Ok();
    }

    private static string MapActionableIoError(Exception ex, string directory, long requiredBytes)
    {
        if (ex is Core.Common.UserSafeException or InvalidOperationException or InvalidDataException)
            return ErrorSanitizer.ToUserSafeMessage(ex, Strings.Vault_MigrationFailedGeneric);

        if (ex is UnauthorizedAccessException)
            return Strings.Format(Strings.Upgrade_ErrorNoWritePermission, directory);

        if (ex is IOException ioEx)
        {
            var hresult = ioEx.HResult & 0xFFFF;
            if (hresult is 0x70 or 0x27) // ERROR_DISK_FULL / ERROR_HANDLE_DISK_FULL
            {
                var neededMb = Math.Max(1, (long)Math.Ceiling(requiredBytes / (1024.0 * 1024.0)));
                var root = Path.GetPathRoot(Path.GetFullPath(directory)) ?? directory;
                return Strings.Format(Strings.Upgrade_ErrorInsufficientDiskSpace, neededMb, root);
            }
            if (hresult is 0x20 or 0x21) // Sharing / Lock violation
            {
                return Strings.Upgrade_ErrorFileInUse;
            }
        }

        return ErrorSanitizer.ToUserSafeMessage(ex, Strings.Vault_MigrationFailedGeneric);
    }

    private static FileStream AcquireExclusiveLockOrThrow(string lockPath) =>
        new(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    private static void FlushFileToDisk(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        fs.Flush(flushToDisk: true);
    }

    private static void TryDeleteSidecarFiles(string basePath)
    {
        TryDeleteFileQuietly(basePath + "-wal");
        TryDeleteFileQuietly(basePath + "-shm");
        TryDeleteFileQuietly(basePath + "-journal");
    }

    private static void TryDeleteFileQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup of temp/sidecar files
        }
    }

    private static string ResolveAppVersion()
    {
        var info = Assembly.GetEntryAssembly()?
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plusIdx = info.IndexOf('+');
            return plusIdx >= 0 ? info[..plusIdx] : info;
        }
        return typeof(VaultUpgradeService).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
    }
}
