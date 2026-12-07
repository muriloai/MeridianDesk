using System.Security.Cryptography;
using System.Text;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Vault;
using Microsoft.Data.Sqlite;

namespace MeridianDesk.Infrastructure.VaultUpgrade;

public static class VaultIntegrityAuditor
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

    public static VaultAuditSnapshot CaptureSnapshot(SqliteConnection connection)
    {
        var tables = new Dictionary<string, TableAuditRecord>(StringComparer.Ordinal);
        foreach (var tableName in ListUserTables(connection))
        {
            var pkCols = GetPrimaryKeyColumns(connection, tableName);
            var rowCount = CountRows(connection, tableName);
            var pkHash = HashPrimaryKeys(connection, tableName, pkCols);
            tables[tableName] = new TableAuditRecord(tableName, rowCount, pkHash);
        }

        var totals = ReadFinancialTotals(connection);
        var schemaSig = VaultSchemaSignatureHelper.ComputeSchemaSignature(connection);
        return new VaultAuditSnapshot(tables, totals, schemaSig);
    }

    public static void VerifyUpgrade(
        VaultAuditSnapshot before,
        VaultAuditSnapshot after,
        SqliteConnection targetConnection,
        byte[] masterKey,
        IReadOnlyCollection<IVaultMigrationStep> appliedSteps)
    {
        VerifyLowLevelDatabaseIntegrity(targetConnection);

        var allowedChangedTables = appliedSteps
            .SelectMany(s => s.ExpectedChangedTables)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var (tableName, beforeRec) in before.Tables)
        {
            if (string.Equals(tableName, "_vault_schema_history", StringComparison.Ordinal))
                continue;

            if (!after.Tables.TryGetValue(tableName, out var afterRec))
            {
                if (!allowedChangedTables.Contains(tableName))
                    throw new InvalidOperationException($"{Strings.Vault_MigrationMetricsMismatch} (Missing table: {tableName})");
                continue;
            }

            if (!allowedChangedTables.Contains(tableName))
            {
                if (afterRec.RowCount != beforeRec.RowCount ||
                    !string.Equals(afterRec.PrimaryKeysSha256, beforeRec.PrimaryKeysSha256, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"{Strings.Vault_MigrationMetricsMismatch} (Table mismatch: {tableName})");
                }
            }
        }

        if (before.FinancialTotals != after.FinancialTotals &&
            !allowedChangedTables.Overlaps(["Purchases", "FinancialObligations", "SettlementEntries", "ExpectedIncomes", "BalanceSnapshots"]))
        {
            throw new InvalidOperationException(Strings.Vault_MigrationMetricsMismatch);
        }

        foreach (var step in appliedSteps)
        {
            step.VerifyTransformedData(before, after, targetConnection);
        }

        VerifyAllEncryptedSecretsReadable(targetConnection, masterKey);
    }

    public static void VerifyAllEncryptedSecretsReadable(SqliteConnection connection, byte[] masterKey)
    {
        VerifyColumnSecrets(connection, "ConnectedAccounts", "EncryptedAccessToken", VaultCrypto.AccountAccessTokenPurpose, masterKey, allowNullOrEmpty: true);
        VerifyColumnSecrets(connection, "ConnectedAccounts", "EncryptedRefreshToken", VaultCrypto.AccountRefreshTokenPurpose, masterKey, allowNullOrEmpty: true);
        VerifyColumnSecrets(connection, "GoogleOAuthProfiles", "EncryptedClientId", VaultCrypto.OAuthClientIdPurpose, masterKey, allowNullOrEmpty: false);
        VerifyColumnSecrets(connection, "GoogleOAuthProfiles", "EncryptedClientSecret", VaultCrypto.OAuthClientSecretPurpose, masterKey, allowNullOrEmpty: true);
        VerifyColumnSecrets(connection, "PrivateVaultSyncStates", "EncryptedAccountKey", VaultCrypto.PrivateArchiveKeyPurpose, masterKey, allowNullOrEmpty: true);
    }

    private static void VerifyColumnSecrets(
        SqliteConnection connection,
        string tableName,
        string columnName,
        string purpose,
        byte[] masterKey,
        bool allowNullOrEmpty)
    {
        if (!TableAndColumnExist(connection, tableName, columnName))
            return;

        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT \"{columnName}\" FROM \"{tableName}\";";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (reader.IsDBNull(0))
            {
                if (!allowNullOrEmpty)
                    throw new InvalidOperationException($"{Strings.Vault_MigrationIntegrityFailed} ({tableName}.{columnName})");
                continue;
            }

            var value = reader.GetString(0);
            if (string.IsNullOrWhiteSpace(value))
            {
                if (!allowNullOrEmpty)
                    throw new InvalidOperationException($"{Strings.Vault_MigrationIntegrityFailed} ({tableName}.{columnName})");
                continue;
            }

            var decrypted = VaultCrypto.TryUnprotectSecret(masterKey, value, purpose);
            if (decrypted is null)
                throw new InvalidOperationException($"{Strings.Vault_MigrationIntegrityFailed} ({tableName}.{columnName})");
        }
    }

    private static List<string> ListUserTables(SqliteConnection connection)
    {
        var list = new List<string>();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name;";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(reader.GetString(0));
        return list;
    }

    private static List<string> GetPrimaryKeyColumns(SqliteConnection connection, string tableName)
    {
        var cols = new List<(int PkOrder, string Name)>();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info(\"{tableName}\");";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var pk = reader.GetInt32(5);
            if (pk > 0)
                cols.Add((pk, reader.GetString(1)));
        }
        return cols.OrderBy(c => c.PkOrder).Select(c => c.Name).ToList();
    }

    private static long CountRows(SqliteConnection connection, string tableName)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM \"{tableName}\";";
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
    }

    private static string HashPrimaryKeys(SqliteConnection connection, string tableName, List<string> pkCols)
    {
        if (pkCols.Count == 0)
            return CountRows(connection, tableName).ToString();

        var selectCols = string.Join(", ", pkCols.Select(c => $"\"{c}\""));
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT {selectCols} FROM \"{tableName}\" ORDER BY {selectCols};";
        using var reader = cmd.ExecuteReader();
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var newline = "\n"u8.ToArray();
        var sep = "|"u8.ToArray();
        while (reader.Read())
        {
            for (var i = 0; i < pkCols.Count; i++)
            {
                if (i > 0)
                    sha.AppendData(sep);
                var val = reader.IsDBNull(i) ? "<NULL>" : Convert.ToString(reader.GetValue(i)) ?? "";
                sha.AppendData(Encoding.UTF8.GetBytes(val));
            }
            sha.AppendData(newline);
        }
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    private static FinancialTotalsAudit ReadFinancialTotals(SqliteConnection connection)
    {
        return new FinancialTotalsAudit(
            SumColumn(connection, "Purchases", "TotalAmountCents"),
            SumColumn(connection, "FinancialObligations", "AmountCents", "WHERE IsCancelled = 0"),
            SumColumn(connection, "FinancialObligations", "AmountCents"),
            SumColumn(connection, "SettlementEntries", "AmountCents"),
            SumColumn(connection, "ExpectedIncomes", "AmountCents"),
            SumColumn(connection, "BalanceSnapshots", "AmountCents"));
    }

    private static long SumColumn(SqliteConnection connection, string tableName, string columnName, string? whereClause = null)
    {
        if (!TableAndColumnExist(connection, tableName, columnName))
            return 0L;

        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT COALESCE(SUM(\"{columnName}\"), 0) FROM \"{tableName}\" {whereClause};";
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
    }

    private static bool TableAndColumnExist(SqliteConnection connection, string tableName, string columnName)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $t;";
        cmd.Parameters.AddWithValue("$t", tableName);
        if (Convert.ToInt64(cmd.ExecuteScalar() ?? 0L) == 0)
            return false;

        using var colCmd = connection.CreateCommand();
        colCmd.CommandText = $"PRAGMA table_info(\"{tableName}\");";
        using var reader = colCmd.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
