using System.Collections.Concurrent;

namespace MeridianDesk.Core.Sync;

/// <summary>
/// Serializes sync, transfer and local account removal by stable local account IDs.
/// </summary>
public sealed class AccountOperationCoordinator
{
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> AccountGates = new();

    public async Task<IAsyncDisposable> AcquireAsync(IEnumerable<Guid> accountIds, CancellationToken cancellationToken = default)
    {
        var orderedIds = accountIds.Distinct().OrderBy(id => id).ToArray();
        var acquired = new List<SemaphoreSlim>(orderedIds.Length);
        try
        {
            foreach (var id in orderedIds)
            {
                var gate = AccountGates.GetOrAdd(id, static _ => new SemaphoreSlim(1, 1));
                await gate.WaitAsync(cancellationToken);
                acquired.Add(gate);
            }
            return new Lease(acquired);
        }
        catch
        {
            for (var index = acquired.Count - 1; index >= 0; index--)
                acquired[index].Release();
            throw;
        }
    }

    private sealed class Lease(IReadOnlyList<SemaphoreSlim> acquired) : IAsyncDisposable
    {
        private int _disposed;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                for (var index = acquired.Count - 1; index >= 0; index--)
                    acquired[index].Release();
            }
            return ValueTask.CompletedTask;
        }
    }
}
