using System.IO.Compression;
using System.Text.Json;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Vault;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.Persistence;

public sealed record SchemaMigrationStep(int TargetVersion, string Description, Action<SqliteConnection> Apply);

public static class VaultSchemaMigrator
{
    public const int CurrentSchemaVersion = 3;

    private static readonly IReadOnlyList<SchemaMigrationStep> Steps = [];

    public static Result<VaultMetadata> MigrateIfNeeded(
        VaultPaths paths,
        VaultMetadata metadata,
        byte[] masterKey,
        TimeProvider timeProvider,
        IReadOnlyList<SchemaMigrationStep>? customSteps = null,
        int? targetSchemaVersionOverride = null)
    {
        var targetVersion = targetSchemaVersionOverride ?? CurrentSchemaVersion;

        if (metadata.SchemaVersion > targetVersion)
        {
            return Result<VaultMetadata>.Fail(
                $"O cofre usa o esquema v{metadata.SchemaVersion}, mais recente que esta versão do aplicativo (v{targetVersion}). Atualize o executável antes de abrir.");
        }

        if (metadata.SchemaVersion == targetVersion)
        {
            return Result<VaultMetadata>.Ok(metadata);
        }

        if (metadata.SchemaVersion < targetVersion && customSteps is null && Steps.Count == 0)
        {
            return Result<VaultMetadata>.Fail(
                $"O cofre usa o esquema v{metadata.SchemaVersion}, incompatível com esta versão (v{targetVersion}). Crie um novo cofre ou use a versão do aplicativo que o criou.");
        }

        var dbSize = new FileInfo(paths.DatabasePath).Length;
        var requiredBytes = Math.Max(16L * 1024 * 1024, dbSize * 3);
        var root = Path.GetPathRoot(Path.GetFullPath(paths.DataDirectory));
        if (!string.IsNullOrEmpty(root))
        {
            var drive = new DriveInfo(root);
            if (drive.AvailableFreeSpace < requiredBytes)
            {
                return Result<VaultMetadata>.Fail(
                    "Espaço em disco insuficiente para preparar a cópia segura de migração.");
            }
        }

        Directory.CreateDirectory(paths.BackupDirectory);
        var backupZipPath = Path.Combine(
            paths.BackupDirectory,
            $"pre-migration-v{metadata.SchemaVersion}-{timeProvider.GetUtcNow():yyyyMMdd-HHmmss}.mdvault.zip");

        try
        {
            WriteMigrationState(paths, new MigrationState(
                MigrationPhase.PreparingBackup,
                metadata.SchemaVersion,
                targetVersion,
                backupZipPath,
                timeProvider.GetUtcNow()));

            if (File.Exists(paths.WorkingMigrationDbPath))
            {
                File.Delete(paths.WorkingMigrationDbPath);
            }

            // Flush WAL and create a consistent encrypted working copy + recoverable backup
            long prePeopleCount;
            long preObligationSum;
            using (var sourceConn = SqlCipherConnectionFactory.OpenEncryptedConnection(paths.DatabasePath, masterKey))
            {
                using (var chk = sourceConn.CreateCommand())
                {
                    chk.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                    chk.ExecuteNonQuery();
                }

                (prePeopleCount, preObligationSum) = ReadVerificationMetrics(sourceConn);

                using (var destConn = SqlCipherConnectionFactory.OpenEncryptedConnection(paths.WorkingMigrationDbPath, masterKey))
                {
                    sourceConn.BackupDatabase(destConn);
                }
            }

            CreatePreMigrationBackupZip(paths.WorkingMigrationDbPath, paths.MetadataPath, backupZipPath);

            WriteMigrationState(paths, new MigrationState(
                MigrationPhase.ApplyingMigrations,
                metadata.SchemaVersion,
                targetVersion,
                backupZipPath,
                timeProvider.GetUtcNow()));

            var allSteps = customSteps ?? Steps;
            using (var workConn = SqlCipherConnectionFactory.OpenEncryptedConnection(paths.WorkingMigrationDbPath, masterKey))
            {
                foreach (var step in allSteps.Where(s => s.TargetVersion > metadata.SchemaVersion && s.TargetVersion <= targetVersion).OrderBy(s => s.TargetVersion))
                {
                    using var tx = workConn.BeginTransaction();
                    step.Apply(workConn);
                    tx.Commit();
                }

                WriteMigrationState(paths, new MigrationState(
                    MigrationPhase.VerifyingIntegrity,
                    metadata.SchemaVersion,
                    targetVersion,
                    backupZipPath,
                    timeProvider.GetUtcNow()));

                using (var integrityCmd = workConn.CreateCommand())
                {
                    integrityCmd.CommandText = "PRAGMA integrity_check;";
                    var integrity = integrityCmd.ExecuteScalar()?.ToString();
                    if (!string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException($"Falha na verificação de integridade: {integrity}");
                    }
                }

                using (var fkCmd = workConn.CreateCommand())
                {
                    fkCmd.CommandText = "PRAGMA foreign_key_check;";
                    using var reader = fkCmd.ExecuteReader();
                    if (reader.Read())
                    {
                        throw new InvalidOperationException("Falha na verificação de chaves estrangeiras após migração.");
                    }
                }

                var (postPeopleCount, postObligationSum) = ReadVerificationMetrics(workConn);
                if (postPeopleCount != prePeopleCount || postObligationSum != preObligationSum)
                {
                    throw new InvalidOperationException("Divergência de contagens ou totais financeiros detectada durante a verificação da migração.");
                }
            }

            SqliteConnection.ClearAllPools();

            WriteMigrationState(paths, new MigrationState(
                MigrationPhase.SwappingFiles,
                metadata.SchemaVersion,
                targetVersion,
                backupZipPath,
                timeProvider.GetUtcNow()));

            if (File.Exists(paths.PreviousBackupDbPath))
            {
                File.Delete(paths.PreviousBackupDbPath);
            }

            File.Replace(paths.WorkingMigrationDbPath, paths.DatabasePath, paths.PreviousBackupDbPath, ignoreMetadataErrors: true);

            var updatedMeta = metadata with
            {
                SchemaVersion = targetVersion,
                UpdatedAtUtc = timeProvider.GetUtcNow()
            };
            File.WriteAllText(paths.MetadataPath, VaultCrypto.SerializeMetadata(updatedMeta));

            if (File.Exists(paths.MigrationStatePath))
            {
                File.Delete(paths.MigrationStatePath);
            }

            return Result<VaultMetadata>.Ok(updatedMeta);
        }
        catch (Exception ex)
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (File.Exists(paths.WorkingMigrationDbPath))
                {
                    File.Delete(paths.WorkingMigrationDbPath);
                }
            }
            catch
            {
                // Preserve original files above all else
            }

