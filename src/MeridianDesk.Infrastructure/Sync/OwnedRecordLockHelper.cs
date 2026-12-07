using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Sync;
using MeridianDesk.Infrastructure.Contexts;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.Sync;

internal static class OwnedRecordLockHelper
{
    public static Task<IAsyncDisposable> AcquirePersonMutationAsync(
        SessionLockCoordinators locks,
        IVaultSession vaultSession,
        OwnerContext scope,
        Guid personId,
        string changedErrorMessage,
        CancellationToken cancellationToken) =>
        locks.AcquireVerifiedAsync(
            async ct =>
            {
                using var db = vaultSession.CreateDbContext();
                var owner = await db.People.InContext(scope).AsNoTracking()
                    .Where(p => p.Id == personId).Select(p => (Guid?)p.OwnerAccountId).FirstOrDefaultAsync(ct);
                var transferAccounts = await db.RecordTransferOperations.AsNoTracking()
                    .Where(op => op.RecordKind == TransferRecordKind.Contact && op.RecordId == personId &&
                                 op.State != TransferOperationState.Completed && op.State != TransferOperationState.Cancelled)
                    .Select(op => new { op.SourceAccountId, op.DestinationAccountId })
                    .ToListAsync(ct);
                var accounts = transferAccounts.SelectMany(op => new[] { op.SourceAccountId, op.DestinationAccountId })
                    .Where(id => id.HasValue).Select(id => id!.Value).ToHashSet();
                if (owner is Guid ownerId)
                    accounts.Add(ownerId);
                return new MutationLockPlan<bool>(accounts, [(TransferRecordKind.Contact, personId)], true);
            },
            (expected, current) => current.AccountIds.IsSubsetOf(expected.AccountIds),
            changedErrorMessage,
            cancellationToken: cancellationToken);
}
