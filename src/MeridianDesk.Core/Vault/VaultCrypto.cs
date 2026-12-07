using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Konscious.Security.Cryptography;

namespace MeridianDesk.Core.Vault;

public sealed record Argon2Parameters(int MemorySizeKb, int Iterations, int DegreeOfParallelism)
{
    public static Argon2Parameters Interactive => new(65536, 3, 4);
    public static Argon2Parameters FastForTests => new(8192, 1, 1);
}

public sealed record KeyEnvelope(
    string SaltBase64,
    string NonceBase64,
    string CiphertextBase64,
    string TagBase64,
    Argon2Parameters Kdf);

public sealed record VaultMetadata(
    int FormatVersion,
    Guid VaultId,
    int SchemaVersion,
    KeyEnvelope PasswordEnvelope,
    KeyEnvelope RecoveryEnvelope,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc,
    string DisplayName = "");

public static class VaultCrypto
{
    private const int KeySizeBytes = 32;
    private const int SaltSizeBytes = 16;
    private const int NonceSizeBytes = 12;
    private const int TagSizeBytes = 16;
    public const string SecretCipherPrefix = "enc:v1:";
    public const string OAuthClientIdPurpose = "meridian-desk:secret:google-oauth-client-id:v1";
    public const string OAuthClientSecretPurpose = "meridian-desk:secret:google-oauth-client-secret:v1";
    public const string AccountAccessTokenPurpose = "meridian-desk:secret:google-access-token:v1";
    public const string AccountRefreshTokenPurpose = "meridian-desk:secret:google-refresh-token:v1";
    public const string PrivateArchiveKeyPurpose = "meridian-desk:google-private-vault-account-key:v1";
    private static readonly byte[] PasswordAad = Encoding.UTF8.GetBytes("meridian-desk:vault-key:password:v1");
    private static readonly byte[] RecoveryAad = Encoding.UTF8.GetBytes("meridian-desk:vault-key:recovery:v1");

    public static byte[] GenerateMasterKey() => RandomNumberGenerator.GetBytes(KeySizeBytes);

    public static string GenerateRecoveryKey()
    {
        // 160 bits encoded in 8 groups of 4 base32-like characters
        const string alphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";
        var bytes = RandomNumberGenerator.GetBytes(32);
        var chars = new char[32];
        for (var i = 0; i < 32; i++)
        {
            chars[i] = alphabet[bytes[i] % alphabet.Length];
        }

        var parts = new string[8];
        for (var i = 0; i < 8; i++)
        {
            parts[i] = new string(chars, i * 4, 4);
        }

        return string.Join('-', parts);
    }

