using System.Security.Cryptography;
using System.Text;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Focus;
using MeridianDesk.Core.Notes;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Settings;
using MeridianDesk.Core.Subscriptions;
using MeridianDesk.Core.Sync;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Accounts;
using MeridianDesk.Infrastructure.Focus;
using MeridianDesk.Infrastructure.Contexts;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Vault;
using MeridianDesk.Integrations.Google;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Tests;

[TestClass]
public sealed class GoogleAccountLifecycleTests
{
    internal sealed class MemoryAppDataDrive(Func<string, string>? partitionSelector = null) : IGooglePrivateVaultDrivePort
    {
        private readonly Dictionary<string, Dictionary<string, (GoogleAppDataFile Metadata, byte[] Content)>> _filesByPartition = new(StringComparer.Ordinal);
        private int _nextId;
        public int OperationCount { get; private set; }
        public int CommitUploadCount { get; private set; }
        public bool ThrowTimeoutAfterNextDataUploadCommit { get; set; }

        private Dictionary<string, (GoogleAppDataFile Metadata, byte[] Content)> Bucket(string accessToken)
        {
            var key = partitionSelector?.Invoke(accessToken) ?? "default";
            if (!_filesByPartition.TryGetValue(key, out var bucket))
            {
                bucket = new Dictionary<string, (GoogleAppDataFile Metadata, byte[] Content)>(StringComparer.Ordinal);
                _filesByPartition[key] = bucket;
            }
            return bucket;
        }

        public Task<GoogleAppDataFile?> FindAsync(string accessToken, string name, CancellationToken cancellationToken = default)
        {
            OperationCount++;
            var files = Bucket(accessToken);
            return Task.FromResult(files.TryGetValue(name, out var file) ? file.Metadata : null);
        }

        public Task<IReadOnlyList<GoogleAppDataFile>> FindAllAsync(string accessToken, string namePrefix, CancellationToken cancellationToken = default)
        {
            OperationCount++;
            var files = Bucket(accessToken);
            IReadOnlyList<GoogleAppDataFile> result = files.Values.Select(item => item.Metadata)
                .Where(file => file.Name.Contains(namePrefix, StringComparison.Ordinal)).ToList();
            return Task.FromResult(result);
        }

        public Task<byte[]> DownloadAsync(string accessToken, string fileId, CancellationToken cancellationToken = default)
        {
            OperationCount++;
            var file = Bucket(accessToken).Values.Single(item => item.Metadata.Id == fileId);
            return Task.FromResult(file.Content.ToArray());
        }

        public Task<GoogleAppDataFile> UploadAsync(string accessToken, string name, string? existingFileId, byte[] content, CancellationToken cancellationToken = default)
        {
            OperationCount++;
            var files = Bucket(accessToken);
            if (existingFileId is not null)
            {
                var oldName = files.Single(pair => pair.Value.Metadata.Id == existingFileId).Key;
                files.Remove(oldName);
            }
            var metadata = new GoogleAppDataFile(existingFileId ?? $"appdata-{++_nextId}", name,
                Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow);
            files[name] = (metadata, content.ToArray());
            if (name.StartsWith("meridian-private-vault-s1-", StringComparison.Ordinal) &&
                !name.EndsWith(".key.json", StringComparison.Ordinal))
            {
                CommitUploadCount++;
                if (ThrowTimeoutAfterNextDataUploadCommit)
                {
                    ThrowTimeoutAfterNextDataUploadCommit = false;
                    throw new TimeoutException("Simulated lost HTTP response after private vault commit upload.");
                }
            }
            return Task.FromResult(metadata);
        }

        public IReadOnlyList<string> ListNames(string accessToken = "default") =>
            (_filesByPartition.TryGetValue(partitionSelector?.Invoke(accessToken) ?? "default", out var bucket)
                ? bucket.Keys.Order(StringComparer.Ordinal).ToList()
                : []);

        public byte[] ReadFile(string name, string accessToken = "default") => Bucket(accessToken)[name].Content.ToArray();

        public Task DeleteAsync(string accessToken, string fileId, CancellationToken cancellationToken = default)
        {
            OperationCount++;
            var files = Bucket(accessToken);
            var match = files.FirstOrDefault(pair => pair.Value.Metadata.Id == fileId);
            if (!string.IsNullOrEmpty(match.Key))
                files.Remove(match.Key);
            return Task.CompletedTask;
        }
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

