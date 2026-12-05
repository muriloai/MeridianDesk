using System.Text.RegularExpressions;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Sync;
using MeridianDesk.Core.Vault;

namespace MeridianDesk.Infrastructure.Sync;

/// <summary>
/// Writes diagnostic metadata for unexpected transfer failures.
/// In Debug builds, full exception details (with token redaction) are recorded.
/// In Release builds, only simplified non-sensitive metadata is recorded (never payloads, tokens, raw messages, or stack traces).
/// </summary>
public sealed partial class TransferDiagnosticLog
{
    private readonly string _path;

    public TransferDiagnosticLog(string? path = null, string? baseDirectory = null, string? fallbackDirectory = null) =>
        _path = ResolvePath(path, baseDirectory, fallbackDirectory);

    public string PathName => _path;

    private static string ResolvePath(string? explicitPath, string? baseDirectory, string? fallbackDirectory)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return Path.GetFullPath(explicitPath);

        var effectiveBase = string.IsNullOrWhiteSpace(baseDirectory)
            ? AppContext.BaseDirectory
            : Path.GetFullPath(baseDirectory);

        if (FindProjectRoot(effectiveBase) is string projectRoot && VaultPaths.CanWriteToDirectory(projectRoot))
            return Path.Combine(projectRoot, "meridian-contextos.log");

        if (VaultPaths.CanWriteToDirectory(effectiveBase))
            return Path.Combine(effectiveBase, "meridian-contextos.log");

        var appDataDir = string.IsNullOrWhiteSpace(fallbackDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MeridianDesk")
            : Path.GetFullPath(fallbackDirectory);
        return Path.Combine(appDataDir, "meridian-contextos.log");
    }

    private static string? FindProjectRoot(string startDirectory)
    {
        for (var directory = new DirectoryInfo(startDirectory); directory is not null; directory = directory.Parent)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, ".git")) ||
                File.Exists(Path.Combine(directory.FullName, "MeridianDesk.slnx")))
                return directory.FullName;
        }
        return Environment.GetEnvironmentVariable("MERIDIAN_PROJECT_ROOT") is { Length: > 0 } configured && Directory.Exists(configured)
            ? configured : null;
    }

    public async Task TryWriteAsync(RecordTransferOperation operation, string stage, Exception exception, CancellationToken cancellationToken = default)
    {
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

#if DEBUG
            var line = string.Join('|',
                DateTimeOffset.UtcNow.ToString("O"),
                "DEBUG",
                operation.Id.ToString("N"),
                operation.RecordKind.ToString(),
                operation.State.ToString(),
                ErrorSanitizer.SanitizeField(stage),
                exception.GetType().FullName ?? exception.GetType().Name,
                exception.HResult.ToString("X8"),
                SanitizeStack(exception.ToString()));
#else
            var line = string.Join('|',
                DateTimeOffset.UtcNow.ToString("O"),
                "RELEASE",
                operation.Id.ToString("N"),
                operation.RecordKind.ToString(),
                operation.State.ToString(),
                ErrorSanitizer.SanitizeField(stage),
                exception.GetType().FullName ?? exception.GetType().Name,
                exception.HResult.ToString("X8"));
#endif
            await File.AppendAllTextAsync(_path, line + Environment.NewLine, cancellationToken);
        }
        catch
        {
            // Diagnostics are best-effort and cannot prevent a recoverable transfer from proceeding.
        }
    }

#if DEBUG
    private static string SanitizeStack(string? details)
    {
        if (string.IsNullOrWhiteSpace(details))
            return "details-unavailable";
        var singleLine = details.Replace('|', '_').Replace('\r', ' ').Replace('\n', ' ');
        return SensitiveTokenRegex().Replace(singleLine, "$1=[REDACTED]");
    }

    [GeneratedRegex(@"(access_token|refresh_token|authorization|bearer|token)\s*[:=]\s*[^\s&;]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SensitiveTokenRegex();
#endif
}
