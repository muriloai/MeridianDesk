using System.Text.RegularExpressions;

namespace MeridianDesk.Core.Vault;

public sealed partial record VaultPaths(
    string DataDirectory,
    string BackupDirectory,
    string? ExplicitVaultFilePath = null)
{
    public const string VaultExtension = ".mdvault";
    public const string BackupExtension = ".bkp";
    public const string DefaultVaultBaseName = "vault";
    public const string CurrentDefaultSeriesLabel = "v1.0";

    public string VaultFilePath => !string.IsNullOrWhiteSpace(ExplicitVaultFilePath)
        ? Path.GetFullPath(ExplicitVaultFilePath)
        : ResolveVaultFileInDirectory(DataDirectory);

    public string DatabasePath => VaultFilePath;
    public string LegacyDatabasePath => Path.Combine(DataDirectory, "vault.db");
    public string LegacyMetadataPath => Path.Combine(DataDirectory, "vault.meta.json");
    public string MetadataPath => LegacyMetadataPath;
    public string LockFilePath => VaultFilePath + ".lock";
    public string MigrationStatePath => Path.Combine(DataDirectory, "migration.state.json");
    public string WorkingMigrationDbPath => VaultFilePath + ".upgrading.tmp";
    public string PreviousBackupDbPath => VaultFilePath + ".pre-upgrade.tmp";

    public bool IsLegacyFlatLayout() =>
        !File.Exists(VaultFilePath) && File.Exists(LegacyMetadataPath) && File.Exists(LegacyDatabasePath);

    public bool VaultExists() =>
        File.Exists(VaultFilePath) || IsLegacyFlatLayout();

    public static VaultPaths ForFile(string vaultFilePath)
    {
        var fullFile = Path.GetFullPath(vaultFilePath);
        var dir = Path.GetDirectoryName(fullFile) ?? AppContext.BaseDirectory;
        return new VaultPaths(dir, dir, fullFile);
    }

    public static VaultPaths CreateDefault(
        string? customDataDirectory = null,
        string? customBackupDirectory = null,
        string? explicitVaultFilePath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitVaultFilePath))
        {
            var fullFile = Path.GetFullPath(explicitVaultFilePath);
            var dir = Path.GetDirectoryName(fullFile) ?? AppContext.BaseDirectory;
            var backupDir = string.IsNullOrWhiteSpace(customBackupDirectory) ? dir : Path.GetFullPath(customBackupDirectory);
            return new VaultPaths(dir, backupDir, fullFile);
        }

        var dataDir = string.IsNullOrWhiteSpace(customDataDirectory)
            ? Path.Combine(AppContext.BaseDirectory, "vaults")
            : Path.GetFullPath(customDataDirectory);

        var resolvedBackupDir = string.IsNullOrWhiteSpace(customBackupDirectory)
            ? dataDir
            : Path.GetFullPath(customBackupDirectory);

        return new VaultPaths(dataDir, resolvedBackupDir, null);
    }

    public static string BuildVersionedVaultFilePath(string directory, string baseName, string seriesLabel)
    {
        var cleanBase = StripVersionSuffix(SanitizeBaseName(baseName));
        var cleanSeries = NormalizeSeriesLabel(seriesLabel);
        return Path.Combine(Path.GetFullPath(directory), $"{cleanBase}.{cleanSeries}{VaultExtension}");
    }

    public static string BuildSiblingBackupPath(string vaultFilePath, string seriesLabel, DateTimeOffset? collisionTimestampUtc = null)
    {
        var full = Path.GetFullPath(vaultFilePath);
        var dir = Path.GetDirectoryName(full) ?? AppContext.BaseDirectory;
        var baseName = ExtractBaseName(full);
        var cleanSeries = NormalizeSeriesLabel(seriesLabel);
        var candidate = Path.Combine(dir, $"{baseName}.{cleanSeries}{VaultExtension}{BackupExtension}");
        if (!File.Exists(candidate) || collisionTimestampUtc is null)
            return candidate;

        return Path.Combine(dir, $"{baseName}.{cleanSeries}.{collisionTimestampUtc.Value:yyyyMMdd-HHmmss}{VaultExtension}{BackupExtension}");
    }

    public static string BuildRestoredVaultFilePath(string directory, string sourceFileName, string seriesLabel, DateTimeOffset utcNow)
    {
        var cleanBase = ExtractBaseName(sourceFileName);
        var cleanSeries = NormalizeSeriesLabel(seriesLabel);
        var direct = Path.Combine(Path.GetFullPath(directory), $"{cleanBase}.{cleanSeries}{VaultExtension}");
        if (!File.Exists(direct))
            return direct;

        var stamped = Path.Combine(Path.GetFullPath(directory), $"{cleanBase}-restored-{utcNow:yyyyMMdd-HHmmss}.{cleanSeries}{VaultExtension}");
        if (!File.Exists(stamped))
            return stamped;

        return Path.Combine(Path.GetFullPath(directory), $"{cleanBase}-restored-{utcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.{cleanSeries}{VaultExtension}");
    }

    public static string ExtractBaseName(string filePath)
    {
        var name = Path.GetFileName(filePath);
        if (name.EndsWith(BackupExtension, StringComparison.OrdinalIgnoreCase))
            name = name[..^BackupExtension.Length];
        if (name.EndsWith(VaultExtension, StringComparison.OrdinalIgnoreCase))
            name = name[..^VaultExtension.Length];
        else if (name.EndsWith(".db", StringComparison.OrdinalIgnoreCase))
            name = name[..^3];

        name = StripTimestampAndVersionSuffix(name);
        return string.IsNullOrWhiteSpace(name) ? DefaultVaultBaseName : name;
    }

    public string GetFolderLabel()
    {
        if (File.Exists(VaultFilePath))
            return Path.GetFileName(VaultFilePath);

        if (string.IsNullOrWhiteSpace(DataDirectory))
            return "vaults";
        var trimmed = DataDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var leaf = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(leaf) ? trimmed : leaf;
    }

    public static bool CanWriteToDirectory(string directoryPath)
    {
        try
        {
            Directory.CreateDirectory(directoryPath);
            var probe = Path.Combine(directoryPath, $".write-probe-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string ResolveVaultFileInDirectory(string dataDirectory)
    {
        var fullDir = Path.GetFullPath(dataDirectory);
        if (Directory.Exists(fullDir))
        {
            var existing = Directory.EnumerateFiles(fullDir, $"*{VaultExtension}", SearchOption.TopDirectoryOnly)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(existing))
                return existing;
        }
        return BuildVersionedVaultFilePath(fullDir, DefaultVaultBaseName, CurrentDefaultSeriesLabel);
    }

    private static string SanitizeBaseName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return DefaultVaultBaseName;
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Trim().Where(ch => !invalid.Contains(ch)).ToArray()).Trim('.');
        return string.IsNullOrWhiteSpace(cleaned) ? DefaultVaultBaseName : cleaned;
    }

    private static string NormalizeSeriesLabel(string seriesLabel)
    {
        var trimmed = string.IsNullOrWhiteSpace(seriesLabel) ? CurrentDefaultSeriesLabel : seriesLabel.Trim();
        return trimmed.StartsWith('v') || trimmed.StartsWith('V')
            ? "v" + trimmed[1..]
            : "v" + trimmed;
    }

    private static string StripVersionSuffix(string name) =>
        VersionSuffixRegex().Replace(name, string.Empty);

    private static string StripTimestampAndVersionSuffix(string name)
    {
        var stripped = TimestampSuffixRegex().Replace(name, string.Empty);
        return VersionSuffixRegex().Replace(stripped, string.Empty);
    }

    [GeneratedRegex(@"\.v\d+(?:\.\d+)*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VersionSuffixRegex();

    [GeneratedRegex(@"\.\d{8}-\d{6}$", RegexOptions.CultureInvariant)]
    private static partial Regex TimestampSuffixRegex();
}

public enum MigrationPhase
{
    None = 0,
    PreparingBackup = 1,
    ApplyingMigrations = 2,
    VerifyingIntegrity = 3,
    SwappingFiles = 4
}

public sealed record MigrationState(
    MigrationPhase Phase,
    int FromSchemaVersion,
    int ToSchemaVersion,
    string PreMigrationBackupZipPath,
    DateTimeOffset StartedAtUtc);

public enum VaultLockState
{
    NoVault = 0,
    Locked = 1,
    Unlocked = 2,
    RequiresAppUpdate = 3
}
