using MeridianDesk.Core.People;
using MeridianDesk.Core.Contexts;

namespace MeridianDesk.Core.Focus;

public sealed class FocusDockState
{
    public int Id { get; set; } = 1;
    public string QueueJson { get; set; } = "[]";
    public string ReturnStackJson { get; set; } = "[]";
    public Guid? ActiveTaskId { get; set; }
    public Guid? ActiveSegmentId { get; set; }
    public Guid? ResumeTaskId { get; set; }
    public bool IsRunning { get; set; }
    public DateTimeOffset? CheckpointUtc { get; set; }
}

public sealed class FocusTimeEntry
{
    public Guid TaskId { get; set; }
    public string TaskTitle { get; set; } = string.Empty;
    public long ElapsedTicks { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

/// <summary>
/// A single focus interval. Stable segment IDs make private Google backup sync idempotent.
/// </summary>
public sealed class FocusTimeSegment : IOwnedRecord, ISyncExcludableRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? TaskId { get; set; }
    /// <summary>
    /// Portable reference to a native Google Task; local TaskId can differ between vault installations.
    /// </summary>
    public string? TaskSourceAccountExternalId { get; set; }
    public string? TaskListExternalId { get; set; }
    public string? TaskExternalId { get; set; }
    public Guid? OwnerAccountId { get; set; }
    public string TaskTitle { get; set; } = string.Empty;
    public DateTimeOffset StartedAtUtc { get; set; }
    public DateTimeOffset? EndedAtUtc { get; set; }
    public long ElapsedTicks { get; set; }
    public bool IsAdjustment { get; set; }
    public bool ExcludeFromGoogleSync { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public SyncState SyncState { get; set; } = SyncState.Pending;
}

public sealed record FocusQueuePin(Guid TaskId, DateTimeOffset PinnedAtUtc);

public sealed record FocusDockItem(
    Guid Id,
    string Title,
    string? Notes,
    DateOnly? DueDate,
    TimeSpan Elapsed,
    SyncState SyncState)
{
    public Guid? OwnerAccountId { get; init; }
    public string OwnerLabel { get; init; } = "Local";
    public string DisplayTitle => $"{Title} · {OwnerLabel}";
    public string ElapsedDisplay => $"{(int)Elapsed.TotalHours:00}:{Elapsed.Minutes:00}:{Elapsed.Seconds:00}";
}

public sealed record FocusOwnerChoice(Guid? OwnerAccountId, string Label);

public sealed record FocusDockSnapshot(
    IReadOnlyList<FocusDockItem> Queue,
    IReadOnlyList<FocusDockItem> Available,
    Guid? ActiveTaskId,
    Guid? ResumeTaskId,
    string? ResumeTaskTitle,
    bool IsRunning,
    string? Error,
    Guid? UndoTaskId,
    string? UndoTaskTitle)
{
    public IReadOnlyList<FocusOwnerChoice> Owners { get; init; } = [];
    public Guid? DefaultOwnerAccountId { get; init; }
}
