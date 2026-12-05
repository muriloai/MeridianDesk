using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Sync;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.Accounts;

/// <summary>
/// Encapsulates connected-account queries and configuration updates outside UI ViewModels.
/// </summary>
public sealed class ConnectedAccountService(
    IVaultSession vaultSession,
    AccountOperationCoordinator? operationCoordinator = null)
{
    private readonly AccountOperationCoordinator _operationCoordinator = operationCoordinator ?? new AccountOperationCoordinator();

    public async Task<IReadOnlyList<ConnectedAccount>> GetConnectedAccountsAsync(CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        return await db.ConnectedAccounts
            .AsNoTracking()
            .OrderBy(a => a.Email)
            .ToListAsync(cancellationToken);
    }

    public async Task<bool> RenameLabelAsync(Guid accountId, string? userLabel, CancellationToken cancellationToken = default)
    {
        await using var lease = await _operationCoordinator.AcquireAsync([accountId], cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var current = await db.ConnectedAccounts.FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken);
        if (current is null)
            return false;
        current.UserLabel = string.IsNullOrWhiteSpace(userLabel) ? null : userLabel.Trim();
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<bool> SetMeridianDataBackupAsync(Guid accountId, bool enabled, CancellationToken cancellationToken = default)
    {
        await using var lease = await _operationCoordinator.AcquireAsync([accountId], cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var current = await db.ConnectedAccounts.FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken);
        if (current is null)
            return false;
        current.EnableMeridianDataBackup = enabled;
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<(ConnectedAccount? Account, int RecordCount)> GetPrivateDomainSummaryAsync(
        Guid accountId,
        string domainKey,
        CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        var current = await db.ConnectedAccounts.AsNoTracking().FirstOrDefaultAsync(x => x.Id == accountId, cancellationToken);
        if (current is null)
            return (null, 0);

        var count = domainKey switch
        {
            "finance" => await db.FinancialObligations.CountAsync(x => x.OwnerAccountId == current.Id, cancellationToken) +
                         await db.ExpectedIncomes.CountAsync(x => x.OwnerAccountId == current.Id, cancellationToken) +
                         await db.PaymentAccounts.CountAsync(x => x.OwnerAccountId == current.Id, cancellationToken) +
                         await db.Purchases.CountAsync(x => x.OwnerAccountId == current.Id, cancellationToken) +
                         await db.BalanceSnapshots.CountAsync(x => x.OwnerAccountId == current.Id, cancellationToken),
            "subscriptions" => await db.Subscriptions.CountAsync(x => x.OwnerAccountId == current.Id, cancellationToken),
            "notes" => await db.Notes.CountAsync(x => x.OwnerAccountId == current.Id, cancellationToken) +
                       await db.NoteGroups.CountAsync(x => x.OwnerAccountId == current.Id, cancellationToken),
            _ => await db.FocusTimeSegments.CountAsync(x => x.OwnerAccountId == current.Id, cancellationToken)
        };
        return (current, count);
    }

    public async Task<bool> SetPrivateDomainEnabledAsync(
        Guid accountId,
        Action<ConnectedAccount, bool> setEnabled,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        await using var lease = await _operationCoordinator.AcquireAsync([accountId], cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var tracked = await db.ConnectedAccounts.FirstOrDefaultAsync(x => x.Id == accountId, cancellationToken);
        if (tracked is null)
            return false;
        setEnabled(tracked, enabled);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<bool> SetSyncDomainEnabledAsync(
        Guid accountId,
        SyncAuditDomainKind domain,
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        await using var lease = await _operationCoordinator.AcquireAsync([accountId], cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var target = await db.ConnectedAccounts.FirstOrDefaultAsync(item => item.Id == accountId, cancellationToken);
        if (target is null)
            return false;

        switch (domain)
        {
            case SyncAuditDomainKind.Contact:
                target.EnableContactsSync = enabled;
                break;
            case SyncAuditDomainKind.Event:
                target.EnableCalendarSync = enabled;
                break;
            case SyncAuditDomainKind.Task:
                target.EnableTasksSync = enabled;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(domain));
        }

        await db.SaveChangesAsync(cancellationToken);
        return true;
    }
}
