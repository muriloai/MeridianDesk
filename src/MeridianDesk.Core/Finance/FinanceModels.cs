namespace MeridianDesk.Core.Finance;

using MeridianDesk.Core.Contexts;

public enum PaymentAccountKind
{
    CreditCard = 0,
    CompanyDirect = 1,
    StandaloneAccount = 2
}

public enum ClosingRuleKind
{
    FixedDayOfMonth = 0,
    DaysBeforeDueDate = 1
}

public enum ClosingDayPurchaseRule
{
    NextCycle = 0,
    CurrentCycle = 1
}

public enum PurchaseModality
{
    CashOrSingle = 0,
    Installments = 1,
    Recurring = 2
}

public enum RecurrenceUnit
{
    Days = 0,
    Months = 1,
    Years = 2
}

public sealed class PaymentAccount : IOwnedRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? OwnerAccountId { get; set; }
    public string Name { get; set; } = string.Empty;
    public PaymentAccountKind Kind { get; set; }
    public int DueDayOfMonth { get; set; } = 10;
    public ClosingRuleKind ClosingRuleKind { get; set; } = ClosingRuleKind.DaysBeforeDueDate;
    public int ClosingDayOrOffset { get; set; } = 7;
    public ClosingDayPurchaseRule ClosingDayBehavior { get; set; } = ClosingDayPurchaseRule.NextCycle;
    public DateOnly? RuleEffectiveFromDate { get; set; }
    public DateTimeOffset? LastUsedAtUtc { get; set; }
}

public sealed class Purchase : IOwnedRecord, ISyncExcludableRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? OwnerAccountId { get; set; }
    public string Description { get; set; } = string.Empty;
    public string? VendorName { get; set; }
    public Guid PaymentAccountId { get; set; }
    public long TotalAmountCents { get; set; }
    public DateOnly PurchaseDate { get; set; }
    public PurchaseModality Modality { get; set; }
    public int InstallmentCount { get; set; } = 1;
    public RecurrenceUnit? RecurrenceUnit { get; set; }
    public int? RecurrenceInterval { get; set; }
    public DateOnly? RecurrenceEndDate { get; set; }
    public bool ExcludeFromGoogleSync { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
}

public sealed class FinancialObligation : IOwnedRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? OwnerAccountId { get; set; }
    public Guid PurchaseId { get; set; }
    public Guid PaymentAccountId { get; set; }
    public string StableKey { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string? VendorName { get; set; }
    public int InstallmentNumber { get; set; } = 1;
    public int TotalInstallments { get; set; } = 1;
    public DateOnly? CycleClosingDate { get; set; }
    public DateOnly DueDate { get; set; }
    public DateOnly InvoiceReferenceMonth { get; set; }
    public bool IsProjectedDate { get; set; } = true;
    public bool IsCycleConfirmed { get; set; }
    public long AmountCents { get; set; }
    public long PaidAmountCents { get; set; }
    public bool IsCancelled { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }

    public long RemainingCents => IsCancelled ? 0 : Math.Max(0, AmountCents - PaidAmountCents);
    public bool IsSettled => IsCancelled || RemainingCents == 0;
}

public sealed class BalanceSnapshot : IOwnedRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? OwnerAccountId { get; set; }
    public DateOnly AsOfDate { get; set; }
    public long AmountCents { get; set; }
    public string Note { get; set; } = MeridianDesk.Core.Resources.Strings.Core_OpeningBalanceNote;
    public DateTimeOffset CreatedAtUtc { get; set; }
}

public sealed class ExpectedIncome : IOwnedRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? OwnerAccountId { get; set; }
    public string Description { get; set; } = string.Empty;
    public DateOnly ExpectedDate { get; set; }
    public long AmountCents { get; set; }
    public long ReceivedAmountCents { get; set; }
    public bool IsCancelled { get; set; }

    public long RemainingCents => IsCancelled ? 0 : Math.Max(0, AmountCents - ReceivedAmountCents);
}

public enum SettlementKind
{
    ObligationPayment = 0,
    IncomeReceipt = 1
}

public sealed class SettlementEntry : IOwnedRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? OwnerAccountId { get; set; }
    public SettlementKind Kind { get; set; }
    public Guid? FinancialObligationId { get; set; }
    public Guid? ExpectedIncomeId { get; set; }
    public Guid? BatchInvoicePaymentId { get; set; }
    public DateOnly SettledDate { get; set; }
    public long AmountCents { get; set; }
    public string? Note { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
}
