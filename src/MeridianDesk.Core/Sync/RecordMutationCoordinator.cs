using System.Collections.Concurrent;

namespace MeridianDesk.Core.Sync;

/// <summary>
/// Serializes local mutations for the same domain record against in-flight sync and transfers.
/// </summary>
public sealed class RecordMutationCoordinator
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    public Task<IAsyncDisposable> AcquireAsync(TransferRecordKind kind, Guid recordId, CancellationToken cancellationToken = default) =>
        AcquireManyAsync([(kind, recordId)], cancellationToken);

    public async Task<IAsyncDisposable> AcquireManyAsync(
        IEnumerable<(TransferRecordKind Kind, Guid RecordId)> keys,
        CancellationToken cancellationToken = default)
    {
        var ordered = keys
            .Select(key => $"{(int)key.Kind}:{key.RecordId:N}")
            .Distinct(StringComparer.Ordinal)
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToArray();
        var acquired = new List<SemaphoreSlim>(ordered.Length);
        try
        {
            foreach (var key in ordered)
            {
                var gate = _gates.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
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
