using MeridianDesk.Core.Common;

namespace MeridianDesk.Core.Finance;

public sealed record BillingCycleInfo(
    DateOnly InvoiceReferenceMonth,
    DateOnly ClosingDate,
    DateOnly DueDate);

public static class BillingCycleCalculator
{
    public static BillingCycleInfo ComputeCycleForDueMonth(PaymentAccount account, int year, int month)
    {
        var dueDate = DomainPrimitives.ResolveDayInMonth(year, month, account.DueDayOfMonth);
        DateOnly closingDate;

        if (account.ClosingRuleKind == ClosingRuleKind.DaysBeforeDueDate)
        {
            closingDate = dueDate.AddDays(-Math.Max(0, account.ClosingDayOrOffset));
        }
        else
        {
            // Fixed day of month: if closing day > due day, closing happens in the previous month
            if (account.ClosingDayOrOffset > account.DueDayOfMonth)
            {
                var prev = new DateOnly(year, month, 1).AddMonths(-1);
                closingDate = DomainPrimitives.ResolveDayInMonth(prev.Year, prev.Month, account.ClosingDayOrOffset);
            }
            else
            {
                closingDate = DomainPrimitives.ResolveDayInMonth(year, month, account.ClosingDayOrOffset);
            }
        }

        return new BillingCycleInfo(new DateOnly(year, month, 1), closingDate, dueDate);
    }

    public static BillingCycleInfo ResolveCycleForPurchaseDate(PaymentAccount account, DateOnly purchaseDate)
    {
        if (account.Kind != PaymentAccountKind.CreditCard)
        {
            var due = DomainPrimitives.ResolveDayInMonth(purchaseDate.Year, purchaseDate.Month, account.DueDayOfMonth);
            if (due < purchaseDate)
            {
                var next = purchaseDate.AddMonths(1);
                due = DomainPrimitives.ResolveDayInMonth(next.Year, next.Month, account.DueDayOfMonth);
            }
            return new BillingCycleInfo(new DateOnly(due.Year, due.Month, 1), purchaseDate, due);
        }

        var cursor = new DateOnly(purchaseDate.Year, purchaseDate.Month, 1).AddMonths(-1);
        for (var i = 0; i < 6; i++)
        {
            var cycle = ComputeCycleForDueMonth(account, cursor.Year, cursor.Month);
            var fitsCurrent = account.ClosingDayBehavior == ClosingDayPurchaseRule.CurrentCycle
                ? purchaseDate <= cycle.ClosingDate
                : purchaseDate < cycle.ClosingDate;

            if (fitsCurrent)
            {
                return cycle;
            }
            cursor = cursor.AddMonths(1);
        }

        var fallback = purchaseDate.AddMonths(1);
        return ComputeCycleForDueMonth(account, fallback.Year, fallback.Month);
    }

    public static IReadOnlyList<BillingCycleInfo> PreviewNextCycles(PaymentAccount account, DateOnly fromDate, int count = 3)
    {
        var first = ResolveCycleForPurchaseDate(account, fromDate);
        var list = new List<BillingCycleInfo>(count) { first };
        var refMonth = first.InvoiceReferenceMonth;

        for (var i = 1; i < count; i++)
        {
            refMonth = refMonth.AddMonths(1);
            list.Add(ComputeCycleForDueMonth(account, refMonth.Year, refMonth.Month));
        }
        return list;
    }

