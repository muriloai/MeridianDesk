using System.Security.Cryptography;
using MeridianDesk.App.ViewModels;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Tests;

[TestClass]
public sealed class VaultRecordComparisonTests
{
    [TestMethod]
    public async Task DifferentLineageComparisonAuthenticatesBothFilesAndCountsDifferencesWithoutWrites()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_vault_compare_{Guid.NewGuid():N}");
        var principalDirectory = Path.Combine(root, "principal");
        var sourceDirectory = Path.Combine(root, "source");
        Directory.CreateDirectory(principalDirectory);
        Directory.CreateDirectory(sourceDirectory);

        var principalPath = VaultPaths.BuildVersionedVaultFilePath(principalDirectory, "principal", VaultPaths.CurrentDefaultSeriesLabel);
        var sourcePath = VaultPaths.BuildVersionedVaultFilePath(sourceDirectory, "source", VaultPaths.CurrentDefaultSeriesLabel);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 16, 0, 0, TimeSpan.Zero));
        const string principalPassword = "PrincipalPass123";
        const string sourcePassword = "SourcePass123";
        string sourceRecoveryKey;
        var sharedId = Guid.NewGuid();
        var changedId = Guid.NewGuid();
        var principalOnlyId = Guid.NewGuid();
        var principalPossibleDuplicateId = Guid.NewGuid();
        var sourceOnlyId = Guid.NewGuid();
        var sourcePossibleDuplicateId = Guid.NewGuid();
        var createdAt = time.GetUtcNow();

        try
        {
            using (var principal = new VaultSessionService(time, VaultPaths.ForFile(principalPath)))
            {
                Assert.IsTrue((await principal.CreateVaultAsync(principalPassword, "Principal", Argon2Parameters.FastForTests)).IsSuccess);
                using (var db = principal.CreateDbContext())
                {
                    db.People.AddRange(
                        Person(sharedId, "Shared contact", createdAt),
                        Person(changedId, "Principal version", createdAt),
                        Person(principalOnlyId, "Principal only", createdAt),
                        Person(principalPossibleDuplicateId, "Same semantic contact", createdAt));
                    await db.SaveChangesAsync();
                }
                principal.CloseVault();
            }

            using (var source = new VaultSessionService(time, VaultPaths.ForFile(sourcePath)))
            {
                var created = await source.CreateVaultAsync(sourcePassword, "Source", Argon2Parameters.FastForTests);
                Assert.IsTrue(created.IsSuccess, created.ErrorMessage);
                sourceRecoveryKey = created.Value!;
                using (var db = source.CreateDbContext())
                {
                    db.People.AddRange(
                        Person(sharedId, "Shared contact", createdAt),
                        Person(changedId, "Source version", createdAt),
                        Person(sourceOnlyId, "Source only", createdAt),
                        Person(sourcePossibleDuplicateId, "Same semantic contact", createdAt));
                    await db.SaveChangesAsync();
                }
                source.CloseVault();
            }

            var principalHeaderBefore = MdVaultHeader.TryRead(principalPath)!;
            var sourceHeaderBefore = MdVaultHeader.TryRead(sourcePath)!;
            var principalHashBefore = Sha256Hex(principalPath);
            var sourceHashBefore = Sha256Hex(sourcePath);
            var comparer = new VaultRecordComparisonService();

            var wrongCredential = await comparer.CompareAsync(
                principalPath,
                principalHeaderBefore.VaultId,
                principalPassword,
                principalUsesRecoveryKey: false,
                sourcePath,
                sourceHeaderBefore.VaultId,
                "WrongSourcePass123",
                sourceUsesRecoveryKey: false);
            Assert.IsFalse(wrongCredential.IsSuccess);
            Assert.IsFalse(File.Exists(principalPath + ".lock"));
            Assert.IsFalse(File.Exists(sourcePath + ".lock"));
            Assert.AreEqual(principalHashBefore, Sha256Hex(principalPath));
            Assert.AreEqual(sourceHashBefore, Sha256Hex(sourcePath));

            var compared = await comparer.CompareAsync(
                principalPath,
                principalHeaderBefore.VaultId,
                principalPassword,
                principalUsesRecoveryKey: false,
                sourcePath,
                sourceHeaderBefore.VaultId,
                sourceRecoveryKey,
                sourceUsesRecoveryKey: true);

            Assert.IsTrue(compared.IsSuccess, compared.ErrorMessage);
            Assert.IsNotNull(compared.Value);
            Assert.AreEqual(principalHeaderBefore.VaultId, compared.Value.PrincipalVaultId);
            Assert.AreEqual(sourceHeaderBefore.VaultId, compared.Value.SourceVaultId);
            Assert.AreNotEqual(compared.Value.PrincipalVaultId, compared.Value.SourceVaultId);
            Assert.AreEqual("Principal", compared.Value.PrincipalDisplayName);
            Assert.AreEqual(Path.GetFullPath(principalPath), compared.Value.PrincipalFilePath);
            Assert.AreEqual("Source", compared.Value.SourceDisplayName);
            Assert.AreEqual(Path.GetFullPath(sourcePath), compared.Value.SourceFilePath);

            var contacts = compared.Value.Groups.Single(group => group.Domain == VaultRecordComparisonDomain.Contacts);
            Assert.AreEqual(4, contacts.PrincipalRecordCount);
            Assert.AreEqual(4, contacts.SourceRecordCount);
            Assert.AreEqual(1, contacts.IdenticalRecords);
            Assert.AreEqual(1, contacts.ChangedRecords);
            Assert.AreEqual(2, contacts.PrincipalOnlyRecords);
            Assert.AreEqual(2, contacts.SourceOnlyRecords);
            Assert.AreEqual(1, contacts.PossibleDuplicateSourceRecords);

            var principalHeaderAfter = MdVaultHeader.TryRead(principalPath)!;
            var sourceHeaderAfter = MdVaultHeader.TryRead(sourcePath)!;
            Assert.AreEqual(principalHeaderBefore.SequenceNumber, principalHeaderAfter.SequenceNumber);
            Assert.AreEqual(sourceHeaderBefore.SequenceNumber, sourceHeaderAfter.SequenceNumber);
            Assert.AreEqual(principalHeaderBefore.LastDataWriteAtUtc, principalHeaderAfter.LastDataWriteAtUtc);
            Assert.AreEqual(sourceHeaderBefore.LastDataWriteAtUtc, sourceHeaderAfter.LastDataWriteAtUtc);
            Assert.AreEqual(principalHashBefore, Sha256Hex(principalPath));
            Assert.AreEqual(sourceHashBefore, Sha256Hex(sourcePath));
            Assert.IsFalse(File.Exists(principalPath + ".lock"));
            Assert.IsFalse(File.Exists(sourcePath + ".lock"));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public async Task CompareAsync_AbortsWhenPrincipalOrSourceVaultIdentityChanges()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_vault_compare_id_{Guid.NewGuid():N}");
        var principalDirectory = Path.Combine(root, "principal");
        var sourceDirectory = Path.Combine(root, "source");
        var swapDirectory = Path.Combine(root, "swap");
        Directory.CreateDirectory(principalDirectory);
        Directory.CreateDirectory(sourceDirectory);
        Directory.CreateDirectory(swapDirectory);

        var backupSourcePath = Path.Combine(swapDirectory, "source-original.mdvault");
        var backupPrincipalPath = Path.Combine(swapDirectory, "principal-original.mdvault");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero));
        const string sharedPassword = "SharedComparePassword123";

        try
        {
            Guid principalId;
            string principalPath;
            using (var principal = new VaultSessionService(time, VaultPaths.CreateDefault(principalDirectory)))
            {
                Assert.IsTrue((await principal.CreateVaultAsync(sharedPassword, "Principal", Argon2Parameters.FastForTests)).IsSuccess);
                principalId = principal.CurrentMetadata!.VaultId;
                principalPath = principal.Paths.VaultFilePath;
                principal.CloseVault();
            }

            Guid sourceId;
            string sourcePath;
            using (var source = new VaultSessionService(time, VaultPaths.CreateDefault(sourceDirectory)))
            {
                Assert.IsTrue((await source.CreateVaultAsync(sharedPassword, "Source", Argon2Parameters.FastForTests)).IsSuccess);
                sourceId = source.CurrentMetadata!.VaultId;
                sourcePath = source.Paths.VaultFilePath;
                source.CloseVault();
            }

            Guid replacementId;
            string replacementPath;
            using (var replacement = new VaultSessionService(time, VaultPaths.CreateDefault(swapDirectory)))
            {
                Assert.IsTrue((await replacement.CreateVaultAsync(sharedPassword, "Replacement", Argon2Parameters.FastForTests)).IsSuccess);
                replacementId = replacement.CurrentMetadata!.VaultId;
                replacementPath = replacement.Paths.VaultFilePath;
                replacement.CloseVault();
            }

            Assert.AreNotEqual(principalId, replacementId);
            Assert.AreNotEqual(sourceId, replacementId);

            File.Copy(principalPath, backupPrincipalPath);
            File.Copy(sourcePath, backupSourcePath);
            var comparer = new VaultRecordComparisonService();

            // Replace source with another vault using the same password.
            File.Copy(replacementPath, sourcePath, overwrite: true);
            var principalHash = Sha256Hex(principalPath);
            var swappedSourceHash = Sha256Hex(sourcePath);

            var sourceMismatch = await comparer.CompareAsync(
                principalPath,
                principalId,
                sharedPassword,
                principalUsesRecoveryKey: false,
                sourcePath,
                sourceId,
                sharedPassword,
                sourceUsesRecoveryKey: false);

            Assert.IsFalse(sourceMismatch.IsSuccess);
            Assert.AreEqual(Strings.Gate_CompareIdentityChanged, sourceMismatch.ErrorMessage);
            Assert.AreEqual(principalHash, Sha256Hex(principalPath));
            Assert.AreEqual(swappedSourceHash, Sha256Hex(sourcePath));
            Assert.IsFalse(File.Exists(principalPath + ".lock"));
            Assert.IsFalse(File.Exists(sourcePath + ".lock"));

            // Restore source and replace principal with another vault using the same password.
            File.Copy(backupSourcePath, sourcePath, overwrite: true);
            File.Copy(replacementPath, principalPath, overwrite: true);
            var swappedPrincipalHash = Sha256Hex(principalPath);
            var restoredSourceHash = Sha256Hex(sourcePath);

            var principalMismatch = await comparer.CompareAsync(
                principalPath,
                principalId,
                sharedPassword,
                principalUsesRecoveryKey: false,
                sourcePath,
                sourceId,
                sharedPassword,
                sourceUsesRecoveryKey: false);

            Assert.IsFalse(principalMismatch.IsSuccess);
            Assert.AreEqual(Strings.Gate_CompareIdentityChanged, principalMismatch.ErrorMessage);
            Assert.AreEqual(swappedPrincipalHash, Sha256Hex(principalPath));
            Assert.AreEqual(restoredSourceHash, Sha256Hex(sourcePath));
            Assert.IsFalse(File.Exists(principalPath + ".lock"));
            Assert.IsFalse(File.Exists(sourcePath + ".lock"));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public async Task GateViewModelComparisonDisplaysTargetsAndAbortsWhenDiscoveredVaultIsReplaced()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_vault_gate_compare_{Guid.NewGuid():N}");
        var dataDirectory = Path.Combine(root, "vaults");
        var backupDirectory = Path.Combine(dataDirectory, "backups");
        var stagingDirectory = Path.Combine(root, "staging");
        Directory.CreateDirectory(dataDirectory);
        Directory.CreateDirectory(backupDirectory);
        Directory.CreateDirectory(stagingDirectory);

        var backupSourcePath = Path.Combine(backupDirectory, "other-lineage.v1.0.000001.manual.mdvault.bkp");
        var originalPrincipalSnapshot = Path.Combine(stagingDirectory, "principal-orig.mdvault");
        var originalSourceSnapshot = Path.Combine(stagingDirectory, "source-orig.bkp");
        var sourceBuildDirectory = Path.Combine(stagingDirectory, "source-build");
        var replacementDirectory = Path.Combine(stagingDirectory, "replacement-build");
        Directory.CreateDirectory(sourceBuildDirectory);
        Directory.CreateDirectory(replacementDirectory);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 18, 0, 0, TimeSpan.Zero));
        const string sharedPassword = "GateSharedPassword123";

        try
        {
            Guid principalId;
            string principalPath;
            using (var principal = new VaultSessionService(time, VaultPaths.CreateDefault(dataDirectory)))
            {
                Assert.IsTrue((await principal.CreateVaultAsync(sharedPassword, "Cofre Principal", Argon2Parameters.FastForTests)).IsSuccess);
                principalId = principal.CurrentMetadata!.VaultId;
                principalPath = principal.Paths.VaultFilePath;
                using var db = principal.CreateDbContext();
                db.People.Add(Person(Guid.NewGuid(), "Principal Contact", time.GetUtcNow()));
                await db.SaveChangesAsync();
                principal.CloseVault();
            }

            Guid sourceId;
            using (var source = new VaultSessionService(time, VaultPaths.CreateDefault(sourceBuildDirectory)))
            {
                Assert.IsTrue((await source.CreateVaultAsync(sharedPassword, "Backup Origem", Argon2Parameters.FastForTests)).IsSuccess);
                sourceId = source.CurrentMetadata!.VaultId;
                using var db = source.CreateDbContext();
                db.People.Add(Person(Guid.NewGuid(), "Source Contact", time.GetUtcNow()));
                await db.SaveChangesAsync();
                source.CloseVault();
                File.Copy(source.Paths.VaultFilePath, backupSourcePath);
            }

            string replacementVaultPath;
            using (var replacement = new VaultSessionService(time, VaultPaths.CreateDefault(replacementDirectory)))
            {
                Assert.IsTrue((await replacement.CreateVaultAsync(sharedPassword, "Cofre Substituto", Argon2Parameters.FastForTests)).IsSuccess);
                replacementVaultPath = replacement.Paths.VaultFilePath;
                replacement.CloseVault();
            }

            File.Copy(principalPath, originalPrincipalSnapshot);
            File.Copy(backupSourcePath, originalSourceSnapshot);

            using var gateSession = new VaultSessionService(
                time,
                VaultPaths.CreateDefault(dataDirectory, backupDirectory, principalPath));
            var gate = new VaultGateViewModel(gateSession);
            gate.OpenRestoreBackupView();
            var selected = gate.SelectedBackupItem;
            Assert.IsNotNull(selected);
            gate.SelectedBackupItem = null;
            Assert.IsFalse(gate.CanRestoreSelectedBackup);
            Assert.IsFalse(gate.CanCompareSelectedBackup);
            gate.SelectedBackupItem = selected;
            Assert.IsTrue(gate.CanRestoreSelectedBackup);
            Assert.IsTrue(gate.CanCompareSelectedBackup);
            gate.OpenVaultRecordComparison();

            Assert.IsNotNull(gate.VaultRecordComparisonTargetsText);
            StringAssert.Contains(gate.VaultRecordComparisonTargetsText, "Cofre Principal");
            StringAssert.Contains(gate.VaultRecordComparisonTargetsText, principalId.ToString("N")[..8]);
            StringAssert.Contains(gate.VaultRecordComparisonTargetsText, "Backup Origem");
            StringAssert.Contains(gate.VaultRecordComparisonTargetsText, sourceId.ToString("N")[..8]);

            var principalHashBefore = Sha256Hex(principalPath);
            var sourceHashBefore = Sha256Hex(backupSourcePath);

            var succeeded = await gate.CompareSelectedBackupAsync(sharedPassword, false, sharedPassword, false);
            Assert.IsTrue(succeeded, gate.VaultRecordComparisonStatusMessage);
            Assert.IsNotNull(gate.LastVaultRecordComparison);
            Assert.AreEqual(principalId, gate.LastVaultRecordComparison.PrincipalVaultId);
            Assert.AreEqual(sourceId, gate.LastVaultRecordComparison.SourceVaultId);
            Assert.AreEqual("Cofre Principal", gate.LastVaultRecordComparison.PrincipalDisplayName);
            Assert.AreEqual("Backup Origem", gate.LastVaultRecordComparison.SourceDisplayName);
            Assert.AreEqual(principalHashBefore, Sha256Hex(principalPath));
            Assert.AreEqual(sourceHashBefore, Sha256Hex(backupSourcePath));

            // Swap the discovered source backup on disk without refreshing discovery.
            File.Copy(replacementVaultPath, backupSourcePath, overwrite: true);
            var sourceSwappedOk = await gate.CompareSelectedBackupAsync(sharedPassword, false, sharedPassword, false);
            Assert.IsFalse(sourceSwappedOk);
            Assert.IsNull(gate.LastVaultRecordComparison);
            Assert.IsNull(gate.VaultRecordComparisonSummary);
            Assert.AreEqual(Strings.Gate_CompareIdentityChanged, gate.VaultRecordComparisonStatusMessage);

            // Restore backup and swap the principal vault on disk without refreshing discovery.
            File.Copy(originalSourceSnapshot, backupSourcePath, overwrite: true);
            File.Copy(replacementVaultPath, principalPath, overwrite: true);
            var principalSwappedOk = await gate.CompareSelectedBackupAsync(sharedPassword, false, sharedPassword, false);
            Assert.IsFalse(principalSwappedOk);
            Assert.IsNull(gate.LastVaultRecordComparison);
            Assert.IsNull(gate.VaultRecordComparisonSummary);
            Assert.AreEqual(Strings.Gate_CompareIdentityChanged, gate.VaultRecordComparisonStatusMessage);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public async Task SameLineageBackupComparison_AuthenticatesAndCountsDifferencesWithoutWrites()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_vault_same_lineage_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 8, 10, 0, 0, TimeSpan.Zero));
        const string password = "SameLineagePass123";

        try
        {
            var principalPaths = VaultPaths.CreateDefault(root);
            string principalPath;
            string backupPath;
            Guid vaultId;
            using (var session = new VaultSessionService(time, principalPaths))
            {
                Assert.IsTrue((await session.CreateVaultAsync(password, "Cofre Pessoal", Argon2Parameters.FastForTests)).IsSuccess);
                principalPath = session.Paths.VaultFilePath;
                vaultId = session.CurrentMetadata!.VaultId;
                using (var db = session.CreateDbContext())
                {
                    db.People.Add(Person(Guid.NewGuid(), "Base Contact", time.GetUtcNow()));
                    await db.SaveChangesAsync();
                }

                var bkpRes = await session.CreateEncryptedBackupAsync(root);
                Assert.IsTrue(bkpRes.IsSuccess, bkpRes.ErrorMessage);
                backupPath = bkpRes.Value!;

                time.SetUtcNow(time.GetUtcNow().AddMinutes(5));
                using (var db = session.CreateDbContext())
                {
                    db.People.Add(Person(Guid.NewGuid(), "New Contact After Backup", time.GetUtcNow()));
                    await db.SaveChangesAsync();
                }
                session.CloseVault();
            }

            var principalHashBefore = Sha256Hex(principalPath);
            var backupHashBefore = Sha256Hex(backupPath);

            var service = new VaultRecordComparisonService();
            var result = await service.CompareAsync(
                principalPath, vaultId, password, false,
                backupPath, vaultId, password, false);

            Assert.IsTrue(result.IsSuccess, result.ErrorMessage);
            var contacts = result.Value!.Groups.Single(g => g.Domain == VaultRecordComparisonDomain.Contacts);
            Assert.AreEqual(2, contacts.PrincipalRecordCount);
            Assert.AreEqual(1, contacts.SourceRecordCount);
            Assert.AreEqual(1, contacts.IdenticalRecords);
            Assert.AreEqual(1, contacts.PrincipalOnlyRecords);
            Assert.AreEqual(0, contacts.SourceOnlyRecords);
            Assert.AreEqual(principalHashBefore, Sha256Hex(principalPath));
            Assert.AreEqual(backupHashBefore, Sha256Hex(backupPath));

            // Comparing the exact same physical file against itself must still be rejected.
            var sameFileResult = await service.CompareAsync(
                principalPath, vaultId, password, false,
                principalPath, vaultId, password, false);
            Assert.IsFalse(sameFileResult.IsSuccess);
            Assert.AreEqual(Strings.Gate_CompareSameFile, sameFileResult.ErrorMessage);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static string Sha256Hex(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static Person Person(Guid id, string name, DateTimeOffset createdAt) => new()
    {
        Id = id,
        FullName = name,
        CreatedAtUtc = createdAt,
        UpdatedAtUtc = createdAt
    };
}
