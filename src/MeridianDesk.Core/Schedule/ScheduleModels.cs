namespace MeridianDesk.Core.Schedule;

public enum AccountProviderKind
{
    Google = 0
}

public enum AccountStatus
{
    Active = 0,
    Revoked = 1,
    RateLimited = 2
}

public sealed class ConnectedAccount
{
    public const int MaxGoogleAccountsPerVault = 20;

    public Guid Id { get; set; } = Guid.NewGuid();
    public AccountProviderKind Provider { get; set; } = AccountProviderKind.Google;
    public string ExternalAccountId { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string ColorHex { get; set; } = "#2563EB";
    public string? EncryptedAccessToken { get; set; }
    public string? EncryptedRefreshToken { get; set; }
    public DateTimeOffset? TokenExpiresAtUtc { get; set; }
    public string GrantedScopes { get; set; } = string.Empty;
    public string? PeopleSyncToken { get; set; }
    public AccountStatus Status { get; set; } = AccountStatus.Active;
    public DateTimeOffset? LastSyncAtUtc { get; set; }
    public string? LastError { get; set; }
}

public sealed class CalendarSource
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ConnectedAccountId { get; set; }
    public string ExternalCalendarId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ColorHex { get; set; } = "#2563EB";
    public bool IsReadOnly { get; set; }
    public bool IsVisible { get; set; } = true;
    public string? SyncToken { get; set; }
}

public sealed class ScheduleEvent
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? CalendarSourceId { get; set; }
    public string? ExternalEventId { get; set; }
    public string? RecurringEventId { get; set; }
    public string? RemoteETag { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? Location { get; set; }
    public DateTimeOffset StartAtUtc { get; set; }
    public DateTimeOffset EndAtUtc { get; set; }
    public string TimeZoneId { get; set; } = TimeZoneInfo.Local.Id;
    public bool IsAllDay { get; set; }
    public DateOnly? AllDayStartDate { get; set; }
    public DateOnly? AllDayEndDate { get; set; }
    public bool IsCancelled { get; set; }
    public MeridianDesk.Core.People.SyncState SyncState { get; set; } = MeridianDesk.Core.People.SyncState.Synced;
    public string? ConflictSummary { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

public sealed class TaskListSource
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ConnectedAccountId { get; set; }
    public string ExternalTaskListId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ColorHex { get; set; } = "#0D9488";
    public bool IsVisible { get; set; } = true;
}

public sealed class TodoTask
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? TaskListSourceId { get; set; }
    public string? ExternalTaskId { get; set; }
    public string? RemoteETag { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? Notes { get; set; }
    public DateOnly? DueDate { get; set; }
    public TimeOnly? LocalReminderTime { get; set; }
    public bool IsCompleted { get; set; }
    public DateTimeOffset? CompletedAtUtc { get; set; }
    public MeridianDesk.Core.People.SyncState SyncState { get; set; } = MeridianDesk.Core.People.SyncState.Synced;
    public string? ConflictSummary { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

public enum OutboxOperationKind
{
    UpsertContact = 0,
    UpsertEvent = 1,
    DeleteEvent = 2,
    UpsertTask = 3,
    DeleteTask = 4
}

public enum OutboxStatus
{
    Pending = 0,
    InFlight = 1,
    AmbiguousNeedsReview = 2,
    Failed = 3,
    Completed = 4
}

public sealed class SyncOutboxItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ConnectedAccountId { get; set; }
    public OutboxOperationKind OperationKind { get; set; }
    public string EntityType { get; set; } = string.Empty;
    public Guid EntityId { get; set; }
    public string? ClientCorrelationId { get; set; }
    public string PayloadJson { get; set; } = "{}";
    public OutboxStatus Status { get; set; } = OutboxStatus.Pending;
    public int AttemptCount { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}
