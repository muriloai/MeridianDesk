using System.Net;

namespace MeridianDesk.Core.Common;

/// <summary>
/// Marker interface for domain exceptions that already carry an intentionally localized, user-safe message
/// without leaking internal paths, tokens, stack traces, or personal data.
/// </summary>
public interface IUserSafeError
{
    string UserSafeMessage { get; }
    bool SourceRejectedWithoutMutation => false;
}

/// <summary>
/// Exception carrying an already-localized, user-safe domain message that does not contain sensitive data.
/// </summary>
public class UserSafeException : InvalidOperationException, IUserSafeError
{
    public UserSafeException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }

    public string UserSafeMessage => Message;
}

/// <summary>
/// InvalidOperationException carrying a user-safe localized message and optional transfer state hint.
/// </summary>
public class UserSafeInvalidOperationException : InvalidOperationException, IUserSafeError
{
    public UserSafeInvalidOperationException(
        string message,
        bool sourceRejectedWithoutMutation = false,
        Exception? innerException = null)
        : base(message, innerException)
    {
        SourceRejectedWithoutMutation = sourceRejectedWithoutMutation;
    }

    public string UserSafeMessage => Message;
    public bool SourceRejectedWithoutMutation { get; }
}

/// <summary>
/// Centralized policy for user-facing error sanitization and Debug vs. Release diagnostic logging.
/// In Debug builds, full raw exception details are emitted to local diagnostic logs.
/// In Release builds, logs are strictly simplified (no raw exception messages, stack traces, paths, tokens, or payloads)
/// and unexpected exception messages are never exposed to the end user.
/// </summary>
public static class ErrorSanitizer
{
#if DEBUG
    public const bool IsDetailedLoggingEnabled = true;
#else
    public const bool IsDetailedLoggingEnabled = false;
#endif

    public static string ToUserSafeMessage(
        Exception exception,
        string fallbackMessage,
        string? cancelledMessage = null,
        string? unauthorizedMessage = null,
        string? forbiddenMessage = null,
        string? notFoundMessage = null,
        string? rateLimitedMessage = null)
    {
        if (exception is IUserSafeError safe && !string.IsNullOrWhiteSpace(safe.UserSafeMessage))
            return safe.UserSafeMessage;

        if (exception is OperationCanceledException && !string.IsNullOrWhiteSpace(cancelledMessage))
            return cancelledMessage;

        if (exception is HttpRequestException httpEx)
        {
            return httpEx.StatusCode switch
            {
                HttpStatusCode.Unauthorized when !string.IsNullOrWhiteSpace(unauthorizedMessage) => unauthorizedMessage,
                HttpStatusCode.Forbidden when !string.IsNullOrWhiteSpace(forbiddenMessage) => forbiddenMessage,
                HttpStatusCode.NotFound when !string.IsNullOrWhiteSpace(notFoundMessage) => notFoundMessage,
                (HttpStatusCode)429 when !string.IsNullOrWhiteSpace(rateLimitedMessage) => rateLimitedMessage,
                _ => fallbackMessage
            };
        }

        return fallbackMessage;
    }

    public static string FormatDiagnosticLogLine(
        DateTimeOffset timestampUtc,
        string component,
        string stage,
        Exception exception,
        string? correlationId = null)
    {
        var safeComponent = SanitizeField(component);
        var safeStage = SanitizeField(stage);
        var safeCorrelation = string.IsNullOrWhiteSpace(correlationId) ? "-" : SanitizeField(correlationId);
        var exceptionType = exception.GetType().FullName ?? exception.GetType().Name;
        var hresult = exception.HResult.ToString("X8");

#if DEBUG
        var rawDetails = SanitizeSingleLine(exception.ToString());
        return string.Join('|',
            timestampUtc.ToString("O"),
            "DEBUG",
            safeComponent,
            safeStage,
            safeCorrelation,
            exceptionType,
            hresult,
            rawDetails);
#else
        return string.Join('|',
            timestampUtc.ToString("O"),
            "RELEASE",
            safeComponent,
            safeStage,
            safeCorrelation,
            exceptionType,
            hresult);
#endif
    }

    public static string FormatLoggerEntry(
        DateTimeOffset timestampUtc,
        string level,
        string category,
        int eventId,
        string? formattedMessage,
        Exception? exception)
    {
        var safeCategory = SanitizeField(category);
#if DEBUG
        var msg = SanitizeSingleLine(formattedMessage);
        var exText = exception is null ? string.Empty : "|" + SanitizeSingleLine(exception.ToString());
        return $"{timestampUtc:O}|DEBUG|{level}|{safeCategory}|EventId={eventId}|{msg}{exText}";
#else
        var exPart = exception is null
            ? "NoException"
            : $"{exception.GetType().FullName ?? exception.GetType().Name}|0x{exception.HResult:X8}";
        return $"{timestampUtc:O}|RELEASE|{level}|{safeCategory}|EventId={eventId}|{exPart}";
#endif
    }

    public static string SanitizeField(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? "unknown"
            : value.Replace('|', '_').Replace('\r', ' ').Replace('\n', ' ').Trim();

    private static string SanitizeSingleLine(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? "-"
            : value.Replace('|', '_').Replace('\r', ' ').Replace('\n', ' ').Trim();
}
