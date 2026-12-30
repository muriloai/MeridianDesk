using MeridianDesk.Core.Alerts;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Focus;
using MeridianDesk.Core.Notes;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Settings;
using MeridianDesk.Core.Subscriptions;
using MeridianDesk.Core.Sync;
using MeridianDesk.Infrastructure.Persistence.Configurations;
using MeridianDesk.Infrastructure.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using System.Globalization;

namespace MeridianDesk.Infrastructure.Persistence;

public sealed class VaultSchemaHistoryRecord
{
    public long Id { get; set; }
    public int FromSchemaVersion { get; set; }
    public int ToSchemaVersion { get; set; }
    public string SeriesLabel { get; set; } = string.Empty;
    public string AppVersion { get; set; } = string.Empty;
    public string EngineUsed { get; set; } = string.Empty;
    public string StepKey { get; set; } = string.Empty;
    public string AppliedAtUtc { get; set; } = string.Empty;
    public long DurationMs { get; set; }
    public int VerifiedTablesCount { get; set; }
    public string SchemaSignatureSha256 { get; set; } = string.Empty;
}

public sealed class MeridianDeskDbContext(
    DbContextOptions<MeridianDeskDbContext> options,
    SqliteConnection? ownedConnection = null,
    Action<DateTimeOffset>? onDataCommitted = null,
    Func<DateTimeOffset>? dataWriteTimeProvider = null,
    Action? onDisposed = null) : DbContext(options)
{
    public const string DataWriteMarkerStepKey = "__last_data_write_marker__";
    private const long DataWriteMarkerId = -1;
    private readonly Action<DateTimeOffset>? _onDataCommitted = onDataCommitted;
    private readonly Func<DateTimeOffset> _dataWriteTimeProvider = dataWriteTimeProvider ?? (() => DateTimeOffset.UtcNow);
    private readonly Action? _onDisposed = onDisposed;
    private int _disposeNotified;
    private bool _suppressDataWriteStamp;
    private Guid? _pendingDataWriteTransactionId;
    private DateTimeOffset? _pendingDataWriteTimestampUtc;

    // Canonical content and user-visible recovery decisions count; cursors, source mappings,
    // outbox rows, and resumable operation journals are synchronization machinery.
    private static readonly HashSet<Type> UserDataEntityTypes =
    [
        typeof(Person), typeof(PersonPhone), typeof(PersonEmail), typeof(PersonAddress), typeof(PersonSocialProfile),
        typeof(ImportDecision),
        typeof(ScheduleEvent), typeof(TodoTask),
        typeof(FocusTimeEntry), typeof(FocusTimeSegment),
        typeof(PaymentAccount), typeof(Purchase), typeof(FinancialObligation), typeof(BalanceSnapshot),
        typeof(ExpectedIncome), typeof(SettlementEntry),
        typeof(SubscriptionItem), typeof(SubscriptionNote),
        typeof(NoteGroup), typeof(NoteItem),
        typeof(AlertItem), typeof(ChangeHistoryEntry)
    ];

    private static readonly IReadOnlyDictionary<Type, HashSet<string>> NonDataProperties =
        new Dictionary<Type, HashSet<string>>
        {
            [typeof(ScheduleEvent)] =
            [
                "CalendarSourceId", "ExternalEventId", "RecurringEventId", "RemoteETag", "SyncState",
                "ConflictSummary", "BaseSnapshotJson", "RemoteConflictSnapshotJson", "RemoteConflictETag"
            ],
            [typeof(TodoTask)] =
            [
                "TaskListSourceId", "ExternalTaskId", "RemoteETag", "SyncState", "ConflictSummary",
                "BaseSnapshotJson", "RemoteConflictSnapshotJson", "RemoteConflictETag"
            ],
            [typeof(FocusTimeEntry)] = ["TaskId"],
            [typeof(FocusTimeSegment)] =
            [
                "TaskId", "TaskSourceAccountExternalId", "TaskListExternalId", "TaskExternalId", "SyncState"
            ],
            [typeof(PaymentAccount)] = ["LastUsedAtUtc"],
            [typeof(AlertItem)] = ["DeliveredWindows", "DeliveredBanner"],
        };

    public IDisposable SuppressDataWriteStamp() => new StampSuppressionScope(this);

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        var hasDataChanges = !_suppressDataWriteStamp && HasPendingDataMutations();
        var dataWriteAtUtc = hasDataChanges ? StageDataWriteMarker(_dataWriteTimeProvider()) : (DateTimeOffset?)null;
        var transactionId = Database.CurrentTransaction?.TransactionId;
        var count = base.SaveChanges(acceptAllChangesOnSuccess);
        if (dataWriteAtUtc.HasValue && count > 0)
            HandleDataSaveCompleted(transactionId, dataWriteAtUtc.Value);
        return count;
    }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        var hasDataChanges = !_suppressDataWriteStamp && HasPendingDataMutations();
        var dataWriteAtUtc = hasDataChanges ? StageDataWriteMarker(_dataWriteTimeProvider()) : (DateTimeOffset?)null;
        var transactionId = Database.CurrentTransaction?.TransactionId;
        var count = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        if (dataWriteAtUtc.HasValue && count > 0)
            HandleDataSaveCompleted(transactionId, dataWriteAtUtc.Value);
        return count;
    }

    private bool HasPendingDataMutations() =>
        ChangeTracker.Entries().Any(HasUserDataMutation);

    private static bool HasUserDataMutation(EntityEntry entry)
    {
        if (entry.Entity is VaultSchemaHistoryRecord || !UserDataEntityTypes.Contains(entry.Metadata.ClrType))
            return false;

        if (entry.State is EntityState.Added or EntityState.Deleted)
            return true;
        if (entry.State != EntityState.Modified)
            return false;

        NonDataProperties.TryGetValue(entry.Metadata.ClrType, out var ignoredProperties);
        return entry.Properties.Any(property =>
            property.IsModified &&
            property.Metadata.Name is not ("Id" or "CreatedAtUtc" or "UpdatedAtUtc") &&
            (ignoredProperties is null || !ignoredProperties.Contains(property.Metadata.Name)));
    }

    private DateTimeOffset StageDataWriteMarker(DateTimeOffset writtenAtUtc)
    {
        var marker = VaultSchemaHistory.Local
            .FirstOrDefault(entity => entity.Id == DataWriteMarkerId)
            ?? VaultSchemaHistory.Find(DataWriteMarkerId);

        if (marker is null)
        {
            marker = new VaultSchemaHistoryRecord { Id = DataWriteMarkerId };
            VaultSchemaHistory.Add(marker);
        }
        else if (DateTimeOffset.TryParse(
                     marker.AppliedAtUtc,
                     CultureInfo.InvariantCulture,
                     DateTimeStyles.RoundtripKind,
                     out var previousWrittenAtUtc) &&
                 previousWrittenAtUtc > writtenAtUtc)
        {
            writtenAtUtc = previousWrittenAtUtc;
        }

        marker.FromSchemaVersion = 0;
        marker.ToSchemaVersion = 0;
        marker.SeriesLabel = string.Empty;
        marker.AppVersion = string.Empty;
        marker.EngineUsed = "internal";
        marker.StepKey = DataWriteMarkerStepKey;
        marker.AppliedAtUtc = writtenAtUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        marker.DurationMs = 0;
        marker.VerifiedTablesCount = 0;
        marker.SchemaSignatureSha256 = string.Empty;
        return writtenAtUtc;
    }

    private void HandleDataSaveCompleted(Guid? transactionId, DateTimeOffset writtenAtUtc)
    {
        if (transactionId is Guid id)
        {
            if (_pendingDataWriteTransactionId is Guid previous && previous != id)
            {
                _pendingDataWriteTransactionId = null;
                _pendingDataWriteTimestampUtc = null;
            }
            _pendingDataWriteTransactionId = id;
            if (_pendingDataWriteTimestampUtc is not DateTimeOffset pendingAtUtc || writtenAtUtc > pendingAtUtc)
                _pendingDataWriteTimestampUtc = writtenAtUtc;
            return;
        }

        _pendingDataWriteTransactionId = null;
        _pendingDataWriteTimestampUtc = null;
        NotifyDataCommitted(writtenAtUtc);
    }

    internal void HandleDataTransactionEnded(Guid transactionId, bool committed)
    {
        if (_pendingDataWriteTransactionId != transactionId)
            return;

        _pendingDataWriteTransactionId = null;
        var pendingAtUtc = _pendingDataWriteTimestampUtc;
        _pendingDataWriteTimestampUtc = null;
        if (committed && pendingAtUtc is DateTimeOffset timestamp)
            NotifyDataCommitted(timestamp);
    }

    private void NotifyDataCommitted(DateTimeOffset writtenAtUtc)
    {
        try
        {
            _onDataCommitted?.Invoke(writtenAtUtc);
        }
        catch (Exception ex)
        {
            AppDiagnosticLog.Default.RecordException(nameof(MeridianDeskDbContext), "NotifyDataCommitted", ex);
        }
    }

    public override void Dispose()
    {
        _pendingDataWriteTransactionId = null;
        _pendingDataWriteTimestampUtc = null;
        try
        {
            base.Dispose();
            ownedConnection?.Dispose();
        }
        finally
        {
            NotifyDisposed();
        }
    }

    public override async ValueTask DisposeAsync()
    {
        _pendingDataWriteTransactionId = null;
        _pendingDataWriteTimestampUtc = null;
        try
        {
            await base.DisposeAsync();
            if (ownedConnection is not null)
                await ownedConnection.DisposeAsync();
        }
        finally
        {
            NotifyDisposed();
        }
    }

    private void NotifyDisposed()
    {
        if (Interlocked.Exchange(ref _disposeNotified, 1) == 0)
            _onDisposed?.Invoke();
    }

    public DbSet<VaultSchemaHistoryRecord> VaultSchemaHistory => Set<VaultSchemaHistoryRecord>();
    public DbSet<VaultSettings> Settings => Set<VaultSettings>();
    public DbSet<FocusDockState> FocusDockStates => Set<FocusDockState>();
    public DbSet<FocusTimeEntry> FocusTimeEntries => Set<FocusTimeEntry>();
    public DbSet<FocusTimeSegment> FocusTimeSegments => Set<FocusTimeSegment>();

    public DbSet<Person> People => Set<Person>();
    public DbSet<PersonPhone> PersonPhones => Set<PersonPhone>();
    public DbSet<PersonEmail> PersonEmails => Set<PersonEmail>();
    public DbSet<PersonAddress> PersonAddresses => Set<PersonAddress>();
    public DbSet<PersonSocialProfile> PersonSocialProfiles => Set<PersonSocialProfile>();
    public DbSet<PersonProvenance> PersonProvenances => Set<PersonProvenance>();
    public DbSet<ImportDecision> ImportDecisions => Set<ImportDecision>();

    public DbSet<ConnectedAccount> ConnectedAccounts => Set<ConnectedAccount>();
    public DbSet<CalendarSource> CalendarSources => Set<CalendarSource>();
    public DbSet<ScheduleEvent> ScheduleEvents => Set<ScheduleEvent>();
    public DbSet<TaskListSource> TaskListSources => Set<TaskListSource>();
    public DbSet<TodoTask> TodoTasks => Set<TodoTask>();
    public DbSet<SyncOutboxItem> SyncOutboxItems => Set<SyncOutboxItem>();
    public DbSet<GoogleOAuthProfile> GoogleOAuthProfiles => Set<GoogleOAuthProfile>();
    public DbSet<PrivateVaultSyncState> PrivateVaultSyncStates => Set<PrivateVaultSyncState>();
    public DbSet<RecordTransferOperation> RecordTransferOperations => Set<RecordTransferOperation>();
    public DbSet<GoogleRecordDeletionOperation> GoogleRecordDeletionOperations => Set<GoogleRecordDeletionOperation>();
    public DbSet<ChangeHistoryEntry> ChangeHistoryEntries => Set<ChangeHistoryEntry>();

    public DbSet<AlertItem> AlertItems => Set<AlertItem>();
    public DbSet<AlertHistoryEntry> AlertHistoryEntries => Set<AlertHistoryEntry>();

    public DbSet<PaymentAccount> PaymentAccounts => Set<PaymentAccount>();
    public DbSet<Purchase> Purchases => Set<Purchase>();
    public DbSet<FinancialObligation> FinancialObligations => Set<FinancialObligation>();
    public DbSet<BalanceSnapshot> BalanceSnapshots => Set<BalanceSnapshot>();
    public DbSet<ExpectedIncome> ExpectedIncomes => Set<ExpectedIncome>();
    public DbSet<SettlementEntry> SettlementEntries => Set<SettlementEntry>();

    public DbSet<SubscriptionItem> Subscriptions => Set<SubscriptionItem>();
    public DbSet<SubscriptionNote> SubscriptionNotes => Set<SubscriptionNote>();

    public DbSet<NoteGroup> NoteGroups => Set<NoteGroup>();
    public DbSet<NoteItem> Notes => Set<NoteItem>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<VaultSchemaHistoryRecord>(e =>
        {
            e.ToTable("_vault_schema_history");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedOnAdd();
            e.Property(x => x.SeriesLabel).HasMaxLength(32).IsRequired();
            e.Property(x => x.AppVersion).HasMaxLength(32).IsRequired();
            e.Property(x => x.EngineUsed).HasMaxLength(32).IsRequired();
            e.Property(x => x.StepKey).HasMaxLength(128).IsRequired();
            e.Property(x => x.AppliedAtUtc).HasMaxLength(64).IsRequired();
            e.Property(x => x.SchemaSignatureSha256).HasMaxLength(64).IsRequired();
        });

        modelBuilder.ApplyFocusAndSettingsConfigurations();
        modelBuilder.ApplyPeopleConfigurations();
        modelBuilder.ApplyScheduleAndSyncConfigurations();
        modelBuilder.ApplyAlertsAndSubscriptionsConfigurations();
        modelBuilder.ApplyFinanceConfigurations();
        modelBuilder.ApplyNotesConfigurations();
    }

    private sealed class StampSuppressionScope : IDisposable
    {
        private readonly MeridianDeskDbContext _ctx;
        private readonly bool _previous;

        public StampSuppressionScope(MeridianDeskDbContext ctx)
        {
            _ctx = ctx;
            _previous = ctx._suppressDataWriteStamp;
            ctx._suppressDataWriteStamp = true;
        }

        public void Dispose() => _ctx._suppressDataWriteStamp = _previous;
    }
}
