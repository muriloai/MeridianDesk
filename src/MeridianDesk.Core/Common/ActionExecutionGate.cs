using System.Collections.Concurrent;

namespace MeridianDesk.Core.Common;

/// <summary>
/// Thread-safe single-flight and idempotency gate preventing rapid double-clicks or
/// overlapping UI triggers from dispatching duplicate mutations or requests.
/// </summary>
public sealed class ActionExecutionGate
{
    private readonly ConcurrentDictionary<string, byte> _inFlight = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, CompletedReceipt> _recentReceipts = new(StringComparer.Ordinal);

    private sealed record CompletedReceipt(string Fingerprint, DateTimeOffset ExpiresAtUtc);

    public bool IsRunning(string actionKey) => _inFlight.ContainsKey(actionKey);

    public bool TryEnter(string actionKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actionKey);
        return _inFlight.TryAdd(actionKey, 0);
    }

    public void Exit(string actionKey) => _inFlight.TryRemove(actionKey, out _);

    public async Task<bool> TryRunAsync(string actionKey, Func<Task> action)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actionKey);
        ArgumentNullException.ThrowIfNull(action);

        if (!_inFlight.TryAdd(actionKey, 0))
            return false;

        try
        {
            await action();
            return true;
        }
        finally
        {
            _inFlight.TryRemove(actionKey, out _);
        }
    }

    public async Task<T> TryRunAsync<T>(string actionKey, Func<Task<T>> action, T skippedResult)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actionKey);
        ArgumentNullException.ThrowIfNull(action);

        if (!_inFlight.TryAdd(actionKey, 0))
            return skippedResult;

        try
        {
            return await action();
        }
        finally
        {
            _inFlight.TryRemove(actionKey, out _);
        }
    }

    public async Task<bool> TryRunIdempotentAsync(
        string actionKey,
        string payloadFingerprint,
        Func<Task<bool>> action,
        TimeProvider? timeProvider = null,
        TimeSpan? idempotencyWindow = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(actionKey);
        ArgumentNullException.ThrowIfNull(action);

        if (!_inFlight.TryAdd(actionKey, 0))
            return false;

        var clock = timeProvider ?? TimeProvider.System;
        var window = idempotencyWindow ?? TimeSpan.FromMilliseconds(1500);
        try
        {
            var now = clock.GetUtcNow();
            if (_recentReceipts.TryGetValue(actionKey, out var receipt) &&
                receipt.ExpiresAtUtc > now &&
                string.Equals(receipt.Fingerprint, payloadFingerprint, StringComparison.Ordinal))
            {
                return false;
            }

            var committed = await action();
            if (committed)
            {
                _recentReceipts[actionKey] = new CompletedReceipt(payloadFingerprint, clock.GetUtcNow().Add(window));
            }
            return committed;
        }
        finally
        {
            _inFlight.TryRemove(actionKey, out _);
        }
    }
}
