using System.IO.Compression;
using System.Security.Cryptography;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Settings;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Sync;
using Microsoft.Data.Sqlite;

namespace MeridianDesk.Infrastructure.Vault;

/// <summary>
/// Read-only view of vault session lifecycle state for background observers.
/// </summary>
public interface IVaultSessionState
{
    VaultPaths Paths { get; }
    bool IsVaultOpened { get; }
    bool IsUiLocked { get; }
    bool HasUnlockedOnce { get; }
    VaultMetadata? CurrentMetadata { get; }
    event EventHandler? StateChanged;
}

public interface IVaultSession : IVaultSessionState, IDisposable
{
    MeridianDeskDbContext CreateDbContext();
    string ProtectSecret(string plaintext, string purpose);
    string? UnprotectSecret(string? protectedValue, string purpose);
    void UpdatePaths(VaultPaths newPaths);
    Task<Result<string>> CreateVaultAsync(string password, Argon2Parameters? kdfOverride = null, CancellationToken cancellationToken = default);
    Task<Result> UnlockWithPasswordAsync(string password, CancellationToken cancellationToken = default);
    Task<Result> UnlockWithRecoveryKeyAsync(string recoveryKey, string newPassword, Argon2Parameters? kdfOverride = null, CancellationToken cancellationToken = default);
    Task<Result> ChangePasswordAsync(string currentPassword, string newPassword, Argon2Parameters? kdfOverride = null, CancellationToken cancellationToken = default);
    void LockUi();
    Task<Result> UnlockUiWithPasswordAsync(string password, CancellationToken cancellationToken = default);
    Task<Result<string>> CreateEncryptedBackupAsync(string? destinationDirectory = null, CancellationToken cancellationToken = default);
    Task<Result> RestoreBackupAsync(string backupZipPath, VaultPaths targetPaths, CancellationToken cancellationToken = default);
    void CloseVault();
}

public sealed class VaultSessionService(TimeProvider timeProvider, VaultPaths? initialPaths = null) : IVaultSession
{
    private readonly object _sync = new();
    private byte[]? _masterKey;
    private FileStream? _lockStream;

    public VaultPaths Paths { get; private set; } = initialPaths ?? VaultPaths.CreateDefault();
    public bool IsVaultOpened => _masterKey is not null;
    public bool IsUiLocked { get; private set; } = true;
    public bool HasUnlockedOnce { get; private set; }
    public VaultMetadata? CurrentMetadata { get; private set; }
    public event EventHandler? StateChanged;

