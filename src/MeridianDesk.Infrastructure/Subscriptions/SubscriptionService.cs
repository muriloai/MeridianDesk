using MeridianDesk.Core.Common;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Subscriptions;
using MeridianDesk.Infrastructure.Finance;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.Subscriptions;

public sealed class SubscriptionService(IVaultSession vaultSession, FinanceService financeService, TimeProvider timeProvider)
{
    public async Task<SubscriptionItem> CreateSubscriptionAsync(
        string serviceName,
        string paidBy,
        bool isPaidBySelf,
        long informativeAmountCents,
        DateOnly nextRenewalDate,
        RecurrenceUnit periodUnit,
        int periodInterval,
        int leadDays = 7,
        string? initialNote = null,
        CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow();
        var today = DateOnly.FromDateTime(timeProvider.GetLocalNow().DateTime);

        var item = new SubscriptionItem
        {
            ServiceName = serviceName.Trim(),
            PaidBy = string.IsNullOrWhiteSpace(paidBy) ? (isPaidBySelf ? "Eu" : "Terceiro") : paidBy.Trim(),
            IsPaidBySelf = isPaidBySelf,
            InformativeAmountCents = informativeAmountCents,
            NextRenewalDate = nextRenewalDate,
            PeriodUnit = periodUnit,
            PeriodInterval = Math.Max(1, periodInterval),
            LeadDays = Math.Max(0, leadDays),
            UpdatedAtUtc = now
        };

        if (!string.IsNullOrWhiteSpace(initialNote))
        {
            item.History.Add(new SubscriptionNote
            {
                EntryDate = today,
                Content = initialNote.Trim(),
                CreatedAtUtc = now
            });
        }

        using var db = vaultSession.CreateDbContext();
        db.Subscriptions.Add(item);
        await db.SaveChangesAsync(cancellationToken);
        return item;
    }

    public async Task<Result> LinkOrCreateFinanceRecurrenceAsync(
        Guid subscriptionId,
        Guid paymentAccountId,
        Guid? existingPurchaseId = null,
        CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        var sub = await db.Subscriptions.FirstOrDefaultAsync(s => s.Id == subscriptionId, cancellationToken);
        if (sub is null) return Result.Fail("Assinatura não encontrada.");
        if (!sub.IsPaidBySelf)
        {
            return Result.Fail("Assinaturas pagas por terceiros geram apenas lembrete e não entram na sua projeção financeira.");
        }

        if (existingPurchaseId.HasValue)
        {
            sub.LinkedPurchaseId = existingPurchaseId.Value;
        }
        else
        {
            var purchase = await financeService.CreatePurchaseAsync(
                sub.ServiceName,
                sub.InformativeAmountCents,
                sub.NextRenewalDate,
                sub.ServiceName,
                paymentAccountId,
                PurchaseModality.Recurring,
                recurrenceUnit: sub.PeriodUnit,
                recurrenceInterval: sub.PeriodInterval,
                cancellationToken: cancellationToken);
            sub.LinkedPurchaseId = purchase.Id;
        }

        sub.History.Add(new SubscriptionNote
        {
            EntryDate = DateOnly.FromDateTime(timeProvider.GetLocalNow().DateTime),
            Content = "Vinculada a recorrencia financeira.",
            CreatedAtUtc = timeProvider.GetUtcNow()
        });
        sub.UpdatedAtUtc = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        return Result.Ok();
    }

    public async Task AddHistoryNoteAsync(Guid subscriptionId, string content, CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        var sub = await db.Subscriptions.Include(s => s.History).FirstOrDefaultAsync(s => s.Id == subscriptionId, cancellationToken);
        if (sub is null) return;

        sub.History.Add(new SubscriptionNote
        {
            EntryDate = DateOnly.FromDateTime(timeProvider.GetLocalNow().DateTime),
            Content = content.Trim(),
            CreatedAtUtc = timeProvider.GetUtcNow()
        });
        sub.UpdatedAtUtc = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<Result> DeleteSubscriptionAsync(Guid subscriptionId, CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        var sub = await db.Subscriptions.FirstOrDefaultAsync(s => s.Id == subscriptionId, cancellationToken);
        if (sub is null)
        {
            return Result.Fail("Assinatura não encontrada.");
        }

        var relatedAlerts = await db.AlertItems
            .Where(a => a.SourceKind == Core.Alerts.AlertSourceKind.Subscription && a.SourceEntityId == subscriptionId)
            .ToListAsync(cancellationToken);
        if (relatedAlerts.Count > 0)
        {
            db.AlertItems.RemoveRange(relatedAlerts);
        }

        db.Subscriptions.Remove(sub);
        await db.SaveChangesAsync(cancellationToken);
        return Result.Ok();
    }
}
