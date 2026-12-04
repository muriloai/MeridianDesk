using System.Collections.Concurrent;
using MeridianDesk.Core.Sync;

namespace MeridianDesk.Infrastructure.Google;

/// <summary>Serializes local writes and ownership changes for one record inside the running app.</summary>
public sealed class RecordMutationCoordinator
{
    private static readonly ConcurrentDictionary<(TransferRecordKind Kind, Guid Id), SemaphoreSlim> Gates = new();

    public async Task<IAsyncDisposable> AcquireAsync(TransferRecordKind kind, Guid recordId, CancellationToken cancellationToken = default)
    {
        var gate = Gates.GetOrAdd((kind, recordId), static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        return new Lease(gate);
    }

    public async Task<IAsyncDisposable> AcquireManyAsync(
        IEnumerable<(TransferRecordKind Kind, Guid RecordId)> records,
        CancellationToken cancellationToken = default)
    {
        var leases = new List<IAsyncDisposable>();
        try
        {
            foreach (var (kind, recordId) in records.Distinct().OrderBy(item => item.Kind).ThenBy(item => item.RecordId))
                leases.Add(await AcquireAsync(kind, recordId, cancellationToken));
            return new CompositeLease(leases);
        }
        catch
        {
            for (var index = leases.Count - 1; index >= 0; index--)
                await leases[index].DisposeAsync();
            throw;
        }
    }

    private sealed class Lease(SemaphoreSlim gate) : IAsyncDisposable
    {
        private int _disposed;
        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) gate.Release();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class CompositeLease(IReadOnlyList<IAsyncDisposable> leases) : IAsyncDisposable
    {
        private int _disposed;
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            for (var index = leases.Count - 1; index >= 0; index--)
                await leases[index].DisposeAsync();
        }
    }
}
