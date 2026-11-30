using System.Text;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace MeridianDesk.Tests;

[TestClass]
public sealed class SqlCipherSmokeTests
{
    [TestMethod]
    public void NativeSqlCipher_EncryptsDatabaseAndRejectsWrongKey()
    {
        SqlCipherInitializer.EnsureInitialized();

        var tempDir = Path.Combine(Path.GetTempPath(), $"md_sqlcipher_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "test_vault.db");

        try
        {
            var masterKey = VaultCrypto.GenerateMasterKey();
            var wrongKey = VaultCrypto.GenerateMasterKey();

            var connString = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false
            }.ToString();

            using (var conn = new SqliteConnection(connString))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"PRAGMA key = \"{VaultCrypto.ToSqliteHexKey(masterKey)}\";";
                cmd.ExecuteNonQuery();

                cmd.CommandText = "PRAGMA cipher_version;";
                var cipherVersion = cmd.ExecuteScalar()?.ToString();
                Assert.IsFalse(string.IsNullOrWhiteSpace(cipherVersion), "SQLCipher version must be reported.");
                Assert.StartsWith("4.", cipherVersion, $"Expected SQLCipher 4.x, got {cipherVersion}");

                cmd.CommandText = "CREATE TABLE Secrets (Id INTEGER PRIMARY KEY, Val TEXT NOT NULL); INSERT INTO Secrets (Val) VALUES ('hello');";
                cmd.ExecuteNonQuery();
            }

            // Raw file header must not be plaintext SQLite
            var header = new byte[16];
            using (var fs = File.OpenRead(dbPath))
            {
                var read = fs.Read(header, 0, header.Length);
                Assert.AreEqual(16, read);
            }
            var headerText = Encoding.ASCII.GetString(header);
            Assert.IsFalse(headerText.StartsWith("SQLite format 3", StringComparison.Ordinal));

            // Reopening with wrong key must fail
            using (var badConn = new SqliteConnection(connString))
            {
                badConn.Open();
                using var cmd = badConn.CreateCommand();
                cmd.CommandText = $"PRAGMA key = \"{VaultCrypto.ToSqliteHexKey(wrongKey)}\";";
                cmd.ExecuteNonQuery();

                cmd.CommandText = "SELECT COUNT(*) FROM Secrets;";
                Assert.ThrowsExactly<SqliteException>(() => cmd.ExecuteScalar());
            }

            // Reopening with correct key succeeds
            using (var goodConn = new SqliteConnection(connString))
            {
                goodConn.Open();
                using var cmd = goodConn.CreateCommand();
                cmd.CommandText = $"PRAGMA key = \"{VaultCrypto.ToSqliteHexKey(masterKey)}\";";
                cmd.ExecuteNonQuery();

                cmd.CommandText = "SELECT Val FROM Secrets WHERE Id = 1;";
                var val = cmd.ExecuteScalar()?.ToString();
                Assert.AreEqual("hello", val);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
