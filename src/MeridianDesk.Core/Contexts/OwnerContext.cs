namespace MeridianDesk.Core.Contexts;

/// <summary>
/// Ownership is persisted on records; the active view is an independent UI scope.
/// </summary>
public enum OwnerContextKind { Unavailable = 0, Local = 1, Account = 2, All = 3 }

public sealed record OwnerContext(OwnerContextKind Kind, Guid? AccountId = null, bool IncludeLocal = true)
{
    public static OwnerContext Unavailable { get; } = new(OwnerContextKind.Unavailable);
    public static OwnerContext Local { get; } = new(OwnerContextKind.Local);
    public static OwnerContext All { get; } = new(OwnerContextKind.All);
    public static OwnerContext ForAccount(Guid accountId) => new(OwnerContextKind.Account, accountId);
    public bool Includes(Guid? ownerId) => Kind switch
    {
        OwnerContextKind.All => IncludeLocal || ownerId is not null,
        OwnerContextKind.Local => ownerId is null,
        OwnerContextKind.Account => AccountId == ownerId,
        _ => false
    };
}

public interface IOwnedRecord
{
    Guid? OwnerAccountId { get; set; }
}

public sealed record OwnerSelection(Guid? AccountId, bool UseDefault)
{
    public static OwnerSelection Default { get; } = new(null, true);
    public static OwnerSelection Local { get; } = new(null, false);
    public static OwnerSelection ForAccount(Guid accountId) => new(accountId, false);
}
