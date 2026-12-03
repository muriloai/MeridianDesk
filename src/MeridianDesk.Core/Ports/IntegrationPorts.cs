using MeridianDesk.Core.Alerts;

namespace MeridianDesk.Core.Ports;

public interface INotificationChannel
{
    Task DeliverWindowsNotificationAsync(AlertItem alert, bool genericMode, CancellationToken cancellationToken = default);
    Task DeliverFloatingBannerAsync(AlertItem alert, bool genericMode, CancellationToken cancellationToken = default);
}

public interface IStartupRegistrationService
{
    bool IsRegistered();
    void SetEnabled(bool enabled, string executablePath);
}

public sealed record OAuthTokenResult(
    string ExternalAccountId,
    string Email,
    string DisplayName,
    string AccessToken,
    string RefreshToken,
    DateTimeOffset ExpiresAtUtc,
    string GrantedScopes);

public sealed record RemoteContactPayload(
    string ExternalRecordId,
    string ETag,
    string FullName,
    string? Nickname,
    int? BirthdayMonth,
    int? BirthdayDay,
    int? BirthdayYear,
    IReadOnlyList<(string Number, string Label)> Phones,
    IReadOnlyList<(string Email, string Label)> Emails,
    IReadOnlyList<(string Address, string Label)> Addresses,
    string? Notes);

public sealed record RemoteCalendarInfo(string ExternalCalendarId, string Name, string ColorHex, bool IsReadOnly);

public sealed record RemoteEventPayload(
    string ExternalEventId,
    string? RecurringEventId,
    string ETag,
    string Title,
    string? Description,
    string? Location,
    DateTimeOffset StartAtUtc,
    DateTimeOffset EndAtUtc,
    string TimeZoneId,
    bool IsAllDay,
    DateOnly? AllDayStartDate,
    DateOnly? AllDayEndDate,
    bool IsCancelled);

public sealed record RemoteTaskListInfo(string ExternalTaskListId, string Name);

public sealed record RemoteTaskPayload(
    string ExternalTaskId,
    string ETag,
    string Title,
    string? Notes,
    DateOnly? DueDate,
    bool IsCompleted,
    DateTimeOffset? CompletedAtUtc);

public sealed record GoogleSyncPageResult<T>(
    IReadOnlyList<T> Items,
    string? NextSyncToken,
    bool SyncTokenExpired);

public sealed record GoogleOAuthClientCredentials(string ClientId, string? ClientSecret = null);

public interface IGoogleAuthPort
{
    Task<OAuthTokenResult> AuthorizeInteractiveAsync(IReadOnlyList<string> scopes, CancellationToken cancellationToken = default);

    Task<OAuthTokenResult> AuthorizeInteractiveAsync(
        IReadOnlyList<string> scopes,
        GoogleOAuthClientCredentials? credentialOverride,
        CancellationToken cancellationToken = default) =>
        AuthorizeInteractiveAsync(scopes, cancellationToken);

    Task<OAuthTokenResult> RefreshTokenAsync(string refreshToken, CancellationToken cancellationToken = default);

    Task<OAuthTokenResult> RefreshTokenAsync(
        string refreshToken,
        GoogleOAuthClientCredentials? credentialOverride,
        CancellationToken cancellationToken = default) =>
        RefreshTokenAsync(refreshToken, cancellationToken);
}

public interface IGoogleSyncPort
{
    Task<GoogleSyncPageResult<RemoteContactPayload>> FetchContactsAsync(
        string accessToken,
        string? syncToken,
        CancellationToken cancellationToken = default);

    Task<(string ExternalRecordId, string ETag)> UpsertContactAsync(
        string accessToken,
        string? existingResourceName,
        string? existingETag,
        RemoteContactPayload contact,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RemoteCalendarInfo>> ListCalendarsAsync(string accessToken, CancellationToken cancellationToken = default);

    Task<GoogleSyncPageResult<RemoteEventPayload>> FetchEventsAsync(
        string accessToken,
        string externalCalendarId,
        string? syncToken,
        CancellationToken cancellationToken = default);

    Task<(string ExternalEventId, string ETag)> UpsertEventAsync(
        string accessToken,
        string externalCalendarId,
        string? existingEventId,
        RemoteEventPayload payload,
        CancellationToken cancellationToken = default);

    Task DeleteEventAsync(
        string accessToken,
        string externalCalendarId,
        string externalEventId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RemoteTaskListInfo>> ListTaskListsAsync(string accessToken, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RemoteTaskPayload>> FetchTasksAsync(
        string accessToken,
        string externalTaskListId,
        CancellationToken cancellationToken = default);

    Task<(string ExternalTaskId, string ETag)> UpsertTaskAsync(
        string accessToken,
        string externalTaskListId,
        string? existingTaskId,
        RemoteTaskPayload payload,
        CancellationToken cancellationToken = default);

    Task DeleteTaskAsync(
        string accessToken,
        string externalTaskListId,
        string externalTaskId,
        CancellationToken cancellationToken = default);
}