    public static List<FinancialObligation> BuildObligationsForPurchase(
        Purchase purchase,
        PaymentAccount account,
        DateOnly? explicitSingleDueDate = null,
        DateOnly? recurrenceHorizonEnd = null)
    {
        var result = new List<FinancialObligation>();

        if (purchase.Modality == PurchaseModality.CashOrSingle)
        {
            var cycle = ResolveCycleForPurchaseDate(account, purchase.PurchaseDate);
            var due = explicitSingleDueDate ?? cycle.DueDate;
            result.Add(new FinancialObligation
            {
                PurchaseId = purchase.Id,
                PaymentAccountId = account.Id,
                StableKey = $"cash:{purchase.Id:N}",
                Description = purchase.Description,
                VendorName = purchase.VendorName,
                InstallmentNumber = 1,
                TotalInstallments = 1,
                CycleClosingDate = account.Kind == PaymentAccountKind.CreditCard ? cycle.ClosingDate : null,
                DueDate = due,
                InvoiceReferenceMonth = new DateOnly(due.Year, due.Month, 1),
                IsProjectedDate = explicitSingleDueDate is null,
                AmountCents = purchase.TotalAmountCents
            });
            return result;
        }

        if (purchase.Modality == PurchaseModality.Installments)
        {
            var count = Math.Max(1, purchase.InstallmentCount);
            var amounts = DomainPrimitives.SplitInstallments(purchase.TotalAmountCents, count);
            var firstCycle = ResolveCycleForPurchaseDate(account, purchase.PurchaseDate);

            for (var i = 0; i < count; i++)
            {
                var refMonth = firstCycle.InvoiceReferenceMonth.AddMonths(i);
                var cycle = account.Kind == PaymentAccountKind.CreditCard
                    ? ComputeCycleForDueMonth(account, refMonth.Year, refMonth.Month)
                    : new BillingCycleInfo(
                        refMonth,
                        purchase.PurchaseDate.AddMonths(i),
                        explicitSingleDueDate.HasValue
                            ? DomainPrimitives.ResolveDayInMonth(
                                explicitSingleDueDate.Value.AddMonths(i).Year,
                                explicitSingleDueDate.Value.AddMonths(i).Month,
                                explicitSingleDueDate.Value.Day)
                            : ComputeCycleForDueMonth(account, refMonth.Year, refMonth.Month).DueDate);

                result.Add(new FinancialObligation
                {
                    PurchaseId = purchase.Id,
                    PaymentAccountId = account.Id,
                    StableKey = $"inst:{purchase.Id:N}:{i + 1}",
                    Description = $"{purchase.Description} ({i + 1}/{count})",
                    VendorName = purchase.VendorName,
                    InstallmentNumber = i + 1,
                    TotalInstallments = count,
                    CycleClosingDate = account.Kind == PaymentAccountKind.CreditCard ? cycle.ClosingDate : null,
                    DueDate = cycle.DueDate,
                    InvoiceReferenceMonth = cycle.InvoiceReferenceMonth,
                    IsProjectedDate = true,
                    AmountCents = amounts[i]
                });
            }
            return result;
        }

        // Recurring purchase
        var unit = purchase.RecurrenceUnit ?? RecurrenceUnit.Months;
        var interval = Math.Max(1, purchase.RecurrenceInterval ?? 1);
        var horizon = recurrenceHorizonEnd ?? purchase.PurchaseDate.AddMonths(12);
        var effectiveEnd = purchase.RecurrenceEndDate.HasValue && purchase.RecurrenceEndDate.Value < horizon
            ? purchase.RecurrenceEndDate.Value
            : horizon;

        var occDate = explicitSingleDueDate ?? purchase.PurchaseDate;
        var idx = 1;
        while (occDate <= effectiveEnd && idx <= 360)
        {
            var cycle = account.Kind == PaymentAccountKind.CreditCard
                ? ResolveCycleForPurchaseDate(account, occDate)
                : new BillingCycleInfo(new DateOnly(occDate.Year, occDate.Month, 1), occDate, occDate);

            result.Add(new FinancialObligation
            {
                PurchaseId = purchase.Id,
                PaymentAccountId = account.Id,
                StableKey = $"rec:{purchase.Id:N}:{idx}",
                Description = purchase.Description,
                VendorName = purchase.VendorName,
                InstallmentNumber = idx,
                TotalInstallments = 0,
                CycleClosingDate = account.Kind == PaymentAccountKind.CreditCard ? cycle.ClosingDate : null,
                DueDate = account.Kind == PaymentAccountKind.CreditCard ? cycle.DueDate : occDate,
                InvoiceReferenceMonth = cycle.InvoiceReferenceMonth,
                IsProjectedDate = true,
                AmountCents = purchase.TotalAmountCents
            });

            occDate = unit switch
            {
                RecurrenceUnit.Days => occDate.AddDays(interval),
                RecurrenceUnit.Months => occDate.AddMonths(interval),
                RecurrenceUnit.Years => occDate.AddYears(interval),
                _ => occDate.AddMonths(interval)
            };
            idx++;
        }

        return result;
    }
}
