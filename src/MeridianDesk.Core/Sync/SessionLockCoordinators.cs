using MeridianDesk.Core.Common;

namespace MeridianDesk.Core.Sync;

/// <summary>
/// Snapshot of the account and record locks required to mutate a domain entity safely.
/// </summary>
public sealed record MutationLockPlan<TSnapshot>(
    IReadOnlySet<Guid> AccountIds,
    IReadOnlyList<(TransferRecordKind Kind, Guid RecordId)> RecordKeys,
    TSnapshot Snapshot);

/// <summary>
/// Holds the shared account and record mutation coordinators for a single vault session
/// and enforces safe acquire/verify/release semantics in strict reverse order.
/// </summary>
public sealed class SessionLockCoordinators(
    AccountOperationCoordinator? accounts = null,
    RecordMutationCoordinator? records = null)
{
    public AccountOperationCoordinator Accounts { get; } = accounts ?? new AccountOperationCoordinator();
    public RecordMutationCoordinator Records { get; } = records ?? new RecordMutationCoordinator();

    /// <summary>
    /// Acquires account locks then record locks, verifies the snapshot has not drifted,
    /// and guarantees reverse-order release on any failure, cancellation, or retry.
    /// Ownership is transferred to the returned lease only upon successful return.
    /// </summary>
    public async Task<IAsyncDisposable> AcquireVerifiedAsync<TSnapshot>(
        Func<CancellationToken, Task<MutationLockPlan<TSnapshot>>> readPlanAsync,
        Func<MutationLockPlan<TSnapshot>, MutationLockPlan<TSnapshot>, bool> isConsistent,
        string changedErrorMessage,
        int maxAttempts = 4,
        CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            var expected = await readPlanAsync(cancellationToken);
            var accountLease = await Accounts.AcquireAsync(expected.AccountIds, cancellationToken);
            try
            {
                var recordLease = await Records.AcquireManyAsync(expected.RecordKeys, cancellationToken);
                try
                {
                    var verified = await readPlanAsync(cancellationToken);
                    if (isConsistent(expected, verified))
                    {
                        return new CompositeMutationLease(accountLease, recordLease);
                    }
                }
                catch
                {
                    await recordLease.DisposeAsync();
                    throw;
                }

                await recordLease.DisposeAsync();
            }
            catch
            {
                await accountLease.DisposeAsync();
                throw;
            }

            await accountLease.DisposeAsync();
        }

        throw new UserSafeException(changedErrorMessage);
    }

    private sealed class CompositeMutationLease(IAsyncDisposable accountLease, IAsyncDisposable recordLease) : IAsyncDisposable
    {
        private int _disposed;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                await recordLease.DisposeAsync();
                await accountLease.DisposeAsync();
            }
        }
    }
}