    public void UpdatePaths(VaultPaths newPaths)
    {
        lock (_sync)
        {
            if (IsVaultOpened)
            {
                throw new UserSafeException(Strings.Vault_CannotChangeFolderWhileOpen);
            }
            Paths = newPaths;
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public MeridianDeskDbContext CreateDbContext()
    {
        lock (_sync)
        {
            if (_masterKey is null)
            {
                throw new UserSafeException(Strings.Vault_NotOpen);
            }
            return SqlCipherConnectionFactory.CreateDbContext(Paths.DatabasePath, _masterKey);
        }
    }

    public string ProtectSecret(string plaintext, string purpose)
    {
        lock (_sync)
        {
            if (_masterKey is null)
            {
                throw new UserSafeException(Strings.Vault_NotOpen);
            }
            return VaultCrypto.ProtectSecret(_masterKey, plaintext, purpose);
        }
    }

    public string? UnprotectSecret(string? protectedValue, string purpose)
    {
        if (string.IsNullOrWhiteSpace(protectedValue))
        {
            return null;
        }

        lock (_sync)
        {
            if (_masterKey is null)
            {
                throw new UserSafeException(Strings.Vault_NotOpen);
            }
            return VaultCrypto.TryUnprotectSecret(_masterKey, protectedValue, purpose);
        }
    }

    public async Task<Result<string>> CreateVaultAsync(
        string password,
        Argon2Parameters? kdfOverride = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Length < 6)
        {
            return Result<string>.Fail(Strings.Vault_PasswordMinLength);
        }

        if (Paths.VaultExists())
        {
            return Result<string>.Fail(Strings.Vault_AlreadyExistsInSelectedFolder);
        }

        if (!VaultPaths.CanWriteToDirectory(Paths.DataDirectory))
        {
            return Result<string>.Fail(Strings.Vault_NoWritePermissionSelected);
        }

        Directory.CreateDirectory(Paths.DataDirectory);
        Directory.CreateDirectory(Paths.BackupDirectory);

        if (!TryAcquireLock())
        {
            return Result<string>.Fail(Strings.Vault_InUseByAnotherProcess);
        }

        var masterKey = VaultCrypto.GenerateMasterKey();
        try
        {
            var now = timeProvider.GetUtcNow();
            var (metadata, recoveryKey) = VaultCrypto.CreateVaultMetadata(
                masterKey,
                password,
                VaultSchemaMigrator.CurrentSchemaVersion,
                now,
                kdfOverride);

            using (var db = SqlCipherConnectionFactory.CreateDbContext(Paths.DatabasePath, masterKey))
            {
                await db.Database.EnsureCreatedAsync(cancellationToken);
                db.Settings.Add(new VaultSettings
                {
                    Id = 1,
                    TimeZoneId = TimeZoneInfo.Local.Id,
                    FirstDayOfWeek = DayOfWeek.Monday,
                    TodayHorizonDays = 7,
                    BackupDirectory = Paths.BackupDirectory
                });
                await db.SaveChangesAsync(cancellationToken);
            }

            await File.WriteAllTextAsync(Paths.MetadataPath, VaultCrypto.SerializeMetadata(metadata), cancellationToken);

            lock (_sync)
            {
                _masterKey = masterKey;
                CurrentMetadata = metadata;
                IsUiLocked = false;
                HasUnlockedOnce = true;
            }

            StateChanged?.Invoke(this, EventArgs.Empty);
            return Result<string>.Ok(recoveryKey);
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException(nameof(VaultSessionService), "CreateVaultAsync", ex);
            CryptographicOperations.ZeroMemory(masterKey);
            ReleaseLock();
            return Result<string>.Fail(ErrorSanitizer.ToUserSafeMessage(ex, Strings.Vault_CreateFailed, Strings.Error_Cancelled));
        }
    }

    public async Task<Result> UnlockWithPasswordAsync(string password, CancellationToken cancellationToken = default)
    {
        if (!Paths.VaultExists())
        {
            return Result.Fail(Strings.Vault_NoneFoundInSelectedFolder);
        }

        if (IsVaultOpened)
        {
            return await UnlockUiWithPasswordAsync(password, cancellationToken);
        }

        if (!TryAcquireLock())
        {
            return Result.Fail(Strings.Vault_AlreadyOpenElsewhere);
        }

        try
        {
            var metaJson = await File.ReadAllTextAsync(Paths.MetadataPath, cancellationToken);
            var metadata = VaultCrypto.DeserializeMetadata(metaJson);
            if (metadata is null)
            {
                ReleaseLock();
                return Result.Fail(Strings.Vault_InvalidOrCorruptedMetadata);
            }

            var masterKey = VaultCrypto.TryUnprotectWithPassword(metadata, password);
            if (masterKey is null)
            {
                ReleaseLock();
                return Result.Fail(Strings.Vault_IncorrectPassword);
            }

            if (!VerifyDatabaseCanOpen(Paths.DatabasePath, masterKey))
            {
                CryptographicOperations.ZeroMemory(masterKey);
                ReleaseLock();
                return Result.Fail(Strings.Vault_CannotOpenSelectedFile);
            }

            var migrationResult = VaultSchemaMigrator.MigrateIfNeeded(Paths, metadata, masterKey, timeProvider);
            if (!migrationResult.IsSuccess)
            {
                CryptographicOperations.ZeroMemory(masterKey);
                ReleaseLock();
                return Result.Fail(migrationResult.ErrorMessage ?? Strings.Vault_MigrationFailedGeneric);
            }

            lock (_sync)
            {
                _masterKey = masterKey;
                CurrentMetadata = migrationResult.Value;
                IsUiLocked = false;
                HasUnlockedOnce = true;
            }

            StateChanged?.Invoke(this, EventArgs.Empty);
            return Result.Ok();
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException(nameof(VaultSessionService), "UnlockWithPasswordAsync", ex);
            ReleaseLock();
            return Result.Fail(ErrorSanitizer.ToUserSafeMessage(ex, Strings.Vault_UnlockFailed, Strings.Error_Cancelled));
        }
    }

    public async Task<Result> UnlockWithRecoveryKeyAsync(
        string recoveryKey,
        string newPassword,
        Argon2Parameters? kdfOverride = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(newPassword) || newPassword.Length < 6)
        {
            return Result.Fail(Strings.Vault_NewPasswordMinLength);
        }

        if (!Paths.VaultExists())
        {
            return Result.Fail(Strings.Vault_NoneFoundInSelectedFolder);
        }

        var acquiredHere = false;
        if (_lockStream is null)
        {
            if (!TryAcquireLock())
            {
                return Result.Fail(Strings.Vault_AlreadyOpenElsewhere);
            }
            acquiredHere = true;
        }

        try
        {
            var metaJson = await File.ReadAllTextAsync(Paths.MetadataPath, cancellationToken);
            var metadata = VaultCrypto.DeserializeMetadata(metaJson);
            if (metadata is null)
            {
                if (acquiredHere)
                    ReleaseLock();
                return Result.Fail(Strings.Vault_InvalidOrCorruptedMetadata);
            }

            var masterKey = VaultCrypto.TryUnprotectWithRecoveryKey(metadata, recoveryKey);
            if (masterKey is null)
            {
                if (acquiredHere)
                    ReleaseLock();
                return Result.Fail(Strings.Vault_InvalidRecoveryKey);
            }

            if (!VerifyDatabaseCanOpen(Paths.DatabasePath, masterKey))
            {
                CryptographicOperations.ZeroMemory(masterKey);
                if (acquiredHere)
                    ReleaseLock();
                return Result.Fail(Strings.Vault_VerifyRecoveryIntegrityFailed);
            }

            var migrationResult = VaultSchemaMigrator.MigrateIfNeeded(Paths, metadata, masterKey, timeProvider);
            if (!migrationResult.IsSuccess)
            {
                CryptographicOperations.ZeroMemory(masterKey);
                if (acquiredHere)
                    ReleaseLock();
                return Result.Fail(migrationResult.ErrorMessage ?? Strings.Vault_MigrationFailedGeneric);
            }

            var rewrapped = VaultCrypto.RewrapPassword(
                migrationResult.Value!,
                masterKey,
                newPassword,
                timeProvider.GetUtcNow(),
                kdfOverride);

            await File.WriteAllTextAsync(Paths.MetadataPath, VaultCrypto.SerializeMetadata(rewrapped), cancellationToken);

            lock (_sync)
            {
                if (_masterKey is not null)
                {
                    CryptographicOperations.ZeroMemory(_masterKey);
                }
                _masterKey = masterKey;
                CurrentMetadata = rewrapped;
                IsUiLocked = false;
                HasUnlockedOnce = true;
            }

            StateChanged?.Invoke(this, EventArgs.Empty);
            return Result.Ok();
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException(nameof(VaultSessionService), "UnlockWithRecoveryKeyAsync", ex);
            if (acquiredHere)
                ReleaseLock();
            return Result.Fail(ErrorSanitizer.ToUserSafeMessage(ex, Strings.Vault_RecoveryFailed, Strings.Error_Cancelled));
        }
    }

