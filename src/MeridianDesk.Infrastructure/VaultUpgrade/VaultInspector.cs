using System.Reflection;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Vault;

namespace MeridianDesk.Infrastructure.VaultUpgrade;

public sealed class VaultInspector(
    int supportedSchemaVersion = VaultUpgradeService.CurrentSchemaVersionValue,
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
        else
        {
            status = header.SchemaVersion == supportedSchemaVersion
                ? VaultInspectionStatus.ValidCompatible
                : header.SchemaVersion < supportedSchemaVersion
                    ? VaultInspectionStatus.NeedsUpgrade
                    : VaultInspectionStatus.NewerThanApp;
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

    public VaultDiscoveryReport DiscoverAroundApplication(IEnumerable<string> searchDirectories)
    {
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mainVaults = new List<VaultBackupDiscoveryItem>();
        var backupFiles = new List<VaultBackupDiscoveryItem>();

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

                var isValid = inspection.Status is VaultInspectionStatus.ValidCompatible
                    or VaultInspectionStatus.NeedsUpgrade
                    or VaultInspectionStatus.NewerThanApp;

                var item = new VaultBackupDiscoveryItem(
                    FilePath: inspection.FilePath,
                    FileName: inspection.FileName,
                    IsBackupFile: isBkp,
                    IsValidMeridianFile: isValid,
                    VaultId: inspection.VaultId,
                    SchemaVersion: inspection.FileSchemaVersion,
                    SeriesLabel: string.IsNullOrWhiteSpace(inspection.FileSeriesLabel) ? "-" : inspection.FileSeriesLabel,
                    LastDataWriteAtUtc: inspection.LastDataWriteAtUtc,
                    FileSizeBytes: inspection.FileSizeBytes,
                    IsCompatibleWithCurrentApp: inspection.Status == VaultInspectionStatus.ValidCompatible,
                    NeedsUpgradeInCurrentApp: inspection.Status == VaultInspectionStatus.NeedsUpgrade,
                    IsNewerThanCurrentApp: inspection.Status == VaultInspectionStatus.NewerThanApp,
                    ComparisonSummary: null,
                    ContainerFormatVersion: inspection.ContainerFormatVersion,
                    MinAppVersion: inspection.MinAppVersion);

                if (isBkp)
                    backupFiles.Add(item);
                else if (isValid)
                    mainVaults.Add(item);
            }
        }

        // Enrich backups with clear time comparison against matching active main vault
        var latestMainByVaultId = mainVaults
            .Where(v => v.VaultId.HasValue)
            .GroupBy(v => v.VaultId!.Value)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(v => v.LastDataWriteAtUtc ?? DateTimeOffset.MinValue).First());

        var enrichedBackups = backupFiles.Select(b =>
        {
            if (!b.IsValidMeridianFile || !b.VaultId.HasValue || !b.LastDataWriteAtUtc.HasValue)
                return b;

            if (!latestMainByVaultId.TryGetValue(b.VaultId.Value, out var main))
                return b;

            if (!main.LastDataWriteAtUtc.HasValue)
                return b;

            var delta = main.LastDataWriteAtUtc.Value - b.LastDataWriteAtUtc.Value;
            string summary;
            if (delta == TimeSpan.Zero)
            {
                summary = Strings.Format(Strings.Restore_CompareSameTime, main.FileName);
            }
            else if (delta > TimeSpan.Zero)
            {
                summary = FormatLagSummary(delta, main.FileName, isOlder: true);
            }
            else
            {
                summary = FormatLagSummary(-delta, main.FileName, isOlder: false);
            }

            return b with { ComparisonSummary = summary };
        })
        .OrderByDescending(b => b.LastDataWriteAtUtc ?? DateTimeOffset.MinValue)
        .ToList();

        mainVaults.Sort((a, b) => DateTimeOffset.Compare(
            b.LastDataWriteAtUtc ?? DateTimeOffset.MinValue,
            a.LastDataWriteAtUtc ?? DateTimeOffset.MinValue));

        return new VaultDiscoveryReport(mainVaults, enrichedBackups);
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
        else
            durationText = Strings.Format(Strings.Restore_LagMinutes, Math.Max(1, (int)Math.Floor(span.TotalMinutes)));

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
