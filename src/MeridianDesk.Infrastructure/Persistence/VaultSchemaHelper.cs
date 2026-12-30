using System.Security.Cryptography;
using System.Text;
using MeridianDesk.Core.Resources;
using Microsoft.Data.Sqlite;

namespace MeridianDesk.Infrastructure.Persistence;

public static class VaultSchemaHelper
{
    public static void VerifyLowLevelDatabaseIntegrity(SqliteConnection connection)
    {
        // 1. SQLCipher HMAC page verification (empty or "ok" means supported & valid)
        using (var cipherCmd = connection.CreateCommand())
        {
            cipherCmd.CommandText = "PRAGMA cipher_integrity_check;";
            using var reader = cipherCmd.ExecuteReader();
            while (reader.Read())
            {
                var value = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                if (!string.IsNullOrWhiteSpace(value) &&
                    !string.Equals(value, "ok", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"{Strings.Vault_MigrationIntegrityFailed} ({value})");
                }
            }
        }

        // 2. SQLite structural B-tree check
        using (var integrityCmd = connection.CreateCommand())
        {
            integrityCmd.CommandText = "PRAGMA integrity_check;";
            var integrity = integrityCmd.ExecuteScalar()?.ToString();
            if (!string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(Strings.Vault_MigrationIntegrityFailed);
        }

        // 3. Foreign key referential integrity check
        using (var fkCmd = connection.CreateCommand())
        {
            fkCmd.CommandText = "PRAGMA foreign_key_check;";
            using var reader = fkCmd.ExecuteReader();
            if (reader.Read())
                throw new InvalidOperationException(Strings.Vault_MigrationForeignKeyFailed);
        }
    }

    public static int CountUserTables(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%';";
        return Convert.ToInt32(cmd.ExecuteScalar() ?? 0);
    }

    public static string ComputeSchemaSignature(SqliteConnection connection)
    {
        var items = new List<string>();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT type, name, COALESCE(sql, '')
            FROM sqlite_master
            WHERE name NOT LIKE 'sqlite_%'
            ORDER BY type, name;
            """;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var type = reader.GetString(0);
            var name = reader.GetString(1);
            var sql = reader.GetString(2).Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
            items.Add($"{type}|{name}|{sql}");
        }

        var canonical = string.Join("\n", items);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    public static int ReadUserVersion(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(cmd.ExecuteScalar() ?? 0);
    }

    public static void WriteUserVersion(SqliteConnection connection, SqliteTransaction? transaction, int version)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"PRAGMA user_version = {version};";
        cmd.ExecuteNonQuery();
    }

    public static void EnsureSchemaHistoryTable(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        using (var exists = connection.CreateCommand())
        {
            exists.Transaction = transaction;
            exists.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = '_vault_schema_history' LIMIT 1;";
            if (exists.ExecuteScalar() is not null)
                return;
        }

        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS "_vault_schema_history" (
                "Id" INTEGER NOT NULL CONSTRAINT "PK__vault_schema_history" PRIMARY KEY AUTOINCREMENT,
                "FromSchemaVersion" INTEGER NOT NULL,
                "ToSchemaVersion" INTEGER NOT NULL,
                "SeriesLabel" TEXT NOT NULL,
                "AppVersion" TEXT NOT NULL,
                "EngineUsed" TEXT NOT NULL,
                "StepKey" TEXT NOT NULL,
                "AppliedAtUtc" TEXT NOT NULL,
                "DurationMs" INTEGER NOT NULL,
                "VerifiedTablesCount" INTEGER NOT NULL,
                "SchemaSignatureSha256" TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }
}
