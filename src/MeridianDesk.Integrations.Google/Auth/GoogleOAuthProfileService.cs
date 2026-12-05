using MeridianDesk.Core.Common;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Sync;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Integrations.Google;

/// <summary>
/// Manages per-person OAuth configurations protected by the local Meridian vault.
/// </summary>
public sealed class GoogleOAuthProfileService(IVaultSession vaultSession, TimeProvider timeProvider) : IOAuthProfileService
{
    public async Task<IReadOnlyList<OAuthProfileSummary>> ListAsync(CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        var profiles = await db.GoogleOAuthProfiles.AsNoTracking().OrderBy(p => p.Name).ToListAsync(cancellationToken);
        var accountCounts = await db.ConnectedAccounts.AsNoTracking()
            .Where(a => a.OAuthProfileId.HasValue)
            .GroupBy(a => a.OAuthProfileId!.Value)
            .Select(g => new { Id = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Id, x => x.Count, cancellationToken);
        return profiles.Select(profile =>
        {
            var id = vaultSession.UnprotectSecret(profile.EncryptedClientId, VaultCrypto.GoogleOAuthClientIdPurpose) ?? string.Empty;
            var masked = id.Length < 12 ? "••••••••" : $"{id[..6]}…{id[^5..]}";
            return new OAuthProfileSummary(profile.Id, profile.Name, masked, accountCounts.GetValueOrDefault(profile.Id));
        }).ToList();
    }

    public async Task<OAuthProfileSummary> SaveAsync(
        string name,
        GoogleOAuthClientCredentials credentials,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        var cleanName = (name ?? string.Empty).Trim();
        var clientId = (credentials.ClientId ?? string.Empty).Trim();
        var clientSecret = string.IsNullOrWhiteSpace(credentials.ClientSecret) ? null : credentials.ClientSecret.Trim();
        if (cleanName.Length is < 1 or > 128)
            throw new UserSafeException(Strings.GoogleAuth_ProfileNameLength);
        if (clientId.Length is < 8 or > 512)
            throw new UserSafeException(Strings.GoogleAuth_InvalidClientId);

        using var db = vaultSession.CreateDbContext();
        var duplicateName = await db.GoogleOAuthProfiles.AnyAsync(p => p.Name.ToLower() == cleanName.ToLower(), cancellationToken);
        if (duplicateName)
            throw new UserSafeException(Strings.GoogleAuth_ProfileNameExists);
        var now = timeProvider.GetUtcNow();
        var profile = new GoogleOAuthProfile
        {
            Name = cleanName,
            EncryptedClientId = vaultSession.ProtectSecret(clientId, VaultCrypto.GoogleOAuthClientIdPurpose),
            EncryptedClientSecret = clientSecret is null ? null : vaultSession.ProtectSecret(clientSecret, VaultCrypto.GoogleOAuthClientSecretPurpose),
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
        db.GoogleOAuthProfiles.Add(profile);
        await db.SaveChangesAsync(cancellationToken);
        var masked = clientId.Length < 12 ? "••••••••" : $"{clientId[..6]}…{clientId[^5..]}";
        return new OAuthProfileSummary(profile.Id, profile.Name, masked, 0);
    }

    public async Task RenameAsync(Guid profileId, string name, CancellationToken cancellationToken = default)
    {
        var cleanName = (name ?? string.Empty).Trim();
        if (cleanName.Length is < 1 or > 128)
            throw new UserSafeException(Strings.GoogleAuth_ProfileNameLength);
        using var db = vaultSession.CreateDbContext();
        var profile = await db.GoogleOAuthProfiles.FirstOrDefaultAsync(p => p.Id == profileId, cancellationToken)
            ?? throw new UserSafeException(Strings.GoogleAuth_ProfileNotFound);
        if (await db.GoogleOAuthProfiles.AnyAsync(p => p.Id != profileId && p.Name.ToLower() == cleanName.ToLower(), cancellationToken))
            throw new UserSafeException(Strings.GoogleAuth_ProfileNameExists);
        profile.Name = cleanName;
        profile.UpdatedAtUtc = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task DeleteAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        if (await db.ConnectedAccounts.AnyAsync(a => a.OAuthProfileId == profileId, cancellationToken))
            throw new UserSafeException(Strings.GoogleAuth_ProfileInUse);
        var profile = await db.GoogleOAuthProfiles.FirstOrDefaultAsync(p => p.Id == profileId, cancellationToken)
            ?? throw new UserSafeException(Strings.GoogleAuth_ProfileNotFound);
        db.GoogleOAuthProfiles.Remove(profile);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<GoogleOAuthClientCredentials> GetCredentialsAsync(Guid profileId, CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        var profile = await db.GoogleOAuthProfiles.AsNoTracking().FirstOrDefaultAsync(p => p.Id == profileId, cancellationToken)
            ?? throw new UserSafeException(Strings.GoogleAuth_ProfileNotFound);
        var id = vaultSession.UnprotectSecret(profile.EncryptedClientId, VaultCrypto.GoogleOAuthClientIdPurpose);
        var secret = vaultSession.UnprotectSecret(profile.EncryptedClientSecret, VaultCrypto.GoogleOAuthClientSecretPurpose);
        if (string.IsNullOrWhiteSpace(id))
            throw new UserSafeException(Strings.GoogleAuth_ProfileCredsDecryptFailed);
        return new GoogleOAuthClientCredentials(id, secret);
    }
}
