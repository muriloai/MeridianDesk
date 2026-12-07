using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MeridianDesk.Core.Ports;

namespace MeridianDesk.Integrations.Google;

/// <summary>
/// Encrypted remote version pointer stored in Drive appDataFolder as "meridian-remote-head.json".
/// Prevents older clients from overwriting newer remote schemas and indexes immutable cloud .bkp files.
/// </summary>
public sealed record GoogleRemoteHeadManifest(
    int ManifestVersion,
    string GoogleAccountId,
    int ActiveRemoteSchemaVersion,
    string ActiveSeriesLabel,
    string ActiveStreamPrefix,
    string? ActiveHeadCommitId,
    DateTimeOffset LastSyncedWriteAtUtc,
    IReadOnlyList<RemoteCloudBackupInfo> CloudBackups);

public sealed record GoogleFrozenCloudBackupPayload(
    int BackupFormatVersion,
    string GoogleAccountId,
    int SchemaVersion,
    string SeriesLabel,
    string? SourceCommitId,
    DateTimeOffset CreatedAtUtc,
    Dictionary<string, string> Records);

public static class GoogleRemoteManifestCodec
{
    public const string ManifestFileName = "meridian-remote-head.json";
    public const string BackupFilePrefix = "meridian-private-vault-bkp-";
    public const string LegacyV1StreamPrefix = "meridian-private-vault-v2-";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static string GetStreamPrefixForSchema(int remoteSchemaVersion) =>
        remoteSchemaVersion <= 1
            ? LegacyV1StreamPrefix
            : $"meridian-private-vault-s{remoteSchemaVersion}-";

    public static string BuildCloudBackupFileName(int schemaVersion, string seriesLabel, DateTimeOffset utcNow)
    {
        var cleanSeries = seriesLabel.Trim().TrimStart('v', 'V');
        return $"{BackupFilePrefix}s{schemaVersion}-v{cleanSeries}-{utcNow:yyyyMMdd-HHmmss}.bkp";
    }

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

    public static (byte[] EncryptedBytes, string Sha256Hex) EncryptFrozenBackup(
        string externalAccountId,
        byte[] accountKey,
        GoogleFrozenCloudBackupPayload payload)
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

    public static GoogleFrozenCloudBackupPayload DecryptFrozenBackup(
        string externalAccountId,
        byte[] accountKey,
        byte[] encrypted,
        string? expectedSha256Hex = null)
    {
        var plaintext = GooglePrivateVaultCipher.Decrypt(externalAccountId, accountKey, encrypted);
        try
        {
            if (!string.IsNullOrWhiteSpace(expectedSha256Hex))
            {
                var actualSha = Convert.ToHexString(SHA256.HashData(plaintext)).ToLowerInvariant();
                if (!string.Equals(actualSha, expectedSha256Hex, StringComparison.OrdinalIgnoreCase))
                    throw new CryptographicException("Frozen cloud backup SHA-256 verification failed.");
            }

            var payload = JsonSerializer.Deserialize<GoogleFrozenCloudBackupPayload>(plaintext, JsonOptions)
                ?? throw new InvalidDataException("Invalid cloud backup payload.");

            if (!string.Equals(payload.GoogleAccountId, externalAccountId, StringComparison.Ordinal))
                throw new InvalidDataException("Cloud backup belongs to a different Google account.");

            return payload;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }
}
