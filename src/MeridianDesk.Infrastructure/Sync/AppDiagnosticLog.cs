using System.Text;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Vault;
using Microsoft.Extensions.Logging;

namespace MeridianDesk.Infrastructure.Sync;

/// <summary>
/// Centralized diagnostic log writer.
/// In Debug builds, writes full exception details for development troubleshooting.
/// In Release builds, writes only simplified, non-sensitive metadata (no exception messages, stack traces, paths, tokens, or payloads).
/// </summary>
public sealed class AppDiagnosticLog
{
    private static readonly Lock WriteGate = new();
    private static readonly Lazy<AppDiagnosticLog> DefaultInstance = new(() => new AppDiagnosticLog());

    public static AppDiagnosticLog Default => DefaultInstance.Value;

    public string PathName { get; }
    private readonly bool _hasExplicitPath;

    public AppDiagnosticLog(
        string? path = null,
        string? baseDirectory = null,
        string? fallbackDirectory = null,
        Func<string, string?>? getEnvironmentVariable = null)
    {
        _hasExplicitPath = !string.IsNullOrWhiteSpace(path);
        PathName = DiagnosticPathResolver.ResolveLogFilePath(
            "meridian-diagnostics.log", path, baseDirectory, fallbackDirectory, getEnvironmentVariable);
    }

    public void RecordException(string component, string stage, Exception exception, string? correlationId = null)
    {
        var line = ErrorSanitizer.FormatDiagnosticLogLine(
            DateTimeOffset.UtcNow,
            component,
            stage,
            exception,
            correlationId);
        TryAppendLine(line);
    }

    public void RecordLogEntry(LogLevel level, string category, int eventId, string? message, Exception? exception)
    {
        var line = ErrorSanitizer.FormatLoggerEntry(
            DateTimeOffset.UtcNow,
            level.ToString(),
            category,
            eventId,
            message,
            exception);
        TryAppendLine(line);
    }

    private void TryAppendLine(string line)
    {
        if (DiagnosticPathResolver.IsZeroResidueEnabled && !_hasExplicitPath)
            return;

        try
        {
            lock (WriteGate)
            {
                var dir = Path.GetDirectoryName(PathName);
                if (!string.IsNullOrWhiteSpace(dir))
                    Directory.CreateDirectory(dir);
                File.AppendAllText(PathName, line + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch
        {
            // Diagnostics are best-effort and must never interrupt user operations.
        }
    }
}

public sealed class AppDiagnosticLoggerProvider(AppDiagnosticLog? log = null) : ILoggerProvider
{
    private readonly AppDiagnosticLog _log = log ?? AppDiagnosticLog.Default;

    public ILogger CreateLogger(string categoryName) => new AppDiagnosticCategoryLogger(_log, categoryName);

    public void Dispose()
    {
    }

    private sealed class AppDiagnosticCategoryLogger(AppDiagnosticLog log, string categoryName) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;

#if DEBUG
            var message = formatter(state, exception);
#else
            var message = (string?)null;
#endif
            log.RecordLogEntry(logLevel, categoryName, eventId.Id, message, exception);
        }
    }
}
