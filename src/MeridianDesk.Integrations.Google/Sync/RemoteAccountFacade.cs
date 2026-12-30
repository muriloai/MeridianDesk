using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Integrations.Google;

/// <summary>
/// Provider-agnostic facade exposing remote compatibility checks without leaking Google types to UI/App.
/// </summary>
public sealed class RemoteAccountFacade(
    IVaultSession vaultSession,
    IEnumerable<IRemoteCompatibilityProbe> probes) : IRemoteAccountFacade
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
}
