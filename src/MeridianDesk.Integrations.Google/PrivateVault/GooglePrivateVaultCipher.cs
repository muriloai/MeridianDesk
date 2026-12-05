using System.Security.Cryptography;
using System.Text;

namespace MeridianDesk.Integrations.Google;

/// <summary>
/// AEAD envelope for the Meridian-only account archive.
/// </summary>
public static class GooglePrivateVaultCipher
{
    private static readonly byte[] Prefix = Encoding.ASCII.GetBytes("MDV1");
    private const int KeyLength = 32;
    private const int NonceLength = 12;
    private const int TagLength = 16;

    public static byte[] CreateAccountKey() => RandomNumberGenerator.GetBytes(KeyLength);

    public static byte[] Encrypt(string stableGoogleAccountId, ReadOnlySpan<byte> accountKey, ReadOnlySpan<byte> plaintext)
    {
        if (accountKey.Length != KeyLength)
            throw new ArgumentException("A chave privada deve ter 256 bits.", nameof(accountKey));
        var nonce = RandomNumberGenerator.GetBytes(NonceLength);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[TagLength];
        using var aes = new AesGcm(accountKey, TagLength);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, BuildAad(stableGoogleAccountId));
        var envelope = new byte[Prefix.Length + nonce.Length + tag.Length + ciphertext.Length];
        Prefix.CopyTo(envelope, 0);
        nonce.CopyTo(envelope, Prefix.Length);
        tag.CopyTo(envelope, Prefix.Length + nonce.Length);
        ciphertext.CopyTo(envelope, Prefix.Length + nonce.Length + tag.Length);
        CryptographicOperations.ZeroMemory(ciphertext);
        return envelope;
    }

    public static byte[] Decrypt(string stableGoogleAccountId, ReadOnlySpan<byte> accountKey, ReadOnlySpan<byte> envelope)
    {
        if (accountKey.Length != KeyLength)
            throw new ArgumentException("A chave privada deve ter 256 bits.", nameof(accountKey));
        if (envelope.Length < Prefix.Length + NonceLength + TagLength || !envelope[..Prefix.Length].SequenceEqual(Prefix))
            throw new CryptographicException("Formato do arquivo privado do Meridian inválido.");
        var nonce = envelope.Slice(Prefix.Length, NonceLength);
        var tag = envelope.Slice(Prefix.Length + NonceLength, TagLength);
        var ciphertext = envelope[(Prefix.Length + NonceLength + TagLength)..];
        var plaintext = new byte[ciphertext.Length];
        using var aes = new AesGcm(accountKey, TagLength);
        aes.Decrypt(nonce, ciphertext, tag, plaintext, BuildAad(stableGoogleAccountId));
        return plaintext;
    }

    public static string SerializeRecoveryMaterial(string stableGoogleAccountId, ReadOnlySpan<byte> accountKey) =>
        System.Text.Json.JsonSerializer.Serialize(new RecoveryMaterial(1, stableGoogleAccountId, Convert.ToBase64String(accountKey)));

    public static byte[] DeserializeRecoveryMaterial(string expectedGoogleAccountId, ReadOnlySpan<byte> json)
    {
        var recovery = System.Text.Json.JsonSerializer.Deserialize<RecoveryMaterial>(json)
            ?? throw new CryptographicException("Material de recuperação do arquivo Meridian inválido.");
        if (recovery.Version != 1 || !string.Equals(recovery.GoogleAccountId, expectedGoogleAccountId, StringComparison.Ordinal))
            throw new CryptographicException("O material de recuperação pertence a outra conta ou versão.");
        var key = Convert.FromBase64String(recovery.KeyBase64);
        if (key.Length != KeyLength)
        {
            CryptographicOperations.ZeroMemory(key);
            throw new CryptographicException("Tamanho da chave de recuperação inválido.");
        }
        return key;
    }

    private static byte[] BuildAad(string stableGoogleAccountId)
    {
        if (string.IsNullOrWhiteSpace(stableGoogleAccountId))
            throw new ArgumentException("Identificador Google estável obrigatório.", nameof(stableGoogleAccountId));
        return Encoding.UTF8.GetBytes($"meridian-private-vault:v1:{stableGoogleAccountId}");
    }

    private sealed record RecoveryMaterial(int Version, string GoogleAccountId, string KeyBase64);
}
