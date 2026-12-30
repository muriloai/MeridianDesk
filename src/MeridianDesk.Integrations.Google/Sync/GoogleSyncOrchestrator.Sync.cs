using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MeridianDesk.Core.Alerts;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Sync;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Sync;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Integrations.Google;

public sealed partial class GoogleSyncOrchestrator
{
    Task<AccountSyncReport> IAccountSyncProvider.SyncContactsForAccountAsync(
        Guid accountId,
        bool pushUnlinkedLocals,
        CancellationToken cancellationToken) =>
        SyncContactsForAccountAsync(accountId, specificPersonIds: null, pushPending: true, pullFromGoogle: true, cancellationToken);

    public Task<AccountSyncReport> SyncSingleAccountUnderLockAsync(
        Guid accountId,
        bool pullOnly,
        SyncAuditDomainKind? domainFilter = null,
        CancellationToken cancellationToken = default) =>
        SyncSingleAccountInternalAsync(accountId, pullOnly, pushUnlinkedLocals: false, domainFilter, cancellationToken);

    public async Task<IReadOnlyList<AccountSyncReport>> SyncAllAccountsAsync(CancellationToken cancellationToken = default) =>
        await RunAllAccountsAsync(pullOnly: false, pushUnlinkedLocals: false, domainFilter: null, cancellationToken);

    public async Task<IReadOnlyList<AccountSyncReport>> SyncDomainAsync(
        SyncAuditDomainKind domain,
        CancellationToken cancellationToken = default) =>
        await RunAllAccountsAsync(pullOnly: false, pushUnlinkedLocals: false, domainFilter: domain, cancellationToken);

    public async Task<IReadOnlyList<AccountSyncReport>> CheckCloudUpdatesOnlyAsync(CancellationToken cancellationToken = default) =>
        await RunAllAccountsAsync(pullOnly: true, pushUnlinkedLocals: false, domainFilter: null, cancellationToken);

    private async Task<IReadOnlyList<AccountSyncReport>> RunAllAccountsAsync(
        bool pullOnly,
        bool pushUnlinkedLocals,
        SyncAuditDomainKind? domainFilter,
        CancellationToken cancellationToken)
    {
        List<Guid> accountIds;
        using (var db = vaultSession.CreateDbContext())
        {
            accountIds = await db.ConnectedAccounts
                .AsNoTracking()
                .Where(a => a.Provider == AccountProviderKind.Google)
                .Select(a => a.Id)
                .ToListAsync(cancellationToken);
        }

        await using var accountOperations = await _operationCoordinator
            .AcquireAsync(accountIds, cancellationToken);

        if (!pullOnly)
        {
            // Bring every enabled account current before the first outbound operation. A failed
            // receive or unresolved conflict anywhere blocks the outbound phase for all accounts.
            var preflight = new List<AccountSyncReport>(accountIds.Count);
            foreach (var id in accountIds)
            {
                preflight.Add(await SyncSingleAccountInternalAsync(id, pullOnly: true, pushUnlinkedLocals: false, domainFilter, cancellationToken));
            }
            if (preflight.Any(r => r.ErrorMessage is not null || r.BlockedByConflicts || r.Status != AccountStatus.Active))
            {
                return preflight;
            }

            var outbound = new List<AccountSyncReport>(accountIds.Count);
            foreach (var id in accountIds)
            {
                // This second receive is a cheap cursor check and preserves SyncSingle's safety
                // contract if the remote changed between preflight and send.
                outbound.Add(await SyncSingleAccountInternalAsync(id, pullOnly: false, pushUnlinkedLocals: false, domainFilter, cancellationToken));
            }
            return outbound;
        }

        var reports = new List<AccountSyncReport>(accountIds.Count);
        foreach (var id in accountIds)
        {
            reports.Add(await SyncSingleAccountInternalAsync(id, pullOnly, pushUnlinkedLocals, domainFilter, cancellationToken));
        }
        return reports;
    }

