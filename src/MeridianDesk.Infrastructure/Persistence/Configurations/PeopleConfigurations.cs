using MeridianDesk.Core.People;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.Persistence.Configurations;

internal static class PeopleConfigurations
{
    public static void ApplyPeopleConfigurations(this ModelBuilder modelBuilder)
    {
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
    }
}
