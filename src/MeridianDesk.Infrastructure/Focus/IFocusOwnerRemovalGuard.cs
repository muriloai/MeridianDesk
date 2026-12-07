namespace MeridianDesk.Infrastructure.Focus;

using MeridianDesk.Infrastructure.Persistence;

/// <summary>
/// Serializes Google account removal with Dock focus timing and keeps the owner blocked until removal finishes.
/// </summary>
public interface IFocusOwnerRemovalGuard
{
    Task<IFocusOwnerRemovalLease> QuiesceOwnerAsync(Guid ownerAccountId, CancellationToken cancellationToken = default);
    Task ClearOwnerFromDockStateAsync(MeridianDeskDbContext db, Guid ownerAccountId, CancellationToken cancellationToken = default);
}

public interface IFocusOwnerRemovalLease : IAsyncDisposable
{
    void MarkCommitted();
}
