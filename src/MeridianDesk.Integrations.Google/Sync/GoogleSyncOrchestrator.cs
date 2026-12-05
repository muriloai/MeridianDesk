using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MeridianDesk.Core.Alerts;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Sync;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Sync;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Integrations.Google;

public sealed partial class GoogleSyncOrchestrator(
    IVaultSession vaultSession,
    IGoogleAuthPort authPort,
    IGoogleSyncPort syncPort,
    TimeProvider timeProvider,
    GooglePrivateVaultSyncService? privateVaultSync = null,
    GoogleAccountAccessTokenProvider? accessTokenProvider = null,
    AccountOperationCoordinator? operationCoordinator = null,
    RecordMutationCoordinator? recordMutationCoordinator = null,
    TransferDiagnosticLog? diagnosticLog = null) : IAccountProviderIntegration
{
    private static readonly JsonSerializerOptions TransferSnapshotJsonOptions = new(JsonSerializerDefaults.Web);
    private readonly AccountOperationCoordinator _operationCoordinator = operationCoordinator ?? new AccountOperationCoordinator();
    private readonly RecordMutationCoordinator _recordMutationCoordinator = recordMutationCoordinator ?? new RecordMutationCoordinator();
    private readonly TransferDiagnosticLog _diagnosticLog = diagnosticLog ?? new TransferDiagnosticLog();
    private sealed record DeletionRecordDetails(Guid? OwnerAccountId, string ContainerExternalId, string ExternalRecordId,
        string? BaseSnapshotJson, string LocalSnapshotJson, string FullSnapshotJson, string Title,
        SyncState OriginalSyncState, string? OriginalConflictSummary);
    private sealed record RemoteDeletionSnapshot(string Json, string ETag, string Title);

    public AccountProviderKind Provider => AccountProviderKind.Google;

    public bool TryParseClientSecretsJson(string json, out string clientId, out string? clientSecret) =>
        GoogleOAuthDesktopAdapter.TryParseClientSecretsJson(json, out clientId, out clientSecret);

    public Task<Result<ConnectedAccount>> ConnectAccountAsync(
        AccountConnectionRequest request,
        CancellationToken cancellationToken = default) =>
        ConnectAccountAsync(
            GoogleScopeCatalog.BuildRequestedScopes(request),
            request.ColorHex,
            request.SyncContacts,
            request.SyncCalendar,
            request.SyncTasks,
            request.PendingCredentials,
            request.EnablePrivateVaultBackup,
            request.OAuthProfileId,
            cancellationToken);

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

        if (currentCount >= ConnectedAccount.MaxAccountsPerProvider)
        {
            return Result<ConnectedAccount>.Fail(
                $"Limite de {ConnectedAccount.MaxAccountsPerProvider} contas Google por cofre atingido.");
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
            if (profile is null)
                return Result<ConnectedAccount>.Fail("Perfil OAuth não encontrado.");
            var profileClientId = vaultSession.UnprotectSecret(profile.EncryptedClientId, VaultCrypto.GoogleOAuthClientIdPurpose);
            var profileClientSecret = vaultSession.UnprotectSecret(profile.EncryptedClientSecret, VaultCrypto.GoogleOAuthClientSecretPurpose);
            if (string.IsNullOrWhiteSpace(profileClientId))
                return Result<ConnectedAccount>.Fail("Credenciais do perfil OAuth não puderam ser lidas.");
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
        await dbCheck.SaveChangesAsync(cancellationToken);
        return Result<ConnectedAccount>.Ok(account);
    }

    private async Task<Guid?> ResolveOrCreateOAuthProfileAsync(
        MeridianDeskDbContext db,
        GoogleOAuthClientCredentials? credentials,
        CancellationToken cancellationToken)
    {
        var profiles = await db.GoogleOAuthProfiles.ToListAsync(cancellationToken);
        string? clientId = credentials?.ClientId;
        string? clientSecret = credentials?.ClientSecret;
        if (string.IsNullOrWhiteSpace(clientId))
        {
            return profiles.Count == 1 ? profiles[0].Id : null;
        }

        // Reuse an identical profile across this person's Google accounts, avoiding duplicate secrets.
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
        db.GoogleOAuthProfiles.RemoveRange(await db.GoogleOAuthProfiles.ToListAsync(cancellationToken));
        await db.SaveChangesAsync(cancellationToken);
    }


    private async Task<string> EnsureValidAccessTokenAsync(ConnectedAccount account, CancellationToken cancellationToken)
    {
        var provider = accessTokenProvider ?? new GoogleAccountAccessTokenProvider(vaultSession, authPort, timeProvider);
        return await provider.GetValidAccessTokenAsync(account, cancellationToken);
    }


    public sealed record DeleteRemoteRef(string ContainerExternalId, string ItemExternalId, string? Title = null);
}
