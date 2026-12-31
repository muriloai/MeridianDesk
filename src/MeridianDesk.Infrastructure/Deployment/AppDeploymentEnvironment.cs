using System.Diagnostics;
using System.Reflection;
using System.Runtime.Versioning;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.Win32;

namespace MeridianDesk.Infrastructure.Deployment;

[SupportedOSPlatform("windows")]
public sealed class AppDeploymentEnvironment : IAppDeploymentEnvironment
{
    private const string UninstallRegPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\MeridianDesk";
    private const string RunRegPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string InstalledMarkerFile = ".installed";

    private readonly string _executablePath;
    private readonly string _baseDirectory;
    private readonly string _installedProgramDirectory;
    private readonly string _installedVaultsDirectory;

    public AppDeploymentEnvironment(
        string? executablePathOverride = null,
        string? baseDirectoryOverride = null,
        string? installedProgramDirectoryOverride = null,
        string? installedVaultsDirectoryOverride = null)
    {
        _executablePath = executablePathOverride ?? Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "MeridianDesk.exe");
        _baseDirectory = Path.GetFullPath(baseDirectoryOverride ?? AppContext.BaseDirectory);

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _installedProgramDirectory = Path.GetFullPath(
            installedProgramDirectoryOverride ?? Path.Combine(localAppData, "Programs", "MeridianDesk"));
        _installedVaultsDirectory = Path.GetFullPath(
            installedVaultsDirectoryOverride ?? Path.Combine(localAppData, "MeridianDesk", "vaults"));
    }

    public DeploymentMode Mode
    {
        get
        {
            var marker = Path.Combine(_installedProgramDirectory, InstalledMarkerFile);
            if (!File.Exists(marker))
                return DeploymentMode.Portable;

            var normalizedBase = _baseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var normalizedInstall = _installedProgramDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(normalizedBase, normalizedInstall, StringComparison.OrdinalIgnoreCase)
                ? DeploymentMode.Installed
                : DeploymentMode.Portable;
        }
    }

    public bool IsRemovableMediaPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrWhiteSpace(root))
                return false;
            return new DriveInfo(root).DriveType == DriveType.Removable;
        }
        catch
        {
            return false;
        }
    }

    public bool IsPortableMode(string? activeVaultPath = null) =>
        Mode == DeploymentMode.Portable ||
        IsRemovableMediaPath(_baseDirectory) ||
        IsRemovableMediaPath(activeVaultPath);

    public AppDeploymentInfo GetInfo() =>
        new(
            Mode: Mode,
            ExecutablePath: _executablePath,
            DefaultVaultsDirectory: GetDefaultVaultsDirectory(),
            InstalledDirectory: _installedProgramDirectory,
            ExistingInstalledVersion: ReadExistingInstalledVersion(),
            IsRunningFromRemovableMedia: IsRemovableMediaPath(_baseDirectory));

    private bool UseUserStorage =>
        Mode == DeploymentMode.Installed ||
        _baseDirectory.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
        _baseDirectory.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public string GetDefaultVaultsDirectory() =>
        UseUserStorage
            ? _installedVaultsDirectory
            : Path.Combine(_baseDirectory, "vaults");

    public string GetVaultSelectionPreferencesPath()
    {
        if (UseUserStorage)
        {
            var applicationDataDirectory = Path.GetDirectoryName(_installedVaultsDirectory)
                ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MeridianDesk");
            return Path.Combine(applicationDataDirectory, "vault-selection.json");
        }

        return Path.Combine(_baseDirectory, "vault-selection.json");
    }

    public IReadOnlyList<string> GetVaultDiscoveryDirectories(string? currentVaultPath = null)
    {
        var list = new List<string>();
        void AddIfValid(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir))
                return;
            var full = Path.GetFullPath(dir);
            if (!list.Contains(full, StringComparer.OrdinalIgnoreCase) && Directory.Exists(full))
                list.Add(full);
        }

        if (!string.IsNullOrWhiteSpace(currentVaultPath))
            AddIfValid(Path.GetDirectoryName(currentVaultPath));

        AddIfValid(GetDefaultVaultsDirectory());
        AddIfValid(Path.Combine(_baseDirectory, "vaults"));
        AddIfValid(_baseDirectory);

        if (Mode == DeploymentMode.Installed)
            AddIfValid(_installedVaultsDirectory);

        return list;
    }

    public async Task<InstallResult> InstallToUserAsync(bool replaceExistingIfNewer, CancellationToken cancellationToken = default)
    {
        var currentVersion = ResolveAppVersion();
        var existingVersion = ReadExistingInstalledVersion();
        if (!string.IsNullOrWhiteSpace(existingVersion) && !replaceExistingIfNewer)
        {
            return new InstallResult(
                false,
                false,
                Path.Combine(_installedProgramDirectory, "MeridianDesk.exe"),
                _installedVaultsDirectory,
                Strings.Format(Strings.Deploy_ExistingInstallDetected, existingVersion, currentVersion));
        }

        return await Task.Run(() =>
        {
            Directory.CreateDirectory(_installedProgramDirectory);
            Directory.CreateDirectory(_installedVaultsDirectory);

            CopyApplicationPayload(_baseDirectory, _installedProgramDirectory, cancellationToken);
            File.WriteAllText(Path.Combine(_installedProgramDirectory, InstalledMarkerFile), currentVersion);

            var installedExe = Path.Combine(_installedProgramDirectory, Path.GetFileName(_executablePath));
            if (!File.Exists(installedExe))
                installedExe = Path.Combine(_installedProgramDirectory, "MeridianDesk.exe");

            RegisterUninstallEntry(installedExe, currentVersion);
            TryCreateStartMenuShortcut(installedExe);

            var msg = !string.IsNullOrWhiteSpace(existingVersion)
                ? Strings.Format(Strings.Deploy_UpdatedSuccess, existingVersion, currentVersion)
                : Strings.Format(Strings.Deploy_InstalledSuccess, _installedProgramDirectory);

            return new InstallResult(
                true,
                !string.IsNullOrWhiteSpace(existingVersion),
                installedExe,
                _installedVaultsDirectory,
                msg);
        }, cancellationToken);
    }

    public async Task<Result> UninstallFromUserAsync(bool removeUserVaults = false, CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            try
            {
                Registry.CurrentUser.DeleteSubKeyTree(UninstallRegPath, throwOnMissingSubKey: false);
                using (var runKey = Registry.CurrentUser.OpenSubKey(RunRegPath, writable: true))
                {
                    runKey?.DeleteValue("MeridianDesk", throwOnMissingValue: false);
                }

                TryRemoveStartMenuShortcut();

                if (removeUserVaults && Directory.Exists(_installedVaultsDirectory))
                {
                    Directory.Delete(_installedVaultsDirectory, recursive: true);
                }

                if (Directory.Exists(_installedProgramDirectory))
                {
                    var runningInsideInstall = string.Equals(
                        _baseDirectory.TrimEnd(Path.DirectorySeparatorChar),
                        _installedProgramDirectory.TrimEnd(Path.DirectorySeparatorChar),
                        StringComparison.OrdinalIgnoreCase);

                    if (!runningInsideInstall)
                    {
                        Directory.Delete(_installedProgramDirectory, recursive: true);
                    }
                    else
                    {
                        ScheduleSelfDirectoryCleanup(_installedProgramDirectory);
                    }
                }

                return Result.Ok();
            }
            catch (Exception ex)
            {
                return Result.Fail(ErrorSanitizer.ToUserSafeMessage(ex, Strings.Deploy_UninstallFailed));
            }
        }, cancellationToken);
    }

    public async Task<Result<string>> ImportVaultFileAsync(
        string sourceVaultPath,
        string? targetDirectory = null,
        CancellationToken cancellationToken = default)
    {
        var fullSource = Path.GetFullPath(sourceVaultPath);
        if (!File.Exists(fullSource))
            return Result<string>.Fail(Strings.Vault_NoneFoundInSelectedFolder);

        var inspector = new VaultInspector();
        var inspection = inspector.InspectFile(fullSource);
        if (inspection.Status is VaultInspectionStatus.NotMeridianVault or VaultInspectionStatus.CorruptedHeader or VaultInspectionStatus.NotFound)
            return Result<string>.Fail(inspection.ErrorMessage ?? Strings.Vault_InvalidOrCorruptedMetadata);

        var destDir = Path.GetFullPath(string.IsNullOrWhiteSpace(targetDirectory) ? GetDefaultVaultsDirectory() : targetDirectory);
        if (!VaultPaths.CanWriteToDirectory(destDir))
            return Result<string>.Fail(Strings.Vault_NoWritePermissionDestination);

        var fileName = Path.GetFileName(fullSource);
        var destPath = Path.Combine(destDir, fileName);
        if (File.Exists(destPath))
        {
            var baseName = VaultPaths.ExtractBaseName(fileName);
            var series = string.IsNullOrWhiteSpace(inspection.FileSeriesLabel) ? VaultPaths.CurrentDefaultSeriesLabel : inspection.FileSeriesLabel;
            destPath = VaultPaths.BuildRestoredVaultFilePath(destDir, baseName, series, DateTimeOffset.UtcNow);
        }

        var tmpPath = destPath + ".import.tmp";
        try
        {
            await using (var src = new FileStream(fullSource, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            await using (var dst = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await src.CopyToAsync(dst, cancellationToken);
                dst.Flush(flushToDisk: true);
            }
            File.Move(tmpPath, destPath, overwrite: false);
            return Result<string>.Ok(destPath);
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            return Result<string>.Fail(ErrorSanitizer.ToUserSafeMessage(ex, Strings.Vault_CreateFailed));
        }
    }

    private string? ReadExistingInstalledVersion()
    {
        try
        {
            var marker = Path.Combine(_installedProgramDirectory, InstalledMarkerFile);
            if (File.Exists(marker))
            {
                var v = File.ReadAllText(marker).Trim();
                if (!string.IsNullOrWhiteSpace(v))
                    return v;
            }

            using var key = Registry.CurrentUser.OpenSubKey(UninstallRegPath, writable: false);
            return key?.GetValue("DisplayVersion") as string;
        }
        catch
        {
            return null;
        }
    }

    private static void CopyApplicationPayload(string sourceDir, string targetDir, CancellationToken cancellationToken)
    {
        var normalizedSource = Path.GetFullPath(sourceDir);
        foreach (var file in Directory.EnumerateFiles(normalizedSource, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rel = Path.GetRelativePath(normalizedSource, file);
            if (IsExcludedFromInstallPayload(rel))
                continue;

            var destFile = Path.Combine(targetDir, rel);
            var destSubDir = Path.GetDirectoryName(destFile);
            if (!string.IsNullOrWhiteSpace(destSubDir))
                Directory.CreateDirectory(destSubDir);

            File.Copy(file, destFile, overwrite: true);
        }
    }

    private static bool IsExcludedFromInstallPayload(string relativePath)
    {
        var parts = relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (parts.Any(p => p.Equals("vaults", StringComparison.OrdinalIgnoreCase) ||
                           p.Equals("vault-data", StringComparison.OrdinalIgnoreCase) ||
                           p.Equals("backups", StringComparison.OrdinalIgnoreCase)))
            return true;

        var name = Path.GetFileName(relativePath);
        return name.EndsWith(".mdvault", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".bkp", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".db", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".db-wal", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".db-shm", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".log", StringComparison.OrdinalIgnoreCase) ||
               name.Equals("vault.meta.json", StringComparison.OrdinalIgnoreCase);
    }

    private static void RegisterUninstallEntry(string installedExe, string version)
    {
        using var key = Registry.CurrentUser.CreateSubKey(UninstallRegPath, writable: true);
        key.SetValue("DisplayName", "Meridian Desk");
        key.SetValue("DisplayVersion", version);
        key.SetValue("Publisher", "Meridian Desk");
        key.SetValue("InstallLocation", Path.GetDirectoryName(installedExe) ?? "");
        key.SetValue("DisplayIcon", installedExe);
        key.SetValue("UninstallString", $"\"{installedExe}\" --uninstall");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    private static string GetStartMenuShortcutPath()
    {
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        return Path.Combine(programs, "Meridian Desk.url");
    }

    private static void TryCreateStartMenuShortcut(string installedExe)
    {
        try
        {
            var shortcutPath = GetStartMenuShortcutPath();
            var uri = new Uri(installedExe, UriKind.Absolute).AbsoluteUri;
            var content = $"[InternetShortcut]\r\nURL={uri}\r\nIconIndex=0\r\nIconFile={installedExe}\r\n";
            File.WriteAllText(shortcutPath, content);
        }
        catch
        {
            // Non-fatal shortcut creation
        }
    }

    private static void TryRemoveStartMenuShortcut()
    {
        try
        {
            var path = GetStartMenuShortcutPath();
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Ignore shortcut cleanup error
        }
    }

    private static void ScheduleSelfDirectoryCleanup(string dir)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c ping 127.0.0.1 -n 3 > nul & rmdir /s /q \"{dir}\"",
                CreateNoWindow = true,
                UseShellExecute = false
            });
        }
        catch
        {
            // Ignore cleanup scheduling failure
        }
    }

    private static string ResolveAppVersion()
    {
        var info = Assembly.GetEntryAssembly()?
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plusIdx = info.IndexOf('+');
            return plusIdx >= 0 ? info[..plusIdx] : info;
        }
        return typeof(AppDeploymentEnvironment).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
    }
}
