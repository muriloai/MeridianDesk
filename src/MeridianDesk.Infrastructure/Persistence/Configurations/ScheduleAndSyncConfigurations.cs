using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Sync;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.Persistence.Configurations;

internal static class ScheduleAndSyncConfigurations
{
    public static void ApplyScheduleAndSyncConfigurations(this ModelBuilder modelBuilder)
    {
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
    }
}
