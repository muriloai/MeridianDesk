using MeridianDesk.App.ViewModels;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Sync;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Sync;
using MeridianDesk.Infrastructure.Vault;
using MeridianDesk.Integrations.Google;

namespace MeridianDesk.Tests;

[TestClass]
public sealed class AccountProviderDecouplingTests
{
    private const AccountProviderKind FakeSecondaryProvider = (AccountProviderKind)99;

    private sealed class FakeSecondaryProviderIntegration(IVaultSession vaultSession) : IAccountProviderIntegration
    {
        public AccountProviderKind Provider => FakeSecondaryProvider;
        public List<Guid> SyncedAccounts { get; } = [];

        public bool TryParseClientSecretsJson(string json, out string clientId, out string? clientSecret)
        {
            clientId = "custom-client-id";
            clientSecret = null;
            return json.Contains("custom", StringComparison.OrdinalIgnoreCase);
        }

        public async Task<Result<ConnectedAccount>> ConnectAccountAsync(
            AccountConnectionRequest request,
            CancellationToken cancellationToken = default)
        {
            using var db = vaultSession.CreateDbContext();
            var account = new ConnectedAccount
            {
                Provider = FakeSecondaryProvider,
                ExternalAccountId = $"custom-{Guid.NewGuid():N}",
                Email = "custom@example.com",
                DisplayName = "Custom Provider Account",
                EnableContactsSync = request.SyncContacts,
                EnableCalendarSync = request.SyncCalendar,
                EnableTasksSync = request.SyncTasks,
                EnableMeridianDataBackup = request.EnablePrivateVaultBackup
            };
            db.ConnectedAccounts.Add(account);
            await db.SaveChangesAsync(cancellationToken);
            return Result<ConnectedAccount>.Ok(account);
        }

        public Task RemoveOAuthCredentialsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<AccountSyncReport> SyncSingleAccountAsync(Guid accountId, CancellationToken cancellationToken = default)
        {
            SyncedAccounts.Add(accountId);
            return Task.FromResult(new AccountSyncReport(accountId, "custom@example.com", 0, 1, 0, 0, 0, AccountStatus.Active, null));
        }

        public Task<AccountSyncReport> SyncDomainForAccountAsync(Guid accountId, SyncAuditDomainKind domain, CancellationToken cancellationToken = default) =>
            SyncSingleAccountAsync(accountId, cancellationToken);

        public Task<AccountSyncReport> CheckAccountCloudUpdatesOnlyAsync(Guid accountId, CancellationToken cancellationToken = default) =>
            SyncSingleAccountAsync(accountId, cancellationToken);

        public Task<AccountSyncReport> SyncContactsForAccountAsync(Guid accountId, bool pushUnlinkedLocals = false, CancellationToken cancellationToken = default) =>
            SyncSingleAccountAsync(accountId, cancellationToken);

        public Task<AccountSyncReport> SyncSingleAccountUnderLockAsync(Guid accountId, bool pullOnly, SyncAuditDomainKind? domainFilter = null, CancellationToken cancellationToken = default)
        {
            if (!pullOnly)
                SyncedAccounts.Add(accountId);
            return Task.FromResult(new AccountSyncReport(accountId, "custom@example.com", 0, 1, 0, 0, 0, AccountStatus.Active, null));
        }

        public Task<SyncAuditOverview> BuildAuditOverviewAsync(Guid accountId, CancellationToken cancellationToken = default) =>
            BuildProviderAuditOverviewAsync(cancellationToken);

        public Task<SyncAuditOverview> BuildProviderAuditOverviewAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new SyncAuditOverview(
                0, 0, 0, true, false, null, "Custom provider synced",
                [new SyncModulePublicSummary(SyncAuditDomainKind.Contact, "Contatos (Custom)", "custom@example.com", 0, 0, 0, 0, 0, 0, true)],
                []));

        public Task<Result> ResolveConflictKeepLocalAsync(SyncAuditDomainKind domain, Guid entityId, Guid accountId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Ok());

        public Task<Result> ResolveConflictUseRemoteAsync(SyncAuditDomainKind domain, Guid entityId, Guid accountId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Ok());

        public Task<Result> ResolveConflictMergeAsync(SyncAuditDomainKind domain, Guid entityId, Guid accountId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Ok());

        public Task<Result> RevertLocalChangesToBaseAsync(SyncAuditDomainKind domain, Guid entityId, Guid accountId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Ok());

        public Task<Result> SetContactExcludeFromSyncAsync(Guid personId, bool exclude, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Ok());

        public Task<Result> PushSingleAuditEntryAsync(SyncAuditEntry entry, CancellationToken cancellationToken = default) =>
            Task.FromResult(Result.Ok());

        public Task<GoogleRecordDeletionReview?> BeginRecordDeletionAsync(TransferRecordKind kind, Guid recordId, CancellationToken cancellationToken = default) =>
            Task.FromResult<GoogleRecordDeletionReview?>(null);

        public Task<GoogleRecordDeletionReview?> RefreshRecordDeletionAsync(Guid operationId, CancellationToken cancellationToken = default) =>
            Task.FromResult<GoogleRecordDeletionReview?>(null);

