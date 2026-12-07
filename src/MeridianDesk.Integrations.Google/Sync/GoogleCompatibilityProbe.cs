using System.Net;
using System.Net.NetworkInformation;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Integrations.Google;

public interface IGoogleCompatibilityEndpoint
{
    bool IsNetworkAvailable();
    Task<GoogleEndpointHealthResponse> CheckContractAsync(CancellationToken cancellationToken = default);
}

public sealed record GoogleEndpointHealthResponse(
    bool Reachable,
    HttpStatusCode StatusCode,
    string? ErrorCode = null);

public sealed class HttpGoogleCompatibilityEndpoint(HttpClient httpClient) : IGoogleCompatibilityEndpoint
{
    private const string DiscoveryProbeUrl = "https://accounts.google.com/.well-known/openid-configuration";

    public bool IsNetworkAvailable()
    {
        try
        {
            return NetworkInterface.GetIsNetworkAvailable();
        }
        catch
        {
            return true;
        }
    }

    public async Task<GoogleEndpointHealthResponse> CheckContractAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, DiscoveryProbeUrl);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            using var res = await httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            return new GoogleEndpointHealthResponse(true, res.StatusCode);
        }
        catch (HttpRequestException ex) when (ex.StatusCode.HasValue)
        {
            return new GoogleEndpointHealthResponse(true, ex.StatusCode.Value);
        }
        catch (Exception)
        {
            return new GoogleEndpointHealthResponse(false, HttpStatusCode.ServiceUnavailable);
        }
    }
}

/// <summary>
/// Proactively checks whether Google API contracts and remote cloud vault versions remain
/// compatible with this Meridian Desk release before connecting or right after unlocking a vault.
/// </summary>
public sealed class GoogleCompatibilityProbe(
    IVaultSession vaultSession,
    IGoogleCompatibilityEndpoint endpoint,
    GooglePrivateVaultSyncService? privateVaultSync = null,
    GoogleAccountAccessTokenProvider? accessTokenProvider = null) : IRemoteCompatibilityProbe
{
    public AccountProviderKind Provider => AccountProviderKind.Google;

    public async Task<RemoteCompatibilityResult> CheckPreConnectCompatibilityAsync(CancellationToken cancellationToken = default)
    {
        if (!endpoint.IsNetworkAvailable())
        {
            return new RemoteCompatibilityResult(
                SyncHealthStatus.Offline,
                null,
                null,
                null,
                Strings.GoogleCompat_OfflineNotice);
        }

        var health = await endpoint.CheckContractAsync(cancellationToken);
        if (!health.Reachable)
        {
            return new RemoteCompatibilityResult(
                SyncHealthStatus.Offline,
                null,
                null,
                null,
                Strings.GoogleCompat_OfflineNotice);
        }

        if (IsContractIncompatibleStatus(health.StatusCode))
        {
            return new RemoteCompatibilityResult(
                SyncHealthStatus.RequiresAppUpdate,
                null,
                null,
                null,
                Strings.GoogleCompat_RequiresAppUpdate);
        }

        return new RemoteCompatibilityResult(
            SyncHealthStatus.Healthy,
            privateVaultSync?.CurrentRemoteSchemaVersion ?? 1,
            privateVaultSync?.CurrentRemoteSeriesLabel ?? "v1.0",
            null,
            null);
    }

    public async Task<RemoteCompatibilityResult> CheckAccountCompatibilityAsync(
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        if (!endpoint.IsNetworkAvailable())
        {
            return new RemoteCompatibilityResult(
                SyncHealthStatus.Offline,
                null,
                null,
                null,
                Strings.GoogleCompat_OfflineNotice);
        }

        var health = await endpoint.CheckContractAsync(cancellationToken);
        if (!health.Reachable)
        {
            return new RemoteCompatibilityResult(
                SyncHealthStatus.Offline,
                null,
                null,
                null,
                Strings.GoogleCompat_OfflineNotice);
        }

        if (IsContractIncompatibleStatus(health.StatusCode))
        {
            return new RemoteCompatibilityResult(
                SyncHealthStatus.RequiresAppUpdate,
                null,
                null,
                null,
                Strings.GoogleCompat_RequiresAppUpdate);
        }

        if (privateVaultSync is null || accessTokenProvider is null || !vaultSession.IsVaultOpened)
        {
            return new RemoteCompatibilityResult(SyncHealthStatus.Healthy, 1, "v1.0", null, null);
        }

        using var db = vaultSession.CreateDbContext();
        var account = await db.ConnectedAccounts.AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken);
        if (account is null ||
            !account.EnableMeridianDataBackup ||
            !account.GrantedScopes.Contains("drive.appdata", StringComparison.OrdinalIgnoreCase))
        {
            return new RemoteCompatibilityResult(SyncHealthStatus.Healthy, null, null, null, null);
        }

        try
        {
            var token = await accessTokenProvider.GetValidAccessTokenAsync(account, cancellationToken);
            return await privateVaultSync.CheckRemoteCompatibilityAsync(db, account, token, cancellationToken);
        }
        catch (HttpRequestException ex) when (ex.StatusCode.HasValue && IsContractIncompatibleStatus(ex.StatusCode.Value))
        {
            return new RemoteCompatibilityResult(
                SyncHealthStatus.RequiresAppUpdate,
                null,
                null,
                null,
                Strings.GoogleCompat_RequiresAppUpdate);
        }
        catch (HttpRequestException)
        {
            return new RemoteCompatibilityResult(
                SyncHealthStatus.Offline,
                null,
                null,
                null,
                Strings.GoogleCompat_OfflineNotice);
        }
    }

    public static bool IsContractIncompatibleStatus(HttpStatusCode code) =>
        code is HttpStatusCode.Gone
            or HttpStatusCode.UpgradeRequired
            or HttpStatusCode.NotFound
            or (HttpStatusCode)400; // Malformed/deprecated contract rejected by Google endpoint
}
