using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Contexts;

namespace MeridianDesk.Core.Subscriptions;

public sealed class SubscriptionItem : IOwnedRecord, ISyncExcludableRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? OwnerAccountId { get; set; }
    public string ServiceName { get; set; } = string.Empty;
    public string PaidBy { get; set; } = "Eu";
    public bool IsPaidBySelf { get; set; } = true;
    public long InformativeAmountCents { get; set; }
    public DateOnly NextRenewalDate { get; set; }
    public RecurrenceUnit PeriodUnit { get; set; } = RecurrenceUnit.Months;
    public int PeriodInterval { get; set; } = 1;
    public int LeadDays { get; set; } = 7;
    /// <summary>
    /// JSON array of reminder offsets, in days before NextRenewalDate, e.g. [30,7,0].
    /// </summary>
    public string ReminderOffsetsDaysJson { get; set; } = "[30,7,0]";
    public bool IsActive { get; set; } = true;
    public bool ExcludeFromGoogleSync { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }

    public List<SubscriptionNote> History { get; set; } = [];
}

public sealed class SubscriptionNote : IOwnedRecord
{
    public Guid Id { get; set; }
    public Guid? OwnerAccountId { get; set; }
    public Guid SubscriptionItemId { get; set; }
    public DateOnly EntryDate { get; set; }
    public string Content { get; set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; set; }
}