        public Task<GoogleRecordDeletionReview?> AcceptRemoteVersionForDeletionAsync(Guid operationId, string confirmationFingerprint, CancellationToken cancellationToken = default) =>
            Task.FromResult<GoogleRecordDeletionReview?>(null);

        public Task<GoogleRecordDeletionReview?> ConfirmRecordDeletionAsync(Guid operationId, string confirmationFingerprint, CancellationToken cancellationToken = default) =>
            Task.FromResult<GoogleRecordDeletionReview?>(null);

        public Task CancelRecordDeletionAsync(Guid operationId, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<PrivateVaultConflictPreview> GetPrivateVaultConflictPreviewAsync(Guid accountId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PrivateVaultConflictPreview([], [], false, null));

        public Task<PrivateVaultStatus> GetPrivateVaultStatusAsync(Guid accountId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PrivateVaultStatus(accountId, false, false, null, null, null, 0, 0, 0, null));

        public Task<PrivateVaultSyncResult> SyncPrivateVaultNowAsync(Guid accountId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PrivateVaultSyncResult(0, 0, [], null));

        public Task<int> ResolvePrivateVaultConflictsAsync(Guid accountId, IReadOnlyDictionary<string, string> selections, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);
    }

    [TestMethod]
    public void ArchitectureBoundary_CoreInfrastructureAndMainViewModelHaveZeroGoogleIntegrationCoupling()
    {
        var googleAssemblyName = typeof(GoogleSyncOrchestrator).Assembly.GetName().Name;
        var coreRefs = typeof(IAccountSyncService).Assembly.GetReferencedAssemblies().Select(a => a.Name).ToArray();
        var infraRefs = typeof(AccountSyncRouter).Assembly.GetReferencedAssemblies().Select(a => a.Name).ToArray();

        CollectionAssert.DoesNotContain(coreRefs, googleAssemblyName);
        CollectionAssert.DoesNotContain(infraRefs, googleAssemblyName);

        var vmCtorParamTypes = typeof(MainViewModel)
            .GetConstructors()
            .Single()
            .GetParameters()
            .Select(p => p.ParameterType)
            .ToArray();

        Assert.IsTrue(vmCtorParamTypes.All(t => t.Assembly != typeof(GoogleSyncOrchestrator).Assembly),
            "MainViewModel constructor must depend exclusively on Core/Infrastructure abstractions.");
        Assert.Contains(typeof(IAccountSyncService), vmCtorParamTypes);
        Assert.Contains(typeof(IOAuthProfileService), vmCtorParamTypes);
        Assert.Contains(typeof(IAccountRemovalService), vmCtorParamTypes);
        Assert.Contains(typeof(IRecordTransferService), vmCtorParamTypes);
    }

    [TestMethod]
    public async Task AccountSyncRouter_DispatchesAndAggregatesAcrossMultipleRegisteredProviders()
    {
        var root = Path.Combine(Path.GetTempPath(), $"md_router_{Guid.NewGuid():N}");
        var paths = VaultPaths.CreateDefault(Path.Combine(root, "data"), Path.Combine(root, "backups"));
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        using var session = new VaultSessionService(time, paths);
        try
        {
            var created = await session.CreateVaultAsync("RouterTestPass123", Argon2Parameters.FastForTests);
            Assert.IsTrue(created.IsSuccess, created.ErrorMessage);

            var google = new GoogleSyncOrchestrator(session, new FakeGoogleAuthPort(), new FakeGoogleSyncPort(), time);
            var secondary = new FakeSecondaryProviderIntegration(session);
            var router = new AccountSyncRouter(session, [google, secondary]);

            var gConn = await router.ConnectAccountAsync(new AccountConnectionRequest(AccountProviderKind.Google, true, false, false));
            var cConn = await router.ConnectAccountAsync(new AccountConnectionRequest(FakeSecondaryProvider, true, false, false));
            Assert.IsTrue(gConn.IsSuccess);
            Assert.IsTrue(cConn.IsSuccess);

            Assert.IsTrue(router.TryParseClientSecretsJson(FakeSecondaryProvider, "custom-secret", out var cid, out _));
            Assert.AreEqual("custom-client-id", cid);

            var reports = await router.SyncAllAccountsAsync();
            Assert.HasCount(2, reports);
            CollectionAssert.Contains(reports.Select(r => r.AccountId).ToArray(), gConn.Value!.Id);
            CollectionAssert.Contains(reports.Select(r => r.AccountId).ToArray(), cConn.Value!.Id);
            CollectionAssert.Contains(secondary.SyncedAccounts, cConn.Value!.Id);

            var overview = await router.BuildAuditOverviewAsync();
            Assert.IsTrue(overview.HasConnectedAccounts);
            Assert.IsTrue(overview.ModuleRows.Any(m =>
                m.Domain == SyncAuditDomainKind.Contact &&
                m.ActiveAccountsLabel.Contains("custom@example.com", StringComparison.Ordinal)));
            Assert.Contains("Custom provider synced", overview.LastGlobalSyncSummary);
        }
        finally
        {
            session.CloseVault();
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
