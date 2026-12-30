using MeridianDesk.Core.Common;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Sync;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.Sync;

/// <summary>
/// Routes multi-account sync, audit, conflict resolution, and deletion requests to the registered
/// <see cref="IAccountProviderIntegration"/> matching each account's <see cref="AccountProviderKind"/>.
/// </summary>
public sealed class AccountSyncRouter : IAccountSyncService
{
    private readonly IVaultSession _vaultSession;
    private readonly AccountOperationCoordinator _operationCoordinator;
    private readonly IReadOnlyDictionary<AccountProviderKind, IAccountProviderIntegration> _providers;

    public AccountSyncRouter(
        IVaultSession vaultSession,
        IEnumerable<IAccountProviderIntegration> providers,
        AccountOperationCoordinator? operationCoordinator = null)
    {
        _vaultSession = vaultSession;
        _operationCoordinator = operationCoordinator ?? new AccountOperationCoordinator();
        _providers = providers.ToDictionary(p => p.Provider);
    }

    public bool TryParseClientSecretsJson(
        AccountProviderKind provider,
        string json,
        out string clientId,
        out string? clientSecret)
    {
        if (_providers.TryGetValue(provider, out var integration))
        {
            return integration.TryParseClientSecretsJson(json, out clientId, out clientSecret);
        }
        clientId = string.Empty;
        clientSecret = null;
        return false;
    }

    public Task<Result<ConnectedAccount>> ConnectAccountAsync(
        AccountConnectionRequest request,
        CancellationToken cancellationToken = default) =>
        GetProvider(request.Provider).ConnectAccountAsync(request, cancellationToken);

    public Task RemoveOAuthCredentialsAsync(
        AccountProviderKind provider = AccountProviderKind.Google,
        CancellationToken cancellationToken = default) =>
        GetProvider(provider).RemoveOAuthCredentialsAsync(cancellationToken);

    public Task<IReadOnlyList<AccountSyncReport>> SyncAllAccountsAsync(CancellationToken cancellationToken = default) =>
        RunAllAccountsAsync(pullOnly: false, domainFilter: null, cancellationToken);

    public Task<IReadOnlyList<AccountSyncReport>> SyncDomainAsync(
        SyncAuditDomainKind domain,
        CancellationToken cancellationToken = default) =>
        RunAllAccountsAsync(pullOnly: false, domainFilter: domain, cancellationToken);

    public Task<IReadOnlyList<AccountSyncReport>> CheckCloudUpdatesOnlyAsync(CancellationToken cancellationToken = default) =>
        RunAllAccountsAsync(pullOnly: true, domainFilter: null, cancellationToken);

    public async Task<AccountSyncReport> SyncSingleAccountAsync(Guid accountId, CancellationToken cancellationToken = default) =>
        await (await ResolveProviderForAccountAsync(accountId, cancellationToken))
            .SyncSingleAccountAsync(accountId, cancellationToken);

    public async Task<AccountSyncReport> SyncDomainForAccountAsync(
        Guid accountId,
        SyncAuditDomainKind domain,
        CancellationToken cancellationToken = default) =>
        await (await ResolveProviderForAccountAsync(accountId, cancellationToken))
            .SyncDomainForAccountAsync(accountId, domain, cancellationToken);

    public async Task<AccountSyncReport> CheckAccountCloudUpdatesOnlyAsync(
        Guid accountId,
        CancellationToken cancellationToken = default) =>
        await (await ResolveProviderForAccountAsync(accountId, cancellationToken))
            .CheckAccountCloudUpdatesOnlyAsync(accountId, cancellationToken);

    public async Task<AccountSyncReport> SyncContactsForAccountAsync(
        Guid accountId,
        bool pushUnlinkedLocals = false,
        CancellationToken cancellationToken = default) =>
        await (await ResolveProviderForAccountAsync(accountId, cancellationToken))
            .SyncContactsForAccountAsync(accountId, pushUnlinkedLocals, cancellationToken);

