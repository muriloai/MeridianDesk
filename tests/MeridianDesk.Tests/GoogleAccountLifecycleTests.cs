using System.Security.Cryptography;
using System.Text;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Focus;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Subscriptions;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Focus;
using MeridianDesk.Infrastructure.Google;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Tests;

[TestClass]
public sealed class GoogleAccountLifecycleTests
{
    private sealed class MemoryAppDataDrive : IGooglePrivateVaultDrivePort
    {
        private readonly Dictionary<string, (GoogleAppDataFile Metadata, byte[] Content)> _files = new(StringComparer.Ordinal);
        private int _nextId;
        public int OperationCount { get; private set; }

        public Task<GoogleAppDataFile?> FindAsync(string accessToken, string name, CancellationToken cancellationToken = default)
        {
            OperationCount++;
            return Task.FromResult(_files.TryGetValue(name, out var file) ? file.Metadata : null);
        }

        public Task<byte[]> DownloadAsync(string accessToken, string fileId, CancellationToken cancellationToken = default)
        {
            OperationCount++;
            var file = _files.Values.Single(item => item.Metadata.Id == fileId);
            return Task.FromResult(file.Content.ToArray());
        }

        public Task<GoogleAppDataFile> UploadAsync(string accessToken, string name, string? existingFileId, byte[] content, CancellationToken cancellationToken = default)
        {
            OperationCount++;
            if (existingFileId is not null)
            {
                var oldName = _files.Single(pair => pair.Value.Metadata.Id == existingFileId).Key;
                _files.Remove(oldName);
            }
            var metadata = new GoogleAppDataFile(existingFileId ?? $"appdata-{++_nextId}", name,
                Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow);
            _files[name] = (metadata, content.ToArray());
            return Task.FromResult(metadata);
        }

        public byte[] ReadFile(string name) => _files[name].Content.ToArray();
    }

    private sealed class RejectingRemovalGuard : IFocusOwnerRemovalGuard
    {
        public Task<IFocusOwnerRemovalLease> QuiesceOwnerAsync(Guid ownerAccountId, CancellationToken cancellationToken = default) =>
            throw new IOException("Falha injetada no guard antes da transação.");

        public Task ClearOwnerFromDockStateAsync(MeridianDeskDbContext db, Guid ownerAccountId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("O guard rejeitado não abre transação.");
    }

    private sealed record TestVault(VaultSessionService Session, VaultPaths Paths);

    private static async Task<TestVault> CreateVaultAsync(string password)
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_lifecycle_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var session = new VaultSessionService(TimeProvider.System, paths);
        var created = await session.CreateVaultAsync(password, Argon2Parameters.FastForTests);
        Assert.IsTrue(created.IsSuccess, created.ErrorMessage);
        return new TestVault(session, paths);
    }

    private static async Task<ConnectedAccount> AddAccountAsync(
        IVaultSession session,
        string subject,
        string email,
        bool privateBackup = true,
        AccountStatus status = AccountStatus.Revoked,
        Guid? id = null)
    {
        var account = new ConnectedAccount
        {
            Id = id ?? Guid.NewGuid(),
            ExternalAccountId = subject,
            Email = email,
            DisplayName = email,
            Status = status,
            GrantedScopes = "drive.appdata",
            EnableMeridianDataBackup = privateBackup
        };
        using var db = session.CreateDbContext();
        db.ConnectedAccounts.Add(account);
        await db.SaveChangesAsync();
        return account;
    }

    private static SubscriptionItem AddSubscription(Guid? owner, string name) => new()
    {
        Id = Guid.NewGuid(),
        OwnerAccountId = owner,
        ServiceName = name,
        PaidBy = "Eu",
        IsPaidBySelf = true,
        InformativeAmountCents = 1299,
        NextRenewalDate = new DateOnly(2027, 1, 10),
        UpdatedAtUtc = DateTimeOffset.UtcNow
    };

    private static FocusDockService CreateFocus(IVaultSession session)
    {
        var focus = new FocusDockService(session, TimeProvider.System);
        focus.ActivateAsync().GetAwaiter().GetResult();
        return focus;
    }

