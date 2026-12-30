using MeridianDesk.Core.Common;
using MeridianDesk.Core.Contexts;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.Contexts;

public sealed class ContextService(IVaultSession vaultSession) : IContextService
{
    private OwnerContext current = OwnerContext.Unavailable;
    private string? boundVaultPath;
    public OwnerContext CurrentContext
    {
        get
        {
            if (!string.Equals(boundVaultPath, vaultSession.Paths.DatabasePath, StringComparison.OrdinalIgnoreCase))
            {
                boundVaultPath = vaultSession.Paths.DatabasePath;
                current = OwnerContext.Unavailable;
                CurrentContextChanged?.Invoke(this, EventArgs.Empty);
            }
            return current;
        }
    }
    public event EventHandler? CurrentContextChanged;

    public void ResetForVaultSwitch()
    {
        current = OwnerContext.Unavailable;
        boundVaultPath = vaultSession.Paths.DatabasePath;
        CurrentContextChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        _ = CurrentContext;
        var contexts = await GetAvailableContextsAsync(cancellationToken);
        if (current.Kind != OwnerContextKind.Unavailable && contexts.Contains(current))
            return;
        current = OwnerContext.Unavailable;
        if (contexts.Count == 1 && contexts[0].Kind == OwnerContextKind.Unavailable)
            return;
        var preferred = await GetDefaultOwnerAsync(cancellationToken);
        var initial = preferred is null ? null : OwnerContext.ForAccount(preferred.Value);
        if (initial is not null && contexts.Contains(initial))
            current = initial;
        else if (preferred is not null)
            current = contexts.FirstOrDefault(x => x.Kind == OwnerContextKind.Local) ?? OwnerContext.Unavailable;
        else if (contexts.Any(x => x.Kind == OwnerContextKind.Local))
            current = OwnerContext.Local;
        else
        {
            var accounts = contexts.Where(x => x.Kind == OwnerContextKind.Account).ToArray();
            current = accounts.Length == 1 ? accounts[0] : OwnerContext.Unavailable;
        }
        CurrentContextChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<IReadOnlyList<OwnerContext>> GetAvailableContextsAsync(CancellationToken cancellationToken = default)
    {
        _ = CurrentContext;
        using var db = vaultSession.CreateDbContext();
        var settings = await db.Settings.AsNoTracking().FirstOrDefaultAsync(cancellationToken);
        var contexts = new List<OwnerContext>();
        var localEnabled = settings?.AllowLocalContext ?? true;
        if (localEnabled)
            contexts.Add(OwnerContext.Local);
        var ids = await db.ConnectedAccounts.AsNoTracking()
            .Select(x => x.Id).ToListAsync(cancellationToken);
        contexts.AddRange(ids.Select(OwnerContext.ForAccount));
        if (contexts.Count == 0)
            contexts.Add(OwnerContext.Unavailable);
        else if (contexts.Count > 1)
            contexts.Add(new OwnerContext(OwnerContextKind.All, IncludeLocal: localEnabled));
        return contexts;
    }

    public async Task SetCurrentAsync(OwnerContext context, CancellationToken cancellationToken = default)
    {
        var available = await GetAvailableContextsAsync(cancellationToken);
        var canonical = context.Kind == OwnerContextKind.All ? available.FirstOrDefault(c => c.Kind == OwnerContextKind.All) : context;
        if (canonical is null || !available.Contains(canonical))
            throw new UserSafeException(MeridianDesk.Core.Resources.Strings.Context_NotAvailable);
        context = canonical;
        if (current == context)
            return;
        current = context;
        CurrentContextChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<Guid?> GetCreationOwnerAsync(OwnerSelection? selection = null, CancellationToken cancellationToken = default)
    {
        var available = await GetAvailableContextsAsync(cancellationToken);
        if (current.Kind is OwnerContextKind.Local)
            return null;
        if (current.Kind is OwnerContextKind.Account)
            return current.AccountId;
        if (current.Kind != OwnerContextKind.All)
            throw new UserSafeException(MeridianDesk.Core.Resources.Strings.Context_NoneAvailableForCreation);
        if (selection is { UseDefault: false })
        {
            if (selection.AccountId is null)
            {
                if (!available.Any(c => c.Kind == OwnerContextKind.Local))
                    throw new UserSafeException(MeridianDesk.Core.Resources.Strings.Context_LocalDisabledChooseGoogle);
                return null;
            }
            var hasAccount = await IsAvailableAccountAsync(selection.AccountId.Value, cancellationToken);
            if (!hasAccount)
                throw new UserSafeException(MeridianDesk.Core.Resources.Strings.Context_DestinationNotAvailable);
            return selection.AccountId;
        }
        var ownerId = await GetDefaultOwnerAsync(cancellationToken);
        if (ownerId is null && !available.Any(c => c.Kind == OwnerContextKind.Local))
            throw new UserSafeException(MeridianDesk.Core.Resources.Strings.Context_SelectDestinationAccount);
        if (ownerId is not null && !available.Any(c => c.Kind == OwnerContextKind.Account && c.AccountId == ownerId))
            throw new UserSafeException(MeridianDesk.Core.Resources.Strings.Context_DefaultNotAvailable);
        return ownerId;
    }

    private async Task<bool> IsAvailableAccountAsync(Guid accountId, CancellationToken cancellationToken)
    {
        using var db = vaultSession.CreateDbContext();
        return await db.ConnectedAccounts.AnyAsync(x => x.Id == accountId, cancellationToken);
    }

    public Task<Guid?> GetDefaultOwnerAsync(CancellationToken cancellationToken = default) =>
        GetDefaultOwnerCoreAsync(cancellationToken);

    private async Task<Guid?> GetDefaultOwnerCoreAsync(CancellationToken cancellationToken)
    {
        using var db = vaultSession.CreateDbContext();
        return await db.Settings.AsNoTracking().Select(x => x.DefaultOwnerAccountId).FirstOrDefaultAsync(cancellationToken);
    }

    public async Task SetDefaultOwnerAsync(Guid? ownerId, CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        var settings = await db.Settings.FirstOrDefaultAsync(cancellationToken) ?? new MeridianDesk.Core.Settings.VaultSettings();
        if (ownerId is null && !settings.AllowLocalContext)
            throw new UserSafeException(MeridianDesk.Core.Resources.Strings.Context_LocalDisabled);
        if (ownerId is not null && !await db.ConnectedAccounts.AnyAsync(x => x.Id == ownerId, cancellationToken))
            throw new UserSafeException(MeridianDesk.Core.Resources.Strings.Context_AccountNotConnected);
        settings.DefaultOwnerAccountId = ownerId;
        if (db.Entry(settings).State == EntityState.Detached)
            db.Settings.Add(settings);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task SetLocalEnabledAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        var settings = await db.Settings.FirstOrDefaultAsync(cancellationToken) ?? new MeridianDesk.Core.Settings.VaultSettings();
        settings.AllowLocalContext = enabled;
        if (db.Entry(settings).State == EntityState.Detached)
            db.Settings.Add(settings);
        await db.SaveChangesAsync(cancellationToken);
        var available = await GetAvailableContextsAsync(cancellationToken);
        if (!available.Contains(current))
        {
            var accountContexts = available.Where(x => x.Kind == OwnerContextKind.Account).ToArray();
            var defaultOwner = settings.DefaultOwnerAccountId;
            current = accountContexts.FirstOrDefault(x => x.AccountId == defaultOwner)
                ?? available.FirstOrDefault(x => x.Kind == OwnerContextKind.Local)
                ?? (accountContexts.Length == 1 ? accountContexts[0] : OwnerContext.Unavailable);
            CurrentContextChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool IsOwnerVisible(Guid? ownerId)
    {
        _ = CurrentContext;
        return current.Includes(ownerId);
    }
}
