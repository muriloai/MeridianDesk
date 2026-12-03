using MeridianDesk.Core.People;
using MeridianDesk.Core.Schedule;

namespace MeridianDesk.Core.Focus;

public static class FocusTaskCompletion
{
    public static DateOnly? Complete(TodoTask task, DateTimeOffset now, DateOnly today)
    {
        DateOnly? nextDate = null;
        if (!task.IsCompleted && task.Recurrence != TaskRecurrenceKind.None)
        {
            nextDate = TodoTaskHelper.ComputeNextOccurrenceDate(task.DueDate ?? today, task.Recurrence);
            task.DueDate = nextDate;
            task.CompletedAtUtc = now;
            var subtasks = TodoTaskHelper.ParseSubtasks(task.SubtasksJson);
            if (subtasks.Count > 0)
            {
                task.SubtasksJson = TodoTaskHelper.SerializeSubtasks(subtasks.Select(s => s with { IsDone = false }));
            }
        }
        else
        {
            task.IsCompleted = true;
            task.CompletedAtUtc = now;
        }

        if (!string.IsNullOrWhiteSpace(task.ExternalTaskId) && task.SyncState != SyncState.NeedsAttention)
        {
            task.SyncState = SyncState.Pending;
        }
        task.UpdatedAtUtc = now;
        return nextDate;
    }
}