    public static string NormalizeRecoveryKey(string recoveryKey)
    {
        var sb = new StringBuilder(recoveryKey.Length);
        foreach (var ch in recoveryKey)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToUpperInvariant(ch));
            }
        }
        return sb.ToString();
    }

    public static (VaultMetadata Metadata, string RecoveryKey) CreateVaultMetadata(
        byte[] masterKey,
        string password,
        int schemaVersion,
        DateTimeOffset nowUtc,
        Argon2Parameters? kdf = null)
    {
        if (masterKey.Length != KeySizeBytes)
        {
            throw new ArgumentException(MeridianDesk.Core.Resources.Strings.Core_MasterKeyLengthError, nameof(masterKey));
        }

        var parameters = kdf ?? Argon2Parameters.Interactive;
        var recoveryKey = GenerateRecoveryKey();
        var passwordEnvelope = ProtectMasterKey(masterKey, password, PasswordAad, parameters);
        var recoveryEnvelope = ProtectMasterKey(masterKey, NormalizeRecoveryKey(recoveryKey), RecoveryAad, parameters);

        var metadata = new VaultMetadata(
            FormatVersion: 1,
            VaultId: Guid.NewGuid(),
            SchemaVersion: schemaVersion,
            PasswordEnvelope: passwordEnvelope,
            RecoveryEnvelope: recoveryEnvelope,
            CreatedAtUtc: nowUtc,
            UpdatedAtUtc: nowUtc);

        return (metadata, recoveryKey);
    }

    public static (MdVaultHeaderData Header, string RecoveryKey) CreateVaultHeader(
        byte[] masterKey,
        string password,
        int schemaVersion,
        string seriesLabel,
        string minAppVersion,
        string uiLanguage,
        DateTimeOffset nowUtc,
        Argon2Parameters? kdf = null,
        string? currencyCode = null,
        string? defaultPhoneCountryCode = null,
        string? displayName = null)
    {
        var (metadata, recoveryKey) = CreateVaultMetadata(masterKey, password, schemaVersion, nowUtc, kdf);
        var header = new MdVaultHeaderData(
            ContainerFormatVersion: MdVaultHeader.CurrentContainerFormatVersion,
            SequenceNumber: 1,
            SchemaVersion: schemaVersion,
            VaultId: metadata.VaultId,
            CreatedAtUtc: nowUtc,
            LastDataWriteAtUtc: nowUtc,
            UpdatedAtUtc: nowUtc,
            SeriesLabel: seriesLabel,
            MinAppVersion: minAppVersion,
            UiLanguage: string.IsNullOrWhiteSpace(uiLanguage) ? "en" : uiLanguage,
            PasswordEnvelope: metadata.PasswordEnvelope,
            RecoveryEnvelope: metadata.RecoveryEnvelope,
            CurrencyCode: Common.DomainPrimitives.NormalizeCurrencyCode(currencyCode),
            DefaultPhoneCountryCode: People.CountryCallingCodeCatalog.NormalizeDialCode(defaultPhoneCountryCode),
            DisplayName: displayName?.Trim() ?? string.Empty);
        return (header, recoveryKey);
    }

    public static byte[]? TryUnprotectWithPassword(VaultMetadata metadata, string password)
        => TryUnprotectMasterKey(metadata.PasswordEnvelope, password, PasswordAad);

    public static byte[]? TryUnprotectWithRecoveryKey(VaultMetadata metadata, string recoveryKey)
        => TryUnprotectMasterKey(metadata.RecoveryEnvelope, NormalizeRecoveryKey(recoveryKey), RecoveryAad);

    public static VaultMetadata RewrapPassword(
        VaultMetadata metadata,
        byte[] masterKey,
        string newPassword,
        DateTimeOffset nowUtc,
        Argon2Parameters? kdf = null)
    {
        var parameters = kdf ?? metadata.PasswordEnvelope.Kdf;
        var newEnvelope = ProtectMasterKey(masterKey, newPassword, PasswordAad, parameters);
        return metadata with
        {
            PasswordEnvelope = newEnvelope,
            UpdatedAtUtc = nowUtc
        };
    }

    public static string ToSqliteHexKey(byte[] masterKey)
        => $"x'{Convert.ToHexString(masterKey)}'";

    public static KeyEnvelope ProtectMasterKey(
        byte[] masterKey,
        string secret,
        byte[] associatedData,
        Argon2Parameters parameters)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSizeBytes);
        var nonce = RandomNumberGenerator.GetBytes(NonceSizeBytes);
        var tag = new byte[TagSizeBytes];
        var ciphertext = new byte[masterKey.Length];

        var kek = DeriveKey(secret, salt, parameters);
        try
        {
            using var aes = new AesGcm(kek, TagSizeBytes);
            aes.Encrypt(nonce, masterKey, ciphertext, tag, associatedData);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }

        return new KeyEnvelope(
            Convert.ToBase64String(salt),
            Convert.ToBase64String(nonce),
            Convert.ToBase64String(ciphertext),
            Convert.ToBase64String(tag),
            parameters);
    }

    private static byte[]? TryUnprotectMasterKey(KeyEnvelope envelope, string secret, byte[] associatedData)
    {
        var salt = Convert.FromBase64String(envelope.SaltBase64);
        var nonce = Convert.FromBase64String(envelope.NonceBase64);
        var ciphertext = Convert.FromBase64String(envelope.CiphertextBase64);
        var tag = Convert.FromBase64String(envelope.TagBase64);
        var plaintext = new byte[ciphertext.Length];

        var kek = DeriveKey(secret, salt, envelope.Kdf);
        try
        {
            using var aes = new AesGcm(kek, TagSizeBytes);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, associatedData);
            return plaintext;
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(plaintext);
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
    }

    private static byte[] DeriveKey(string secret, byte[] salt, Argon2Parameters parameters)
    {
        var secretBytes = Encoding.UTF8.GetBytes(secret);
        try
        {
            using var argon2 = new Argon2id(secretBytes)
            {
                Salt = salt,
                MemorySize = parameters.MemorySizeKb,
                Iterations = parameters.Iterations,
                DegreeOfParallelism = parameters.DegreeOfParallelism
            };
            return argon2.GetBytes(KeySizeBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secretBytes);
        }
    }

    public static string ProtectSecret(ReadOnlySpan<byte> masterKey, string plaintext, string purpose)
    {
        if (masterKey.Length != KeySizeBytes)
        {
            throw new ArgumentException(MeridianDesk.Core.Resources.Strings.Core_MasterKeyLengthError, nameof(masterKey));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        var aad = Encoding.UTF8.GetBytes(purpose);
        var plainBytes = Encoding.UTF8.GetBytes(plaintext);
        var nonce = RandomNumberGenerator.GetBytes(NonceSizeBytes);
        var tag = new byte[TagSizeBytes];
        var ciphertext = new byte[plainBytes.Length];
        var subKey = new byte[KeySizeBytes];

        try
        {
            HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, subKey, nonce, aad);
            using var aes = new AesGcm(subKey, TagSizeBytes);
            aes.Encrypt(nonce, plainBytes, ciphertext, tag, aad);

            var packed = new byte[NonceSizeBytes + TagSizeBytes + ciphertext.Length];
            Buffer.BlockCopy(nonce, 0, packed, 0, NonceSizeBytes);
            Buffer.BlockCopy(tag, 0, packed, NonceSizeBytes, TagSizeBytes);
            Buffer.BlockCopy(ciphertext, 0, packed, NonceSizeBytes + TagSizeBytes, ciphertext.Length);
            return SecretCipherPrefix + Convert.ToBase64String(packed);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(subKey);
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    public static string? TryUnprotectSecret(ReadOnlySpan<byte> masterKey, string? protectedValue, string purpose)
    {
        if (string.IsNullOrWhiteSpace(protectedValue))
        {
            return null;
        }

        if (masterKey.Length != KeySizeBytes)
        {
            throw new ArgumentException(MeridianDesk.Core.Resources.Strings.Core_MasterKeyLengthError, nameof(masterKey));
        }

        if (!protectedValue.StartsWith(SecretCipherPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        byte[] packed;
        try
        {
            packed = Convert.FromBase64String(protectedValue[SecretCipherPrefix.Length..]);
        }
        catch (FormatException)
        {
            return null;
        }

        if (packed.Length < NonceSizeBytes + TagSizeBytes)
        {
            return null;
        }

        var aad = Encoding.UTF8.GetBytes(purpose);
        var nonce = packed.AsSpan(0, NonceSizeBytes);
        var tag = packed.AsSpan(NonceSizeBytes, TagSizeBytes);
        var ciphertext = packed.AsSpan(NonceSizeBytes + TagSizeBytes);
        var plainBytes = new byte[ciphertext.Length];
        var subKey = new byte[KeySizeBytes];

        try
        {
            HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, subKey, nonce, aad);
            using var aes = new AesGcm(subKey, TagSizeBytes);
            aes.Decrypt(nonce, ciphertext, tag, plainBytes, aad);
            return Encoding.UTF8.GetString(plainBytes);
        }
        catch (CryptographicException)
        {
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(subKey);
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    public static string SerializeMetadata(VaultMetadata metadata)
        => JsonSerializer.Serialize(metadata, new JsonSerializerOptions { WriteIndented = true });

    public static VaultMetadata? DeserializeMetadata(string json)
        => JsonSerializer.Deserialize<VaultMetadata>(json);
}