    private static void Cleanup(TestVault vault, IDisposable? focus = null)
    {
        focus?.Dispose();
        vault.Session.Dispose();
        var root = Directory.GetParent(vault.Paths.DataDirectory)?.FullName;
        if (root is not null && Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    [TestMethod]
    public async Task OfflineRemovalDeletesOnlySelectedOwnerAndNeverTouchesGoogle()
    {
        var vault = await CreateVaultAsync("LifecycleA123");
        FocusDockService? focus = null;
        try
        {
            var removed = await AddAccountAsync(vault.Session, "sub-remove", "remove@example.test");
            var retained = await AddAccountAsync(vault.Session, "sub-retain", "retain@example.test");
            var removedTask = new TodoTask { Id = Guid.NewGuid(), OwnerAccountId = removed.Id, Title = "A task", SyncState = SyncState.Synced };
            var retainedTask = new TodoTask { Id = Guid.NewGuid(), OwnerAccountId = retained.Id, Title = "B task", SyncState = SyncState.Synced };
            var localTask = new TodoTask { Id = Guid.NewGuid(), OwnerAccountId = null, Title = "Local task", SyncState = SyncState.Synced };
            var removedSegment = new FocusTimeSegment { Id = Guid.NewGuid(), TaskId = removedTask.Id, OwnerAccountId = removed.Id, TaskTitle = removedTask.Title, ElapsedTicks = TimeSpan.FromMinutes(8).Ticks, SyncState = SyncState.Synced };
            var retainedSegment = new FocusTimeSegment { Id = Guid.NewGuid(), TaskId = retainedTask.Id, OwnerAccountId = retained.Id, TaskTitle = retainedTask.Title, ElapsedTicks = TimeSpan.FromMinutes(5).Ticks, SyncState = SyncState.Synced };
            var localSegment = new FocusTimeSegment { Id = Guid.NewGuid(), TaskId = localTask.Id, OwnerAccountId = null, TaskTitle = localTask.Title, ElapsedTicks = TimeSpan.FromMinutes(2).Ticks, SyncState = SyncState.Synced };
            var remoteDrive = new MemoryAppDataDrive();
            await remoteDrive.UploadAsync("token", "native-google-data.fake", null, Encoding.UTF8.GetBytes("preserve"));
            var remoteBytes = remoteDrive.ReadFile("native-google-data.fake");

            using (var db = vault.Session.CreateDbContext())
            {
                db.TodoTasks.AddRange(removedTask, retainedTask, localTask);
                db.FocusTimeEntries.AddRange(
                    new FocusTimeEntry { TaskId = removedTask.Id, TaskTitle = removedTask.Title, ElapsedTicks = removedSegment.ElapsedTicks },
                    new FocusTimeEntry { TaskId = retainedTask.Id, TaskTitle = retainedTask.Title, ElapsedTicks = retainedSegment.ElapsedTicks },
                    new FocusTimeEntry { TaskId = localTask.Id, TaskTitle = localTask.Title, ElapsedTicks = localSegment.ElapsedTicks });
                db.FocusTimeSegments.AddRange(removedSegment, retainedSegment, localSegment);
                db.Subscriptions.AddRange(AddSubscription(removed.Id, "Remove owner subscription"),
                    AddSubscription(retained.Id, "Retain owner subscription"), AddSubscription(null, "Local subscription"));
                db.FocusDockStates.Add(new FocusDockState
                {
                    QueueJson = System.Text.Json.JsonSerializer.Serialize(new[]
                    {
                        new FocusQueuePin(removedTask.Id, DateTimeOffset.UtcNow),
                        new FocusQueuePin(retainedTask.Id, DateTimeOffset.UtcNow),
                        new FocusQueuePin(localTask.Id, DateTimeOffset.UtcNow)
                    })
                });
                await db.SaveChangesAsync();
            }

            focus = CreateFocus(vault.Session);
            var removal = new GoogleAccountRemovalService(vault.Session, focus);
            var driveCallsBefore = remoteDrive.OperationCount;
            var result = await removal.RemoveLocallyAsync(removed.Id, discardPending: true);
            Assert.IsTrue(result.Removed, result.Message);
            Assert.AreEqual(driveCallsBefore, remoteDrive.OperationCount, "Local removal must not call Google or Drive.");
            CollectionAssert.AreEqual(remoteBytes, remoteDrive.ReadFile("native-google-data.fake"));

            using var after = vault.Session.CreateDbContext();
            Assert.IsFalse(await after.ConnectedAccounts.AnyAsync(account => account.Id == removed.Id));
            Assert.IsTrue(await after.ConnectedAccounts.AnyAsync(account => account.Id == retained.Id));
            Assert.IsTrue(await after.TodoTasks.AnyAsync(task => task.Id == retainedTask.Id));
            Assert.IsTrue(await after.TodoTasks.AnyAsync(task => task.Id == localTask.Id));
            Assert.IsFalse(await after.TodoTasks.AnyAsync(task => task.Id == removedTask.Id));
            Assert.IsTrue(await after.FocusTimeSegments.AnyAsync(segment => segment.Id == retainedSegment.Id));
            Assert.IsTrue(await after.FocusTimeSegments.AnyAsync(segment => segment.Id == localSegment.Id));
            Assert.IsFalse(await after.FocusTimeSegments.AnyAsync(segment => segment.Id == removedSegment.Id));
            Assert.IsTrue(await after.Subscriptions.AnyAsync(item => item.ServiceName == "Local subscription"));
            Assert.IsTrue(await after.Subscriptions.AnyAsync(item => item.ServiceName == "Retain owner subscription"));
            Assert.IsFalse(await after.Subscriptions.AnyAsync(item => item.ServiceName == "Remove owner subscription"));
            var dock = await after.FocusDockStates.SingleAsync();
            var pins = System.Text.Json.JsonSerializer.Deserialize<List<FocusQueuePin>>(dock.QueueJson)!;
            CollectionAssert.AreEquivalent(new[] { retainedTask.Id, localTask.Id }, pins.Select(pin => pin.TaskId).ToArray());
        }
        finally { Cleanup(vault, focus); }
    }

    [TestMethod]
    public async Task PrivateArchiveBaselineDoesNotWarnWhenBackupIsDisabledWithoutChanges()
    {
        var vault = await CreateVaultAsync("LifecycleA123");
        try
        {
            var account = await AddAccountAsync(vault.Session, "sub-baseline", "baseline@example.test", status: AccountStatus.Active);
            using (var db = vault.Session.CreateDbContext())
            {
                db.Subscriptions.Add(AddSubscription(account.Id, "Baseline subscription"));
                await db.SaveChangesAsync();
            }
            var drive = new MemoryAppDataDrive();
            var privateSync = new GooglePrivateVaultSyncService(drive, vault.Session, TimeProvider.System);
            using (var db = vault.Session.CreateDbContext())
            {
                var trackedAccount = await db.ConnectedAccounts.SingleAsync(item => item.Id == account.Id);
                var synced = await privateSync.SyncAsync(db, trackedAccount, "token", allowUpload: true);
                Assert.AreEqual(0, synced.PendingUpload);
            }
            using (var db = vault.Session.CreateDbContext())
            {
                (await db.ConnectedAccounts.SingleAsync(item => item.Id == account.Id)).EnableMeridianDataBackup = false;
                await db.SaveChangesAsync();
            }
            var focus = CreateFocus(vault.Session);
            try
            {
                var removal = new GoogleAccountRemovalService(vault.Session, focus, privateSync);
                var report = await removal.PreviewAsync(account.Id);
                Assert.IsNotNull(report);
                Assert.AreEqual(1, report.MeridianOnlyRecords);
                Assert.AreEqual(0, report.PendingPrivateRecords);
                Assert.AreEqual(0, report.PendingCount);
                Assert.IsTrue(report.FocusTimeSegments == 0);
            }
            finally { focus.Dispose(); }
        }
        finally { Cleanup(vault); }
    }

    [TestMethod]
    public async Task ChangedPrivateRecordRequiresDiscardAndRemainsIntactWhenRejected()
    {
        var vault = await CreateVaultAsync("LifecycleA123");
        try
        {
            var account = await AddAccountAsync(vault.Session, "sub-pending", "pending@example.test", status: AccountStatus.Active);
            using (var db = vault.Session.CreateDbContext())
            {
                db.Subscriptions.Add(AddSubscription(account.Id, "Before baseline"));
                await db.SaveChangesAsync();
            }
            var drive = new MemoryAppDataDrive();
            var privateSync = new GooglePrivateVaultSyncService(drive, vault.Session, TimeProvider.System);
            using (var db = vault.Session.CreateDbContext())
            {
                var trackedAccount = await db.ConnectedAccounts.SingleAsync(item => item.Id == account.Id);
                await privateSync.SyncAsync(db, trackedAccount, "token", allowUpload: true);
            }
            using (var db = vault.Session.CreateDbContext())
            {
                var subscription = await db.Subscriptions.SingleAsync(item => item.OwnerAccountId == account.Id);
                subscription.ServiceName = "Changed after backup";
                await db.SaveChangesAsync();
            }

            var driveCallsBefore = drive.OperationCount;
            var focus = CreateFocus(vault.Session);
            try
            {
                var removal = new GoogleAccountRemovalService(vault.Session, focus, privateSync);
                var report = await removal.PreviewAsync(account.Id);
                Assert.IsNotNull(report);
                Assert.IsTrue(report.PendingPrivateRecords > 0);
                Assert.IsTrue(report.PendingCount > 0);
                var result = await removal.RemoveLocallyAsync(account.Id, discardPending: false);
                Assert.IsFalse(result.Removed);
                Assert.IsTrue(result.NeedsDiscardConfirmation);
                Assert.AreEqual(driveCallsBefore, drive.OperationCount, "Removal preview and rejection must not upload or delete Drive data.");
                using var intact = vault.Session.CreateDbContext();
                Assert.IsTrue(await intact.ConnectedAccounts.AnyAsync(item => item.Id == account.Id));
                Assert.AreEqual("Changed after backup", (await intact.Subscriptions.SingleAsync(item => item.OwnerAccountId == account.Id)).ServiceName);
            }
            finally { focus.Dispose(); }
        }
        finally { Cleanup(vault); }
    }

    [TestMethod]
    public async Task GuardFailureBeforeRemovalKeepsAccountAndOwnedData()
    {
        var vault = await CreateVaultAsync("LifecycleA123");
        try
        {
            var account = await AddAccountAsync(vault.Session, "sub-guard", "guard@example.test", privateBackup: false);
            using (var db = vault.Session.CreateDbContext())
            {
                db.Subscriptions.Add(AddSubscription(account.Id, "Keep after guard failure"));
                await db.SaveChangesAsync();
            }
            var removal = new GoogleAccountRemovalService(vault.Session, new RejectingRemovalGuard());
            await Assert.ThrowsAsync<IOException>(() => removal.RemoveLocallyAsync(account.Id, discardPending: true));
            using var after = vault.Session.CreateDbContext();
            Assert.IsTrue(await after.ConnectedAccounts.AnyAsync(item => item.Id == account.Id));
            Assert.IsTrue(await after.Subscriptions.AnyAsync(item => item.OwnerAccountId == account.Id));
        }
        finally { Cleanup(vault); }
    }

    [TestMethod]
    public async Task PrivateArchiveUsesStableGoogleIdentityAcrossVaultsAndOnlyImportsItsOwnerRecords()
    {
        var sourceVault = await CreateVaultAsync("SourceVault123");
        var targetVault = await CreateVaultAsync("TargetVault456");
        try
        {
            var sourceAccount = await AddAccountAsync(sourceVault.Session, "stable-google-sub", "same@example.test", status: AccountStatus.Active);
            var unrelatedSourceAccount = await AddAccountAsync(sourceVault.Session, "other-sub", "other@example.test", status: AccountStatus.Active);
            using (var db = sourceVault.Session.CreateDbContext())
            {
                db.Subscriptions.AddRange(AddSubscription(sourceAccount.Id, "Owned by same Google account"),
                    AddSubscription(unrelatedSourceAccount.Id, "Must not export"), AddSubscription(null, "Local only"));
                db.FocusTimeSegments.Add(new FocusTimeSegment
                {
                    Id = Guid.NewGuid(), OwnerAccountId = sourceAccount.Id, TaskTitle = "Focus archive segment",
                    StartedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-12), EndedAtUtc = DateTimeOffset.UtcNow,
                    ElapsedTicks = TimeSpan.FromMinutes(12).Ticks, UpdatedAtUtc = DateTimeOffset.UtcNow,
                    SyncState = SyncState.Synced
                });
                await db.SaveChangesAsync();
            }

            var drive = new MemoryAppDataDrive();
            var sourceSync = new GooglePrivateVaultSyncService(drive, sourceVault.Session, TimeProvider.System);
            using (var db = sourceVault.Session.CreateDbContext())
            {
                var tracked = await db.ConnectedAccounts.SingleAsync(item => item.Id == sourceAccount.Id);
                await sourceSync.SyncAsync(db, tracked, "source-token", allowUpload: true);
            }

            var targetAccount = await AddAccountAsync(targetVault.Session, "stable-google-sub", "same@example.test", status: AccountStatus.Active);
            var targetOtherAccount = await AddAccountAsync(targetVault.Session, "target-other", "target-other@example.test", status: AccountStatus.Active);
            using (var db = targetVault.Session.CreateDbContext())
            {
                db.Subscriptions.AddRange(AddSubscription(targetOtherAccount.Id, "Keep target account data"),
                    AddSubscription(null, "Keep target local data"));
                await db.SaveChangesAsync();
            }
            var targetSync = new GooglePrivateVaultSyncService(drive, targetVault.Session, TimeProvider.System);
            using (var db = targetVault.Session.CreateDbContext())
            {
                var tracked = await db.ConnectedAccounts.SingleAsync(item => item.Id == targetAccount.Id);
                var result = await targetSync.SyncAsync(db, tracked, "target-token", allowUpload: false);
                Assert.IsFalse(result.HasConflicts);
            }

            using var imported = targetVault.Session.CreateDbContext();
            Assert.IsTrue(await imported.Subscriptions.AnyAsync(item => item.ServiceName == "Owned by same Google account" && item.OwnerAccountId == targetAccount.Id));
            Assert.IsFalse(await imported.Subscriptions.AnyAsync(item => item.ServiceName == "Must not export"));
            Assert.IsFalse(await imported.Subscriptions.AnyAsync(item => item.ServiceName == "Local only"));
            Assert.AreEqual(targetAccount.Id, (await imported.FocusTimeSegments.SingleAsync(segment => segment.TaskTitle == "Focus archive segment")).OwnerAccountId);
            Assert.IsTrue(await imported.Subscriptions.AnyAsync(item => item.ServiceName == "Keep target account data" && item.OwnerAccountId == targetOtherAccount.Id));
            Assert.IsTrue(await imported.Subscriptions.AnyAsync(item => item.ServiceName == "Keep target local data" && item.OwnerAccountId == null));
            Assert.AreEqual(0, (await targetSync.GetLocalPendingKeysAsync(imported, targetAccount.Id)).Count,
                "Owner IDs must be normalized before saving the remote baseline, or every imported record remains dirty forever.");
        }
        finally
        {
            Cleanup(sourceVault);
            Cleanup(targetVault);
        }
    }

    [TestMethod]
    public async Task PrivateImportDoesNotOverwriteRecordIdOwnedByAnotherAccount()
    {
        var sourceVault = await CreateVaultAsync("SourceVault123");
        var targetVault = await CreateVaultAsync("TargetVault456");
        try
        {
            var sourceAccount = await AddAccountAsync(sourceVault.Session, "collision-sub", "collision@example.test", status: AccountStatus.Active);
            var recordId = Guid.NewGuid();
            using (var db = sourceVault.Session.CreateDbContext())
            {
                db.Subscriptions.Add(new SubscriptionItem
                {
                    Id = recordId, OwnerAccountId = sourceAccount.Id, ServiceName = "Remote owner value",
                    InformativeAmountCents = 5000, NextRenewalDate = new DateOnly(2027, 2, 1), UpdatedAtUtc = DateTimeOffset.UtcNow
                });
                await db.SaveChangesAsync();
            }
            var drive = new MemoryAppDataDrive();
            var sourceSync = new GooglePrivateVaultSyncService(drive, sourceVault.Session, TimeProvider.System);
            using (var db = sourceVault.Session.CreateDbContext())
                await sourceSync.SyncAsync(db, await db.ConnectedAccounts.SingleAsync(item => item.Id == sourceAccount.Id), "source", allowUpload: true);

            var targetAccount = await AddAccountAsync(targetVault.Session, "collision-sub", "collision@example.test", status: AccountStatus.Active);
            var other = await AddAccountAsync(targetVault.Session, "collision-other", "other@example.test", status: AccountStatus.Active);
            using (var db = targetVault.Session.CreateDbContext())
            {
                db.Subscriptions.Add(new SubscriptionItem
                {
                    Id = recordId, OwnerAccountId = other.Id, ServiceName = "Protected other owner",
                    InformativeAmountCents = 9999, NextRenewalDate = new DateOnly(2027, 3, 1), UpdatedAtUtc = DateTimeOffset.UtcNow
                });
                await db.SaveChangesAsync();
            }
            var targetSync = new GooglePrivateVaultSyncService(drive, targetVault.Session, TimeProvider.System);
            using (var db = targetVault.Session.CreateDbContext())
            {
                var account = await db.ConnectedAccounts.SingleAsync(item => item.Id == targetAccount.Id);
                await Assert.ThrowsAsync<DbUpdateException>(() => targetSync.SyncAsync(db, account, "target", allowUpload: false));
            }
            using var intact = targetVault.Session.CreateDbContext();
            var protectedRecord = await intact.Subscriptions.SingleAsync(item => item.Id == recordId);
            Assert.AreEqual(other.Id, protectedRecord.OwnerAccountId);
            Assert.AreEqual("Protected other owner", protectedRecord.ServiceName);
            Assert.AreEqual(9999, protectedRecord.InformativeAmountCents);
        }
        finally
        {
            Cleanup(sourceVault);
            Cleanup(targetVault);
        }
    }

    [TestMethod]
    public void PrivateArchiveCipherRoundTripsAndRejectsTamperingAndWrongIdentity()
    {
        const string googleAccountId = "stable-google-subject";
        var key = GooglePrivateVaultCipher.CreateAccountKey();
        try
        {
            Assert.AreEqual(32, key.Length);
            var anotherKey = GooglePrivateVaultCipher.CreateAccountKey();
            try { CollectionAssert.AreNotEqual(key, anotherKey, "The archive key must be random, not derived from app configuration."); }
            finally { CryptographicOperations.ZeroMemory(anotherKey); }
            var original = Encoding.UTF8.GetBytes("cópia privada do Meridian");
            var encrypted = GooglePrivateVaultCipher.Encrypt(googleAccountId, key, original);
            var recovered = GooglePrivateVaultCipher.Decrypt(googleAccountId, key, encrypted);
            CollectionAssert.AreEqual(original, recovered);
            Assert.Throws<CryptographicException>(() => GooglePrivateVaultCipher.Decrypt("different-google-subject", key, encrypted));
            encrypted[^1] ^= 0x5a;
            Assert.Throws<CryptographicException>(() => GooglePrivateVaultCipher.Decrypt(googleAccountId, key, encrypted));

            var recovery = Encoding.UTF8.GetBytes(GooglePrivateVaultCipher.SerializeRecoveryMaterial(googleAccountId, key));
            CollectionAssert.AreEqual(key, GooglePrivateVaultCipher.DeserializeRecoveryMaterial(googleAccountId, recovery));
            Assert.Throws<CryptographicException>(() => GooglePrivateVaultCipher.DeserializeRecoveryMaterial("different-google-subject", recovery));
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
}
