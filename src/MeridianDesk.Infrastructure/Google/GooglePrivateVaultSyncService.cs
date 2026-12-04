using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Focus;
using MeridianDesk.Core.Notes;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Subscriptions;
using MeridianDesk.Core.Sync;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.Google;

public sealed record GooglePrivateVaultSyncResult(int ImportedOrMerged, int PendingUpload, IReadOnlyList<string> Conflicts, string? Notice)
{
    public bool HasConflicts => Conflicts.Count > 0;
}

/// <summary>
/// Synchronizes Meridian-only records as one encrypted, account-owned archive in Drive appDataFolder.
/// Native Contacts, Calendar and Tasks are deliberately excluded.
/// </summary>
public sealed class GooglePrivateVaultSyncService(
    IGooglePrivateVaultDrivePort drivePort,
    IVaultSession vaultSession,
    TimeProvider timeProvider)
{
    private const string DataFileName = "meridian-private-vault-v1.bin";
    private const string KeyFileName = "meridian-private-vault-key-v1.json";
    private const string KeyPurpose = "meridian-desk:google-private-vault-account-key:v1";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<GooglePrivateVaultSyncResult> SyncAsync(
        MeridianDeskDbContext db,
        ConnectedAccount account,
        string accessToken,
        bool allowUpload,
        CancellationToken cancellationToken = default)
    {
        if (!account.EnableMeridianDataBackup)
        {
            return new GooglePrivateVaultSyncResult(0, 0, [], "Cópia privada Meridian desativada nesta conta.");
        }
        if (!account.GrantedScopes.Contains("drive.appdata", StringComparison.OrdinalIgnoreCase))
        {
            return new GooglePrivateVaultSyncResult(0, 0, [], "A conta ainda não autorizou o acesso à área privada do Meridian. Reconecte-a para habilitar a cópia.");
        }

        var state = await db.PrivateVaultSyncStates.FirstOrDefaultAsync(s => s.ConnectedAccountId == account.Id, cancellationToken);
        if (state is null)
        {
            state = new PrivateVaultSyncState { ConnectedAccountId = account.Id };
            db.PrivateVaultSyncStates.Add(state);
        }

        var keyFile = await drivePort.FindAsync(accessToken, KeyFileName, cancellationToken);
        var dataFile = await drivePort.FindAsync(accessToken, DataFileName, cancellationToken);
        if (dataFile is null && !string.IsNullOrWhiteSpace(state.LastKnownSnapshotJson))
        {
            var previous = DeserializeRecordMap(state.LastKnownSnapshotJson);
            var missingArchiveKeys = previous.Keys.ToList();
            if (missingArchiveKeys.Count > 0)
            {
                state.RemoteConflictSnapshotJson = JsonSerializer.Serialize(new Dictionary<string, string>(), JsonOptions);
                state.ConflictSummary = "A cópia privada anterior não foi encontrada no Google. Os registros locais foram preservados para revisão.";
                state.LastError = state.ConflictSummary;
                await db.SaveChangesAsync(cancellationToken);
                return new GooglePrivateVaultSyncResult(0, 0, missingArchiveKeys, state.ConflictSummary);
            }
        }
        var key = TryUnprotectLocalKey(state.EncryptedAccountKey);
        try
        {
        if (key is null && keyFile is not null)
        {
            key = GooglePrivateVaultCipher.DeserializeRecoveryMaterial(account.ExternalAccountId,
                await drivePort.DownloadAsync(accessToken, keyFile.Id, cancellationToken));
            state.EncryptedAccountKey = vaultSession.ProtectSecret(Convert.ToBase64String(key), KeyPurpose);
        }

        if (key is null && dataFile is not null)
        {
            throw new CryptographicException("O arquivo privado existe, mas sua chave de recuperação não foi encontrada. Os dados locais foram preservados.");
        }
        if (key is null)
        {
            if (!allowUpload)
            {
                return new GooglePrivateVaultSyncResult(0, 0, [], "Ainda não há cópia privada na nuvem; o envio será feito na etapa de saída autorizada.");
            }
            key = GooglePrivateVaultCipher.CreateAccountKey();
            state.EncryptedAccountKey = vaultSession.ProtectSecret(Convert.ToBase64String(key), KeyPurpose);
            var recoveryJson = Encoding.UTF8.GetBytes(GooglePrivateVaultCipher.SerializeRecoveryMaterial(account.ExternalAccountId, key));
            try { keyFile = await drivePort.UploadAsync(accessToken, KeyFileName, keyFile?.Id, recoveryJson, cancellationToken); }
            finally { CryptographicOperations.ZeroMemory(recoveryJson); }
            state.KeyFileId = keyFile.Id;
        }
        else if (keyFile is null)
        {
            // Repair a missing recovery copy from the locally protected account key.
            if (allowUpload)
            {
                var recoveryJson = Encoding.UTF8.GetBytes(GooglePrivateVaultCipher.SerializeRecoveryMaterial(account.ExternalAccountId, key));
                try { keyFile = await drivePort.UploadAsync(accessToken, KeyFileName, null, recoveryJson, cancellationToken); }
                finally { CryptographicOperations.ZeroMemory(recoveryJson); }
                state.KeyFileId = keyFile.Id;
            }
        }
        else
        {
            state.KeyFileId = keyFile.Id;
        }

        Dictionary<string, string> remoteRecords = new(StringComparer.Ordinal);
        if (dataFile is not null)
        {
            var encrypted = await drivePort.DownloadAsync(accessToken, dataFile.Id, cancellationToken);
            var plaintext = GooglePrivateVaultCipher.Decrypt(account.ExternalAccountId, key, encrypted);
            try
            {
                var package = JsonSerializer.Deserialize<PrivateVaultPackage>(plaintext, JsonOptions)
                    ?? throw new InvalidDataException("O arquivo privado do Meridian não tem conteúdo reconhecível.");
                if (package.Version != 1 || !string.Equals(package.GoogleAccountId, account.ExternalAccountId, StringComparison.Ordinal))
                    throw new InvalidDataException("O arquivo privado do Meridian pertence a outra conta ou versão.");
                remoteRecords = package.Records;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }

        var localRecords = await BuildLocalRecordsAsync(db, account.Id, cancellationToken);
        var baseline = DeserializeRecordMap(state.LastKnownSnapshotJson);
        var conflicts = FindConflicts(baseline, localRecords, remoteRecords);
        if (conflicts.Count > 0)
        {
            state.RemoteFileId = dataFile?.Id;
            state.KeyFileId = keyFile?.Id;
            state.RemoteRevision = dataFile?.Revision;
            state.RemoteConflictSnapshotJson = JsonSerializer.Serialize(remoteRecords, JsonOptions);
            state.ConflictSummary = $"Há {conflicts.Count} registro(s) alterado(s) localmente e na cópia Google.";
            state.LastError = state.ConflictSummary;
            await db.SaveChangesAsync(cancellationToken);
            return new GooglePrivateVaultSyncResult(0, 0, conflicts, state.ConflictSummary);
        }

        var merged = MergeMaps(baseline, localRecords, remoteRecords);
        await using var applyTransaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var importedOrMerged = await ApplyRecordsAsync(db, account.Id, merged, cancellationToken);
        var pendingUpload = CountDifferences(merged, remoteRecords);
        state.RemoteFileId = dataFile?.Id;
        state.KeyFileId = keyFile?.Id;
        state.RemoteRevision = dataFile?.Revision;
        state.RemoteConflictSnapshotJson = null;
        state.ConflictSummary = null;
        state.LastError = null;
        state.LastDownloadedAtUtc = timeProvider.GetUtcNow();

        if (pendingUpload > 0 && allowUpload)
        {
            await db.SaveChangesAsync(cancellationToken);
            await applyTransaction.CommitAsync(cancellationToken);
            var packageJson = JsonSerializer.SerializeToUtf8Bytes(
                new PrivateVaultPackage(1, account.ExternalAccountId, merged), JsonOptions);
            var encrypted = GooglePrivateVaultCipher.Encrypt(account.ExternalAccountId, key, packageJson);
            GoogleAppDataFile uploaded;
            try { uploaded = await drivePort.UploadAsync(accessToken, DataFileName, dataFile?.Id, encrypted, cancellationToken); }
            finally
            {
                CryptographicOperations.ZeroMemory(packageJson);
                CryptographicOperations.ZeroMemory(encrypted);
            }
            state.RemoteFileId = uploaded.Id;
            state.RemoteRevision = uploaded.Revision;
            state.LastUploadedAtUtc = uploaded.ModifiedAtUtc ?? timeProvider.GetUtcNow();
            state.LastKnownSnapshotJson = JsonSerializer.Serialize(merged, JsonOptions);
            state.LastError = null;
            MarkFocusSegmentsSynced(db, account.Id);
            pendingUpload = 0;
            await db.SaveChangesAsync(cancellationToken);
        }
        else
        {
            if (pendingUpload == 0)
            {
                state.LastKnownSnapshotJson = JsonSerializer.Serialize(merged, JsonOptions);
                if (dataFile is not null)
                {
                    state.LastDownloadedAtUtc = dataFile.ModifiedAtUtc ?? timeProvider.GetUtcNow();
                }
                MarkFocusSegmentsSynced(db, account.Id);
            }
            await db.SaveChangesAsync(cancellationToken);
            await applyTransaction.CommitAsync(cancellationToken);
        }
        return new GooglePrivateVaultSyncResult(importedOrMerged, pendingUpload, [], null);
        }
        finally
        {
            if (key is not null) CryptographicOperations.ZeroMemory(key);
        }
    }

    public async Task<IReadOnlyList<string>> GetLocalPendingKeysAsync(
        MeridianDeskDbContext db,
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        var current = await BuildLocalRecordsAsync(db, accountId, cancellationToken);
        var state = await db.PrivateVaultSyncStates.AsNoTracking().FirstOrDefaultAsync(s => s.ConnectedAccountId == accountId, cancellationToken);
        return CountDifferences(current, DeserializeRecordMap(state?.LastKnownSnapshotJson), listKeys: true);
    }

    public async Task<int> ResolveConflictsUseGoogleAsync(
        MeridianDeskDbContext db,
        Guid accountId,
        IReadOnlyCollection<string> recordKeys,
        CancellationToken cancellationToken = default)
    {
        var state = await db.PrivateVaultSyncStates.FirstOrDefaultAsync(s => s.ConnectedAccountId == accountId, cancellationToken)
            ?? throw new InvalidOperationException("Não há estado de cópia privada para esta conta.");
        var remote = DeserializeRecordMap(state.RemoteConflictSnapshotJson);
        var local = await BuildLocalRecordsAsync(db, accountId, cancellationToken);
        var baseline = DeserializeRecordMap(state.LastKnownSnapshotJson);
        var initialConflicts = FindConflicts(baseline, local, remote);
        var merged = MergeMaps(baseline, local, remote);
        foreach (var recordKey in recordKeys)
        {
            merged.Remove(recordKey);
            if (remote.TryGetValue(recordKey, out var remoteJson)) merged[recordKey] = remoteJson;
        }
        var applied = await ApplyRecordsAsync(db, accountId, merged, cancellationToken);
        var unresolved = initialConflicts.Where(key => !recordKeys.Contains(key, StringComparer.Ordinal)).ToList();
        state.LastKnownSnapshotJson = JsonSerializer.Serialize(BuildResolvedBaseline(baseline, remote, unresolved), JsonOptions);
        state.RemoteConflictSnapshotJson = unresolved.Count == 0 ? null : JsonSerializer.Serialize(remote, JsonOptions);
        state.ConflictSummary = unresolved.Count == 0 ? null : $"Há {unresolved.Count} conflito(s) restantes no cofre Meridian privado.";
        state.LastError = state.ConflictSummary;
        await db.SaveChangesAsync(cancellationToken);
        return applied;
    }

    public async Task ResolveConflictsKeepLocalAsync(
        MeridianDeskDbContext db,
        Guid accountId,
        IReadOnlyCollection<string> recordKeys,
        CancellationToken cancellationToken = default)
    {
        var state = await db.PrivateVaultSyncStates.FirstOrDefaultAsync(s => s.ConnectedAccountId == accountId, cancellationToken)
            ?? throw new InvalidOperationException("Não há estado de cópia privada para esta conta.");
        var remote = DeserializeRecordMap(state.RemoteConflictSnapshotJson);
        var baseline = DeserializeRecordMap(state.LastKnownSnapshotJson);
        var local = await BuildLocalRecordsAsync(db, accountId, cancellationToken);
        var initialConflicts = FindConflicts(baseline, local, remote);
        var merged = MergeMaps(baseline, local, remote);
        await ApplyRecordsAsync(db, accountId, merged, cancellationToken);
        var unresolved = initialConflicts.Where(key => !recordKeys.Contains(key, StringComparer.Ordinal)).ToList();
        state.LastKnownSnapshotJson = JsonSerializer.Serialize(BuildResolvedBaseline(baseline, remote, unresolved), JsonOptions);
        state.RemoteConflictSnapshotJson = unresolved.Count == 0 ? null : JsonSerializer.Serialize(remote, JsonOptions);
        state.ConflictSummary = unresolved.Count == 0 ? null : $"Há {unresolved.Count} conflito(s) restantes no cofre Meridian privado.";
        state.LastError = state.ConflictSummary;
        await db.SaveChangesAsync(cancellationToken);
    }

    private byte[]? TryUnprotectLocalKey(string? encryptedKey)
    {
        if (string.IsNullOrWhiteSpace(encryptedKey)) return null;
        var clear = vaultSession.UnprotectSecret(encryptedKey, KeyPurpose);
        if (string.IsNullOrWhiteSpace(clear)) return null;
        try
        {
            var key = Convert.FromBase64String(clear);
            if (key.Length == 32) return key;
            CryptographicOperations.ZeroMemory(key);
            return null;
        }
        catch (FormatException) { return null; }
    }

    private static List<string> FindConflicts(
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
            if (localChanged && remoteChanged && !string.Equals(localValue, remoteValue, StringComparison.Ordinal)) conflicts.Add(key);
        }
        return conflicts;
    }

    private static Dictionary<string, string> MergeMaps(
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
            if (value is not null) merged[key] = value;
        }
        return merged;
    }

    private static int CountDifferences(
        IReadOnlyDictionary<string, string> left,
        IReadOnlyDictionary<string, string> right) =>
        left.Keys.Concat(right.Keys).Distinct(StringComparer.Ordinal).Count(key =>
        {
            left.TryGetValue(key, out var a);
            right.TryGetValue(key, out var b);
            return !string.Equals(a, b, StringComparison.Ordinal);
        });

    private static IReadOnlyList<string> CountDifferences(
        IReadOnlyDictionary<string, string> left,
        IReadOnlyDictionary<string, string> right,
        bool listKeys) =>
        left.Keys.Concat(right.Keys).Distinct(StringComparer.Ordinal).Where(key =>
        {
            left.TryGetValue(key, out var a);
            right.TryGetValue(key, out var b);
            return !string.Equals(a, b, StringComparison.Ordinal);
        }).ToList();

    private static Dictionary<string, string> DeserializeRecordMap(string? json) =>
        string.IsNullOrWhiteSpace(json)
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonOptions) ?? new Dictionary<string, string>(StringComparer.Ordinal);

    private static Dictionary<string, string> BuildResolvedBaseline(
        IReadOnlyDictionary<string, string> previous,
        IReadOnlyDictionary<string, string> remote,
        IReadOnlyCollection<string> unresolvedConflicts)
    {
        var baseline = remote.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        foreach (var key in unresolvedConflicts)
        {
            baseline.Remove(key);
            if (previous.TryGetValue(key, out var previousValue)) baseline[key] = previousValue;
        }
        return baseline;
    }

    private static async Task<Dictionary<string, string>> BuildLocalRecordsAsync(
        MeridianDeskDbContext db,
        Guid accountId,
        CancellationToken cancellationToken)
    {
        var records = new Dictionary<string, string>(StringComparer.Ordinal);
        await AddRecordsAsync(db.PaymentAccounts, records, "payment-account", accountId, x => x.Id, cancellationToken);
        await AddRecordsAsync(db.Purchases, records, "purchase", accountId, x => x.Id, cancellationToken);
        await AddRecordsAsync(db.FinancialObligations, records, "obligation", accountId, x => x.Id, cancellationToken);
        await AddRecordsAsync(db.BalanceSnapshots, records, "balance", accountId, x => x.Id, cancellationToken);
        await AddRecordsAsync(db.ExpectedIncomes, records, "income", accountId, x => x.Id, cancellationToken);
        await AddRecordsAsync(db.SettlementEntries, records, "settlement", accountId, x => x.Id, cancellationToken);
        await AddRecordsAsync(db.Subscriptions, records, "subscription", accountId, x => x.Id, cancellationToken);
        await AddRecordsAsync(db.SubscriptionNotes, records, "subscription-note", accountId, x => x.Id, cancellationToken);
        await AddRecordsAsync(db.NoteGroups, records, "note-group", accountId, x => x.Id, cancellationToken);
        await AddRecordsAsync(db.Notes, records, "note", accountId, x => x.Id, cancellationToken);
        await AddRecordsAsync(db.FocusTimeSegments, records, "focus-segment", accountId, x => x.Id, cancellationToken);
        return records;
    }

    private static async Task AddRecordsAsync<T>(
        DbSet<T> set,
        Dictionary<string, string> target,
        string kind,
        Guid accountId,
        Func<T, Guid> getId,
        CancellationToken cancellationToken) where T : class, IOwnedRecord
    {
        var rows = await set.AsNoTracking().Where(row => row.OwnerAccountId == accountId).ToListAsync(cancellationToken);
        foreach (var row in rows)
        {
            var json = JsonSerializer.Serialize(row, JsonOptions);
            target[$"{kind}/{getId(row):D}"] = RemoveLocalOwnerIds(json);
        }
    }

    private static string RemoveLocalOwnerIds(string json)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(json);
        RemoveOwnerProperties(node);
        return node?.ToJsonString(JsonOptions) ?? "{}";
    }

    private static void RemoveOwnerProperties(System.Text.Json.Nodes.JsonNode? node)
    {
        if (node is System.Text.Json.Nodes.JsonObject obj)
        {
            obj.Remove("ownerAccountId");
            foreach (var property in obj.ToList()) RemoveOwnerProperties(property.Value);
        }
        else if (node is System.Text.Json.Nodes.JsonArray array)
        {
            foreach (var child in array) RemoveOwnerProperties(child);
        }
    }

    private async Task<int> ApplyRecordsAsync(
        MeridianDeskDbContext db,
        Guid accountId,
        Dictionary<string, string> records,
        CancellationToken cancellationToken)
    {
        var changed = 0;
        var affectedTaskIds = (await db.FocusTimeSegments
            .Where(s => s.OwnerAccountId == accountId && s.TaskId.HasValue)
            .Select(s => s.TaskId!.Value)
            .Distinct()
            .ToListAsync(cancellationToken)).ToHashSet();
        foreach (var record in records.Where(pair => pair.Key.StartsWith("focus-segment/", StringComparison.Ordinal)).Select(pair => JsonSerializer.Deserialize<FocusTimeSegment>(pair.Value, JsonOptions)))
        {
            if (record?.TaskId is Guid taskId) affectedTaskIds.Add(taskId);
        }
        changed += await ApplyRecordsAsync(db.PaymentAccounts, db, records, "payment-account", accountId, x => x.Id, cancellationToken);
        changed += await ApplyRecordsAsync(db.Purchases, db, records, "purchase", accountId, x => x.Id, cancellationToken);
        changed += await ApplyRecordsAsync(db.FinancialObligations, db, records, "obligation", accountId, x => x.Id, cancellationToken);
        changed += await ApplyRecordsAsync(db.BalanceSnapshots, db, records, "balance", accountId, x => x.Id, cancellationToken);
        changed += await ApplyRecordsAsync(db.ExpectedIncomes, db, records, "income", accountId, x => x.Id, cancellationToken);
        changed += await ApplyRecordsAsync(db.SettlementEntries, db, records, "settlement", accountId, x => x.Id, cancellationToken);
        changed += await ApplyRecordsAsync(db.Subscriptions, db, records, "subscription", accountId, x => x.Id, cancellationToken);
        changed += await ApplyRecordsAsync(db.SubscriptionNotes, db, records, "subscription-note", accountId, x => x.Id, cancellationToken);
        changed += await ApplyRecordsAsync(db.NoteGroups, db, records, "note-group", accountId, x => x.Id, cancellationToken);
        changed += await ApplyRecordsAsync(db.Notes, db, records, "note", accountId, x => x.Id, cancellationToken);
        changed += await ApplyRecordsAsync(db.FocusTimeSegments, db, records, "focus-segment", accountId, x => x.Id, cancellationToken);

        await db.SaveChangesAsync(cancellationToken);
        foreach (var taskId in affectedTaskIds)
        {
            var segments = await db.FocusTimeSegments.Where(s => s.TaskId == taskId).ToListAsync(cancellationToken);
            var totalTicks = segments.Aggregate(0L, (sum, segment) => AddSignedTicks(sum, segment.ElapsedTicks));
            var entry = await db.FocusTimeEntries.FirstOrDefaultAsync(e => e.TaskId == taskId, cancellationToken);
            if (entry is null)
            {
                entry = new FocusTimeEntry { TaskId = taskId };
                db.FocusTimeEntries.Add(entry);
            }
            entry.ElapsedTicks = totalTicks;
            entry.TaskTitle = segments.OrderByDescending(s => s.UpdatedAtUtc).FirstOrDefault()?.TaskTitle ?? entry.TaskTitle;
            entry.UpdatedAtUtc = timeProvider.GetUtcNow();
        }
        return changed;
    }

    private static long AddSignedTicks(long current, long addition)
    {
        if (addition > 0 && current > long.MaxValue - addition) return long.MaxValue;
        if (addition < 0 && current < long.MinValue - addition) return long.MinValue;
        return current + addition;
    }

    private static void MarkFocusSegmentsSynced(MeridianDeskDbContext db, Guid accountId)
    {
        foreach (var segment in db.FocusTimeSegments.Local.Where(s => s.OwnerAccountId == accountId))
        {
            segment.SyncState = SyncState.Synced;
        }
    }

    private static async Task<int> ApplyRecordsAsync<T>(
        DbSet<T> set,
        MeridianDeskDbContext db,
        IReadOnlyDictionary<string, string> records,
        string kind,
        Guid accountId,
        Func<T, Guid> getId,
        CancellationToken cancellationToken) where T : class, IOwnedRecord
    {
        var prefix = kind + "/";
        var incoming = records.Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(pair => Guid.Parse(pair.Key.AsSpan(prefix.Length)), pair => JsonSerializer.Deserialize<T>(pair.Value, JsonOptions)!, EqualityComparer<Guid>.Default);
        var existing = await set.Where(row => row.OwnerAccountId == accountId).ToListAsync(cancellationToken);
        var byId = existing.ToDictionary(getId);
        var changed = 0;
        foreach (var row in existing.Where(row => !incoming.ContainsKey(getId(row))))
        {
            set.Remove(row);
            changed++;
        }
        foreach (var (id, row) in incoming)
        {
            if (row is null) throw new InvalidDataException($"Registro {kind}/{id:D} inválido no pacote privado.");
            row.OwnerAccountId = accountId;
            if (byId.TryGetValue(id, out var current))
            {
                db.Entry(current).CurrentValues.SetValues(row);
            }
            else
            {
                set.Add(row);
            }
            changed++;
        }
        return changed;
    }

    private sealed record PrivateVaultPackage(int Version, string GoogleAccountId, Dictionary<string, string> Records);
}
