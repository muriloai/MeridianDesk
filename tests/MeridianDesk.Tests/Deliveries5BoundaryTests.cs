using MeridianDesk.App.Services;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Settings;
using MeridianDesk.Core.Sync;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Accounts;
using MeridianDesk.Infrastructure.Alerts;
using MeridianDesk.Infrastructure.Contexts;
using MeridianDesk.Infrastructure.Notes;
using MeridianDesk.Infrastructure.Sync;
using MeridianDesk.Infrastructure.Vault;
using MeridianDesk.Integrations.Google;
using Microsoft.Extensions.Logging.Abstractions;

namespace MeridianDesk.Tests;

[TestClass]
public sealed class Deliveries5BoundaryTests
{
    private const AccountProviderKind SecondaryProvider = (AccountProviderKind)77;

    [TestMethod]
    public async Task VaultBackgroundWorker_WorksWithLockedUiWhenVaultOpened_And_StopsWhenVaultClosed_WithoutDbOrCredentials()
    {
        var state = new FakeVaultSessionState
        {
            IsVaultOpened = true,
            IsUiLocked = true,
            HasUnlockedOnce = true
        };
        var runner = new CountingAlertRunner();
        using var worker = new VaultBackgroundWorker(state, runner, NullLogger<VaultBackgroundWorker>.Instance);

        using var cts = new CancellationTokenSource();
        await worker.StartAsync(cts.Token);
        await runner.FirstRunObserved.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.AreEqual(1, runner.RunCount);

        // Close vault and trigger another cycle: worker must NOT run alert reconciliation while closed.
        state.IsVaultOpened = false;
        worker.TriggerImmediateRun();
        await Task.Delay(80);
        Assert.AreEqual(1, runner.RunCount);

        await worker.StopAsync(CancellationToken.None);
    }

