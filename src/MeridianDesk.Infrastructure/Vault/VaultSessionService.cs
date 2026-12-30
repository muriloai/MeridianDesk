using System.Reflection;
using System.Security.Cryptography;
using System.Globalization;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Settings;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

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
    long SessionGeneration => 0;
    bool LastCloseVerifiedClean => true;
    VaultMetadata? CurrentMetadata { get; }
    event EventHandler? StateChanged;
}

public interface IVaultSession : IVaultSessionState, IUnlockedVaultSession, IDisposable
{
    MeridianDeskDbContext CreateDbContext();
    Task CloseVaultAsync(CancellationToken cancellationToken = default)
    {
        CloseVault();
        return Task.CompletedTask;
    }
    void UpdatePaths(VaultPaths newPaths);
    Task<Result<string>> CreateVaultAsync(string password, Argon2Parameters? kdfOverride = null, CancellationToken cancellationToken = default);
    Task<Result<string>> CreateVaultAsync(string password, string? vaultName, Argon2Parameters? kdfOverride = null, string? uiLanguage = null, string? currencyCode = null, string? defaultPhoneCountryCode = null, CancellationToken cancellationToken = default);
    Task<Result> UnlockWithPasswordAsync(string password, CancellationToken cancellationToken = default);
    Task<Result> UnlockWithRecoveryKeyAsync(string recoveryKey, string newPassword, Argon2Parameters? kdfOverride = null, CancellationToken cancellationToken = default);
    Task<Result> UnlockUiWithPasswordAsync(string password, CancellationToken cancellationToken = default);
    Task<Result> RestoreBackupAsync(string backupFilePath, VaultPaths targetPaths, CancellationToken cancellationToken = default);
    Result RenameVault(string displayName) => Result.Fail(Strings.Vault_NotOpen);
}

