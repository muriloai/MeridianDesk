using MeridianDesk.Core.Vault;

namespace MeridianDesk.Infrastructure.Sync;

/// <summary>
/// Resolves predictable diagnostic log directories across published app runs,
/// source checkouts, and isolated test runs.
/// </summary>
public static class DiagnosticPathResolver
{
    /// <summary>
    /// When true (portable/USB zero-residue execution), disk log writing is disabled so no files are left on host machines.
    /// </summary>
    public static bool IsZeroResidueEnabled { get; set; }

    public static string ResolveLogFilePath(
        string fileName,
        string? explicitPath = null,
        string? baseDirectory = null,
        string? fallbackDirectory = null,
        Func<string, string?>? getEnvironmentVariable = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return Path.GetFullPath(explicitPath);

        var directory = ResolveLogDirectory(baseDirectory, fallbackDirectory, getEnvironmentVariable);
        return Path.Combine(directory, fileName);
    }

    public static string ResolveLogDirectory(
        string? baseDirectory = null,
        string? fallbackDirectory = null,
        Func<string, string?>? getEnvironmentVariable = null)
    {
        var effectiveBase = string.IsNullOrWhiteSpace(baseDirectory)
            ? AppContext.BaseDirectory
            : Path.GetFullPath(baseDirectory);

        if (FindProjectRoot(effectiveBase, getEnvironmentVariable) is string projectRoot &&
            VaultPaths.CanWriteToDirectory(projectRoot))
        {
            return projectRoot;
        }

        if (VaultPaths.CanWriteToDirectory(effectiveBase))
        {
            return effectiveBase;
        }

        return string.IsNullOrWhiteSpace(fallbackDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MeridianDesk")
            : Path.GetFullPath(fallbackDirectory);
    }

    private static string? FindProjectRoot(string startDirectory, Func<string, string?>? getEnvironmentVariable)
    {
        for (var directory = new DirectoryInfo(startDirectory); directory is not null; directory = directory.Parent)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, ".git")) ||
                File.Exists(Path.Combine(directory.FullName, "MeridianDesk.slnx")))
            {
                return directory.FullName;
            }
        }

        var readEnv = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
        var configured = readEnv("MERIDIAN_PROJECT_ROOT");
        return !string.IsNullOrWhiteSpace(configured) && Directory.Exists(configured)
            ? Path.GetFullPath(configured)
            : null;
    }
}
