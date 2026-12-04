using MeridianDesk.Core.Sync;

namespace MeridianDesk.Infrastructure.Google;

/// <summary>Writes minimal diagnostic metadata for unexpected transfer failures, never record payloads or tokens.</summary>
public sealed class TransferDiagnosticLog
{
    private readonly string _path;

    public TransferDiagnosticLog(string? path = null) =>
        _path = path ?? Path.Combine(FindProjectRoot() ?? AppContext.BaseDirectory, "meridian-contextos.log");

    public string PathName => _path;

    private static string? FindProjectRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, ".git")) ||
                File.Exists(Path.Combine(directory.FullName, "plano_contextos.md")))
                return directory.FullName;
        }
        return Environment.GetEnvironmentVariable("MERIDIAN_PROJECT_ROOT") is { Length: > 0 } configured && Directory.Exists(configured)
            ? configured : null;
    }

    public async Task TryWriteAsync(RecordTransferOperation operation, string stage, Exception exception, CancellationToken cancellationToken = default)
    {
        try
        {
            var line = string.Join('|',
                DateTimeOffset.UtcNow.ToString("O"),
                operation.Id.ToString("N"),
                stage.Replace('|', '_'),
                exception.GetType().FullName ?? exception.GetType().Name,
                exception.HResult.ToString("X8"),
                (exception.StackTrace ?? "stack-unavailable").Replace('\r', ' ').Replace('\n', ' '));
            await File.AppendAllTextAsync(_path, line + Environment.NewLine, cancellationToken);
        }
        catch
        {
            // Diagnostics are best-effort and cannot prevent a recoverable transfer from proceeding.
        }
    }
}
