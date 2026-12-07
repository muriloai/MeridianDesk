using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MeridianDesk.Core.Vault;

/// <summary>
/// Public (non-secret) metadata, including the display name, and key envelopes stored in a dual-slot 4 KB binary header
/// at offset 0 of every single-file .mdvault / .bkp container.
/// Encrypted SQLCipher pages start immediately at byte 4096.
/// </summary>
public sealed record MdVaultHeaderData(
    ushort ContainerFormatVersion,
    ulong SequenceNumber,
    int SchemaVersion,
    Guid VaultId,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset LastDataWriteAtUtc,
    DateTimeOffset UpdatedAtUtc,
    string SeriesLabel,
    string MinAppVersion,
    string UiLanguage,
    KeyEnvelope PasswordEnvelope,
    KeyEnvelope RecoveryEnvelope,
    string CurrencyCode = Common.DomainPrimitives.DefaultCurrencyCode,
    string DefaultPhoneCountryCode = People.CountryCallingCodeCatalog.DefaultDialCode,
    string DisplayName = "")
{
    public VaultMetadata ToVaultMetadata() =>
        new(
            FormatVersion: ContainerFormatVersion,
            VaultId: VaultId,
            SchemaVersion: SchemaVersion,
            PasswordEnvelope: PasswordEnvelope,
            RecoveryEnvelope: RecoveryEnvelope,
            CreatedAtUtc: CreatedAtUtc,
            UpdatedAtUtc: UpdatedAtUtc,
            DisplayName: DisplayName);
}

public static class MdVaultHeader
{
    public const int TotalHeaderSize = 4096;
    public const int SlotSize = 2048;
    public const int Sha256Size = 32;
    public const ushort CurrentContainerFormatVersion = 1;
    public static ReadOnlySpan<byte> MagicBytes => "MDVAULT\0"u8;

    private const int MagicOffset = 0;               // 8 bytes
    private const int FormatVersionOffset = 8;       // 2 bytes (uint16)
    private const int PayloadLengthOffset = 10;      // 2 bytes (uint16)
    private const int SequenceOffset = 12;           // 8 bytes (uint64)
    private const int SchemaVersionOffset = 20;      // 4 bytes (int32)
    private const int VaultIdOffset = 24;            // 16 bytes (Guid)
    private const int CreatedAtOffset = 40;          // 8 bytes (int64 Unix ms)
    private const int LastDataWriteAtOffset = 48;    // 8 bytes (int64 Unix ms)
    private const int SeriesLabelOffset = 56;        // 16 bytes UTF-8
    private const int SeriesLabelCapacity = 16;
    private const int MinAppVersionOffset = 72;      // 16 bytes UTF-8
    private const int MinAppVersionCapacity = 16;
    private const int UiLanguageOffset = 88;         // 8 bytes UTF-8
    private const int UiLanguageCapacity = 8;
    private const int PayloadOffset = 96;
    private const int MaxPayloadBytes = SlotSize - Sha256Size - PayloadOffset; // 1920 bytes
    private const int Sha256Offset = SlotSize - Sha256Size;                    // 2016

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    private sealed record EnvelopePayload(
        KeyEnvelope PasswordEnvelope,
        KeyEnvelope RecoveryEnvelope,
        long UpdatedAtUnixMs,
        string? CurrencyCode = null,
        string? DefaultPhoneCountryCode = null,
        string? DisplayName = null);

    public static bool HasMagic(string filePath)
    {
        if (!File.Exists(filePath))
            return false;

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length < TotalHeaderSize)
                return false;

            Span<byte> magic = stackalloc byte[8];
            if (fs.Read(magic) != 8)
                return false;