    [TestMethod]
    public async Task DiagnosticPathResolver_UsesBaseDirectoryWhenNotInRepo_And_RespectsTempOverride()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"md_diag_{Guid.NewGuid():N}");
        var appDir = Path.Combine(tempRoot, "published-app");
        var customRoot = Path.Combine(tempRoot, "env-root");
        Directory.CreateDirectory(appDir);
        Directory.CreateDirectory(customRoot);
        try
        {
            var publishedPath = DiagnosticPathResolver.ResolveLogFilePath(
                "meridian-diagnostics.log",
                baseDirectory: appDir,
                fallbackDirectory: tempRoot,
                getEnvironmentVariable: _ => null);
            Assert.AreEqual(Path.Combine(appDir, "meridian-diagnostics.log"), publishedPath);

            var envPath = DiagnosticPathResolver.ResolveLogFilePath(
                "meridian-contextos.log",
                baseDirectory: appDir,
                fallbackDirectory: tempRoot,
                getEnvironmentVariable: name => name == "MERIDIAN_PROJECT_ROOT" ? customRoot : null);
            Assert.AreEqual(Path.Combine(customRoot, "meridian-contextos.log"), envPath);

            var transferLog = new TransferDiagnosticLog(Path.Combine(tempRoot, "transfer.log"));
            await transferLog.TryWriteAsync(
                new RecordTransferOperation { RecordKind = TransferRecordKind.Contact, RecordId = Guid.NewGuid() },
                "Publish",
                new InvalidOperationException("access_token=secret123"));
            var logText = File.ReadAllText(transferLog.PathName);
            Assert.IsFalse(logText.Contains("secret123", StringComparison.Ordinal), "Diagnostic log must sanitize tokens.");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [TestMethod]
    public async Task AccountSyncRouter_ContractualAndOrphanOperations_SendZeroToProvidersWhenOrphan()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_orphan_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero));
        using var session = new VaultSessionService(time, paths);
        try
        {
            var created = await session.CreateVaultAsync("OrphanTest123", Argon2Parameters.FastForTests);
            Assert.IsTrue(created.IsSuccess, created.ErrorMessage);

            var googleSyncPort = new FakeGoogleSyncPort();
            var google = new GoogleSyncOrchestrator(session, new FakeGoogleAuthPort(), googleSyncPort, time);
            var secondary = new TrackingSecondaryProvider(session);
            var router = new AccountSyncRouter(session, [google, secondary]);

            // Connect one Google account and one secondary account
            var gRes = await router.ConnectAccountAsync(new AccountConnectionRequest(AccountProviderKind.Google, true, false, false));
            var sRes = await router.ConnectAccountAsync(new AccountConnectionRequest(SecondaryProvider, true, false, false));
            Assert.IsTrue(gRes.IsSuccess);
            Assert.IsTrue(sRes.IsSuccess);

            // Create an orphan person (OwnerAccountId == null)
            var orphanPerson = new Person { FullName = "Sem Proprietário", OwnerAccountId = null };
            await using (var db = session.CreateDbContext())
            {
                db.People.Add(orphanPerson);
                await db.SaveChangesAsync();
            }

            // Orphan record exclusion fails with domain error, local deletion review returns null without provider dispatch,
            // and missing deletion/conflict targets fail cleanly with ZERO sends to either provider.
            var excludeRes = await router.SetContactExcludeFromSyncAsync(orphanPerson.Id, true);
            Assert.IsFalse(excludeRes.IsSuccess);
            Assert.IsNull(await router.BeginRecordDeletionAsync(TransferRecordKind.Contact, orphanPerson.Id));
            await Assert.ThrowsAsync<UserSafeInvalidOperationException>(() =>
                router.RefreshRecordDeletionAsync(Guid.NewGuid()));
            var missingConflictRes = await router.ResolveConflictKeepLocalAsync(
                SyncAuditDomainKind.Contact, orphanPerson.Id, Guid.NewGuid());
            Assert.IsFalse(missingConflictRes.IsSuccess);

            Assert.IsEmpty(googleSyncPort.UpsertedContacts);
            Assert.AreEqual(0, googleSyncPort.DeletedContactsCount);
            Assert.AreEqual(0, secondary.Calls);

            // Owned records route cleanly to their respective providers under the same contract
            var secondaryPerson = new Person { FullName = "Conta Secundária", OwnerAccountId = sRes.Value!.Id };
            await using (var db = session.CreateDbContext())
            {
                db.People.Add(secondaryPerson);
                await db.SaveChangesAsync();
            }

            var secExclude = await router.SetContactExcludeFromSyncAsync(secondaryPerson.Id, true);
            Assert.IsTrue(secExclude.IsSuccess);
            Assert.AreEqual(1, secondary.Calls);
        }
        finally
        {
            session.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void PrivateVaultDecisionEngine_ResolvesConflictsMergesAndPlansRetentionInMemory()
    {
        var baseline = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["note:1"] = "v1",
            ["note:2"] = "v1",
            ["note:3"] = "v1"
        };
        var local = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["note:1"] = "v2-local",
            ["note:2"] = "v1",
            ["note:3"] = "v2-local",
            ["note:4"] = "new-local"
        };
        var remote = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["note:1"] = "v2-remote",
            ["note:2"] = "v2-remote",
            ["note:3"] = "v2-local"
        };

        var conflicts = PrivateVaultDecisionEngine.FindConflicts(baseline, local, remote);
        CollectionAssert.AreEquivalent(new[] { "note:1" }, conflicts);

        var merged = PrivateVaultDecisionEngine.MergeMaps(baseline, local, remote);
        Assert.AreEqual("v2-remote", merged["note:2"]);
        Assert.AreEqual("v2-local", merged["note:3"]);
        Assert.AreEqual("new-local", merged["note:4"]);

        var now = new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
        var plan = PrivateVaultDecisionEngine.PlanRetention(
            [
                new PrivateVaultDecisionEngine.CommitRetentionInput("c-old", now.AddDays(-45), null),
                new PrivateVaultDecisionEngine.CommitRetentionInput("c-fresh", now.AddDays(-5), ["c-prior"])
            ],
            now,
            TimeSpan.FromDays(30));

        CollectionAssert.AreEqual(new[] { "c-old" }, plan.NewlyExpiredCommitIds.ToArray());
        Assert.IsTrue(plan.CommitIdsToDelete.SetEquals(["c-old", "c-prior"]));
        Assert.IsNotNull(plan.DeterministicOperationId);
    }

    [TestMethod]
    public async Task NotesAndAccountsServices_SupportOwnerFilteredQueriesWithoutViewModelDbContext()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_svc_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero));
        using var session = new VaultSessionService(time, paths);
        try
        {
            await session.CreateVaultAsync("SvcTestPass123", Argon2Parameters.FastForTests);
            var accA = new ConnectedAccount { ExternalAccountId = "ea", Email = "a@test.com", DisplayName = "A" };
            var accB = new ConnectedAccount { ExternalAccountId = "eb", Email = "b@test.com", DisplayName = "B" };
            await using (var db = session.CreateDbContext())
            {
                db.ConnectedAccounts.AddRange(accA, accB);
                await db.SaveChangesAsync();
            }

            var accountSvc = new ConnectedAccountService(session);
            Assert.IsTrue(await accountSvc.RenameLabelAsync(accA.Id, "Trabalho"));
            Assert.IsTrue(await accountSvc.SetSyncDomainEnabledAsync(accA.Id, SyncAuditDomainKind.Contact, true));
            var listed = await accountSvc.GetConnectedAccountsAsync();
            Assert.AreEqual("Trabalho", listed.Single(a => a.Id == accA.Id).UserLabel);

            var contexts = new ContextService(session);
            await contexts.InitializeAsync();
            await contexts.SetCurrentAsync(OwnerContext.All);

            var notesSvc = new NotesService(session, time, contexts);
            var gA = await notesSvc.CreateGroupAsync("Grupo A", ownerSelection: OwnerSelection.ForAccount(accA.Id));
            await notesSvc.CreateNoteAsync("Nota A1", "Body", gA.Id, ownerSelection: OwnerSelection.ForAccount(accA.Id));
            await notesSvc.CreateGroupAsync("Grupo B", ownerSelection: OwnerSelection.ForAccount(accB.Id));

            await contexts.SetCurrentAsync(OwnerContext.ForAccount(accA.Id));
            var visibleGroups = await notesSvc.GetGroupsAsync();
            Assert.HasCount(1, visibleGroups);
            Assert.AreEqual("Grupo A", visibleGroups[0].Name);
            Assert.AreEqual(1, await notesSvc.CountGroupNotesAsync(gA.Id, accA.Id));
        }
        finally
        {
            session.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private sealed class FakeVaultSessionState : IVaultSessionState
    {
        public VaultPaths Paths { get; } = VaultPaths.CreateDefault("fake-data", "fake-backup");
        public bool IsVaultOpened { get; set; }
        public bool IsUiLocked { get; set; }
        public bool HasUnlockedOnce { get; set; }
        public VaultMetadata? CurrentMetadata => null;
        public event EventHandler? StateChanged { add { } remove { } }
    }

    private sealed class CountingAlertRunner : IAlertBackgroundRunner
    {
        public int RunCount { get; private set; }
        public TaskCompletionSource FirstRunObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task ReconcileAndDeliverBackgroundAsync(CancellationToken cancellationToken = default)
        {
            RunCount++;
            FirstRunObserved.TrySetResult();
            return Task.CompletedTask;
        }
    }

    private sealed class TrackingSecondaryProvider(IVaultSession session) : IAccountProviderIntegration
    {
        public AccountProviderKind Provider => SecondaryProvider;
        public int Calls { get; private set; }

        public bool TryParseClientSecretsJson(string json, out string clientId, out string? clientSecret)
        {
            clientId = "sec";
            clientSecret = null;
            return false;
        }

        public async Task<Result<ConnectedAccount>> ConnectAccountAsync(AccountConnectionRequest request, CancellationToken cancellationToken = default)
        {
            using var db = session.CreateDbContext();
            var acc = new ConnectedAccount { Provider = SecondaryProvider, ExternalAccountId = $"sec-{Guid.NewGuid():N}", Email = "sec@test.com", DisplayName = "Sec" };
            db.ConnectedAccounts.Add(acc);
            await db.SaveChangesAsync(cancellationToken);
            return Result<ConnectedAccount>.Ok(acc);
        }

        public Task RemoveOAuthCredentialsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<AccountSyncReport> SyncSingleAccountAsync(Guid accountId, CancellationToken cancellationToken = default) { Calls++; return Task.FromResult(new AccountSyncReport(accountId, "sec@test.com", 0, 0, 0, 0, 0, AccountStatus.Active, null)); }
        public Task<AccountSyncReport> SyncDomainForAccountAsync(Guid accountId, SyncAuditDomainKind domain, CancellationToken cancellationToken = default) => SyncSingleAccountAsync(accountId, cancellationToken);
        public Task<AccountSyncReport> CheckAccountCloudUpdatesOnlyAsync(Guid accountId, CancellationToken cancellationToken = default) => SyncSingleAccountAsync(accountId, cancellationToken);
        public Task<AccountSyncReport> SyncContactsForAccountAsync(Guid accountId, bool pushUnlinkedLocals = false, CancellationToken cancellationToken = default) => SyncSingleAccountAsync(accountId, cancellationToken);
        public Task<AccountSyncReport> SyncSingleAccountUnderLockAsync(Guid accountId, bool pullOnly, SyncAuditDomainKind? domainFilter = null, CancellationToken cancellationToken = default) => SyncSingleAccountAsync(accountId, cancellationToken);
        public Task<SyncAuditOverview> BuildAuditOverviewAsync(Guid accountId, CancellationToken cancellationToken = default) => BuildProviderAuditOverviewAsync(cancellationToken);
        public Task<SyncAuditOverview> BuildProviderAuditOverviewAsync(CancellationToken cancellationToken = default) => Task.FromResult(new SyncAuditOverview(0, 0, 0, true, false, null, "ok", [], []));
        public Task<Result> ResolveConflictKeepLocalAsync(SyncAuditDomainKind domain, Guid entityId, Guid accountId, CancellationToken cancellationToken = default) { Calls++; return Task.FromResult(Result.Ok()); }
        public Task<Result> ResolveConflictUseRemoteAsync(SyncAuditDomainKind domain, Guid entityId, Guid accountId, CancellationToken cancellationToken = default) { Calls++; return Task.FromResult(Result.Ok()); }
        public Task<Result> ResolveConflictMergeAsync(SyncAuditDomainKind domain, Guid entityId, Guid accountId, CancellationToken cancellationToken = default) { Calls++; return Task.FromResult(Result.Ok()); }
        public Task<Result> RevertLocalChangesToBaseAsync(SyncAuditDomainKind domain, Guid entityId, Guid accountId, CancellationToken cancellationToken = default) { Calls++; return Task.FromResult(Result.Ok()); }
        public Task<Result> SetContactExcludeFromSyncAsync(Guid personId, bool exclude, CancellationToken cancellationToken = default) { Calls++; return Task.FromResult(Result.Ok()); }
        public Task<Result> PushSingleAuditEntryAsync(SyncAuditEntry entry, CancellationToken cancellationToken = default) { Calls++; return Task.FromResult(Result.Ok()); }
        public Task<GoogleRecordDeletionReview?> BeginRecordDeletionAsync(TransferRecordKind kind, Guid recordId, CancellationToken cancellationToken = default) { Calls++; return Task.FromResult<GoogleRecordDeletionReview?>(null); }
        public Task<GoogleRecordDeletionReview?> RefreshRecordDeletionAsync(Guid operationId, CancellationToken cancellationToken = default) { Calls++; return Task.FromResult<GoogleRecordDeletionReview?>(null); }
        public Task<GoogleRecordDeletionReview?> AcceptRemoteVersionForDeletionAsync(Guid operationId, string confirmationFingerprint, CancellationToken cancellationToken = default) { Calls++; return Task.FromResult<GoogleRecordDeletionReview?>(null); }
        public Task<GoogleRecordDeletionReview?> ConfirmRecordDeletionAsync(Guid operationId, string confirmationFingerprint, CancellationToken cancellationToken = default) { Calls++; return Task.FromResult<GoogleRecordDeletionReview?>(null); }
        public Task CancelRecordDeletionAsync(Guid operationId, CancellationToken cancellationToken = default) { Calls++; return Task.CompletedTask; }
        public Task<PrivateVaultConflictPreview> GetPrivateVaultConflictPreviewAsync(Guid accountId, CancellationToken cancellationToken = default) => Task.FromResult(new PrivateVaultConflictPreview([], [], false, null));
        public Task<PrivateVaultStatus> GetPrivateVaultStatusAsync(Guid accountId, CancellationToken cancellationToken = default) => Task.FromResult(new PrivateVaultStatus(accountId, false, false, null, null, null, 0, 0, 0, null));
        public Task<PrivateVaultSyncResult> SyncPrivateVaultNowAsync(Guid accountId, CancellationToken cancellationToken = default) => Task.FromResult(new PrivateVaultSyncResult(0, 0, [], null));
        public Task<int> ResolvePrivateVaultConflictsAsync(Guid accountId, IReadOnlyDictionary<string, string> selections, CancellationToken cancellationToken = default) => Task.FromResult(0);
    }
}
