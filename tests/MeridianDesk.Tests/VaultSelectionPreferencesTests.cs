using System.Reflection;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Vault;
using MeridianDesk.App.ViewModels;
using MeridianDesk.Infrastructure.Deployment;
using MeridianDesk.Infrastructure.Vault;

namespace MeridianDesk.Tests;

[TestClass]
public sealed class VaultSelectionPreferencesTests
{
    private static string CreateRoot() => Path.Combine(Path.GetTempPath(), $"md_vault_selection_{Guid.NewGuid():N}");

    private static AppDeploymentEnvironment CreatePortableEnvironment(string root)
    {
        var portableDirectory = Path.Combine(root, "portable");
        Directory.CreateDirectory(portableDirectory);
        return new AppDeploymentEnvironment(
            Path.Combine(portableDirectory, "MeridianDesk.exe"),
            portableDirectory,
            Path.Combine(root, "installed"),
            Path.Combine(root, "local-app-data", "MeridianDesk", "vaults"));
    }

    [TestMethod]
    public void RecentVaultsRememberLastSelectionAndForgetWithoutDeletingFiles()
    {
        var root = CreateRoot();
        try
        {
            var environment = CreatePortableEnvironment(root);
            var preferences = new JsonVaultSelectionPreferences(environment);
            var first = new VaultSelectionReference(Path.Combine(root, "first.mdvault"), Guid.NewGuid());
            var second = new VaultSelectionReference(Path.Combine(root, "second.mdvault"), Guid.NewGuid());
            File.WriteAllText(first.FilePath, "fixture");
            preferences.SetSelectedVault(first);
            preferences.SetSelectedVault(second);
            preferences.SetSelectedVault(first);

            var reopened = new JsonVaultSelectionPreferences(environment);
            CollectionAssert.AreEqual(new[] { first, second }, reopened.GetRecentVaults().ToArray());
            Assert.IsTrue(reopened.RemoveRecentVault(first));
            Assert.IsTrue(File.Exists(first.FilePath));
            Assert.AreEqual(second, preferences.GetSelectedVault());
            Assert.IsTrue(reopened.RemoveRecentVault(second));
            Assert.IsNull(preferences.GetSelectedVault());
            Assert.IsEmpty(preferences.GetRecentVaults());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void PreferencesPathFollowsPortableOrInstalledLocation()
    {
        var root = CreateRoot();
        Directory.CreateDirectory(root);
        try
        {
            var portable = CreatePortableEnvironment(root);
            Assert.AreEqual(DeploymentMode.Portable, portable.Mode);
            Assert.AreEqual(Path.Combine(root, "portable", "vault-selection.json"), portable.GetVaultSelectionPreferencesPath());

            var installedDirectory = Path.Combine(root, "installed-program");
            var installedVaultDirectory = Path.Combine(root, "local-app-data", "MeridianDesk", "vaults");
            Directory.CreateDirectory(installedDirectory);
            Directory.CreateDirectory(installedVaultDirectory);
            File.WriteAllText(Path.Combine(installedDirectory, ".installed"), "1.0.0");
            var installed = new AppDeploymentEnvironment(
                Path.Combine(installedDirectory, "MeridianDesk.exe"),
                installedDirectory,
                installedDirectory,
                installedVaultDirectory);
            Assert.AreEqual(DeploymentMode.Installed, installed.Mode);
            Assert.AreEqual(Path.Combine(root, "local-app-data", "MeridianDesk", "vault-selection.json"), installed.GetVaultSelectionPreferencesPath());
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void PinsAndSelectedVaultPersistPathAndExpectedIdentityAcrossStoreInstances()
    {
        var root = CreateRoot();
        Directory.CreateDirectory(root);
        try
        {
            var environment = CreatePortableEnvironment(root);
            var store = new JsonVaultSelectionPreferences(environment);
            var first = new VaultSelectionReference(Path.Combine(root, "first.mdvault"), Guid.NewGuid());
            var second = new VaultSelectionReference(Path.Combine(root, "second.mdvault"), Guid.NewGuid());
            var movedFirst = new VaultSelectionReference(Path.Combine(root, "moved", "first.mdvault"), first.ExpectedVaultId);

            store.PinVault(first);
            store.PinVault(second);
            store.SetSelectedVault(first);
            Assert.IsTrue(store.ReplacePinnedVault(first, movedFirst));

            var reopened = new JsonVaultSelectionPreferences(environment);
            Assert.AreEqual(movedFirst, reopened.GetSelectedVault());
            CollectionAssert.AreEquivalent(new[] { movedFirst, second }, reopened.GetPinnedVaults().ToArray());

            var reassociated = movedFirst with { ExpectedVaultId = Guid.NewGuid() };
            Assert.IsTrue(reopened.ReplacePinnedVault(movedFirst, reassociated));
            Assert.AreEqual(reassociated, reopened.GetSelectedVault());
            Assert.IsTrue(reopened.UnpinVault(second));
            CollectionAssert.AreEqual(new[] { reassociated }, reopened.GetPinnedVaults().ToArray());
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void PinDoesNotSilentlyReplaceAnIdentityAtTheSamePath()
    {
        var root = CreateRoot();
        Directory.CreateDirectory(root);
        try
        {
            var store = new JsonVaultSelectionPreferences(CreatePortableEnvironment(root));
            var path = Path.Combine(root, "vault.mdvault");
            store.PinVault(new VaultSelectionReference(path, Guid.NewGuid()));
            Assert.Throws<InvalidOperationException>(() => store.PinVault(new VaultSelectionReference(path, Guid.NewGuid())));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public async Task PinnedVaultOpenRequiresMatchingIdAndReassociationRequiresConfirmationForAnotherVault()
    {
        var root = CreateRoot();
        var firstDirectory = Path.Combine(root, "first");
        var secondDirectory = Path.Combine(root, "second");
        var gateDirectory = Path.Combine(root, "gate");
        Directory.CreateDirectory(firstDirectory);
        Directory.CreateDirectory(secondDirectory);
        Directory.CreateDirectory(gateDirectory);
        try
        {
            var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 14, 0, 0, TimeSpan.Zero));
            using var firstSession = new VaultSessionService(time, VaultPaths.CreateDefault(firstDirectory));
            Assert.IsTrue((await firstSession.CreateVaultAsync("SenhaPrimeiro123", "first", Argon2Parameters.FastForTests)).IsSuccess);
            var firstPath = firstSession.Paths.VaultFilePath;
            var firstId = firstSession.CurrentMetadata!.VaultId;
            firstSession.CloseVault();

            using var secondSession = new VaultSessionService(time, VaultPaths.CreateDefault(secondDirectory));
            Assert.IsTrue((await secondSession.CreateVaultAsync("SenhaSegundo123", "second", Argon2Parameters.FastForTests)).IsSuccess);
            var secondPath = secondSession.Paths.VaultFilePath;
            var secondId = secondSession.CurrentMetadata!.VaultId;
            secondSession.CloseVault();

            var preferences = new JsonVaultSelectionPreferences(CreatePortableEnvironment(root));
            preferences.PinVault(new VaultSelectionReference(firstPath, firstId));
            using var gateSession = new VaultSessionService(time, VaultPaths.CreateDefault(gateDirectory));
            var gate = new VaultGateViewModel(gateSession, vaultSelectionPreferences: preferences);

            var pinned = gate.PinnedVaults.Single();
            Assert.IsTrue(pinned.IsAvailable);
            gate.OpenPinnedVault(pinned);
            Assert.AreEqual(Path.GetFullPath(firstPath), gateSession.Paths.VaultFilePath);
            Assert.IsFalse(gateSession.IsVaultOpened, "Choosing a pin must still require authentication.");
            Assert.AreEqual(new VaultSelectionReference(Path.GetFullPath(firstPath), firstId), preferences.GetSelectedVault());

            var mismatch = gate.ReassociatePinnedVault(pinned, secondPath, confirmIdentityChange: false);
            Assert.AreEqual(PinnedVaultReassociationResult.NeedsIdentityConfirmation, mismatch);
            Assert.AreEqual(preferences.GetPinnedVaults().Single().ExpectedVaultId, firstId);

            var reassociated = gate.ReassociatePinnedVault(pinned, secondPath, confirmIdentityChange: true);
            Assert.AreEqual(PinnedVaultReassociationResult.Reassociated, reassociated);
            Assert.AreEqual(preferences.GetPinnedVaults().Single().ExpectedVaultId, secondId);
            Assert.AreEqual(Path.GetFullPath(secondPath), gateSession.Paths.VaultFilePath);
            Assert.IsFalse(gateSession.IsVaultOpened);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public async Task SavedSelectionIdentityChangeRequiresExplicitReassociationBeforeUnlock()
    {
        var root = CreateRoot();
        var vaultDirectory = Path.Combine(root, "vaults");
        Directory.CreateDirectory(vaultDirectory);
        var vaultPath = VaultPaths.BuildVersionedVaultFilePath(vaultDirectory, "slot", VaultPaths.CurrentDefaultSeriesLabel);
        var displacedPath = Path.Combine(vaultDirectory, "previous-slot.mdvault");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 15, 0, 0, TimeSpan.Zero));
        try
        {
            Guid originalId;
            using (var original = new VaultSessionService(time, VaultPaths.ForFile(vaultPath)))
            {
                Assert.IsTrue((await original.CreateVaultAsync("SenhaOriginal123", "slot", Argon2Parameters.FastForTests)).IsSuccess);
                originalId = original.CurrentMetadata!.VaultId;
                original.CloseVault();
            }
            File.Move(vaultPath, displacedPath);

            Guid replacementId;
            using (var replacement = new VaultSessionService(time, VaultPaths.ForFile(vaultPath)))
            {
                Assert.IsTrue((await replacement.CreateVaultAsync("SenhaSubstituta123", "slot", Argon2Parameters.FastForTests)).IsSuccess);
                replacementId = replacement.CurrentMetadata!.VaultId;
                replacement.CloseVault();
            }

            var preferences = new JsonVaultSelectionPreferences(CreatePortableEnvironment(root));
            var expected = new VaultSelectionReference(vaultPath, originalId);
            preferences.SetSelectedVault(expected);
            using var session = new VaultSessionService(time, VaultPaths.ForFile(vaultPath));
            var gate = new VaultGateViewModel(session, vaultSelectionPreferences: preferences);

            Assert.IsTrue(gate.HasSelectedVaultIdentityConflict);
            Assert.IsFalse((await gate.TryUnlockOrPrepareUpgradeAsync("SenhaSubstituta123")).IsSuccess);
            Assert.IsFalse(session.IsVaultOpened);
            Assert.AreEqual(expected, preferences.GetSelectedVault());

            Assert.IsFalse(gate.CanToggleCurrentPin);
            Assert.IsTrue(gate.ConfirmSelectedVaultIdentityChange());
            Assert.IsTrue(gate.CanToggleCurrentPin);
            gate.ToggleCurrentPin();
            Assert.IsTrue(gate.IsCurrentVaultPinned);
            Assert.IsFalse(gate.IsRestoreBackupViewOpen);
            Assert.IsEmpty(gate.DiscoveredBackups);
            gate.ToggleCurrentPin();
            Assert.IsFalse(gate.IsCurrentVaultPinned);
            Assert.IsEmpty(preferences.GetPinnedVaults());
            Assert.IsFalse(gate.HasSelectedVaultIdentityConflict);
            Assert.AreEqual(new VaultSelectionReference(Path.GetFullPath(vaultPath), replacementId), preferences.GetSelectedVault());
            Assert.IsTrue((await gate.TryUnlockOrPrepareUpgradeAsync("SenhaSubstituta123")).IsSuccess);
            Assert.AreEqual(replacementId, session.CurrentMetadata!.VaultId);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void StartupPreservesMissingSelectedVaultReferenceAndShowsRecoveryGuidance()
    {
        var root = CreateRoot();
        Directory.CreateDirectory(root);
        try
        {
            var environment = CreatePortableEnvironment(root);
            var preferences = new JsonVaultSelectionPreferences(environment);
            var missingVaultPath = Path.Combine(root, "moved", "Primary.v1.0.mdvault");
            var expectedId = Guid.NewGuid();
            preferences.SetSelectedVault(new VaultSelectionReference(missingVaultPath, expectedId));

            var resolver = typeof(MeridianDesk.App.App).GetMethod("ResolveStartupVaultPaths", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.IsNotNull(resolver);
            var startupPaths = (VaultPaths?)resolver.Invoke(null, [environment, preferences]);
            Assert.IsNotNull(startupPaths);
            Assert.AreEqual(Path.GetFullPath(missingVaultPath), startupPaths.VaultFilePath);

            using var session = new VaultSessionService(TimeProvider.System, startupPaths, environment);
            var gate = new VaultGateViewModel(session, environment, preferences);
            Assert.IsTrue(gate.HasSelectedVaultPathProblem);
            Assert.IsTrue(gate.HasSelectedVaultSelectionWarning);
            Assert.IsFalse(gate.CanConfirmSelectedVaultIdentityChange);
            StringAssert.Contains(gate.SelectedVaultSelectionWarningText!, expectedId.ToString("N")[..8]);

            var stillSelected = preferences.GetSelectedVault();
            Assert.IsNotNull(stillSelected);
            Assert.AreEqual(Path.GetFullPath(missingVaultPath), stillSelected.FilePath);
            Assert.AreEqual(expectedId, stillSelected.ExpectedVaultId);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public async Task BackupComparisonUsesSelectedPrincipalAndKeepsSubMinuteOrderingVisible()
    {
        var root = CreateRoot();
        var principalDirectory = Path.Combine(root, "principal");
        var otherDirectory = Path.Combine(root, "other");
        Directory.CreateDirectory(principalDirectory);
        Directory.CreateDirectory(otherDirectory);
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero));
        try
        {
            using var seedSession = new VaultSessionService(time, VaultPaths.CreateDefault(principalDirectory));
            Assert.IsTrue((await seedSession.CreateVaultAsync("SenhaPrincipal123", "principal", Argon2Parameters.FastForTests)).IsSuccess);
            var principalPath = seedSession.Paths.VaultFilePath;
            seedSession.CloseVault();

            var olderBackup = Path.Combine(principalDirectory, "older.bkp");
            File.Copy(principalPath, olderBackup);

            time.SetUtcNow(time.GetUtcNow().AddSeconds(20));
            using (var principalWriter = new VaultSessionService(time, VaultPaths.ForFile(principalPath)))
            {
                Assert.IsTrue((await principalWriter.UnlockWithPasswordAsync("SenhaPrincipal123")).IsSuccess);
                using var db = principalWriter.CreateDbContext();
                db.People.Add(new MeridianDesk.Core.People.Person
                {
                    FullName = "Principal atualizado",
                    CreatedAtUtc = time.GetUtcNow(),
                    UpdatedAtUtc = time.GetUtcNow()
                });
                await db.SaveChangesAsync();
                principalWriter.CloseVault();
            }

            var equalBackup = Path.Combine(principalDirectory, "equal.bkp");
            File.Copy(principalPath, equalBackup);

            var newerSource = Path.Combine(principalDirectory, "newer-source.mdvault");
            File.Copy(principalPath, newerSource);
            time.SetUtcNow(time.GetUtcNow().AddSeconds(20));
            using (var newerWriter = new VaultSessionService(time, VaultPaths.ForFile(newerSource)))
            {
                Assert.IsTrue((await newerWriter.UnlockWithPasswordAsync("SenhaPrincipal123")).IsSuccess);
                using var db = newerWriter.CreateDbContext();
                db.People.Add(new MeridianDesk.Core.People.Person
                {
                    FullName = "Cópia mais recente",
                    CreatedAtUtc = time.GetUtcNow(),
                    UpdatedAtUtc = time.GetUtcNow()
                });
                await db.SaveChangesAsync();
                newerWriter.CloseVault();
            }
            var newerBackup = Path.Combine(principalDirectory, "newer.bkp");
            File.Copy(newerSource, newerBackup);

            using var otherSession = new VaultSessionService(time, VaultPaths.CreateDefault(otherDirectory));
            Assert.IsTrue((await otherSession.CreateVaultAsync("SenhaOutro123", "other", Argon2Parameters.FastForTests)).IsSuccess);
            var otherPath = otherSession.Paths.VaultFilePath;
            otherSession.CloseVault();
            var differentLineageBackup = Path.Combine(otherDirectory, "different.bkp");
            File.Copy(otherPath, differentLineageBackup);

            var report = new VaultInspector().DiscoverAroundApplication([principalDirectory, otherDirectory], principalPath);
            Assert.AreEqual(VaultBackupComparisonKind.SameTimestamp, report.BackupFiles.Single(item => item.FilePath == equalBackup).ComparisonKind);
            Assert.AreEqual(VaultBackupComparisonKind.OlderThanPrincipal, report.BackupFiles.Single(item => item.FilePath == olderBackup).ComparisonKind);
            Assert.AreEqual(VaultBackupComparisonKind.NewerThanPrincipal, report.BackupFiles.Single(item => item.FilePath == newerBackup).ComparisonKind);
            Assert.IsTrue(report.BackupFiles.Single(item => item.FilePath == newerBackup).ComparisonSummary!.Contains(Strings.Restore_LagLessThanMinute, StringComparison.Ordinal));
            Assert.AreEqual(VaultBackupComparisonKind.DifferentLineage, report.BackupFiles.Single(item => item.FilePath == differentLineageBackup).ComparisonKind);

            var withoutPrincipal = new VaultInspector().DiscoverAroundApplication([principalDirectory, otherDirectory]);
            Assert.AreEqual(VaultBackupComparisonKind.NotCompared, withoutPrincipal.BackupFiles.Single(item => item.FilePath == newerBackup).ComparisonKind);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
