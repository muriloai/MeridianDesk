using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace MeridianDesk.Infrastructure.VaultUpgrade;

public sealed record VaultMigrationStepContext(
    byte[] MasterKey,
    string SourceFilePath,
    string DestinationFilePath,
    string AppVersion,
    DateTimeOffset AppliedAtUtc);

public sealed record TableAuditRecord(
    string TableName,
    long RowCount,
    string PrimaryKeysSha256);

public sealed record FinancialTotalsAudit(
    long PurchasesTotalCents,
    long ActiveObligationsTotalCents,
    long AllObligationsTotalCents,
    long SettlementsTotalCents,
    long ExpectedIncomesTotalCents,
    long BalanceSnapshotsTotalCents);

public sealed record VaultAuditSnapshot(
    IReadOnlyDictionary<string, TableAuditRecord> Tables,
    FinancialTotalsAudit FinancialTotals,
    string SchemaSignatureSha256);

public interface IVaultMigrationStep
{
    int FromVersion { get; }
    int ToVersion { get; }
    string TargetSeriesLabel { get; }
    string StepKey { get; }
    bool IsFullRebuild => false;
    IReadOnlySet<string> ExpectedChangedTables => EmptySet;

    void ApplySql(SqliteConnection connection, SqliteTransaction transaction, VaultMigrationStepContext context);

    void ApplyFullRebuild(
        SqliteConnection sourceReadOnly,
        SqliteConnection destinationReadWrite,
        VaultMigrationStepContext context) =>
        throw new NotSupportedException("Full rebuild is not supported by this SQL migration step.");

    void VerifyTransformedData(VaultAuditSnapshot before, VaultAuditSnapshot after, SqliteConnection connection) { }

    private static readonly IReadOnlySet<string> EmptySet = new HashSet<string>(StringComparer.Ordinal);
}

public static class VaultSchemaSignatureHelper
{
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

    public static void InsertHistoryEntry(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        int fromVersion,
        int toVersion,
        string seriesLabel,
        string appVersion,
        string engineUsed,
        string stepKey,
        DateTimeOffset appliedAtUtc,
        long durationMs,
        int verifiedTablesCount,
        string schemaSignatureSha256)
    {
        EnsureSchemaHistoryTable(connection, transaction);
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO "_vault_schema_history" (
                "FromSchemaVersion", "ToSchemaVersion", "SeriesLabel", "AppVersion",
                "EngineUsed", "StepKey", "AppliedAtUtc", "DurationMs",
                "VerifiedTablesCount", "SchemaSignatureSha256"
            ) VALUES (
                $from, $to, $series, $app, $engine, $step, $at, $dur, $tables, $sig
            );
            """;
        cmd.Parameters.AddWithValue("$from", fromVersion);
        cmd.Parameters.AddWithValue("$to", toVersion);
        cmd.Parameters.AddWithValue("$series", seriesLabel);
        cmd.Parameters.AddWithValue("$app", appVersion);
        cmd.Parameters.AddWithValue("$engine", engineUsed);
        cmd.Parameters.AddWithValue("$step", stepKey);
        cmd.Parameters.AddWithValue("$at", appliedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$dur", durationMs);
        cmd.Parameters.AddWithValue("$tables", verifiedTablesCount);
        cmd.Parameters.AddWithValue("$sig", schemaSignatureSha256);
        cmd.ExecuteNonQuery();
    }
}
