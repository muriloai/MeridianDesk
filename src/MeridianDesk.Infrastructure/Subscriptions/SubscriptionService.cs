using MeridianDesk.Core.Common;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Subscriptions;
using MeridianDesk.Core.Sync;
using MeridianDesk.Infrastructure.Contexts;
using MeridianDesk.Infrastructure.Google;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.Subscriptions;

public sealed class SubscriptionService(
    IVaultSession vaultSession,
    TimeProvider timeProvider,
    IContextService? contexts = null,
    GoogleAccountOperationCoordinator? operationCoordinator = null,
    RecordMutationCoordinator? mutationCoordinator = null)
{
    private readonly GoogleAccountOperationCoordinator _operationCoordinator = operationCoordinator ?? new GoogleAccountOperationCoordinator();
    private readonly RecordMutationCoordinator _mutationCoordinator = mutationCoordinator ?? new RecordMutationCoordinator();
    private OwnerContext Scope => contexts?.CurrentContext ?? OwnerContext.Local;

    private async Task<IAsyncDisposable> AcquireSubscriptionMutationAsync(Guid subscriptionId, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            Guid? expectedOwner;
            using (var lookup = vaultSession.CreateDbContext())
                expectedOwner = await lookup.Subscriptions.InContext(Scope).AsNoTracking()
                    .Where(item => item.Id == subscriptionId).Select(item => (Guid?)item.OwnerAccountId)
                    .FirstOrDefaultAsync(cancellationToken);
            var accounts = await _operationCoordinator.AcquireAsync(expectedOwner is Guid owner ? [owner] : [], cancellationToken);
            try
            {
                var record = await _mutationCoordinator.AcquireAsync(TransferRecordKind.Subscription, subscriptionId, cancellationToken);
                using var verify = vaultSession.CreateDbContext();
                var currentOwner = await verify.Subscriptions.InContext(Scope).AsNoTracking()
                    .Where(item => item.Id == subscriptionId).Select(item => (Guid?)item.OwnerAccountId)
                    .FirstOrDefaultAsync(cancellationToken);
                if (expectedOwner == currentOwner) return new MutationLease(accounts, record);
                await record.DisposeAsync();
            }
            catch
            {
                await accounts.DisposeAsync();
                throw;
            }
            await accounts.DisposeAsync();
        }
        throw new InvalidOperationException("O dono da assinatura mudou durante a operação. Reabra o registro e tente novamente.");
    }

    private sealed class MutationLease(IAsyncDisposable accounts, IAsyncDisposable record) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await record.DisposeAsync();
            await accounts.DisposeAsync();
        }
    }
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
        OwnerSelection? ownerSelection = null,
        string? reminderOffsetsDaysJson = null,
        CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow();
        var today = DateOnly.FromDateTime(timeProvider.GetLocalNow().DateTime);
        var ownerId = contexts is null ? null : await contexts.GetCreationOwnerAsync(ownerSelection, cancellationToken);

        var item = new SubscriptionItem
        {
            OwnerAccountId = ownerId,
            ServiceName = serviceName.Trim(),
            PaidBy = string.IsNullOrWhiteSpace(paidBy) ? (isPaidBySelf ? "Eu" : "Terceiro") : paidBy.Trim(),
            IsPaidBySelf = isPaidBySelf,
            InformativeAmountCents = informativeAmountCents,
            NextRenewalDate = nextRenewalDate,
            PeriodUnit = periodUnit,
            PeriodInterval = Math.Max(1, periodInterval),
            LeadDays = Math.Max(0, leadDays),
            ReminderOffsetsDaysJson = string.IsNullOrWhiteSpace(reminderOffsetsDaysJson) ? "[30,7,0]" : reminderOffsetsDaysJson,
            UpdatedAtUtc = now
        };

        if (!string.IsNullOrWhiteSpace(initialNote))
        {
            item.History.Add(new SubscriptionNote
            {
                OwnerAccountId = ownerId,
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

    public async Task AddHistoryNoteAsync(Guid subscriptionId, string content, CancellationToken cancellationToken = default)
    {
        await using var mutation = await AcquireSubscriptionMutationAsync(subscriptionId, cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var sub = await db.Subscriptions.InContext(Scope).Include(s => s.History).FirstOrDefaultAsync(s => s.Id == subscriptionId, cancellationToken);
        if (sub is null) return;

        sub.History.Add(new SubscriptionNote
        {
            OwnerAccountId = sub.OwnerAccountId,
            EntryDate = DateOnly.FromDateTime(timeProvider.GetLocalNow().DateTime),
            Content = content.Trim(),
            CreatedAtUtc = timeProvider.GetUtcNow()
        });
        sub.UpdatedAtUtc = timeProvider.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<Result> DeleteSubscriptionAsync(Guid subscriptionId, CancellationToken cancellationToken = default)
    {
        await using var mutation = await AcquireSubscriptionMutationAsync(subscriptionId, cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var sub = await db.Subscriptions.InContext(Scope).FirstOrDefaultAsync(s => s.Id == subscriptionId, cancellationToken);
        if (sub is null)
        {
            return Result.Fail("Assinatura não encontrada.");
        }

        var relatedAlerts = await db.AlertItems.InContext(Scope)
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