    private static async Task AddPrivateSnapshotAsync(
        MemoryAppDataDrive drive, string externalAccountId, byte[] key, string commitId, string[] parentCommitIds,
        Dictionary<string, string> records)
    {
        var createdAt = DateTimeOffset.UtcNow;
        var payload = Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(new
        {
            version = 2,
            googleAccountId = externalAccountId,
            commitId,
            parentCommitIds,
            operationId = commitId,
            createdAtUtc = createdAt,
            records,
            insertedKeys = Array.Empty<string>(),
            compactedCommitIds = Array.Empty<string>()
        }));
        var encrypted = GooglePrivateVaultCipher.Encrypt(externalAccountId, key, payload);
        var recovery = Encoding.UTF8.GetBytes(GooglePrivateVaultCipher.SerializeRecoveryMaterial(externalAccountId, key));
        try
        {
            await drive.UploadAsync("token", $"meridian-private-vault-s1-{commitId}", null, encrypted);
            await drive.UploadAsync("token", $"meridian-private-vault-s1-{commitId}.key.json", null, recovery);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
            CryptographicOperations.ZeroMemory(encrypted);
            CryptographicOperations.ZeroMemory(recovery);
        }
    }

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
        if (root is not null && Directory.Exists(root))
            Directory.Delete(root, recursive: true);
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
                var settings = await db.Settings.FirstAsync();
                settings.AllowLocalContext = false;
                settings.DefaultOwnerAccountId = removed.Id;
                await db.SaveChangesAsync();
            }

            var contexts = new ContextService(vault.Session);
            await contexts.InitializeAsync();
            await contexts.SetCurrentAsync(OwnerContext.ForAccount(removed.Id));
            focus = CreateFocus(vault.Session);
            var removal = new AccountRemovalService(vault.Session, focus);
            var driveCallsBefore = remoteDrive.OperationCount;
            var result = await removal.RemoveLocallyAsync(removed.Id, discardPending: true);
            Assert.IsTrue(result.Removed, result.Message);
            await contexts.InitializeAsync();
            Assert.AreEqual(OwnerContext.ForAccount(retained.Id), contexts.CurrentContext);
            Assert.AreEqual(driveCallsBefore, remoteDrive.OperationCount, "Local removal must not call Google or Drive.");
            CollectionAssert.AreEqual(remoteBytes, remoteDrive.ReadFile("native-google-data.fake"));

            using var after = vault.Session.CreateDbContext();
            Assert.IsFalse(await after.ConnectedAccounts.AnyAsync(account => account.Id == removed.Id));
            Assert.IsTrue(await after.ConnectedAccounts.AnyAsync(account => account.Id == retained.Id));
            Assert.AreEqual(retained.Id, (await after.Settings.SingleAsync()).DefaultOwnerAccountId);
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
    public async Task AccountRemovalRequiresUpdatedConfirmationWhenPendingDataChangesAfterPreview()
    {
        var vault = await CreateVaultAsync("LifecycleA123");
        FocusDockService? focus = null;
        try
        {
            var account = await AddAccountAsync(vault.Session, "sub-removal-review", "review@example.test");
            focus = CreateFocus(vault.Session);
            var removal = new AccountRemovalService(vault.Session, focus);
            var approvedReport = await removal.PreviewAsync(account.Id);
            Assert.IsNotNull(approvedReport);
            Assert.AreEqual(0, approvedReport.PendingCount);

            using (var db = vault.Session.CreateDbContext())
            {
                db.Subscriptions.Add(AddSubscription(account.Id, "Nova assinatura pendente"));
                await db.SaveChangesAsync();
            }

            var result = await removal.RemoveLocallyAsync(
                account.Id, discardPending: true, approvedReport: approvedReport);

            Assert.IsFalse(result.Removed);
            Assert.IsTrue(result.NeedsDiscardConfirmation);
            Assert.IsNotNull(result.Report);
            Assert.AreEqual(1, result.Report.PendingCount);
            using var after = vault.Session.CreateDbContext();
            Assert.IsTrue(await after.ConnectedAccounts.AnyAsync(item => item.Id == account.Id));
            Assert.IsTrue(await after.Subscriptions.AnyAsync(item => item.ServiceName == "Nova assinatura pendente"));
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
                var removal = new AccountRemovalService(vault.Session, focus, privateSync);
                var report = await removal.PreviewAsync(account.Id);
                Assert.IsNotNull(report);
                Assert.AreEqual(1, report.MeridianOnlyRecords);
                Assert.AreEqual(0, report.PendingPrivateRecords);
                Assert.AreEqual(0, report.PendingCount);
                Assert.AreEqual(0, report.FocusTimeSegments);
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
                var removal = new AccountRemovalService(vault.Session, focus, privateSync);
                var report = await removal.PreviewAsync(account.Id);
                Assert.IsNotNull(report);
                Assert.IsGreaterThan(0, report.PendingPrivateRecords);
                Assert.IsGreaterThan(0, report.PendingCount);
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
            var removal = new AccountRemovalService(vault.Session, new RejectingRemovalGuard());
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
                    Id = Guid.NewGuid(),
                    OwnerAccountId = sourceAccount.Id,
                    TaskTitle = "Focus archive segment",
                    StartedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-12),
                    EndedAtUtc = DateTimeOffset.UtcNow,
                    ElapsedTicks = TimeSpan.FromMinutes(12).Ticks,
                    UpdatedAtUtc = DateTimeOffset.UtcNow,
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
            Assert.IsEmpty(await targetSync.GetLocalPendingKeysAsync(imported, targetAccount.Id),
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
                    Id = recordId,
                    OwnerAccountId = sourceAccount.Id,
                    ServiceName = "Remote owner value",
                    InformativeAmountCents = 5000,
                    NextRenewalDate = new DateOnly(2027, 2, 1),
                    UpdatedAtUtc = DateTimeOffset.UtcNow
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
                    Id = recordId,
                    OwnerAccountId = other.Id,
                    ServiceName = "Protected other owner",
                    InformativeAmountCents = 9999,
                    NextRenewalDate = new DateOnly(2027, 3, 1),
                    UpdatedAtUtc = DateTimeOffset.UtcNow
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
    public async Task FocusArchiveRebindsGoogleTaskReferenceToTheReceivingVaultTaskId()
    {
        var sourceVault = await CreateVaultAsync("SourceVault123");
        var targetVault = await CreateVaultAsync("TargetVault456");
        try
        {
            var externalListId = "google-list-abc";
            var externalTaskId = "google-task-def";
            var segmentId = Guid.NewGuid();
            var sourceAccount = await AddAccountAsync(sourceVault.Session, "focus-subject", "focus@example.test", status: AccountStatus.Active);
            using (var db = sourceVault.Session.CreateDbContext())
            {
                var list = new TaskListSource { Id = Guid.NewGuid(), ConnectedAccountId = sourceAccount.Id, ExternalTaskListId = externalListId, Name = "Tasks" };
                db.TaskListSources.Add(list);
                var task = new TodoTask { Id = Guid.NewGuid(), OwnerAccountId = sourceAccount.Id, TaskListSourceId = list.Id, ExternalTaskId = externalTaskId, Title = "Portable task" };
                db.TodoTasks.Add(task);
                db.FocusTimeSegments.Add(new FocusTimeSegment
                {
                    Id = segmentId,
                    OwnerAccountId = sourceAccount.Id,
                    TaskId = task.Id,
                    TaskSourceAccountExternalId = sourceAccount.ExternalAccountId,
                    TaskListExternalId = externalListId,
                    TaskExternalId = externalTaskId,
                    TaskTitle = task.Title,
                    ElapsedTicks = TimeSpan.FromMinutes(5).Ticks,
                    StartedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5),
                    EndedAtUtc = DateTimeOffset.UtcNow,
                    UpdatedAtUtc = DateTimeOffset.UtcNow,
                    SyncState = SyncState.Synced
                });
                await db.SaveChangesAsync();
            }
            var drive = new MemoryAppDataDrive();
            var sourceSync = new GooglePrivateVaultSyncService(drive, sourceVault.Session, TimeProvider.System);
            using (var db = sourceVault.Session.CreateDbContext())
                await sourceSync.SyncAsync(db, await db.ConnectedAccounts.SingleAsync(item => item.Id == sourceAccount.Id), "source-token", allowUpload: true);

            var targetAccount = await AddAccountAsync(targetVault.Session, "focus-subject", "focus@example.test", status: AccountStatus.Active);
            var targetTaskId = Guid.NewGuid();
            using (var db = targetVault.Session.CreateDbContext())
            {
                var list = new TaskListSource { Id = Guid.NewGuid(), ConnectedAccountId = targetAccount.Id, ExternalTaskListId = externalListId, Name = "Tasks" };
                db.TaskListSources.Add(list);
                db.TodoTasks.Add(new TodoTask { Id = targetTaskId, OwnerAccountId = targetAccount.Id, TaskListSourceId = list.Id, ExternalTaskId = externalTaskId, Title = "Portable task" });
                await db.SaveChangesAsync();
            }
            var targetSync = new GooglePrivateVaultSyncService(drive, targetVault.Session, TimeProvider.System);
            using (var db = targetVault.Session.CreateDbContext())
                await targetSync.SyncAsync(db, await db.ConnectedAccounts.SingleAsync(item => item.Id == targetAccount.Id), "target-token", allowUpload: false);

            using var imported = targetVault.Session.CreateDbContext();
            var restored = await imported.FocusTimeSegments.SingleAsync(segment => segment.Id == segmentId);
            Assert.AreEqual(targetTaskId, restored.TaskId, "The archive must resolve the Google task identity to the receiving vault's local task ID.");
        }
        finally
        {
            Cleanup(sourceVault);
            Cleanup(targetVault);
        }
    }

    [TestMethod]
    public async Task PrivateArchiveRejectsConcurrentSnapshotHeadsWithoutImportingEitherBranch()
    {
        var vault = await CreateVaultAsync("LifecycleA123");
        var key = GooglePrivateVaultCipher.CreateAccountKey();
        try
        {
            var account = await AddAccountAsync(vault.Session, "branch-subject", "branch@example.test", status: AccountStatus.Active);
            var drive = new MemoryAppDataDrive();
            var recovery = Encoding.UTF8.GetBytes(GooglePrivateVaultCipher.SerializeRecoveryMaterial(account.ExternalAccountId, key));
            await drive.UploadAsync("token", "meridian-private-vault-key-v1.json", null, recovery);
            CryptographicOperations.ZeroMemory(recovery);
            var now = DateTimeOffset.UtcNow;
            var recordId = Guid.NewGuid();
            foreach (var commitId in new[] { "branch-a", "branch-b" })
            {
                var payload = Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(new
                {
                    version = 2,
                    googleAccountId = account.ExternalAccountId,
                    commitId,
                    parentCommitIds = Array.Empty<string>(),
                    operationId = commitId,
                    createdAtUtc = now,
                    records = new Dictionary<string, string>
                    {
                        [$"subscription/{recordId:D}"] = System.Text.Json.JsonSerializer.Serialize(new
                        {
                            id = recordId,
                            serviceName = commitId,
                            paidBy = "Eu",
                            isPaidBySelf = true,
                            informativeAmountCents = 1200,
                            nextRenewalDate = "2027-01-02",
                            periodUnit = 1,
                            periodInterval = 1,
                            leadDays = 7,
                            isActive = true,
                            updatedAtUtc = now
                        })
                    },
                    insertedKeys = Array.Empty<string>(),
                    compactedCommitIds = Array.Empty<string>()
                }));
                var encrypted = GooglePrivateVaultCipher.Encrypt(account.ExternalAccountId, key, payload);
                await drive.UploadAsync("token", $"meridian-private-vault-s1-{commitId}", null, encrypted);
                var snapshotKey = Encoding.UTF8.GetBytes(GooglePrivateVaultCipher.SerializeRecoveryMaterial(account.ExternalAccountId, key));
                await drive.UploadAsync("token", $"meridian-private-vault-s1-{commitId}.key.json", null, snapshotKey);
                CryptographicOperations.ZeroMemory(payload);
                CryptographicOperations.ZeroMemory(encrypted);
                CryptographicOperations.ZeroMemory(snapshotKey);
            }

            var service = new GooglePrivateVaultSyncService(drive, vault.Session, TimeProvider.System);
            using var db = vault.Session.CreateDbContext();
            var result = await service.SyncAsync(db, await db.ConnectedAccounts.SingleAsync(item => item.Id == account.Id), "token", allowUpload: true);
            Assert.IsTrue(result.HasConflicts);
            Assert.IsTrue(result.Conflicts.Contains($"subscription/{recordId:D}"));
            Assert.IsFalse(await db.Subscriptions.AnyAsync(item => item.OwnerAccountId == account.Id));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            Cleanup(vault);
        }
    }

    [TestMethod]
    public async Task RepeatingOldHeadChoicesAfterNewDivergenceDoesNotReplayOldCommitOrDropLocalRecords()
    {
        var vault = await CreateVaultAsync("LifecycleA123");
        var key = GooglePrivateVaultCipher.CreateAccountKey();
        try
        {
            var account = await AddAccountAsync(vault.Session, "retry-subject", "retry@example.test", status: AccountStatus.Active);
            var drive = new MemoryAppDataDrive();
            var recovery = Encoding.UTF8.GetBytes(GooglePrivateVaultCipher.SerializeRecoveryMaterial(account.ExternalAccountId, key));
            await drive.UploadAsync("token", "meridian-private-vault-key-v1.json", null, recovery);
            CryptographicOperations.ZeroMemory(recovery);
            var originalId = Guid.NewGuid();
            var originalHeads = new[] { "original-a", "original-b" };
            foreach (var headId in originalHeads)
            {
                var originalRecord = System.Text.Json.JsonSerializer.Serialize(new
                {
                    id = originalId,
                    serviceName = headId,
                    paidBy = "Eu",
                    isPaidBySelf = true,
                    informativeAmountCents = 1200,
                    nextRenewalDate = "2027-01-02",
                    periodUnit = 1,
                    periodInterval = 1,
                    leadDays = 7,
                    isActive = true,
                    updatedAtUtc = DateTimeOffset.UtcNow
                });
                await AddPrivateSnapshotAsync(drive, account.ExternalAccountId, key, headId, [],
                    new Dictionary<string, string> { [$"subscription/{originalId:D}"] = originalRecord });
            }

            var service = new GooglePrivateVaultSyncService(drive, vault.Session, TimeProvider.System);
            string originalRecordKey = $"subscription/{originalId:D}";
            string firstChoiceHead;
            using (var db = vault.Session.CreateDbContext())
            {
                var tracked = await db.ConnectedAccounts.SingleAsync(item => item.Id == account.Id);
                var preview = await service.GetMultiHeadConflictPreviewAsync(db, tracked, "token");
                var oldConflict = preview.Records.Single(record => record.Key == originalRecordKey);
                firstChoiceHead = oldConflict.Variants.First(variant => !variant.IsLocal).HeadCommitId;
                await service.ResolveMultiHeadConflictsAsync(db, tracked, "token",
                    new Dictionary<string, string> { [originalRecordKey] = firstChoiceHead });
                db.Subscriptions.Add(AddSubscription(account.Id, "Unrelated local record"));
                await db.SaveChangesAsync();
            }

            var laterId = Guid.NewGuid();
            var lateBranchRecords = new Dictionary<string, string>
            {
                [originalRecordKey] = System.Text.Json.JsonSerializer.Serialize(new
                {
                    id = originalId,
                    serviceName = firstChoiceHead,
                    paidBy = "Eu",
                    isPaidBySelf = true,
                    informativeAmountCents = 1200,
                    nextRenewalDate = "2027-01-02",
                    periodUnit = 1,
                    periodInterval = 1,
                    leadDays = 7,
                    isActive = true,
                    updatedAtUtc = DateTimeOffset.UtcNow
                }),
                [$"subscription/{laterId:D}"] = System.Text.Json.JsonSerializer.Serialize(new
                {
                    id = laterId,
                    serviceName = "Later remote record",
                    paidBy = "Eu",
                    isPaidBySelf = true,
                    informativeAmountCents = 2400,
                    nextRenewalDate = "2027-02-02",
                    periodUnit = 1,
                    periodInterval = 1,
                    leadDays = 7,
                    isActive = true,
                    updatedAtUtc = DateTimeOffset.UtcNow
                })
            };
            await AddPrivateSnapshotAsync(drive, account.ExternalAccountId, key, "late-branch", [firstChoiceHead], lateBranchRecords);

            using (var db = vault.Session.CreateDbContext())
            {
                var tracked = await db.ConnectedAccounts.SingleAsync(item => item.Id == account.Id);
                await Assert.ThrowsAsync<InvalidOperationException>(() => service.ResolveMultiHeadConflictsAsync(db, tracked, "token",
                    new Dictionary<string, string> { [originalRecordKey] = firstChoiceHead }));
                Assert.IsTrue(await db.Subscriptions.AnyAsync(item => item.OwnerAccountId == account.Id && item.ServiceName == "Unrelated local record"),
                    "A stale resolution retry must not replace unrelated local edits.");

                var preview = await service.GetMultiHeadConflictPreviewAsync(db, tracked, "token");
                var laterRecord = preview.Records.Single(record => record.Key == $"subscription/{laterId:D}");
                var laterHead = laterRecord.Variants.First(variant => !variant.IsLocal && variant.Exists).HeadCommitId;
                var currentSelections = preview.Records.ToDictionary(
                    record => record.Key,
                    record => record.Key == laterRecord.Key
                        ? laterHead
                        : record.Variants.First(variant => variant.IsLocal).HeadCommitId,
                    StringComparer.Ordinal);
                await service.ResolveMultiHeadConflictsAsync(db, tracked, "token", currentSelections);
                Assert.IsTrue(await db.Subscriptions.AnyAsync(item => item.OwnerAccountId == account.Id && item.ServiceName == "Unrelated local record"));
                Assert.IsTrue(await db.Subscriptions.AnyAsync(item => item.OwnerAccountId == account.Id && item.ServiceName == "Later remote record"));
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            Cleanup(vault);
        }
    }

    [TestMethod]
    public async Task DisabledPrivateDomainsStayRemoteAndImportAfterReenable()
    {
        var sourceVault = await CreateVaultAsync("SourceVault123");
        var targetVault = await CreateVaultAsync("TargetVault456");
        try
        {
            var source = await AddAccountAsync(sourceVault.Session, "domain-subject", "domain@example.test", status: AccountStatus.Active);
            using (var db = sourceVault.Session.CreateDbContext())
            {
                var group = new NoteGroup { Id = Guid.NewGuid(), OwnerAccountId = source.Id, Name = "Projects" };
                db.NoteGroups.Add(group);
                db.Notes.Add(new NoteItem { Id = Guid.NewGuid(), OwnerAccountId = source.Id, GroupId = group.Id, Title = "Private note", Body = "Keep on the archive" });
                db.FocusTimeSegments.Add(new FocusTimeSegment
                {
                    Id = Guid.NewGuid(),
                    OwnerAccountId = source.Id,
                    TaskTitle = "Focus segment",
                    StartedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-3),
                    EndedAtUtc = DateTimeOffset.UtcNow,
                    ElapsedTicks = TimeSpan.FromMinutes(3).Ticks,
                    UpdatedAtUtc = DateTimeOffset.UtcNow
                });
                db.PaymentAccounts.Add(new PaymentAccount { Id = Guid.NewGuid(), OwnerAccountId = source.Id, Name = "Personal card" });
                db.Subscriptions.Add(AddSubscription(source.Id, "Video service"));
                await db.SaveChangesAsync();
            }
            var drive = new MemoryAppDataDrive();
            var sourceSync = new GooglePrivateVaultSyncService(drive, sourceVault.Session, TimeProvider.System);
            using (var db = sourceVault.Session.CreateDbContext())
                await sourceSync.SyncAsync(db, await db.ConnectedAccounts.SingleAsync(item => item.Id == source.Id), "source", allowUpload: true);

            var target = await AddAccountAsync(targetVault.Session, "domain-subject", "domain@example.test", status: AccountStatus.Active);
            using (var db = targetVault.Session.CreateDbContext())
            {
                var targetAccount = await db.ConnectedAccounts.SingleAsync(item => item.Id == target.Id);
                targetAccount.EnableNotesBackup = false;
                targetAccount.EnableFocusTimeBackup = false;
                await db.SaveChangesAsync();
                var targetSync = new GooglePrivateVaultSyncService(drive, targetVault.Session, TimeProvider.System);
                await targetSync.SyncAsync(db, targetAccount, "target", allowUpload: true);
                Assert.IsTrue(await db.PaymentAccounts.AnyAsync(item => item.OwnerAccountId == target.Id));
                Assert.IsTrue(await db.Subscriptions.AnyAsync(item => item.OwnerAccountId == target.Id));
                Assert.IsFalse(await db.NoteGroups.AnyAsync(item => item.OwnerAccountId == target.Id));
                Assert.IsFalse(await db.FocusTimeSegments.AnyAsync(item => item.OwnerAccountId == target.Id));

                targetAccount.EnableNotesBackup = true;
                targetAccount.EnableFocusTimeBackup = true;
                await db.SaveChangesAsync();
                await targetSync.SyncAsync(db, targetAccount, "target", allowUpload: false);
                Assert.IsTrue(await db.NoteGroups.AnyAsync(item => item.OwnerAccountId == target.Id && item.Name == "Projects"));
                Assert.IsTrue(await db.Notes.AnyAsync(item => item.OwnerAccountId == target.Id && item.Title == "Private note"));
                Assert.IsTrue(await db.FocusTimeSegments.AnyAsync(item => item.OwnerAccountId == target.Id && item.TaskTitle == "Focus segment"));
            }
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
            Assert.HasCount(32, key);
            var anotherKey = GooglePrivateVaultCipher.CreateAccountKey();
            try
            { CollectionAssert.AreNotEqual(key, anotherKey, "The archive key must be random, not derived from app configuration."); }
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

    [TestMethod]
    public async Task PrivateVault_LostUploadResponseRecoversIdempotentlyWithoutFalseConflict()
    {
        var sourceVault = await CreateVaultAsync("LostRespSource123");
        var secondVault = await CreateVaultAsync("LostRespSecond456");
        try
        {
            var sourceAccount = await AddAccountAsync(sourceVault.Session, "lost-resp-subject", "lostresp@example.test", status: AccountStatus.Active);
            var group = new NoteGroup { Id = Guid.NewGuid(), OwnerAccountId = sourceAccount.Id, Name = "BackupSeguro" };
            var note = new NoteItem
            {
                Id = Guid.NewGuid(),
                OwnerAccountId = sourceAccount.Id,
                GroupId = group.Id,
                Title = "Nota com upload interrompido",
                Body = "Conteúdo intacto após perda de resposta."
            };
            using (var db = sourceVault.Session.CreateDbContext())
            {
                db.NoteGroups.Add(group);
                db.Notes.Add(note);
                await db.SaveChangesAsync();
            }

            var drive = new MemoryAppDataDrive { ThrowTimeoutAfterNextDataUploadCommit = true };
            var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.Zero));
            var service = new GooglePrivateVaultSyncService(drive, sourceVault.Session, time);

            using (var db = sourceVault.Session.CreateDbContext())
            {
                var tracked = await db.ConnectedAccounts.SingleAsync(item => item.Id == sourceAccount.Id);
                await Assert.ThrowsAsync<TimeoutException>(() => service.SyncAsync(db, tracked, "tok-1", allowUpload: true));
                var stateAfterLoss = await db.PrivateVaultSyncStates.SingleOrDefaultAsync(item => item.ConnectedAccountId == sourceAccount.Id);
                Assert.IsNull(stateAfterLoss?.RemoteFileId, "Local sync state must not pretend completion after a lost upload response.");
            }
            var uploadsAfterFirstAttempt = drive.CommitUploadCount;
            Assert.AreEqual(1, uploadsAfterFirstAttempt);

            using (var db = sourceVault.Session.CreateDbContext())
            {
                var tracked = await db.ConnectedAccounts.SingleAsync(item => item.Id == sourceAccount.Id);
                var retryResult = await service.SyncAsync(db, tracked, "tok-1", allowUpload: true);
                Assert.IsEmpty(retryResult.Conflicts);
                Assert.AreEqual(0, retryResult.PendingUpload);
                Assert.AreEqual(uploadsAfterFirstAttempt, drive.CommitUploadCount,
                    "Retry after a lost upload response must reconcile the already-committed deterministic snapshot without duplicate commit or false conflict.");
            }

            var targetAccount = await AddAccountAsync(secondVault.Session, "lost-resp-subject", "lostresp@example.test", status: AccountStatus.Active);
            var secondSync = new GooglePrivateVaultSyncService(drive, secondVault.Session, time);
            using (var targetDb = secondVault.Session.CreateDbContext())
            {
                var trackedTarget = await targetDb.ConnectedAccounts.SingleAsync(item => item.Id == targetAccount.Id);
                var pullResult = await secondSync.SyncAsync(targetDb, trackedTarget, "tok-2", allowUpload: false);
                Assert.IsEmpty(pullResult.Conflicts);
                Assert.IsTrue(await targetDb.Notes.AnyAsync(item => item.Id == note.Id && item.Title == "Nota com upload interrompido"));
            }
        }
        finally
        {
            Cleanup(sourceVault);
            Cleanup(secondVault);
        }
    }

    [TestMethod]
    public async Task PrivateVault_ConcurrentMultiHeadResolutionRetryRemainsIdempotentAfterLostResponse()
    {
        var vault = await CreateVaultAsync("MultiHeadRetry123");
        var key = GooglePrivateVaultCipher.CreateAccountKey();
        try
        {
            var account = await AddAccountAsync(vault.Session, "concurrent-heads-subject", "heads@example.test", status: AccountStatus.Active);
            var sharedId = Guid.NewGuid();
            var drive = new MemoryAppDataDrive();
            var branchARecords = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [$"subscription/{sharedId:D}"] = System.Text.Json.JsonSerializer.Serialize(new
                {
                    id = sharedId,
                    serviceName = "Plano Dispositivo A",
                    billingCycle = 1,
                    customDays = (int?)null,
                    informativeAmountCents = 4900L,
                    startDate = "2026-10-01",
                    nextRenewalDate = "2026-11-01",
                    status = 0,
                    notes = "Versão A",
                    notifyDaysBefore = 3,
                    notifyOffsetsCsv = (string?)null,
                    ownerAccountId = (Guid?)null,
                    updatedAtUtc = DateTimeOffset.UtcNow
                })
            };
            var branchBRecords = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [$"subscription/{sharedId:D}"] = System.Text.Json.JsonSerializer.Serialize(new
                {
                    id = sharedId,
                    serviceName = "Plano Dispositivo B",
                    billingCycle = 1,
                    customDays = (int?)null,
                    informativeAmountCents = 7900L,
                    startDate = "2026-10-01",
                    nextRenewalDate = "2026-11-01",
                    status = 0,
                    notes = "Versão B",
                    notifyDaysBefore = 3,
                    notifyOffsetsCsv = (string?)null,
                    ownerAccountId = (Guid?)null,
                    updatedAtUtc = DateTimeOffset.UtcNow.AddMinutes(5)
                })
            };
            await AddPrivateSnapshotAsync(drive, account.ExternalAccountId, key, "head-a", [], branchARecords);
            await AddPrivateSnapshotAsync(drive, account.ExternalAccountId, key, "head-b", [], branchBRecords);

            var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 2, 10, 0, 0, TimeSpan.Zero));
            var service = new GooglePrivateVaultSyncService(drive, vault.Session, time);
            using (var db = vault.Session.CreateDbContext())
            {
                var tracked = await db.ConnectedAccounts.SingleAsync(item => item.Id == account.Id);
                var conflictSync = await service.SyncAsync(db, tracked, "tok", allowUpload: false);
                Assert.IsGreaterThan(0, conflictSync.Conflicts.Count);

                var preview = await service.GetMultiHeadConflictPreviewAsync(db, tracked, "tok");
                var recordKey = $"subscription/{sharedId:D}";
                var chosenHead = preview.Records.Single(item => item.Key == recordKey)
                    .Variants.First(variant => !variant.IsLocal && variant.Exists).HeadCommitId;
                var selections = preview.Records.ToDictionary(
                    record => record.Key,
                    record => record.Key == recordKey ? chosenHead : record.Variants.First(variant => variant.IsLocal).HeadCommitId,
                    StringComparer.Ordinal);

                drive.ThrowTimeoutAfterNextDataUploadCommit = true;
                await Assert.ThrowsAsync<TimeoutException>(() => service.ResolveMultiHeadConflictsAsync(db, tracked, "tok", selections));
                var commitsAfterLostResolution = drive.CommitUploadCount;

                var retried = await service.ResolveMultiHeadConflictsAsync(db, tracked, "tok", selections);
                Assert.AreEqual(0, commitsAfterLostResolution - drive.CommitUploadCount);
                Assert.IsGreaterThanOrEqualTo(0, retried);
                var state = await db.PrivateVaultSyncStates.SingleAsync(item => item.ConnectedAccountId == account.Id);
                Assert.IsNull(state.ConflictSummary);
                var finalSync = await service.SyncAsync(db, tracked, "tok", allowUpload: true);
                Assert.IsEmpty(finalSync.Conflicts);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            Cleanup(vault);
        }
    }

    [TestMethod]
    public async Task PrivateVault_RetentionPrunes30DaySnapshotsSafelyAndSkipsDuringActiveTransfers()
    {
        var startTime = new DateTimeOffset(2026, 10, 1, 9, 0, 0, TimeSpan.Zero);
        var time = new FakeTimeProvider(startTime);
        var root = Path.Combine(Path.GetTempPath(), $"md_retention_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var sourceSession = new VaultSessionService(time, paths);
        var secondVault = await CreateVaultAsync("RetentionTarget456");
        try
        {
            var created = await sourceSession.CreateVaultAsync("RetentionSource123", Argon2Parameters.FastForTests);
            Assert.IsTrue(created.IsSuccess, created.ErrorMessage);
            var account = await AddAccountAsync(sourceSession, "retention-subject", "retention@example.test", status: AccountStatus.Active);
            var group = new NoteGroup { Id = Guid.NewGuid(), OwnerAccountId = account.Id, Name = "Retenção" };
            var note = new NoteItem { Id = Guid.NewGuid(), OwnerAccountId = account.Id, GroupId = group.Id, Title = "Versão 1", Body = "Inicial" };
            using (var db = sourceSession.CreateDbContext())
            {
                db.NoteGroups.Add(group);
                db.Notes.Add(note);
                await db.SaveChangesAsync();
            }

            var drive = new MemoryAppDataDrive();
            var sync = new GooglePrivateVaultSyncService(drive, sourceSession, time);
            using (var db = sourceSession.CreateDbContext())
            {
                await sync.SyncAsync(db, await db.ConnectedAccounts.SingleAsync(a => a.Id == account.Id), "tok", allowUpload: true);
            }

            time.AdvanceDays(2);
            using (var db = sourceSession.CreateDbContext())
            {
                var trackedNote = await db.Notes.SingleAsync(item => item.Id == note.Id);
                trackedNote.Title = "Versão 2";
                trackedNote.Body = "Atualizada antes dos 30 dias";
                trackedNote.UpdatedAtUtc = time.GetUtcNow();
                await db.SaveChangesAsync();
                await sync.SyncAsync(db, await db.ConnectedAccounts.SingleAsync(a => a.Id == account.Id), "tok", allowUpload: true);
            }

            var namesBeforeExpiry = drive.ListNames();
            var initialCommits = namesBeforeExpiry.Where(n =>
                n.StartsWith("meridian-private-vault-s1-", StringComparison.Ordinal) &&
                !n.EndsWith(".key.json", StringComparison.Ordinal)).ToList();
            Assert.HasCount(2, initialCommits);
            Assert.HasCount(2, namesBeforeExpiry.Where(n => n.EndsWith(".key.json", StringComparison.Ordinal)).ToList());

            // Advance past 30 days while an active transfer exists -> pruning must be skipped.
            time.AdvanceDays(31);
            var transfer = new RecordTransferOperation
            {
                RecordKind = TransferRecordKind.Note,
                RecordId = note.Id,
                SourceAccountId = account.Id,
                DestinationAccountId = null,
                State = TransferOperationState.Deferred,
                SnapshotJson = "{}",
                CreatedAtUtc = time.GetUtcNow(),
                UpdatedAtUtc = time.GetUtcNow()
            };
            using (var db = sourceSession.CreateDbContext())
            {
                db.RecordTransferOperations.Add(transfer);
                await db.SaveChangesAsync();
                await sync.SyncAsync(db, await db.ConnectedAccounts.SingleAsync(a => a.Id == account.Id), "tok", allowUpload: true);
            }
            var namesDuringTransfer = drive.ListNames();
            foreach (var initialCommit in initialCommits)
            {
                Assert.IsTrue(namesDuringTransfer.Contains(initialCommit), "Snapshot expiration must skip while a transfer is active.");
                Assert.IsTrue(namesDuringTransfer.Contains(initialCommit + ".key.json"));
            }

            // Finish transfer and sync again -> expired (>30 days) commits + .key.json must be pruned and compacted checkpoint preserved.
            using (var db = sourceSession.CreateDbContext())
            {
                var trackedTransfer = await db.RecordTransferOperations.SingleAsync(t => t.Id == transfer.Id);
                trackedTransfer.State = TransferOperationState.Completed;
                trackedTransfer.CompletedAtUtc = time.GetUtcNow();
                trackedTransfer.UpdatedAtUtc = time.GetUtcNow();
                await db.SaveChangesAsync();
                await sync.SyncAsync(db, await db.ConnectedAccounts.SingleAsync(a => a.Id == account.Id), "tok", allowUpload: true);
            }
            var namesAfterPruning = drive.ListNames();
            var remainingCommits = namesAfterPruning.Where(n =>
                n.StartsWith("meridian-private-vault-s1-", StringComparison.Ordinal) &&
                !n.EndsWith(".key.json", StringComparison.Ordinal)).ToList();
            var remainingKeys = namesAfterPruning.Where(n => n.EndsWith(".key.json", StringComparison.Ordinal)).ToList();
            Assert.HasCount(1, remainingCommits);
            Assert.HasCount(1, remainingKeys);
            foreach (var expired in initialCommits)
            {
                Assert.DoesNotContain(expired, remainingCommits);
                Assert.DoesNotContain(expired + ".key.json", remainingKeys);
            }

            // A fresh vault can still recover the latest data using the preserved compaction checkpoint and its recovery key.
            var targetAccount = await AddAccountAsync(secondVault.Session, "retention-subject", "retention@example.test", status: AccountStatus.Active);
            var targetSync = new GooglePrivateVaultSyncService(drive, secondVault.Session, time);
            using (var targetDb = secondVault.Session.CreateDbContext())
            {
                var pull = await targetSync.SyncAsync(targetDb, await targetDb.ConnectedAccounts.SingleAsync(a => a.Id == targetAccount.Id), "tok-2", allowUpload: false);
                Assert.IsEmpty(pull.Conflicts);
                var recoveredNote = await targetDb.Notes.SingleAsync(n => n.Id == note.Id);
                Assert.AreEqual("Versão 2", recoveredNote.Title);
                Assert.AreEqual("Atualizada antes dos 30 dias", recoveredNote.Body);
            }
        }
        finally
        {
            sourceSession.Dispose();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
            Cleanup(secondVault);
        }
    }

    [TestMethod]
    public async Task InspectRemoteAsync_ReadsDriveWithoutModifyingLocalVaultOrUploading()
    {
        var drive = new MemoryAppDataDrive();
        var firstVault = await CreateVaultAsync("SenhaInspect1");
        var secondVault = await CreateVaultAsync("SenhaInspect2");
        try
        {
            var sourceAccount = await AddAccountAsync(firstVault.Session, "inspect-sub", "inspect@example.test", status: AccountStatus.Active);
            using (var db = firstVault.Session.CreateDbContext())
            {
                db.Notes.Add(new NoteItem { OwnerAccountId = sourceAccount.Id, Title = "Nota Remota", Body = "Na nuvem" });
                await db.SaveChangesAsync();
                var sourceSync = new GooglePrivateVaultSyncService(drive, firstVault.Session, TimeProvider.System);
                var pushed = await sourceSync.SyncAsync(db, await db.ConnectedAccounts.SingleAsync(a => a.Id == sourceAccount.Id), "tok-1", allowUpload: true);
                Assert.IsFalse(pushed.HasConflicts);
            }

            var uploadsAfterSeed = drive.CommitUploadCount;
            var targetAccount = await AddAccountAsync(secondVault.Session, "inspect-sub", "inspect@example.test", status: AccountStatus.Active);
            using (var db = secondVault.Session.CreateDbContext())
            {
                db.Notes.Add(new NoteItem { OwnerAccountId = targetAccount.Id, Title = "Nota Local", Body = "Só aqui por enquanto" });
                await db.SaveChangesAsync();
            }

            var targetSync = new GooglePrivateVaultSyncService(drive, secondVault.Session, TimeProvider.System);
            using (var db = secondVault.Session.CreateDbContext())
            {
                var acc = await db.ConnectedAccounts.SingleAsync(a => a.Id == targetAccount.Id);
                var report = await targetSync.InspectRemoteAsync(db, acc, "tok-2");

                Assert.IsTrue(report.HasRemoteCopy);
                Assert.IsFalse(report.HasConflicts);
                Assert.IsFalse(report.HasDivergentHeads);
                Assert.AreEqual(1, report.LocalRecordCount);
                Assert.AreEqual(1, report.RemoteRecordCount);
                Assert.AreEqual(1, report.RemotePendingApplyCount);
                Assert.AreEqual(1, report.LocalPendingUploadCount);
                Assert.AreEqual(uploadsAfterSeed, drive.CommitUploadCount, "Read-only inspection must never upload to Drive.");
            }

            // Confirm local database was NOT modified by InspectRemoteAsync
            using (var verifyDb = secondVault.Session.CreateDbContext())
            {
                var titles = await verifyDb.Notes.Select(n => n.Title).ToListAsync();
                CollectionAssert.AreEquivalent(new[] { "Nota Local" }, titles);
                Assert.IsFalse(await verifyDb.PrivateVaultSyncStates.AnyAsync(s => s.ConnectedAccountId == targetAccount.Id),
                    "Read-only inspection must not create or mutate local PrivateVaultSyncState.");
            }
        }
        finally
        {
            Cleanup(firstVault);
            Cleanup(secondVault);
        }
    }

    [TestMethod]
    public async Task ManualCloudBackups_Survive30DayCompactionAfterDeletingSecond_AndRestoreEachIsolatedInCleanVault()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 5, 1, 10, 0, 0, TimeSpan.Zero));
        var drive = new MemoryAppDataDrive();
        var root = Path.Combine(Path.GetTempPath(), $"meridian-manual-bkp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var sourceSession = new VaultSessionService(time, VaultPaths.CreateDefault(root));
        Assert.IsTrue((await sourceSession.CreateVaultAsync("SenhaManual1", "origem", Argon2Parameters.FastForTests)).IsSuccess);
        var cleanVault1 = await CreateVaultAsync("SenhaLimpa1");
        var cleanVault3 = await CreateVaultAsync("SenhaLimpa3");

        try
        {
            var account = await AddAccountAsync(sourceSession, "manual-bkp-sub", "manualbkp@example.test", status: AccountStatus.Active);
            var group = new NoteGroup { OwnerAccountId = account.Id, Name = "Projeto Alpha", SortOrder = 1 };
            var note = new NoteItem { OwnerAccountId = account.Id, GroupId = group.Id, Title = "Versão 1", Body = "Estado inicial" };
            var payAcc = new PaymentAccount { OwnerAccountId = account.Id, Name = "Cartão Alpha", Kind = PaymentAccountKind.CreditCard };
            var purchase = new Purchase
            {
                OwnerAccountId = account.Id,
                Description = "Licença",
                PaymentAccountId = payAcc.Id,
                TotalAmountCents = 15000,
                PurchaseDate = new DateOnly(2026, 5, 1),
                Modality = PurchaseModality.CashOrSingle,
                CreatedAtUtc = time.GetUtcNow()
            };
            var obligation = new FinancialObligation
            {
                OwnerAccountId = account.Id,
                PurchaseId = purchase.Id,
                PaymentAccountId = payAcc.Id,
                StableKey = "obg-alpha-1",
                Description = "Licença",
                DueDate = new DateOnly(2026, 5, 10),
                InvoiceReferenceMonth = new DateOnly(2026, 5, 1),
                AmountCents = 15000
            };

            var sync = new GooglePrivateVaultSyncService(drive, sourceSession, time);
            ManualCloudBackupInfo backup1;
            ManualCloudBackupInfo backup2;
            ManualCloudBackupInfo backup3;
            Guid extraNoteV3Id;

            using (var db = sourceSession.CreateDbContext())
            {
                db.NoteGroups.Add(group);
                db.Notes.Add(note);
                db.PaymentAccounts.Add(payAcc);
                db.Purchases.Add(purchase);
                db.FinancialObligations.Add(obligation);
                await db.SaveChangesAsync();

                var acc = await db.ConnectedAccounts.SingleAsync(a => a.Id == account.Id);
                backup1 = await sync.CreateManualCloudBackupAsync(db, acc, "tok");
                await sync.SyncAsync(db, acc, "tok", allowUpload: true);
            }

            // Advance 2 days -> edit to V2 -> create Backup #2 + sync
            time.AdvanceDays(2);
            using (var db = sourceSession.CreateDbContext())
            {
                var tracked = await db.Notes.SingleAsync(n => n.Id == note.Id);
                tracked.Title = "Versão 2";
                tracked.Body = "Estado intermediário";
                tracked.UpdatedAtUtc = time.GetUtcNow();
                await db.SaveChangesAsync();

                var acc = await db.ConnectedAccounts.SingleAsync(a => a.Id == account.Id);
                backup2 = await sync.CreateManualCloudBackupAsync(db, acc, "tok");
                await sync.SyncAsync(db, acc, "tok", allowUpload: true);
            }

            // Advance 2 days -> edit to V3 + add unsynced pending note -> create Backup #3 (without syncing V3 first)
            time.AdvanceDays(2);
            using (var db = sourceSession.CreateDbContext())
            {
                var tracked = await db.Notes.SingleAsync(n => n.Id == note.Id);
                tracked.Title = "Versão 3";
                tracked.Body = "Estado final";
                tracked.UpdatedAtUtc = time.GetUtcNow();
                var extraV3 = new NoteItem { OwnerAccountId = account.Id, GroupId = group.Id, Title = "Extra V3", Body = "Pendente local" };
                extraNoteV3Id = extraV3.Id;
                db.Notes.Add(extraV3);
                await db.SaveChangesAsync();

                var acc = await db.ConnectedAccounts.SingleAsync(a => a.Id == account.Id);
                backup3 = await sync.CreateManualCloudBackupAsync(db, acc, "tok");
                Assert.IsGreaterThan(0, backup3.PendingRecordCount, "Backup #3 must record unsynced pending items.");
            }

            // Delete Backup #2 explicitly
            using (var db = sourceSession.CreateDbContext())
            {
                var acc = await db.ConnectedAccounts.AsNoTracking().SingleAsync(a => a.Id == account.Id);
                Assert.IsTrue(await sync.DeleteManualCloudBackupAsync(acc, "tok", backup2.BackupId));
            }

            // Advance past 30 days and trigger active stream compaction
            time.AdvanceDays(31);
            using (var db = sourceSession.CreateDbContext())
            {
                var acc = await db.ConnectedAccounts.SingleAsync(a => a.Id == account.Id);
                await sync.SyncAsync(db, acc, "tok", allowUpload: true);
                var remaining = await sync.ListManualCloudBackupsAsync(acc, "tok");
                Assert.HasCount(2, remaining);
                Assert.IsTrue(remaining.Any(b => b.BackupId == backup1.BackupId));
                Assert.IsTrue(remaining.Any(b => b.BackupId == backup3.BackupId));
                Assert.IsFalse(remaining.Any(b => b.BackupId == backup2.BackupId));
            }

            var uploadsBeforeRestore = drive.CommitUploadCount;

            // Clean install #1: restore Backup #1 in strict isolation (forbid reading Backup #3 or any active stream commit!)
            var isolatedDrive1 = new IsolatedReadDrive(drive, allowedBackupFilePrefix: backup1.FileName);
            var cleanAcc1 = await AddAccountAsync(cleanVault1.Session, "manual-bkp-sub", "manualbkp@example.test", status: AccountStatus.Active);
            var restoreSync1 = new GooglePrivateVaultSyncService(isolatedDrive1, cleanVault1.Session, time);
            using (var db = cleanVault1.Session.CreateDbContext())
            {
                var acc = await db.ConnectedAccounts.SingleAsync(a => a.Id == cleanAcc1.Id);
                var preview1 = await restoreSync1.PreviewManualCloudBackupRestoreAsync(db, acc, "tok-clean-1", backup1.BackupId);
                Assert.AreEqual(backup1.BackupId, preview1.Backup.BackupId);
                Assert.AreEqual(0, preview1.LocalRecordCount);
                Assert.IsGreaterThan(0, preview1.NewRecordsInBackup);
                Assert.IsEmpty(await db.Notes.ToListAsync(), "Restore preview must not write to clean vault.");

                var restored1 = await restoreSync1.RestoreManualCloudBackupLocallyAsync(db, acc, "tok-clean-1", backup1.BackupId);
                Assert.IsFalse(restored1.HasConflicts);
                Assert.AreEqual(uploadsBeforeRestore, drive.CommitUploadCount, "Restoring a manual backup must not upload to Drive.");

                var restoredGroup = await db.NoteGroups.SingleAsync(g => g.Id == group.Id);
                var restoredNote = await db.Notes.SingleAsync(n => n.Id == note.Id);
                var restoredObl = await db.FinancialObligations.SingleAsync(o => o.Id == obligation.Id);
                Assert.AreEqual("Projeto Alpha", restoredGroup.Name);
                Assert.AreEqual(restoredGroup.Id, restoredNote.GroupId);
                Assert.AreEqual("Versão 1", restoredNote.Title);
                Assert.AreEqual(15000L, restoredObl.AmountCents);
            }

            // Clean install #2: restore Backup #3 in strict isolation (forbid reading Backup #1 or any active stream commit!)
            var isolatedDrive3 = new IsolatedReadDrive(drive, allowedBackupFilePrefix: backup3.FileName);
            var cleanAcc3 = await AddAccountAsync(cleanVault3.Session, "manual-bkp-sub", "manualbkp@example.test", status: AccountStatus.Active);
            var restoreSync3 = new GooglePrivateVaultSyncService(isolatedDrive3, cleanVault3.Session, time);
            using (var db = cleanVault3.Session.CreateDbContext())
            {
                var acc = await db.ConnectedAccounts.SingleAsync(a => a.Id == cleanAcc3.Id);
                var preview3 = await restoreSync3.PreviewManualCloudBackupRestoreAsync(db, acc, "tok-clean-3", backup3.BackupId);
                Assert.AreEqual(backup3.BackupId, preview3.Backup.BackupId);
                Assert.IsNotEmpty(preview3.PendingOperationKeys, "Preview must expose pending keys saved in Backup #3 before any push.");

                var restored3 = await restoreSync3.RestoreManualCloudBackupLocallyAsync(db, acc, "tok-clean-3", backup3.BackupId);
                Assert.IsFalse(restored3.HasConflicts);
                Assert.AreEqual(uploadsBeforeRestore, drive.CommitUploadCount, "Restoring Backup #3 must not upload to Drive.");

                var restoredNote3 = await db.Notes.SingleAsync(n => n.Id == note.Id);
                var restoredExtra3 = await db.Notes.SingleAsync(n => n.Id == extraNoteV3Id);
                Assert.AreEqual("Versão 3", restoredNote3.Title);
                Assert.AreEqual("Extra V3", restoredExtra3.Title);
                Assert.AreEqual(group.Id, restoredExtra3.GroupId);
            }
        }
        finally
        {
            sourceSession.Dispose();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
            Cleanup(cleanVault1);
            Cleanup(cleanVault3);
        }
    }

    private sealed class IsolatedReadDrive(MemoryAppDataDrive inner, string allowedBackupFilePrefix) : IGooglePrivateVaultDrivePort
    {
        private readonly Dictionary<string, string> _idToName = new(StringComparer.Ordinal);

        public async Task<GoogleAppDataFile?> FindAsync(string accessToken, string name, CancellationToken cancellationToken = default)
        {
            var found = await inner.FindAsync(accessToken, name, cancellationToken);
            if (found is not null)
                _idToName[found.Id] = found.Name;
            return found;
        }

        public async Task<IReadOnlyList<GoogleAppDataFile>> FindAllAsync(string accessToken, string namePrefix, CancellationToken cancellationToken = default)
        {
            var list = await inner.FindAllAsync(accessToken, namePrefix, cancellationToken);
            foreach (var item in list)
                _idToName[item.Id] = item.Name;
            return list;
        }

        public Task<byte[]> DownloadAsync(string accessToken, string fileId, CancellationToken cancellationToken = default)
        {
            if (_idToName.TryGetValue(fileId, out var name) &&
                !name.StartsWith(allowedBackupFilePrefix, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Isolated restore must not read unrelated file '{name}'.");
            }
            return inner.DownloadAsync(accessToken, fileId, cancellationToken);
        }

        public Task<GoogleAppDataFile> UploadAsync(string accessToken, string name, string? existingFileId, byte[] content, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Isolated restore must not upload to Drive.");

        public Task DeleteAsync(string accessToken, string fileId, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Isolated restore must not delete from Drive.");
    }
}
