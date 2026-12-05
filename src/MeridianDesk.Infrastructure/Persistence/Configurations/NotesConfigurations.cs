using MeridianDesk.Core.Notes;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.Persistence.Configurations;

internal static class NotesConfigurations
{
    public static void ApplyNotesConfigurations(this ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<NoteGroup>(e => e.HasKey(x => x.Id));
        modelBuilder.Entity<NoteItem>(e => e.HasKey(x => x.Id));
    }
}
