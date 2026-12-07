using MeridianDesk.Core.Alerts;
using MeridianDesk.Core.Subscriptions;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.Persistence.Configurations;

internal static class AlertsAndSubscriptionsConfigurations
{
    public static void ApplyAlertsAndSubscriptionsConfigurations(this ModelBuilder modelBuilder)
    {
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

        modelBuilder.Entity<SubscriptionItem>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasMany(x => x.History).WithOne().HasForeignKey(x => x.SubscriptionItemId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
