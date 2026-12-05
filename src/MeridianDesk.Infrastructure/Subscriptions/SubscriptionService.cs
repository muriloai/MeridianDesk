using MeridianDesk.Core.Common;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Subscriptions;
using MeridianDesk.Core.Sync;
using MeridianDesk.Infrastructure.Contexts;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.Subscriptions;

public sealed class SubscriptionService(
    IVaultSession vaultSession,
    TimeProvider timeProvider,
    IContextService? contexts = null,
    AccountOperationCoordinator? operationCoordinator = null,
    RecordMutationCoordinator? mutationCoordinator = null)
{
    private readonly AccountOperationCoordinator _operationCoordinator = operationCoordinator ?? new AccountOperationCoordinator();
    private readonly RecordMutationCoordinator _mutationCoordinator = mutationCoordinator ?? new RecordMutationCoordinator();
    private OwnerContext Scope => contexts?.CurrentContext ?? OwnerContext.Local;

    private async Task<IAsyncDisposable> AcquireSubscriptionMutationAsync(Guid subscriptionId, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            HashSet<Guid> expectedAccounts;
            using (var lookup = vaultSession.CreateDbContext())
            {
                var expectedOwner = await lookup.Subscriptions.InContext(Scope).AsNoTracking()
                    .Where(item => item.Id == subscriptionId).Select(item => (Guid?)item.OwnerAccountId)
                    .FirstOrDefaultAsync(cancellationToken);
                var transferAccounts = await lookup.RecordTransferOperations.AsNoTracking()
                    .Where(op => op.RecordKind == TransferRecordKind.Subscription && op.RecordId == subscriptionId &&
                                 op.State != TransferOperationState.Completed && op.State != TransferOperationState.Cancelled)
                    .Select(op => new { op.SourceAccountId, op.DestinationAccountId })
                    .ToListAsync(cancellationToken);
                expectedAccounts = transferAccounts.SelectMany(op => new[] { op.SourceAccountId, op.DestinationAccountId })
                    .Where(id => id.HasValue).Select(id => id!.Value).ToHashSet();
                if (expectedOwner is Guid owner)
                    expectedAccounts.Add(owner);
            }
            var accounts = await _operationCoordinator.AcquireAsync(expectedAccounts, cancellationToken);
            try
            {
                var record = await _mutationCoordinator.AcquireAsync(TransferRecordKind.Subscription, subscriptionId, cancellationToken);
                using var verify = vaultSession.CreateDbContext();
                var currentOwner = await verify.Subscriptions.InContext(Scope).AsNoTracking()
                    .Where(item => item.Id == subscriptionId).Select(item => (Guid?)item.OwnerAccountId)
                    .FirstOrDefaultAsync(cancellationToken);
                var currentTransferAccounts = await verify.RecordTransferOperations.AsNoTracking()
                    .Where(op => op.RecordKind == TransferRecordKind.Subscription && op.RecordId == subscriptionId &&
                                 op.State != TransferOperationState.Completed && op.State != TransferOperationState.Cancelled)
                    .Select(op => new { op.SourceAccountId, op.DestinationAccountId })
                    .ToListAsync(cancellationToken);
                var currentAccounts = currentTransferAccounts.SelectMany(op => new[] { op.SourceAccountId, op.DestinationAccountId })
                    .Where(id => id.HasValue).Select(id => id!.Value).ToHashSet();
                if (currentOwner is Guid currentId)
                    currentAccounts.Add(currentId);
                if (currentAccounts.IsSubsetOf(expectedAccounts))
                    return new MutationLease(accounts, record);
                await record.DisposeAsync();
            }
            catch
            {
                await accounts.DisposeAsync();
                throw;
            }
            await accounts.DisposeAsync();
        }
        throw new MeridianDesk.Core.Common.UserSafeException(MeridianDesk.Core.Resources.Strings.Sub_OwnerChanged);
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
            PaidBy = string.IsNullOrWhiteSpace(paidBy) ? (isPaidBySelf ? Strings.Core_Self : Strings.Core_ThirdParty) : paidBy.Trim(),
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
        if (sub is null)
            return;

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
            return Result.Fail(MeridianDesk.Core.Resources.Strings.Sub_NotFound);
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
