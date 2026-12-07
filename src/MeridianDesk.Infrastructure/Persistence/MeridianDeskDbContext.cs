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
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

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
    Action? onDataCommitted = null) : DbContext(options)
{
    private bool _suppressDataWriteStamp;

    public IDisposable SuppressDataWriteStamp() => new StampSuppressionScope(this);

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        var hasDataChanges = !_suppressDataWriteStamp && HasPendingDataMutations();
        var count = base.SaveChanges(acceptAllChangesOnSuccess);
        if (hasDataChanges && count > 0)
            onDataCommitted?.Invoke();
        return count;
    }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        var hasDataChanges = !_suppressDataWriteStamp && HasPendingDataMutations();
        var count = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        if (hasDataChanges && count > 0)
            onDataCommitted?.Invoke();
        return count;
    }

    private bool HasPendingDataMutations() =>
        ChangeTracker.Entries().Any(e =>
            e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted &&
            e.Entity is not VaultSchemaHistoryRecord);

    public override void Dispose()
    {
        base.Dispose();
        ownedConnection?.Dispose();
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        if (ownedConnection is not null)
        {
            await ownedConnection.DisposeAsync();
        }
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