            return magic.SequenceEqual(MagicBytes);
        }
        catch
        {
            return false;
        }
    }

    public static (MdVaultHeaderData? Header, int ActiveSlotIndex) TryReadWithSlot(string filePath)
    {
        if (!File.Exists(filePath))
            return (null, -1);

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length < TotalHeaderSize)
                return (null, -1);

            var buffer = new byte[TotalHeaderSize];
            var read = 0;
            while (read < TotalHeaderSize)
            {
                var n = fs.Read(buffer, read, TotalHeaderSize - read);
                if (n <= 0)
                    break;
                read += n;
            }
            if (read < TotalHeaderSize)
                return (null, -1);

            var slotA = TryParseSlot(buffer.AsSpan(0, SlotSize));
            var slotB = TryParseSlot(buffer.AsSpan(SlotSize, SlotSize));

            if (slotA is null && slotB is null)
                return (null, -1);
            if (slotA is not null && slotB is null)
                return (slotA, 0);
            if (slotB is not null && slotA is null)
                return (slotB, 1);

            return slotB!.SequenceNumber >= slotA!.SequenceNumber
                ? (slotB, 1)
                : (slotA, 0);
        }
        catch
        {
            return (null, -1);
        }
    }

    public static MdVaultHeaderData? TryRead(string filePath) => TryReadWithSlot(filePath).Header;

    public static void InitializeNewFileHeader(string filePath, MdVaultHeaderData header)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        var slotBytes = EncodeSlot(header with { SequenceNumber = Math.Max(1UL, header.SequenceNumber) });
        var fullHeader = new byte[TotalHeaderSize];
        slotBytes.CopyTo(fullHeader, 0);
        slotBytes.CopyTo(fullHeader, SlotSize);

        using var fs = new FileStream(filePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        fs.Position = 0;
        fs.Write(fullHeader, 0, fullHeader.Length);
        if (fs.Length < TotalHeaderSize)
            fs.SetLength(TotalHeaderSize);
        fs.Flush(flushToDisk: true);
    }

    /// <summary>
    /// Writes an updated header atomically to the alternating A/B slot and flushes to disk.
    /// If power fails mid-write, the previous slot remains 100% valid.
    /// </summary>
    public static MdVaultHeaderData WriteUpdatedSlot(string filePath, MdVaultHeaderData updated)
    {
        var (current, activeSlot) = TryReadWithSlot(filePath);
        if (current is null)
            throw new InvalidDataException("Cannot update header of an invalid or unrecognized .mdvault file.");

        var nextSequence = current.SequenceNumber + 1;
        var nextSlot = activeSlot == 0 ? 1 : 0;
        var normalized = updated with { SequenceNumber = nextSequence };
        var slotBytes = EncodeSlot(normalized);

        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        fs.Position = nextSlot * SlotSize;
        fs.Write(slotBytes, 0, slotBytes.Length);
        fs.Flush(flushToDisk: true);
        return normalized;
    }

    /// <summary>
    /// Fast path to stamp LastDataWriteAtUtc in the alternating A/B slot after a data commit.
    /// </summary>
    public static void UpdateLastDataWriteTimestamp(string filePath, DateTimeOffset lastDataWriteAtUtc)
    {
        var (current, _) = TryReadWithSlot(filePath);
        if (current is null)
            return;

        var clamped = lastDataWriteAtUtc < current.LastDataWriteAtUtc
            ? current.LastDataWriteAtUtc
            : lastDataWriteAtUtc;

        if (clamped.ToUnixTimeMilliseconds() == current.LastDataWriteAtUtc.ToUnixTimeMilliseconds())
            return;

        WriteUpdatedSlot(filePath, current with
        {
            LastDataWriteAtUtc = clamped,
            UpdatedAtUtc = clamped
        });
    }

    public static MdVaultHeaderData? TryParseSlot(ReadOnlySpan<byte> slot)
    {
        if (slot.Length != SlotSize)
            return null;

        if (!slot[MagicOffset..(MagicOffset + 8)].SequenceEqual(MagicBytes))
            return null;

        Span<byte> computedHash = stackalloc byte[Sha256Size];
        SHA256.HashData(slot[..Sha256Offset], computedHash);
        if (!CryptographicOperations.FixedTimeEquals(computedHash, slot[Sha256Offset..SlotSize]))
            return null;

        var formatVersion = BinaryPrimitives.ReadUInt16LittleEndian(slot[FormatVersionOffset..]);
        var payloadLength = BinaryPrimitives.ReadUInt16LittleEndian(slot[PayloadLengthOffset..]);
        if (payloadLength == 0 || payloadLength > MaxPayloadBytes)
            return null;

        var sequence = BinaryPrimitives.ReadUInt64LittleEndian(slot[SequenceOffset..]);
        var schemaVersion = BinaryPrimitives.ReadInt32LittleEndian(slot[SchemaVersionOffset..]);
        var vaultId = new Guid(slot.Slice(VaultIdOffset, 16));
        var createdUnixMs = BinaryPrimitives.ReadInt64LittleEndian(slot[CreatedAtOffset..]);
        var lastWriteUnixMs = BinaryPrimitives.ReadInt64LittleEndian(slot[LastDataWriteAtOffset..]);

        var seriesLabel = ReadFixedAscii(slot.Slice(SeriesLabelOffset, SeriesLabelCapacity));
        var minAppVersion = ReadFixedAscii(slot.Slice(MinAppVersionOffset, MinAppVersionCapacity));
        var uiLanguage = ReadFixedAscii(slot.Slice(UiLanguageOffset, UiLanguageCapacity));
        if (string.IsNullOrWhiteSpace(seriesLabel))
            return null;

        try
        {
            var payload = JsonSerializer.Deserialize<EnvelopePayload>(slot.Slice(PayloadOffset, payloadLength), JsonOptions);
            if (payload?.PasswordEnvelope is null || payload.RecoveryEnvelope is null)
                return null;

            return new MdVaultHeaderData(
                ContainerFormatVersion: formatVersion,
                SequenceNumber: sequence,
                SchemaVersion: schemaVersion,
                VaultId: vaultId,
                CreatedAtUtc: DateTimeOffset.FromUnixTimeMilliseconds(createdUnixMs),
                LastDataWriteAtUtc: DateTimeOffset.FromUnixTimeMilliseconds(lastWriteUnixMs),
                UpdatedAtUtc: DateTimeOffset.FromUnixTimeMilliseconds(payload.UpdatedAtUnixMs),
                SeriesLabel: seriesLabel,
                MinAppVersion: string.IsNullOrWhiteSpace(minAppVersion) ? "1.0.0" : minAppVersion,
                UiLanguage: string.IsNullOrWhiteSpace(uiLanguage) ? "en" : uiLanguage,
                PasswordEnvelope: payload.PasswordEnvelope,
                RecoveryEnvelope: payload.RecoveryEnvelope,
                CurrencyCode: Common.DomainPrimitives.NormalizeCurrencyCode(payload.CurrencyCode),
                DefaultPhoneCountryCode: People.CountryCallingCodeCatalog.NormalizeDialCode(payload.DefaultPhoneCountryCode),
                DisplayName: payload.DisplayName?.Trim() ?? string.Empty);
        }
        catch
        {
            return null;
        }
    }

    public static byte[] EncodeSlot(MdVaultHeaderData header)
    {
        var slot = new byte[SlotSize];
        MagicBytes.CopyTo(slot.AsSpan(MagicOffset, 8));
        BinaryPrimitives.WriteUInt16LittleEndian(slot.AsSpan(FormatVersionOffset, 2), header.ContainerFormatVersion);

        var payload = new EnvelopePayload(
            header.PasswordEnvelope,
            header.RecoveryEnvelope,
            header.UpdatedAtUtc.ToUnixTimeMilliseconds(),
            Common.DomainPrimitives.NormalizeCurrencyCode(header.CurrencyCode),
            People.CountryCallingCodeCatalog.NormalizeDialCode(header.DefaultPhoneCountryCode),
            header.DisplayName);
        var payloadBytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        if (payloadBytes.Length > MaxPayloadBytes)
            throw new InvalidOperationException($"Vault header envelope payload ({payloadBytes.Length} B) exceeds {MaxPayloadBytes} B limit.");

        BinaryPrimitives.WriteUInt16LittleEndian(slot.AsSpan(PayloadLengthOffset, 2), (ushort)payloadBytes.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(slot.AsSpan(SequenceOffset, 8), header.SequenceNumber);
        BinaryPrimitives.WriteInt32LittleEndian(slot.AsSpan(SchemaVersionOffset, 4), header.SchemaVersion);
        header.VaultId.TryWriteBytes(slot.AsSpan(VaultIdOffset, 16));
        BinaryPrimitives.WriteInt64LittleEndian(slot.AsSpan(CreatedAtOffset, 8), header.CreatedAtUtc.ToUnixTimeMilliseconds());
        BinaryPrimitives.WriteInt64LittleEndian(slot.AsSpan(LastDataWriteAtOffset, 8), header.LastDataWriteAtUtc.ToUnixTimeMilliseconds());

        WriteFixedAscii(slot.AsSpan(SeriesLabelOffset, SeriesLabelCapacity), header.SeriesLabel);
        WriteFixedAscii(slot.AsSpan(MinAppVersionOffset, MinAppVersionCapacity), header.MinAppVersion);
        WriteFixedAscii(slot.AsSpan(UiLanguageOffset, UiLanguageCapacity), header.UiLanguage);

        payloadBytes.CopyTo(slot.AsSpan(PayloadOffset, payloadBytes.Length));
        SHA256.HashData(slot.AsSpan(0, Sha256Offset), slot.AsSpan(Sha256Offset, Sha256Size));
        return slot;
    }

    private static string ReadFixedAscii(ReadOnlySpan<byte> span)
    {
        var nul = span.IndexOf((byte)0);
        var slice = nul >= 0 ? span[..nul] : span;
        return Encoding.UTF8.GetString(slice).Trim();
    }

    private static void WriteFixedAscii(Span<byte> dest, string value)
    {
        dest.Clear();
        if (string.IsNullOrWhiteSpace(value))
            return;
        var bytes = Encoding.UTF8.GetBytes(value.Trim());
        var count = Math.Min(bytes.Length, dest.Length - 1);
        bytes.AsSpan(0, count).CopyTo(dest);
    }
}
