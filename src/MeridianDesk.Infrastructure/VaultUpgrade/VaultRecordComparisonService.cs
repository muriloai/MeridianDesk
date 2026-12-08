using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.VaultUpgrade;

/// <summary>
/// Authenticates two compatible vaults and compares user records without writing either database.
/// The result contains counts only; record content and fingerprints are discarded after comparison.
/// </summary>
public sealed class VaultRecordComparisonService(
    IRecordVersionedCodec? recordCodec = null,
    IVaultInspector? inspector = null)
{
    private static readonly string[] ComparisonOnlyProperties =
    [
        "Id", "OwnerAccountId", "CalendarSourceId", "TaskListSourceId", "ExternalEventId", "RecurringEventId",
        "ExternalTaskId", "RemoteETag", "SyncState", "ConflictSummary", "BaseSnapshotJson",
        "RemoteConflictSnapshotJson", "RemoteConflictETag", "TaskId", "TaskSourceAccountExternalId",
        "TaskListExternalId", "TaskExternalId", "LastUsedAtUtc", "DeliveredWindows", "DeliveredBanner"
    ];

    private static readonly string[] PotentialDuplicateProperties =
    [
        .. ComparisonOnlyProperties,
        "PersonId", "GroupId", "PaymentAccountId", "PurchaseId", "ObligationId", "EventId", "TaskListSourceId"
    ];

    private readonly IRecordVersionedCodec _recordCodec = recordCodec ?? new RecordVersionedCodec();
    private readonly IVaultInspector _inspector = inspector ?? new VaultInspector();

    public async Task<Result<VaultRecordComparisonReport>> CompareAsync(
        string principalVaultPath,
        Guid expectedPrincipalVaultId,
        string principalSecret,
        bool principalUsesRecoveryKey,
        string sourceVaultPath,
        Guid expectedSourceVaultId,
        string sourceSecret,
        bool sourceUsesRecoveryKey,
        CancellationToken cancellationToken = default)
    {
        if (expectedPrincipalVaultId == Guid.Empty || expectedSourceVaultId == Guid.Empty)
            return Result<VaultRecordComparisonReport>.Fail(Strings.Gate_CompareUnavailable);
        if (expectedPrincipalVaultId == expectedSourceVaultId)
            return Result<VaultRecordComparisonReport>.Fail(Strings.Gate_CompareSameLineage);

        string principalPath;
        string sourcePath;
        try
        {
            principalPath = Path.GetFullPath(principalVaultPath);
            sourcePath = Path.GetFullPath(sourceVaultPath);
        }
        catch
        {
            return Result<VaultRecordComparisonReport>.Fail(Strings.Gate_CompareReadFailed);
        }

        if (string.Equals(principalPath, sourcePath, StringComparison.OrdinalIgnoreCase))
            return Result<VaultRecordComparisonReport>.Fail(Strings.Gate_CompareSameFile);
        if (!File.Exists(principalPath) || !File.Exists(sourcePath))
            return Result<VaultRecordComparisonReport>.Fail(Strings.Gate_CompareReadFailed);
        if (string.IsNullOrWhiteSpace(principalSecret) || string.IsNullOrWhiteSpace(sourceSecret))
            return Result<VaultRecordComparisonReport>.Fail(Strings.Gate_CompareCredentialsRequired);

        ComparisonLockLease locks;
        try
        {
            locks = ComparisonLockLease.Acquire([principalPath, sourcePath]);
        }
        catch (IOException)
        {
            return Result<VaultRecordComparisonReport>.Fail(Strings.Gate_CompareVaultInUse);
        }

        using (locks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var principalInspection = _inspector.InspectFile(principalPath);
            var sourceInspection = _inspector.InspectFile(sourcePath);
            if (principalInspection.Status != VaultInspectionStatus.ValidCompatible ||
                sourceInspection.Status != VaultInspectionStatus.ValidCompatible)
            {
                var failed = principalInspection.Status != VaultInspectionStatus.ValidCompatible
                    ? principalInspection
                    : sourceInspection;
                var message = !string.IsNullOrWhiteSpace(failed.ErrorMessage)
                    ? failed.ErrorMessage
                    : failed.Status == VaultInspectionStatus.NeedsUpgrade
                        ? Strings.Format(
                            Strings.Vault_SchemaIncompatible,
                            failed.FileName,
                            failed.FileSchemaVersion,
                            failed.AppSupportedSchemaVersion)
                        : Strings.Gate_CompareReadFailed;
                return Result<VaultRecordComparisonReport>.Fail(message);
            }

            var principalHeader = MdVaultHeader.TryRead(principalPath);
            var sourceHeader = MdVaultHeader.TryRead(sourcePath);
            if (principalHeader is null || sourceHeader is null ||
                principalHeader.VaultId != principalInspection.VaultId ||
                sourceHeader.VaultId != sourceInspection.VaultId)
            {
                return Result<VaultRecordComparisonReport>.Fail(Strings.Gate_CompareReadFailed);
            }

            if (principalHeader.VaultId != expectedPrincipalVaultId ||
                sourceHeader.VaultId != expectedSourceVaultId)
            {
                return Result<VaultRecordComparisonReport>.Fail(Strings.Gate_CompareIdentityChanged);
            }

            if (principalHeader.VaultId == sourceHeader.VaultId)
                return Result<VaultRecordComparisonReport>.Fail(Strings.Gate_CompareSameLineage);

            byte[]? principalKey = null;
            byte[]? sourceKey = null;
            try
            {
                principalKey = await UnprotectAsync(principalHeader, principalSecret, principalUsesRecoveryKey, cancellationToken);
                sourceKey = await UnprotectAsync(sourceHeader, sourceSecret, sourceUsesRecoveryKey, cancellationToken);
                if (principalKey is null || sourceKey is null)
                    return Result<VaultRecordComparisonReport>.Fail(Strings.Gate_CompareAuthenticationFailed);

                VerifyReadableDatabase(principalPath, principalKey, principalHeader.SchemaVersion);
                VerifyReadableDatabase(sourcePath, sourceKey, sourceHeader.SchemaVersion);

                using var principalDb = SqlCipherConnectionFactory.CreateReadOnlyDbContext(principalPath, principalKey);
                using var sourceDb = SqlCipherConnectionFactory.CreateReadOnlyDbContext(sourcePath, sourceKey);
                await using var principalTx = await principalDb.Database.BeginTransactionAsync(cancellationToken);
                await using var sourceTx = await sourceDb.Database.BeginTransactionAsync(cancellationToken);
                var groups = await CompareUserRecordsAsync(principalDb, sourceDb, cancellationToken);

                var principalDisplayName = string.IsNullOrWhiteSpace(principalHeader.DisplayName)
                    ? VaultPaths.ExtractBaseName(principalPath)
                    : principalHeader.DisplayName;
                var sourceDisplayName = string.IsNullOrWhiteSpace(sourceHeader.DisplayName)
                    ? VaultPaths.ExtractBaseName(sourcePath)
                    : sourceHeader.DisplayName;

                return Result<VaultRecordComparisonReport>.Ok(new VaultRecordComparisonReport(
                    principalHeader.VaultId,
                    sourceHeader.VaultId,
                    principalHeader.LastDataWriteAtUtc,
                    sourceHeader.LastDataWriteAtUtc,
                    groups,
                    principalDisplayName,
                    principalPath,
                    sourceDisplayName,
                    sourcePath));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return Result<VaultRecordComparisonReport>.Fail(Strings.Gate_CompareReadFailed);
            }
            finally
            {
                if (principalKey is not null)
                    CryptographicOperations.ZeroMemory(principalKey);
                if (sourceKey is not null)
                    CryptographicOperations.ZeroMemory(sourceKey);
                SqliteConnection.ClearAllPools();
            }
        }
    }

    private static async Task<byte[]?> UnprotectAsync(
        MdVaultHeaderData header,
        string secret,
        bool isRecoveryKey,
        CancellationToken cancellationToken) =>
        await Task.Run(
            () => isRecoveryKey
                ? VaultCrypto.TryUnprotectWithRecoveryKey(header.ToVaultMetadata(), secret)
                : VaultCrypto.TryUnprotectWithPassword(header.ToVaultMetadata(), secret),
            cancellationToken);

    private static void VerifyReadableDatabase(string path, byte[] masterKey, int expectedSchemaVersion)
    {
        using var connection = SqlCipherConnectionFactory.OpenEncryptedConnection(
            path,
            masterKey,
            readOnly: true,
            useMdVaultVfs: true);
        VaultIntegrityAuditor.VerifyLowLevelDatabaseIntegrity(connection);
        if (VaultSchemaSignatureHelper.ReadUserVersion(connection) != expectedSchemaVersion)
            throw new InvalidDataException(Strings.Gate_CompareReadFailed);
    }

    private async Task<IReadOnlyList<VaultRecordComparisonGroup>> CompareUserRecordsAsync(
        MeridianDeskDbContext principal,
        MeridianDeskDbContext source,
        CancellationToken cancellationToken)
    {
        var accumulators = Enum.GetValues<VaultRecordComparisonDomain>()
            .ToDictionary(domain => domain, _ => new ComparisonAccumulator());

        async Task Add<T>(
            VaultRecordComparisonDomain domain,
            IQueryable<T> principalRows,
            IQueryable<T> sourceRows,
            string keyPropertyName = "Id")
            where T : class
        {
            var compared = await CompareSetAsync(principalRows, sourceRows, keyPropertyName, cancellationToken);
            accumulators[domain].Add(compared);
        }

        await Add(VaultRecordComparisonDomain.Contacts, principal.People, source.People);
        await Add(VaultRecordComparisonDomain.Contacts, principal.PersonPhones, source.PersonPhones);
        await Add(VaultRecordComparisonDomain.Contacts, principal.PersonEmails, source.PersonEmails);
        await Add(VaultRecordComparisonDomain.Contacts, principal.PersonAddresses, source.PersonAddresses);
        await Add(VaultRecordComparisonDomain.Contacts, principal.PersonSocialProfiles, source.PersonSocialProfiles);
        await Add(VaultRecordComparisonDomain.Contacts, principal.ImportDecisions, source.ImportDecisions);

        await Add(VaultRecordComparisonDomain.Events, principal.ScheduleEvents, source.ScheduleEvents);
        await Add(VaultRecordComparisonDomain.Tasks, principal.TodoTasks, source.TodoTasks);
        await Add(VaultRecordComparisonDomain.Focus, principal.FocusTimeEntries, source.FocusTimeEntries, "TaskId");
        await Add(VaultRecordComparisonDomain.Focus, principal.FocusTimeSegments, source.FocusTimeSegments);

        await Add(VaultRecordComparisonDomain.Finance, principal.PaymentAccounts, source.PaymentAccounts);
        await Add(VaultRecordComparisonDomain.Finance, principal.Purchases, source.Purchases);
        await Add(VaultRecordComparisonDomain.Finance, principal.FinancialObligations, source.FinancialObligations);
        await Add(VaultRecordComparisonDomain.Finance, principal.BalanceSnapshots, source.BalanceSnapshots);
        await Add(VaultRecordComparisonDomain.Finance, principal.ExpectedIncomes, source.ExpectedIncomes);
        await Add(VaultRecordComparisonDomain.Finance, principal.SettlementEntries, source.SettlementEntries);

        await Add(VaultRecordComparisonDomain.Subscriptions, principal.Subscriptions, source.Subscriptions);
        await Add(VaultRecordComparisonDomain.Subscriptions, principal.SubscriptionNotes, source.SubscriptionNotes);
        await Add(VaultRecordComparisonDomain.Notes, principal.NoteGroups, source.NoteGroups);
        await Add(VaultRecordComparisonDomain.Notes, principal.Notes, source.Notes);
        await Add(VaultRecordComparisonDomain.Alerts, principal.AlertItems, source.AlertItems);
        await Add(VaultRecordComparisonDomain.ChangeHistory, principal.ChangeHistoryEntries, source.ChangeHistoryEntries);

        return accumulators
            .Select(pair => pair.Value.ToGroup(pair.Key))
            .ToArray();
    }

    private async Task<SetComparison> CompareSetAsync<T>(
        IQueryable<T> principalRows,
        IQueryable<T> sourceRows,
        string keyPropertyName,
        CancellationToken cancellationToken)
        where T : class
    {
        var principal = await FingerprintSetAsync(principalRows, keyPropertyName, cancellationToken);
        var source = await FingerprintSetAsync(sourceRows, keyPropertyName, cancellationToken);

        var same = 0;
        var changed = 0;
        foreach (var (id, principalFingerprint) in principal)
        {
            if (!source.TryGetValue(id, out var sourceFingerprint))
                continue;
            if (string.Equals(principalFingerprint.Exact, sourceFingerprint.Exact, StringComparison.Ordinal))
                same++;
            else
                changed++;
        }

        var principalOnly = principal.Keys.Count(id => !source.ContainsKey(id));
        var sourceOnly = source.Keys.Count(id => !principal.ContainsKey(id));
        var principalContent = principal.Values.Select(value => value.PotentialDuplicate).ToHashSet(StringComparer.Ordinal);
        var potentialDuplicates = source
            .Where(pair => !principal.ContainsKey(pair.Key) && principalContent.Contains(pair.Value.PotentialDuplicate))
            .Count();

        return new SetComparison(principal.Count, source.Count, same, changed, principalOnly, sourceOnly, potentialDuplicates);
    }

    private async Task<Dictionary<string, RecordFingerprint>> FingerprintSetAsync<T>(
        IQueryable<T> query,
        string keyPropertyName,
        CancellationToken cancellationToken)
        where T : class
    {
        var idProperty = typeof(T).GetProperty(keyPropertyName) ?? throw new InvalidDataException(typeof(T).Name);
        var records = new Dictionary<string, RecordFingerprint>(StringComparer.Ordinal);
        await foreach (var record in query.AsNoTracking().AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var value = idProperty.GetValue(record);
            if (value is null)
                throw new InvalidDataException(typeof(T).Name);

            var id = Convert.ToString(value, CultureInfo.InvariantCulture)!;
            var json = _recordCodec.SerializeEntity(record);
            var exact = Hash(_recordCodec.NormalizeCanonicalJson(json, ComparisonOnlyProperties));
            var potentialDuplicate = Hash(_recordCodec.NormalizeCanonicalJson(json, PotentialDuplicateProperties));
            records.Add(id, new RecordFingerprint(exact, potentialDuplicate));
        }
        return records;
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private sealed record RecordFingerprint(string Exact, string PotentialDuplicate);

    private readonly record struct SetComparison(
        int PrincipalCount,
        int SourceCount,
        int Identical,
        int Changed,
        int PrincipalOnly,
        int SourceOnly,
        int PossibleDuplicates);

    private sealed class ComparisonAccumulator
    {
        private int _principal;
        private int _source;
        private int _identical;
        private int _changed;
        private int _principalOnly;
        private int _sourceOnly;
        private int _possibleDuplicates;

        public void Add(SetComparison comparison)
        {
            _principal += comparison.PrincipalCount;
            _source += comparison.SourceCount;
            _identical += comparison.Identical;
            _changed += comparison.Changed;
            _principalOnly += comparison.PrincipalOnly;
            _sourceOnly += comparison.SourceOnly;
            _possibleDuplicates += comparison.PossibleDuplicates;
        }

        public VaultRecordComparisonGroup ToGroup(VaultRecordComparisonDomain domain) => new(
            domain,
            _principal,
            _source,
            _identical,
            _changed,
            _principalOnly,
            _sourceOnly,
            _possibleDuplicates);
    }

    private sealed class ComparisonLockLease(List<(string Path, FileStream Stream)> locks) : IDisposable
    {
        private readonly List<(string Path, FileStream Stream)> _locks = locks;

        public static ComparisonLockLease Acquire(IEnumerable<string> vaultPaths)
        {
            var locks = new List<(string Path, FileStream Stream)>();
            try
            {
                foreach (var path in vaultPaths.OrderBy(value => value, StringComparer.OrdinalIgnoreCase))
                {
                    var lockPath = path + ".lock";
                    locks.Add((lockPath, new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)));
                }
                return new ComparisonLockLease(locks);
            }
            catch
            {
                foreach (var entry in locks.AsEnumerable().Reverse())
                {
                    entry.Stream.Dispose();
                    try { File.Delete(entry.Path); } catch { }
                }
                throw new IOException(Strings.Gate_CompareVaultInUse);
            }
        }

        public void Dispose()
        {
            foreach (var entry in _locks.AsEnumerable().Reverse())
            {
                entry.Stream.Dispose();
                try { File.Delete(entry.Path); } catch { }
            }
        }
    }
}