    public async Task<AccountSyncReport> SyncSingleAccountAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        await using var accountOperation = await _operationCoordinator
            .AcquireAsync([accountId], cancellationToken);
        return await SyncSingleAccountInternalAsync(accountId, pullOnly: false, pushUnlinkedLocals: false, domainFilter: null, cancellationToken);
    }

    public async Task<PrivateVaultConflictPreview> GetPrivateVaultConflictPreviewAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        if (privateVaultSync is null)
            throw new UserSafeInvalidOperationException(Strings.Sync_PrivateVaultAuditUnavailable);
        await using var accountOperation = await _operationCoordinator
            .AcquireAsync([accountId], cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var account = await db.ConnectedAccounts.FirstOrDefaultAsync(item => item.Id == accountId, cancellationToken)
            ?? throw new UserSafeInvalidOperationException(Strings.PrivateVault_GoogleAccountNotFound);
        var accessToken = await EnsureValidAccessTokenAsync(account, cancellationToken);
        return await privateVaultSync.GetMultiHeadConflictPreviewAsync(db, account, accessToken, cancellationToken);
    }

    public async Task<IReadOnlyList<PrivateVaultConflictAccount>> GetPrivateVaultConflictAccountsAsync(CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        return await (from state in db.PrivateVaultSyncStates.AsNoTracking()
                      join account in db.ConnectedAccounts.AsNoTracking() on state.ConnectedAccountId equals account.Id
                      where state.ConflictSummary != null
                      orderby account.Email
                      select new PrivateVaultConflictAccount(account.Id, account.Email, state.ConflictSummary!))
            .ToListAsync(cancellationToken);
    }

    public async Task<PrivateVaultStatus> GetPrivateVaultStatusAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        if (privateVaultSync is null)
            throw new UserSafeInvalidOperationException(Strings.Sync_PrivateVaultStateUnavailable);
        await using var accountOperation = await _operationCoordinator
            .AcquireAsync([accountId], cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var account = await db.ConnectedAccounts.FirstOrDefaultAsync(item => item.Id == accountId, cancellationToken)
            ?? throw new UserSafeInvalidOperationException(Strings.PrivateVault_GoogleAccountNotFound);
        if (!account.EnableMeridianDataBackup || !account.GrantedScopes.Contains("drive.appdata", StringComparison.OrdinalIgnoreCase))
            return await privateVaultSync.GetStatusAsync(db, account, string.Empty, cancellationToken);
        var accessToken = await EnsureValidAccessTokenAsync(account, cancellationToken);
        return await privateVaultSync.GetStatusAsync(db, account, accessToken, cancellationToken);
    }

    public async Task<PrivateVaultInspectionReport> InspectPrivateVaultAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        if (privateVaultSync is null)
            throw new UserSafeInvalidOperationException(Strings.Sync_PrivateVaultStateUnavailable);
        await using var accountOperation = await _operationCoordinator
            .AcquireAsync([accountId], cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var account = await db.ConnectedAccounts.AsNoTracking().FirstOrDefaultAsync(item => item.Id == accountId, cancellationToken)
            ?? throw new UserSafeInvalidOperationException(Strings.PrivateVault_GoogleAccountNotFound);
        if (!account.EnableMeridianDataBackup || !account.GrantedScopes.Contains("drive.appdata", StringComparison.OrdinalIgnoreCase))
            return await privateVaultSync.InspectRemoteAsync(db, account, string.Empty, cancellationToken);
        var accessToken = await EnsureValidAccessTokenAsync(account, cancellationToken);
        return await privateVaultSync.InspectRemoteAsync(db, account, accessToken, cancellationToken);
    }

    public async Task<ManualCloudBackupInfo> CreateManualCloudBackupAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        if (privateVaultSync is null)
            throw new UserSafeInvalidOperationException(Strings.Sync_PrivateVaultSyncUnavailable);
        await using var accountOperation = await _operationCoordinator.AcquireAsync([accountId], cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var account = await db.ConnectedAccounts.AsNoTracking().FirstOrDefaultAsync(item => item.Id == accountId, cancellationToken)
            ?? throw new UserSafeInvalidOperationException(Strings.PrivateVault_GoogleAccountNotFound);
        var accessToken = await EnsureValidAccessTokenAsync(account, cancellationToken);
        return await privateVaultSync.CreateManualCloudBackupAsync(db, account, accessToken, cancellationToken);
    }

    public async Task<IReadOnlyList<ManualCloudBackupInfo>> ListManualCloudBackupsAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        if (privateVaultSync is null)
            throw new UserSafeInvalidOperationException(Strings.Sync_PrivateVaultStateUnavailable);
        await using var accountOperation = await _operationCoordinator.AcquireAsync([accountId], cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var account = await db.ConnectedAccounts.AsNoTracking().FirstOrDefaultAsync(item => item.Id == accountId, cancellationToken)
            ?? throw new UserSafeInvalidOperationException(Strings.PrivateVault_GoogleAccountNotFound);
        var accessToken = await EnsureValidAccessTokenAsync(account, cancellationToken);
        return await privateVaultSync.ListManualCloudBackupsAsync(account, accessToken, cancellationToken);
    }

    public async Task<bool> DeleteManualCloudBackupAsync(Guid accountId, string backupId, CancellationToken cancellationToken = default)
    {
        if (privateVaultSync is null)
            throw new UserSafeInvalidOperationException(Strings.Sync_PrivateVaultSyncUnavailable);
        await using var accountOperation = await _operationCoordinator.AcquireAsync([accountId], cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var account = await db.ConnectedAccounts.AsNoTracking().FirstOrDefaultAsync(item => item.Id == accountId, cancellationToken)
            ?? throw new UserSafeInvalidOperationException(Strings.PrivateVault_GoogleAccountNotFound);
        var accessToken = await EnsureValidAccessTokenAsync(account, cancellationToken);
        return await privateVaultSync.DeleteManualCloudBackupAsync(account, accessToken, backupId, cancellationToken);
    }

    public async Task<ManualCloudBackupRestorePreview> PreviewManualCloudBackupRestoreAsync(Guid accountId, string backupId, CancellationToken cancellationToken = default)
    {
        if (privateVaultSync is null)
            throw new UserSafeInvalidOperationException(Strings.Sync_PrivateVaultStateUnavailable);
        await using var accountOperation = await _operationCoordinator.AcquireAsync([accountId], cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var account = await db.ConnectedAccounts.AsNoTracking().FirstOrDefaultAsync(item => item.Id == accountId, cancellationToken)
            ?? throw new UserSafeInvalidOperationException(Strings.PrivateVault_GoogleAccountNotFound);
        var accessToken = await EnsureValidAccessTokenAsync(account, cancellationToken);
        return await privateVaultSync.PreviewManualCloudBackupRestoreAsync(db, account, accessToken, backupId, cancellationToken);
    }

    public async Task<PrivateVaultSyncResult> RestoreManualCloudBackupLocallyAsync(Guid accountId, string backupId, CancellationToken cancellationToken = default)
    {
        if (privateVaultSync is null)
            throw new UserSafeInvalidOperationException(Strings.Sync_PrivateVaultSyncUnavailable);
        await using var accountOperation = await _operationCoordinator.AcquireAsync([accountId], cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var account = await db.ConnectedAccounts.FirstOrDefaultAsync(item => item.Id == accountId, cancellationToken)
            ?? throw new UserSafeInvalidOperationException(Strings.PrivateVault_GoogleAccountNotFound);
        var accessToken = await EnsureValidAccessTokenAsync(account, cancellationToken);
        return await privateVaultSync.RestoreManualCloudBackupLocallyAsync(db, account, accessToken, backupId, cancellationToken);
    }

    public async Task<ManualCloudBackupPromoteResult> PromoteManualCloudBackupToActiveAsync(Guid accountId, string backupId, CancellationToken cancellationToken = default)
    {
        if (privateVaultSync is null)
            throw new UserSafeInvalidOperationException(Strings.Sync_PrivateVaultSyncUnavailable);
        await using var accountOperation = await _operationCoordinator.AcquireAsync([accountId], cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var account = await db.ConnectedAccounts.FirstOrDefaultAsync(item => item.Id == accountId, cancellationToken)
            ?? throw new UserSafeInvalidOperationException(Strings.PrivateVault_GoogleAccountNotFound);
        var accessToken = await EnsureValidAccessTokenAsync(account, cancellationToken);
        return await privateVaultSync.PromoteManualCloudBackupToActiveAsync(db, account, accessToken, backupId, cancellationToken);
    }

    public async Task<DriveDeletionPreview> PreviewFullDriveDeletionAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        if (privateVaultSync is null)
            throw new UserSafeInvalidOperationException(Strings.Sync_PrivateVaultStateUnavailable);
        await using var accountOperation = await _operationCoordinator.AcquireAsync([accountId], cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var account = await db.ConnectedAccounts.AsNoTracking().FirstOrDefaultAsync(item => item.Id == accountId, cancellationToken)
            ?? throw new UserSafeInvalidOperationException(Strings.PrivateVault_GoogleAccountNotFound);
        var accessToken = await EnsureValidAccessTokenAsync(account, cancellationToken);
        return await privateVaultSync.PreviewFullDriveDeletionAsync(account, accessToken, cancellationToken);
    }

    public async Task<DriveDeletionResult> DeleteAllMeridianDriveDataAsync(Guid accountId, string typedConfirmationPhrase, CancellationToken cancellationToken = default)
    {
        if (privateVaultSync is null)
            throw new UserSafeInvalidOperationException(Strings.Sync_PrivateVaultSyncUnavailable);
        await using var accountOperation = await _operationCoordinator.AcquireAsync([accountId], cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var account = await db.ConnectedAccounts.FirstOrDefaultAsync(item => item.Id == accountId, cancellationToken)
            ?? throw new UserSafeInvalidOperationException(Strings.PrivateVault_GoogleAccountNotFound);
        var accessToken = await EnsureValidAccessTokenAsync(account, cancellationToken);
        return await privateVaultSync.DeleteAllMeridianDriveDataAsync(db, account, accessToken, typedConfirmationPhrase, cancellationToken);
    }

    public async Task<PrivateVaultSyncResult> SyncPrivateVaultNowAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        if (privateVaultSync is null)
            throw new UserSafeInvalidOperationException(Strings.Sync_PrivateVaultSyncUnavailable);
        await using var accountOperation = await _operationCoordinator.AcquireAsync([accountId], cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var account = await db.ConnectedAccounts.FirstOrDefaultAsync(item => item.Id == accountId, cancellationToken)
            ?? throw new UserSafeInvalidOperationException(Strings.PrivateVault_GoogleAccountNotFound);
        if (!account.EnableMeridianDataBackup)
            return new PrivateVaultSyncResult(0, 0, [], Strings.Sync_PrivateVaultDisabledOnAccount);
        if (await db.RecordTransferOperations.AnyAsync(operation =>
                (operation.SourceAccountId == accountId || operation.DestinationAccountId == accountId) &&
                operation.State != TransferOperationState.Completed && operation.State != TransferOperationState.Cancelled,
                cancellationToken))
            return new PrivateVaultSyncResult(0, 0, [], Strings.Sync_CompleteTransfersBeforePrivateVault);
        var accessToken = await EnsureValidAccessTokenAsync(account, cancellationToken);
        return await privateVaultSync.SyncAsync(db, account, accessToken, allowUpload: true, cancellationToken);
    }

    public async Task<int> ResolvePrivateVaultConflictsAsync(
        Guid accountId, IReadOnlyDictionary<string, string> selections, CancellationToken cancellationToken = default)
    {
        if (privateVaultSync is null)
            throw new UserSafeInvalidOperationException(Strings.Sync_PrivateVaultResolveUnavailable);
        await using var accountOperation = await _operationCoordinator
            .AcquireAsync([accountId], cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var account = await db.ConnectedAccounts.FirstOrDefaultAsync(item => item.Id == accountId, cancellationToken)
            ?? throw new UserSafeInvalidOperationException(Strings.PrivateVault_GoogleAccountNotFound);
        if (await db.RecordTransferOperations.AnyAsync(operation =>
                (operation.SourceAccountId == accountId || operation.DestinationAccountId == accountId) &&
                operation.State != TransferOperationState.Completed && operation.State != TransferOperationState.Cancelled,
                cancellationToken))
            throw new UserSafeInvalidOperationException(Strings.Sync_ResolveTransferBeforePrivateConflicts);
        var accessToken = await EnsureValidAccessTokenAsync(account, cancellationToken);
        return await privateVaultSync.ResolveMultiHeadConflictsAsync(db, account, accessToken, selections, cancellationToken);
    }

    public async Task<AccountSyncReport> SyncDomainForAccountAsync(
        Guid accountId,
        SyncAuditDomainKind domain,
        CancellationToken cancellationToken = default)
    {
        await using var accountOperation = await _operationCoordinator
            .AcquireAsync([accountId], cancellationToken);
        return await SyncSingleAccountInternalAsync(accountId, pullOnly: false, pushUnlinkedLocals: false, domainFilter: domain, cancellationToken);
    }

    public async Task<AccountSyncReport> CheckAccountCloudUpdatesOnlyAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        await using var accountOperation = await _operationCoordinator
            .AcquireAsync([accountId], cancellationToken);
        return await SyncSingleAccountInternalAsync(accountId, pullOnly: true, pushUnlinkedLocals: false, domainFilter: null, cancellationToken);
    }

    private async Task<AccountSyncReport> SyncSingleAccountInternalAsync(
        Guid accountId,
        bool pullOnly,
        bool pushUnlinkedLocals,
        SyncAuditDomainKind? domainFilter,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        using var db = vaultSession.CreateDbContext();
        var account = await db.ConnectedAccounts.FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken);
        if (account is null)
        {
            return new AccountSyncReport(accountId, "", 0, 0, 0, 0, 0, AccountStatus.Revoked, Strings.Sync_AccountNotFound);
        }

        var outboxCount = 0;
        var contactsCount = 0;
        var eventsCount = 0;
        var tasksCount = 0;
        var newlyFlaggedConflicts = 0;
        PrivateVaultSyncResult? privateVaultResult = null;

        var isContactsEnabledForAccount =
            (domainFilter is null or SyncAuditDomainKind.Contact) &&
            account.EnableContactsSync &&
            HasScopeOrEmpty(account.GrantedScopes, "contacts");
        var isCalendarEnabledForAccount =
            (domainFilter is null or SyncAuditDomainKind.Event) &&
            account.EnableCalendarSync &&
            HasScopeOrEmpty(account.GrantedScopes, "calendar");
        var isTasksEnabledForAccount =
            (domainFilter is null or SyncAuditDomainKind.Task) &&
            account.EnableTasksSync &&
            HasScopeOrEmpty(account.GrantedScopes, "tasks");
        var isPrivateBackupEnabledForAccount = domainFilter is null && privateVaultSync is not null &&
            account.EnableMeridianDataBackup &&
            account.GrantedScopes.Contains("drive.appdata", StringComparison.OrdinalIgnoreCase);

        var selectedDomainIsEnabled = domainFilter switch
        {
            SyncAuditDomainKind.Contact => isContactsEnabledForAccount,
            SyncAuditDomainKind.Event => isCalendarEnabledForAccount,
            SyncAuditDomainKind.Task => isTasksEnabledForAccount,
            null => true,
            _ => false
        };
        if (domainFilter.HasValue && !selectedDomainIsEnabled)
        {
            return new AccountSyncReport(account.Id, account.Email, 0, 0, 0, 0, 0, AccountStatus.Active,
                Strings.Format(Strings.Sync_DomainDisabledForAccount, domainFilter.Value));
        }

        if (!isContactsEnabledForAccount && !isCalendarEnabledForAccount && !isTasksEnabledForAccount && !isPrivateBackupEnabledForAccount)
        {
            return new AccountSyncReport(account.Id, account.Email, 0, 0, 0, 0, 0, AccountStatus.Active,
                Strings.Sync_NoGoogleServicesEnabled);
        }

        try
        {
            var accessToken = await EnsureValidAccessTokenAsync(account, cancellationToken);

            var activeTransferOperations = await db.RecordTransferOperations
                .Where(operation => (operation.SourceAccountId == account.Id || operation.DestinationAccountId == account.Id) &&
                                    operation.State != TransferOperationState.Completed && operation.State != TransferOperationState.Cancelled)
                .ToListAsync(cancellationToken);

            // 1. PULL FIRST (detect remote changes & 3-way conflicts BEFORE pushing anything)
            if (isContactsEnabledForAccount)
            {
                var peopleRes = await syncPort.FetchContactsAsync(accessToken, account.PeopleSyncToken, cancellationToken);
                if (peopleRes.SyncTokenExpired)
                {
                    account.PeopleSyncToken = null;
                    peopleRes = await syncPort.FetchContactsAsync(accessToken, null, cancellationToken);
                }

                foreach (var remote in peopleRes.Items)
                {
                    if (remote.IsDeleted)
                    {
                        if (await ApplyRemoteContactDeletionAsync(db, account, activeTransferOperations, remote, now, cancellationToken))
                            newlyFlaggedConflicts++;
                        contactsCount++;
                        continue;
                    }
                    var transferResult = await HandleTransferredContactPullAsync(db, account, activeTransferOperations, remote, now, cancellationToken);
                    if (transferResult.Handled)
                    {
                        if (transferResult.Conflict)
                            newlyFlaggedConflicts++;
                        contactsCount++;
                        continue;
                    }
                    var conflict = await ReconcileRemoteContactAsync(db, account, remote, now, cancellationToken);
                    if (conflict)
                        newlyFlaggedConflicts++;
                    contactsCount++;
                }
                account.PeopleSyncToken = peopleRes.NextSyncToken ?? account.PeopleSyncToken;
            }

            if (isCalendarEnabledForAccount)
            {
                var remoteCalendars = await syncPort.ListCalendarsAsync(accessToken, cancellationToken);
                foreach (var rc in remoteCalendars)
                {
                    var cal = await db.CalendarSources.FirstOrDefaultAsync(
                        c => c.ConnectedAccountId == account.Id && c.ExternalCalendarId == rc.ExternalCalendarId,
                        cancellationToken);

                    if (cal is null)
                    {
                        cal = new CalendarSource
                        {
                            ConnectedAccountId = account.Id,
                            ExternalCalendarId = rc.ExternalCalendarId,
                            Name = rc.Name,
                            ColorHex = rc.ColorHex,
                            IsReadOnly = rc.IsReadOnly,
                            AccessRole = rc.AccessRole,
                            DataOwner = rc.DataOwner,
                            IsPrimary = rc.IsPrimary,
                            IsDefault = rc.IsPrimary
                        };
                        db.CalendarSources.Add(cal);
                        await db.SaveChangesAsync(cancellationToken);
                    }
                    else
                    {
                        cal.Name = rc.Name;
                        cal.IsReadOnly = rc.IsReadOnly;
                        cal.AccessRole = rc.AccessRole;
                        cal.DataOwner = rc.DataOwner;
                        cal.IsPrimary = rc.IsPrimary;
                        cal.IsDefault = rc.IsPrimary;
                    }

                    var evPage = await syncPort.FetchEventsAsync(accessToken, cal.ExternalCalendarId, cal.SyncToken, cancellationToken);
                    if (evPage.SyncTokenExpired)
                    {
                        cal.SyncToken = null;
                        evPage = await syncPort.FetchEventsAsync(accessToken, cal.ExternalCalendarId, null, cancellationToken);
                    }

                    foreach (var re in evPage.Items)
                    {
                        if (re.IsCancelled)
                        {
                            if (await ApplyRemoteEventDeletionAsync(db, account, cal, activeTransferOperations, re, now, cancellationToken))
                                newlyFlaggedConflicts++;
                            eventsCount++;
                            continue;
                        }
                        var transferResult = await HandleTransferredEventPullAsync(db, account, cal, activeTransferOperations, re, now, cancellationToken);
                        if (transferResult.Handled)
                        {
                            if (transferResult.Conflict)
                                newlyFlaggedConflicts++;
                            eventsCount++;
                            continue;
                        }
                        var conflict = await ReconcileRemoteEventAsync(db, cal, re, now, cancellationToken);
                        if (conflict)
                            newlyFlaggedConflicts++;
                        eventsCount++;
                    }
                    cal.SyncToken = evPage.NextSyncToken ?? cal.SyncToken;
                }
            }

            if (isTasksEnabledForAccount)
            {
                var remoteLists = await syncPort.ListTaskListsAsync(accessToken, cancellationToken);
                foreach (var rl in remoteLists)
                {
                    var list = await db.TaskListSources.FirstOrDefaultAsync(
                        l => l.ConnectedAccountId == account.Id && l.ExternalTaskListId == rl.ExternalTaskListId,
                        cancellationToken);

                    if (list is null)
                    {
                        list = new TaskListSource
                        {
                            ConnectedAccountId = account.Id,
                            ExternalTaskListId = rl.ExternalTaskListId,
                            Name = rl.Name
                        };
                        db.TaskListSources.Add(list);
                        await db.SaveChangesAsync(cancellationToken);
                    }
                    else
                    {
                        list.Name = rl.Name;
                    }

                    var remoteTasks = await syncPort.FetchTasksAsync(accessToken, list.ExternalTaskListId, cancellationToken);
                    foreach (var rt in remoteTasks)
                    {
                        var transferResult = await HandleTransferredTaskPullAsync(db, account, list, activeTransferOperations, rt, now, cancellationToken);
                        if (transferResult.Handled)
                        {
                            if (transferResult.Conflict)
                                newlyFlaggedConflicts++;
                            tasksCount++;
                            continue;
                        }
                        var conflict = await ReconcileRemoteTaskAsync(db, list, rt, now, cancellationToken);
                        if (conflict)
                            newlyFlaggedConflicts++;
                        tasksCount++;
                    }

                    var remoteTaskIds = remoteTasks.Select(task => task.ExternalTaskId).ToHashSet(StringComparer.Ordinal);
                    var missingTasks = await db.TodoTasks
                        .Where(task => task.TaskListSourceId == list.Id && task.ExternalTaskId != null)
                        .ToListAsync(cancellationToken);
                    var missingTaskIds = missingTasks.Where(task => !remoteTaskIds.Contains(task.ExternalTaskId!))
                        .Select(task => task.Id).ToHashSet();
                    foreach (var transfer in activeTransferOperations.Where(operation =>
                                 operation.RecordKind == TransferRecordKind.Task && operation.SourceAccountId == account.Id && IsActiveTransfer(operation.State)))
                    {
                        var sourceSnapshot = TryDeserializeTransferSnapshot<TodoTask>(transfer.SnapshotJson);
                        if (sourceSnapshot?.TaskListSourceId == list.Id && !string.IsNullOrWhiteSpace(sourceSnapshot.ExternalTaskId) &&
                            !remoteTaskIds.Contains(sourceSnapshot.ExternalTaskId))
                            missingTaskIds.Add(transfer.RecordId);
                    }
                    foreach (var missingId in missingTaskIds)
                    {
                        var missing = missingTasks.FirstOrDefault(task => task.Id == missingId) ??
                            await db.TodoTasks.FirstOrDefaultAsync(task => task.Id == missingId, cancellationToken);
                        if (missing is null)
                            continue;
                        if (await ApplyRemoteTaskDeletionAsync(db, account, list, activeTransferOperations, missing, now, cancellationToken))
                            newlyFlaggedConflicts++;
                    }
                }
            }

            await db.SaveChangesAsync(cancellationToken);

            if (privateVaultSync is not null && activeTransferOperations.Count == 0)
            {
                privateVaultResult = await privateVaultSync.SyncAsync(db, account, accessToken, allowUpload: false, cancellationToken);
                newlyFlaggedConflicts += privateVaultResult.Conflicts.Count;
            }
            else if (activeTransferOperations.Count > 0)
            {
                privateVaultResult = new PrivateVaultSyncResult(0, 0, [], Strings.Sync_PrivateVaultPausedPendingTransfer);
            }

            await ApplyPendingDeletionMarkersAsync(db, account.Id, cancellationToken);

            // 2. GATE: Block push if ANY unresolved conflict exists on this account's enabled services
            var totalAccountConflicts = await CountAccountOpenConflictsAsync(
                db, account.Id, isContactsEnabledForAccount, isCalendarEnabledForAccount, isTasksEnabledForAccount, cancellationToken);
            var effectiveConflicts = Math.Max(newlyFlaggedConflicts, totalAccountConflicts);

            if (effectiveConflicts > 0)
            {
                account.Status = AccountStatus.Active;
                account.LastSyncAtUtc = now;
                account.LastError = null;
                account.LastSyncOutcome = SyncOutcomeKind.BlockedByConflict;
                account.LastSyncSummary =
                    Strings.Format(Strings.Sync_BlockedPendingConflicts, effectiveConflicts);
                await db.SaveChangesAsync(cancellationToken);

                return new AccountSyncReport(
                    account.Id, account.Email, 0, contactsCount, eventsCount, tasksCount, effectiveConflicts,
                    AccountStatus.Active, null, BlockedByConflicts: true,
                    PrivateVaultConflicts: privateVaultResult?.Conflicts.Count ?? 0,
                    PrivateVaultPendingUpload: privateVaultResult?.PendingUpload ?? 0,
                    PrivateVaultNotice: privateVaultResult?.Notice);
            }

            var pendingTransfers = activeTransferOperations.Count;
            if (pendingTransfers > 0)
            {
                account.Status = AccountStatus.Active;
                account.LastSyncAtUtc = now;
                account.LastSyncOutcome = SyncOutcomeKind.BlockedByConflict;
                account.LastError = null;
                account.LastSyncSummary = Strings.Format(Strings.Sync_PullDonePushBlockedTransfers, pendingTransfers);
                await db.SaveChangesAsync(cancellationToken);
                return new AccountSyncReport(account.Id, account.Email, 0, contactsCount, eventsCount, tasksCount, 0,
                    AccountStatus.Active, null, BlockedByConflicts: true,
                    PrivateVaultPendingUpload: privateVaultResult?.PendingUpload ?? 0,
                    PrivateVaultNotice: privateVaultResult?.Notice,
                    PendingTransfers: pendingTransfers);
            }

            if (pullOnly)
            {
                account.Status = AccountStatus.Active;
                account.LastSyncAtUtc = now;
                account.LastError = null;
                account.LastSyncOutcome = SyncOutcomeKind.Success;
                account.LastSyncSummary =
                    Strings.Format(Strings.Sync_CloudCheckDoneNoConflicts, now.ToLocalTime());
                await db.SaveChangesAsync(cancellationToken);

                return new AccountSyncReport(
                    account.Id, account.Email, 0, contactsCount, eventsCount, tasksCount, 0,
                    AccountStatus.Active, null,
                    PrivateVaultPendingUpload: privateVaultResult?.PendingUpload ?? 0,
                    PrivateVaultNotice: privateVaultResult?.Notice);
            }

            if (privateVaultSync is not null && activeTransferOperations.Count == 0)
            {
                privateVaultResult = await privateVaultSync.SyncAsync(db, account, accessToken, allowUpload: true, cancellationToken);
                if (privateVaultResult.HasConflicts)
                {
                    account.LastSyncAtUtc = now;
                    account.LastSyncOutcome = SyncOutcomeKind.BlockedByConflict;
                    account.LastSyncSummary = Strings.Format(Strings.Sync_BlockedPrivateVaultConflicts, privateVaultResult.Conflicts.Count);
                    await db.SaveChangesAsync(cancellationToken);
                    return new AccountSyncReport(
                        account.Id, account.Email, 0, contactsCount, eventsCount, tasksCount, privateVaultResult.Conflicts.Count,
                        AccountStatus.Active, null, BlockedByConflicts: true,
                        PrivateVaultConflicts: privateVaultResult.Conflicts.Count,
                        PrivateVaultPendingUpload: privateVaultResult.PendingUpload,
                        PrivateVaultNotice: privateVaultResult.Notice);
                }
            }

            // 3. PUSH PENDING OUTBOX ITEMS
            var outboxItems = await db.SyncOutboxItems
                .Where(o => o.ConnectedAccountId == account.Id && o.Status == OutboxStatus.Pending)
                .ToListAsync(cancellationToken);

            foreach (var item in outboxItems.OrderBy(o => o.CreatedAtUtc))
            {
                if (!IsOperationAllowedForAccount(item.OperationKind, isContactsEnabledForAccount, isCalendarEnabledForAccount, isTasksEnabledForAccount))
                {
                    continue;
                }
                if (await HasActiveDeletionAsync(db, account.Id, item.EntityId, cancellationToken))
                    continue;

                try
                {
                    await ProcessOutboxItemAsync(db, account, accessToken, item, now, cancellationToken);
                    outboxCount++;
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
                {
                    throw;
                }
                catch (TimeoutException)
                {
                    item.Status = OutboxStatus.AmbiguousNeedsReview;
                    item.LastError = Strings.Sync_OutboxTimeoutReview;
                    item.UpdatedAtUtc = now;
                }
                catch (Exception ex)
                {
                    item.AttemptCount++;
                    item.LastError = ex.Message;
                    item.UpdatedAtUtc = now;
                }
            }

            // 4. PUSH DIRECTLY MODIFIED / NEW LOCAL ITEMS (not already covered by Outbox)
            if (isContactsEnabledForAccount)
            {
                outboxCount += await PushPendingContactsDirectAsync(db, account, accessToken, false, now, cancellationToken);
            }

            if (isCalendarEnabledForAccount)
            {
                outboxCount += await PushPendingEventsDirectAsync(db, account, accessToken, pushUnlinkedLocals, now, cancellationToken);
            }

            if (isTasksEnabledForAccount)
            {
                outboxCount += await PushPendingTasksDirectAsync(db, account, accessToken, pushUnlinkedLocals, now, cancellationToken);
            }

            account.Status = AccountStatus.Active;
            account.LastSyncAtUtc = now;
            account.LastError = null;
            account.LastSyncOutcome = SyncOutcomeKind.Success;
            account.LastSyncSummary =
                Strings.Format(Strings.Sync_SuccessSummary, now.ToLocalTime(), outboxCount, contactsCount + eventsCount + tasksCount);
            await db.SaveChangesAsync(cancellationToken);

            return new AccountSyncReport(
                account.Id, account.Email, outboxCount, contactsCount, eventsCount, tasksCount, 0,
                AccountStatus.Active, null,
                PrivateVaultPendingUpload: privateVaultResult?.PendingUpload ?? 0,
                PrivateVaultNotice: privateVaultResult?.Notice);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            AppDiagnosticLog.Default.RecordException("GoogleSync", "SyncAccountAsync.Unauthorized", ex, account.Id.ToString("N"));
            account.Status = AccountStatus.Revoked;
            account.LastError = Strings.Error_Unauthorized;
            account.LastSyncOutcome = SyncOutcomeKind.Failed;
            account.LastSyncSummary = account.LastError;
            await db.SaveChangesAsync(cancellationToken);
            return new AccountSyncReport(
                account.Id, account.Email, outboxCount, contactsCount, eventsCount, tasksCount, newlyFlaggedConflicts,
                AccountStatus.Revoked, account.LastError);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == (HttpStatusCode)429)
        {
            AppDiagnosticLog.Default.RecordException("GoogleSync", "SyncAccountAsync.RateLimited", ex, account.Id.ToString("N"));
            account.Status = AccountStatus.RateLimited;
            account.LastError = Strings.Error_RateLimited;
            account.LastSyncOutcome = SyncOutcomeKind.Failed;
            account.LastSyncSummary = account.LastError;
            await db.SaveChangesAsync(cancellationToken);
            return new AccountSyncReport(
                account.Id, account.Email, outboxCount, contactsCount, eventsCount, tasksCount, newlyFlaggedConflicts,
                AccountStatus.RateLimited, account.LastError);
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException("GoogleSync", "SyncAccountAsync", ex, account.Id.ToString("N"));
            var safeError = ErrorSanitizer.ToUserSafeMessage(
                ex,
                Strings.Error_SyncFailedGeneric,
                Strings.Error_Cancelled,
                Strings.Error_Unauthorized,
                Strings.Error_Forbidden,
                Strings.Error_NotFound,
                Strings.Error_RateLimited);
            account.LastError = safeError;
            account.LastSyncOutcome = SyncOutcomeKind.Failed;
            account.LastSyncSummary = Strings.Format(Strings.Sync_FailedPrefix, safeError);
            await db.SaveChangesAsync(cancellationToken);
            return new AccountSyncReport(
                account.Id, account.Email, outboxCount, contactsCount, eventsCount, tasksCount, newlyFlaggedConflicts,
                account.Status, safeError);
        }
    }

    public async Task<AccountSyncReport> SyncContactsForAccountAsync(
        Guid accountId,
        IReadOnlyCollection<Guid>? specificPersonIds = null,
        bool pushPending = true,
        bool pullFromGoogle = true,
        CancellationToken cancellationToken = default)
    {
        await using var accountOperation = await _operationCoordinator
            .AcquireAsync([accountId], cancellationToken);
        var now = timeProvider.GetUtcNow();
        using var db = vaultSession.CreateDbContext();
        var account = await db.ConnectedAccounts.FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken);
        if (account is null)
        {
            return new AccountSyncReport(accountId, "", 0, 0, 0, 0, 0, AccountStatus.Revoked, Strings.Sync_AccountNotFound);
        }
        if (!account.EnableContactsSync)
        {
            return new AccountSyncReport(account.Id, account.Email, 0, 0, 0, 0, 0, account.Status,
                Strings.Sync_ContactsDisabled);
        }

        var pushed = 0;
        var pulled = 0;
        var conflicts = 0;
        var accIdStr = account.Id.ToString();

        try
        {
            var accessToken = await EnsureValidAccessTokenAsync(account, cancellationToken);

            // Always pull before push when pullFromGoogle is enabled, or check open conflicts
            if (pullFromGoogle && HasScopeOrEmpty(account.GrantedScopes, "contacts"))
            {
                var peopleRes = await syncPort.FetchContactsAsync(accessToken, account.PeopleSyncToken, cancellationToken);
                if (peopleRes.SyncTokenExpired)
                {
                    account.PeopleSyncToken = null;
                    peopleRes = await syncPort.FetchContactsAsync(accessToken, null, cancellationToken);
                }

                foreach (var remote in peopleRes.Items)
                {
                    if (remote.IsDeleted)
                    {
                        if (await ApplyRemoteContactDeletionAsync(db, account, [], remote, now, cancellationToken))
                            conflicts++;
                        pulled++;
                        continue;
                    }
                    var conflict = await ReconcileRemoteContactAsync(db, account, remote, now, cancellationToken);
                    if (conflict)
                        conflicts++;
                    pulled++;
                }

                account.PeopleSyncToken = peopleRes.NextSyncToken ?? account.PeopleSyncToken;
                await db.SaveChangesAsync(cancellationToken);
            }

            await ApplyPendingDeletionMarkersAsync(db, account.Id, cancellationToken);
            var deletionPersonIds = await db.GoogleRecordDeletionOperations.AsNoTracking()
                .Where(item => item.ConnectedAccountId == account.Id && item.RecordKind == TransferRecordKind.Contact &&
                               item.State != GoogleRecordDeletionState.Completed && item.State != GoogleRecordDeletionState.Cancelled)
                .Select(item => item.RecordId)
                .ToListAsync(cancellationToken);
            var openContactConflictIds = await db.PersonProvenances.AsNoTracking()
                .Where(p => p.SourceKind == ContactSourceKind.GooglePeople &&
                            p.ExternalAccountId == accIdStr &&
                            p.SyncState == SyncState.NeedsAttention &&
                            (specificPersonIds == null || specificPersonIds.Contains(p.PersonId)))
                .Select(p => p.PersonId)
                .ToListAsync(cancellationToken);
            var openContactConflicts = openContactConflictIds.Count(id => !deletionPersonIds.Contains(id));

            if (openContactConflicts > 0 && pushPending)
            {
                account.LastSyncAtUtc = now;
                account.LastSyncOutcome = SyncOutcomeKind.BlockedByConflict;
                account.LastSyncSummary = Strings.Format(Strings.Sync_PushBlockedContactConflicts, openContactConflicts);
                await db.SaveChangesAsync(cancellationToken);
                return new AccountSyncReport(
                    account.Id, account.Email, 0, pulled, 0, 0, Math.Max(conflicts, openContactConflicts),
                    AccountStatus.Active, null, BlockedByConflicts: true);
            }

            if (pushPending)
            {
                var allPeople = await db.People
                    .Include(p => p.Phones)
                    .Include(p => p.Emails)
                    .Include(p => p.Addresses)
                    .Include(p => p.Provenances)
                    .ToListAsync(cancellationToken);

                var ownedPeople = allPeople.Where(person => person.OwnerAccountId == account.Id);
                var targets = specificPersonIds is { Count: > 0 }
                    ? ownedPeople.Where(p => specificPersonIds.Contains(p.Id) && !deletionPersonIds.Contains(p.Id)).ToList()
                    : ownedPeople.Where(p =>
                    {
                        if (p.ExcludeFromGoogleSync || deletionPersonIds.Contains(p.Id))
                            return false;
                        var prov = p.Provenances.FirstOrDefault(pr =>
                            pr.SourceKind == ContactSourceKind.GooglePeople &&
                            pr.ExternalAccountId == accIdStr);
                        return prov is null || prov.SyncState == SyncState.Pending;
                    }).ToList();

                foreach (var person in targets)
                {
                    var prov = person.Provenances.FirstOrDefault(p =>
                        p.SourceKind == ContactSourceKind.GooglePeople &&
                        p.ExternalAccountId == accIdStr);

                    if (prov?.SyncState == SyncState.NeedsAttention)
                    {
                        conflicts++;
                        continue;
                    }

                    await using var recordMutation = await _recordMutationCoordinator.AcquireAsync(TransferRecordKind.Contact, person.Id, cancellationToken);
                    await PushSinglePersonAsync(db, account, accessToken, person, prov, now, cancellationToken);
                    pushed++;
                }

                await db.SaveChangesAsync(cancellationToken);
            }

            account.Status = AccountStatus.Active;
            account.LastSyncAtUtc = now;
            account.LastError = null;
            account.LastSyncOutcome = conflicts > 0 ? SyncOutcomeKind.BlockedByConflict : SyncOutcomeKind.Success;
            account.LastSyncSummary = conflicts > 0
                ? Strings.Format(Strings.Sync_CompletedWithConflicts, conflicts)
                : Strings.Format(Strings.Sync_ContactsSyncedSummary, now.ToLocalTime(), pushed, pulled);
            await db.SaveChangesAsync(cancellationToken);

            return new AccountSyncReport(
                account.Id, account.Email, pushed, pulled, 0, 0, conflicts,
                AccountStatus.Active, null, BlockedByConflicts: conflicts > 0);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            AppDiagnosticLog.Default.RecordException("GoogleSync", "SyncContactsAsync.Unauthorized", ex, account.Id.ToString("N"));
            account.Status = AccountStatus.Revoked;
            account.LastError = Strings.Error_Unauthorized;
            account.LastSyncOutcome = SyncOutcomeKind.Failed;
            account.LastSyncSummary = account.LastError;
            await db.SaveChangesAsync(cancellationToken);
            return new AccountSyncReport(account.Id, account.Email, pushed, pulled, 0, 0, conflicts, AccountStatus.Revoked, account.LastError);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == (HttpStatusCode)429)
        {
            AppDiagnosticLog.Default.RecordException("GoogleSync", "SyncContactsAsync.RateLimited", ex, account.Id.ToString("N"));
            account.Status = AccountStatus.RateLimited;
            account.LastError = Strings.Error_RateLimited;
            account.LastSyncOutcome = SyncOutcomeKind.Failed;
            account.LastSyncSummary = account.LastError;
            await db.SaveChangesAsync(cancellationToken);
            return new AccountSyncReport(account.Id, account.Email, pushed, pulled, 0, 0, conflicts, AccountStatus.RateLimited, account.LastError);
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException("GoogleSync", "SyncContactsAsync", ex, account.Id.ToString("N"));
            var safeError = ErrorSanitizer.ToUserSafeMessage(
                ex,
                Strings.Error_SyncFailedGeneric,
                Strings.Error_Cancelled,
                Strings.Error_Unauthorized,
                Strings.Error_Forbidden,
                Strings.Error_NotFound,
                Strings.Error_RateLimited);
            account.LastError = safeError;
            account.LastSyncOutcome = SyncOutcomeKind.Failed;
            account.LastSyncSummary = Strings.Format(Strings.Sync_FailedPrefix, safeError);
            await db.SaveChangesAsync(cancellationToken);
            return new AccountSyncReport(account.Id, account.Email, pushed, pulled, 0, 0, conflicts, account.Status, safeError);
        }
    }

    private static bool HasScopeOrEmpty(string? grantedScopes, string keyword) =>
        string.IsNullOrWhiteSpace(grantedScopes) ||
        grantedScopes.Contains(keyword, StringComparison.OrdinalIgnoreCase);

    private static bool IsOperationAllowedForAccount(
        OutboxOperationKind kind,
        bool contacts,
        bool calendar,
        bool tasks) =>
        kind switch
        {
            OutboxOperationKind.UpsertContact => contacts,
            OutboxOperationKind.UpsertEvent => calendar,
            OutboxOperationKind.UpsertTask => tasks,
            _ => false
        };

    private static async Task<int> CountAccountOpenConflictsAsync(
        MeridianDeskDbContext db,
        Guid accountId,
        bool contactsEnabled,
        bool calendarEnabled,
        bool tasksEnabled,
        CancellationToken cancellationToken)
    {
        var total = 0;
        if (contactsEnabled)
        {
            var accIdStr = accountId.ToString();
            var conflictIds = await db.PersonProvenances.AsNoTracking()
                .Where(p => p.SourceKind == ContactSourceKind.GooglePeople &&
                            p.ExternalAccountId == accIdStr &&
                            p.SyncState == SyncState.NeedsAttention)
                .Select(p => p.PersonId)
                .ToListAsync(cancellationToken);
            var deletionIds = await db.GoogleRecordDeletionOperations.AsNoTracking()
                .Where(item => item.ConnectedAccountId == accountId && item.RecordKind == TransferRecordKind.Contact &&
                               item.State != GoogleRecordDeletionState.Completed && item.State != GoogleRecordDeletionState.Cancelled)
                .Select(item => item.RecordId)
                .ToListAsync(cancellationToken);
            total += conflictIds.Count(id => !deletionIds.Contains(id));
        }

        if (calendarEnabled)
        {
            var calIds = await db.CalendarSources
                .Where(c => c.ConnectedAccountId == accountId)
                .Select(c => (Guid?)c.Id)
                .ToListAsync(cancellationToken);
            if (calIds.Count > 0)
            {
                var conflictIds = await db.ScheduleEvents.AsNoTracking()
                    .Where(e => calIds.Contains(e.CalendarSourceId) && e.SyncState == SyncState.NeedsAttention)
                    .Select(e => e.Id)
                    .ToListAsync(cancellationToken);
                var deletionIds = await db.GoogleRecordDeletionOperations.AsNoTracking()
                    .Where(item => item.ConnectedAccountId == accountId && item.RecordKind == TransferRecordKind.Event &&
                                   item.State != GoogleRecordDeletionState.Completed && item.State != GoogleRecordDeletionState.Cancelled)
                    .Select(item => item.RecordId)
                    .ToListAsync(cancellationToken);
                total += conflictIds.Count(id => !deletionIds.Contains(id));
            }
        }

        if (tasksEnabled)
        {
            var listIds = await db.TaskListSources
                .Where(l => l.ConnectedAccountId == accountId)
                .Select(l => (Guid?)l.Id)
                .ToListAsync(cancellationToken);
            if (listIds.Count > 0)
            {
                var conflictIds = await db.TodoTasks.AsNoTracking()
                    .Where(t => listIds.Contains(t.TaskListSourceId) && t.SyncState == SyncState.NeedsAttention)
                    .Select(t => t.Id)
                    .ToListAsync(cancellationToken);
                var deletionIds = await db.GoogleRecordDeletionOperations.AsNoTracking()
                    .Where(item => item.ConnectedAccountId == accountId && item.RecordKind == TransferRecordKind.Task &&
                                   item.State != GoogleRecordDeletionState.Completed && item.State != GoogleRecordDeletionState.Cancelled)
                    .Select(item => item.RecordId)
                    .ToListAsync(cancellationToken);
                total += conflictIds.Count(id => !deletionIds.Contains(id));
            }
        }

        return total;
    }

    private async Task<int> PushPendingContactsDirectAsync(
        MeridianDeskDbContext db,
        ConnectedAccount account,
        string accessToken,
        bool includeNewUnlinkedLocals,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var accIdStr = account.Id.ToString();
        var people = await db.People
            .Include(p => p.Phones)
            .Include(p => p.Emails)
            .Include(p => p.Addresses)
            .Include(p => p.Provenances)
            .Where(p => p.OwnerAccountId == account.Id)
            .ToListAsync(cancellationToken);

        var pushed = 0;
        foreach (var person in people)
        {
            if (person.ExcludeFromGoogleSync)
                continue;

            var prov = person.Provenances.FirstOrDefault(
                p => p.SourceKind == ContactSourceKind.GooglePeople && p.ExternalAccountId == accIdStr);

            var shouldPush = prov is not null
                ? prov.SyncState == SyncState.Pending
                : person.OwnerAccountId == account.Id;

            if (!shouldPush)
                continue;

            await using var recordMutation = await _recordMutationCoordinator.AcquireAsync(TransferRecordKind.Contact, person.Id, cancellationToken);
            await PushSinglePersonAsync(db, account, accessToken, person, prov, now, cancellationToken);
            pushed++;
        }

        return pushed;
    }

    private static Task<bool> HasActiveDeletionAsync(
        MeridianDeskDbContext db, Guid accountId, Guid recordId, CancellationToken cancellationToken) =>
        db.GoogleRecordDeletionOperations.AsNoTracking().AnyAsync(item =>
            item.ConnectedAccountId == accountId && item.RecordId == recordId &&
            item.State != GoogleRecordDeletionState.Completed && item.State != GoogleRecordDeletionState.Cancelled,
            cancellationToken);

    private async Task PushSinglePersonAsync(
        MeridianDeskDbContext db,
        ConnectedAccount account,
        string accessToken,
        Person person,
        PersonProvenance? prov,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (person.OwnerAccountId != account.Id)
            throw new UserSafeInvalidOperationException(Strings.Sync_ContactWrongOwnerBlocked);
        var accIdStr = account.Id.ToString();
        var payload = new RemoteContactPayload(
            prov?.ExternalRecordId ?? "",
            prov?.RemoteETag ?? "",
            person.FullName,
            person.Nickname,
            person.BirthdayMonth,
            person.BirthdayDay,
            person.BirthdayYear,
            person.Phones.Select(p => (p.NormalizedE164 ?? p.RawNumber, p.Label)).ToList(),
            person.Emails.Select(e => (e.Email, e.Label)).ToList(),
            person.Addresses.Select(a => (a.AddressText, a.Label)).ToList(),
            person.Notes);

        var (extId, newEtag) = await syncPort.UpsertContactAsync(
            accessToken, prov?.ExternalRecordId, prov?.RemoteETag, payload, cancellationToken);

        var syncedSnapshotJson = ContactAuditSnapshot.FromPerson(person).Serialize();

        if (prov is null)
        {
            person.Provenances.Add(new PersonProvenance
            {
                PersonId = person.Id,
                SourceKind = ContactSourceKind.GooglePeople,
                ExternalAccountId = accIdStr,
                ExternalRecordId = extId,
                RemoteETag = newEtag,
                BaseSnapshotJson = syncedSnapshotJson,
                SyncState = SyncState.Synced,
                LastSyncedAtUtc = now
            });
        }
        else
        {
            prov.ExternalRecordId = extId;
            prov.RemoteETag = newEtag;
            prov.BaseSnapshotJson = syncedSnapshotJson;
            prov.RemoteConflictSnapshotJson = null;
            prov.RemoteConflictETag = null;
            prov.SyncState = SyncState.Synced;
            prov.ConflictSummary = null;
            prov.LastSyncedAtUtc = now;
        }

        await CompletePendingOutboxForEntityAsync(db, account.Id, person.Id, now, cancellationToken);
    }

    private async Task<int> PushPendingEventsDirectAsync(
        MeridianDeskDbContext db,
        ConnectedAccount account,
        string accessToken,
        bool includeNewUnlinkedLocals,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var writableCal = await db.CalendarSources.FirstOrDefaultAsync(
            c => c.ConnectedAccountId == account.Id && !c.IsReadOnly,
            cancellationToken);
        if (writableCal is null)
            return 0;

        var accountCalIds = await db.CalendarSources
            .Where(c => c.ConnectedAccountId == account.Id && !c.IsReadOnly)
            .Select(c => c.Id)
            .ToListAsync(cancellationToken);

        var events = await db.ScheduleEvents
            .Where(e => e.OwnerAccountId == account.Id && !e.IsCancelled &&
                        e.CalendarSourceId.HasValue && accountCalIds.Contains(e.CalendarSourceId.Value) && e.SyncState == SyncState.Pending)
            .ToListAsync(cancellationToken);

        var pushed = 0;
        foreach (var ev in events)
        {
            await using var recordMutation = await _recordMutationCoordinator.AcquireAsync(TransferRecordKind.Event, ev.Id, cancellationToken);
            ev.CalendarSourceId ??= writableCal.Id;
            await PushSingleEventAsync(db, account, accessToken, ev, now, cancellationToken);
            pushed++;
        }
        return pushed;
    }

    private async Task PushSingleEventAsync(
        MeridianDeskDbContext db,
        ConnectedAccount account,
        string accessToken,
        ScheduleEvent ev,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (ev.OwnerAccountId != account.Id)
            throw new UserSafeInvalidOperationException(Strings.Sync_EventWrongOwnerBlocked);
        CalendarSource? cal = null;
        if (ev.CalendarSourceId.HasValue)
        {
            cal = await db.CalendarSources.FirstOrDefaultAsync(c => c.Id == ev.CalendarSourceId.Value, cancellationToken);
        }
        cal ??= await db.CalendarSources.FirstOrDefaultAsync(c => c.ConnectedAccountId == account.Id && !c.IsReadOnly, cancellationToken);
        if (cal is null || cal.IsReadOnly)
        {
            throw new UserSafeInvalidOperationException(Strings.Sync_NoWritableCalendar);
        }
        if (cal.ConnectedAccountId != account.Id)
            throw new UserSafeInvalidOperationException(Strings.Sync_CalendarWrongOwnerBlocked);

        ev.CalendarSourceId = cal.Id;
        var (extId, etag) = await syncPort.UpsertEventAsync(
            accessToken,
            cal.ExternalCalendarId,
            ev.ExternalEventId,
            new RemoteEventPayload(
                ev.ExternalEventId ?? "", ev.RecurringEventId, ev.RemoteETag ?? "",
                ev.Title, ev.Description, ev.Location, ev.StartAtUtc, ev.EndAtUtc, ev.TimeZoneId,
                ev.IsAllDay, ev.AllDayStartDate, ev.AllDayEndDate, ev.IsCancelled),
            cancellationToken);

        ev.ExternalEventId = extId;
        ev.RemoteETag = etag;
        ev.BaseSnapshotJson = EventAuditSnapshot.FromEntity(ev).Serialize();
        ev.RemoteConflictSnapshotJson = null;
        ev.RemoteConflictETag = null;
        ev.ConflictSummary = null;
        ev.SyncState = SyncState.Synced;
        await CompletePendingOutboxForEntityAsync(db, account.Id, ev.Id, now, cancellationToken);
    }

    private async Task<int> PushPendingTasksDirectAsync(
        MeridianDeskDbContext db,
        ConnectedAccount account,
        string accessToken,
        bool includeNewUnlinkedLocals,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var defaultList = await db.TaskListSources.FirstOrDefaultAsync(
            l => l.ConnectedAccountId == account.Id,
            cancellationToken);
        if (defaultList is null)
            return 0;

        var accountListIds = await db.TaskListSources
            .Where(l => l.ConnectedAccountId == account.Id)
            .Select(l => l.Id)
            .ToListAsync(cancellationToken);

        var tasks = await db.TodoTasks
            .Where(t => t.OwnerAccountId == account.Id && t.TaskListSourceId.HasValue && accountListIds.Contains(t.TaskListSourceId.Value) && t.SyncState == SyncState.Pending)
            .ToListAsync(cancellationToken);

        var pushed = 0;
        foreach (var task in tasks)
        {
            await using var recordMutation = await _recordMutationCoordinator.AcquireAsync(TransferRecordKind.Task, task.Id, cancellationToken);
            task.TaskListSourceId ??= defaultList.Id;
            await PushSingleTaskAsync(db, account, accessToken, task, now, cancellationToken);
            pushed++;
        }
        return pushed;
    }

    private async Task PushSingleTaskAsync(
        MeridianDeskDbContext db,
        ConnectedAccount account,
        string accessToken,
        TodoTask task,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (task.OwnerAccountId != account.Id)
            throw new UserSafeInvalidOperationException(Strings.Sync_TaskWrongOwnerBlocked);
        TaskListSource? list = null;
        if (task.TaskListSourceId.HasValue)
        {
            list = await db.TaskListSources.FirstOrDefaultAsync(l => l.Id == task.TaskListSourceId.Value, cancellationToken);
        }
        list ??= await db.TaskListSources.FirstOrDefaultAsync(l => l.ConnectedAccountId == account.Id, cancellationToken);
        if (list is null)
        {
            throw new UserSafeInvalidOperationException(Strings.Sync_NoTaskListFound);
        }
        if (list.ConnectedAccountId != account.Id)
            throw new UserSafeInvalidOperationException(Strings.Sync_TaskListWrongOwnerBlocked);

        task.TaskListSourceId = list.Id;
        var (extId, etag) = await syncPort.UpsertTaskAsync(
            accessToken,
            list.ExternalTaskListId,
            task.ExternalTaskId,
            new RemoteTaskPayload(
                task.ExternalTaskId ?? "", task.RemoteETag ?? "",
                task.Title, task.Notes, task.DueDate, task.IsCompleted, task.CompletedAtUtc),
            cancellationToken);

        task.ExternalTaskId = extId;
        task.RemoteETag = etag;
        task.BaseSnapshotJson = TaskAuditSnapshot.FromEntity(task).Serialize();
        task.RemoteConflictSnapshotJson = null;
        task.RemoteConflictETag = null;
        task.ConflictSummary = null;
        task.SyncState = SyncState.Synced;
        await CompletePendingOutboxForEntityAsync(db, account.Id, task.Id, now, cancellationToken);
    }

    private static async Task CompletePendingOutboxForEntityAsync(
        MeridianDeskDbContext db,
        Guid accountId,
        Guid entityId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var pending = await db.SyncOutboxItems
            .Where(o => o.ConnectedAccountId == accountId &&
                        o.EntityId == entityId &&
                        o.Status == OutboxStatus.Pending)
            .ToListAsync(cancellationToken);

        foreach (var item in pending)
        {
            item.Status = OutboxStatus.Completed;
            item.UpdatedAtUtc = now;
        }
    }


    private async Task ProcessOutboxItemAsync(
        MeridianDeskDbContext db,
        ConnectedAccount account,
        string accessToken,
        SyncOutboxItem item,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var recordMutation = await _recordMutationCoordinator
            .AcquireAsync(ToTransferKind(item.OperationKind), item.EntityId, cancellationToken);
        switch (item.OperationKind)
        {
            case OutboxOperationKind.UpsertContact:
                {
                    var person = await db.People
                        .Include(p => p.Phones)
                        .Include(p => p.Emails)
                        .Include(p => p.Addresses)
                        .Include(p => p.Provenances)
                        .FirstOrDefaultAsync(p => p.Id == item.EntityId, cancellationToken);

                    if (person is null)
                    {
                        item.Status = OutboxStatus.Completed;
                        return;
                    }

                    var prov = person.Provenances.FirstOrDefault(p =>
                        p.SourceKind == ContactSourceKind.GooglePeople &&
                        p.ExternalAccountId == account.Id.ToString());

                    await PushSinglePersonAsync(db, account, accessToken, person, prov, now, cancellationToken);
                    item.Status = OutboxStatus.Completed;
                    item.UpdatedAtUtc = now;
                    break;
                }
            case OutboxOperationKind.UpsertEvent:
                {
                    var ev = await db.ScheduleEvents.FirstOrDefaultAsync(e => e.Id == item.EntityId, cancellationToken);
                    if (ev?.CalendarSourceId is null)
                    { item.Status = OutboxStatus.Completed; return; }
                    var cal = await db.CalendarSources.FirstAsync(c => c.Id == ev.CalendarSourceId, cancellationToken);
                    if (cal.IsReadOnly)
                    { item.Status = OutboxStatus.Failed; item.LastError = Strings.Sync_CalendarReadOnly; return; }

                    await PushSingleEventAsync(db, account, accessToken, ev, now, cancellationToken);
                    item.Status = OutboxStatus.Completed;
                    item.UpdatedAtUtc = now;
                    break;
                }
            case OutboxOperationKind.UpsertTask:
                {
                    var task = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == item.EntityId, cancellationToken);
                    if (task?.TaskListSourceId is null)
                    { item.Status = OutboxStatus.Completed; return; }

                    await PushSingleTaskAsync(db, account, accessToken, task, now, cancellationToken);
                    item.Status = OutboxStatus.Completed;
                    item.UpdatedAtUtc = now;
                    break;
                }
        }
    }
}
