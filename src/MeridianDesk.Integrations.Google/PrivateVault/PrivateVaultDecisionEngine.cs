using System.Security.Cryptography;
using System.Text;

namespace MeridianDesk.Integrations.Google;

/// <summary>
/// Pure in-memory conflict detection, 3-way map merging, and snapshot retention planner
/// for the encrypted private vault archive.
/// </summary>
public static class PrivateVaultDecisionEngine
{
    public sealed record CommitRetentionInput(
        string CommitId,
        DateTimeOffset CreatedAtUtc,
        IReadOnlyList<string>? CompactedCommitIds);

    public sealed record RetentionPlan(
        IReadOnlyList<string> NewlyExpiredCommitIds,
        IReadOnlySet<string> CommitIdsToDelete,
        string[] AllCompactedCommitIds,
        string? DeterministicOperationId);

    public static List<string> FindConflicts(
        IReadOnlyDictionary<string, string> baseline,
        IReadOnlyDictionary<string, string> local,
        IReadOnlyDictionary<string, string> remote)
    {
        var conflicts = new List<string>();
        foreach (var key in baseline.Keys.Concat(local.Keys).Concat(remote.Keys).Distinct(StringComparer.Ordinal))
        {
            baseline.TryGetValue(key, out var oldValue);
            local.TryGetValue(key, out var localValue);
            remote.TryGetValue(key, out var remoteValue);
            var localChanged = !string.Equals(oldValue, localValue, StringComparison.Ordinal);
            var remoteChanged = !string.Equals(oldValue, remoteValue, StringComparison.Ordinal);
            if (localChanged && remoteChanged && !string.Equals(localValue, remoteValue, StringComparison.Ordinal))
            {
                conflicts.Add(key);
            }
        }
        return conflicts;
    }

    public static Dictionary<string, string> MergeMaps(
        IReadOnlyDictionary<string, string> baseline,
        IReadOnlyDictionary<string, string> local,
        IReadOnlyDictionary<string, string> remote)
    {
        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in baseline.Keys.Concat(local.Keys).Concat(remote.Keys).Distinct(StringComparer.Ordinal))
        {
            baseline.TryGetValue(key, out var oldValue);
            local.TryGetValue(key, out var localValue);
            remote.TryGetValue(key, out var remoteValue);
            var localChanged = !string.Equals(oldValue, localValue, StringComparison.Ordinal);
            var value = localChanged ? localValue : remoteValue;
            if (value is not null)
            {
                merged[key] = value;
            }
        }
        return merged;
    }

    public static Dictionary<string, string> BuildResolvedBaseline(
        IReadOnlyDictionary<string, string> previous,
        IReadOnlyDictionary<string, string> remote,
        IReadOnlyCollection<string> unresolvedConflicts)
    {
        var baseline = remote.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        foreach (var key in unresolvedConflicts)
        {
            baseline.Remove(key);
            if (previous.TryGetValue(key, out var previousValue))
            {
                baseline[key] = previousValue;
            }
        }
        return baseline;
    }

    public static RetentionPlan PlanRetention(
        IReadOnlyList<CommitRetentionInput> commits,
        DateTimeOffset nowUtc,
        TimeSpan retentionWindow)
    {
        var priorCompacted = commits
            .SelectMany(item => item.CompactedCommitIds ?? [])
            .ToHashSet(StringComparer.Ordinal);

        var cutoff = nowUtc - retentionWindow;
        var newlyExpired = commits
            .Where(item => item.CreatedAtUtc < cutoff &&
                           !priorCompacted.Contains(item.CommitId) &&
                           !GoogleRemoteManifestCodec.IsProtectedCloudFile(item.CommitId))
            .Select(item => item.CommitId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var idsToDelete = priorCompacted.Concat(newlyExpired).ToHashSet(StringComparer.Ordinal);
        var allCompacted = priorCompacted.Concat(newlyExpired)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();

        string? opId = null;
        if (newlyExpired.Length > 0)
        {
            var compactedHash = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(",", newlyExpired.Order(StringComparer.Ordinal)))))
                .ToLowerInvariant();
            opId = "compaction:" + nowUtc.ToString("yyyyMMdd") + ":" + compactedHash;
        }

        return new RetentionPlan(newlyExpired, idsToDelete, allCompacted, opId);
    }
}
