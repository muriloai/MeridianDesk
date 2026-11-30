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
}
