using System.Reflection;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Vault;

namespace MeridianDesk.Infrastructure.Vault;

public sealed class VaultInspector(
    int supportedSchemaVersion = VaultSessionService.CurrentSchemaVersionValue,
    string supportedSeriesLabel = VaultPaths.CurrentDefaultSeriesLabel,
    string? supportedAppVersion = null) : IVaultInspector
{
    private readonly string _supportedAppVersion = ResolveSupportedAppVersion(supportedAppVersion);

    public VaultInspectionResult InspectFile(string filePath)
    {
        var fullPath = Path.GetFullPath(filePath);
        var fileName = Path.GetFileName(fullPath);

        if (!File.Exists(fullPath))
        {
            return new VaultInspectionResult(
                VaultInspectionStatus.NotFound,
                fullPath,
                fileName,
                0,
                string.Empty,
                supportedSchemaVersion,
                supportedSeriesLabel,
                null,
                null,
                null,
                null,
                0,
                Strings.Vault_NoneFoundInSelectedFolder);
        }

        var fileLength = new FileInfo(fullPath).Length;
        if (!MdVaultHeader.HasMagic(fullPath))
        {
            return new VaultInspectionResult(
                VaultInspectionStatus.NotMeridianVault,
                fullPath,
                fileName,
                0,
                string.Empty,
                supportedSchemaVersion,
                supportedSeriesLabel,
                null,
                null,
                null,
                null,
                fileLength,
                Strings.Vault_BackupNotValidMeridian);
        }

        var header = MdVaultHeader.TryRead(fullPath);
        if (header is null)
        {
            return new VaultInspectionResult(
                VaultInspectionStatus.CorruptedHeader,
                fullPath,
                fileName,
                0,
                string.Empty,
                supportedSchemaVersion,
                supportedSeriesLabel,
                null,
                null,
                null,
                null,
                fileLength,
                Strings.Vault_InvalidOrCorruptedMetadata);
        }

        VaultInspectionStatus status;
        string? compatibilityError = null;
        if (header.ContainerFormatVersion > MdVaultHeader.CurrentContainerFormatVersion)
        {
            status = VaultInspectionStatus.NewerThanApp;
            compatibilityError = Strings.Format(Strings.Vault_UnsupportedContainerFormat, header.ContainerFormatVersion);
        }
        else if (header.ContainerFormatVersion < MdVaultHeader.CurrentContainerFormatVersion)
        {
            status = VaultInspectionStatus.CorruptedHeader;
            compatibilityError = Strings.Format(Strings.Vault_UnsupportedContainerFormat, header.ContainerFormatVersion);
        }
        else if (MdVaultHeader.CompareAppVersions(header.MinAppVersion, _supportedAppVersion) > 0)
        {
            status = VaultInspectionStatus.NewerThanApp;
            compatibilityError = Strings.Format(
                Strings.Vault_RequiresNewerApp,
                header.MinAppVersion,
                _supportedAppVersion);
        }
        else if (header.SchemaVersion > supportedSchemaVersion)
        {
            status = VaultInspectionStatus.NewerThanApp;
        }
        else if (header.SchemaVersion < supportedSchemaVersion)
        {
            status = VaultInspectionStatus.CorruptedHeader;
            compatibilityError = Strings.Format(
                Strings.Vault_SchemaIncompatible,
                fileName,
                header.SchemaVersion,
                supportedSchemaVersion);
        }
        else
        {
            status = VaultInspectionStatus.ValidCompatible;
        }

        return new VaultInspectionResult(
            status,
            fullPath,
            fileName,
            header.SchemaVersion,
            header.SeriesLabel,
            supportedSchemaVersion,
            supportedSeriesLabel,
            header.VaultId,
            header.LastDataWriteAtUtc,
            header.CreatedAtUtc,
            header.UiLanguage,
            fileLength,
            ErrorMessage: compatibilityError,
            CurrencyCode: header.CurrencyCode,
            DefaultPhoneCountryCode: header.DefaultPhoneCountryCode,
            DisplayName: string.IsNullOrWhiteSpace(header.DisplayName)
                ? VaultPaths.ExtractBaseName(fileName)
                : header.DisplayName,
            ContainerFormatVersion: header.ContainerFormatVersion,
            MinAppVersion: header.MinAppVersion);
    }

    public VaultDiscoveryReport DiscoverAroundApplication(IEnumerable<string> searchDirectories, string? principalVaultFilePath = null)
    {
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mainVaults = new List<VaultBackupDiscoveryItem>();
        var backupFiles = new List<VaultBackupDiscoveryItem>();
        var principal = string.IsNullOrWhiteSpace(principalVaultFilePath)
            ? null
            : InspectFile(principalVaultFilePath);

        foreach (var dir in searchDirectories.Where(d => !string.IsNullOrWhiteSpace(d)))
        {
            string fullDir;
            try
            {
                fullDir = Path.GetFullPath(dir);
                if (!Directory.Exists(fullDir))
                    continue;
            }
            catch
            {
                continue;
            }

            IEnumerable<string> candidates;
            try
            {
                candidates = Directory.EnumerateFiles(fullDir, "*", SearchOption.TopDirectoryOnly)
                    .Where(f => f.EndsWith(VaultPaths.VaultExtension, StringComparison.OrdinalIgnoreCase) ||
                                f.EndsWith(VaultPaths.BackupExtension, StringComparison.OrdinalIgnoreCase));
            }
            catch
            {
                continue;
            }

            foreach (var file in candidates)
            {
                if (!seenPaths.Add(Path.GetFullPath(file)))
                    continue;

                var isBkp = file.EndsWith(VaultPaths.BackupExtension, StringComparison.OrdinalIgnoreCase);
                var inspection = InspectFile(file);
                if (inspection.Status is VaultInspectionStatus.NotFound)
                    continue;

                var item = CreateDiscoveryItem(inspection, isBkp);

                if (isBkp)
                    backupFiles.Add(item);
                else
                    mainVaults.Add(item);
            }
        }

        var enrichedBackups = backupFiles
            .Select(b => EnrichBackupComparison(b, principal))
            .OrderByDescending(b => b.LastDataWriteAtUtc ?? DateTimeOffset.MinValue)
            .ToList();

        mainVaults.Sort((a, b) => DateTimeOffset.Compare(
            b.LastDataWriteAtUtc ?? DateTimeOffset.MinValue,
            a.LastDataWriteAtUtc ?? DateTimeOffset.MinValue));

        return new VaultDiscoveryReport(mainVaults, enrichedBackups);
    }

    public VaultBackupDiscoveryItem InspectBackupAgainstPrincipal(string backupFilePath, string? principalVaultFilePath = null)
    {
        var inspected = InspectFile(backupFilePath);
        var principal = string.IsNullOrWhiteSpace(principalVaultFilePath)
            ? null
            : InspectFile(principalVaultFilePath);
        return EnrichBackupComparison(CreateDiscoveryItem(inspected, isBackupFile: true), principal);
    }

    private static VaultBackupDiscoveryItem CreateDiscoveryItem(VaultInspectionResult inspection, bool isBackupFile)
    {
        var isValid = inspection.Status is VaultInspectionStatus.ValidCompatible
            or VaultInspectionStatus.NewerThanApp;

        return new VaultBackupDiscoveryItem(
            FilePath: inspection.FilePath,
            FileName: inspection.FileName,
            IsBackupFile: isBackupFile,
            IsValidMeridianFile: isValid,
            VaultId: inspection.VaultId,
            SchemaVersion: inspection.FileSchemaVersion,
            SeriesLabel: string.IsNullOrWhiteSpace(inspection.FileSeriesLabel) ? "-" : inspection.FileSeriesLabel,
            LastDataWriteAtUtc: inspection.LastDataWriteAtUtc,
            FileSizeBytes: inspection.FileSizeBytes,
            IsCompatibleWithCurrentApp: inspection.Status == VaultInspectionStatus.ValidCompatible,
            IsNewerThanCurrentApp: inspection.Status == VaultInspectionStatus.NewerThanApp,
            ComparisonSummary: null,
            ContainerFormatVersion: inspection.ContainerFormatVersion,
            MinAppVersion: inspection.MinAppVersion,
            CreatedAtUtc: inspection.CreatedAtUtc,
            DisplayName: string.IsNullOrWhiteSpace(inspection.DisplayName)
                ? VaultPaths.ExtractBaseName(inspection.FileName)
                : inspection.DisplayName,
            InspectionStatus: inspection.Status,
            InspectionErrorMessage: inspection.ErrorMessage);
    }

    private static VaultBackupDiscoveryItem EnrichBackupComparison(VaultBackupDiscoveryItem b, VaultInspectionResult? principal)
    {
        if (!b.IsValidMeridianFile)
            return b with { ComparisonKind = VaultBackupComparisonKind.InvalidFile };
        if (principal is not { VaultId: { } principalId } || principal.Status is
            VaultInspectionStatus.NotFound or VaultInspectionStatus.NotMeridianVault or VaultInspectionStatus.CorruptedHeader)
            return b;
        if (b.VaultId is not { } backupId)
            return b with { ComparisonKind = VaultBackupComparisonKind.TimestampUnavailable };
        if (backupId != principalId)
        {
            return b with
            {
                ComparisonKind = VaultBackupComparisonKind.DifferentLineage,
                ComparisonSummary = Strings.Format(Strings.Restore_CompareDifferentVault, principal.DisplayName ?? principal.FileName)
            };
        }

        if (!principal.LastDataWriteAtUtc.HasValue || !b.LastDataWriteAtUtc.HasValue)
        {
            return b with { ComparisonKind = VaultBackupComparisonKind.TimestampUnavailable };
        }

        var delta = b.LastDataWriteAtUtc.Value - principal.LastDataWriteAtUtc.Value;
        string summary;
        VaultBackupComparisonKind comparisonKind;
        if (delta == TimeSpan.Zero)
        {
            comparisonKind = VaultBackupComparisonKind.SameTimestamp;
            summary = Strings.Format(Strings.Restore_CompareSameTime, principal.FileName);
        }
        else if (delta < TimeSpan.Zero)
        {
            comparisonKind = VaultBackupComparisonKind.OlderThanPrincipal;
            summary = FormatLagSummary(-delta, principal.FileName, isOlder: true);
        }
        else
        {
            comparisonKind = VaultBackupComparisonKind.NewerThanPrincipal;
            summary = FormatLagSummary(delta, principal.FileName, isOlder: false);
        }

        return b with { ComparisonKind = comparisonKind, ComparisonSummary = summary };
    }

    public bool TryVerifyCredentialsReadOnly(
        string filePath,
        string passwordOrRecoveryKey,
        bool isRecoveryKey,
        out byte[]? masterKey)
    {
        masterKey = null;
        var header = MdVaultHeader.TryRead(filePath);
        if (header is not null)
        {
            var meta = header.ToVaultMetadata();
            masterKey = isRecoveryKey
                ? VaultCrypto.TryUnprotectWithRecoveryKey(meta, passwordOrRecoveryKey)
                : VaultCrypto.TryUnprotectWithPassword(meta, passwordOrRecoveryKey);
            return masterKey is not null;
        }

        return false;
    }

    private static string FormatLagSummary(TimeSpan span, string mainFileName, bool isOlder)
    {
        string durationText;
        if (span.TotalDays >= 1)
            durationText = Strings.Format(Strings.Restore_LagDays, (int)Math.Floor(span.TotalDays));
        else if (span.TotalHours >= 1)
            durationText = Strings.Format(Strings.Restore_LagHours, (int)Math.Floor(span.TotalHours));
        else if (span.TotalMinutes < 1)
            durationText = Strings.Restore_LagLessThanMinute;
        else
            durationText = Strings.Format(Strings.Restore_LagMinutes, (int)Math.Floor(span.TotalMinutes));

        return isOlder
            ? Strings.Format(Strings.Restore_CompareOlderFormat, durationText, mainFileName)
            : Strings.Format(Strings.Restore_CompareNewerFormat, durationText, mainFileName);
    }

    private static string ResolveSupportedAppVersion(string? version)
    {
        if (MdVaultHeader.IsValidAppVersion(version))
            return version!.Trim();
        var informationalVersion = Assembly.GetEntryAssembly()?
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        if (MdVaultHeader.IsValidAppVersion(informationalVersion))
            return informationalVersion!.Trim();

        var assemblyVersion = typeof(VaultInspector).Assembly.GetName().Version ?? new Version(0, 0, 0);
        var build = Math.Max(0, assemblyVersion.Build);
        return $"{assemblyVersion.Major}.{assemblyVersion.Minor}.{build}";
    }
}
