namespace MeridianDesk.Core.Alerts;

using MeridianDesk.Core.Contexts;

public enum AlertSourceKind
{
    Birthday = 0,
    Event = 1,
    Task = 2,
    FinanceObligation = 3,
    Subscription = 4
}

public enum AlertStatus
{
    Active = 0,
    DismissedForOccurrence = 1,
    Removed = 2,
    CompletedBySource = 3
}

public enum AlertHistoryAction
{
    Created = 0,
    DeliveredWindows = 1,
    DeliveredBanner = 2,
    BannerClosed = 3,
    DismissedOccurrence = 4,
    Undismissed = 5,
    Removed = 6,
    SourceCompletedOrCancelled = 7,
    SourceUpdated = 8
}

public sealed class AlertItem : IOwnedRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? OwnerAccountId { get; set; }
    public string StableKey { get; set; } = string.Empty;
    public AlertSourceKind SourceKind { get; set; }
    public Guid SourceEntityId { get; set; }
    public Guid? SecondaryAccountId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? Subtitle { get; set; }
    public DateOnly OccurrenceDate { get; set; }
    public DateTimeOffset? TriggerAtUtc { get; set; }
    public AlertStatus Status { get; set; } = AlertStatus.Active;
    public string? RemovalReason { get; set; }
    public bool DeliveredWindows { get; set; }
    public bool DeliveredBanner { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}

public sealed class AlertHistoryEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid AlertItemId { get; set; }
    public string StableKey { get; set; } = string.Empty;
    public AlertHistoryAction Action { get; set; }
    public string? Details { get; set; }
    public DateTimeOffset OccurredAtUtc { get; set; }
}
