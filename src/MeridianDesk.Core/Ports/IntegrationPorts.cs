using MeridianDesk.Core.Alerts;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Sync;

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
    string? Notes,
    bool HasUnmodeledFields = false,
    IReadOnlyList<string>? ClientDataKeys = null,
    IReadOnlyList<(string Key, string Value)>? ClientData = null,
    bool IsDeleted = false);

public sealed record RemoteCalendarInfo(string ExternalCalendarId, string Name, string ColorHex, bool IsReadOnly,
    string AccessRole = "reader", string? DataOwner = null, bool IsPrimary = false);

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
    bool IsCancelled,
    bool HasAttendees = false,
    bool HasRecurrence = false,
    bool HasAttachments = false);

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

    Task DeleteContactAsync(string accessToken, string resourceName, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(MeridianDesk.Core.Resources.Strings.Core_AdapterNoContactDelete);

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

    Task<(string ExternalEventId, string ETag)> UpsertTransferEventAsync(
        string accessToken,
        string externalCalendarId,
        string? existingEventId,
        string idempotentEventId,
        RemoteEventPayload payload,
        CancellationToken cancellationToken = default) =>
        UpsertEventAsync(accessToken, externalCalendarId, existingEventId, payload, cancellationToken);

    Task DeleteEventAsync(
        string accessToken,
        string externalCalendarId,
        string externalEventId,
        CancellationToken cancellationToken = default);

    Task DeleteEventIfMatchAsync(string accessToken, string externalCalendarId, string externalEventId, string expectedETag,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(MeridianDesk.Core.Resources.Strings.Core_AdapterNoEventConditionalDelete);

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

public sealed record GoogleAppDataFile(string Id, string Name, string? Revision, DateTimeOffset? ModifiedAtUtc);

/// <summary>
/// Private Google Drive appDataFolder file operations used only by Meridian's encrypted archive.
/// </summary>
public interface IGooglePrivateVaultDrivePort
{
    Task<GoogleAppDataFile?> FindAsync(string accessToken, string name, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<GoogleAppDataFile>> FindAllAsync(string accessToken, string namePrefix, CancellationToken cancellationToken = default);
    Task<byte[]> DownloadAsync(string accessToken, string fileId, CancellationToken cancellationToken = default);
    Task<GoogleAppDataFile> UploadAsync(string accessToken, string name, string? existingFileId, byte[] content, CancellationToken cancellationToken = default);
    Task DeleteAsync(string accessToken, string fileId, CancellationToken cancellationToken = default);
}

public sealed record GoogleTransferValidation(
    bool CanProceed,
    bool SourceChanged,
    bool PossibleDuplicate,
    string? Message,
    string? SourceVersion = null,
    IReadOnlyList<string>? DestinationCandidateIds = null);

public sealed record GoogleTransferApplyResult(string? DestinationRecordId, string? DestinationVersion);

/// <summary>
/// Remote half of a carefully journaled owner transfer. Implementations must be idempotent.
/// </summary>
public interface IGoogleRecordTransferPort
{
    Task<GoogleTransferValidation> ReceiveAndValidateAsync(RecordTransferOperation operation, string originalRecordJson, string destinationRecordJson, bool proceedDespitePossibleDuplicate, CancellationToken cancellationToken = default);
    Task<GoogleTransferApplyResult> ApplyDestinationAsync(RecordTransferOperation operation, string destinationRecordJson, CancellationToken cancellationToken = default);
    Task DeleteOriginAsync(RecordTransferOperation operation, string originalRecordJson, CancellationToken cancellationToken = default);
    Task RollbackDestinationAsync(RecordTransferOperation operation, CancellationToken cancellationToken = default);
}

public sealed record PrivateVaultTransferCommit(string CommitId, DateTimeOffset CommittedAtUtc);

/// <summary>
/// Append-only remote half for Meridian-only bundles moved between account archives.
/// </summary>
public interface IGooglePrivateVaultTransferPort
{
    Task<GoogleTransferValidation> ValidateTransferBundleAsync(
        ConnectedAccount? source,
        string? sourceAccessToken,
        ConnectedAccount? destination,
        string? destinationAccessToken,
        RecordTransferOperation operation,
        string sourceBundleJson,
        string destinationBundleJson,
        CancellationToken cancellationToken = default);

    Task<PrivateVaultTransferCommit> UpsertTransferBundleAsync(
        ConnectedAccount destination,
        string accessToken,
        RecordTransferOperation operation,
        string destinationBundleJson,
        CancellationToken cancellationToken = default);

    Task<PrivateVaultTransferCommit> DeleteTransferBundleFromSourceAsync(
        ConnectedAccount source,
        string accessToken,
        RecordTransferOperation operation,
        string sourceBundleJson,
        CancellationToken cancellationToken = default);

    Task RollbackTransferBundleAsync(
        ConnectedAccount destination,
        string accessToken,
        RecordTransferOperation operation,
        CancellationToken cancellationToken = default);
}
