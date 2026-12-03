using MeridianDesk.Core.Finance;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Vault;

namespace MeridianDesk.Tests;

[TestClass]
public sealed class VaultSessionTests
{
    private static VaultPaths CreateTempPaths()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_vault_{Guid.NewGuid():N}");
        return VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
    }

    private static void Cleanup(VaultPaths paths)
    {
        var parent = Directory.GetParent(paths.DataDirectory)?.FullName;
        if (parent is not null && Directory.Exists(parent))
        {
            Directory.Delete(parent, recursive: true);
        }
    }

    [TestMethod]
    public async Task CreateUnlockLockRecoverAndBackup_EndToEndWorks()
    {
        var paths = CreateTempPaths();
        var restorePaths = CreateTempPaths();
        var timeProvider = TimeProvider.System;

        try
        {
            using var session = new VaultSessionService(timeProvider, paths);
            var createResult = await session.CreateVaultAsync("SenhaForte123", Argon2Parameters.FastForTests);
            Assert.IsTrue(createResult.IsSuccess, createResult.ErrorMessage);
            var recoveryKey = createResult.Value!;
            Assert.IsFalse(string.IsNullOrWhiteSpace(recoveryKey));
            Assert.IsTrue(session.IsVaultOpened);
            Assert.IsFalse(session.IsUiLocked);

            // Second writer on same vault must be rejected
            using var secondSession = new VaultSessionService(timeProvider, paths);
            var secondUnlock = await secondSession.UnlockWithPasswordAsync("SenhaForte123");
            Assert.IsFalse(secondUnlock.IsSuccess);

            // Lock UI keeps vault open for background work, then unlocks with password
            session.LockUi();
            Assert.IsTrue(session.IsUiLocked);
            Assert.IsTrue(session.IsVaultOpened);

            var badUiUnlock = await session.UnlockUiWithPasswordAsync("Errada");
            Assert.IsFalse(badUiUnlock.IsSuccess);
            Assert.IsTrue(session.IsUiLocked);

            var goodUiUnlock = await session.UnlockUiWithPasswordAsync("SenhaForte123");
            Assert.IsTrue(goodUiUnlock.IsSuccess);
            Assert.IsFalse(session.IsUiLocked);

            // Write a person to verify persistence across backup and restore
            using (var db = session.CreateDbContext())
            {
                db.People.Add(new Person
                {
                    FullName = "Ana Paula Silva",
                    Notes = "Observacao local",
                    CreatedAtUtc = timeProvider.GetUtcNow(),
                    UpdatedAtUtc = timeProvider.GetUtcNow()
                });
                await db.SaveChangesAsync();
            }

            var backupResult = await session.CreateEncryptedBackupAsync();
            Assert.IsTrue(backupResult.IsSuccess, backupResult.ErrorMessage);
            Assert.IsTrue(File.Exists(backupResult.Value!));

            session.CloseVault();
            Assert.IsFalse(session.IsVaultOpened);

            // Wrong password on closed vault fails and preserves files
            var badOpen = await session.UnlockWithPasswordAsync("SenhaErrada");
            Assert.IsFalse(badOpen.IsSuccess);
            Assert.IsFalse(session.IsVaultOpened);

            // Recover with recovery key and set new password
            var recoverResult = await session.UnlockWithRecoveryKeyAsync(
                recoveryKey,
                "NovaSenha456",
                Argon2Parameters.FastForTests);
            Assert.IsTrue(recoverResult.IsSuccess, recoverResult.ErrorMessage);

            session.CloseVault();

            var unlockNew = await session.UnlockWithPasswordAsync("NovaSenha456");
            Assert.IsTrue(unlockNew.IsSuccess, unlockNew.ErrorMessage);

            // Restore backup into another location (original password at backup time)
            var restoreRes = await session.RestoreBackupAsync(backupResult.Value!, restorePaths);
            Assert.IsTrue(restoreRes.IsSuccess, restoreRes.ErrorMessage);

            using var restoredSession = new VaultSessionService(timeProvider, restorePaths);
            var openRestored = await restoredSession.UnlockWithPasswordAsync("SenhaForte123");
            Assert.IsTrue(openRestored.IsSuccess, openRestored.ErrorMessage);

            using var restoredDb = restoredSession.CreateDbContext();
            var person = restoredDb.People.Single();
            Assert.AreEqual("Ana Paula Silva", person.FullName);
            Assert.AreEqual("Observacao local", person.Notes);
        }
        finally
        {
            Cleanup(paths);
            Cleanup(restorePaths);
        }
    }

    [TestMethod]
    public async Task SchemaMigration_PreservesDataCreatesBackupAndRejectsNewerSchema()
    {
        var paths = CreateTempPaths();
        var timeProvider = TimeProvider.System;

        try
        {
            using var session = new VaultSessionService(timeProvider, paths);
            var createResult = await session.CreateVaultAsync("SenhaMigracao1", Argon2Parameters.FastForTests);
            Assert.IsTrue(createResult.IsSuccess);

            using (var db = session.CreateDbContext())
            {
                db.People.Add(new Person
                {
                    FullName = "Carlos Eduardo",
                    CreatedAtUtc = timeProvider.GetUtcNow(),
                    UpdatedAtUtc = timeProvider.GetUtcNow()
                });
                var accountId = Guid.NewGuid();
                db.PaymentAccounts.Add(new PaymentAccount { Id = accountId, Name = "Nubank", Kind = PaymentAccountKind.CreditCard });
                var purchaseId = Guid.NewGuid();
                db.Purchases.Add(new Purchase
                {
                    Id = purchaseId,
                    Description = "Fone",
                    PaymentAccountId = accountId,
                    TotalAmountCents = 10000,
                    PurchaseDate = new DateOnly(2026, 11, 1),
                    Modality = PurchaseModality.CashOrSingle,
                    CreatedAtUtc = timeProvider.GetUtcNow()
                });
                db.FinancialObligations.Add(new FinancialObligation
                {
                    PurchaseId = purchaseId,
                    PaymentAccountId = accountId,
                    StableKey = "obg-1",
                    Description = "Fone",
                    DueDate = new DateOnly(2026, 11, 10),
                    InvoiceReferenceMonth = new DateOnly(2026, 11, 1),
                    AmountCents = 10000
                });
                await db.SaveChangesAsync();
            }

            var meta = session.CurrentMetadata!;
            var masterKey = VaultCrypto.TryUnprotectWithPassword(meta, "SenhaMigracao1")!;
            session.CloseVault();

            // Simulate v1 -> v2 migration
            var steps = new List<SchemaMigrationStep>
            {
                new(2, "Add index on Notes", conn =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "CREATE INDEX IF NOT EXISTS IX_Notes_UpdatedAt ON Notes(UpdatedAtUtc);";
                    cmd.ExecuteNonQuery();
                })
            };

            var migrateOk = VaultSchemaMigrator.MigrateIfNeeded(paths, meta, masterKey, timeProvider, steps, targetSchemaVersionOverride: 2);
            Assert.IsTrue(migrateOk.IsSuccess, migrateOk.ErrorMessage);
            Assert.AreEqual(2, migrateOk.Value!.SchemaVersion);
            Assert.HasCount(1, Directory.GetFiles(paths.BackupDirectory, "pre-migration-*.mdvault.zip"));

            // Simulate failing migration v2 -> v3: original v2 must stay intact
            var failingSteps = new List<SchemaMigrationStep>
            {
                new(3, "Broken SQL", conn =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT * FROM NonExistentTable;";
                    cmd.ExecuteNonQuery();
                })
            };
            var migrateFail = VaultSchemaMigrator.MigrateIfNeeded(paths, migrateOk.Value!, masterKey, timeProvider, failingSteps, targetSchemaVersionOverride: 3);
            Assert.IsFalse(migrateFail.IsSuccess);
            Assert.IsFalse(File.Exists(paths.WorkingMigrationDbPath));

            // Simulate newer schema v99 opened by older app v1
            var futureMeta = migrateOk.Value! with { SchemaVersion = 99 };
            var futureResult = VaultSchemaMigrator.MigrateIfNeeded(paths, futureMeta, masterKey, timeProvider);
            Assert.IsFalse(futureResult.IsSuccess);
            Assert.Contains("Atualize", futureResult.ErrorMessage!);
        }
        finally
        {
            Cleanup(paths);
        }
    }

    [TestMethod]
    public async Task SecretProtection_IsolatesPurposes_And_UnlockMigratesLegacyPlaintextGoogleSecrets()
    {
        var paths = CreateTempPaths();
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero));

        try
        {
            var key = VaultCrypto.GenerateMasterKey();
            var cipherId = VaultCrypto.ProtectSecret(key, "725264609015-abc.apps.googleusercontent.com", VaultCrypto.GoogleOAuthClientIdPurpose);
            Assert.StartsWith(VaultCrypto.SecretCipherPrefix, cipherId);
            Assert.AreEqual("725264609015-abc.apps.googleusercontent.com",
                VaultCrypto.TryUnprotectSecret(key, cipherId, VaultCrypto.GoogleOAuthClientIdPurpose));

            // Cross-purpose AAD substitution must fail authentication
            Assert.IsNull(VaultCrypto.TryUnprotectSecret(key, cipherId, VaultCrypto.GoogleOAuthClientSecretPurpose));

            using (var session = new VaultSessionService(timeProvider, paths))
            {
                var created = await session.CreateVaultAsync("SenhaSegredo1", Argon2Parameters.FastForTests);
                Assert.IsTrue(created.IsSuccess);
                var mk = VaultCrypto.TryUnprotectWithPassword(session.CurrentMetadata!, "SenhaSegredo1")!;
                session.CloseVault();

                // Simulate legacy plaintext columns in Settings & ConnectedAccounts prior to upgrade
                using (var conn = MeridianDesk.Infrastructure.Persistence.SqlCipherConnectionFactory.OpenEncryptedConnection(paths.DatabasePath, mk))
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = """
                        ALTER TABLE Settings ADD COLUMN GoogleOAuthClientId TEXT NULL;
                        ALTER TABLE Settings ADD COLUMN GoogleOAuthClientSecret TEXT NULL;
                        UPDATE Settings SET GoogleOAuthClientId = 'legacy-id.apps.googleusercontent.com', GoogleOAuthClientSecret = 'GOCSPX-legacy-secret';
                        INSERT INTO ConnectedAccounts (Id, Provider, ExternalAccountId, Email, DisplayName, ColorHex, EncryptedAccessToken, EncryptedRefreshToken, GrantedScopes, EnableContactsSync, EnableCalendarSync, EnableTasksSync, Status, LastSyncOutcome)
                        VALUES ('11111111-1111-1111-1111-111111111111', 0, 'sub-leg', 'leg@gmail.com', 'Leg', '#2563EB', 'plain-access-1', 'plain-refresh-1', 'openid', 1, 1, 1, 0, 0);
                        """;
                    cmd.ExecuteNonQuery();
                }

                var unlockRes = await session.UnlockWithPasswordAsync("SenhaSegredo1");
                Assert.IsTrue(unlockRes.IsSuccess, unlockRes.ErrorMessage);

                await using (var db = session.CreateDbContext())
                {
                    var s = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(db.Settings);
                    Assert.IsNotNull(s.EncryptedGoogleOAuthClientId);
                    Assert.StartsWith(VaultCrypto.SecretCipherPrefix, s.EncryptedGoogleOAuthClientId);
                    Assert.AreEqual("legacy-id.apps.googleusercontent.com",
                        session.UnprotectSecret(s.EncryptedGoogleOAuthClientId, VaultCrypto.GoogleOAuthClientIdPurpose));
                    Assert.AreEqual("GOCSPX-legacy-secret",
                        session.UnprotectSecret(s.EncryptedGoogleOAuthClientSecret, VaultCrypto.GoogleOAuthClientSecretPurpose));

                    var acc = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(db.ConnectedAccounts);
                    Assert.StartsWith(VaultCrypto.SecretCipherPrefix, acc.EncryptedAccessToken!);
                    Assert.StartsWith(VaultCrypto.SecretCipherPrefix, acc.EncryptedRefreshToken!);
                    Assert.AreEqual("plain-access-1",
                        session.UnprotectSecret(acc.EncryptedAccessToken, VaultCrypto.GoogleAccountAccessTokenPurpose));
                    Assert.AreEqual("plain-refresh-1",
                        session.UnprotectSecret(acc.EncryptedRefreshToken, VaultCrypto.GoogleAccountRefreshTokenPurpose));
                }

                // Ensure legacy plaintext columns were wiped to NULL
                var mk2 = VaultCrypto.TryUnprotectWithPassword(session.CurrentMetadata!, "SenhaSegredo1")!;
                using (var connVerify = MeridianDesk.Infrastructure.Persistence.SqlCipherConnectionFactory.OpenEncryptedConnection(paths.DatabasePath, mk2))
                {
                    using var sel = connVerify.CreateCommand();
                    sel.CommandText = "SELECT GoogleOAuthClientId, GoogleOAuthClientSecret FROM Settings LIMIT 1;";
                    using var r = sel.ExecuteReader();
                    Assert.IsTrue(r.Read());
                    Assert.IsTrue(r.IsDBNull(0));
                    Assert.IsTrue(r.IsDBNull(1));
                }
            }
        }
        finally
        {
            Cleanup(paths);
        }
    }
}
