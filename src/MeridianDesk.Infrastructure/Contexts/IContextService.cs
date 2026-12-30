using MeridianDesk.Core.Contexts;

namespace MeridianDesk.Infrastructure.Contexts;

public interface IContextService
{
    OwnerContext CurrentContext { get; }
    Task InitializeAsync(CancellationToken cancellationToken = default);
    event EventHandler? CurrentContextChanged;
    Task<IReadOnlyList<OwnerContext>> GetAvailableContextsAsync(CancellationToken cancellationToken = default);
    Task SetCurrentAsync(OwnerContext context, CancellationToken cancellationToken = default);
    Task<Guid?> GetCreationOwnerAsync(OwnerSelection? selection = null, CancellationToken cancellationToken = default);
    Task<Guid?> GetDefaultOwnerAsync(CancellationToken cancellationToken = default);
    Task SetDefaultOwnerAsync(Guid? ownerId, CancellationToken cancellationToken = default);
    Task SetLocalEnabledAsync(bool enabled, CancellationToken cancellationToken = default);
    bool IsOwnerVisible(Guid? ownerId);
    void ResetForVaultSwitch();
}