public sealed class VaultSessionService(
    TimeProvider timeProvider,
    VaultPaths? initialPaths = null,
    IAppDeploymentEnvironment? deploymentEnvironment = null,
    Action<string, DateTimeOffset>? headerTimestampWriter = null,
    VaultRecordComparisonService? recordComparisonService = null)
    : IVaultSession, IVaultGateFacade
{
    public const int CurrentSchemaVersionValue = 1;

    private readonly object _sync = new();
    private readonly VaultInspector _inspector = new();
    private readonly VaultRecordComparisonService _recordComparisonService = recordComparisonService ?? new VaultRecordComparisonService();
    private readonly Action<string, DateTimeOffset> _headerTimestampWriter =
        headerTimestampWriter ?? MdVaultHeader.UpdateLastDataWriteTimestamp;
    private byte[]? _masterKey;
    private FileStream? _lockStream;
    private MdVaultHeaderData? _currentHeader;
    private int _activeDbContexts;
    private bool _isClosing;
    private TaskCompletionSource? _dbContextsDrained;

    public VaultPaths Paths { get; private set; } = initialPaths ?? VaultPaths.CreateDefault();
    public VaultPaths CurrentPaths => Paths;
    public bool VaultExists => Paths.VaultExists();
    public bool IsVaultOpened => _masterKey is not null;
    public bool IsUiLocked { get; private set; } = true;
    public bool HasUnlockedOnce { get; private set; }
    public long SessionGeneration { get; private set; }
    public bool LastCloseVerifiedClean { get; private set; } = true;
    public VaultMetadata? CurrentMetadata { get; private set; }
    public MdVaultHeaderData? CurrentHeader => _currentHeader;
    public event EventHandler? StateChanged;

    public VaultInspectionResult InspectCurrent() => _inspector.InspectFile(Paths.VaultFilePath);

    public VaultInspectionResult InspectFile(string filePath) => _inspector.InspectFile(filePath);

    public VaultDiscoveryReport DiscoverVaultsAndBackups()
    {
        var dirs = deploymentEnvironment?.GetVaultDiscoveryDirectories(Paths.VaultFilePath)
            ?? [Paths.DataDirectory, Paths.BackupDirectory, AppContext.BaseDirectory];
        return _inspector.DiscoverAroundApplication(dirs, Paths.VaultFilePath);
    }

    public VaultBackupDiscoveryItem InspectBackupAgainstPrincipal(string backupFilePath) =>
        _inspector.InspectBackupAgainstPrincipal(backupFilePath, Paths.VaultFilePath);

    public Task<Result<VaultRecordComparisonReport>> CompareVaultRecordsAsync(
        Guid expectedPrincipalVaultId,
        string principalSecret,
        bool principalUsesRecoveryKey,
        string sourceVaultFilePath,
        Guid expectedSourceVaultId,
        string sourceSecret,
        bool sourceUsesRecoveryKey,
        CancellationToken cancellationToken = default)
    {
        if (IsVaultOpened)
            return Task.FromResult(Result<VaultRecordComparisonReport>.Fail(Strings.Gate_CompareLockPrincipalFirst));

        return _recordComparisonService.CompareAsync(
            Paths.VaultFilePath,
            expectedPrincipalVaultId,
            principalSecret,
            principalUsesRecoveryKey,
            sourceVaultFilePath,
            expectedSourceVaultId,
            sourceSecret,
            sourceUsesRecoveryKey,
            cancellationToken);
    }

    public void SelectVaultPath(VaultPaths paths) => UpdatePaths(paths);

    private void PinCurrentFilePath()
    {
        lock (_sync)
        {
            if (string.IsNullOrWhiteSpace(Paths.ExplicitVaultFilePath) && Paths.VaultExists())
                Paths = Paths with { ExplicitVaultFilePath = Paths.VaultFilePath };
        }
    }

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
            if (_masterKey is null || _isClosing)
            {
                throw new UserSafeException(Strings.Vault_NotOpen);
            }
            _activeDbContexts++;
            try
            {
                return SqlCipherConnectionFactory.CreateDbContext(
                    Paths.VaultFilePath,
                    _masterKey,
                    onDataCommitted: StampLastDataWrite,
                    useMdVaultVfs: true,
                    dataWriteTimeProvider: timeProvider.GetUtcNow,
                    onDisposed: OnTrackedDbContextDisposed);
            }
            catch
            {
                _activeDbContexts--;
                throw;
            }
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

    public Task<Result<string>> CreateVaultAsync(
        string password,
        Argon2Parameters? kdfOverride = null,
        CancellationToken cancellationToken = default) =>
        CreateVaultAsync(password, vaultName: null, kdfOverride: kdfOverride, uiLanguage: null, cancellationToken: cancellationToken);

    public async Task<Result<string>> CreateVaultAsync(
        string password,
        string? vaultName = null,
        Argon2Parameters? kdfOverride = null,
        string? uiLanguage = null,
        string? currencyCode = null,
        string? defaultPhoneCountryCode = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Length < 6)
        {
            return Result<string>.Fail(Strings.Vault_PasswordMinLength);
        }

        var displayName = VaultPaths.ExtractBaseName(Paths.VaultFilePath);
        if (vaultName is not null)
        {
            if (!VaultPaths.TryNormalizeVaultDisplayName(vaultName, out displayName))
                return Result<string>.Fail(Strings.Vault_InvalidName);
        }

        var targetDir = Paths.DataDirectory;
        if (vaultName is not null)
        {
            var versionedPath = VaultPaths.BuildVersionedVaultFilePath(targetDir, displayName, VaultPaths.CurrentDefaultSeriesLabel);
            Paths = VaultPaths.ForFile(versionedPath);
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

        if (!TryAcquireLock())
        {
            return Result<string>.Fail(Strings.Vault_InUseByAnotherProcess);
        }

        var masterKey = VaultCrypto.GenerateMasterKey();
        var lang = string.IsNullOrWhiteSpace(uiLanguage)
            ? (Strings.Culture?.Name is { Length: > 0 } c ? c : "en")
            : uiLanguage;
        var currency = DomainPrimitives.NormalizeCurrencyCode(currencyCode ?? DomainPrimitives.ActiveCurrencyCode);
        var dialCode = MeridianDesk.Core.People.CountryCallingCodeCatalog.NormalizeDialCode(
            defaultPhoneCountryCode ?? MeridianDesk.Core.People.PhoneNormalizer.ActiveDefaultCountryCallingCode);

        try
        {
            var now = timeProvider.GetUtcNow();
            var appVersion = ResolveAppVersion();
            var (header, recoveryKey) = VaultCrypto.CreateVaultHeader(
                masterKey,
                password,
                CurrentSchemaVersionValue,
                VaultPaths.CurrentDefaultSeriesLabel,
                appVersion,
                lang,
                now,
                kdfOverride,
                DomainPrimitives.DefaultCurrencyCode,
                dialCode,
                displayName);

            DomainPrimitives.SetActiveCurrency(currency);
            MeridianDesk.Core.People.PhoneNormalizer.SetDefaultCountryCallingCode(dialCode);

            MdVaultHeader.InitializeNewFileHeader(Paths.VaultFilePath, header);

            using (var db = SqlCipherConnectionFactory.CreateDbContext(Paths.VaultFilePath, masterKey, useMdVaultVfs: true))
            {
                await db.Database.EnsureCreatedAsync(cancellationToken);

                var conn = (SqliteConnection)db.Database.GetDbConnection();
                VaultSchemaHelper.WriteUserVersion(conn, null, CurrentSchemaVersionValue);
                var sig = VaultSchemaHelper.ComputeSchemaSignature(conn);
                var tableCount = VaultSchemaHelper.CountUserTables(conn);

                db.Settings.Add(new VaultSettings
                {
                    Id = 1,
                    TimeZoneId = TimeZoneInfo.Local.Id,
                    FirstDayOfWeek = DayOfWeek.Monday,
                    TodayHorizonDays = 7,
                    BackupDirectory = Paths.DataDirectory,
                    UiLanguage = lang,
                    CurrencyCode = currency,
                    RotatingBackupLimit = 3
                });

                db.VaultSchemaHistory.Add(new VaultSchemaHistoryRecord
                {
                    FromSchemaVersion = 0,
                    ToSchemaVersion = CurrentSchemaVersionValue,
                    SeriesLabel = VaultPaths.CurrentDefaultSeriesLabel,
                    AppVersion = appVersion,
                    EngineUsed = "InitialCreate",
                    StepKey = "InitialCreate",
                    AppliedAtUtc = now.ToString("O"),
                    DurationMs = 0,
                    VerifiedTablesCount = tableCount,
                    SchemaSignatureSha256 = sig
                });

                await db.SaveChangesAsync(cancellationToken);
            }

            lock (_sync)
            {
                _masterKey = masterKey;
                _currentHeader = header;
                CurrentMetadata = header.ToVaultMetadata();
                IsUiLocked = false;
                HasUnlockedOnce = true;
                LastCloseVerifiedClean = true;
                SessionGeneration++;
            }

            StateChanged?.Invoke(this, EventArgs.Empty);
            return Result<string>.Ok(recoveryKey);
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException(nameof(VaultSessionService), "CreateVaultAsync", ex);
            SqliteConnection.ClearAllPools();
            try { if (File.Exists(Paths.VaultFilePath)) File.Delete(Paths.VaultFilePath); } catch { }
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

        PinCurrentFilePath();
        var inspection = _inspector.InspectFile(Paths.VaultFilePath);
        if (inspection.Status == VaultInspectionStatus.NewerThanApp)
        {
            if (!string.IsNullOrWhiteSpace(inspection.ErrorMessage))
                return Result.Fail(inspection.ErrorMessage);
            var lastWriteDisplay = inspection.LastDataWriteAtUtc?.ToLocalTime().ToString("dd/MM/yyyy HH:mm") ?? "-";
            return Result.Fail(Strings.Format(
                Strings.Vault_SchemaNewerShort,
                inspection.FileSeriesLabel,
                lastWriteDisplay,
                inspection.FileSeriesLabel));
        }

        if (inspection.Status != VaultInspectionStatus.ValidCompatible)
        {
            return Result.Fail(inspection.ErrorMessage ?? Strings.Vault_InvalidOrCorruptedMetadata);
        }

        if (!TryAcquireLock())
        {
            return Result.Fail(Strings.Vault_AlreadyOpenElsewhere);
        }

        byte[]? verifiedMasterKey = null;
        try
        {
            var header = await Task.Run(() => MdVaultHeader.TryRead(Paths.VaultFilePath), cancellationToken);
            if (header is null)
            {
                ReleaseLock();
                return Result.Fail(Strings.Vault_InvalidOrCorruptedMetadata);
            }

            var meta = header.ToVaultMetadata();
            verifiedMasterKey = await Task.Run(() => VaultCrypto.TryUnprotectWithPassword(meta, password), cancellationToken);
            if (verifiedMasterKey is null)
            {
                ReleaseLock();
                return Result.Fail(Strings.Vault_IncorrectPassword);
            }

            if (!VerifyDatabaseCanOpenAndMatchVersion(Paths.VaultFilePath, verifiedMasterKey, header.SchemaVersion))
            {
                CryptographicOperations.ZeroMemory(verifiedMasterKey);
                verifiedMasterKey = null;
                ReleaseLock();
                return Result.Fail(Strings.Vault_CannotOpenSelectedFile);
            }

            header = ReconcileLastDataWriteFromDatabase(Paths.VaultFilePath, verifiedMasterKey, header);
            meta = header.ToVaultMetadata();

            lock (_sync)
            {
                _masterKey = verifiedMasterKey;
                verifiedMasterKey = null;
                _currentHeader = header;
                CurrentMetadata = meta;
                IsUiLocked = false;
                HasUnlockedOnce = true;
                LastCloseVerifiedClean = true;
                SessionGeneration++;
            }

            ApplyEncryptedCurrencyPreference(header.CurrencyCode);
            MeridianDesk.Core.People.PhoneNormalizer.SetDefaultCountryCallingCode(header.DefaultPhoneCountryCode);

            StateChanged?.Invoke(this, EventArgs.Empty);
            return Result.Ok();
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException(nameof(VaultSessionService), "UnlockWithPasswordAsync", ex);
            if (verifiedMasterKey is not null)
                CryptographicOperations.ZeroMemory(verifiedMasterKey);
            ReleaseLock();
            return Result.Fail(ex is DataTimestampReconciliationException
                ? Strings.Vault_DataTimestampReconcileFailed
                : ErrorSanitizer.ToUserSafeMessage(ex, Strings.Vault_UnlockFailed, Strings.Error_Cancelled));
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

        PinCurrentFilePath();
        var inspection = _inspector.InspectFile(Paths.VaultFilePath);
        if (inspection.Status == VaultInspectionStatus.NewerThanApp)
        {
            if (!string.IsNullOrWhiteSpace(inspection.ErrorMessage))
                return Result.Fail(inspection.ErrorMessage);
            var lastWriteDisplay = inspection.LastDataWriteAtUtc?.ToLocalTime().ToString("dd/MM/yyyy HH:mm") ?? "-";
            return Result.Fail(Strings.Format(
                Strings.Vault_SchemaNewerShort,
                inspection.FileSeriesLabel,
                lastWriteDisplay,
                inspection.FileSeriesLabel));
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

        byte[]? verifiedMasterKey = null;
        try
        {
            var header = await Task.Run(() => MdVaultHeader.TryRead(Paths.VaultFilePath), cancellationToken);
            if (header is null)
            {
                if (acquiredHere)
                    ReleaseLock();
                return Result.Fail(Strings.Vault_InvalidOrCorruptedMetadata);
            }

            var meta = header.ToVaultMetadata();
            verifiedMasterKey = await Task.Run(() => VaultCrypto.TryUnprotectWithRecoveryKey(meta, recoveryKey), cancellationToken);
            if (verifiedMasterKey is null)
            {
                if (acquiredHere)
                    ReleaseLock();
                return Result.Fail(Strings.Vault_InvalidRecoveryKey);
            }

            if (!VerifyDatabaseCanOpenAndMatchVersion(Paths.VaultFilePath, verifiedMasterKey, header.SchemaVersion))
            {
                CryptographicOperations.ZeroMemory(verifiedMasterKey);
                verifiedMasterKey = null;
                if (acquiredHere)
                    ReleaseLock();
                return Result.Fail(Strings.Vault_VerifyRecoveryIntegrityFailed);
            }

            header = ReconcileLastDataWriteFromDatabase(Paths.VaultFilePath, verifiedMasterKey, header);
            meta = header.ToVaultMetadata();

            var now = timeProvider.GetUtcNow();
            var rewrappedMeta = VaultCrypto.RewrapPassword(meta, verifiedMasterKey, newPassword, now, kdfOverride);
            var updatedHeader = MdVaultHeader.WriteUpdatedSlot(Paths.VaultFilePath, header with
            {
                PasswordEnvelope = rewrappedMeta.PasswordEnvelope,
                UpdatedAtUtc = now
            });

            lock (_sync)
            {
                if (_masterKey is not null)
                    CryptographicOperations.ZeroMemory(_masterKey);
                _masterKey = verifiedMasterKey;
                verifiedMasterKey = null;
                _currentHeader = updatedHeader;
                CurrentMetadata = updatedHeader.ToVaultMetadata();
                IsUiLocked = false;
                HasUnlockedOnce = true;
                LastCloseVerifiedClean = true;
                SessionGeneration++;
            }

            ApplyEncryptedCurrencyPreference(updatedHeader.CurrencyCode);
            MeridianDesk.Core.People.PhoneNormalizer.SetDefaultCountryCallingCode(updatedHeader.DefaultPhoneCountryCode);

            StateChanged?.Invoke(this, EventArgs.Empty);
            return Result.Ok();
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException(nameof(VaultSessionService), "UnlockWithRecoveryKeyAsync", ex);
            if (verifiedMasterKey is not null)
                CryptographicOperations.ZeroMemory(verifiedMasterKey);
            if (acquiredHere)
                ReleaseLock();
            return Result.Fail(ex is DataTimestampReconciliationException
                ? Strings.Vault_DataTimestampReconcileFailed
                : ErrorSanitizer.ToUserSafeMessage(ex, Strings.Vault_RecoveryFailed, Strings.Error_Cancelled));
        }
    }

    public async Task<VaultRestoreResult> RestoreBackupAsync(
        string backupFilePath,
        string? secret = null,
        bool isRecoveryKey = false,
        CancellationToken cancellationToken = default)
    {
        var destDir = Paths.DataDirectory;
        var res = await Task.Run(() => RestoreFromBackupCore(backupFilePath, destDir, secret, isRecoveryKey), cancellationToken);
        if (res.Succeeded && !string.IsNullOrWhiteSpace(res.RestoredVaultFilePath))
        {
            Paths = VaultPaths.ForFile(res.RestoredVaultFilePath);
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        return res;
    }

    public async Task<Result> RestoreBackupAsync(
        string backupFilePath,
        VaultPaths targetPaths,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(backupFilePath))
            return Result.Fail(Strings.Vault_BackupFileNotFound);

        var destDir = targetPaths.DataDirectory;
        var res = await Task.Run(() => RestoreFromBackupCore(backupFilePath, destDir, secret: null, isRecoveryKey: false), cancellationToken);
        if (!res.Succeeded || string.IsNullOrWhiteSpace(res.RestoredVaultFilePath))
            return Result.Fail(res.ErrorMessage ?? Strings.Vault_BackupRestoreFailed);

        if (targetPaths.ExplicitVaultFilePath is string explicitPath &&
            !string.Equals(res.RestoredVaultFilePath, explicitPath, StringComparison.OrdinalIgnoreCase) &&
            !File.Exists(explicitPath))
        {
            File.Move(res.RestoredVaultFilePath, explicitPath, overwrite: false);
        }

        return Result.Ok();
    }

    private VaultRestoreResult RestoreFromBackupCore(
        string backupFilePath,
        string destinationDirectory,
        string? secret,
        bool isRecoveryKey)
    {
        var fullBkp = Path.GetFullPath(backupFilePath);
        if (!File.Exists(fullBkp))
            return new VaultRestoreResult(false, null, 0, null, null, Strings.Vault_BackupFileNotFound);

        if (!MdVaultHeader.HasMagic(fullBkp))
            return new VaultRestoreResult(false, null, 0, null, null, Strings.Vault_BackupNotValidMeridian);

        var header = MdVaultHeader.TryRead(fullBkp);
        if (header is null)
            return new VaultRestoreResult(false, null, 0, null, null, Strings.Vault_BackupCorruptedUntouched);

        if (header.SchemaVersion > CurrentSchemaVersionValue)
        {
            return new VaultRestoreResult(false, null, header.SchemaVersion, header.SeriesLabel, header.LastDataWriteAtUtc,
                Strings.Format(Strings.Vault_BackupNewerThanApp, header.SeriesLabel, VaultPaths.CurrentDefaultSeriesLabel));
        }

        if (header.SchemaVersion != CurrentSchemaVersionValue ||
            header.ContainerFormatVersion != MdVaultHeader.CurrentContainerFormatVersion)
        {
            return new VaultRestoreResult(false, null, header.SchemaVersion, header.SeriesLabel, header.LastDataWriteAtUtc,
                Strings.Vault_BackupCorruptedUntouched);
        }

        if (!string.IsNullOrEmpty(secret))
        {
            if (!_inspector.TryVerifyCredentialsReadOnly(fullBkp, secret, isRecoveryKey, out var masterKey) || masterKey is null)
            {
                return new VaultRestoreResult(false, null, header.SchemaVersion, header.SeriesLabel, header.LastDataWriteAtUtc,
                    isRecoveryKey ? Strings.Vault_InvalidRecoveryKey : Strings.Vault_IncorrectPassword);
            }

            try
            {
                using var conn = SqlCipherConnectionFactory.OpenEncryptedConnection(fullBkp, masterKey, readOnly: true, useMdVaultVfs: true);
                VaultSchemaHelper.VerifyLowLevelDatabaseIntegrity(conn);
            }
            catch (Exception ex)
            {
                AppDiagnosticLog.Default.RecordException(nameof(VaultSessionService), "RestoreVerifyReadOnly", ex);
                return new VaultRestoreResult(false, null, header.SchemaVersion, header.SeriesLabel, header.LastDataWriteAtUtc,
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
            return new VaultRestoreResult(false, null, header.SchemaVersion, header.SeriesLabel, header.LastDataWriteAtUtc,
                Strings.Format(Strings.Vault_RestoreNoWritePermission, targetDir));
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
                RestoredVaultFilePath: restoredPath,
                SchemaVersion: header.SchemaVersion,
                SeriesLabel: header.SeriesLabel,
                LastDataWriteAtUtc: header.LastDataWriteAtUtc,
                ErrorMessage: null);
        }
        catch (Exception ex)
        {
            try { if (File.Exists(restoredTmpPath)) File.Delete(restoredTmpPath); } catch { }
            AppDiagnosticLog.Default.RecordException(nameof(VaultSessionService), "RestoreCopy", ex);
            return new VaultRestoreResult(false, null, header.SchemaVersion, header.SeriesLabel, header.LastDataWriteAtUtc,
                MapRestoreIoError(ex, targetDir, new FileInfo(fullBkp).Length));
        }
    }

    private static string MapRestoreIoError(Exception ex, string directory, long requiredBytes)
    {
        if (ex is UnauthorizedAccessException)
            return Strings.Format(Strings.Vault_RestoreNoWritePermission, directory);

        if (ex is IOException ioEx)
        {
            var hresult = ioEx.HResult & 0xFFFF;
            if (hresult is 0x70 or 0x27)
            {
                var neededMb = Math.Max(1, (long)Math.Ceiling(requiredBytes / (1024.0 * 1024.0)));
                var root = Path.GetPathRoot(Path.GetFullPath(directory)) ?? directory;
                return Strings.Format(Strings.Vault_RestoreInsufficientDiskSpace, neededMb, root);
            }
            if (hresult is 0x20 or 0x21)
                return Strings.Vault_FileInUse;
        }

        return ErrorSanitizer.ToUserSafeMessage(ex, Strings.Vault_BackupRestoreFailed);
    }

    public async Task<IReadOnlyList<VaultSchemaHistoryEntry>> GetSchemaHistoryAsync(CancellationToken cancellationToken = default)
    {
        if (!IsVaultOpened)
            return [];

        using var db = CreateDbContext();
        var rows = await db.VaultSchemaHistory
            .AsNoTracking()
            .Where(r => r.StepKey != MeridianDeskDbContext.DataWriteMarkerStepKey)
            .OrderByDescending(r => r.Id)
            .ToListAsync(cancellationToken);

        return rows.Select(r => new VaultSchemaHistoryEntry(
            r.Id,
            r.FromSchemaVersion,
            r.ToSchemaVersion,
            r.SeriesLabel,
            r.AppVersion,
            r.EngineUsed,
            r.StepKey,
            DateTimeOffset.TryParse(r.AppliedAtUtc, out var dt) ? dt : DateTimeOffset.UtcNow,
            r.DurationMs,
            r.VerifiedTablesCount,
            r.SchemaSignatureSha256)).ToList();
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

        if (CurrentMetadata is null || _currentHeader is null || _masterKey is null)
        {
            return Result.Fail(Strings.Vault_MustBeOpenToChangePassword);
        }

        var check = await Task.Run(() => VaultCrypto.TryUnprotectWithPassword(CurrentMetadata, currentPassword), cancellationToken);
        if (check is null)
        {
            return Result.Fail(Strings.Vault_IncorrectCurrentPassword);
        }
        CryptographicOperations.ZeroMemory(check);

        var now = timeProvider.GetUtcNow();
        var updatedMeta = VaultCrypto.RewrapPassword(CurrentMetadata, _masterKey, newPassword, now, kdfOverride);
        var updatedHeader = MdVaultHeader.WriteUpdatedSlot(Paths.VaultFilePath, _currentHeader with
        {
            PasswordEnvelope = updatedMeta.PasswordEnvelope,
            UpdatedAtUtc = now
        });

        lock (_sync)
        {
            _currentHeader = updatedHeader;
            CurrentMetadata = updatedHeader.ToVaultMetadata();
        }
        return Result.Ok();
    }

    public Result RenameVault(string displayName)
    {
        if (!IsVaultOpened || IsUiLocked || _currentHeader is null)
            return Result.Fail(Strings.Vault_NotOpen);

        if (!VaultPaths.TryNormalizeVaultDisplayName(displayName, out var normalizedName))
            return Result.Fail(Strings.Vault_InvalidName);

        try
        {
            lock (_sync)
            {
                if (_currentHeader is null || _masterKey is null)
                    return Result.Fail(Strings.Vault_NotOpen);

                if (string.Equals(_currentHeader.DisplayName, normalizedName, StringComparison.Ordinal))
                    return Result.Ok();

                var updated = MdVaultHeader.WriteUpdatedSlot(Paths.VaultFilePath, _currentHeader with
                {
                    DisplayName = normalizedName,
                    UpdatedAtUtc = timeProvider.GetUtcNow()
                });
                _currentHeader = updated;
                CurrentMetadata = updated.ToVaultMetadata();
            }

            StateChanged?.Invoke(this, EventArgs.Empty);
            return Result.Ok();
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException(nameof(VaultSessionService), "RenameVault", ex);
            return Result.Fail(ErrorSanitizer.ToUserSafeMessage(ex, Strings.Vault_RenameFailed));
        }
    }

    public void UpdateHeaderUiLanguage(string uiLanguage) =>
        UpdateHeaderPublicPreferences(uiLanguage: uiLanguage);

    public void UpdateHeaderPublicPreferences(
        string? uiLanguage = null,
        string? currencyCode = null,
        string? defaultPhoneCountryCode = null)
    {
        if (_currentHeader is null || !File.Exists(Paths.VaultFilePath))
            return;

        var nextLang = string.IsNullOrWhiteSpace(uiLanguage) ? _currentHeader.UiLanguage : uiLanguage.Trim();
        var nextDial = string.IsNullOrWhiteSpace(defaultPhoneCountryCode)
            ? _currentHeader.DefaultPhoneCountryCode
            : MeridianDesk.Core.People.CountryCallingCodeCatalog.NormalizeDialCode(defaultPhoneCountryCode);

        if (!string.IsNullOrWhiteSpace(currencyCode))
        {
            var nextCurrency = DomainPrimitives.NormalizeCurrencyCode(currencyCode);
            PersistEncryptedCurrencyPreference(nextCurrency);
            DomainPrimitives.SetActiveCurrency(nextCurrency);
        }

        if (string.Equals(_currentHeader.UiLanguage, nextLang, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(_currentHeader.DefaultPhoneCountryCode, nextDial, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        lock (_sync)
        {
            if (_currentHeader is null)
                return;
            var updated = MdVaultHeader.WriteUpdatedSlot(Paths.VaultFilePath, _currentHeader with
            {
                UiLanguage = nextLang,
                DefaultPhoneCountryCode = nextDial,
                UpdatedAtUtc = timeProvider.GetUtcNow()
            });
            _currentHeader = updated;
            CurrentMetadata = updated.ToVaultMetadata();
        }

        MeridianDesk.Core.People.PhoneNormalizer.SetDefaultCountryCallingCode(nextDial);
    }

    private void ApplyEncryptedCurrencyPreference(string fallbackHeaderCurrency)
    {
        try
        {
            using var db = CreateDbContext();
            var encryptedCurrency = db.Settings.AsNoTracking()
                .Where(s => s.Id == 1)
                .Select(s => s.CurrencyCode)
                .FirstOrDefault();
            DomainPrimitives.SetActiveCurrency(!string.IsNullOrWhiteSpace(encryptedCurrency) ? encryptedCurrency : fallbackHeaderCurrency);
        }
        catch
        {
            DomainPrimitives.SetActiveCurrency(fallbackHeaderCurrency);
        }
    }

    private void PersistEncryptedCurrencyPreference(string normalizedCurrency)
    {
        if (!IsVaultOpened)
            return;
        try
        {
            using var db = CreateDbContext();
            var settings = db.Settings.FirstOrDefault(s => s.Id == 1);
            if (settings is not null && !string.Equals(settings.CurrencyCode, normalizedCurrency, StringComparison.OrdinalIgnoreCase))
            {
                settings.CurrencyCode = normalizedCurrency;
                db.SaveChanges();
            }
        }
        catch
        {
            // Keep session active even if optional preference write fails.
        }
    }

    public void LockUi()
    {
        if (!IsVaultOpened)
            return;

        if (deploymentEnvironment?.IsRemovableMediaPath(Paths.VaultFilePath) == true)
        {
            CloseVault();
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
        if (!IsVaultOpened || _masterKey is null || _currentHeader is null)
        {
            return Result<string>.Fail(Strings.Vault_MustBeOpenForBackup);
        }

        var targetDir = string.IsNullOrWhiteSpace(destinationDirectory)
            ? Paths.DataDirectory
            : Path.GetFullPath(destinationDirectory);

        if (!VaultPaths.CanWriteToDirectory(targetDir))
        {
            return Result<string>.Fail(Strings.Vault_NoWritePermissionBackup);
        }

        var stamp = timeProvider.GetUtcNow().ToString("yyyyMMdd-HHmmss");
        var baseName = VaultPaths.ExtractBaseName(Paths.VaultFilePath);
        var seriesLabel = _currentHeader.SeriesLabel;
        var bkpPath = BuildUniqueBackupPath(targetDir, baseName, seriesLabel, stamp);
        var tempBkpPath = Path.Combine(targetDir, $"{baseName}.{seriesLabel}.{stamp}.{Guid.NewGuid():N}{VaultPaths.VaultExtension}{VaultPaths.BackupExtension}.tmp");

        try
        {
            await Task.Run(() =>
            {
                var currentHeader = MdVaultHeader.TryRead(Paths.VaultFilePath) ?? _currentHeader;
                MdVaultHeader.InitializeNewFileHeader(tempBkpPath, currentHeader);

                using (var sourceConn = SqlCipherConnectionFactory.OpenEncryptedConnection(
                    Paths.VaultFilePath, _masterKey, readOnly: false, useMdVaultVfs: true, synchronousFull: true))
                {
                    using (var chk = sourceConn.CreateCommand())
                    {
                        chk.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                        chk.ExecuteNonQuery();
                    }

                    using var destConn = SqlCipherConnectionFactory.OpenEncryptedConnection(
                        tempBkpPath, _masterKey, readOnly: false, useMdVaultVfs: true, synchronousFull: true);
                    sourceConn.BackupDatabase(destConn);
                }

                if (SqlCipherConnectionFactory.CheckpointAndClearPools(tempBkpPath, _masterKey, useMdVaultVfs: true))
                    DeleteSidecars(tempBkpPath);
                using (var fs = new FileStream(tempBkpPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
                {
                    fs.Flush(flushToDisk: true);
                }

                using (var verifyConn = SqlCipherConnectionFactory.OpenEncryptedConnection(
                    tempBkpPath, _masterKey, readOnly: true, useMdVaultVfs: true))
                {
                    VaultSchemaHelper.VerifyLowLevelDatabaseIntegrity(verifyConn);
                }
                SqliteConnection.ClearAllPools();

                bkpPath = MoveToUniqueBackupPath(tempBkpPath, targetDir, baseName, seriesLabel, stamp);
            }, cancellationToken);

            return Result<string>.Ok(bkpPath);
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException(nameof(VaultSessionService), "CreateEncryptedBackupAsync", ex);
            return Result<string>.Fail(ErrorSanitizer.ToUserSafeMessage(ex, Strings.Vault_BackupCreateFailed, Strings.Error_Cancelled));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(tempBkpPath))
            {
                try { File.Delete(tempBkpPath); } catch { }
            }
            DeleteSidecars(tempBkpPath);
        }
    }

    public async Task<Result<string>> CreateRotatingProtectionBackupAsync(
        int maxCopies = 3,
        string? destinationDirectory = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsVaultOpened || _masterKey is null || _currentHeader is null)
            return Result<string>.Fail(Strings.Vault_MustBeOpenForBackup);

        var effectiveLimit = Math.Clamp(maxCopies, 1, 50);
        var targetDir = string.IsNullOrWhiteSpace(destinationDirectory)
            ? Paths.DataDirectory
            : Path.GetFullPath(destinationDirectory);

        if (!VaultPaths.CanWriteToDirectory(targetDir))
            return Result<string>.Fail(Strings.Vault_NoWritePermissionBackup);

        var stamp = timeProvider.GetUtcNow().ToString("yyyyMMdd-HHmmss");
        var baseName = VaultPaths.ExtractBaseName(Paths.VaultFilePath);
        var seriesLabel = _currentHeader.SeriesLabel;
        var currentVaultId = _currentHeader.VaultId;
        var tempBkpPath = Path.Combine(targetDir, $"{baseName}.{seriesLabel}.{stamp}.{Guid.NewGuid():N}.protect{VaultPaths.VaultExtension}{VaultPaths.BackupExtension}.tmp");

        try
        {
            var createdPath = await Task.Run(() =>
            {
                var currentHeader = MdVaultHeader.TryRead(Paths.VaultFilePath) ?? _currentHeader;
                MdVaultHeader.InitializeNewFileHeader(tempBkpPath, currentHeader);

                using (var sourceConn = SqlCipherConnectionFactory.OpenEncryptedConnection(
                    Paths.VaultFilePath, _masterKey, readOnly: false, useMdVaultVfs: true, synchronousFull: true))
                {
                    using (var chk = sourceConn.CreateCommand())
                    {
                        chk.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                        chk.ExecuteNonQuery();
                    }

                    using var destConn = SqlCipherConnectionFactory.OpenEncryptedConnection(
                        tempBkpPath, _masterKey, readOnly: false, useMdVaultVfs: true, synchronousFull: true);
                    sourceConn.BackupDatabase(destConn);
                }

                if (SqlCipherConnectionFactory.CheckpointAndClearPools(tempBkpPath, _masterKey, useMdVaultVfs: true))
                    DeleteSidecars(tempBkpPath);
                using (var fs = new FileStream(tempBkpPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
                    fs.Flush(flushToDisk: true);

                using (var verifyConn = SqlCipherConnectionFactory.OpenEncryptedConnection(
                    tempBkpPath, _masterKey, readOnly: true, useMdVaultVfs: true))
                {
                    VaultSchemaHelper.VerifyLowLevelDatabaseIntegrity(verifyConn);
                }
                SqliteConnection.ClearAllPools();

                var finalPath = MoveToUniqueBackupPath(tempBkpPath, targetDir, baseName, seriesLabel, stamp, isRotatingProtection: true);

                // Prune oldest rotating protection copies ONLY for this same VaultId, NEVER touching manual backups.
                var rotatingCopies = Directory.EnumerateFiles(targetDir, $"*.protect{VaultPaths.VaultExtension}{VaultPaths.BackupExtension}", SearchOption.TopDirectoryOnly)
                    .Select(path => (Path: path, Header: MdVaultHeader.TryRead(path), WriteUtc: File.GetLastWriteTimeUtc(path)))
                    .Where(item => item.Header is not null && item.Header.VaultId == currentVaultId)
                    .OrderByDescending(item => item.Path, StringComparer.OrdinalIgnoreCase)
                    .ThenByDescending(item => item.WriteUtc)
                    .ToList();

                foreach (var excess in rotatingCopies.Skip(effectiveLimit))
                {
                    if (!string.Equals(excess.Path, finalPath, StringComparison.OrdinalIgnoreCase))
                    {
                        try { File.Delete(excess.Path); } catch { }
                    }
                }

                return finalPath;
            }, cancellationToken);

            return Result<string>.Ok(createdPath);
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException(nameof(VaultSessionService), "CreateRotatingProtectionBackupAsync", ex);
            return Result<string>.Fail(ErrorSanitizer.ToUserSafeMessage(ex, Strings.Vault_BackupCreateFailed, Strings.Error_Cancelled));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(tempBkpPath))
            {
                try { File.Delete(tempBkpPath); } catch { }
            }
            DeleteSidecars(tempBkpPath);
        }
    }

    public Result<string> PromoteProtectionBackupToManual(string protectionBackupPath)
    {
        var full = Path.GetFullPath(protectionBackupPath);
        const string suffix = ".protect" + VaultPaths.VaultExtension + VaultPaths.BackupExtension;
        if (!File.Exists(full) || !full.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            return Result<string>.Fail(Strings.Vault_BackupFileNotFound);

        var target = full[..^suffix.Length] + VaultPaths.VaultExtension + VaultPaths.BackupExtension;
        if (File.Exists(target))
        {
            var dir = Path.GetDirectoryName(full) ?? Paths.DataDirectory;
            var baseName = VaultPaths.ExtractBaseName(full);
            var series = MdVaultHeader.TryRead(full)?.SeriesLabel ?? VaultPaths.CurrentDefaultSeriesLabel;
            var stamp = timeProvider.GetUtcNow().ToString("yyyyMMdd-HHmmss");
            target = MoveToUniqueBackupPath(full, dir, baseName, series, stamp, isRotatingProtection: false);
            return Result<string>.Ok(target);
        }

        File.Move(full, target, overwrite: false);
        return Result<string>.Ok(target);
    }

    public void CloseVault()
    {
        lock (_sync)
        {
            var checkpointClean = true;
            if (_masterKey is not null && File.Exists(Paths.VaultFilePath))
            {
                try
                {
                    checkpointClean = SqlCipherConnectionFactory.CheckpointAndClearPools(Paths.VaultFilePath, _masterKey, useMdVaultVfs: true);
                }
                catch
                {
                    checkpointClean = false;
                    SqliteConnection.ClearAllPools();
                }

                // Never delete WAL/SHM sidecars if checkpoint was blocked or failed; preserve them for crash recovery.
                if (checkpointClean)
                {
                    DeleteSidecars(Paths.VaultFilePath);
                }
            }
            else
            {
                SqliteConnection.ClearAllPools();
            }

            LastCloseVerifiedClean = checkpointClean;
            SessionGeneration++;
            if (_masterKey is not null)
            {
                CryptographicOperations.ZeroMemory(_masterKey);
                _masterKey = null;
            }
            _currentHeader = null;
            CurrentMetadata = null;
            IsUiLocked = true;
            _isClosing = false;
            ReleaseLock();
        }
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task CloseVaultAsync(CancellationToken cancellationToken = default)
    {
        Task? drained = null;
        lock (_sync)
        {
            _isClosing = true;
            if (_activeDbContexts > 0)
            {
                _dbContextsDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                drained = _dbContextsDrained.Task;
            }
        }

        try
        {
            if (drained is not null)
                await drained.WaitAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            CloseVault();
        }
        catch
        {
            lock (_sync)
            {
                _isClosing = false;
                _dbContextsDrained = null;
            }
            throw;
        }
    }

    private void OnTrackedDbContextDisposed()
    {
        TaskCompletionSource? drained = null;
        lock (_sync)
        {
            if (_activeDbContexts > 0)
                _activeDbContexts--;
            if (_isClosing && _activeDbContexts == 0)
            {
                drained = _dbContextsDrained;
                _dbContextsDrained = null;
            }
        }
        drained?.TrySetResult();
    }

    public void Dispose() => CloseVault();

    private void StampLastDataWrite(DateTimeOffset committedAtUtc)
    {
        lock (_sync)
        {
            if (_masterKey is null || !MdVaultHeader.HasMagic(Paths.VaultFilePath))
                return;

            _headerTimestampWriter(Paths.VaultFilePath, committedAtUtc);
            _currentHeader = MdVaultHeader.TryRead(Paths.VaultFilePath);
            if (_currentHeader is not null)
                CurrentMetadata = _currentHeader.ToVaultMetadata();
        }
    }

    private MdVaultHeaderData ReconcileLastDataWriteFromDatabase(
        string vaultPath,
        byte[] masterKey,
        MdVaultHeaderData header)
    {
        try
        {
            using var connection = SqlCipherConnectionFactory.OpenEncryptedConnection(
                vaultPath,
                masterKey,
                readOnly: true,
                useMdVaultVfs: true);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $table LIMIT 1;";
            command.Parameters.AddWithValue("$table", "_vault_schema_history");
            if (command.ExecuteScalar() is null)
                return header;

            command.Parameters.Clear();
            command.CommandText = """
                SELECT "AppliedAtUtc"
                FROM "_vault_schema_history"
                WHERE "Id" = $id AND "StepKey" = $step;
                """;
            command.Parameters.AddWithValue("$id", -1L);
            command.Parameters.AddWithValue("$step", MeridianDeskDbContext.DataWriteMarkerStepKey);
            var markerText = command.ExecuteScalar();
            if (markerText is null or DBNull)
                return header;

            if (markerText is not string value || !DateTimeOffset.TryParse(
                    value,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var markerAtUtc))
                throw new InvalidDataException("Vault data timestamp marker is invalid.");

            if (markerAtUtc <= header.LastDataWriteAtUtc)
                return header;

            _headerTimestampWriter(vaultPath, markerAtUtc);
            var reconciled = MdVaultHeader.TryRead(vaultPath);
            if (reconciled is null ||
                reconciled.VaultId != header.VaultId ||
                reconciled.LastDataWriteAtUtc.ToUnixTimeMilliseconds() < markerAtUtc.ToUnixTimeMilliseconds())
                throw new InvalidDataException("Vault data timestamp could not be reconciled into the public header.");

            return reconciled;
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException(nameof(VaultSessionService), "ReconcileLastDataWriteFromDatabase", ex);
            throw new DataTimestampReconciliationException(ex);
        }
    }

    private sealed class DataTimestampReconciliationException : InvalidOperationException
    {
        public DataTimestampReconciliationException(Exception innerException)
            : base(Strings.Vault_DataTimestampReconcileFailed, innerException)
        {
        }
    }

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

    private static void DeleteSidecars(string basePath)
    {
        foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
        {
            try
            {
                var p = basePath + suffix;
                if (File.Exists(p))
                    File.Delete(p);
            }
            catch { }
        }
    }

    private static bool VerifyDatabaseCanOpenAndMatchVersion(string dbPath, byte[] masterKey, int expectedSchemaVersion)
    {
        try
        {
            using var conn = SqlCipherConnectionFactory.OpenEncryptedConnection(dbPath, masterKey, readOnly: true, useMdVaultVfs: true);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT count(*) FROM sqlite_master;";
            _ = cmd.ExecuteScalar();
            var userVersion = VaultSchemaHelper.ReadUserVersion(conn);
            return userVersion == expectedSchemaVersion;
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

    private static string BuildUniqueBackupPath(string targetDir, string baseName, string seriesLabel, string stamp, int sequence = 0, bool isRotatingProtection = false)
    {
        var suffix = sequence <= 0 ? string.Empty : $".{sequence:D3}";
        var kindTag = isRotatingProtection ? ".protect" : string.Empty;
        return Path.Combine(targetDir, $"{baseName}.{seriesLabel}.{stamp}{suffix}{kindTag}{VaultPaths.VaultExtension}{VaultPaths.BackupExtension}");
    }

    private static string MoveToUniqueBackupPath(string tempBkpPath, string targetDir, string baseName, string seriesLabel, string stamp, bool isRotatingProtection = false)
    {
        for (var seq = 0; seq < 1000; seq++)
        {
            var candidate = BuildUniqueBackupPath(targetDir, baseName, seriesLabel, stamp, seq, isRotatingProtection);
            if (File.Exists(candidate))
                continue;
            try
            {
                File.Move(tempBkpPath, candidate, overwrite: false);
                return candidate;
            }
            catch (IOException) when (File.Exists(candidate))
            {
                // Another backup completed in the same instant; try the next sequence number.
            }
        }

        var kindTag = isRotatingProtection ? ".protect" : string.Empty;
        var fallback = Path.Combine(
            targetDir,
            $"{baseName}.{seriesLabel}.{stamp}.{Guid.NewGuid().ToString("N")[..8]}{kindTag}{VaultPaths.VaultExtension}{VaultPaths.BackupExtension}");
        File.Move(tempBkpPath, fallback, overwrite: false);
        return fallback;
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
        return typeof(VaultSessionService).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
    }
}
