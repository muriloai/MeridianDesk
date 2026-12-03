using MeridianDesk.Core.People;

namespace MeridianDesk.Core.Focus;

public sealed class FocusDockState
{
    public int Id { get; set; } = 1;
    public string QueueJson { get; set; } = "[]";
    public string ReturnStackJson { get; set; } = "[]";
    public Guid? ActiveTaskId { get; set; }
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

public sealed record FocusQueuePin(Guid TaskId, DateTimeOffset PinnedAtUtc);

public sealed record FocusDockItem(
    Guid Id,
    string Title,
    string? Notes,
    DateOnly? DueDate,
    TimeSpan Elapsed,
    SyncState SyncState)
{
    public string ElapsedDisplay => $"{(int)Elapsed.TotalHours:00}:{Elapsed.Minutes:00}:{Elapsed.Seconds:00}";
}

public sealed record FocusDockSnapshot(
    IReadOnlyList<FocusDockItem> Queue,
    IReadOnlyList<FocusDockItem> Available,
    Guid? ActiveTaskId,
    Guid? ResumeTaskId,
    string? ResumeTaskTitle,
    bool IsRunning,
    string? Error,
    Guid? UndoTaskId,
    string? UndoTaskTitle);