    public async Task<SyncAuditOverview> BuildAuditOverviewAsync(CancellationToken cancellationToken = default)
    {
        List<AccountProviderKind> activeProviders;
        using (var db = _vaultSession.CreateDbContext())
        {
            activeProviders = await db.ConnectedAccounts
                .AsNoTracking()
                .Select(a => a.Provider)
                .Distinct()
                .ToListAsync(cancellationToken);
        }

        if (activeProviders.Count == 0)
        {
            if (_providers.TryGetValue(AccountProviderKind.Google, out var fallback))
            {
                return await fallback.BuildProviderAuditOverviewAsync(cancellationToken);
            }
            return new SyncAuditOverview(0, 0, 0, false, false, null, MeridianDesk.Core.Resources.Strings.SyncRouter_NoAccountConnected, [], []);
        }

        if (activeProviders.Count == 1 && _providers.TryGetValue(activeProviders[0], out var single))
        {
            return await single.BuildProviderAuditOverviewAsync(cancellationToken);
        }

        var overviews = new List<SyncAuditOverview>();
        foreach (var kind in activeProviders.OrderBy(k => (int)k))
        {
            if (_providers.TryGetValue(kind, out var integration))
            {
                overviews.Add(await integration.BuildProviderAuditOverviewAsync(cancellationToken));
            }
        }

        return MergeOverviews(overviews);
    }

    public async Task<SyncAuditOverview> BuildAuditOverviewAsync(Guid accountId, CancellationToken cancellationToken = default) =>
        await (await ResolveProviderForAccountAsync(accountId, cancellationToken))
            .BuildAuditOverviewAsync(accountId, cancellationToken);

    public Task<Result> ResolveConflictKeepLocalAsync(
        SyncAuditDomainKind domain,
        Guid entityId,
        Guid accountId,
        CancellationToken cancellationToken = default) =>
        ExecuteForAccountAsync(accountId, integration => integration.ResolveConflictKeepLocalAsync(domain, entityId, accountId, cancellationToken), cancellationToken);

    public Task<Result> ResolveConflictUseRemoteAsync(
        SyncAuditDomainKind domain,
        Guid entityId,
        Guid accountId,
        CancellationToken cancellationToken = default) =>
        ExecuteForAccountAsync(accountId, integration => integration.ResolveConflictUseRemoteAsync(domain, entityId, accountId, cancellationToken), cancellationToken);

    public Task<Result> ResolveConflictMergeAsync(
        SyncAuditDomainKind domain,
        Guid entityId,
        Guid accountId,
        CancellationToken cancellationToken = default) =>
        ExecuteForAccountAsync(accountId, integration => integration.ResolveConflictMergeAsync(domain, entityId, accountId, cancellationToken), cancellationToken);

    public Task<Result> RevertLocalChangesToBaseAsync(
        SyncAuditDomainKind domain,
        Guid entityId,
        Guid accountId,
        CancellationToken cancellationToken = default) =>
        ExecuteForAccountAsync(accountId, integration => integration.RevertLocalChangesToBaseAsync(domain, entityId, accountId, cancellationToken), cancellationToken);

