using MeridianDesk.Core.Focus;
using MeridianDesk.Core.Settings;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.Persistence.Configurations;

internal static class FocusAndSettingsConfigurations
{
    public static void ApplyFocusAndSettingsConfigurations(this ModelBuilder modelBuilder)
    {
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
    }
}
