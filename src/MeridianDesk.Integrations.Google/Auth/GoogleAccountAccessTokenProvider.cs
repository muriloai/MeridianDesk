using System.Net;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Integrations.Google;

/// <summary>
/// Obtains a usable token with the OAuth profile assigned to one connected account.
/// </summary>
public sealed class GoogleAccountAccessTokenProvider(
    IVaultSession vaultSession,
    IGoogleAuthPort authPort,
    TimeProvider timeProvider)
{
    public async Task<string> GetValidAccessTokenAsync(ConnectedAccount account, CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(account.EncryptedAccessToken) &&
            account.TokenExpiresAtUtc.HasValue &&
            account.TokenExpiresAtUtc.Value > timeProvider.GetUtcNow().AddMinutes(2))
        {
            var access = DecryptToken(account.EncryptedAccessToken, VaultCrypto.GoogleAccountAccessTokenPurpose);
            if (!string.IsNullOrWhiteSpace(access))
                return access;
        }

        var refresh = !string.IsNullOrWhiteSpace(account.EncryptedRefreshToken)
            ? DecryptToken(account.EncryptedRefreshToken, VaultCrypto.GoogleAccountRefreshTokenPurpose)
            : null;
        if (string.IsNullOrWhiteSpace(refresh))
            throw new HttpRequestException(Strings.GoogleAuth_MissingRefreshToken, null, HttpStatusCode.Unauthorized);

        GoogleOAuthClientCredentials credentials;
        if (account.OAuthProfileId is Guid profileId)
        {
            using var db = vaultSession.CreateDbContext();
            var profile = await db.GoogleOAuthProfiles.AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == profileId, cancellationToken);
            if (profile is null)
                throw new UserSafeException(Strings.GoogleAuth_ProfileMissing);
            var clientId = vaultSession.UnprotectSecret(profile.EncryptedClientId, VaultCrypto.GoogleOAuthClientIdPurpose);
            var clientSecret = vaultSession.UnprotectSecret(profile.EncryptedClientSecret, VaultCrypto.GoogleOAuthClientSecretPurpose);
            if (string.IsNullOrWhiteSpace(clientId))
                throw new UserSafeException(Strings.GoogleAuth_ProfileDecryptFailed);
            credentials = new GoogleOAuthClientCredentials(clientId, clientSecret);
        }
        else
        {
            // Accounts must remain bound to the exact Client ID that minted their refresh token.
            throw new UserSafeException(Strings.GoogleAuth_NoLinkedProfile);
        }

        var refreshed = await authPort.RefreshTokenAsync(refresh, credentials, cancellationToken);
        account.EncryptedAccessToken = vaultSession.ProtectSecret(refreshed.AccessToken, VaultCrypto.GoogleAccountAccessTokenPurpose);
        account.TokenExpiresAtUtc = refreshed.ExpiresAtUtc;
        return refreshed.AccessToken;
    }

    private string? DecryptToken(string value, string purpose) => value.StartsWith(VaultCrypto.SecretCipherPrefix, StringComparison.Ordinal)
        ? vaultSession.UnprotectSecret(value, purpose)
        : value;
}
