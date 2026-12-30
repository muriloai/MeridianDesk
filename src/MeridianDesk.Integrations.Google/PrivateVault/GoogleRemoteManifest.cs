using System.Security.Cryptography;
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
    DateTimeOffset LastSyncedWriteAtUtc,
    string? ActiveSegmentGenerationId = null);

/// <summary>
/// Self-contained encrypted payload for a manual cloud backup stored in Drive appDataFolder.
/// Independent of active stream compaction and of any other backup version.
/// </summary>
public sealed record ManualCloudBackupPayload(
    int BackupFormatVersion,
    string BackupId,
    string GoogleAccountId,
    int SchemaVersion,
    string SeriesLabel,
    DateTimeOffset CreatedAtUtc,
    IReadOnlyList<string> IncludedDomains,
    Dictionary<string, string> Records,
    IReadOnlyList<string> PendingKeys);

public static class GoogleRemoteManifestCodec
{
    public const string ManifestFileName = "meridian-remote-head.json";
    public const string BackupFilePrefix = "meridian-private-vault-bkp-";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static string GetStreamPrefixForSchema(int remoteSchemaVersion) =>
        $"meridian-private-vault-s{remoteSchemaVersion}-";

    public static string BuildManualBackupFileName(int schemaVersion, DateTimeOffset utcNow, string backupId) =>
        $"{BackupFilePrefix}s{schemaVersion}-{utcNow:yyyyMMdd-HHmmss}-{backupId}.json";

    public static string BuildManualBackupKeyFileName(string dataFileName) =>
        $"{dataFileName}.key.json";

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
            CryptographicOperations.ZeroMemory(json);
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
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public static (byte[] EncryptedBytes, string Sha256Hex) EncryptManualBackup(
        string externalAccountId,
        byte[] accountKey,
        ManualCloudBackupPayload payload)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        try
        {
            var sha = Convert.ToHexString(SHA256.HashData(json)).ToLowerInvariant();
            var encrypted = GooglePrivateVaultCipher.Encrypt(externalAccountId, accountKey, json);
            return (encrypted, sha);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(json);
        }
    }

    public static (ManualCloudBackupPayload Payload, string Sha256Hex) DecryptManualBackup(
        string externalAccountId,
        byte[] accountKey,
        byte[] encrypted,
        string? expectedSha256Hex = null)
    {
        var plaintext = GooglePrivateVaultCipher.Decrypt(externalAccountId, accountKey, encrypted);
        try
        {
            var actualSha = Convert.ToHexString(SHA256.HashData(plaintext)).ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(expectedSha256Hex) &&
                !string.Equals(actualSha, expectedSha256Hex, StringComparison.OrdinalIgnoreCase))
            {
                throw new CryptographicException("Manual cloud backup SHA-256 verification failed.");
            }

            var payload = JsonSerializer.Deserialize<ManualCloudBackupPayload>(plaintext, JsonOptions)
                ?? throw new InvalidDataException("Invalid manual cloud backup payload.");
            if (!string.Equals(payload.GoogleAccountId, externalAccountId, StringComparison.Ordinal))
                throw new InvalidDataException("Manual cloud backup belongs to a different Google account.");

            return (payload, actualSha);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }
}
