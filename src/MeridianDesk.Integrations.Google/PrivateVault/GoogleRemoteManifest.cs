using System.Text.Json;

namespace MeridianDesk.Integrations.Google;

/// <summary>
/// Encrypted remote version pointer stored in Drive appDataFolder as "meridian-remote-head.json".
/// Prevents older clients from overwriting newer remote schemas.
/// </summary>
public sealed record GoogleRemoteHeadManifest(
    int ManifestVersion,
    string GoogleAccountId,
    int ActiveRemoteSchemaVersion,
    string ActiveSeriesLabel,
    string ActiveStreamPrefix,
    string? ActiveHeadCommitId,
    DateTimeOffset LastSyncedWriteAtUtc);

public static class GoogleRemoteManifestCodec
{
    public const string ManifestFileName = "meridian-remote-head.json";
    public const string BackupFilePrefix = "meridian-private-vault-bkp-";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static string GetStreamPrefixForSchema(int remoteSchemaVersion) =>
        $"meridian-private-vault-s{remoteSchemaVersion}-";

    public static bool IsProtectedCloudFile(string fileName) =>
        string.Equals(fileName, ManifestFileName, StringComparison.Ordinal) ||
        fileName.StartsWith(BackupFilePrefix, StringComparison.Ordinal);

    public static byte[] EncryptManifest(string externalAccountId, byte[] accountKey, GoogleRemoteHeadManifest manifest)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions);
        try
        {
            return GooglePrivateVaultCipher.Encrypt(externalAccountId, accountKey, json);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(json);
        }
    }

    public static GoogleRemoteHeadManifest? TryDecryptManifest(string externalAccountId, byte[] accountKey, byte[] encrypted)
    {
        var plaintext = GooglePrivateVaultCipher.Decrypt(externalAccountId, accountKey, encrypted);
        try
        {
            var manifest = JsonSerializer.Deserialize<GoogleRemoteHeadManifest>(plaintext, JsonOptions);
            if (manifest is null || !string.Equals(manifest.GoogleAccountId, externalAccountId, StringComparison.Ordinal))
                return null;
            return manifest;
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(plaintext);
        }
    }
}