    public async Task<Result> ChangePasswordAsync(
        string currentPassword,
        string newPassword,
        Argon2Parameters? kdfOverride = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(newPassword) || newPassword.Length < 6)
        {
            return Result.Fail(Strings.Vault_NewPasswordMinLength);
        }

        if (CurrentMetadata is null || _masterKey is null)
        {
            return Result.Fail(Strings.Vault_MustBeOpenToChangePassword);
        }

        var check = await Task.Run(() => VaultCrypto.TryUnprotectWithPassword(CurrentMetadata, currentPassword), cancellationToken);
        if (check is null)
        {
            return Result.Fail(Strings.Vault_IncorrectCurrentPassword);
        }
        CryptographicOperations.ZeroMemory(check);

        var updated = VaultCrypto.RewrapPassword(
            CurrentMetadata,
            _masterKey,
            newPassword,
            timeProvider.GetUtcNow(),
            kdfOverride);

        await File.WriteAllTextAsync(Paths.MetadataPath, VaultCrypto.SerializeMetadata(updated), cancellationToken);
        lock (_sync)
        {
            CurrentMetadata = updated;
        }
        return Result.Ok();
    }

    public void LockUi()
    {
        if (!IsVaultOpened)
        {
            return;
        }
        IsUiLocked = true;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<Result> UnlockUiWithPasswordAsync(string password, CancellationToken cancellationToken = default)
    {
        if (CurrentMetadata is null)
        {
            return Result.Fail(Strings.Vault_NotInitialized);
        }

        var verified = await Task.Run(() => VaultCrypto.TryUnprotectWithPassword(CurrentMetadata, password), cancellationToken);
        if (verified is null)
        {
            return Result.Fail(Strings.Vault_IncorrectPassword);
        }

        CryptographicOperations.ZeroMemory(verified);
        IsUiLocked = false;
        StateChanged?.Invoke(this, EventArgs.Empty);
        return Result.Ok();
    }

    public async Task<Result<string>> CreateEncryptedBackupAsync(
        string? destinationDirectory = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsVaultOpened || _masterKey is null)
        {
            return Result<string>.Fail(Strings.Vault_MustBeOpenForBackup);
        }

        var targetDir = string.IsNullOrWhiteSpace(destinationDirectory)
            ? Paths.BackupDirectory
            : Path.GetFullPath(destinationDirectory);

        if (!VaultPaths.CanWriteToDirectory(targetDir))
        {
            return Result<string>.Fail(Strings.Vault_NoWritePermissionBackup);
        }

        var stamp = timeProvider.GetUtcNow().ToString("yyyyMMdd-HHmmss");
        var tempDbPath = Path.Combine(targetDir, $".tmp-backup-{Guid.NewGuid():N}.db");
        var zipPath = Path.Combine(targetDir, $"meridian-backup-{stamp}.mdvault.zip");

        try
        {
            await Task.Run(() =>
            {
                using (var sourceConn = SqlCipherConnectionFactory.OpenEncryptedConnection(Paths.DatabasePath, _masterKey))
                {
                    using (var chk = sourceConn.CreateCommand())
                    {
                        chk.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                        chk.ExecuteNonQuery();
                    }

                    using var destConn = SqlCipherConnectionFactory.OpenEncryptedConnection(tempDbPath, _masterKey);
                    sourceConn.BackupDatabase(destConn);
                }

                SqliteConnection.ClearAllPools();

                using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
                archive.CreateEntryFromFile(tempDbPath, "vault.db");
                archive.CreateEntryFromFile(Paths.MetadataPath, "vault.meta.json");
            }, cancellationToken);

            return Result<string>.Ok(zipPath);
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException(nameof(VaultSessionService), "CreateEncryptedBackupAsync", ex);
            return Result<string>.Fail(ErrorSanitizer.ToUserSafeMessage(ex, Strings.Vault_BackupCreateFailed, Strings.Error_Cancelled));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(tempDbPath))
            {
                File.Delete(tempDbPath);
            }
        }
    }

    public async Task<Result> RestoreBackupAsync(
        string backupZipPath,
        VaultPaths targetPaths,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(backupZipPath))
        {
            return Result.Fail(Strings.Vault_BackupFileNotFound);
        }

        if (!VaultPaths.CanWriteToDirectory(targetPaths.DataDirectory))
        {
            return Result.Fail(Strings.Vault_NoWritePermissionDestination);
        }

        if (targetPaths.VaultExists())
        {
            return Result.Fail(Strings.Vault_DestinationAlreadyHasVault);
        }

        try
        {
            await Task.Run(() =>
            {
                using var archive = ZipFile.OpenRead(backupZipPath);
                var dbEntry = archive.GetEntry("vault.db")
                    ?? throw new UserSafeException(Strings.Vault_InvalidBackupMissingDb);
                var metaEntry = archive.GetEntry("vault.meta.json")
                    ?? throw new UserSafeException(Strings.Vault_InvalidBackupMissingMeta);

                Directory.CreateDirectory(targetPaths.DataDirectory);
                Directory.CreateDirectory(targetPaths.BackupDirectory);

                dbEntry.ExtractToFile(targetPaths.DatabasePath, overwrite: false);
                metaEntry.ExtractToFile(targetPaths.MetadataPath, overwrite: false);
            }, cancellationToken);

            return Result.Ok();
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException(nameof(VaultSessionService), "RestoreBackupAsync", ex);
            return Result.Fail(ErrorSanitizer.ToUserSafeMessage(ex, Strings.Vault_BackupRestoreFailed, Strings.Error_Cancelled));
        }
    }

    public void CloseVault()
    {
        lock (_sync)
        {
            SqliteConnection.ClearAllPools();
            if (_masterKey is not null)
            {
                CryptographicOperations.ZeroMemory(_masterKey);
                _masterKey = null;
            }
            CurrentMetadata = null;
            IsUiLocked = true;
            ReleaseLock();
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose() => CloseVault();

    private bool TryAcquireLock()
    {
        try
        {
            Directory.CreateDirectory(Paths.DataDirectory);
            _lockStream = new FileStream(
                Paths.LockFilePath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private void ReleaseLock()
    {
        _lockStream?.Dispose();
        _lockStream = null;
        try
        {
            if (File.Exists(Paths.LockFilePath))
            {
                File.Delete(Paths.LockFilePath);
            }
        }
        catch
        {
            // Ignore cleanup errors on shutdown
        }
    }

    private static bool VerifyDatabaseCanOpen(string dbPath, byte[] masterKey)
    {
        try
        {
            using var conn = SqlCipherConnectionFactory.OpenEncryptedConnection(dbPath, masterKey, readOnly: true);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT count(*) FROM sqlite_master;";
            _ = cmd.ExecuteScalar();
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }
}
