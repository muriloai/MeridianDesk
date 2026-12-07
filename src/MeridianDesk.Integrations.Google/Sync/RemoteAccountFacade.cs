using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Sync;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Integrations.Google;

/// <summary>
/// Provider-agnostic facade exposing remote compatibility checks, remote schema upgrades,
/// and frozen cloud backup local imports without leaking Google types to UI/App.
/// </summary>
public sealed class RemoteAccountFacade(
    IVaultSession vaultSession,
    IEnumerable<IRemoteCompatibilityProbe> probes,
    GooglePrivateVaultSyncService privateVaultSync,
    GoogleAccountAccessTokenProvider tokenProvider) : IRemoteAccountFacade
{
    private readonly IReadOnlyDictionary<AccountProviderKind, IRemoteCompatibilityProbe> _probes =
        probes.ToDictionary(p => p.Provider);

    public Task<RemoteCompatibilityResult> CheckPreConnectAsync(
        AccountProviderKind provider,
        CancellationToken cancellationToken = default)
    {
        if (_probes.TryGetValue(provider, out var probe))
            return probe.CheckPreConnectCompatibilityAsync(cancellationToken);

        return Task.FromResult(new RemoteCompatibilityResult(SyncHealthStatus.Healthy, null, null, null, null));
    }

    public async Task<IReadOnlyDictionary<Guid, RemoteCompatibilityResult>> CheckAllConnectedAccountsAsync(
        CancellationToken cancellationToken = default)
    {
        var results = new Dictionary<Guid, RemoteCompatibilityResult>();
        if (!vaultSession.IsVaultOpened)
            return results;

        List<(Guid Id, AccountProviderKind Provider)> accounts;
        using (var db = vaultSession.CreateDbContext())
        {
            accounts = await db.ConnectedAccounts.AsNoTracking()
                .Select(a => new ValueTuple<Guid, AccountProviderKind>(a.Id, a.Provider))
                .ToListAsync(cancellationToken);
        }

        foreach (var (id, provider) in accounts)
        {
            if (_probes.TryGetValue(provider, out var probe))
            {
                results[id] = await probe.CheckAccountCompatibilityAsync(id, cancellationToken);
            }
        }

        return results;
    }

    public async Task<RemoteUpgradePreview?> PreviewRemoteUpgradeAsync(
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        if (!vaultSession.IsVaultOpened)
            return null;

        using var db = vaultSession.CreateDbContext();
        var account = await db.ConnectedAccounts.AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken);
        if (account is null || account.Provider != AccountProviderKind.Google)
            return null;

        var token = await tokenProvider.GetValidAccessTokenAsync(account, cancellationToken);
        return await privateVaultSync.PreviewRemoteUpgradeAsync(db, account, token, cancellationToken);
    }

    public async Task<PrivateVaultSyncResult> UpgradeRemoteAccountAsync(
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        var account = await db.ConnectedAccounts.FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken);
        if (account is null)
            return new PrivateVaultSyncResult(0, 0, [], MeridianDesk.Core.Resources.Strings.PrivateVault_GoogleAccountNotFound);

        var token = await tokenProvider.GetValidAccessTokenAsync(account, cancellationToken);
        return await privateVaultSync.UpgradeRemoteAccountAsync(db, account, token, cancellationToken);
    }

    public async Task<PrivateVaultSyncResult> ImportCompatibleCloudBackupLocallyAsync(
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        var account = await db.ConnectedAccounts.FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken);
        if (account is null)
            return new PrivateVaultSyncResult(0, 0, [], MeridianDesk.Core.Resources.Strings.PrivateVault_GoogleAccountNotFound);

        var token = await tokenProvider.GetValidAccessTokenAsync(account, cancellationToken);
        return await privateVaultSync.ImportCompatibleCloudBackupLocallyAsync(db, account, token, cancellationToken);
    }
}
