using System.Net;
using System.Text.Json;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Sync;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.Google;

public sealed record AccountSyncReport(
    Guid AccountId,
    string Email,
    int OutboxProcessed,
    int ContactsPulled,
    int EventsPulled,
    int TasksPulled,
    int ConflictsFlagged,
    AccountStatus Status,
    string? ErrorMessage,
    bool BlockedByConflicts = false,
    int PrivateVaultConflicts = 0,
    int PrivateVaultPendingUpload = 0,
    string? PrivateVaultNotice = null,
    int PendingTransfers = 0);

public sealed class GoogleSyncOrchestrator(
    IVaultSession vaultSession,
    IGoogleAuthPort authPort,
    IGoogleSyncPort syncPort,
    TimeProvider timeProvider,
    GooglePrivateVaultSyncService? privateVaultSync = null,
    GoogleAccountAccessTokenProvider? accessTokenProvider = null,
    GoogleAccountOperationCoordinator? operationCoordinator = null)
{
    public async Task<Result<ConnectedAccount>> ConnectAccountAsync(
        IReadOnlyList<string> scopes,
        string colorHex = "#2563EB",
        bool? enableContacts = null,
        bool? enableCalendar = null,
        bool? enableTasks = null,
        GoogleOAuthClientCredentials? pendingCredentials = null,
        bool enableMeridianDataBackup = true,
        Guid? oauthProfileId = null,
        CancellationToken cancellationToken = default)
    {
        using var dbCheck = vaultSession.CreateDbContext();
        var currentCount = await dbCheck.ConnectedAccounts.CountAsync(
            a => a.Provider == AccountProviderKind.Google, cancellationToken);

        if (currentCount >= ConnectedAccount.MaxGoogleAccountsPerVault)
        {
            return Result<ConnectedAccount>.Fail(
                $"Limite de {ConnectedAccount.MaxGoogleAccountsPerVault} contas Google por cofre atingido.");
        }

        GoogleOAuthClientCredentials? selectedCredentials = pendingCredentials;
        if (oauthProfileId.HasValue)
        {
            if (pendingCredentials is not null)
            {
                return Result<ConnectedAccount>.Fail("Escolha um perfil OAuth salvo ou forneça novas credenciais, não ambos.");
            }
            var profile = await dbCheck.GoogleOAuthProfiles.AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == oauthProfileId.Value, cancellationToken);
            if (profile is null) return Result<ConnectedAccount>.Fail("Perfil OAuth não encontrado.");
            var profileClientId = vaultSession.UnprotectSecret(profile.EncryptedClientId, VaultCrypto.GoogleOAuthClientIdPurpose);
            var profileClientSecret = vaultSession.UnprotectSecret(profile.EncryptedClientSecret, VaultCrypto.GoogleOAuthClientSecretPurpose);
            if (string.IsNullOrWhiteSpace(profileClientId)) return Result<ConnectedAccount>.Fail("Credenciais do perfil OAuth não puderam ser lidas.");
            selectedCredentials = new GoogleOAuthClientCredentials(profileClientId, profileClientSecret);
        }

        var requestedScopes = scopes.ToList();
        const string appDataScope = "https://www.googleapis.com/auth/drive.appdata";
        if (enableMeridianDataBackup && !requestedScopes.Contains(appDataScope, StringComparer.OrdinalIgnoreCase))
        {
            requestedScopes.Add(appDataScope);
        }
        var tokenResult = selectedCredentials is not null
            ? await authPort.AuthorizeInteractiveAsync(requestedScopes, selectedCredentials, cancellationToken)
            : await authPort.AuthorizeInteractiveAsync(requestedScopes, cancellationToken);

        var hasContactsScope = scopes.Any(s => s.Contains("contacts", StringComparison.OrdinalIgnoreCase));
        var hasCalendarScope = scopes.Any(s => s.Contains("calendar", StringComparison.OrdinalIgnoreCase));
        var hasTasksScope = scopes.Any(s => s.Contains("tasks", StringComparison.OrdinalIgnoreCase));

        var wantContacts = enableContacts ?? hasContactsScope;
        var wantCalendar = enableCalendar ?? hasCalendarScope;
        var wantTasks = enableTasks ?? hasTasksScope;

        var resolvedOAuthProfileId = await ResolveOrCreateOAuthProfileAsync(
            dbCheck,
            selectedCredentials,
            cancellationToken);

        var encryptedAccess = string.IsNullOrWhiteSpace(tokenResult.AccessToken)
            ? null
            : vaultSession.ProtectSecret(tokenResult.AccessToken, VaultCrypto.GoogleAccountAccessTokenPurpose);
        var encryptedRefresh = string.IsNullOrWhiteSpace(tokenResult.RefreshToken)
            ? null
            : vaultSession.ProtectSecret(tokenResult.RefreshToken, VaultCrypto.GoogleAccountRefreshTokenPurpose);

        var existing = await dbCheck.ConnectedAccounts.FirstOrDefaultAsync(
            a => a.Provider == AccountProviderKind.Google && a.ExternalAccountId == tokenResult.ExternalAccountId,
            cancellationToken);

        if (existing is not null)
        {
            existing.Email = tokenResult.Email;
            existing.DisplayName = tokenResult.DisplayName;
            existing.EncryptedAccessToken = encryptedAccess;
            if (!string.IsNullOrWhiteSpace(encryptedRefresh))
            {
                existing.EncryptedRefreshToken = encryptedRefresh;
            }
            existing.TokenExpiresAtUtc = tokenResult.ExpiresAtUtc;
            existing.GrantedScopes = tokenResult.GrantedScopes;
            existing.OAuthProfileId = resolvedOAuthProfileId ?? existing.OAuthProfileId;
            existing.EnableContactsSync = enableContacts ?? (existing.EnableContactsSync && hasContactsScope) || wantContacts;
            existing.EnableCalendarSync = enableCalendar ?? (existing.EnableCalendarSync && hasCalendarScope) || wantCalendar;
            existing.EnableTasksSync = enableTasks ?? (existing.EnableTasksSync && hasTasksScope) || wantTasks;
            existing.EnableMeridianDataBackup = enableMeridianDataBackup;
            existing.Status = AccountStatus.Active;
            existing.LastError = null;
            await SyncPrimaryContactsAccountSettingAsync(dbCheck, existing, cancellationToken);
            await dbCheck.SaveChangesAsync(cancellationToken);
            return Result<ConnectedAccount>.Ok(existing);
        }

        var account = new ConnectedAccount
        {
            Provider = AccountProviderKind.Google,
            ExternalAccountId = tokenResult.ExternalAccountId,
            Email = tokenResult.Email,
            DisplayName = tokenResult.DisplayName,
            ColorHex = colorHex,
            EncryptedAccessToken = encryptedAccess,
            EncryptedRefreshToken = encryptedRefresh,
            TokenExpiresAtUtc = tokenResult.ExpiresAtUtc,
            GrantedScopes = tokenResult.GrantedScopes,
            OAuthProfileId = resolvedOAuthProfileId,
            EnableContactsSync = wantContacts,
            EnableCalendarSync = wantCalendar,
            EnableTasksSync = wantTasks,
            EnableMeridianDataBackup = enableMeridianDataBackup,
            Status = AccountStatus.Active,
            LastSyncOutcome = SyncOutcomeKind.Never,
            LastSyncSummary = "Conectada · aguardando sincronização manual"
        };

        dbCheck.ConnectedAccounts.Add(account);
        await SyncPrimaryContactsAccountSettingAsync(dbCheck, account, cancellationToken);
        await dbCheck.SaveChangesAsync(cancellationToken);
        return Result<ConnectedAccount>.Ok(account);
    }

    private async Task<Guid?> ResolveOrCreateOAuthProfileAsync(
        Persistence.MeridianDeskDbContext db,
        GoogleOAuthClientCredentials? credentials,
        CancellationToken cancellationToken)
    {
        string? clientId = credentials?.ClientId;
        string? clientSecret = credentials?.ClientSecret;
        if (string.IsNullOrWhiteSpace(clientId))
        {
            var settings = await db.Settings.AsNoTracking().FirstOrDefaultAsync(cancellationToken);
            clientId = vaultSession.UnprotectSecret(settings?.EncryptedGoogleOAuthClientId, VaultCrypto.GoogleOAuthClientIdPurpose);
            clientSecret = vaultSession.UnprotectSecret(settings?.EncryptedGoogleOAuthClientSecret, VaultCrypto.GoogleOAuthClientSecretPurpose);
        }
        if (string.IsNullOrWhiteSpace(clientId)) return null;

        // Reuse an identical profile across this person's Google accounts, avoiding duplicate secrets.
        var profiles = await db.GoogleOAuthProfiles.ToListAsync(cancellationToken);
        foreach (var profile in profiles)
        {
            var existingId = vaultSession.UnprotectSecret(profile.EncryptedClientId, VaultCrypto.GoogleOAuthClientIdPurpose);
            var existingSecret = vaultSession.UnprotectSecret(profile.EncryptedClientSecret, VaultCrypto.GoogleOAuthClientSecretPurpose);
            if (string.Equals(existingId, clientId.Trim(), StringComparison.Ordinal) &&
                string.Equals(existingSecret, string.IsNullOrWhiteSpace(clientSecret) ? null : clientSecret.Trim(), StringComparison.Ordinal))
            {
                return profile.Id;
            }
        }

        var now = timeProvider.GetUtcNow();
        var created = new GoogleOAuthProfile
        {
            Name = $"OAuth {profiles.Count + 1}",
            EncryptedClientId = vaultSession.ProtectSecret(clientId.Trim(), VaultCrypto.GoogleOAuthClientIdPurpose),
            EncryptedClientSecret = string.IsNullOrWhiteSpace(clientSecret)
                ? null
                : vaultSession.ProtectSecret(clientSecret.Trim(), VaultCrypto.GoogleOAuthClientSecretPurpose),
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
        db.GoogleOAuthProfiles.Add(created);
        return created.Id;
    }

    public async Task RemoveOAuthCredentialsAsync(CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        if (await db.ConnectedAccounts.AnyAsync(a => a.Provider == AccountProviderKind.Google, cancellationToken))
        {
            throw new InvalidOperationException("Há contas Google conectadas. Remova cada conta pelo fluxo de remoção local para revisar pendências e limpar os dados com segurança.");
        }
        var settings = await db.Settings.FirstOrDefaultAsync(cancellationToken);
        if (settings is not null)
        {
            settings.EncryptedGoogleOAuthClientId = null;
            settings.EncryptedGoogleOAuthClientSecret = null;
            settings.GoogleContactsAccountId = null;
        }
        db.GoogleOAuthProfiles.RemoveRange(await db.GoogleOAuthProfiles.ToListAsync(cancellationToken));
        await db.SaveChangesAsync(cancellationToken);
    }

    private static async Task SyncPrimaryContactsAccountSettingAsync(
        Persistence.MeridianDeskDbContext db,
        ConnectedAccount account,
        CancellationToken cancellationToken)
    {
        var settings = await db.Settings.FirstOrDefaultAsync(cancellationToken);
        if (settings is null) return;

        if (account.EnableContactsSync && !settings.GoogleContactsAccountId.HasValue)
        {
            settings.GoogleContactsAccountId = account.Id;
        }
        else if (!account.EnableContactsSync && settings.GoogleContactsAccountId == account.Id)
        {
            settings.GoogleContactsAccountId = null;
        }
    }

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

        await using var accountOperations = await (operationCoordinator ?? new GoogleAccountOperationCoordinator())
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
        await using var accountOperation = await (operationCoordinator ?? new GoogleAccountOperationCoordinator())
            .AcquireAsync([accountId], cancellationToken);
        return await SyncSingleAccountInternalAsync(accountId, pullOnly: false, pushUnlinkedLocals: false, domainFilter: null, cancellationToken);
    }

    public async Task<AccountSyncReport> SyncDomainForAccountAsync(
        Guid accountId,
        SyncAuditDomainKind domain,
        CancellationToken cancellationToken = default)
    {
        await using var accountOperation = await (operationCoordinator ?? new GoogleAccountOperationCoordinator())
            .AcquireAsync([accountId], cancellationToken);
        return await SyncSingleAccountInternalAsync(accountId, pullOnly: false, pushUnlinkedLocals: false, domainFilter: domain, cancellationToken);
    }

    public async Task<AccountSyncReport> CheckAccountCloudUpdatesOnlyAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        await using var accountOperation = await (operationCoordinator ?? new GoogleAccountOperationCoordinator())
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
            return new AccountSyncReport(accountId, "", 0, 0, 0, 0, 0, AccountStatus.Revoked, "Conta não encontrada.");
        }

        var outboxCount = 0;
        var contactsCount = 0;
        var eventsCount = 0;
        var tasksCount = 0;
        var newlyFlaggedConflicts = 0;
        GooglePrivateVaultSyncResult? privateVaultResult = null;

        try
        {
            var accessToken = await EnsureValidAccessTokenAsync(account, cancellationToken);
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
                    var transferResult = await HandleTransferredContactPullAsync(db, account, activeTransferOperations, remote, now, cancellationToken);
                    if (transferResult.Handled)
                    {
                        if (transferResult.Conflict) newlyFlaggedConflicts++;
                        contactsCount++;
                        continue;
                    }
                    var conflict = await ReconcileRemoteContactAsync(db, account, remote, now, cancellationToken);
                    if (conflict) newlyFlaggedConflicts++;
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
                            IsReadOnly = rc.IsReadOnly
                        };
                        db.CalendarSources.Add(cal);
                        await db.SaveChangesAsync(cancellationToken);
                    }
                    else
                    {
                        cal.Name = rc.Name;
                        cal.IsReadOnly = rc.IsReadOnly;
                    }

                    var evPage = await syncPort.FetchEventsAsync(accessToken, cal.ExternalCalendarId, cal.SyncToken, cancellationToken);
                    if (evPage.SyncTokenExpired)
                    {
                        cal.SyncToken = null;
                        evPage = await syncPort.FetchEventsAsync(accessToken, cal.ExternalCalendarId, null, cancellationToken);
                    }

                    foreach (var re in evPage.Items)
                    {
                        var transferResult = await HandleTransferredEventPullAsync(db, account, cal, activeTransferOperations, re, now, cancellationToken);
                        if (transferResult.Handled)
                        {
                            if (transferResult.Conflict) newlyFlaggedConflicts++;
                            eventsCount++;
                            continue;
                        }
                        var conflict = await ReconcileRemoteEventAsync(db, cal, re, now, cancellationToken);
                        if (conflict) newlyFlaggedConflicts++;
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
                            if (transferResult.Conflict) newlyFlaggedConflicts++;
                            tasksCount++;
                            continue;
                        }
                        var conflict = await ReconcileRemoteTaskAsync(db, list, rt, now, cancellationToken);
                        if (conflict) newlyFlaggedConflicts++;
                        tasksCount++;
                    }
                }
            }

            await db.SaveChangesAsync(cancellationToken);

            if (privateVaultSync is not null)
            {
                privateVaultResult = await privateVaultSync.SyncAsync(db, account, accessToken, allowUpload: false, cancellationToken);
                newlyFlaggedConflicts += privateVaultResult.Conflicts.Count;
            }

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
                    $"Sincronização bloqueada: {effectiveConflicts} conflito(s) pendente(s) entre cofre local e nuvem Google.";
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
                account.LastSyncSummary = $"Entrada concluída; saída bloqueada por {pendingTransfers} transferência(s) de dono pendente(s). Resolva a transferência na Auditoria.";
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
                    $"Verificação na nuvem concluída em {now.ToLocalTime():dd/MM/yyyy HH:mm} (sem conflitos).";
                await db.SaveChangesAsync(cancellationToken);

                return new AccountSyncReport(
                    account.Id, account.Email, 0, contactsCount, eventsCount, tasksCount, 0,
                    AccountStatus.Active, null,
                    PrivateVaultPendingUpload: privateVaultResult?.PendingUpload ?? 0,
                    PrivateVaultNotice: privateVaultResult?.Notice);
            }

            if (privateVaultSync is not null)
            {
                privateVaultResult = await privateVaultSync.SyncAsync(db, account, accessToken, allowUpload: true, cancellationToken);
                if (privateVaultResult.HasConflicts)
                {
                    account.LastSyncAtUtc = now;
                    account.LastSyncOutcome = SyncOutcomeKind.BlockedByConflict;
                    account.LastSyncSummary = $"Sincronização bloqueada: {privateVaultResult.Conflicts.Count} conflito(s) no cofre Meridian privado.";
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
                    item.LastError = "Resposta de criação ou envio perdida. Revise antes de repetir.";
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
                $"Sucesso em {now.ToLocalTime():dd/MM/yyyy HH:mm} · {outboxCount} enviado(s), {contactsCount + eventsCount + tasksCount} verificado(s).";
            await db.SaveChangesAsync(cancellationToken);

            return new AccountSyncReport(
                account.Id, account.Email, outboxCount, contactsCount, eventsCount, tasksCount, 0,
                AccountStatus.Active, null,
                PrivateVaultPendingUpload: privateVaultResult?.PendingUpload ?? 0,
                PrivateVaultNotice: privateVaultResult?.Notice);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            account.Status = AccountStatus.Revoked;
            account.LastError = "Credencial revogada ou expirada. Reautorize a conta.";
            account.LastSyncOutcome = SyncOutcomeKind.Failed;
            account.LastSyncSummary = account.LastError;
            await db.SaveChangesAsync(cancellationToken);
            return new AccountSyncReport(
                account.Id, account.Email, outboxCount, contactsCount, eventsCount, tasksCount, newlyFlaggedConflicts,
                AccountStatus.Revoked, account.LastError);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == (HttpStatusCode)429)
        {
            account.Status = AccountStatus.RateLimited;
            account.LastError = "Limite de requisições da API Google atingido para esta conta.";
            account.LastSyncOutcome = SyncOutcomeKind.Failed;
            account.LastSyncSummary = account.LastError;
            await db.SaveChangesAsync(cancellationToken);
            return new AccountSyncReport(
                account.Id, account.Email, outboxCount, contactsCount, eventsCount, tasksCount, newlyFlaggedConflicts,
                AccountStatus.RateLimited, account.LastError);
        }
        catch (Exception ex)
        {
            account.LastError = ex.Message;
            account.LastSyncOutcome = SyncOutcomeKind.Failed;
            account.LastSyncSummary = $"Falha: {ex.Message}";
            await db.SaveChangesAsync(cancellationToken);
            return new AccountSyncReport(
                account.Id, account.Email, outboxCount, contactsCount, eventsCount, tasksCount, newlyFlaggedConflicts,
                account.Status, ex.Message);
        }
    }

    public async Task<AccountSyncReport> SyncContactsForAccountAsync(
        Guid accountId,
        IReadOnlyCollection<Guid>? specificPersonIds = null,
        bool pushPending = true,
        bool pullFromGoogle = true,
        CancellationToken cancellationToken = default)
    {
        await using var accountOperation = await (operationCoordinator ?? new GoogleAccountOperationCoordinator())
            .AcquireAsync([accountId], cancellationToken);
        var now = timeProvider.GetUtcNow();
        using var db = vaultSession.CreateDbContext();
        var account = await db.ConnectedAccounts.FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken);
        if (account is null)
        {
            return new AccountSyncReport(accountId, "", 0, 0, 0, 0, 0, AccountStatus.Revoked, "Conta não encontrada.");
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
                    var conflict = await ReconcileRemoteContactAsync(db, account, remote, now, cancellationToken);
                    if (conflict) conflicts++;
                    pulled++;
                }

                account.PeopleSyncToken = peopleRes.NextSyncToken ?? account.PeopleSyncToken;
                await db.SaveChangesAsync(cancellationToken);
            }

            var openContactConflicts = await db.PersonProvenances.CountAsync(
                p => p.SourceKind == ContactSourceKind.GooglePeople &&
                     p.ExternalAccountId == accIdStr &&
                     p.SyncState == SyncState.NeedsAttention &&
                     (specificPersonIds == null || specificPersonIds.Contains(p.PersonId)),
                cancellationToken);

            if (openContactConflicts > 0 && pushPending)
            {
                account.LastSyncAtUtc = now;
                account.LastSyncOutcome = SyncOutcomeKind.BlockedByConflict;
                account.LastSyncSummary = $"Envio bloqueado: {openContactConflicts} contato(s) em conflito.";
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

                var targets = specificPersonIds is { Count: > 0 }
                    ? allPeople.Where(p => specificPersonIds.Contains(p.Id)).ToList()
                    : allPeople.Where(p =>
                    {
                        if (p.ExcludeFromGoogleSync) return false;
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
                ? $"Concluído com {conflicts} conflito(s) pendente(s)."
                : $"Contatos sincronizados em {now.ToLocalTime():dd/MM/yyyy HH:mm} ({pushed} enviado(s), {pulled} recebido(s)).";
            await db.SaveChangesAsync(cancellationToken);

            return new AccountSyncReport(
                account.Id, account.Email, pushed, pulled, 0, 0, conflicts,
                AccountStatus.Active, null, BlockedByConflicts: conflicts > 0);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            account.Status = AccountStatus.Revoked;
            account.LastError = "Credencial revogada ou expirada. Reautorize a conta.";
            account.LastSyncOutcome = SyncOutcomeKind.Failed;
            account.LastSyncSummary = account.LastError;
            await db.SaveChangesAsync(cancellationToken);
            return new AccountSyncReport(account.Id, account.Email, pushed, pulled, 0, 0, conflicts, AccountStatus.Revoked, account.LastError);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == (HttpStatusCode)429)
        {
            account.Status = AccountStatus.RateLimited;
            account.LastError = "Limite de requisições da API Google atingido para esta conta.";
            account.LastSyncOutcome = SyncOutcomeKind.Failed;
            account.LastSyncSummary = account.LastError;
            await db.SaveChangesAsync(cancellationToken);
            return new AccountSyncReport(account.Id, account.Email, pushed, pulled, 0, 0, conflicts, AccountStatus.RateLimited, account.LastError);
        }
        catch (Exception ex)
        {
            account.LastError = ex.Message;
            account.LastSyncOutcome = SyncOutcomeKind.Failed;
            account.LastSyncSummary = $"Falha: {ex.Message}";
            await db.SaveChangesAsync(cancellationToken);
            return new AccountSyncReport(account.Id, account.Email, pushed, pulled, 0, 0, conflicts, account.Status, ex.Message);
        }
    }

    // =========================================================================
    // AUDITORIA 3-WAY (BASE vs LOCAL vs NUVEM) & RESOLUÇÃO DE CONFLITOS
    // =========================================================================

    public Task<SyncAuditOverview> BuildAuditOverviewAsync(CancellationToken cancellationToken = default) =>
        BuildAuditOverviewCoreAsync(null, cancellationToken);

    public Task<SyncAuditOverview> BuildAuditOverviewAsync(Guid accountId, CancellationToken cancellationToken = default) =>
        BuildAuditOverviewCoreAsync(accountId, cancellationToken);

    private async Task<SyncAuditOverview> BuildAuditOverviewCoreAsync(Guid? accountId, CancellationToken cancellationToken)
    {
        using var db = vaultSession.CreateDbContext();
        var accounts = await db.ConnectedAccounts
            .AsNoTracking()
            .Where(a => a.Provider == AccountProviderKind.Google)
            .Where(a => !accountId.HasValue || a.Id == accountId.Value)
            .OrderBy(a => a.Email)
            .ToListAsync(cancellationToken);

        var accountsById = accounts.ToDictionary(a => a.Id);
        var contactsAccounts = accounts.Where(a => a.EnableContactsSync && HasScopeOrEmpty(a.GrantedScopes, "contacts")).ToList();

        var calendarAccounts = accounts.Where(a => a.EnableCalendarSync && HasScopeOrEmpty(a.GrantedScopes, "calendar")).ToList();
        var taskAccounts = accounts.Where(a => a.EnableTasksSync && HasScopeOrEmpty(a.GrantedScopes, "tasks")).ToList();

        var entries = new List<SyncAuditEntry>();

        // --- 1. CONTATOS ---
        int contactCreates = 0, contactUpdates = 0, contactConflicts = 0, contactSynced = 0;
        foreach (var contactsAccount in contactsAccounts)
        {
            var accIdStr = contactsAccount.Id.ToString();
            var people = await db.People
                .Include(p => p.Phones)
                .Include(p => p.Emails)
                .Include(p => p.Addresses)
                .Include(p => p.Provenances)
                .AsNoTracking()
                .Where(p => p.OwnerAccountId == contactsAccount.Id)
                .OrderBy(p => p.FullName)
                .ToListAsync(cancellationToken);

            foreach (var p in people)
            {
                var prov = p.Provenances.FirstOrDefault(pr =>
                    pr.SourceKind == ContactSourceKind.GooglePeople &&
                    pr.ExternalAccountId == accIdStr);

                if (prov is null)
                {
                    if (p.ExcludeFromGoogleSync) continue;

                    var localSnap = ContactAuditSnapshot.FromPerson(p);
                    var diffs = ContactAuditSnapshot.ComputeDiffs(null, localSnap, null);
                    contactCreates++;
                    entries.Add(new SyncAuditEntry(
                        p.Id,
                        contactsAccount.Id,
                        contactsAccount.Email,
                        SyncAuditDomainKind.Contact,
                        "Contatos",
                        p.FullName,
                        $"Novo contato local · {diffs.Count} campo(s) preenchido(s)",
                        SyncAuditItemState.PendingCreate,
                        "Novo local (Subir)",
                        $"Criado localmente e ainda inexistente no Google Contatos ({contactsAccount.Email}).",
                        p.UpdatedAtUtc,
                        null,
                        diffs,
                        CanRevertToGoogleBase: false,
                        CanKeepLocalOnly: true));
                }
                else if (prov.SyncState == SyncState.NeedsAttention)
                {
                    var baseSnap = ContactAuditSnapshot.TryDeserialize(prov.BaseSnapshotJson);
                    var localSnap = ContactAuditSnapshot.FromPerson(p);
                    var remoteSnap = ContactAuditSnapshot.TryDeserialize(prov.RemoteConflictSnapshotJson);
                    var diffs = ContactAuditSnapshot.ComputeDiffs(baseSnap, localSnap, remoteSnap);
                    var conflictFields = diffs.Where(d => d.IsConflictingPoint).Select(d => d.FieldName).ToList();
                    var subtitle = conflictFields.Count > 0
                        ? $"Conflito em: {string.Join(", ", conflictFields)}"
                        : prov.ConflictSummary ?? "Alterado localmente e na nuvem Google.";

                    contactConflicts++;
                    entries.Add(new SyncAuditEntry(
                        p.Id,
                        contactsAccount.Id,
                        contactsAccount.Email,
                        SyncAuditDomainKind.Contact,
                        "Contatos",
                        p.FullName,
                        subtitle,
                        SyncAuditItemState.Conflict,
                        "Conflito bloqueante",
                        "Este contato foi alterado localmente sem antes baixar uma nova versão modificada na nuvem Google. Escolha abaixo qual versão prevalece ou mescle os dados.",
                        p.UpdatedAtUtc,
                        prov.LastSyncedAtUtc,
                        diffs,
                        CanRevertToGoogleBase: false,
                        CanKeepLocalOnly: false));
                }
                else if (prov.SyncState == SyncState.Pending)
                {
                    var baseSnap = ContactAuditSnapshot.TryDeserialize(prov.BaseSnapshotJson);
                    var localSnap = ContactAuditSnapshot.FromPerson(p);
                    var diffs = ContactAuditSnapshot.ComputeDiffs(baseSnap, localSnap, null);
                    var changedNames = diffs.Select(d => d.FieldName).ToList();
                    var subtitle = changedNames.Count > 0
                        ? $"Alterado: {string.Join(", ", changedNames)}"
                        : "Marcado para atualização no Google";

                    contactUpdates++;
                    entries.Add(new SyncAuditEntry(
                        p.Id,
                        contactsAccount.Id,
                        contactsAccount.Email,
                        SyncAuditDomainKind.Contact,
                        "Contatos",
                        p.FullName,
                        subtitle,
                        SyncAuditItemState.PendingUpdate,
                        "Alterado local (Subir)",
                        baseSnap is not null
                            ? $"Comparação entre o dado original vindo do Google ({contactsAccount.Email}) e a sua edição local pendente de envio."
                            : $"Registro vinculado a {contactsAccount.Email} modificado localmente e pronto para atualização.",
                        p.UpdatedAtUtc,
                        prov.LastSyncedAtUtc,
                        diffs,
                        CanRevertToGoogleBase: baseSnap is not null,
                        CanKeepLocalOnly: false));
                }
                else
                {
                    contactSynced++;
                    entries.Add(new SyncAuditEntry(
                        p.Id,
                        contactsAccount.Id,
                        contactsAccount.Email,
                        SyncAuditDomainKind.Contact,
                        "Contatos",
                        p.FullName,
                        $"Em dia · último sync {prov.LastSyncedAtUtc.ToLocalTime():dd/MM/yyyy HH:mm}",
                        SyncAuditItemState.Synced,
                        "Sincronizado",
                        $"Contato idêntico à última revisão sincronizada com {contactsAccount.Email}.",
                        p.UpdatedAtUtc,
                        prov.LastSyncedAtUtc,
                        [],
                        CanRevertToGoogleBase: false,
                        CanKeepLocalOnly: false));
                }
            }
        }

        // --- 2. AGENDA (EVENTOS) ---
        int eventCreates = 0, eventUpdates = 0, eventDeletes = 0, eventConflicts = 0, eventSynced = 0;
        if (calendarAccounts.Count > 0)
        {
            var calAccountIds = calendarAccounts.Select(a => a.Id).ToHashSet();
            var calendars = await db.CalendarSources.AsNoTracking()
                .Where(c => calAccountIds.Contains(c.ConnectedAccountId))
                .ToListAsync(cancellationToken);
            var calById = calendars.ToDictionary(c => c.Id);
            var events = (await db.ScheduleEvents.AsNoTracking()
                .Where(e => !e.IsCancelled && e.OwnerAccountId.HasValue && calAccountIds.Contains(e.OwnerAccountId.Value))
                .ToListAsync(cancellationToken))
                .OrderBy(e => e.StartAtUtc)
                .ToList();

            foreach (var ev in events)
            {
                if (ev.OwnerAccountId is not Guid eventOwnerId) continue;
                ConnectedAccount? ownerAcc = null;
                accountsById.TryGetValue(eventOwnerId, out ownerAcc);
                if (ev.CalendarSourceId.HasValue && calById.TryGetValue(ev.CalendarSourceId.Value, out var calSrc))
                {
                    if (calSrc.IsReadOnly || calSrc.ConnectedAccountId != eventOwnerId) continue;
                }
                else continue;

                if (ownerAcc is null) continue;

                if (string.IsNullOrWhiteSpace(ev.ExternalEventId))
                {
                    var localSnap = EventAuditSnapshot.FromEntity(ev);
                    var diffs = EventAuditSnapshot.ComputeDiffs(null, localSnap, null);
                    eventCreates++;
                    entries.Add(new SyncAuditEntry(
                        ev.Id,
                        ownerAcc.Id,
                        ownerAcc.Email,
                        SyncAuditDomainKind.Event,
                        "Agenda",
                        ev.Title,
                        $"Novo compromisso local · {localSnap.FormatScheduleWindow()}",
                        SyncAuditItemState.PendingCreate,
                        "Novo local (Subir)",
                        $"Compromisso criado offline e pronto para envio à agenda de {ownerAcc.Email}.",
                        ev.UpdatedAtUtc,
                        null,
                        diffs,
                        CanRevertToGoogleBase: false,
                        CanKeepLocalOnly: false));
                }
                else if (ev.SyncState == SyncState.NeedsAttention)
                {
                    var baseSnap = EventAuditSnapshot.TryDeserialize(ev.BaseSnapshotJson);
                    var localSnap = EventAuditSnapshot.FromEntity(ev);
                    var remoteSnap = EventAuditSnapshot.TryDeserialize(ev.RemoteConflictSnapshotJson);
                    var diffs = EventAuditSnapshot.ComputeDiffs(baseSnap, localSnap, remoteSnap);
                    var conflictFields = diffs.Where(d => d.IsConflictingPoint).Select(d => d.FieldName).ToList();
                    eventConflicts++;
                    entries.Add(new SyncAuditEntry(
                        ev.Id,
                        ownerAcc.Id,
                        ownerAcc.Email,
                        SyncAuditDomainKind.Event,
                        "Agenda",
                        ev.Title,
                        conflictFields.Count > 0 ? $"Conflito em: {string.Join(", ", conflictFields)}" : (ev.ConflictSummary ?? "Conflito na Agenda"),
                        SyncAuditItemState.Conflict,
                        "Conflito bloqueante",
                        "Compromisso editado localmente enquanto outra alteração ocorreu no Google Calendar.",
                        ev.UpdatedAtUtc,
                        null,
                        diffs,
                        CanRevertToGoogleBase: false,
                        CanKeepLocalOnly: false));
                }
                else if (ev.SyncState == SyncState.Pending)
                {
                    var baseSnap = EventAuditSnapshot.TryDeserialize(ev.BaseSnapshotJson);
                    var localSnap = EventAuditSnapshot.FromEntity(ev);
                    var diffs = EventAuditSnapshot.ComputeDiffs(baseSnap, localSnap, null);
                    var changed = diffs.Select(d => d.FieldName).ToList();
                    eventUpdates++;
                    entries.Add(new SyncAuditEntry(
                        ev.Id,
                        ownerAcc.Id,
                        ownerAcc.Email,
                        SyncAuditDomainKind.Event,
                        "Agenda",
                        ev.Title,
                        changed.Count > 0 ? $"Alterado: {string.Join(", ", changed)}" : "Alterado localmente",
                        SyncAuditItemState.PendingUpdate,
                        "Alterado local (Subir)",
                        $"Compromisso modificado localmente perante o Google Calendar ({ownerAcc.Email}).",
                        ev.UpdatedAtUtc,
                        null,
                        diffs,
                        CanRevertToGoogleBase: baseSnap is not null,
                        CanKeepLocalOnly: false));
                }
                else
                {
                    eventSynced++;
                    entries.Add(new SyncAuditEntry(
                        ev.Id,
                        ownerAcc.Id,
                        ownerAcc.Email,
                        SyncAuditDomainKind.Event,
                        "Agenda",
                        ev.Title,
                        $"Em dia · {EventAuditSnapshot.FromEntity(ev).FormatScheduleWindow()}",
                        SyncAuditItemState.Synced,
                        "Sincronizado",
                        $"Sincronizado com Google Calendar ({ownerAcc.Email}).",
                        ev.UpdatedAtUtc,
                        null,
                        [],
                        CanRevertToGoogleBase: false,
                        CanKeepLocalOnly: false));
                }
            }

            var pendingEventDeletes = await db.SyncOutboxItems.AsNoTracking()
                .Where(o => calAccountIds.Contains(o.ConnectedAccountId) &&
                            o.OperationKind == OutboxOperationKind.DeleteEvent &&
                            o.Status == OutboxStatus.Pending)
                .ToListAsync(cancellationToken);

            foreach (var del in pendingEventDeletes)
            {
                if (!accountsById.TryGetValue(del.ConnectedAccountId, out var acc)) continue;
                eventDeletes++;
                var label = TryExtractTitleFromDeleteJson(del.PayloadJson) ?? "Compromisso excluído localmente";
                entries.Add(new SyncAuditEntry(
                    del.Id,
                    acc.Id,
                    acc.Email,
                    SyncAuditDomainKind.Event,
                    "Agenda",
                    label,
                    "Remoção pendente no Google Calendar",
                    SyncAuditItemState.PendingDelete,
                    "Exclusão pendente",
                    $"Excluído no cofre local; será removido do Google Calendar ({acc.Email}) ao sincronizar.",
                    del.UpdatedAtUtc,
                    null,
                    [new SyncFieldDiff("Registro", "Existente no Google", "Excluído localmente", null, true, false, false)],
                    CanRevertToGoogleBase: false,
                    CanKeepLocalOnly: false));
            }
        }

        // --- 3. TAREFAS ---
        int taskCreates = 0, taskUpdates = 0, taskDeletes = 0, taskConflicts = 0, taskSynced = 0;
        if (taskAccounts.Count > 0)
        {
            var taskAccountIds = taskAccounts.Select(a => a.Id).ToHashSet();
            var lists = await db.TaskListSources.AsNoTracking()
                .Where(l => taskAccountIds.Contains(l.ConnectedAccountId))
                .ToListAsync(cancellationToken);
            var listById = lists.ToDictionary(l => l.Id);
            var tasks = await db.TodoTasks.AsNoTracking()
                .Where(t => t.OwnerAccountId.HasValue && taskAccountIds.Contains(t.OwnerAccountId.Value))
                .OrderBy(t => t.IsCompleted)
                .ThenBy(t => t.Title)
                .ToListAsync(cancellationToken);

            foreach (var task in tasks)
            {
                if (task.OwnerAccountId is not Guid taskOwnerId) continue;
                ConnectedAccount? ownerAcc = null;
                accountsById.TryGetValue(taskOwnerId, out ownerAcc);
                if (task.TaskListSourceId.HasValue && listById.TryGetValue(task.TaskListSourceId.Value, out var tList))
                {
                    if (tList.ConnectedAccountId != taskOwnerId) continue;
                }
                else continue;

                if (ownerAcc is null) continue;

                if (string.IsNullOrWhiteSpace(task.ExternalTaskId))
                {
                    var localSnap = TaskAuditSnapshot.FromEntity(task);
                    var diffs = TaskAuditSnapshot.ComputeDiffs(null, localSnap, null);
                    taskCreates++;
                    entries.Add(new SyncAuditEntry(
                        task.Id,
                        ownerAcc.Id,
                        ownerAcc.Email,
                        SyncAuditDomainKind.Task,
                        "Tarefas",
                        task.Title,
                        $"Nova tarefa local · Lista '{task.ListName}'",
                        SyncAuditItemState.PendingCreate,
                        "Novo local (Subir)",
                        $"Tarefa criada localmente e pronta para envio ao Google Tasks ({ownerAcc.Email}).",
                        task.UpdatedAtUtc,
                        null,
                        diffs,
                        CanRevertToGoogleBase: false,
                        CanKeepLocalOnly: false));
                }
                else if (task.SyncState == SyncState.NeedsAttention)
                {
                    var baseSnap = TaskAuditSnapshot.TryDeserialize(task.BaseSnapshotJson);
                    var localSnap = TaskAuditSnapshot.FromEntity(task);
                    var remoteSnap = TaskAuditSnapshot.TryDeserialize(task.RemoteConflictSnapshotJson);
                    var diffs = TaskAuditSnapshot.ComputeDiffs(baseSnap, localSnap, remoteSnap);
                    var conflictFields = diffs.Where(d => d.IsConflictingPoint).Select(d => d.FieldName).ToList();
                    taskConflicts++;
                    entries.Add(new SyncAuditEntry(
                        task.Id,
                        ownerAcc.Id,
                        ownerAcc.Email,
                        SyncAuditDomainKind.Task,
                        "Tarefas",
                        task.Title,
                        conflictFields.Count > 0 ? $"Conflito em: {string.Join(", ", conflictFields)}" : (task.ConflictSummary ?? "Conflito em Tarefa"),
                        SyncAuditItemState.Conflict,
                        "Conflito bloqueante",
                        "Tarefa alterada localmente e também modificada no Google Tasks antes da sincronização.",
                        task.UpdatedAtUtc,
                        null,
                        diffs,
                        CanRevertToGoogleBase: false,
                        CanKeepLocalOnly: false));
                }
                else if (task.SyncState == SyncState.Pending)
                {
                    var baseSnap = TaskAuditSnapshot.TryDeserialize(task.BaseSnapshotJson);
                    var localSnap = TaskAuditSnapshot.FromEntity(task);
                    var diffs = TaskAuditSnapshot.ComputeDiffs(baseSnap, localSnap, null);
                    var changed = diffs.Select(d => d.FieldName).ToList();
                    taskUpdates++;
                    entries.Add(new SyncAuditEntry(
                        task.Id,
                        ownerAcc.Id,
                        ownerAcc.Email,
                        SyncAuditDomainKind.Task,
                        "Tarefas",
                        task.Title,
                        changed.Count > 0 ? $"Alterado: {string.Join(", ", changed)}" : "Alterada localmente",
                        SyncAuditItemState.PendingUpdate,
                        "Alterado local (Subir)",
                        $"Tarefa modificada localmente perante o Google Tasks ({ownerAcc.Email}).",
                        task.UpdatedAtUtc,
                        null,
                        diffs,
                        CanRevertToGoogleBase: baseSnap is not null,
                        CanKeepLocalOnly: false));
                }
                else
                {
                    taskSynced++;
                    entries.Add(new SyncAuditEntry(
                        task.Id,
                        ownerAcc.Id,
                        ownerAcc.Email,
                        SyncAuditDomainKind.Task,
                        "Tarefas",
                        task.Title,
                        $"Em dia · {(task.IsCompleted ? "Concluída" : "Pendente")}",
                        SyncAuditItemState.Synced,
                        "Sincronizado",
                        $"Sincronizada com Google Tasks ({ownerAcc.Email}).",
                        task.UpdatedAtUtc,
                        null,
                        [],
                        CanRevertToGoogleBase: false,
                        CanKeepLocalOnly: false));
                }
            }

            var pendingTaskDeletes = await db.SyncOutboxItems.AsNoTracking()
                .Where(o => taskAccountIds.Contains(o.ConnectedAccountId) &&
                            o.OperationKind == OutboxOperationKind.DeleteTask &&
                            o.Status == OutboxStatus.Pending)
                .ToListAsync(cancellationToken);

            foreach (var del in pendingTaskDeletes)
            {
                if (!accountsById.TryGetValue(del.ConnectedAccountId, out var acc)) continue;
                taskDeletes++;
                var label = TryExtractTitleFromDeleteJson(del.PayloadJson) ?? "Tarefa excluída localmente";
                entries.Add(new SyncAuditEntry(
                    del.Id,
                    acc.Id,
                    acc.Email,
                    SyncAuditDomainKind.Task,
                    "Tarefas",
                    label,
                    "Remoção pendente no Google Tasks",
                    SyncAuditItemState.PendingDelete,
                    "Exclusão pendente",
                    $"Excluída no cofre local; será removida do Google Tasks ({acc.Email}) ao sincronizar.",
                    del.UpdatedAtUtc,
                    null,
                    [new SyncFieldDiff("Registro", "Existente no Google", "Excluído localmente", null, true, false, false)],
                    CanRevertToGoogleBase: false,
                    CanKeepLocalOnly: false));
            }
        }

        var moduleRows = new List<SyncModulePublicSummary>
        {
            new(
                SyncAuditDomainKind.Contact,
                "Contatos",
                contactsAccounts.Count > 0 ? string.Join(", ", contactsAccounts.Select(a => a.Email)) : "Desativado",
                contactCreates,
                contactUpdates,
                0,
                contactCreates + contactUpdates,
                contactConflicts,
                contactSynced,
                contactsAccounts.Count > 0),
            new(
                SyncAuditDomainKind.Event,
                "Agenda",
                calendarAccounts.Count > 0 ? string.Join(", ", calendarAccounts.Select(a => a.Email)) : "Desativado",
                eventCreates,
                eventUpdates,
                eventDeletes,
                eventCreates + eventUpdates + eventDeletes,
                eventConflicts,
                eventSynced,
                calendarAccounts.Count > 0),
            new(
                SyncAuditDomainKind.Task,
                "Tarefas",
                taskAccounts.Count > 0 ? string.Join(", ", taskAccounts.Select(a => a.Email)) : "Desativado",
                taskCreates,
                taskUpdates,
                taskDeletes,
                taskCreates + taskUpdates + taskDeletes,
                taskConflicts,
                taskSynced,
                taskAccounts.Count > 0)
        };

        var totalReady = moduleRows.Sum(r => r.TotalReadyToPush);
        var totalConflicts = moduleRows.Sum(r => r.ConflictCount);
        var totalSynced = moduleRows.Sum(r => r.SyncedCount);

        var latestSync = accounts
            .Where(a => a.LastSyncAtUtc.HasValue)
            .OrderByDescending(a => a.LastSyncAtUtc)
            .FirstOrDefault();

        var lastSyncSummary = accounts.Count == 0
            ? "Nenhuma conta Google conectada (modo 100% offline)."
            : latestSync is not null
                ? $"Última operação: {latestSync.LastSyncAtUtc!.Value.ToLocalTime():dd/MM/yyyy HH:mm} ({latestSync.Email})"
                : "Contas conectadas · aguardando primeira sincronização manual.";

        var orderedEntries = entries
            .OrderBy(e => e.State switch
            {
                SyncAuditItemState.Conflict => 0,
                SyncAuditItemState.PendingUpdate => 1,
                SyncAuditItemState.PendingCreate => 2,
                SyncAuditItemState.PendingDelete => 3,
                _ => 4
            })
            .ThenBy(e => e.Domain)
            .ThenBy(e => e.Title)
            .ToList();

        return new SyncAuditOverview(
            totalReady,
            totalConflicts,
            totalSynced,
            accounts.Count > 0,
            IsSyncBlocked: totalConflicts > 0,
            BlockReason: totalConflicts > 0
                ? $"A sincronização com o Google está bloqueada por {totalConflicts} conflito(s) pendente(s). Resolva cada conflito abaixo para liberar o envio."
                : null,
            lastSyncSummary,
            moduleRows,
            orderedEntries);
    }

    public async Task<Result> ResolveConflictKeepLocalAsync(
        SyncAuditDomainKind domain,
        Guid entityId,
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        await using var accountOperation = await (operationCoordinator ?? new GoogleAccountOperationCoordinator())
            .AcquireAsync([accountId], cancellationToken);
        var now = timeProvider.GetUtcNow();
        using var db = vaultSession.CreateDbContext();

        switch (domain)
        {
            case SyncAuditDomainKind.Contact:
            {
                var accIdStr = accountId.ToString();
                var prov = await db.PersonProvenances.FirstOrDefaultAsync(
                    p => p.PersonId == entityId && p.SourceKind == ContactSourceKind.GooglePeople && p.ExternalAccountId == accIdStr,
                    cancellationToken);
                if (prov is null) return Result.Fail("Vínculo de contato não encontrado.");

                if (!string.IsNullOrWhiteSpace(prov.RemoteConflictETag))
                {
                    prov.RemoteETag = prov.RemoteConflictETag;
                }
                if (!string.IsNullOrWhiteSpace(prov.RemoteConflictSnapshotJson))
                {
                    prov.BaseSnapshotJson = prov.RemoteConflictSnapshotJson;
                }
                prov.RemoteConflictETag = null;
                prov.RemoteConflictSnapshotJson = null;
                prov.ConflictSummary = null;
                prov.SyncState = SyncState.Pending;
                break;
            }
            case SyncAuditDomainKind.Event:
            {
                var ev = await db.ScheduleEvents.FirstOrDefaultAsync(e => e.Id == entityId, cancellationToken);
                if (ev is null) return Result.Fail("Compromisso não encontrado.");

                if (!string.IsNullOrWhiteSpace(ev.RemoteConflictETag)) ev.RemoteETag = ev.RemoteConflictETag;
                if (!string.IsNullOrWhiteSpace(ev.RemoteConflictSnapshotJson)) ev.BaseSnapshotJson = ev.RemoteConflictSnapshotJson;
                ev.RemoteConflictETag = null;
                ev.RemoteConflictSnapshotJson = null;
                ev.ConflictSummary = null;
                ev.SyncState = SyncState.Pending;
                ev.UpdatedAtUtc = now;
                break;
            }
            case SyncAuditDomainKind.Task:
            {
                var task = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == entityId, cancellationToken);
                if (task is null) return Result.Fail("Tarefa não encontrada.");

                if (!string.IsNullOrWhiteSpace(task.RemoteConflictETag)) task.RemoteETag = task.RemoteConflictETag;
                if (!string.IsNullOrWhiteSpace(task.RemoteConflictSnapshotJson)) task.BaseSnapshotJson = task.RemoteConflictSnapshotJson;
                task.RemoteConflictETag = null;
                task.RemoteConflictSnapshotJson = null;
                task.ConflictSummary = null;
                task.SyncState = SyncState.Pending;
                task.UpdatedAtUtc = now;
                break;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        return Result.Ok();
    }

    public async Task<Result> ResolveConflictUseRemoteAsync(
        SyncAuditDomainKind domain,
        Guid entityId,
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        await using var accountOperation = await (operationCoordinator ?? new GoogleAccountOperationCoordinator())
            .AcquireAsync([accountId], cancellationToken);
        var now = timeProvider.GetUtcNow();
        using var db = vaultSession.CreateDbContext();

        switch (domain)
        {
            case SyncAuditDomainKind.Contact:
            {
                var accIdStr = accountId.ToString();
                var person = await db.People
                    .Include(p => p.Phones)
                    .Include(p => p.Emails)
                    .Include(p => p.Addresses)
                    .Include(p => p.Provenances)
                    .FirstOrDefaultAsync(p => p.Id == entityId, cancellationToken);
                var prov = person?.Provenances.FirstOrDefault(
                    p => p.SourceKind == ContactSourceKind.GooglePeople && p.ExternalAccountId == accIdStr);
                if (person is null || prov is null) return Result.Fail("Contato não encontrado.");

                var remoteSnap = ContactAuditSnapshot.TryDeserialize(prov.RemoteConflictSnapshotJson);
                if (remoteSnap is null) return Result.Fail("Snapshot remoto do conflito indisponível. Clique em 'Verificar nuvem' novamente.");

                ApplyContactSnapshotToPerson(person, remoteSnap, now);
                if (!string.IsNullOrWhiteSpace(prov.RemoteConflictETag)) prov.RemoteETag = prov.RemoteConflictETag;
                prov.BaseSnapshotJson = remoteSnap.Serialize();
                prov.RemoteConflictETag = null;
                prov.RemoteConflictSnapshotJson = null;
                prov.ConflictSummary = null;
                prov.SyncState = SyncState.Synced;
                prov.LastSyncedAtUtc = now;

                await CompletePendingOutboxForEntityAsync(db, accountId, entityId, now, cancellationToken);
                break;
            }
            case SyncAuditDomainKind.Event:
            {
                var ev = await db.ScheduleEvents.FirstOrDefaultAsync(e => e.Id == entityId, cancellationToken);
                if (ev is null) return Result.Fail("Compromisso não encontrado.");

                var remoteSnap = EventAuditSnapshot.TryDeserialize(ev.RemoteConflictSnapshotJson);
                if (remoteSnap is null) return Result.Fail("Snapshot remoto do conflito indisponível.");

                ApplyEventSnapshot(ev, remoteSnap, now);
                if (!string.IsNullOrWhiteSpace(ev.RemoteConflictETag)) ev.RemoteETag = ev.RemoteConflictETag;
                ev.BaseSnapshotJson = remoteSnap.Serialize();
                ev.RemoteConflictETag = null;
                ev.RemoteConflictSnapshotJson = null;
                ev.ConflictSummary = null;
                ev.SyncState = SyncState.Synced;

                await CompletePendingOutboxForEntityAsync(db, accountId, entityId, now, cancellationToken);
                break;
            }
            case SyncAuditDomainKind.Task:
            {
                var task = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == entityId, cancellationToken);
                if (task is null) return Result.Fail("Tarefa não encontrada.");

                var remoteSnap = TaskAuditSnapshot.TryDeserialize(task.RemoteConflictSnapshotJson);
                if (remoteSnap is null) return Result.Fail("Snapshot remoto do conflito indisponível.");

                ApplyTaskSnapshot(task, remoteSnap, now);
                if (!string.IsNullOrWhiteSpace(task.RemoteConflictETag)) task.RemoteETag = task.RemoteConflictETag;
                task.BaseSnapshotJson = remoteSnap.Serialize();
                task.RemoteConflictETag = null;
                task.RemoteConflictSnapshotJson = null;
                task.ConflictSummary = null;
                task.SyncState = SyncState.Synced;

                await CompletePendingOutboxForEntityAsync(db, accountId, entityId, now, cancellationToken);
                break;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        return Result.Ok();
    }

    public async Task<Result> ResolveConflictMergeAsync(
        SyncAuditDomainKind domain,
        Guid entityId,
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        await using var accountOperation = await (operationCoordinator ?? new GoogleAccountOperationCoordinator())
            .AcquireAsync([accountId], cancellationToken);
        var now = timeProvider.GetUtcNow();
        using var db = vaultSession.CreateDbContext();

        switch (domain)
        {
            case SyncAuditDomainKind.Contact:
            {
                var accIdStr = accountId.ToString();
                var person = await db.People
                    .Include(p => p.Phones)
                    .Include(p => p.Emails)
                    .Include(p => p.Addresses)
                    .Include(p => p.Provenances)
                    .FirstOrDefaultAsync(p => p.Id == entityId, cancellationToken);
                var prov = person?.Provenances.FirstOrDefault(
                    p => p.SourceKind == ContactSourceKind.GooglePeople && p.ExternalAccountId == accIdStr);
                if (person is null || prov is null) return Result.Fail("Contato não encontrado.");

                var remoteSnap = ContactAuditSnapshot.TryDeserialize(prov.RemoteConflictSnapshotJson);
                if (remoteSnap is null) return Result.Fail("Snapshot remoto indisponível.");

                if (string.IsNullOrWhiteSpace(person.Nickname) && !string.IsNullOrWhiteSpace(remoteSnap.Nickname))
                {
                    person.Nickname = remoteSnap.Nickname;
                }
                if (!person.BirthdayDay.HasValue && remoteSnap.BirthdayDay.HasValue && remoteSnap.BirthdayMonth.HasValue)
                {
                    person.BirthdayDay = remoteSnap.BirthdayDay;
                    person.BirthdayMonth = remoteSnap.BirthdayMonth;
                    person.BirthdayYear = remoteSnap.BirthdayYear;
                }

                // Union phones by normalized digits
                var existingDigits = person.Phones
                    .Select(p => PhoneNormalizer.ExtractDigits(p.NormalizedE164 ?? p.RawNumber))
                    .Where(d => d.Length > 0)
                    .ToHashSet(StringComparer.Ordinal);

                foreach (var rp in remoteSnap.Phones)
                {
                    var (norm, fix) = PhoneNormalizer.Normalize(rp.Value);
                    var digits = PhoneNormalizer.ExtractDigits(norm ?? rp.Value);
                    if (digits.Length > 0 && existingDigits.Add(digits))
                    {
                        person.Phones.Add(new PersonPhone
                        {
                            PersonId = person.Id,
                            RawNumber = rp.Value,
                            NormalizedE164 = norm,
                            Label = rp.Label,
                            IsWhatsApp = string.Equals(rp.Label, "Celular", StringComparison.OrdinalIgnoreCase),
                            NeedsRegionCorrection = fix
                        });
                    }
                }

                // Union emails
                var existingEmails = person.Emails
                    .Select(e => e.NormalizedEmail)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                foreach (var re in remoteSnap.Emails)
                {
                    var normEmail = PhoneNormalizer.NormalizeEmail(re.Value);
                    if (!string.IsNullOrWhiteSpace(normEmail) && existingEmails.Add(normEmail))
                    {
                        person.Emails.Add(new PersonEmail
                        {
                            PersonId = person.Id,
                            Email = re.Value.Trim(),
                            NormalizedEmail = normEmail,
                            Label = re.Label
                        });
                    }
                }

                // Union addresses
                foreach (var ra in remoteSnap.Addresses)
                {
                    if (!person.Addresses.Any(a => string.Equals(a.AddressText.Trim(), ra.Value.Trim(), StringComparison.OrdinalIgnoreCase)))
                    {
                        person.Addresses.Add(new PersonAddress
                        {
                            PersonId = person.Id,
                            AddressText = ra.Value.Trim(),
                            Label = ra.Label
                        });
                    }
                }

                // Merge notes if different
                if (!string.IsNullOrWhiteSpace(remoteSnap.Notes))
                {
                    if (string.IsNullOrWhiteSpace(person.Notes))
                    {
                        person.Notes = remoteSnap.Notes;
                    }
                    else if (!person.Notes.Contains(remoteSnap.Notes, StringComparison.OrdinalIgnoreCase))
                    {
                        person.Notes = $"{person.Notes.Trim()}\n\n[Nuvem Google]: {remoteSnap.Notes.Trim()}";
                    }
                }

                person.UpdatedAtUtc = now;
                if (!string.IsNullOrWhiteSpace(prov.RemoteConflictETag)) prov.RemoteETag = prov.RemoteConflictETag;
                prov.BaseSnapshotJson = remoteSnap.Serialize();
                prov.RemoteConflictETag = null;
                prov.RemoteConflictSnapshotJson = null;
                prov.ConflictSummary = null;
                prov.SyncState = SyncState.Pending;
                break;
            }
            case SyncAuditDomainKind.Event:
            {
                var ev = await db.ScheduleEvents.FirstOrDefaultAsync(e => e.Id == entityId, cancellationToken);
                if (ev is null) return Result.Fail("Compromisso não encontrado.");
                var remoteSnap = EventAuditSnapshot.TryDeserialize(ev.RemoteConflictSnapshotJson);
                if (remoteSnap is null) return Result.Fail("Snapshot remoto indisponível.");

                if (string.IsNullOrWhiteSpace(ev.Location) && !string.IsNullOrWhiteSpace(remoteSnap.Location))
                {
                    ev.Location = remoteSnap.Location;
                }
                if (!string.IsNullOrWhiteSpace(remoteSnap.Description))
                {
                    ev.Description = string.IsNullOrWhiteSpace(ev.Description)
                        ? remoteSnap.Description
                        : ev.Description.Contains(remoteSnap.Description, StringComparison.OrdinalIgnoreCase)
                            ? ev.Description
                            : $"{ev.Description.Trim()}\n\n[Nuvem Google]: {remoteSnap.Description.Trim()}";
                }
                if (!string.IsNullOrWhiteSpace(ev.RemoteConflictETag)) ev.RemoteETag = ev.RemoteConflictETag;
                ev.BaseSnapshotJson = remoteSnap.Serialize();
                ev.RemoteConflictETag = null;
                ev.RemoteConflictSnapshotJson = null;
                ev.ConflictSummary = null;
                ev.SyncState = SyncState.Pending;
                ev.UpdatedAtUtc = now;
                break;
            }
            case SyncAuditDomainKind.Task:
            {
                var task = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == entityId, cancellationToken);
                if (task is null) return Result.Fail("Tarefa não encontrada.");
                var remoteSnap = TaskAuditSnapshot.TryDeserialize(task.RemoteConflictSnapshotJson);
                if (remoteSnap is null) return Result.Fail("Snapshot remoto indisponível.");

                if (!task.DueDate.HasValue && remoteSnap.DueDate.HasValue)
                {
                    task.DueDate = remoteSnap.DueDate;
                }
                if (!string.IsNullOrWhiteSpace(remoteSnap.Notes))
                {
                    task.Notes = string.IsNullOrWhiteSpace(task.Notes)
                        ? remoteSnap.Notes
                        : task.Notes.Contains(remoteSnap.Notes, StringComparison.OrdinalIgnoreCase)
                            ? task.Notes
                            : $"{task.Notes.Trim()}\n\n[Nuvem Google]: {remoteSnap.Notes.Trim()}";
                }
                if (!string.IsNullOrWhiteSpace(task.RemoteConflictETag)) task.RemoteETag = task.RemoteConflictETag;
                task.BaseSnapshotJson = remoteSnap.Serialize();
                task.RemoteConflictETag = null;
                task.RemoteConflictSnapshotJson = null;
                task.ConflictSummary = null;
                task.SyncState = SyncState.Pending;
                task.UpdatedAtUtc = now;
                break;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        return Result.Ok();
    }

    public async Task<Result> RevertLocalChangesToBaseAsync(
        SyncAuditDomainKind domain,
        Guid entityId,
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        await using var accountOperation = await (operationCoordinator ?? new GoogleAccountOperationCoordinator())
            .AcquireAsync([accountId], cancellationToken);
        var now = timeProvider.GetUtcNow();
        using var db = vaultSession.CreateDbContext();

        switch (domain)
        {
            case SyncAuditDomainKind.Contact:
            {
                var accIdStr = accountId.ToString();
                var person = await db.People
                    .Include(p => p.Phones)
                    .Include(p => p.Emails)
                    .Include(p => p.Addresses)
                    .Include(p => p.Provenances)
                    .FirstOrDefaultAsync(p => p.Id == entityId, cancellationToken);
                var prov = person?.Provenances.FirstOrDefault(
                    p => p.SourceKind == ContactSourceKind.GooglePeople && p.ExternalAccountId == accIdStr);
                if (person is null || prov is null) return Result.Fail("Contato não encontrado.");

                var baseSnap = ContactAuditSnapshot.TryDeserialize(prov.BaseSnapshotJson);
                if (baseSnap is null) return Result.Fail("Snapshot original do Google não encontrado para este item.");

                ApplyContactSnapshotToPerson(person, baseSnap, now);
                prov.SyncState = SyncState.Synced;
                prov.ConflictSummary = null;
                await CompletePendingOutboxForEntityAsync(db, accountId, entityId, now, cancellationToken);
                break;
            }
            case SyncAuditDomainKind.Event:
            {
                var ev = await db.ScheduleEvents.FirstOrDefaultAsync(e => e.Id == entityId, cancellationToken);
                if (ev is null) return Result.Fail("Compromisso não encontrado.");
                var baseSnap = EventAuditSnapshot.TryDeserialize(ev.BaseSnapshotJson);
                if (baseSnap is null) return Result.Fail("Snapshot original do Google não encontrado.");

                ApplyEventSnapshot(ev, baseSnap, now);
                ev.SyncState = SyncState.Synced;
                ev.ConflictSummary = null;
                await CompletePendingOutboxForEntityAsync(db, accountId, entityId, now, cancellationToken);
                break;
            }
            case SyncAuditDomainKind.Task:
            {
                var task = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == entityId, cancellationToken);
                if (task is null) return Result.Fail("Tarefa não encontrada.");
                var baseSnap = TaskAuditSnapshot.TryDeserialize(task.BaseSnapshotJson);
                if (baseSnap is null) return Result.Fail("Snapshot original do Google não encontrado.");

                ApplyTaskSnapshot(task, baseSnap, now);
                task.SyncState = SyncState.Synced;
                task.ConflictSummary = null;
                await CompletePendingOutboxForEntityAsync(db, accountId, entityId, now, cancellationToken);
                break;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        return Result.Ok();
    }

    public async Task<Result> SetContactExcludeFromGoogleAsync(
        Guid personId,
        bool exclude,
        CancellationToken cancellationToken = default)
    {
        Guid? ownerAccountId;
        using (var lookupDb = vaultSession.CreateDbContext())
        {
            ownerAccountId = await lookupDb.People.AsNoTracking().Where(p => p.Id == personId)
                .Select(p => p.OwnerAccountId).FirstOrDefaultAsync(cancellationToken);
        }
        await using var accountOperation = ownerAccountId.HasValue
            ? await (operationCoordinator ?? new GoogleAccountOperationCoordinator()).AcquireAsync([ownerAccountId.Value], cancellationToken)
            : null;
        using var db = vaultSession.CreateDbContext();
        var person = await db.People.FirstOrDefaultAsync(p => p.Id == personId, cancellationToken);
        if (person is null) return Result.Fail("Contato não encontrado.");
        person.ExcludeFromGoogleSync = exclude;
        await db.SaveChangesAsync(cancellationToken);
        return Result.Ok();
    }

    public async Task<Result> PushSingleAuditEntryAsync(
        SyncAuditEntry entry,
        CancellationToken cancellationToken = default)
    {
        await using var accountOperation = await (operationCoordinator ?? new GoogleAccountOperationCoordinator())
            .AcquireAsync([entry.ConnectedAccountId], cancellationToken);
        if (entry.IsConflict)
        {
            return Result.Fail("Este registro possui conflito pendente. Resolva o conflito antes de enviar.");
        }

        // First fetch latest from cloud to ensure no unseen remote change occurred
        var preflight = await SyncSingleAccountInternalAsync(entry.ConnectedAccountId, pullOnly: true, pushUnlinkedLocals: false, entry.Domain, cancellationToken);
        if (preflight.ErrorMessage is not null)
        {
            return Result.Fail(preflight.ErrorMessage);
        }
        if (preflight.BlockedByConflicts || preflight.ConflictsFlagged > 0)
        {
            return Result.Fail("Sincronização bloqueada: foi detectado conflito com uma versão mais nova na nuvem Google. Revise os pontos de conflito.");
        }

        var now = timeProvider.GetUtcNow();
        using var db = vaultSession.CreateDbContext();
        var account = await db.ConnectedAccounts.FirstOrDefaultAsync(a => a.Id == entry.ConnectedAccountId, cancellationToken);
        if (account is null) return Result.Fail("Conta Google não encontrada.");

        var accessToken = await EnsureValidAccessTokenAsync(account, cancellationToken);

        if (entry.State == SyncAuditItemState.PendingDelete)
        {
            var ob = await db.SyncOutboxItems.FirstOrDefaultAsync(o => o.Id == entry.EntityId, cancellationToken);
            if (ob is not null && ob.Status == OutboxStatus.Pending)
            {
                await ProcessOutboxItemAsync(db, account, accessToken, ob, now, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
            }
            return Result.Ok();
        }

        switch (entry.Domain)
        {
            case SyncAuditDomainKind.Contact:
            {
                var person = await db.People
                    .Include(p => p.Phones)
                    .Include(p => p.Emails)
                    .Include(p => p.Addresses)
                    .Include(p => p.Provenances)
                    .FirstOrDefaultAsync(p => p.Id == entry.EntityId, cancellationToken);
                if (person is null) return Result.Fail("Contato não encontrado.");
                var prov = person.Provenances.FirstOrDefault(
                    p => p.SourceKind == ContactSourceKind.GooglePeople && p.ExternalAccountId == account.Id.ToString());
                await PushSinglePersonAsync(db, account, accessToken, person, prov, now, cancellationToken);
                break;
            }
            case SyncAuditDomainKind.Event:
            {
                var ev = await db.ScheduleEvents.FirstOrDefaultAsync(e => e.Id == entry.EntityId, cancellationToken);
                if (ev is null) return Result.Fail("Compromisso não encontrado.");
                await PushSingleEventAsync(db, account, accessToken, ev, now, cancellationToken);
                break;
            }
            case SyncAuditDomainKind.Task:
            {
                var task = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == entry.EntityId, cancellationToken);
                if (task is null) return Result.Fail("Tarefa não encontrada.");
                await PushSingleTaskAsync(db, account, accessToken, task, now, cancellationToken);
                break;
            }
        }

        account.LastSyncAtUtc = now;
        account.LastSyncOutcome = SyncOutcomeKind.Success;
        account.LastSyncSummary = $"Item '{entry.Title}' sincronizado em {now.ToLocalTime():dd/MM/yyyy HH:mm}.";
        await db.SaveChangesAsync(cancellationToken);
        return Result.Ok();
    }

    // =========================================================================
    // INTERNAL HELPERS
    // =========================================================================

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
            OutboxOperationKind.UpsertEvent or OutboxOperationKind.DeleteEvent => calendar,
            OutboxOperationKind.UpsertTask or OutboxOperationKind.DeleteTask => tasks,
            _ => false
        };

    private static async Task<Guid?> ResolvePrimaryContactsAccountIdAsync(
        Persistence.MeridianDeskDbContext db,
        MeridianDesk.Core.Settings.VaultSettings? settings,
        CancellationToken cancellationToken)
    {
        var enabledAccounts = await db.ConnectedAccounts
            .AsNoTracking()
            .Where(a => a.Provider == AccountProviderKind.Google && a.EnableContactsSync)
            .OrderBy(a => a.Email)
            .ToListAsync(cancellationToken);

        if (enabledAccounts.Count == 0) return null;

        if (settings?.GoogleContactsAccountId is Guid preferred &&
            enabledAccounts.Any(a => a.Id == preferred && HasScopeOrEmpty(a.GrantedScopes, "contacts")))
        {
            return preferred;
        }

        return enabledAccounts.FirstOrDefault(a => HasScopeOrEmpty(a.GrantedScopes, "contacts"))?.Id;
    }

    private static async Task<int> CountAccountOpenConflictsAsync(
        Persistence.MeridianDeskDbContext db,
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
            total += await db.PersonProvenances.CountAsync(
                p => p.SourceKind == ContactSourceKind.GooglePeople &&
                     p.ExternalAccountId == accIdStr &&
                     p.SyncState == SyncState.NeedsAttention,
                cancellationToken);
        }

        if (calendarEnabled)
        {
            var calIds = await db.CalendarSources
                .Where(c => c.ConnectedAccountId == accountId)
                .Select(c => (Guid?)c.Id)
                .ToListAsync(cancellationToken);
            if (calIds.Count > 0)
            {
                total += await db.ScheduleEvents.CountAsync(
                    e => calIds.Contains(e.CalendarSourceId) && e.SyncState == SyncState.NeedsAttention,
                    cancellationToken);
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
                total += await db.TodoTasks.CountAsync(
                    t => listIds.Contains(t.TaskListSourceId) && t.SyncState == SyncState.NeedsAttention,
                    cancellationToken);
            }
        }

        return total;
    }

    private async Task<int> PushPendingContactsDirectAsync(
        Persistence.MeridianDeskDbContext db,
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
            if (person.ExcludeFromGoogleSync) continue;

            var prov = person.Provenances.FirstOrDefault(
                p => p.SourceKind == ContactSourceKind.GooglePeople && p.ExternalAccountId == accIdStr);

            var shouldPush = prov is not null
                ? prov.SyncState == SyncState.Pending
                : person.OwnerAccountId == account.Id;

            if (!shouldPush) continue;

            await PushSinglePersonAsync(db, account, accessToken, person, prov, now, cancellationToken);
            pushed++;
        }

        return pushed;
    }

    private async Task PushSinglePersonAsync(
        Persistence.MeridianDeskDbContext db,
        ConnectedAccount account,
        string accessToken,
        Person person,
        PersonProvenance? prov,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (person.OwnerAccountId != account.Id)
            throw new InvalidOperationException("O contato não pertence à conta Google de destino; envio bloqueado para evitar promover dados Local ou cruzar contas.");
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
        Persistence.MeridianDeskDbContext db,
        ConnectedAccount account,
        string accessToken,
        bool includeNewUnlinkedLocals,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var writableCal = await db.CalendarSources.FirstOrDefaultAsync(
            c => c.ConnectedAccountId == account.Id && !c.IsReadOnly,
            cancellationToken);
        if (writableCal is null) return 0;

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
            ev.CalendarSourceId ??= writableCal.Id;
            await PushSingleEventAsync(db, account, accessToken, ev, now, cancellationToken);
            pushed++;
        }
        return pushed;
    }

    private async Task PushSingleEventAsync(
        Persistence.MeridianDeskDbContext db,
        ConnectedAccount account,
        string accessToken,
        ScheduleEvent ev,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (ev.OwnerAccountId != account.Id)
            throw new InvalidOperationException("O compromisso não pertence à conta Google de destino; envio bloqueado.");
        CalendarSource? cal = null;
        if (ev.CalendarSourceId.HasValue)
        {
            cal = await db.CalendarSources.FirstOrDefaultAsync(c => c.Id == ev.CalendarSourceId.Value, cancellationToken);
        }
        cal ??= await db.CalendarSources.FirstOrDefaultAsync(c => c.ConnectedAccountId == account.Id && !c.IsReadOnly, cancellationToken);
        if (cal is null || cal.IsReadOnly)
        {
            throw new InvalidOperationException("Nenhuma agenda Google com permissão de escrita encontrada para esta conta.");
        }
        if (cal.ConnectedAccountId != account.Id)
            throw new InvalidOperationException("A agenda selecionada pertence a outra conta Google; envio bloqueado.");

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
        Persistence.MeridianDeskDbContext db,
        ConnectedAccount account,
        string accessToken,
        bool includeNewUnlinkedLocals,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var defaultList = await db.TaskListSources.FirstOrDefaultAsync(
            l => l.ConnectedAccountId == account.Id,
            cancellationToken);
        if (defaultList is null) return 0;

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
            task.TaskListSourceId ??= defaultList.Id;
            await PushSingleTaskAsync(db, account, accessToken, task, now, cancellationToken);
            pushed++;
        }
        return pushed;
    }

    private async Task PushSingleTaskAsync(
        Persistence.MeridianDeskDbContext db,
        ConnectedAccount account,
        string accessToken,
        TodoTask task,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (task.OwnerAccountId != account.Id)
            throw new InvalidOperationException("A tarefa não pertence à conta Google de destino; envio bloqueado.");
        TaskListSource? list = null;
        if (task.TaskListSourceId.HasValue)
        {
            list = await db.TaskListSources.FirstOrDefaultAsync(l => l.Id == task.TaskListSourceId.Value, cancellationToken);
        }
        list ??= await db.TaskListSources.FirstOrDefaultAsync(l => l.ConnectedAccountId == account.Id, cancellationToken);
        if (list is null)
        {
            throw new InvalidOperationException("Nenhuma lista do Google Tasks encontrada para esta conta.");
        }
        if (list.ConnectedAccountId != account.Id)
            throw new InvalidOperationException("A lista selecionada pertence a outra conta Google; envio bloqueado.");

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
        Persistence.MeridianDeskDbContext db,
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

    private async Task<string> EnsureValidAccessTokenAsync(ConnectedAccount account, CancellationToken cancellationToken)
    {
        var provider = accessTokenProvider ?? new GoogleAccountAccessTokenProvider(vaultSession, authPort, timeProvider);
        return await provider.GetValidAccessTokenAsync(account, cancellationToken);
    }

    private async Task ProcessOutboxItemAsync(
        Persistence.MeridianDeskDbContext db,
        ConnectedAccount account,
        string accessToken,
        SyncOutboxItem item,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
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
                if (ev?.CalendarSourceId is null) { item.Status = OutboxStatus.Completed; return; }
                var cal = await db.CalendarSources.FirstAsync(c => c.Id == ev.CalendarSourceId, cancellationToken);
                if (cal.IsReadOnly) { item.Status = OutboxStatus.Failed; item.LastError = "Agenda somente leitura."; return; }

                await PushSingleEventAsync(db, account, accessToken, ev, now, cancellationToken);
                item.Status = OutboxStatus.Completed;
                item.UpdatedAtUtc = now;
                break;
            }
            case OutboxOperationKind.DeleteEvent:
            {
                var payload = JsonSerializer.Deserialize<DeleteRemoteRef>(item.PayloadJson);
                if (payload is not null)
                {
                    await syncPort.DeleteEventAsync(accessToken, payload.ContainerExternalId, payload.ItemExternalId, cancellationToken);
                }
                item.Status = OutboxStatus.Completed;
                item.UpdatedAtUtc = now;
                break;
            }
            case OutboxOperationKind.UpsertTask:
            {
                var task = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == item.EntityId, cancellationToken);
                if (task?.TaskListSourceId is null) { item.Status = OutboxStatus.Completed; return; }

                await PushSingleTaskAsync(db, account, accessToken, task, now, cancellationToken);
                item.Status = OutboxStatus.Completed;
                item.UpdatedAtUtc = now;
                break;
            }
            case OutboxOperationKind.DeleteTask:
            {
                var payload = JsonSerializer.Deserialize<DeleteRemoteRef>(item.PayloadJson);
                if (payload is not null)
                {
                    await syncPort.DeleteTaskAsync(accessToken, payload.ContainerExternalId, payload.ItemExternalId, cancellationToken);
                }
                item.Status = OutboxStatus.Completed;
                item.UpdatedAtUtc = now;
                break;
            }
        }
    }

    private static async Task<bool> ReconcileRemoteContactAsync(
        Persistence.MeridianDeskDbContext db,
        ConnectedAccount account,
        RemoteContactPayload remote,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var accIdStr = account.Id.ToString();
        var prov = await db.PersonProvenances.FirstOrDefaultAsync(
            p => p.SourceKind == ContactSourceKind.GooglePeople &&
                 p.ExternalAccountId == accIdStr &&
                 p.ExternalRecordId == remote.ExternalRecordId,
            cancellationToken);

        var remoteSnap = ContactAuditSnapshot.FromRemote(remote);

        if (prov is null)
        {
            var newPerson = new Person
            {
                OwnerAccountId = account.Id,
                FullName = string.IsNullOrWhiteSpace(remote.FullName) ? "Sem nome" : remote.FullName,
                Nickname = remote.Nickname,
                BirthdayMonth = remote.BirthdayMonth,
                BirthdayDay = remote.BirthdayDay,
                BirthdayYear = remote.BirthdayYear,
                Notes = remote.Notes,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };
            foreach (var (num, label) in remote.Phones)
            {
                var (norm, fix) = PhoneNormalizer.Normalize(num);
                newPerson.Phones.Add(new PersonPhone
                {
                    PersonId = newPerson.Id,
                    RawNumber = num,
                    NormalizedE164 = norm,
                    Label = label,
                    IsWhatsApp = string.Equals(label, "Celular", StringComparison.OrdinalIgnoreCase),
                    NeedsRegionCorrection = fix
                });
            }
            foreach (var (email, label) in remote.Emails)
            {
                newPerson.Emails.Add(new PersonEmail
                {
                    PersonId = newPerson.Id,
                    Email = email,
                    NormalizedEmail = PhoneNormalizer.NormalizeEmail(email),
                    Label = label
                });
            }
            foreach (var (addr, label) in remote.Addresses)
            {
                newPerson.Addresses.Add(new PersonAddress { PersonId = newPerson.Id, AddressText = addr, Label = label });
            }
            newPerson.Provenances.Add(new PersonProvenance
            {
                PersonId = newPerson.Id,
                SourceKind = ContactSourceKind.GooglePeople,
                ExternalAccountId = accIdStr,
                ExternalRecordId = remote.ExternalRecordId,
                RemoteETag = remote.ETag,
                BaseSnapshotJson = remoteSnap.Serialize(),
                SyncState = SyncState.Synced,
                LastSyncedAtUtc = now
            });
            db.People.Add(newPerson);
            return false;
        }

        var person = await db.People
            .Include(p => p.Phones)
            .Include(p => p.Emails)
            .Include(p => p.Addresses)
            .FirstAsync(p => p.Id == prov.PersonId, cancellationToken);

        // Simultaneous local edit + remote cloud change (Git-style 3-way conflict)
        if (prov.SyncState is SyncState.Pending or SyncState.NeedsAttention &&
            !string.Equals(prov.RemoteETag, remote.ETag, StringComparison.Ordinal))
        {
            var localSnap = ContactAuditSnapshot.FromPerson(person);
            var diffs = ContactAuditSnapshot.ComputeDiffs(localSnap, localSnap, remoteSnap);
            if (diffs.Count == 0)
            {
                prov.RemoteETag = remote.ETag;
                prov.BaseSnapshotJson = remoteSnap.Serialize();
                prov.RemoteConflictSnapshotJson = null;
                prov.RemoteConflictETag = null;
                prov.ConflictSummary = null;
                prov.SyncState = SyncState.Synced;
                prov.LastSyncedAtUtc = now;
                return false;
            }

            prov.SyncState = SyncState.NeedsAttention;
            prov.RemoteConflictSnapshotJson = remoteSnap.Serialize();
            prov.RemoteConflictETag = remote.ETag;
            prov.ConflictSummary = $"Alteração simultânea no Google ({remote.FullName}). Edição local preservada.";
            return true;
        }

        if (prov.SyncState == SyncState.Synced && !string.Equals(prov.RemoteETag, remote.ETag, StringComparison.Ordinal))
        {
            ApplyContactSnapshotToPerson(person, remoteSnap, now);
            prov.RemoteETag = remote.ETag;
            prov.BaseSnapshotJson = remoteSnap.Serialize();
            prov.LastSyncedAtUtc = now;
        }
        else if (prov.SyncState == SyncState.Synced && string.IsNullOrWhiteSpace(prov.BaseSnapshotJson))
        {
            prov.BaseSnapshotJson = ContactAuditSnapshot.FromPerson(person).Serialize();
        }

        return false;
    }

    private static async Task<(bool Handled, bool Conflict)> HandleTransferredContactPullAsync(
        Persistence.MeridianDeskDbContext db, ConnectedAccount account,
        IReadOnlyList<RecordTransferOperation> operations, RemoteContactPayload remote,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var candidates = operations.Where(o => o.RecordKind == TransferRecordKind.Contact && o.SourceAccountId == account.Id && IsActiveTransfer(o.State)).ToList();
        if (candidates.Count == 0) return (false, false);
        var provenance = await db.PersonProvenances.FirstOrDefaultAsync(p => p.SourceKind == ContactSourceKind.GooglePeople &&
            p.ExternalAccountId == account.Id.ToString() && p.ExternalRecordId == remote.ExternalRecordId, cancellationToken);
        var operation = provenance is null ? null : candidates.FirstOrDefault(o => o.RecordId == provenance.PersonId);
        if (operation is null) return (false, false);
        return await FlagTransferSourceChangeAsync(db, operation, provenance!.RemoteETag ?? operation.SourceRemoteVersion, remote.ETag,
            JsonSerializer.Serialize(remote), now, cancellationToken);
    }

    private static async Task<(bool Handled, bool Conflict)> HandleTransferredEventPullAsync(
        Persistence.MeridianDeskDbContext db, ConnectedAccount account, CalendarSource calendar,
        IReadOnlyList<RecordTransferOperation> operations, RemoteEventPayload remote,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var candidates = operations.Where(o => o.RecordKind == TransferRecordKind.Event && o.SourceAccountId == account.Id && IsActiveTransfer(o.State)).Select(o => o.RecordId).ToArray();
        var eventId = await db.ScheduleEvents.Where(e => candidates.Contains(e.Id) && e.CalendarSourceId == calendar.Id && e.ExternalEventId == remote.ExternalEventId)
            .Select(e => new { e.Id, e.RemoteETag }).FirstOrDefaultAsync(cancellationToken);
        var operation = eventId is null ? null : operations.FirstOrDefault(o => o.RecordId == eventId.Id && o.RecordKind == TransferRecordKind.Event && o.SourceAccountId == account.Id && IsActiveTransfer(o.State));
        if (operation is null) return (false, false);
        return await FlagTransferSourceChangeAsync(db, operation, eventId!.RemoteETag ?? operation.SourceRemoteVersion, remote.ETag,
            JsonSerializer.Serialize(remote), now, cancellationToken);
    }

    private static async Task<(bool Handled, bool Conflict)> HandleTransferredTaskPullAsync(
        Persistence.MeridianDeskDbContext db, ConnectedAccount account, TaskListSource list,
        IReadOnlyList<RecordTransferOperation> operations, RemoteTaskPayload remote,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        var candidates = operations.Where(o => o.RecordKind == TransferRecordKind.Task && o.SourceAccountId == account.Id && IsActiveTransfer(o.State)).Select(o => o.RecordId).ToArray();
        var taskId = await db.TodoTasks.Where(t => candidates.Contains(t.Id) && t.TaskListSourceId == list.Id && t.ExternalTaskId == remote.ExternalTaskId)
            .Select(t => new { t.Id, t.RemoteETag }).FirstOrDefaultAsync(cancellationToken);
        var operation = taskId is null ? null : operations.FirstOrDefault(o => o.RecordId == taskId.Id && o.RecordKind == TransferRecordKind.Task && o.SourceAccountId == account.Id && IsActiveTransfer(o.State));
        if (operation is null) return (false, false);
        return await FlagTransferSourceChangeAsync(db, operation, taskId!.RemoteETag ?? operation.SourceRemoteVersion, remote.ETag,
            JsonSerializer.Serialize(remote), now, cancellationToken);
    }

    private static bool IsActiveTransfer(TransferOperationState state) =>
        state is TransferOperationState.Deferred or TransferOperationState.Validating or TransferOperationState.ReadyToApply or TransferOperationState.DestinationApplied or TransferOperationState.Conflict;

    private static async Task<(bool Handled, bool Conflict)> FlagTransferSourceChangeAsync(
        Persistence.MeridianDeskDbContext db, RecordTransferOperation operation, string? baselineVersion, string remoteVersion,
        string remoteSnapshotJson, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var expectedVersion = operation.SourceRemoteVersion ?? baselineVersion;
        var changed = !string.IsNullOrWhiteSpace(expectedVersion) &&
            !string.Equals(expectedVersion, remoteVersion, StringComparison.Ordinal);
        if (changed)
        {
            operation.State = TransferOperationState.Conflict;
            operation.RemoteSourceSnapshotJson = remoteSnapshotJson;
            operation.LastError = "A origem Google mudou durante a transferência. O pull foi retido; audite a origem antes de continuar.";
            operation.UpdatedAtUtc = now;
            await db.SaveChangesAsync(cancellationToken);
        }
        // While transfer owns the source identity, never reconcile the same remote item into
        // the local draft. A changed ETag remains available in the journal for audit.
        return (true, changed);
    }

    private static async Task<bool> ReconcileRemoteEventAsync(
        Persistence.MeridianDeskDbContext db,
        CalendarSource cal,
        RemoteEventPayload remote,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var ev = await db.ScheduleEvents.FirstOrDefaultAsync(
            e => e.CalendarSourceId == cal.Id && e.ExternalEventId == remote.ExternalEventId,
            cancellationToken);

        var remoteSnap = EventAuditSnapshot.FromRemote(remote);

        if (ev is null)
        {
            db.ScheduleEvents.Add(new ScheduleEvent
            {
                OwnerAccountId = cal.ConnectedAccountId,
                CalendarSourceId = cal.Id,
                ExternalEventId = remote.ExternalEventId,
                RecurringEventId = remote.RecurringEventId,
                RemoteETag = remote.ETag,
                BaseSnapshotJson = remoteSnap.Serialize(),
                Title = remote.Title,
                Description = remote.Description,
                Location = remote.Location,
                StartAtUtc = remote.StartAtUtc,
                EndAtUtc = remote.EndAtUtc,
                TimeZoneId = remote.TimeZoneId,
                IsAllDay = remote.IsAllDay,
                AllDayStartDate = remote.AllDayStartDate,
                AllDayEndDate = remote.AllDayEndDate,
                IsCancelled = remote.IsCancelled,
                SyncState = SyncState.Synced,
                UpdatedAtUtc = now
            });
            return false;
        }

        if (ev.SyncState is SyncState.Pending or SyncState.NeedsAttention &&
            !string.Equals(ev.RemoteETag, remote.ETag, StringComparison.Ordinal))
        {
            var localSnap = EventAuditSnapshot.FromEntity(ev);
            var diffs = EventAuditSnapshot.ComputeDiffs(localSnap, localSnap, remoteSnap);
            if (diffs.Count == 0)
            {
                ev.RemoteETag = remote.ETag;
                ev.BaseSnapshotJson = remoteSnap.Serialize();
                ev.RemoteConflictSnapshotJson = null;
                ev.RemoteConflictETag = null;
                ev.ConflictSummary = null;
                ev.SyncState = SyncState.Synced;
                return false;
            }

            ev.SyncState = SyncState.NeedsAttention;
            ev.RemoteConflictSnapshotJson = remoteSnap.Serialize();
            ev.RemoteConflictETag = remote.ETag;
            ev.ConflictSummary = "Compromisso alterado localmente e no Google Calendar. Edição local preservada.";
            return true;
        }

        if (ev.SyncState == SyncState.Synced && !string.Equals(ev.RemoteETag, remote.ETag, StringComparison.Ordinal))
        {
            ApplyEventSnapshot(ev, remoteSnap, now);
            ev.RemoteETag = remote.ETag;
            ev.BaseSnapshotJson = remoteSnap.Serialize();
        }
        else if (ev.SyncState == SyncState.Synced && string.IsNullOrWhiteSpace(ev.BaseSnapshotJson))
        {
            ev.BaseSnapshotJson = EventAuditSnapshot.FromEntity(ev).Serialize();
        }

        return false;
    }

    private static async Task<bool> ReconcileRemoteTaskAsync(
        Persistence.MeridianDeskDbContext db,
        TaskListSource list,
        RemoteTaskPayload remote,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var task = await db.TodoTasks.FirstOrDefaultAsync(
            t => t.TaskListSourceId == list.Id && t.ExternalTaskId == remote.ExternalTaskId,
            cancellationToken);

        var remoteSnap = TaskAuditSnapshot.FromRemote(remote);

        if (task is null)
        {
            db.TodoTasks.Add(new TodoTask
            {
                OwnerAccountId = list.ConnectedAccountId,
                TaskListSourceId = list.Id,
                ExternalTaskId = remote.ExternalTaskId,
                RemoteETag = remote.ETag,
                BaseSnapshotJson = remoteSnap.Serialize(),
                ListName = list.Name,
                Title = remote.Title,
                Notes = remote.Notes,
                DueDate = remote.DueDate,
                IsCompleted = remote.IsCompleted,
                CompletedAtUtc = remote.CompletedAtUtc,
                SyncState = SyncState.Synced,
                UpdatedAtUtc = now
            });
            return false;
        }

        if (task.SyncState is SyncState.Pending or SyncState.NeedsAttention &&
            !string.Equals(task.RemoteETag, remote.ETag, StringComparison.Ordinal))
        {
            var localSnap = TaskAuditSnapshot.FromEntity(task);
            var diffs = TaskAuditSnapshot.ComputeDiffs(localSnap, localSnap, remoteSnap);
            if (diffs.Count == 0)
            {
                task.RemoteETag = remote.ETag;
                task.BaseSnapshotJson = remoteSnap.Serialize();
                task.RemoteConflictSnapshotJson = null;
                task.RemoteConflictETag = null;
                task.ConflictSummary = null;
                task.SyncState = SyncState.Synced;
                return false;
            }

            task.SyncState = SyncState.NeedsAttention;
            task.RemoteConflictSnapshotJson = remoteSnap.Serialize();
            task.RemoteConflictETag = remote.ETag;
            task.ConflictSummary = "Tarefa alterada localmente e no Google Tasks. Edição local preservada.";
            return true;
        }

        if (task.SyncState == SyncState.Synced && !string.Equals(task.RemoteETag, remote.ETag, StringComparison.Ordinal))
        {
            ApplyTaskSnapshot(task, remoteSnap, now);
            task.RemoteETag = remote.ETag;
            task.BaseSnapshotJson = remoteSnap.Serialize();
        }
        else if (task.SyncState == SyncState.Synced && string.IsNullOrWhiteSpace(task.BaseSnapshotJson))
        {
            task.BaseSnapshotJson = TaskAuditSnapshot.FromEntity(task).Serialize();
        }

        return false;
    }

    private static void ApplyContactSnapshotToPerson(Person person, ContactAuditSnapshot snap, DateTimeOffset now)
    {
        person.FullName = string.IsNullOrWhiteSpace(snap.FullName) ? person.FullName : snap.FullName;
        person.Nickname = snap.Nickname;
        person.BirthdayMonth = snap.BirthdayMonth;
        person.BirthdayDay = snap.BirthdayDay;
        person.BirthdayYear = snap.BirthdayYear;
        person.Notes = snap.Notes;

        person.Phones.Clear();
        foreach (var p in snap.Phones)
        {
            var (norm, fix) = PhoneNormalizer.Normalize(p.Value);
            person.Phones.Add(new PersonPhone
            {
                PersonId = person.Id,
                RawNumber = p.Value,
                NormalizedE164 = norm,
                Label = p.Label,
                IsWhatsApp = string.Equals(p.Label, "Celular", StringComparison.OrdinalIgnoreCase),
                NeedsRegionCorrection = fix
            });
        }

        person.Emails.Clear();
        foreach (var e in snap.Emails)
        {
            person.Emails.Add(new PersonEmail
            {
                PersonId = person.Id,
                Email = e.Value,
                NormalizedEmail = PhoneNormalizer.NormalizeEmail(e.Value),
                Label = e.Label
            });
        }

        person.Addresses.Clear();
        foreach (var a in snap.Addresses)
        {
            person.Addresses.Add(new PersonAddress
            {
                PersonId = person.Id,
                AddressText = a.Value,
                Label = a.Label
            });
        }

        person.UpdatedAtUtc = now;
    }

    private static void ApplyEventSnapshot(ScheduleEvent ev, EventAuditSnapshot snap, DateTimeOffset now)
    {
        ev.Title = snap.Title;
        ev.Description = snap.Description;
        ev.Location = snap.Location;
        ev.StartAtUtc = snap.StartAtUtc;
        ev.EndAtUtc = snap.EndAtUtc;
        ev.TimeZoneId = snap.TimeZoneId;
        ev.IsAllDay = snap.IsAllDay;
        ev.AllDayStartDate = snap.AllDayStartDate;
        ev.AllDayEndDate = snap.AllDayEndDate;
        ev.IsCancelled = snap.IsCancelled;
        ev.UpdatedAtUtc = now;
    }

    private static void ApplyTaskSnapshot(TodoTask task, TaskAuditSnapshot snap, DateTimeOffset now)
    {
        task.Title = snap.Title;
        task.Notes = snap.Notes;
        task.DueDate = snap.DueDate;
        task.IsCompleted = snap.IsCompleted;
        task.CompletedAtUtc = snap.IsCompleted ? (task.CompletedAtUtc ?? now) : null;
        task.UpdatedAtUtc = now;
    }

    private static string? TryExtractTitleFromDeleteJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("Title", out var t))
            {
                return t.GetString();
            }
        }
        catch
        {
            // ignore
        }
        return null;
    }

    public sealed record DeleteRemoteRef(string ContainerExternalId, string ItemExternalId, string? Title = null);
}
