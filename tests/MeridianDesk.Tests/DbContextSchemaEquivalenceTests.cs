using System.Security.Cryptography;
using System.Text;
using MeridianDesk.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Tests;

[TestClass]
public sealed class DbContextSchemaEquivalenceTests
{
    private const string BaselineDdlSha256 = "B4C2BA745CFF2EA76DC06C9F2077AAD8964498E74FCD2EE621932D5D43FD0946";

    [TestMethod]
    public async Task DbContext_DomainSplitConfigurations_ProduceExactBaselineSchemaAndIndexes()
    {
        SqlCipherInitializer.EnsureInitialized();
        var options = new DbContextOptionsBuilder<MeridianDeskDbContext>()
            .UseSqlite("Data Source=:memory:")
            .Options;
        await using var db = new MeridianDeskDbContext(options);
        var ddl = db.Database.GenerateCreateScript().Replace("\r\n", "\n", StringComparison.Ordinal);
        var actualHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ddl)));
        Assert.AreEqual(BaselineDdlSha256, actualHash, "EF domain split must produce an identical SQLite schema.");

        await db.Database.OpenConnectionAsync();
        await db.Database.EnsureCreatedAsync();

        var conn = db.Database.GetDbConnection();
        var tables = new HashSet<string>(StringComparer.Ordinal);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%';";
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                tables.Add(reader.GetString(0));
        }

        CollectionAssert.IsSubsetOf(
            new[]
            {
                "People", "PersonPhones", "PersonEmails", "PersonAddresses", "PersonSocialProfiles", "PersonProvenances",
                "ConnectedAccounts", "FinancialObligations", "PaymentAccounts", "Notes", "NoteGroups",
                "Subscriptions", "SubscriptionNotes", "AlertItems", "RecordTransferOperations", "_vault_schema_history"
            },
            tables.ToArray());
    }
}
