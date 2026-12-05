namespace MeridianDesk.Core.Vault;

public sealed record VaultPaths(string DataDirectory, string BackupDirectory)
{
    public string DatabasePath => Path.Combine(DataDirectory, "vault.db");
    public string MetadataPath => Path.Combine(DataDirectory, "vault.meta.json");
    public string LockFilePath => Path.Combine(DataDirectory, "vault.lock");
    public string MigrationStatePath => Path.Combine(DataDirectory, "migration.state.json");
    public string WorkingMigrationDbPath => Path.Combine(DataDirectory, "vault.migrating.db");
    public string PreviousBackupDbPath => Path.Combine(DataDirectory, "vault.pre-migration.db");

    public static VaultPaths CreateDefault(string? customDataDirectory = null, string? customBackupDirectory = null)
    {
        var dataDir = string.IsNullOrWhiteSpace(customDataDirectory)
            ? Path.Combine(AppContext.BaseDirectory, "vault-data")
            : Path.GetFullPath(customDataDirectory);

        var backupDir = string.IsNullOrWhiteSpace(customBackupDirectory)
            ? Path.Combine(dataDir, "backups")
            : Path.GetFullPath(customBackupDirectory);

        return new VaultPaths(dataDir, backupDir);
    }

    public bool VaultExists() => File.Exists(MetadataPath) && File.Exists(DatabasePath);

    public string GetFolderLabel()
    {
        if (string.IsNullOrWhiteSpace(DataDirectory))
            return "vault-data";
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
