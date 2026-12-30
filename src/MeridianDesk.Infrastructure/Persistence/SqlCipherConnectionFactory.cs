using MeridianDesk.Core.Vault;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.Persistence;

public static class SqlCipherConnectionFactory
{
    public static SqliteConnection OpenEncryptedConnection(
        string databasePath,
        byte[] masterKey,
        bool readOnly = false,
        bool? useMdVaultVfs = null,
        bool synchronousFull = true)
    {
        SqlCipherInitializer.EnsureInitialized();

        var fullPath = Path.GetFullPath(databasePath);
        var useContainerVfs = useMdVaultVfs ?? MdVaultHeader.HasMagic(fullPath);
        var dataSource = useContainerVfs
            ? BuildMdVaultUri(fullPath)
            : fullPath;

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = dataSource,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            ForeignKeys = true
        };

        var conn = new SqliteConnection(builder.ToString());
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA key = \"{VaultCrypto.ToSqliteHexKey(masterKey)}\"; PRAGMA busy_timeout = 5000;";
        cmd.ExecuteNonQuery();

        if (!readOnly)
        {
            var syncMode = synchronousFull ? "FULL" : "NORMAL";
            using var walCmd = conn.CreateCommand();
            walCmd.CommandText = $"PRAGMA journal_mode = WAL; PRAGMA synchronous = {syncMode};";
            walCmd.ExecuteNonQuery();
        }

        return conn;
    }

    public static MeridianDeskDbContext CreateDbContext(
        string databasePath,
        byte[] masterKey,
        Action<DateTimeOffset>? onDataCommitted = null,
        bool? useMdVaultVfs = null,
        Func<DateTimeOffset>? dataWriteTimeProvider = null,
        Action? onDisposed = null)
    {
        var conn = OpenEncryptedConnection(databasePath, masterKey, readOnly: false, useMdVaultVfs: useMdVaultVfs);
        if (onDataCommitted is not null)
            VaultSchemaHelper.EnsureSchemaHistoryTable(conn);

        var builder = new DbContextOptionsBuilder<MeridianDeskDbContext>().UseSqlite(conn);
        if (onDataCommitted is not null)
            builder.AddInterceptors(new DataWriteTransactionInterceptor());
        var options = builder.Options;

        return new MeridianDeskDbContext(options, conn, onDataCommitted, dataWriteTimeProvider, onDisposed);
    }

    public static MeridianDeskDbContext CreateReadOnlyDbContext(string databasePath, byte[] masterKey)
    {
        var conn = OpenEncryptedConnection(databasePath, masterKey, readOnly: true, useMdVaultVfs: true);
        var options = new DbContextOptionsBuilder<MeridianDeskDbContext>().UseSqlite(conn).Options;
        return new MeridianDeskDbContext(options, conn);
    }

    public static bool CheckpointAndClearPools(string databasePath, byte[] masterKey, bool? useMdVaultVfs = null)
    {
        var fullyCheckpointed = false;
        try
        {
            if (File.Exists(databasePath))
            {
                using var conn = OpenEncryptedConnection(databasePath, masterKey, readOnly: false, useMdVaultVfs: useMdVaultVfs, synchronousFull: true);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                using var reader = cmd.ExecuteReader();
                if (reader.Read())
                {
                    var busy = reader.GetInt32(0);
                    var log = reader.GetInt32(1);
                    var checkpointed = reader.GetInt32(2);
                    fullyCheckpointed = busy == 0 && (log <= 0 || checkpointed >= log);
                }
            }
            else
            {
                fullyCheckpointed = true;
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
        return fullyCheckpointed;
    }

    private static string BuildMdVaultUri(string fullPath)
    {
        var fileUri = new Uri(fullPath, UriKind.Absolute).AbsoluteUri;
        return $"{fileUri}?vfs={MdVaultVfs.VfsName}";
    }
}
