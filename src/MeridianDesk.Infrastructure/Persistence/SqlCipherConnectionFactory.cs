using MeridianDesk.Core.Vault;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.Persistence;

public static class SqlCipherConnectionFactory
{
    public static SqliteConnection OpenEncryptedConnection(string databasePath, byte[] masterKey, bool readOnly = false)
    {
        SqlCipherInitializer.EnsureInitialized();

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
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
            using var walCmd = conn.CreateCommand();
            walCmd.CommandText = "PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL;";
            walCmd.ExecuteNonQuery();
        }

        return conn;
    }

    public static MeridianDeskDbContext CreateDbContext(string databasePath, byte[] masterKey)
    {
        var conn = OpenEncryptedConnection(databasePath, masterKey);
        var options = new DbContextOptionsBuilder<MeridianDeskDbContext>()
            .UseSqlite(conn)
            .Options;

        return new MeridianDeskDbContext(options, conn);
    }
}