    public async Task<Result> SetContactExcludeFromSyncAsync(
        Guid personId,
        bool exclude,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var integration = await ResolveProviderForRecordAsync(SyncAuditDomainKind.Contact, personId, null, cancellationToken);
            return await integration.SetContactExcludeFromSyncAsync(personId, exclude, cancellationToken);
        }
        catch (Exception ex) when (ex is UserSafeException or UserSafeInvalidOperationException)
        {
            return Result.Fail(ex.Message);
        }
    }

    public Task<Result> PushSingleAuditEntryAsync(
        SyncAuditEntry entry,
        CancellationToken cancellationToken = default) =>
        ExecuteForAccountAsync(entry.ConnectedAccountId, integration => integration.PushSingleAuditEntryAsync(entry, cancellationToken), cancellationToken);

    private async Task<Result> ExecuteForAccountAsync(
        Guid accountId,
        Func<IAccountProviderIntegration, Task<Result>> action,
        CancellationToken cancellationToken)
    {
        try
        {
            var integration = await ResolveProviderForAccountAsync(accountId, cancellationToken);
            return await action(integration);
        }
        catch (Exception ex) when (ex is UserSafeException or UserSafeInvalidOperationException)
        {
            return Result.Fail(ex.Message);
        }
    }

    public async Task<RecordDeletionReview?> BeginRecordDeletionAsync(
        TransferRecordKind kind,
        Guid recordId,
        CancellationToken cancellationToken = default)
    {
        var domain = kind switch
        {
            TransferRecordKind.Contact => SyncAuditDomainKind.Contact,
            TransferRecordKind.Event => SyncAuditDomainKind.Event,
            _ => SyncAuditDomainKind.Task
        };
        var ownerAccountId = await FindRecordOwnerAccountIdAsync(domain, recordId, cancellationToken);
        if (!ownerAccountId.HasValue)
        {
            // Local records have no cloud owner and never dispatch to any provider.
            return null;
        }
        var integration = await ResolveProviderForAccountAsync(ownerAccountId.Value, cancellationToken);
        return await integration.BeginRecordDeletionAsync(kind, recordId, cancellationToken);
    }

    public async Task<RecordDeletionReview?> RefreshRecordDeletionAsync(
        Guid operationId,
        CancellationToken cancellationToken = default)
    {
        var integration = await ResolveProviderForDeletionOperationAsync(operationId, cancellationToken);
        return await integration.RefreshRecordDeletionAsync(operationId, cancellationToken);
    }

    public async Task<RecordDeletionReview?> AcceptRemoteVersionForDeletionAsync(
        Guid operationId,
        string confirmationFingerprint,
        CancellationToken cancellationToken = default)
    {
        var integration = await ResolveProviderForDeletionOperationAsync(operationId, cancellationToken);
        return await integration.AcceptRemoteVersionForDeletionAsync(operationId, confirmationFingerprint, cancellationToken);
    }

    public async Task<RecordDeletionReview?> ConfirmRecordDeletionAsync(
        Guid operationId,
        string confirmationFingerprint,
        CancellationToken cancellationToken = default)
    {
        var integration = await ResolveProviderForDeletionOperationAsync(operationId, cancellationToken);
        return await integration.ConfirmRecordDeletionAsync(operationId, confirmationFingerprint, cancellationToken);
    }

    public async Task CancelRecordDeletionAsync(Guid operationId, CancellationToken cancellationToken = default)
    {
        var integration = await ResolveProviderForDeletionOperationAsync(operationId, cancellationToken);
        await integration.CancelRecordDeletionAsync(operationId, cancellationToken);
    }

    public async Task<IReadOnlyList<PrivateVaultConflictAccount>> GetPrivateVaultConflictAccountsAsync(CancellationToken cancellationToken = default)
    {
        using var db = _vaultSession.CreateDbContext();
        return await (from state in db.PrivateVaultSyncStates.AsNoTracking()
                      join account in db.ConnectedAccounts.AsNoTracking() on state.ConnectedAccountId equals account.Id
                      where state.ConflictSummary != null
                      orderby account.Email
                      select new PrivateVaultConflictAccount(account.Id, account.Email, state.ConflictSummary!))
            .ToListAsync(cancellationToken);
    }

    public async Task<PrivateVaultConflictPreview> GetPrivateVaultConflictPreviewAsync(
        Guid accountId,
        CancellationToken cancellationToken = default) =>
        await (await ResolveProviderForAccountAsync(accountId, cancellationToken))
            .GetPrivateVaultConflictPreviewAsync(accountId, cancellationToken);

    public async Task<PrivateVaultStatus> GetPrivateVaultStatusAsync(
        Guid accountId,
        CancellationToken cancellationToken = default) =>
        await (await ResolveProviderForAccountAsync(accountId, cancellationToken))
            .GetPrivateVaultStatusAsync(accountId, cancellationToken);

    public async Task<PrivateVaultInspectionReport> InspectPrivateVaultAsync(
        Guid accountId,
        CancellationToken cancellationToken = default) =>
        await (await ResolveProviderForAccountAsync(accountId, cancellationToken))
            .InspectPrivateVaultAsync(accountId, cancellationToken);

    public async Task<ManualCloudBackupInfo> CreateManualCloudBackupAsync(
        Guid accountId,
        CancellationToken cancellationToken = default) =>
        await (await ResolveProviderForAccountAsync(accountId, cancellationToken))
            .CreateManualCloudBackupAsync(accountId, cancellationToken);

    public async Task<IReadOnlyList<ManualCloudBackupInfo>> ListManualCloudBackupsAsync(
        Guid accountId,
        CancellationToken cancellationToken = default) =>
        await (await ResolveProviderForAccountAsync(accountId, cancellationToken))
            .ListManualCloudBackupsAsync(accountId, cancellationToken);

    public async Task<bool> DeleteManualCloudBackupAsync(
        Guid accountId,
        string backupId,
        CancellationToken cancellationToken = default) =>
        await (await ResolveProviderForAccountAsync(accountId, cancellationToken))
            .DeleteManualCloudBackupAsync(accountId, backupId, cancellationToken);

    public async Task<ManualCloudBackupRestorePreview> PreviewManualCloudBackupRestoreAsync(
        Guid accountId,
        string backupId,
        CancellationToken cancellationToken = default) =>
        await (await ResolveProviderForAccountAsync(accountId, cancellationToken))
            .PreviewManualCloudBackupRestoreAsync(accountId, backupId, cancellationToken);

    public async Task<PrivateVaultSyncResult> RestoreManualCloudBackupLocallyAsync(
        Guid accountId,
        string backupId,
        CancellationToken cancellationToken = default) =>
        await (await ResolveProviderForAccountAsync(accountId, cancellationToken))
            .RestoreManualCloudBackupLocallyAsync(accountId, backupId, cancellationToken);

    public async Task<ManualCloudBackupPromoteResult> PromoteManualCloudBackupToActiveAsync(
        Guid accountId,
        string backupId,
        CancellationToken cancellationToken = default) =>
        await (await ResolveProviderForAccountAsync(accountId, cancellationToken))
            .PromoteManualCloudBackupToActiveAsync(accountId, backupId, cancellationToken);

    public async Task<DriveDeletionPreview> PreviewFullDriveDeletionAsync(
        Guid accountId,
        CancellationToken cancellationToken = default) =>
        await (await ResolveProviderForAccountAsync(accountId, cancellationToken))
            .PreviewFullDriveDeletionAsync(accountId, cancellationToken);

    public async Task<DriveDeletionResult> DeleteAllMeridianDriveDataAsync(
        Guid accountId,
        string typedConfirmationPhrase,
        CancellationToken cancellationToken = default) =>
        await (await ResolveProviderForAccountAsync(accountId, cancellationToken))
            .DeleteAllMeridianDriveDataAsync(accountId, typedConfirmationPhrase, cancellationToken);

    public async Task<PrivateVaultSyncResult> SyncPrivateVaultNowAsync(
        Guid accountId,
        CancellationToken cancellationToken = default) =>
        await (await ResolveProviderForAccountAsync(accountId, cancellationToken))
            .SyncPrivateVaultNowAsync(accountId, cancellationToken);

    public async Task<int> ResolvePrivateVaultConflictsAsync(
        Guid accountId,
        IReadOnlyDictionary<string, string> selections,
        CancellationToken cancellationToken = default) =>
        await (await ResolveProviderForAccountAsync(accountId, cancellationToken))
            .ResolvePrivateVaultConflictsAsync(accountId, selections, cancellationToken);

    private async Task<IReadOnlyList<AccountSyncReport>> RunAllAccountsAsync(
        bool pullOnly,
        SyncAuditDomainKind? domainFilter,
        CancellationToken cancellationToken)
    {
        List<(Guid Id, AccountProviderKind Provider)> accounts;
        using (var db = _vaultSession.CreateDbContext())
        {
            accounts = await db.ConnectedAccounts
                .AsNoTracking()
                .OrderBy(a => a.Email)
                .Select(a => new ValueTuple<Guid, AccountProviderKind>(a.Id, a.Provider))
                .ToListAsync(cancellationToken);
        }

        if (accounts.Count == 0)
            return [];

        await using var accountOperations = await _operationCoordinator
            .AcquireAsync(accounts.Select(a => a.Id), cancellationToken);

        if (!pullOnly)
        {
            var preflight = new List<AccountSyncReport>(accounts.Count);
            foreach (var (id, provider) in accounts)
            {
                if (_providers.TryGetValue(provider, out var integration))
                {
                    preflight.Add(await integration.SyncSingleAccountUnderLockAsync(id, pullOnly: true, domainFilter, cancellationToken));
                }
            }
            if (preflight.Any(r => r.ErrorMessage is not null || r.BlockedByConflicts || r.Status != AccountStatus.Active))
            {
                return preflight;
            }

            var outbound = new List<AccountSyncReport>(accounts.Count);
            foreach (var (id, provider) in accounts)
            {
                if (_providers.TryGetValue(provider, out var integration))
                {
                    outbound.Add(await integration.SyncSingleAccountUnderLockAsync(id, pullOnly: false, domainFilter, cancellationToken));
                }
            }
            return outbound;
        }

        var reports = new List<AccountSyncReport>(accounts.Count);
        foreach (var (id, provider) in accounts)
        {
            if (_providers.TryGetValue(provider, out var integration))
            {
                reports.Add(await integration.SyncSingleAccountUnderLockAsync(id, pullOnly: true, domainFilter, cancellationToken));
            }
        }
        return reports;
    }

    private IAccountProviderIntegration GetProvider(AccountProviderKind provider)
    {
        if (_providers.TryGetValue(provider, out var integration))
            return integration;
        throw new InvalidOperationException(MeridianDesk.Core.Resources.Strings.Format(MeridianDesk.Core.Resources.Strings.SyncRouter_ProviderNotRegistered, provider));
    }

    private async Task<IAccountProviderIntegration> ResolveProviderForAccountAsync(
        Guid accountId,
        CancellationToken cancellationToken)
    {
        using var db = _vaultSession.CreateDbContext();
        var provider = await db.ConnectedAccounts.AsNoTracking()
            .Where(a => a.Id == accountId)
            .Select(a => (AccountProviderKind?)a.Provider)
            .FirstOrDefaultAsync(cancellationToken);
        if (!provider.HasValue)
        {
            throw new UserSafeInvalidOperationException(MeridianDesk.Core.Resources.Strings.SyncRouter_AccountNotFound);
        }
        return GetProvider(provider.Value);
    }

    private async Task<Guid?> FindRecordOwnerAccountIdAsync(
        SyncAuditDomainKind domain,
        Guid entityId,
        CancellationToken cancellationToken)
    {
        using var db = _vaultSession.CreateDbContext();
        return domain switch
        {
            SyncAuditDomainKind.Contact => await db.People.AsNoTracking().Where(p => p.Id == entityId).Select(p => p.OwnerAccountId).FirstOrDefaultAsync(cancellationToken),
            SyncAuditDomainKind.Event => await db.ScheduleEvents.AsNoTracking().Where(e => e.Id == entityId).Select(e => e.OwnerAccountId).FirstOrDefaultAsync(cancellationToken),
            SyncAuditDomainKind.Task => await db.TodoTasks.AsNoTracking().Where(t => t.Id == entityId).Select(t => t.OwnerAccountId).FirstOrDefaultAsync(cancellationToken),
            _ => null
        };
    }

    private async Task<IAccountProviderIntegration> ResolveProviderForRecordAsync(
        SyncAuditDomainKind domain,
        Guid entityId,
        Guid? explicitAccountId,
        CancellationToken cancellationToken)
    {
        if (explicitAccountId.HasValue)
        {
            return await ResolveProviderForAccountAsync(explicitAccountId.Value, cancellationToken);
        }

        var ownerAccountId = await FindRecordOwnerAccountIdAsync(domain, entityId, cancellationToken);
        if (ownerAccountId.HasValue)
        {
            return await ResolveProviderForAccountAsync(ownerAccountId.Value, cancellationToken);
        }
        throw new UserSafeInvalidOperationException(MeridianDesk.Core.Resources.Strings.SyncRouter_OrphanRecordCannotSync);
    }

    private async Task<IAccountProviderIntegration> ResolveProviderForDeletionOperationAsync(
        Guid operationId,
        CancellationToken cancellationToken)
    {
        using var db = _vaultSession.CreateDbContext();
        var accountId = await db.GoogleRecordDeletionOperations.AsNoTracking()
            .Where(o => o.Id == operationId)
            .Select(o => (Guid?)o.ConnectedAccountId)
            .FirstOrDefaultAsync(cancellationToken);
        if (!accountId.HasValue)
        {
            throw new UserSafeInvalidOperationException(MeridianDesk.Core.Resources.Strings.SyncRouter_DeletionOperationNotFound);
        }
        return await ResolveProviderForAccountAsync(accountId.Value, cancellationToken);
    }

    private static SyncAuditOverview MergeOverviews(IReadOnlyList<SyncAuditOverview> overviews)
    {
        if (overviews.Count == 1)
            return overviews[0];
        var entries = overviews.SelectMany(o => o.Entries).ToList();
        var mergedModules = overviews
            .SelectMany(o => o.ModuleRows)
            .GroupBy(m => m.Domain)
            .Select(g => new SyncModulePublicSummary(
                g.Key,
                g.First().ModuleName,
                string.Join(", ", g.Select(x => x.ActiveAccountsLabel).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct()),
                g.Sum(x => x.PendingCreateCount),
                g.Sum(x => x.PendingUpdateCount),
                g.Sum(x => x.PendingDeleteCount),
                g.Sum(x => x.TotalReadyToPush),
                g.Sum(x => x.ConflictCount),
                g.Sum(x => x.SyncedCount),
                g.Any(x => x.IsServiceEnabled)))
            .ToList();
        return new SyncAuditOverview(
            overviews.Sum(o => o.TotalReadyToPush),
            overviews.Sum(o => o.TotalConflicts),
            overviews.Sum(o => o.TotalSynced),
            overviews.Any(o => o.HasConnectedAccounts),
            overviews.Any(o => o.IsSyncBlocked),
            overviews.Select(o => o.BlockReason).FirstOrDefault(r => !string.IsNullOrWhiteSpace(r)),
            string.Join(" | ", overviews.Select(o => o.LastGlobalSyncSummary).Where(s => !string.IsNullOrWhiteSpace(s))),
            mergedModules,
            entries);
    }
}
