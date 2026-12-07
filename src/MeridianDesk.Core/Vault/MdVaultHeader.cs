using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Numerics;
using System.Globalization;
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
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly Regex SemanticVersionRegex = new(
        @"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-(?:0|[1-9]\d*|[0-9A-Za-z-]*[A-Za-z-][0-9A-Za-z-]*)(?:\.(?:0|[1-9]\d*|[0-9A-Za-z-]*[A-Za-z-][0-9A-Za-z-]*))*)?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$",
        RegexOptions.CultureInvariant);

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

            if (slotA!.VaultId != slotB!.VaultId ||
                slotA.CreatedAtUtc != slotB.CreatedAtUtc ||
                slotA.ContainerFormatVersion != slotB.ContainerFormatVersion)
            {
                return (null, -1);
            }

            if (slotA.SequenceNumber == slotB.SequenceNumber)
            {
                return buffer.AsSpan(0, SlotSize).SequenceEqual(buffer.AsSpan(SlotSize, SlotSize))
                    ? (slotB, 1)
                    : (null, -1);
            }

            var newest = Math.Max(slotA.SequenceNumber, slotB.SequenceNumber);
            var oldest = Math.Min(slotA.SequenceNumber, slotB.SequenceNumber);
            if (newest - oldest != 1 ||
                (slotA.SequenceNumber > slotB.SequenceNumber && slotA.LastDataWriteAtUtc < slotB.LastDataWriteAtUtc) ||
                (slotB.SequenceNumber > slotA.SequenceNumber && slotB.LastDataWriteAtUtc < slotA.LastDataWriteAtUtc))
            {
                return (null, -1);
            }

            return slotB.SequenceNumber > slotA.SequenceNumber
                ? (slotB, 1)
                : (slotA, 0);
        }
        catch
        {
            return (null, -1);
        }
    }

    public static MdVaultHeaderData? TryRead(string filePath) => TryReadWithSlot(filePath).Header;

    public static bool IsValidAppVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return false;
        var value = version.Trim();
        if (!SemanticVersionRegex.IsMatch(value))
            return false;
        var withoutBuild = value.Split('+', 2)[0];
        var core = withoutBuild.Split('-', 2)[0];
        return Version.TryParse(core, out _);
    }

    public static int CompareAppVersions(string left, string right)
    {
        var leftParts = ParseAppVersion(left);
        var rightParts = ParseAppVersion(right);
        var coreComparison = leftParts.Core.CompareTo(rightParts.Core);
        if (coreComparison != 0)
            return coreComparison;

        if (leftParts.Prerelease.Length == 0 || rightParts.Prerelease.Length == 0)
        {
            if (leftParts.Prerelease.Length == rightParts.Prerelease.Length)
                return 0;
            return leftParts.Prerelease.Length == 0 ? 1 : -1;
        }

        var sharedLength = Math.Min(leftParts.Prerelease.Length, rightParts.Prerelease.Length);
        for (var index = 0; index < sharedLength; index++)
        {
            var leftIdentifier = leftParts.Prerelease[index];
            var rightIdentifier = rightParts.Prerelease[index];
            var leftNumeric = BigInteger.TryParse(leftIdentifier, NumberStyles.None, CultureInfo.InvariantCulture, out var leftNumber);
            var rightNumeric = BigInteger.TryParse(rightIdentifier, NumberStyles.None, CultureInfo.InvariantCulture, out var rightNumber);
            int comparison;
            if (leftNumeric && rightNumeric)
                comparison = leftNumber.CompareTo(rightNumber);
            else if (leftNumeric != rightNumeric)
                comparison = leftNumeric ? -1 : 1;
            else
                comparison = string.Compare(leftIdentifier, rightIdentifier, StringComparison.Ordinal);

            if (comparison != 0)
                return comparison;
        }

        return leftParts.Prerelease.Length.CompareTo(rightParts.Prerelease.Length);
    }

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
        if (current.ContainerFormatVersion != CurrentContainerFormatVersion)
            throw new InvalidDataException("Cannot update a .mdvault file that uses an unsupported container format.");

        if (current.SequenceNumber == ulong.MaxValue)
            throw new InvalidDataException("The .mdvault header sequence number is exhausted.");
        if (updated.VaultId != current.VaultId || updated.CreatedAtUtc != current.CreatedAtUtc)
            throw new InvalidDataException("An update cannot change the identity or creation time of a .mdvault file.");
        if (updated.ContainerFormatVersion != current.ContainerFormatVersion)
            throw new InvalidDataException("An update cannot change the container format version of a .mdvault file.");

        var lastDataWriteAtUtc = updated.LastDataWriteAtUtc < current.LastDataWriteAtUtc
            ? current.LastDataWriteAtUtc
            : updated.LastDataWriteAtUtc;
        var updatedAtUtc = updated.UpdatedAtUtc;
        if (updatedAtUtc < current.UpdatedAtUtc)
            updatedAtUtc = current.UpdatedAtUtc;
        if (updatedAtUtc < lastDataWriteAtUtc)
            updatedAtUtc = lastDataWriteAtUtc;

        var nextSequence = current.SequenceNumber + 1;
        var nextSlot = activeSlot == 0 ? 1 : 0;
        var normalized = updated with
        {
            SequenceNumber = nextSequence,
            LastDataWriteAtUtc = lastDataWriteAtUtc,
            UpdatedAtUtc = updatedAtUtc
        };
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

        string seriesLabel;
        string minAppVersion;
        string uiLanguage;
        try
        {
            seriesLabel = ReadFixedAscii(slot.Slice(SeriesLabelOffset, SeriesLabelCapacity));
            minAppVersion = ReadFixedAscii(slot.Slice(MinAppVersionOffset, MinAppVersionCapacity));
            uiLanguage = ReadFixedAscii(slot.Slice(UiLanguageOffset, UiLanguageCapacity));
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
        if (sequence == 0 || schemaVersion <= 0 || vaultId == Guid.Empty || formatVersion == 0 ||
            string.IsNullOrWhiteSpace(seriesLabel) || string.IsNullOrWhiteSpace(minAppVersion))
            return null;

        try
        {
            var payload = JsonSerializer.Deserialize<EnvelopePayload>(slot.Slice(PayloadOffset, payloadLength), JsonOptions);
            if (payload?.PasswordEnvelope is null || payload.RecoveryEnvelope is null)
                return null;

            var header = new MdVaultHeaderData(
                ContainerFormatVersion: formatVersion,
                SequenceNumber: sequence,
                SchemaVersion: schemaVersion,
                VaultId: vaultId,
                CreatedAtUtc: DateTimeOffset.FromUnixTimeMilliseconds(createdUnixMs),
                LastDataWriteAtUtc: DateTimeOffset.FromUnixTimeMilliseconds(lastWriteUnixMs),
                UpdatedAtUtc: DateTimeOffset.FromUnixTimeMilliseconds(payload.UpdatedAtUnixMs),
                SeriesLabel: seriesLabel,
                MinAppVersion: minAppVersion,
                UiLanguage: string.IsNullOrWhiteSpace(uiLanguage) ? "en" : uiLanguage,
                PasswordEnvelope: payload.PasswordEnvelope,
                RecoveryEnvelope: payload.RecoveryEnvelope,
                CurrencyCode: Common.DomainPrimitives.NormalizeCurrencyCode(payload.CurrencyCode),
                DefaultPhoneCountryCode: People.CountryCallingCodeCatalog.NormalizeDialCode(payload.DefaultPhoneCountryCode),
                DisplayName: payload.DisplayName?.Trim() ?? string.Empty);
            return HasValidHeaderFields(header) ? header : null;
        }
        catch
        {
            return null;
        }
    }

    public static byte[] EncodeSlot(MdVaultHeaderData header)
    {
        if (!HasValidHeaderFields(header))
            throw new InvalidDataException("The .mdvault header contains invalid or unsupported field values.");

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

        WriteFixedUtf8(slot.AsSpan(SeriesLabelOffset, SeriesLabelCapacity), header.SeriesLabel);
        WriteFixedUtf8(slot.AsSpan(MinAppVersionOffset, MinAppVersionCapacity), header.MinAppVersion);
        WriteFixedUtf8(slot.AsSpan(UiLanguageOffset, UiLanguageCapacity), header.UiLanguage);

        payloadBytes.CopyTo(slot.AsSpan(PayloadOffset, payloadBytes.Length));
        SHA256.HashData(slot.AsSpan(0, Sha256Offset), slot.AsSpan(Sha256Offset, Sha256Size));
        return slot;
    }

    private static string ReadFixedAscii(ReadOnlySpan<byte> span)
    {
        var nul = span.IndexOf((byte)0);
        var slice = nul >= 0 ? span[..nul] : span;
        return StrictUtf8.GetString(slice).Trim();
    }

    private static void WriteFixedUtf8(Span<byte> dest, string value)
    {
        dest.Clear();
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidDataException("A required .mdvault header field is empty.");
        if (value.Contains('\0'))
            throw new InvalidDataException("A .mdvault header field cannot contain a null character.");
        var bytes = StrictUtf8.GetBytes(value.Trim());
        if (bytes.Length >= dest.Length)
            throw new InvalidDataException("A .mdvault header field exceeds its fixed byte capacity.");
        bytes.AsSpan().CopyTo(dest);
    }

    private static bool HasValidHeaderFields(MdVaultHeaderData header)
    {
        if (header.ContainerFormatVersion == 0 || header.SequenceNumber == 0 || header.SchemaVersion <= 0 ||
            header.VaultId == Guid.Empty || header.CreatedAtUtc > header.LastDataWriteAtUtc ||
            header.CreatedAtUtc > header.UpdatedAtUtc || header.LastDataWriteAtUtc > header.UpdatedAtUtc)
            return false;

        if (!HasFixedUtf8Field(header.SeriesLabel, SeriesLabelCapacity) ||
            !HasFixedUtf8Field(header.MinAppVersion, MinAppVersionCapacity) ||
            !HasFixedUtf8Field(header.UiLanguage, UiLanguageCapacity))
            return false;

        return IsValidAppVersion(header.MinAppVersion);
    }

    private static bool HasFixedUtf8Field(string? value, int capacity)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Contains('\0'))
            return false;

        try
        {
            return StrictUtf8.GetByteCount(value.Trim()) < capacity;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    private static (Version Core, string[] Prerelease) ParseAppVersion(string value)
    {
        if (!IsValidAppVersion(value))
            throw new ArgumentException("The app version is not valid semantic version text.", nameof(value));

        var withoutBuild = value.Split('+', 2)[0];
        var coreAndPrerelease = withoutBuild.Split('-', 2);
        var core = Version.Parse(coreAndPrerelease[0]);
        var prerelease = coreAndPrerelease.Length == 1 ? [] : coreAndPrerelease[1].Split('.');
        return (core, prerelease);
    }
}
