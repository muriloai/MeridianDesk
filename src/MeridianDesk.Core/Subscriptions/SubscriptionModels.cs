using MeridianDesk.Core.Finance;

namespace MeridianDesk.Core.Subscriptions;

public sealed class SubscriptionItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string ServiceName { get; set; } = string.Empty;
    public string PaidBy { get; set; } = "Eu";
    public bool IsPaidBySelf { get; set; } = true;
    public long InformativeAmountCents { get; set; }
    public DateOnly NextRenewalDate { get; set; }
    public RecurrenceUnit PeriodUnit { get; set; } = RecurrenceUnit.Months;
    public int PeriodInterval { get; set; } = 1;
    public int LeadDays { get; set; } = 7;
    public Guid? LinkedPurchaseId { get; set; }
    public bool IsActive { get; set; } = true;
    public DateTimeOffset UpdatedAtUtc { get; set; }

    public List<SubscriptionNote> History { get; set; } = [];
}

public sealed class SubscriptionNote
{
    public Guid Id { get; set; }
    public Guid SubscriptionItemId { get; set; }
    public DateOnly EntryDate { get; set; }
    public string Content { get; set; } = string.Empty;
    public DateTimeOffset CreatedAtUtc { get; set; }
}
