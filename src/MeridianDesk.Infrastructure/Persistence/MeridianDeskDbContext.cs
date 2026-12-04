using MeridianDesk.Core.Alerts;
using MeridianDesk.Core.Finance;
using MeridianDesk.Core.Focus;
using MeridianDesk.Core.Notes;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Settings;
using MeridianDesk.Core.Subscriptions;
using MeridianDesk.Core.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.Persistence;

public sealed class MeridianDeskDbContext(
    DbContextOptions<MeridianDeskDbContext> options,
    SqliteConnection? ownedConnection = null) : DbContext(options)
{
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

        modelBuilder.Entity<VaultSettings>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.TimeZoneId).HasMaxLength(128);
        });

        modelBuilder.Entity<FocusDockState>(e => e.HasKey(x => x.Id));
        modelBuilder.Entity<FocusTimeEntry>(e => e.HasKey(x => x.TaskId));
        modelBuilder.Entity<FocusTimeSegment>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.OwnerAccountId, x.SyncState, x.UpdatedAtUtc });
            e.Property(x => x.TaskTitle).HasMaxLength(512).IsRequired();
        });

        modelBuilder.Entity<Person>(e =>
        {
            e.HasKey(x => x.Id);
            e.Ignore(x => x.SyncState);
            e.Property(x => x.FullName).HasMaxLength(256).IsRequired();
            e.HasMany(x => x.Phones).WithOne().HasForeignKey(x => x.PersonId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Emails).WithOne().HasForeignKey(x => x.PersonId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Addresses).WithOne().HasForeignKey(x => x.PersonId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.SocialProfiles).WithOne().HasForeignKey(x => x.PersonId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Provenances).WithOne().HasForeignKey(x => x.PersonId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PersonPhone>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.NormalizedE164);
        });

        modelBuilder.Entity<PersonEmail>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.NormalizedEmail);
        });

        modelBuilder.Entity<PersonProvenance>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.SourceKind, x.ExternalAccountId, x.ExternalRecordId });
        });

        modelBuilder.Entity<ImportDecision>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.SourceKind, x.ExternalAccountId, x.ExternalKey }).IsUnique();
        });

        modelBuilder.Entity<ConnectedAccount>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.Provider, x.ExternalAccountId }).IsUnique();
            e.HasIndex(x => x.OAuthProfileId);
        });

        modelBuilder.Entity<GoogleOAuthProfile>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(128).IsRequired();
            e.Property(x => x.EncryptedClientId).IsRequired();
        });

        modelBuilder.Entity<PrivateVaultSyncState>(e =>
        {
            e.HasKey(x => x.ConnectedAccountId);
            e.HasIndex(x => x.RemoteFileId);
        });

        modelBuilder.Entity<RecordTransferOperation>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.IdempotencyKey).IsUnique();
            e.HasIndex(x => new { x.RecordKind, x.RecordId, x.State });
            e.HasIndex(x => new { x.SourceAccountId, x.State });
            e.HasIndex(x => new { x.DestinationAccountId, x.State });
        });

        modelBuilder.Entity<ChangeHistoryEntry>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.ExpiresAtUtc);
            e.HasIndex(x => new { x.OwnerAccountId, x.RecordKind, x.RecordId, x.OccurredAtUtc });
        });

        modelBuilder.Entity<GoogleRecordDeletionOperation>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.ConnectedAccountId, x.State, x.UpdatedAtUtc });
            e.HasIndex(x => new { x.RecordKind, x.RecordId, x.State });
        });

        modelBuilder.Entity<CalendarSource>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.ConnectedAccountId, x.ExternalCalendarId }).IsUnique();
        });

        modelBuilder.Entity<ScheduleEvent>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.CalendarSourceId, x.ExternalEventId });
            e.HasIndex(x => x.OwnerAccountId);
        });

        modelBuilder.Entity<TaskListSource>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.ConnectedAccountId, x.ExternalTaskListId }).IsUnique();
        });

        modelBuilder.Entity<TodoTask>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.TaskListSourceId, x.ExternalTaskId });
            e.HasIndex(x => x.OwnerAccountId);
        });

        modelBuilder.Entity<SyncOutboxItem>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.ConnectedAccountId, x.Status, x.CreatedAtUtc });
        });

        modelBuilder.Entity<AlertItem>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.StableKey).IsUnique();
            e.HasIndex(x => new { x.Status, x.OccurrenceDate });
        });

        modelBuilder.Entity<AlertHistoryEntry>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.OccurredAtUtc);
            e.HasIndex(x => x.AlertItemId);
        });

        modelBuilder.Entity<PaymentAccount>(e => e.HasKey(x => x.Id));
        modelBuilder.Entity<Purchase>(e => e.HasKey(x => x.Id));

        modelBuilder.Entity<FinancialObligation>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.StableKey).IsUnique();
            e.HasIndex(x => new { x.PaymentAccountId, x.DueDate });
        });

        modelBuilder.Entity<BalanceSnapshot>(e => e.HasKey(x => x.Id));
        modelBuilder.Entity<ExpectedIncome>(e => e.HasKey(x => x.Id));
        modelBuilder.Entity<SettlementEntry>(e => e.HasKey(x => x.Id));

        modelBuilder.Entity<SubscriptionItem>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasMany(x => x.History).WithOne().HasForeignKey(x => x.SubscriptionItemId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<NoteGroup>(e => e.HasKey(x => x.Id));
        modelBuilder.Entity<NoteItem>(e => e.HasKey(x => x.Id));
    }
}