            return Result<VaultMetadata>.Fail($"Falha na migração do cofre. Os arquivos originais foram preservados: {ex.Message}");
        }
    }

    private static (long PeopleCount, long ObligationSum) ReadVerificationMetrics(SqliteConnection conn)
    {
        long peopleCount = 0;
        long obligationSum = 0;

        if (TableExists(conn, "People"))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM People;";
            peopleCount = Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
        }

        if (TableExists(conn, "FinancialObligations"))
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COALESCE(SUM(AmountCents), 0) FROM FinancialObligations WHERE IsCancelled = 0;";
            obligationSum = Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
        }

        return (peopleCount, obligationSum);
    }

    private static bool TableExists(SqliteConnection conn, string tableName)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name;";
        cmd.Parameters.AddWithValue("$name", tableName);
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L) > 0;
    }

    private static void CreatePreMigrationBackupZip(string dbPath, string metadataPath, string zipPath)
    {
        if (File.Exists(zipPath))
        {
            File.Delete(zipPath);
        }

        using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        archive.CreateEntryFromFile(dbPath, "vault.db");
        archive.CreateEntryFromFile(metadataPath, "vault.meta.json");
    }

    private static void WriteMigrationState(VaultPaths paths, MigrationState state)
    {
        var json = JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(paths.MigrationStatePath, json);
    }
}
