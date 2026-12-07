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

public enum SyncOutcomeKind
{
    Never = 0,
    Success = 1,
    BlockedByConflict = 2,
    Failed = 3
}

public sealed class ConnectedAccount
{
    public const int MaxAccountsPerProvider = 20;

    public Guid Id { get; set; } = Guid.NewGuid();
    public AccountProviderKind Provider { get; set; } = AccountProviderKind.Google;
    public string ExternalAccountId { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string? UserLabel { get; set; }
    public string ColorHex { get; set; } = "#2563EB";
    public string? EncryptedAccessToken { get; set; }
    public string? EncryptedRefreshToken { get; set; }
    public DateTimeOffset? TokenExpiresAtUtc { get; set; }
    public string GrantedScopes { get; set; } = string.Empty;
    /// <summary>
    /// OAuth profile used to authorize and refresh this account's tokens.
    /// </summary>
    public Guid? OAuthProfileId { get; set; }
    public string? PeopleSyncToken { get; set; }
    public bool EnableContactsSync { get; set; } = true;
    public bool EnableCalendarSync { get; set; } = true;
    public bool EnableTasksSync { get; set; } = true;
    /// <summary>
    /// Whether Meridian-only encrypted records are copied to this account's appDataFolder.
    /// </summary>
    public bool EnableMeridianDataBackup { get; set; } = true;
    public bool EnableFinanceBackup { get; set; } = true;
    public bool EnableSubscriptionsBackup { get; set; } = true;
    public bool EnableNotesBackup { get; set; } = true;
    public bool EnableFocusTimeBackup { get; set; } = true;
    public AccountStatus Status { get; set; } = AccountStatus.Active;
    public SyncOutcomeKind LastSyncOutcome { get; set; } = SyncOutcomeKind.Never;
    public string? LastSyncSummary { get; set; }
    public DateTimeOffset? LastSyncAtUtc { get; set; }
    public string? LastError { get; set; }
}

public sealed class CalendarSource
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? ConnectedAccountId { get; set; }
    public string ExternalCalendarId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ColorHex { get; set; } = "#2563EB";
    public bool IsReadOnly { get; set; }
    public bool IsVisible { get; set; } = true;
    public string AccessRole { get; set; } = "reader";
    public string? DataOwner { get; set; }
    public bool IsPrimary { get; set; }
    public bool IsDefault { get; set; }
    public string? SyncToken { get; set; }
}

public sealed class ScheduleEvent : MeridianDesk.Core.Contexts.IOwnedRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? OwnerAccountId { get; set; }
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
    public MeridianDesk.Core.People.SyncState SyncState { get; set; } = MeridianDesk.Core.People.SyncState.Pending;
    public string? ConflictSummary { get; set; }
    public string? BaseSnapshotJson { get; set; }
    public string? RemoteConflictSnapshotJson { get; set; }
    public string? RemoteConflictETag { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

public sealed class TaskListSource
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? ConnectedAccountId { get; set; }
    public string ExternalTaskListId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string ColorHex { get; set; } = "#0D9488";
    public bool IsVisible { get; set; } = true;
    public bool IsDefault { get; set; }
}

public enum TaskRecurrenceKind
{
    None = 0,
    Daily = 1,
    Weekly = 2,
    Monthly = 3,
    Yearly = 4
}

public sealed record TodoTaskSubtask(string Title, bool IsDone);

public sealed class TodoTask : MeridianDesk.Core.Contexts.IOwnedRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? OwnerAccountId { get; set; }
    public Guid? TaskListSourceId { get; set; }
    public string? ExternalTaskId { get; set; }
    public string? RemoteETag { get; set; }
    public string ListName { get; set; } = MeridianDesk.Core.Resources.Strings.Core_MyTasks;
    public string Title { get; set; } = string.Empty;
    public string? Notes { get; set; }
    public DateOnly? DueDate { get; set; }
    public TimeOnly? LocalReminderTime { get; set; }
    public bool IsStarred { get; set; }
    public TaskRecurrenceKind Recurrence { get; set; } = TaskRecurrenceKind.None;
    public string? SubtasksJson { get; set; }
    public bool IsCompleted { get; set; }
    public DateTimeOffset? CompletedAtUtc { get; set; }
    public MeridianDesk.Core.People.SyncState SyncState { get; set; } = MeridianDesk.Core.People.SyncState.Pending;
    public string? ConflictSummary { get; set; }
    public string? BaseSnapshotJson { get; set; }
    public string? RemoteConflictSnapshotJson { get; set; }
    public string? RemoteConflictETag { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

public static class TodoTaskHelper
{
    public static IReadOnlyList<TodoTaskSubtask> ParseSubtasks(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<List<TodoTaskSubtask>>(json) ?? [];
        }
        catch
        {
            return [];
        }
    }

    public static string? SerializeSubtasks(IEnumerable<TodoTaskSubtask>? subtasks)
    {
        if (subtasks is null)
        {
            return null;
        }

        var clean = subtasks
            .Where(s => !string.IsNullOrWhiteSpace(s.Title))
            .Select(s => new TodoTaskSubtask(s.Title.Trim(), s.IsDone))
            .ToList();

        return clean.Count == 0 ? null : System.Text.Json.JsonSerializer.Serialize(clean);
    }

    public static DateOnly ComputeNextOccurrenceDate(DateOnly baseDate, TaskRecurrenceKind recurrence) =>
        recurrence switch
        {
            TaskRecurrenceKind.Daily => baseDate.AddDays(1),
            TaskRecurrenceKind.Weekly => baseDate.AddDays(7),
            TaskRecurrenceKind.Monthly => baseDate.AddMonths(1),
            TaskRecurrenceKind.Yearly => baseDate.AddYears(1),
            _ => baseDate
        };

    public static string FormatRecurrenceLabel(TaskRecurrenceKind recurrence) =>
        recurrence switch
        {
            TaskRecurrenceKind.Daily => MeridianDesk.Core.Resources.Strings.Core_RecurrenceDaily,
            TaskRecurrenceKind.Weekly => MeridianDesk.Core.Resources.Strings.Core_RecurrenceWeekly,
            TaskRecurrenceKind.Monthly => MeridianDesk.Core.Resources.Strings.Core_RecurrenceMonthly,
            TaskRecurrenceKind.Yearly => MeridianDesk.Core.Resources.Strings.Core_RecurrenceYearly,
            _ => MeridianDesk.Core.Resources.Strings.Core_RecurrenceNone
        };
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
