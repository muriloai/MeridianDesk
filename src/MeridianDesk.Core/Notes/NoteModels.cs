namespace MeridianDesk.Core.Notes;

using MeridianDesk.Core.Contexts;

public sealed class NoteGroup : IOwnedRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? OwnerAccountId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int SortOrder { get; set; }
}

public sealed class NoteItem : IOwnedRecord, ISyncExcludableRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? OwnerAccountId { get; set; }
    public Guid? GroupId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public int SortOrder { get; set; }
    public bool ExcludeFromGoogleSync { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
}
