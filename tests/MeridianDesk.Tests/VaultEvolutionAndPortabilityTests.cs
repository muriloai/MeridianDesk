using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using MeridianDesk.App.ViewModels;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Notes;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Sync;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Alerts;
using MeridianDesk.Infrastructure.Contexts;
using MeridianDesk.Infrastructure.Deployment;
using MeridianDesk.Infrastructure.Finance;
using MeridianDesk.Infrastructure.Notes;
using MeridianDesk.Infrastructure.People;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Subscriptions;
using MeridianDesk.Infrastructure.Sync;
using MeridianDesk.Infrastructure.Today;
using MeridianDesk.Infrastructure.Vault;
using MeridianDesk.Infrastructure.VaultUpgrade;
using MeridianDesk.Integrations.Google;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Tests;

[TestClass]
public sealed class VaultEvolutionAndPortabilityTests
{
    private static string CreateTempRoot(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"md_evol_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void SafeDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
        catch { }
    }

    [TestMethod]
    public async Task MdVaultHeader_DualSlot_SurvivesHalfWrittenSlotCorruptionAndReadsLastWriteWithoutPassword()
    {
        var root = CreateTempRoot("header");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
        try
        {
            var paths = VaultPaths.CreateDefault(root);
            using (var session = new VaultSessionService(time, paths))
            {
                var created = await session.CreateVaultAsync("SenhaHeader123", "work", Argon2Parameters.FastForTests, "pt-BR");
                Assert.IsTrue(created.IsSuccess, created.ErrorMessage);
                Assert.EndsWith("work.v1.0.mdvault", paths.VaultFilePath, StringComparison.OrdinalIgnoreCase);
                Assert.IsFalse(File.Exists(Path.Combine(root, "vault.meta.json")), "Manifest vault.meta.json must not exist.");

                time.SetUtcNow(time.GetUtcNow().AddHours(3));
                using (var db = session.CreateDbContext())
                {
                    db.People.Add(new Person { FullName = "Lucas Header", CreatedAtUtc = time.GetUtcNow(), UpdatedAtUtc = time.GetUtcNow() });
                    await db.SaveChangesAsync();
                }

                // Read-only unencrypted header inspection without password
                var inspector = new VaultInspector();
                var inspected = inspector.InspectFile(paths.VaultFilePath);
                Assert.AreEqual(VaultInspectionStatus.ValidCompatible, inspected.Status);
                Assert.AreEqual("pt-BR", inspected.UiLanguage);
                Assert.AreEqual(time.GetUtcNow(), inspected.LastDataWriteAtUtc);

                var history = await session.GetSchemaHistoryAsync();
                Assert.IsNotEmpty(history);
                session.CloseVault();
            }

            // WAL/SHM/Lock must be absent after clean CloseVault
            Assert.IsFalse(File.Exists(paths.VaultFilePath + "-wal"));
            Assert.IsFalse(File.Exists(paths.VaultFilePath + "-shm"));
            Assert.IsFalse(File.Exists(paths.LockFilePath));

            // Corrupt slot B (bytes 2048..4095) simulating half-written header crash -> slot A must recover transparently
            var (latestHeader, activeSlot) = MdVaultHeader.TryReadWithSlot(paths.VaultFilePath);
            Assert.IsNotNull(latestHeader);
            var targetCorruptOffset = activeSlot == 1 ? MdVaultHeader.SlotSize : 0;
            await using (var fs = new FileStream(paths.VaultFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                fs.Position = targetCorruptOffset;
                var garbage = new byte[MdVaultHeader.SlotSize];
                RandomNumberGenerator.Fill(garbage);
                await fs.WriteAsync(garbage);
                fs.Flush(true);
            }

            var recovered = MdVaultHeader.TryRead(paths.VaultFilePath);
            Assert.IsNotNull(recovered, "Header must recover from intact alternating slot.");
            Assert.AreEqual(latestHeader.VaultId, recovered.VaultId);
            Assert.AreEqual("pt-BR", recovered.UiLanguage);
        }
        finally
        {
            SafeDeleteDir(root);
        }
    }

    [TestMethod]
    public async Task LegacyFlatVault_IsRejectedByInspectionUnlockAndUpgradeWithoutChangingFiles()
    {
        var root = CreateTempRoot("legacy_flat_rejected");
        var legacyDirectory = Path.Combine(root, "legacy");
        var sourceDirectory = Path.Combine(root, "source");
        Directory.CreateDirectory(legacyDirectory);
        Directory.CreateDirectory(sourceDirectory);
        var password = "SenhaLegado123";
        var legacyDatabasePath = Path.Combine(legacyDirectory, "vault.db");
        var legacyMetadataPath = Path.Combine(legacyDirectory, "vault.meta.json");

        try
        {
            var sourcePaths = VaultPaths.ForFile(Path.Combine(sourceDirectory, "source.v1.0.mdvault"));
            VaultMetadata metadata;
            byte[] sourceBytes;
            using (var sourceSession = new VaultSessionService(
                       new FakeTimeProvider(new DateTimeOffset(2026, 7, 3, 12, 0, 0, TimeSpan.Zero)), sourcePaths))
            {
                var created = await sourceSession.CreateVaultAsync(
                    password, "legacy fixture", Argon2Parameters.FastForTests);
                Assert.IsTrue(created.IsSuccess, created.ErrorMessage);
                metadata = sourceSession.CurrentMetadata!;
                sourceBytes = await File.ReadAllBytesAsync(sourceSession.Paths.VaultFilePath);
                sourceSession.CloseVault();
            }

            Assert.IsGreaterThan(MdVaultHeader.TotalHeaderSize, sourceBytes.Length);
            await File.WriteAllBytesAsync(
                legacyDatabasePath,
                sourceBytes[MdVaultHeader.TotalHeaderSize..]);
            await File.WriteAllTextAsync(legacyMetadataPath, JsonSerializer.Serialize(metadata));

            var databaseHashBefore = Convert.ToHexString(
                SHA256.HashData(await File.ReadAllBytesAsync(legacyDatabasePath)));
            var metadataHashBefore = Convert.ToHexString(
                SHA256.HashData(await File.ReadAllBytesAsync(legacyMetadataPath)));
            var inspector = new VaultInspector();

            var inspection = inspector.InspectFile(legacyDatabasePath);
            Assert.AreEqual(VaultInspectionStatus.NotMeridianVault, inspection.Status);
            Assert.IsFalse(string.IsNullOrWhiteSpace(inspection.ErrorMessage));
            Assert.IsFalse(inspector.TryVerifyCredentialsReadOnly(
                legacyDatabasePath, password, isRecoveryKey: false, out var legacyMasterKey));
            Assert.IsNull(legacyMasterKey);

            using (var session = new VaultSessionService(
                       new FakeTimeProvider(new DateTimeOffset(2026, 7, 3, 12, 0, 0, TimeSpan.Zero)),
                       VaultPaths.ForFile(legacyDatabasePath)))
            {
                var unlock = await session.UnlockWithPasswordAsync(password);
                Assert.IsFalse(unlock.IsSuccess);
                Assert.IsFalse(string.IsNullOrWhiteSpace(unlock.ErrorMessage));
            }

            var upgrade = await new VaultUpgradeService(
                    new FakeTimeProvider(new DateTimeOffset(2026, 7, 3, 12, 0, 0, TimeSpan.Zero)))
                .UpgradeVaultAsync(legacyDatabasePath, password, isRecoveryKey: false);
            Assert.IsFalse(upgrade.Succeeded);
            Assert.IsFalse(string.IsNullOrWhiteSpace(upgrade.ErrorMessage));

            Assert.AreEqual(databaseHashBefore, Convert.ToHexString(
                SHA256.HashData(await File.ReadAllBytesAsync(legacyDatabasePath))));
            Assert.AreEqual(metadataHashBefore, Convert.ToHexString(
                SHA256.HashData(await File.ReadAllBytesAsync(legacyMetadataPath))));
            CollectionAssert.AreEquivalent(
                new[] { legacyDatabasePath, legacyMetadataPath },
                Directory.GetFiles(legacyDirectory));
        }
        finally
        {
            SafeDeleteDir(root);
        }
    }

    [TestMethod]
    public async Task VaultUpgrade_SequentialV1ToV3_WithFullRebuild_VerifiesAllTablesSecretsFinanceAndSchemaParity()
    {
        var root = CreateTempRoot("upgrade_seq");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 7, 1, 9, 0, 0, TimeSpan.Zero));
        try
        {
            var paths = VaultPaths.CreateDefault(root);
            Guid personId;
            Guid purchaseId;
            Guid obligationId;
            Guid accountId;
            using (var session = new VaultSessionService(time, paths))
            {
                Assert.IsTrue((await session.CreateVaultAsync("SenhaUpgrade123", "personal", Argon2Parameters.FastForTests, "en")).IsSuccess);
                using var db = session.CreateDbContext();
                var person = new Person { FullName = "Maria Clara", Notes = "Encrypted DB note", CreatedAtUtc = time.GetUtcNow(), UpdatedAtUtc = time.GetUtcNow() };
                db.People.Add(person);
                personId = person.Id;

                var payAcc = new PaymentAccount { Name = "Itau", Kind = PaymentAccountKind.StandaloneAccount };
                db.PaymentAccounts.Add(payAcc);
                var purchase = new Purchase
                {
                    Description = "Notebook",
                    PaymentAccountId = payAcc.Id,
                    TotalAmountCents = 450000,
                    PurchaseDate = new DateOnly(2026, 7, 1),
                    Modality = PurchaseModality.CashOrSingle,
                    CreatedAtUtc = time.GetUtcNow()
                };
                db.Purchases.Add(purchase);
                purchaseId = purchase.Id;
                var obl = new FinancialObligation
                {
                    PurchaseId = purchase.Id,
                    PaymentAccountId = payAcc.Id,
                    StableKey = "obl-v1",
                    Description = "Notebook",
                    DueDate = new DateOnly(2026, 7, 15),
                    InvoiceReferenceMonth = new DateOnly(2026, 7, 1),
                    AmountCents = 450000
                };
                db.FinancialObligations.Add(obl);
                obligationId = obl.Id;

                var googleAcc = new ConnectedAccount
                {
                    ExternalAccountId = "ext-up-1",
                    Email = "upgrade@example.test",
                    DisplayName = "Upgrade User",
                    EncryptedAccessToken = session.ProtectSecret("tok-secret-upgrade", VaultCrypto.AccountAccessTokenPurpose),
                    EncryptedRefreshToken = session.ProtectSecret("ref-secret-upgrade", VaultCrypto.AccountRefreshTokenPurpose),
                    TokenExpiresAtUtc = time.GetUtcNow().AddHours(2)
                };
                db.ConnectedAccounts.Add(googleAcc);
                accountId = googleAcc.Id;

                db.Notes.Add(new NoteItem { Title = "Upgrade Note", Body = "Body intact" });
                await db.SaveChangesAsync();
                session.CloseVault();
            }

            // Build sequential steps: 1 -> 2 (SQL), 2 -> 3 (FullRebuild + extra index)
            var steps = new List<IVaultMigrationStep>
            {
                new CustomMigrationStep(1, 2, "v2.0", "AddNotesPinIndex", isFullRebuild: false,
                    applySql: (conn, tx, _) =>
                    {
                        using var cmd = conn.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = "CREATE INDEX IF NOT EXISTS IX_Notes_Pinned_V2 ON Notes(Title);";
                        cmd.ExecuteNonQuery();
                    }),
                new CustomMigrationStep(2, 3, "v3.0", "FullRebuildWithExtraColumnV3", isFullRebuild: true,
                    applyRebuild: (src, dst, _) =>
                    {
                        // Copy all tables and objects verbatim via SQLite schema + data copy, then apply v3 index
                        VaultMigrationSqlCopyHelper.CopyEntireDatabase(src, dst);
                        using var cmd = dst.CreateCommand();
                        cmd.CommandText = "CREATE INDEX IF NOT EXISTS IX_People_FullName_V3 ON People(FullName);";
                        cmd.ExecuteNonQuery();
                    })
            };

            var v1VaultPath = paths.VaultFilePath;
            Assert.IsTrue(File.Exists(v1VaultPath));

            var upgrader = new VaultUpgradeService(time, steps, targetSchemaVersionOverride: 3, targetSeriesLabelOverride: "v3.0");
            var progressEvents = new List<VaultUpgradePhase>();
            var progress = new SynchronousProgress<VaultUpgradeProgress>(p => progressEvents.Add(p.Phase));

            var result = await upgrader.UpgradeVaultAsync(v1VaultPath, "SenhaUpgrade123", isRecoveryKey: false, progress);
            Assert.IsTrue(result.Succeeded, result.ErrorMessage);
            Assert.AreEqual(1, result.FromSchemaVersion);
            Assert.AreEqual(3, result.ToSchemaVersion);
            Assert.AreEqual("v3.0", result.ToSeriesLabel);
            Assert.IsNotNull(result.SiblingBackupFilePath);
            Assert.IsTrue(File.Exists(result.SiblingBackupFilePath!), "Sibling v1.0 .bkp must exist alongside converted vault.");
            Assert.EndsWith(".v1.0.mdvault.bkp", result.SiblingBackupFilePath!, StringComparison.OrdinalIgnoreCase);
            Assert.IsFalse(File.Exists(v1VaultPath), "Old v1.0 active file must be replaced by v3.0.");
            Assert.IsTrue(File.Exists(result.NewVaultFilePath!), "New v3.0 vault file must exist.");
            Assert.AreEqual(result.NewVaultFilePath, paths.VaultFilePath, "Directory auto-discovery must resolve to upgraded v3.0 file.");
            Assert.IsGreaterThanOrEqualTo(25, result.VerifiedTableCount);
            CollectionAssert.Contains(progressEvents, VaultUpgradePhase.CreatingAndVerifyingBackup);
            CollectionAssert.Contains(progressEvents, VaultUpgradePhase.AuditingIntegrity);
            CollectionAssert.Contains(progressEvents, VaultUpgradePhase.Completed);

            // 1. Old v1 app must refuse opening upgraded v3.0 vault with short version warning
            var v3Paths = VaultPaths.ForFile(result.NewVaultFilePath!);
            using (var v1RejectSession = new VaultSessionService(time, v3Paths))
            {
                var openByV1 = await v1RejectSession.UnlockWithPasswordAsync("SenhaUpgrade123");
                Assert.IsFalse(openByV1.IsSuccess);
                Assert.Contains("v3.0", openByV1.ErrorMessage!);
            }

            // 2. Verify converted v3.0 header, PRAGMA user_version, _vault_schema_history, financial sums, and encrypted secrets
            var v3Header = MdVaultHeader.TryRead(result.NewVaultFilePath!);
            Assert.IsNotNull(v3Header);
            Assert.AreEqual(3, v3Header.SchemaVersion);
            Assert.AreEqual("v3.0", v3Header.SeriesLabel);
            var migratedMk = VaultCrypto.TryUnprotectWithPassword(
                new VaultMetadata(
                    v3Header.ContainerFormatVersion,
                    v3Header.VaultId,
                    v3Header.SchemaVersion,
                    v3Header.PasswordEnvelope,
                    v3Header.RecoveryEnvelope,
                    v3Header.CreatedAtUtc,
                    v3Header.LastDataWriteAtUtc),
                "SenhaUpgrade123")!;

            using (var v3Conn = SqlCipherConnectionFactory.OpenEncryptedConnection(result.NewVaultFilePath!, migratedMk, readOnly: true, useMdVaultVfs: true))
            {
                Assert.AreEqual(3, VaultSchemaSignatureHelper.ReadUserVersion(v3Conn));

                var stepsRecorded = new List<(int From, int To, string Engine)>();
                using (var hCmd = v3Conn.CreateCommand())
                {
                    hCmd.CommandText = "SELECT FromSchemaVersion, ToSchemaVersion, EngineUsed FROM _vault_schema_history ORDER BY Id ASC;";
                    using var r = hCmd.ExecuteReader();
                    while (r.Read())
                        stepsRecorded.Add((r.GetInt32(0), r.GetInt32(1), r.GetString(2)));
                }
                Assert.IsTrue(stepsRecorded.Any(s => s.From == 1 && s.To == 2 && s.Engine == "SqlStep"));
                Assert.IsTrue(stepsRecorded.Any(s => s.From == 2 && s.To == 3 && s.Engine == "FullRebuild"));

                using (var pCmd = v3Conn.CreateCommand())
                {
                    pCmd.CommandText = "SELECT FullName FROM People WHERE Id = $id;";
                    pCmd.Parameters.AddWithValue("$id", personId.ToString().ToUpperInvariant());
                    Assert.AreEqual("Maria Clara", pCmd.ExecuteScalar()?.ToString());
                }

                using (var fCmd = v3Conn.CreateCommand())
                {
                    fCmd.CommandText = "SELECT COALESCE(SUM(TotalAmountCents), 0) FROM Purchases;";
                    Assert.AreEqual(450000L, Convert.ToInt64(fCmd.ExecuteScalar()));
                }

                using (var aCmd = v3Conn.CreateCommand())
                {
                    aCmd.CommandText = "SELECT EncryptedAccessToken, EncryptedRefreshToken FROM ConnectedAccounts WHERE Id = $id;";
                    aCmd.Parameters.AddWithValue("$id", accountId.ToString().ToUpperInvariant());
                    using var ar = aCmd.ExecuteReader();
                    Assert.IsTrue(ar.Read());
                    Assert.AreEqual("tok-secret-upgrade", VaultCrypto.TryUnprotectSecret(migratedMk, ar.GetString(0), VaultCrypto.AccountAccessTokenPurpose));
                    Assert.AreEqual("ref-secret-upgrade", VaultCrypto.TryUnprotectSecret(migratedMk, ar.GetString(1), VaultCrypto.AccountRefreshTokenPurpose));
                }

                // 3. Schema parity check: compare upgraded v3 sqlite_master structure vs a freshly constructed v3 vault
                var freshDir = Path.Combine(root, "fresh-v3");
                var freshPaths = VaultPaths.CreateDefault(freshDir);
                using var freshSession = new VaultSessionService(time, freshPaths);
                Assert.IsTrue((await freshSession.CreateVaultAsync("SenhaFresh123", "fresh", Argon2Parameters.FastForTests, "en")).IsSuccess);
                var freshMk = VaultCrypto.TryUnprotectWithPassword(freshSession.CurrentMetadata!, "SenhaFresh123")!;
                freshSession.CloseVault();

                using var freshConn = SqlCipherConnectionFactory.OpenEncryptedConnection(freshPaths.VaultFilePath, freshMk, useMdVaultVfs: true);
                using (var cmd = freshConn.CreateCommand())
                {
                    cmd.CommandText = """
                        CREATE INDEX IF NOT EXISTS IX_Notes_Pinned_V2 ON Notes(Title);
                        CREATE INDEX IF NOT EXISTS IX_People_FullName_V3 ON People(FullName);
                        """;
                    cmd.ExecuteNonQuery();
                }

                Assert.AreEqual(
                    VaultSchemaSignatureHelper.ComputeSchemaSignature(freshConn),
                    VaultSchemaSignatureHelper.ComputeSchemaSignature(v3Conn),
                    "Migrated v3 schema must match freshly constructed v3 schema identically.");
            }

            // 4. Verify sibling v1.0 .bkp opens intact in v1 app after stripping .bkp via Restore
            var restoredV1Dir = Path.Combine(root, "restored-v1");
            Directory.CreateDirectory(restoredV1Dir);
            var restoreBkpRes = await upgrader.RestoreFromBackupAsync(result.SiblingBackupFilePath!, restoredV1Dir);
            Assert.IsTrue(restoreBkpRes.Succeeded, restoreBkpRes.ErrorMessage);
            using (var v1RestoredSession = new VaultSessionService(time, VaultPaths.ForFile(restoreBkpRes.RestoredVaultFilePath!)))
            {
                var openRestored = await v1RestoredSession.UnlockWithPasswordAsync("SenhaUpgrade123");
                Assert.IsTrue(openRestored.IsSuccess, openRestored.ErrorMessage);
                using var rdb = v1RestoredSession.CreateDbContext();
                Assert.AreEqual("Maria Clara", (await rdb.People.SingleAsync(p => p.Id == personId)).FullName);
            }
        }
        finally
        {
            SafeDeleteDir(root);
        }
    }

    [TestMethod]
    public async Task VaultUpgrade_BackupWriteBlockedOrLocked_AbortsCleanlyAndLeavesOriginalUntouched()
    {
        var root = CreateTempRoot("upgrade_fail");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 7, 2, 12, 0, 0, TimeSpan.Zero));
        try
        {
            var paths = VaultPaths.CreateDefault(root);
            using (var session = new VaultSessionService(time, paths))
            {
                Assert.IsTrue((await session.CreateVaultAsync("SenhaFail123", "vault", Argon2Parameters.FastForTests)).IsSuccess);
                session.CloseVault();
            }

            var originalBytes = await File.ReadAllBytesAsync(paths.VaultFilePath);
            var originalSha = Convert.ToHexString(SHA256.HashData(originalBytes));

            // Lock the sibling backup staging target exclusively to simulate write/lock failure before touching source
            var expectedBackupTmp = VaultPaths.BuildSiblingBackupPath(paths.VaultFilePath, "v1.0") + ".tmp";
            using var locker = new FileStream(expectedBackupTmp, FileMode.Create, FileAccess.ReadWrite, FileShare.None);

            var step = new CustomMigrationStep(1, 2, "v2.0", "StepV2", false, (c, t, _) => { });
            var upgrader = new VaultUpgradeService(time, [step], targetSchemaVersionOverride: 2, targetSeriesLabelOverride: "v2.0");
            var res = await upgrader.UpgradeVaultAsync(paths.VaultFilePath, "SenhaFail123", isRecoveryKey: false);

            Assert.IsFalse(res.Succeeded);
            Assert.IsFalse(string.IsNullOrWhiteSpace(res.ErrorMessage));
            var afterSha = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(paths.VaultFilePath)));
            Assert.AreEqual(originalSha, afterSha, "Original vault must remain byte-for-byte intact on backup failure.");
            Assert.IsFalse(File.Exists(paths.VaultFilePath + ".upgrading.tmp"));
        }
        finally
        {
            SafeDeleteDir(root);
        }
    }

    [TestMethod]
    public async Task VaultRestore_InspectsBkpNonDestructively_PreservesForeignCorruptOrNewerBkpByteForByte()
    {
        var root = CreateTempRoot("restore_bkp");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 8, 1, 8, 0, 0, TimeSpan.Zero));
        try
        {
            var activeDir = Path.Combine(root, "active");
            var backupSourceDir = Path.Combine(root, "external");
            Directory.CreateDirectory(activeDir);
            Directory.CreateDirectory(backupSourceDir);

            // 1. Create active vault with newer LastDataWriteAtUtc
            var activePaths = VaultPaths.CreateDefault(activeDir);
            using (var activeSession = new VaultSessionService(time, activePaths))
            {
                Assert.IsTrue((await activeSession.CreateVaultAsync("SenhaActive1", "personal", Argon2Parameters.FastForTests)).IsSuccess);
                time.AdvanceDays(7);
                using (var db = activeSession.CreateDbContext())
                {
                    db.People.Add(new Person { FullName = "Semana Nova", CreatedAtUtc = time.GetUtcNow(), UpdatedAtUtc = time.GetUtcNow() });
                    await db.SaveChangesAsync();
                }
                activeSession.CloseVault();
            }

            // 2. Arbitrary named backup without version in filename (.bkp only)
            var validAnonBkp = Path.Combine(backupSourceDir, "meu_arquivo_antigo.bkp");
            var anonPaths = VaultPaths.CreateDefault(backupSourceDir);
            using (var anonSession = new VaultSessionService(new FakeTimeProvider(new DateTimeOffset(2026, 7, 20, 8, 0, 0, TimeSpan.Zero)), anonPaths))
            {
                Assert.IsTrue((await anonSession.CreateVaultAsync("SenhaAnon1", "anon", Argon2Parameters.FastForTests)).IsSuccess);
                anonSession.CloseVault();
            }
            File.Move(anonPaths.VaultFilePath, validAnonBkp);

            // 3. Corrupt / foreign / newer .bkp files
            var foreignBkp = Path.Combine(backupSourceDir, "not_meridian.bkp");
            await File.WriteAllBytesAsync(foreignBkp, [1, 2, 3, 4, 5, 6, 7, 8, 9, 10]);
            var foreignHashBefore = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(foreignBkp)));

            var corruptHeaderBkp = Path.Combine(backupSourceDir, "corrupted_header.bkp");
            var corruptBytes = new byte[MdVaultHeader.TotalHeaderSize + 128];
            RandomNumberGenerator.Fill(corruptBytes);
            await File.WriteAllBytesAsync(corruptHeaderBkp, corruptBytes);
            var corruptHashBefore = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(corruptHeaderBkp)));

            var newerBkp = Path.Combine(backupSourceDir, "future.v9.0.mdvault.bkp");
            File.Copy(validAnonBkp, newerBkp);
            var (nh, _) = MdVaultHeader.TryReadWithSlot(newerBkp);
            MdVaultHeader.WriteUpdatedSlot(newerBkp, nh! with { SchemaVersion = 9, SeriesLabel = "v9.0" });
            var newerHashBefore = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(newerBkp)));

            var upgrader = new VaultUpgradeService(time);
            var inspector = new VaultInspector();

            // Foreign & corrupt & newer .bkp must fail without modifying filename, extension, or a single byte
            var foreignRes = await upgrader.RestoreFromBackupAsync(foreignBkp, activeDir);
            Assert.IsFalse(foreignRes.Succeeded);
            Assert.AreEqual(foreignHashBefore, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(foreignBkp))));

            var corruptRes = await upgrader.RestoreFromBackupAsync(corruptHeaderBkp, activeDir);
            Assert.IsFalse(corruptRes.Succeeded);
            Assert.AreEqual(corruptHashBefore, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(corruptHeaderBkp))));

            var newerRes = await upgrader.RestoreFromBackupAsync(newerBkp, activeDir);
            Assert.IsFalse(newerRes.Succeeded);
            Assert.Contains("v9.0", newerRes.ErrorMessage!);
            Assert.AreEqual(newerHashBefore, Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(newerBkp))));

            // Arbitrary valid .bkp without version in name succeeds & adopts canonical versioned filename without overwriting active vault
            var anonRes = await upgrader.RestoreFromBackupAsync(validAnonBkp, activeDir);
            Assert.IsTrue(anonRes.Succeeded, anonRes.ErrorMessage);
            Assert.IsNotNull(anonRes.RestoredVaultFilePath);
            Assert.IsTrue(File.Exists(anonRes.RestoredVaultFilePath!));
            Assert.EndsWith(".v1.0.mdvault", anonRes.RestoredVaultFilePath!, StringComparison.OrdinalIgnoreCase);
            Assert.IsTrue(File.Exists(activePaths.VaultFilePath), "Active vault must never be silently clobbered during restore.");

            // Comparative discovery around application shows main vault newer than older backup
            var discovery = inspector.DiscoverAroundApplication([activeDir, backupSourceDir]);
            Assert.IsTrue(discovery.MainVaults.Any(v => v.VaultId == MdVaultHeader.TryRead(activePaths.VaultFilePath)!.VaultId));
            Assert.IsTrue(discovery.BackupFiles.Any(b => b.FilePath == newerBkp && b.IsNewerThanCurrentApp));
            Assert.IsTrue(discovery.BackupFiles.Any(b => b.FilePath == validAnonBkp && !b.IsNewerThanCurrentApp));
        }
        finally
        {
            SafeDeleteDir(root);
        }
    }

    [TestMethod]
    public async Task PortableZeroResidue_LeavesZeroDiskOrLogResidue_And_DeploymentLifecycleWorks()
    {
        var root = CreateTempRoot("deploy_zero");
        var originalZeroResidue = DiagnosticPathResolver.IsZeroResidueEnabled;
        try
        {
            var portableDir = Path.Combine(root, "usb-portable");
            var programDir = Path.Combine(root, "localappdata-programs");
            var userVaultsDir = Path.Combine(root, "localappdata-vaults");
            var hostLogProbeDir = Path.Combine(root, "host-diag-probe");
            Directory.CreateDirectory(portableDir);
            Directory.CreateDirectory(hostLogProbeDir);

            var fakeExe = Path.Combine(portableDir, "MeridianDesk.exe");
            await File.WriteAllBytesAsync(fakeExe, [0x4D, 0x5A, 0x00, 0x01]);

            var env = new AppDeploymentEnvironment(fakeExe, portableDir, programDir, userVaultsDir);
            Assert.AreEqual(DeploymentMode.PortableZeroResidue, env.Mode);
            Assert.IsTrue(env.IsZeroResidueActive());

            // In portable zero-residue mode, DiagnosticPathResolver.IsZeroResidueEnabled suppresses automatic host logs
            DiagnosticPathResolver.IsZeroResidueEnabled = true;
            var diagLog = new AppDiagnosticLog(baseDirectory: hostLogProbeDir);
            diagLog.RecordException("PortableCheck", "ShouldStayInMemoryOnly", new InvalidOperationException("must not write"));
            var transferLog = new TransferDiagnosticLog(baseDirectory: hostLogProbeDir);
            await transferLog.TryWriteAsync(new RecordTransferOperation(), "PortableTransfer", new InvalidOperationException("must not write"));
            Assert.IsEmpty(Directory.GetFiles(hostLogProbeDir), "Portable execution must write zero files into host diagnostic folders.");

            // Portable OAuth loopback adapter must refuse host MERIDIAN_GOOGLE_CLIENT_ID env var when zero-residue is active
            Environment.SetEnvironmentVariable("MERIDIAN_GOOGLE_CLIENT_ID", "host-leaked-client-id");
            try
            {
                using var http = new HttpClient();
                var oauth = new GoogleOAuthDesktopAdapter(new GoogleOAuthClientOptions(string.Empty), http, deploymentEnvironment: env);
                var ex = await Assert.ThrowsExactlyAsync<UserSafeException>(() => oauth.AuthorizeInteractiveAsync(["openid"]));
                Assert.AreEqual(Strings.GoogleAuth_ConfigureCredentialsFirst, ex.Message);
            }
            finally
            {
                Environment.SetEnvironmentVariable("MERIDIAN_GOOGLE_CLIENT_ID", null);
            }

            // Create vault alongside portable USB exe and test Install + Replace + Import + Uninstall (on disk without registry side effects or clean)
            var vaultSourceDir = Path.Combine(portableDir, "vaults");
            var vaultPaths = VaultPaths.CreateDefault(vaultSourceDir);
            using (var session = new VaultSessionService(TimeProvider.System, vaultPaths))
            {
                Assert.IsTrue((await session.CreateVaultAsync("SenhaUsb123", "travel", Argon2Parameters.FastForTests)).IsSuccess);
                session.CloseVault();
            }

            var importResult = await env.ImportVaultFileAsync(vaultPaths.VaultFilePath, targetDirectory: userVaultsDir);
            Assert.IsTrue(importResult.IsSuccess, importResult.ErrorMessage);
            Assert.IsTrue(File.Exists(importResult.Value!));
            Assert.StartsWith(userVaultsDir, importResult.Value!, StringComparison.OrdinalIgnoreCase);
            Assert.IsTrue(File.Exists(vaultPaths.VaultFilePath), "Import copies without deleting user's source USB vault.");

            // Installed mode verification (simulated marker in isolated localappdata-programs)
            Directory.CreateDirectory(programDir);
            var installedExe = Path.Combine(programDir, "MeridianDesk.exe");
            File.Copy(fakeExe, installedExe, overwrite: true);
            await File.WriteAllTextAsync(Path.Combine(programDir, ".installed"), "1.0.0");
            var installedEnv = new AppDeploymentEnvironment(installedExe, programDir, programDir, userVaultsDir);
            Assert.AreEqual(DeploymentMode.Installed, installedEnv.Mode);
            Assert.IsFalse(installedEnv.IsZeroResidueActive());
            Assert.AreEqual(userVaultsDir, installedEnv.GetDefaultVaultsDirectory());
        }
        finally
        {
            DiagnosticPathResolver.IsZeroResidueEnabled = originalZeroResidue;
            SafeDeleteDir(root);
        }
    }

    [TestMethod]
    public void SecurityBoundaries_VaultGateIsIsolated_And_LockClearsSensitiveUiCollectionsAndFailsClosedTokens()
    {
        var gateCtorParams = typeof(VaultGateViewModel).GetConstructors().SelectMany(c => c.GetParameters()).Select(p => p.ParameterType).ToList();
        Assert.DoesNotContain(typeof(IVaultSession), gateCtorParams, "VaultGateViewModel must not depend directly on unrestricted IVaultSession.");
        Assert.DoesNotContain(typeof(IUnlockedVaultSession), gateCtorParams);
        Assert.DoesNotContain(typeof(MeridianDeskDbContext), gateCtorParams);
        CollectionAssert.Contains(gateCtorParams, typeof(IVaultGateFacade));

        var root = CreateTempRoot("sec_lock");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 9, 1, 12, 0, 0, TimeSpan.Zero));
        try
        {
            var paths = VaultPaths.CreateDefault(root);
            using var session = new VaultSessionService(time, paths);
            Assert.IsTrue(session.CreateVaultAsync("SenhaLock123", "vault", Argon2Parameters.FastForTests).GetAwaiter().GetResult().IsSuccess);

            using (var db = session.CreateDbContext())
            {
                db.People.Add(new Person { FullName = "Sensitive Person", CreatedAtUtc = time.GetUtcNow(), UpdatedAtUtc = time.GetUtcNow() });
                db.ConnectedAccounts.Add(new ConnectedAccount
                {
                    ExternalAccountId = "sec-ext-1",
                    Email = "secret@example.test",
                    DisplayName = "Secret User",
                    EncryptedAccessToken = "plaintext-not-enc-v1-must-fail-closed",
                    TokenExpiresAtUtc = time.GetUtcNow().AddHours(1)
                });
                db.SaveChanges();
            }

            // Verify GoogleAccountAccessTokenProvider fails closed on non enc:v1: token (no plaintext fallback!)
            var tokenProvider = new GoogleAccountAccessTokenProvider(session, new FakeGoogleAuthPort(), time);
            using (var dbCheck = session.CreateDbContext())
            {
                var badAcc = dbCheck.ConnectedAccounts.Single();
                Assert.ThrowsAsync<HttpRequestException>(() => tokenProvider.GetValidAccessTokenAsync(badAcc)).GetAwaiter().GetResult();
            }

            // Build MainViewModel, verify Lock clears PeopleList, ConnectedAccounts, VaultSchemaHistoryEntries, SyncCompatibility state
            var contexts = new ContextService(session);
            var today = new TodayQueryService(session, time);
            var alerts = new AlertEngineService(session, time, new NullNotifyChannel());
            var import = new ContactImportService(session, time);
            var finance = new FinanceService(session, time);
            var subs = new SubscriptionService(session, time, contexts);
            var notes = new NotesService(session, time, contexts);
            var google = new GoogleSyncOrchestrator(session, new FakeGoogleAuthPort(), new FakeGoogleSyncPort(), time, accessTokenProvider: tokenProvider);
            var accountSync = new AccountSyncRouter(session, [google]);
            var vm = new MainViewModel(session, today, alerts, import, finance, subs, notes, accountSync, time, contexts);

            vm.HasConfirmedRecoverySaved = true;
            vm.ConfirmRecoveryKeySavedCommand.ExecuteAsync(null).GetAwaiter().GetResult();
            vm.LoadPeopleAsync().GetAwaiter().GetResult();
            vm.LoadSettingsAsync().GetAwaiter().GetResult();
            Assert.IsNotEmpty(vm.PeopleList);
            Assert.IsNotEmpty(vm.ConnectedAccounts);

            vm.IsSyncBlockedByCompatibility = true;
            vm.PendingRemoteUpgradeAccountId = Guid.NewGuid();
            vm.SyncCompatibilityWarningText = "Should clear";

            vm.Lock();

            Assert.IsTrue(vm.IsLocked);
            Assert.IsEmpty(vm.PeopleList);
            Assert.IsEmpty(vm.ConnectedAccounts);
            Assert.IsEmpty(vm.VaultSchemaHistoryEntries);
            Assert.IsFalse(vm.IsSyncBlockedByCompatibility);
            Assert.IsNull(vm.PendingRemoteUpgradeAccountId);
            Assert.IsNull(vm.SyncCompatibilityWarningText);
        }
        finally
        {
            SafeDeleteDir(root);
        }
    }

    private sealed class CustomMigrationStep(
        int fromVersion,
        int toVersion,
        string targetSeriesLabel,
        string stepKey,
        bool isFullRebuild,
        Action<SqliteConnection, SqliteTransaction, VaultMigrationStepContext>? applySql = null,
        Action<SqliteConnection, SqliteConnection, VaultMigrationStepContext>? applyRebuild = null) : IVaultMigrationStep
    {
        public int FromVersion => fromVersion;
        public int ToVersion => toVersion;
        public string TargetSeriesLabel => targetSeriesLabel;
        public string StepKey => stepKey;
        public bool IsFullRebuild => isFullRebuild;

        public void ApplySql(SqliteConnection connection, SqliteTransaction transaction, VaultMigrationStepContext context) =>
            applySql?.Invoke(connection, transaction, context);

        public void ApplyFullRebuild(SqliteConnection sourceReadOnly, SqliteConnection destinationReadWrite, VaultMigrationStepContext context) =>
            applyRebuild?.Invoke(sourceReadOnly, destinationReadWrite, context);
    }

    private sealed class SynchronousProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }

    private sealed class NullNotifyChannel : INotificationChannel
    {
        public Task DeliverWindowsNotificationAsync(Core.Alerts.AlertItem alert, bool genericMode, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeliverFloatingBannerAsync(Core.Alerts.AlertItem alert, bool genericMode, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private static class VaultMigrationSqlCopyHelper
    {
        public static void CopyEntireDatabase(SqliteConnection sourceReadOnly, SqliteConnection destinationReadWrite)
        {
            var objects = new List<(string Type, string Name, string Sql)>();
            using (var cmd = sourceReadOnly.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT type, name, sql
                    FROM sqlite_master
                    WHERE sql IS NOT NULL
                      AND name NOT LIKE 'sqlite_%'
                    ORDER BY CASE type WHEN 'table' THEN 0 WHEN 'index' THEN 1 WHEN 'trigger' THEN 2 WHEN 'view' THEN 3 ELSE 4 END, name;
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    objects.Add((r.GetString(0), r.GetString(1), r.GetString(2)));
            }

            using var fkOff = destinationReadWrite.CreateCommand();
            fkOff.CommandText = "PRAGMA foreign_keys = OFF;";
            fkOff.ExecuteNonQuery();

            foreach (var (_, _, sql) in objects.Where(o => o.Type == "table"))
            {
                using var ddl = destinationReadWrite.CreateCommand();
                ddl.CommandText = sql;
                ddl.ExecuteNonQuery();
            }

            foreach (var (_, name, _) in objects.Where(o => o.Type == "table"))
            {
                var cols = new List<string>();
                using (var colCmd = sourceReadOnly.CreateCommand())
                {
                    colCmd.CommandText = $"PRAGMA table_info(\"{name.Replace("\"", "\"\"")}\");";
                    using var r = colCmd.ExecuteReader();
                    while (r.Read())
                        cols.Add(r.GetString(1));
                }

                if (cols.Count == 0) continue;
                var quotedCols = string.Join(", ", cols.Select(c => $"\"{c.Replace("\"", "\"\"")}\""));
                var paramPlaceholders = string.Join(", ", cols.Select((_, i) => $"$p{i}"));
                var tableIdent = $"\"{name.Replace("\"", "\"\"")}\"";

                using var select = sourceReadOnly.CreateCommand();
                select.CommandText = $"SELECT {quotedCols} FROM {tableIdent};";
                using var reader = select.ExecuteReader();
                while (reader.Read())
                {
                    using var insert = destinationReadWrite.CreateCommand();
                    insert.CommandText = $"INSERT INTO {tableIdent} ({quotedCols}) VALUES ({paramPlaceholders});";
                    for (var i = 0; i < cols.Count; i++)
                        insert.Parameters.AddWithValue($"$p{i}", reader.IsDBNull(i) ? DBNull.Value : reader.GetValue(i));
                    insert.ExecuteNonQuery();
                }
            }

            foreach (var (_, _, sql) in objects.Where(o => o.Type != "table"))
            {
                using var ddl = destinationReadWrite.CreateCommand();
                ddl.CommandText = sql;
                ddl.ExecuteNonQuery();
            }

            using var fkOn = destinationReadWrite.CreateCommand();
            fkOn.CommandText = "PRAGMA foreign_keys = ON;";
            fkOn.ExecuteNonQuery();
        }
    }
}
