using System.Buffers.Binary;
using System.Security.Cryptography;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Vault;
using MeridianDesk.Infrastructure.VaultUpgrade;
using Microsoft.Data.Sqlite;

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
    public async Task SessionPinsSelectedVaultWhenAnotherVaultBecomesNewestInFolder()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_vault_pin_{Guid.NewGuid():N}");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
        Directory.CreateDirectory(root);
        try
        {
            using var first = new VaultSessionService(time, VaultPaths.CreateDefault(root));
            var firstCreated = await first.CreateVaultAsync("SenhaPrimeiro123", Argon2Parameters.FastForTests);
            Assert.IsTrue(firstCreated.IsSuccess, firstCreated.ErrorMessage);
            var firstPath = first.Paths.VaultFilePath;
            first.CloseVault();

            Assert.IsNull(first.Paths.ExplicitVaultFilePath);
            var firstOpened = await first.UnlockWithPasswordAsync("SenhaPrimeiro123");
            Assert.IsTrue(firstOpened.IsSuccess, firstOpened.ErrorMessage);
            Assert.AreEqual(Path.GetFullPath(firstPath), first.Paths.ExplicitVaultFilePath);
            var firstHeaderBeforeWrite = MdVaultHeader.TryRead(firstPath);
            Assert.IsNotNull(firstHeaderBeforeWrite);

            time.SetUtcNow(time.GetUtcNow().AddMinutes(1));
            using var second = new VaultSessionService(time, VaultPaths.CreateDefault(root));
            var secondCreated = await second.CreateVaultAsync("SenhaSegundo123", "second", Argon2Parameters.FastForTests);
            Assert.IsTrue(secondCreated.IsSuccess, secondCreated.ErrorMessage);
            var secondPath = second.Paths.VaultFilePath;
            second.CloseVault();

            Assert.AreEqual(Path.GetFullPath(firstPath), VaultPaths.CreateDefault(root).VaultFilePath,
                "A directory containing multiple vaults must not select a principal by filesystem timestamp.");
            Assert.AreEqual(Path.GetFullPath(firstPath), first.Paths.VaultFilePath);

            time.SetUtcNow(time.GetUtcNow().AddMinutes(1));
            using (var firstDb = first.CreateDbContext())
            {
                firstDb.People.Add(new Person
                {
                    FullName = "Pessoa do primeiro cofre",
                    CreatedAtUtc = time.GetUtcNow(),
                    UpdatedAtUtc = time.GetUtcNow()
                });
                firstDb.SaveChanges();
            }

            var firstHeaderAfterWrite = MdVaultHeader.TryRead(firstPath);
            var secondHeaderAfterWrite = MdVaultHeader.TryRead(secondPath);
            Assert.IsNotNull(firstHeaderAfterWrite);
            Assert.IsNotNull(secondHeaderAfterWrite);
            Assert.IsGreaterThan(firstHeaderBeforeWrite.SequenceNumber, firstHeaderAfterWrite.SequenceNumber);
            Assert.AreEqual(firstHeaderBeforeWrite.VaultId, firstHeaderAfterWrite.VaultId);
            Assert.AreEqual(1UL, secondHeaderAfterWrite.SequenceNumber);

            using var secondUnlocked = new VaultSessionService(time, second.Paths);
            Assert.IsTrue((await secondUnlocked.UnlockWithPasswordAsync("SenhaSegundo123")).IsSuccess);
            using var secondDb = secondUnlocked.CreateDbContext();
            Assert.AreEqual(0, secondDb.People.Count());
        }
        finally
        {
            try
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, recursive: true);
            }
            catch { }
        }
    }

    [TestMethod]
    public async Task CloseVaultAsyncWaitsForOpenContextsAndRejectsNewOnesBeforeReleasingLock()
    {
        var paths = CreateTempPaths();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 13, 0, 0, TimeSpan.Zero));
        try
        {
            using var session = new VaultSessionService(time, paths);
            Assert.IsTrue((await session.CreateVaultAsync("SenhaTroca123", "troca", Argon2Parameters.FastForTests)).IsSuccess);
            var activeContext = session.CreateDbContext();

            var closeTask = session.CloseVaultAsync();
            Assert.IsFalse(closeTask.IsCompleted, "Close must wait while an authenticated DB context is still alive.");
            Assert.IsTrue(session.IsVaultOpened);
            Assert.Throws<UserSafeException>(() => session.CreateDbContext());

            await activeContext.DisposeAsync();
            await closeTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsFalse(session.IsVaultOpened);

            using var reopened = new VaultSessionService(time, session.Paths);
            Assert.IsTrue((await reopened.UnlockWithPasswordAsync("SenhaTroca123")).IsSuccess,
                "The next session must acquire the released vault lock.");
        }
        finally
        {
            Cleanup(paths);
        }
    }

    [TestMethod]
    public async Task InspectorAndSessionRejectFutureContainerAndMinimumAppVersionWithoutWriting()
    {
        var paths = CreateTempPaths();
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
        try
        {
            using var session = new VaultSessionService(time, paths);
            Assert.IsTrue((await session.CreateVaultAsync("SenhaFormato123", Argon2Parameters.FastForTests)).IsSuccess);
            var vaultPath = session.Paths.VaultFilePath;
            var header = MdVaultHeader.TryRead(vaultPath);
            Assert.IsNotNull(header);

            Assert.Throws<InvalidDataException>(() => MdVaultHeader.WriteUpdatedSlot(
                vaultPath,
                header with { VaultId = Guid.NewGuid() }));

            MdVaultHeader.WriteUpdatedSlot(vaultPath, header with { MinAppVersion = "99.0.0" });
            var inspector = new VaultInspector(supportedAppVersion: "1.0.0");
            var minVersionInspection = inspector.InspectFile(vaultPath);
            Assert.AreEqual(VaultInspectionStatus.NewerThanApp, minVersionInspection.Status);
            Assert.Contains("99.0.0", minVersionInspection.ErrorMessage!);

            RewriteHeaderFormatVersion(vaultPath, MdVaultHeader.CurrentContainerFormatVersion + 1);
            var futureFormatInspection = inspector.InspectFile(vaultPath);
            Assert.AreEqual(VaultInspectionStatus.NewerThanApp, futureFormatInspection.Status);
            Assert.Contains("2", futureFormatInspection.ErrorMessage!);
            Assert.AreEqual((ushort)2, futureFormatInspection.ContainerFormatVersion);
            var futureHeader = MdVaultHeader.TryRead(vaultPath);
            Assert.IsNotNull(futureHeader);
            Assert.Throws<InvalidDataException>(() => MdVaultHeader.WriteUpdatedSlot(vaultPath, futureHeader with { DisplayName = "Changed" }));

            var beforeUnlock = SHA256.HashData(File.ReadAllBytes(vaultPath));
            session.CloseVault();
            var unlock = await session.UnlockWithPasswordAsync("SenhaFormato123");
            Assert.IsFalse(unlock.IsSuccess);
            CollectionAssert.AreEqual(beforeUnlock, SHA256.HashData(File.ReadAllBytes(vaultPath)));
        }
        finally
        {
            Cleanup(paths);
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

            // Exercise the migration mechanism from the current v1 schema to a synthetic v2 step.
            var vaultFilePath = paths.VaultFilePath;
            var meta = session.CurrentMetadata!;
            var masterKey = VaultCrypto.TryUnprotectWithPassword(meta, "SenhaMigracao1")!;
            session.CloseVault();

            var (existingHeader, _) = MdVaultHeader.TryReadWithSlot(vaultFilePath);
            Assert.IsNotNull(existingHeader);
            var v1Header = existingHeader with { SchemaVersion = 1, SeriesLabel = "v1.0" };
            MdVaultHeader.WriteUpdatedSlot(vaultFilePath, v1Header);

            var steps = new List<IVaultMigrationStep>
            {
                new SyntheticSqlStep(2, 1, "v2.0", "AddIndexOnNotes", (conn, tx, _) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "CREATE INDEX IF NOT EXISTS IX_Notes_UpdatedAt ON Notes(UpdatedAtUtc);";
                    cmd.ExecuteNonQuery();
                })
            };

            var upgraderOk = new VaultUpgradeService(timeProvider, steps, targetSchemaVersionOverride: 2, targetSeriesLabelOverride: "v2.0");
            var migrateOk = await upgraderOk.UpgradeVaultAsync(vaultFilePath, "SenhaMigracao1", isRecoveryKey: false);
            Assert.IsTrue(migrateOk.Succeeded, migrateOk.ErrorMessage);
            Assert.AreEqual(2, migrateOk.ToSchemaVersion);
            Assert.IsNotNull(migrateOk.SiblingBackupFilePath);
            Assert.IsTrue(File.Exists(migrateOk.SiblingBackupFilePath!));

            var upgradedVaultPath = migrateOk.NewVaultFilePath!;
            // Simulate failing migration v2 -> v3: original v2 must stay intact
            var failingSteps = new List<IVaultMigrationStep>
            {
                new SyntheticSqlStep(3, 2, "v3.0", "BrokenSql", (conn, tx, _) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "SELECT * FROM NonExistentTable;";
                    cmd.ExecuteNonQuery();
                })
            };
            var upgraderFail = new VaultUpgradeService(timeProvider, failingSteps, targetSchemaVersionOverride: 3, targetSeriesLabelOverride: "v3.0");
            var migrateFail = await upgraderFail.UpgradeVaultAsync(upgradedVaultPath, "SenhaMigracao1", isRecoveryKey: false);
            Assert.IsFalse(migrateFail.Succeeded);
            Assert.IsFalse(File.Exists(upgradedVaultPath + ".upgrading.tmp"));

            // Simulate newer schema v99 opened by older app v1
            var (v2Header, _) = MdVaultHeader.TryReadWithSlot(upgradedVaultPath);
            Assert.IsNotNull(v2Header);
            MdVaultHeader.WriteUpdatedSlot(upgradedVaultPath, v2Header with { SchemaVersion = 99, SeriesLabel = "v99.0" });

            using var sessionNewer = new VaultSessionService(timeProvider, VaultPaths.ForFile(upgradedVaultPath));
            var futureResult = await sessionNewer.UnlockWithPasswordAsync("SenhaMigracao1");
            Assert.IsFalse(futureResult.IsSuccess);
            Assert.Contains("v99.0", futureResult.ErrorMessage!);
        }
        finally
        {
            Cleanup(paths);
        }
    }

    private sealed class SyntheticSqlStep(
        int toVersion,
        int fromVersion,
        string targetSeries,
        string stepKey,
        Action<SqliteConnection, SqliteTransaction, VaultMigrationStepContext> apply) : IVaultMigrationStep
    {
        public int FromVersion => fromVersion;
        public int ToVersion => toVersion;
        public string TargetSeriesLabel => targetSeries;
        public string StepKey => stepKey;
        public void ApplySql(SqliteConnection connection, SqliteTransaction transaction, VaultMigrationStepContext context) =>
            apply(connection, transaction, context);
    }

    [TestMethod]
    public async Task SecretProtection_IsolatesPurposes_And_RejectsLegacyVaultWithoutChangingIt()
    {
        var paths = CreateTempPaths();
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2026, 5, 1, 12, 0, 0, TimeSpan.Zero));

        try
        {
            var key = VaultCrypto.GenerateMasterKey();
            var cipherId = VaultCrypto.ProtectSecret(key, "725264609015-abc.apps.googleusercontent.com", VaultCrypto.OAuthClientIdPurpose);
            Assert.StartsWith(VaultCrypto.SecretCipherPrefix, cipherId);
            Assert.AreEqual("725264609015-abc.apps.googleusercontent.com",
                VaultCrypto.TryUnprotectSecret(key, cipherId, VaultCrypto.OAuthClientIdPurpose));

            // Cross-purpose AAD substitution must fail authentication
            Assert.IsNull(VaultCrypto.TryUnprotectSecret(key, cipherId, VaultCrypto.OAuthClientSecretPurpose));

            using (var session = new VaultSessionService(timeProvider, paths))
            {
                var created = await session.CreateVaultAsync("SenhaSegredo1", Argon2Parameters.FastForTests);
                Assert.IsTrue(created.IsSuccess);
                var mk = VaultCrypto.TryUnprotectWithPassword(session.CurrentMetadata!, "SenhaSegredo1")!;
                var vaultFile = paths.VaultFilePath;
                session.CloseVault();

                // Simulate legacy plaintext columns in Settings & ConnectedAccounts prior to upgrade
                using (var conn = SqlCipherConnectionFactory.OpenEncryptedConnection(vaultFile, mk))
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = """
                        ALTER TABLE Settings ADD COLUMN GoogleOAuthClientId TEXT NULL;
                        ALTER TABLE Settings ADD COLUMN GoogleOAuthClientSecret TEXT NULL;
                        UPDATE Settings SET GoogleOAuthClientId = 'legacy-id.apps.googleusercontent.com', GoogleOAuthClientSecret = 'GOCSPX-legacy-secret';
                        INSERT INTO ConnectedAccounts (Id, Provider, ExternalAccountId, Email, DisplayName, ColorHex, EncryptedAccessToken, EncryptedRefreshToken, GrantedScopes, EnableContactsSync, EnableCalendarSync, EnableTasksSync, EnableMeridianDataBackup, EnableFinanceBackup, EnableSubscriptionsBackup, EnableNotesBackup, EnableFocusTimeBackup, Status, LastSyncOutcome)
                        VALUES ('11111111-1111-1111-1111-111111111111', 0, 'sub-leg', 'leg@gmail.com', 'Leg', '#2563EB', 'plain-access-1', 'plain-refresh-1', 'openid', 1, 1, 1, 1, 1, 1, 1, 1, 0, 0);
                        """;
                    cmd.ExecuteNonQuery();
                }

                var (curHeader, _) = MdVaultHeader.TryReadWithSlot(vaultFile);
                Assert.IsNotNull(curHeader);
                RewriteHeaderSchemaVersion(vaultFile, 0);
                Assert.IsNull(MdVaultHeader.TryRead(vaultFile));
                var unlockRes = await session.UnlockWithPasswordAsync("SenhaSegredo1");
                Assert.IsFalse(unlockRes.IsSuccess);

                // The rejected vault remains byte-for-byte usable by its creating version: raw columns survive.
                using (var connVerify = SqlCipherConnectionFactory.OpenEncryptedConnection(vaultFile, mk))
                {
                    using var sel = connVerify.CreateCommand();
                    sel.CommandText = "SELECT GoogleOAuthClientId, GoogleOAuthClientSecret FROM Settings LIMIT 1;";
                    using var r = sel.ExecuteReader();
                    Assert.IsTrue(r.Read());
                    Assert.AreEqual("legacy-id.apps.googleusercontent.com", r.GetString(0));
                    Assert.AreEqual("GOCSPX-legacy-secret", r.GetString(1));
                }
            }
        }
        finally
        {
            Cleanup(paths);
        }
    }

    private static void RewriteHeaderSchemaVersion(string filePath, int schemaVersion)
    {
        const int slotSize = MdVaultHeader.SlotSize;
        const int hashOffset = slotSize - MdVaultHeader.Sha256Size;
        var bytes = File.ReadAllBytes(filePath);
        for (var index = 0; index < 2; index++)
        {
            var slot = bytes.AsSpan(index * slotSize, slotSize);
            BinaryPrimitives.WriteInt32LittleEndian(slot.Slice(20, sizeof(int)), schemaVersion);
            SHA256.HashData(slot[..hashOffset], slot[hashOffset..]);
        }
        File.WriteAllBytes(filePath, bytes);
    }

    private static void RewriteHeaderFormatVersion(string filePath, ushort formatVersion)
    {
        const int slotSize = MdVaultHeader.SlotSize;
        const int hashOffset = slotSize - MdVaultHeader.Sha256Size;
        var bytes = File.ReadAllBytes(filePath);
        for (var index = 0; index < 2; index++)
        {
            var slot = bytes.AsSpan(index * slotSize, slotSize);
            BinaryPrimitives.WriteUInt16LittleEndian(slot.Slice(8, sizeof(ushort)), formatVersion);
            SHA256.HashData(slot[..hashOffset], slot[hashOffset..]);
        }
        File.WriteAllBytes(filePath, bytes);
    }
}
