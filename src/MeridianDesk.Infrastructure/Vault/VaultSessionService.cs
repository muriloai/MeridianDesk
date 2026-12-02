using System.IO.Compression;
using System.Security.Cryptography;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Settings;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace MeridianDesk.Infrastructure.Vault;

public interface IVaultSession : IDisposable
{
    VaultPaths Paths { get; }
    bool IsVaultOpened { get; }
    bool IsUiLocked { get; }
    bool HasUnlockedOnce { get; }
    VaultMetadata? CurrentMetadata { get; }
    event EventHandler? StateChanged;

    MeridianDeskDbContext CreateDbContext();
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
                throw new InvalidOperationException("Não é possível alterar a pasta do cofre enquanto ele estiver aberto.");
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
                throw new InvalidOperationException("O cofre não está aberto.");
            }
            return SqlCipherConnectionFactory.CreateDbContext(Paths.DatabasePath, _masterKey);
        }
    }

    public async Task<Result<string>> CreateVaultAsync(
        string password,
        Argon2Parameters? kdfOverride = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Length < 6)
        {
            return Result<string>.Fail("A senha deve ter pelo menos 6 caracteres.");
        }

        if (Paths.VaultExists())
        {
            return Result<string>.Fail("Já existe um cofre nesta pasta. Desbloqueie o cofre existente ou escolha outro local.");
        }

        if (!VaultPaths.CanWriteToDirectory(Paths.DataDirectory))
        {
            return Result<string>.Fail("Sem permissão de escrita na pasta selecionada para o cofre.");
        }

        Directory.CreateDirectory(Paths.DataDirectory);
        Directory.CreateDirectory(Paths.BackupDirectory);

        if (!TryAcquireLock())
        {
            return Result<string>.Fail("Outro processo já está usando este cofre.");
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
            CryptographicOperations.ZeroMemory(masterKey);
            ReleaseLock();
            return Result<string>.Fail($"Não foi possível criar o cofre: {ex.Message}");
        }
    }

    public async Task<Result> UnlockWithPasswordAsync(string password, CancellationToken cancellationToken = default)
    {
        if (!Paths.VaultExists())
        {
            return Result.Fail("Nenhum cofre encontrado na pasta configurada.");
        }

        if (IsVaultOpened)
        {
            return await UnlockUiWithPasswordAsync(password, cancellationToken);
        }

        if (!TryAcquireLock())
        {
            return Result.Fail("Este cofre já está aberto em outro processo ou janela.");
        }

        try
        {
            var metaJson = await File.ReadAllTextAsync(Paths.MetadataPath, cancellationToken);
            var metadata = VaultCrypto.DeserializeMetadata(metaJson);
            if (metadata is null)
            {
                ReleaseLock();
                return Result.Fail("Metadados do cofre inválidos ou corrompidos.");
            }

            var masterKey = VaultCrypto.TryUnprotectWithPassword(metadata, password);
            if (masterKey is null)
            {
                ReleaseLock();
                return Result.Fail("Senha incorreta.");
            }

            if (!VerifyDatabaseCanOpen(Paths.DatabasePath, masterKey))
            {
                CryptographicOperations.ZeroMemory(masterKey);
                ReleaseLock();
                return Result.Fail("Não foi possível abrir o arquivo do cofre. Os arquivos originais foram preservados.");
            }

            var migrationResult = VaultSchemaMigrator.MigrateIfNeeded(Paths, metadata, masterKey, timeProvider);
            if (!migrationResult.IsSuccess)
            {
                CryptographicOperations.ZeroMemory(masterKey);
                ReleaseLock();
                return Result.Fail(migrationResult.ErrorMessage ?? "Falha na migração do cofre.");
            }

            EnsureCompatibleColumns(Paths.DatabasePath, masterKey);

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
            ReleaseLock();
            return Result.Fail($"Erro ao desbloquear o cofre: {ex.Message}");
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
            return Result.Fail("A nova senha deve ter pelo menos 6 caracteres.");
        }

        if (!Paths.VaultExists())
        {
            return Result.Fail("Nenhum cofre encontrado na pasta configurada.");
        }

        var acquiredHere = false;
        if (_lockStream is null)
        {
            if (!TryAcquireLock())
            {
                return Result.Fail("Este cofre já está aberto em outro processo.");
            }
            acquiredHere = true;
        }

        try
        {
            var metaJson = await File.ReadAllTextAsync(Paths.MetadataPath, cancellationToken);
            var metadata = VaultCrypto.DeserializeMetadata(metaJson);
            if (metadata is null)
            {
                if (acquiredHere) ReleaseLock();
                return Result.Fail("Metadados do cofre inválidos.");
            }

            var masterKey = VaultCrypto.TryUnprotectWithRecoveryKey(metadata, recoveryKey);
            if (masterKey is null)
            {
                if (acquiredHere) ReleaseLock();
                return Result.Fail("Chave de recuperação inválida.");
            }

            if (!VerifyDatabaseCanOpen(Paths.DatabasePath, masterKey))
            {
                CryptographicOperations.ZeroMemory(masterKey);
                if (acquiredHere) ReleaseLock();
                return Result.Fail("Falha ao verificar integridade do banco com a chave de recuperação.");
            }

            var migrationResult = VaultSchemaMigrator.MigrateIfNeeded(Paths, metadata, masterKey, timeProvider);
            if (!migrationResult.IsSuccess)
            {
                CryptographicOperations.ZeroMemory(masterKey);
                if (acquiredHere) ReleaseLock();
                return Result.Fail(migrationResult.ErrorMessage ?? "Falha na migração.");
            }

            EnsureCompatibleColumns(Paths.DatabasePath, masterKey);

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
            if (acquiredHere) ReleaseLock();
            return Result.Fail($"Erro na recuperação do cofre: {ex.Message}");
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
            return Result.Fail("A nova senha deve ter pelo menos 6 caracteres.");
        }

        if (CurrentMetadata is null || _masterKey is null)
        {
            return Result.Fail("O cofre precisa estar aberto para trocar a senha.");
        }

        var check = await Task.Run(() => VaultCrypto.TryUnprotectWithPassword(CurrentMetadata, currentPassword), cancellationToken);
        if (check is null)
        {
            return Result.Fail("Senha atual incorreta.");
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
            return Result.Fail("O cofre não está inicializado.");
        }

        var verified = await Task.Run(() => VaultCrypto.TryUnprotectWithPassword(CurrentMetadata, password), cancellationToken);
        if (verified is null)
        {
            return Result.Fail("Senha incorreta.");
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
            return Result<string>.Fail("O cofre precisa estar aberto para gerar backup.");
        }

        var targetDir = string.IsNullOrWhiteSpace(destinationDirectory)
            ? Paths.BackupDirectory
            : Path.GetFullPath(destinationDirectory);

        if (!VaultPaths.CanWriteToDirectory(targetDir))
        {
            return Result<string>.Fail("Sem permissão de escrita no destino de backup.");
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
            return Result<string>.Fail($"Falha ao criar backup: {ex.Message}");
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
            return Result.Fail("Arquivo de backup não encontrado.");
        }

        if (!VaultPaths.CanWriteToDirectory(targetPaths.DataDirectory))
        {
            return Result.Fail("Sem permissão de escrita na pasta de destino.");
        }

        if (targetPaths.VaultExists())
        {
            return Result.Fail("A pasta de destino já contém um cofre. Escolha uma pasta vazia.");
        }

        try
        {
            await Task.Run(() =>
            {
                using var archive = ZipFile.OpenRead(backupZipPath);
                var dbEntry = archive.GetEntry("vault.db")
                    ?? throw new InvalidDataException("Backup inválido: vault.db ausente.");
                var metaEntry = archive.GetEntry("vault.meta.json")
                    ?? throw new InvalidDataException("Backup inválido: vault.meta.json ausente.");

                Directory.CreateDirectory(targetPaths.DataDirectory);
                Directory.CreateDirectory(targetPaths.BackupDirectory);

                dbEntry.ExtractToFile(targetPaths.DatabasePath, overwrite: false);
                metaEntry.ExtractToFile(targetPaths.MetadataPath, overwrite: false);
            }, cancellationToken);

            return Result.Ok();
        }
        catch (Exception ex)
        {
            return Result.Fail($"Não foi possível restaurar o backup: {ex.Message}");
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

    private static void EnsureCompatibleColumns(string dbPath, byte[] masterKey)
    {
        try
        {
            using var conn = SqlCipherConnectionFactory.OpenEncryptedConnection(dbPath, masterKey);
            EnsureColumnExists(conn, "Settings", "TodayHorizonDays", "INTEGER NOT NULL DEFAULT 7");
            EnsureColumnExists(conn, "Settings", "GoogleOAuthClientId", "TEXT NULL");
            EnsureColumnExists(conn, "Settings", "GoogleOAuthClientSecret", "TEXT NULL");
            EnsureColumnExists(conn, "Settings", "GoogleContactsAccountId", "TEXT NULL");
            EnsureColumnExists(conn, "TodoTasks", "ListName", "TEXT NOT NULL DEFAULT 'Minhas tarefas'");
            EnsureColumnExists(conn, "TodoTasks", "IsStarred", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumnExists(conn, "TodoTasks", "Recurrence", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumnExists(conn, "TodoTasks", "SubtasksJson", "TEXT NULL");
            EnsureColumnExists(conn, "TodoTasks", "BaseSnapshotJson", "TEXT NULL");
            EnsureColumnExists(conn, "TodoTasks", "RemoteConflictSnapshotJson", "TEXT NULL");
            EnsureColumnExists(conn, "TodoTasks", "RemoteConflictETag", "TEXT NULL");
            EnsureColumnExists(conn, "ScheduleEvents", "BaseSnapshotJson", "TEXT NULL");
            EnsureColumnExists(conn, "ScheduleEvents", "RemoteConflictSnapshotJson", "TEXT NULL");
            EnsureColumnExists(conn, "ScheduleEvents", "RemoteConflictETag", "TEXT NULL");
            EnsureColumnExists(conn, "People", "ExcludeFromGoogleSync", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumnExists(conn, "PersonProvenances", "BaseSnapshotJson", "TEXT NULL");
            EnsureColumnExists(conn, "PersonProvenances", "RemoteConflictSnapshotJson", "TEXT NULL");
            EnsureColumnExists(conn, "PersonProvenances", "RemoteConflictETag", "TEXT NULL");
            EnsureColumnExists(conn, "ConnectedAccounts", "EnableContactsSync", "INTEGER NOT NULL DEFAULT 1");
            EnsureColumnExists(conn, "ConnectedAccounts", "EnableCalendarSync", "INTEGER NOT NULL DEFAULT 1");
            EnsureColumnExists(conn, "ConnectedAccounts", "EnableTasksSync", "INTEGER NOT NULL DEFAULT 1");
            EnsureColumnExists(conn, "ConnectedAccounts", "LastSyncOutcome", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumnExists(conn, "ConnectedAccounts", "LastSyncSummary", "TEXT NULL");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    private static void EnsureColumnExists(Microsoft.Data.Sqlite.SqliteConnection conn, string table, string column, string sqlDefinition)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var info = conn.CreateCommand())
        {
            info.CommandText = $"PRAGMA table_info('{table}');";
            using var reader = info.ExecuteReader();
            while (reader.Read())
            {
                var colName = reader["name"]?.ToString();
                if (!string.IsNullOrEmpty(colName))
                {
                    existing.Add(colName);
                }
            }
        }

        if (!existing.Contains(column))
        {
            using var alter = conn.CreateCommand();
            alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {sqlDefinition};";
            alter.ExecuteNonQuery();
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
