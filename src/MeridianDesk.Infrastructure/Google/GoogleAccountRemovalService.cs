using MeridianDesk.Core.Sync;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.Google;

public sealed record GoogleAccountRemovalReport(
    Guid AccountId,
    string Email,
    int OwnedContacts,
    int PendingContacts,
    int OwnedEvents,
    int PendingEvents,
    int OwnedTasks,
    int PendingTasks,
    int MeridianOnlyRecords,
    int FocusTimeSegments,
    int PendingFocusTimeSegments,
    int PendingTransfers,
    int PendingOutboxItems)
{
    public int PendingCount => PendingContacts + PendingEvents + PendingTasks + PendingFocusTimeSegments + PendingTransfers + PendingOutboxItems;
}

public sealed record GoogleAccountRemovalResult(bool Removed, bool NeedsDiscardConfirmation, GoogleAccountRemovalReport? Report, string? Message);

/// <summary>
/// Removes only this account's local cache and credentials. This service deliberately has no Google
/// API dependency: removal never revokes tokens or deletes anything from Google.
/// </summary>
public sealed class GoogleAccountRemovalService(IVaultSession vaultSession)
{
    public async Task<GoogleAccountRemovalReport?> PreviewAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        return await BuildReportAsync(db, accountId, cancellationToken);
    }

    public async Task<GoogleAccountRemovalResult> RemoveLocallyAsync(
        Guid accountId,
        bool discardPending,
        CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        var report = await BuildReportAsync(db, accountId, cancellationToken);
        if (report is null)
        {
            return new GoogleAccountRemovalResult(false, false, null, "Conta Google não encontrada.");
        }
        if (report.PendingCount > 0 && !discardPending)
        {
            return new GoogleAccountRemovalResult(
                false,
                true,
                report,
                $"Há {report.PendingCount} alteração(ões) local(is) sem confirmação na nuvem. Revise ou confirme o descarte para remover esta conta do cofre.");
        }

        // All writes, including account credentials and cached records, commit together. There is no
        // network client or token revocation call in this workflow.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var account = await db.ConnectedAccounts.FirstAsync(a => a.Id == accountId, cancellationToken);
        var accountIdText = accountId.ToString();
        var calendarIds = await db.CalendarSources.Where(c => c.ConnectedAccountId == accountId).Select(c => c.Id).ToListAsync(cancellationToken);
        var taskListIds = await db.TaskListSources.Where(l => l.ConnectedAccountId == accountId).Select(l => l.Id).ToListAsync(cancellationToken);

        var people = await db.People.Where(p => p.OwnerAccountId == accountId).ToListAsync(cancellationToken);
        var accountProvenances = await db.PersonProvenances
            .Where(p => p.SourceKind == MeridianDesk.Core.People.ContactSourceKind.GooglePeople && p.ExternalAccountId == accountIdText)
            .ToListAsync(cancellationToken);
        // A person explicitly owned by this account is removed with that account. Other account
        // provenances on the same merged person are preserved as import markers; those records can
        // be pulled again from their owners after removal.
        db.People.RemoveRange(people);
        db.PersonProvenances.RemoveRange(accountProvenances.Where(p => !people.Any(person => person.Id == p.PersonId)));

        var events = await db.ScheduleEvents.Where(e => e.OwnerAccountId == accountId || (e.CalendarSourceId.HasValue && calendarIds.Contains(e.CalendarSourceId.Value))).ToListAsync(cancellationToken);
        var tasks = await db.TodoTasks.Where(t => t.OwnerAccountId == accountId || (t.TaskListSourceId.HasValue && taskListIds.Contains(t.TaskListSourceId.Value))).ToListAsync(cancellationToken);
        db.ScheduleEvents.RemoveRange(events);
        db.TodoTasks.RemoveRange(tasks);
        var googleTaskIds = tasks.Select(t => t.Id).ToHashSet();
        if (googleTaskIds.Count > 0)
        {
            db.FocusTimeEntries.RemoveRange(await db.FocusTimeEntries.Where(x => googleTaskIds.Contains(x.TaskId)).ToListAsync(cancellationToken));
        }
        db.FocusTimeSegments.RemoveRange(await db.FocusTimeSegments.Where(x => x.OwnerAccountId == accountId).ToListAsync(cancellationToken));
        db.CalendarSources.RemoveRange(await db.CalendarSources.Where(c => c.ConnectedAccountId == accountId).ToListAsync(cancellationToken));
        db.TaskListSources.RemoveRange(await db.TaskListSources.Where(l => l.ConnectedAccountId == accountId).ToListAsync(cancellationToken));

        db.PaymentAccounts.RemoveRange(await db.PaymentAccounts.Where(x => x.OwnerAccountId == accountId).ToListAsync(cancellationToken));
        db.Purchases.RemoveRange(await db.Purchases.Where(x => x.OwnerAccountId == accountId).ToListAsync(cancellationToken));
        db.FinancialObligations.RemoveRange(await db.FinancialObligations.Where(x => x.OwnerAccountId == accountId).ToListAsync(cancellationToken));
        db.BalanceSnapshots.RemoveRange(await db.BalanceSnapshots.Where(x => x.OwnerAccountId == accountId).ToListAsync(cancellationToken));
        db.ExpectedIncomes.RemoveRange(await db.ExpectedIncomes.Where(x => x.OwnerAccountId == accountId).ToListAsync(cancellationToken));
        db.SettlementEntries.RemoveRange(await db.SettlementEntries.Where(x => x.OwnerAccountId == accountId).ToListAsync(cancellationToken));
        db.Subscriptions.RemoveRange(await db.Subscriptions.Where(x => x.OwnerAccountId == accountId).ToListAsync(cancellationToken));
        db.SubscriptionNotes.RemoveRange(await db.SubscriptionNotes.Where(x => x.OwnerAccountId == accountId).ToListAsync(cancellationToken));
        db.NoteGroups.RemoveRange(await db.NoteGroups.Where(x => x.OwnerAccountId == accountId).ToListAsync(cancellationToken));
        db.Notes.RemoveRange(await db.Notes.Where(x => x.OwnerAccountId == accountId).ToListAsync(cancellationToken));

        db.SyncOutboxItems.RemoveRange(await db.SyncOutboxItems.Where(x => x.ConnectedAccountId == accountId).ToListAsync(cancellationToken));
        db.RecordTransferOperations.RemoveRange(await db.RecordTransferOperations
            .Where(x => x.SourceAccountId == accountId || x.DestinationAccountId == accountId).ToListAsync(cancellationToken));
        db.ChangeHistoryEntries.RemoveRange(await db.ChangeHistoryEntries.Where(x => x.OwnerAccountId == accountId).ToListAsync(cancellationToken));
        db.PrivateVaultSyncStates.RemoveRange(await db.PrivateVaultSyncStates.Where(x => x.ConnectedAccountId == accountId).ToListAsync(cancellationToken));

        var profileId = account.OAuthProfileId;
        db.ConnectedAccounts.Remove(account);
        if (profileId.HasValue && !await db.ConnectedAccounts.AnyAsync(a => a.OAuthProfileId == profileId, cancellationToken))
        {
            var profile = await db.GoogleOAuthProfiles.FirstOrDefaultAsync(p => p.Id == profileId.Value, cancellationToken);
            if (profile is not null) db.GoogleOAuthProfiles.Remove(profile);
        }

        // Clear the deprecated primary-contact preference if this account was selected.
        var settings = await db.Settings.FirstOrDefaultAsync(cancellationToken);
        if (settings?.GoogleContactsAccountId == accountId) settings.GoogleContactsAccountId = null;
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new GoogleAccountRemovalResult(true, false, report, "Conta e dados locais removidos. Nenhuma alteração foi feita na conta Google.");
    }

    private static async Task<GoogleAccountRemovalReport?> BuildReportAsync(
        MeridianDeskDbContext db,
        Guid accountId,
        CancellationToken cancellationToken)
    {
        var account = await db.ConnectedAccounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == accountId, cancellationToken);
        if (account is null) return null;
        var accountIdText = accountId.ToString();
        var calendarIds = await db.CalendarSources.AsNoTracking().Where(c => c.ConnectedAccountId == accountId).Select(c => c.Id).ToListAsync(cancellationToken);
        var taskListIds = await db.TaskListSources.AsNoTracking().Where(l => l.ConnectedAccountId == accountId).Select(l => l.Id).ToListAsync(cancellationToken);
        var pendingContacts = await db.PersonProvenances.CountAsync(p => p.SourceKind == MeridianDesk.Core.People.ContactSourceKind.GooglePeople && p.ExternalAccountId == accountIdText && p.SyncState != MeridianDesk.Core.People.SyncState.Synced, cancellationToken);
        var ownedContacts = await db.People.CountAsync(p => p.OwnerAccountId == accountId, cancellationToken);
        var eventQuery = db.ScheduleEvents.Where(e => e.OwnerAccountId == accountId || (e.CalendarSourceId.HasValue && calendarIds.Contains(e.CalendarSourceId.Value)));
        var taskQuery = db.TodoTasks.Where(t => t.OwnerAccountId == accountId || (t.TaskListSourceId.HasValue && taskListIds.Contains(t.TaskListSourceId.Value)));
        var pendingEvents = await eventQuery.CountAsync(e => e.SyncState != MeridianDesk.Core.People.SyncState.Synced, cancellationToken);
        var pendingTasks = await taskQuery.CountAsync(t => t.SyncState != MeridianDesk.Core.People.SyncState.Synced, cancellationToken);
        var ownedEvents = await eventQuery.CountAsync(cancellationToken);
        var ownedTasks = await taskQuery.CountAsync(cancellationToken);
        var focusSegments = await db.FocusTimeSegments.Where(x => x.OwnerAccountId == accountId).ToListAsync(cancellationToken);
        var pendingFocusSegments = focusSegments.Count(x => x.SyncState != MeridianDesk.Core.People.SyncState.Synced);
        var pendingTransfers = await db.RecordTransferOperations.CountAsync(o => (o.SourceAccountId == accountId || o.DestinationAccountId == accountId) &&
            o.State != TransferOperationState.Completed && o.State != TransferOperationState.Cancelled, cancellationToken);
        var pendingOutbox = await db.SyncOutboxItems.CountAsync(o => o.ConnectedAccountId == accountId && o.Status != MeridianDesk.Core.Schedule.OutboxStatus.Completed, cancellationToken);
        var meridianOnly =
            await db.PaymentAccounts.CountAsync(x => x.OwnerAccountId == accountId, cancellationToken) +
            await db.Purchases.CountAsync(x => x.OwnerAccountId == accountId, cancellationToken) +
            await db.FinancialObligations.CountAsync(x => x.OwnerAccountId == accountId, cancellationToken) +
            await db.BalanceSnapshots.CountAsync(x => x.OwnerAccountId == accountId, cancellationToken) +
            await db.ExpectedIncomes.CountAsync(x => x.OwnerAccountId == accountId, cancellationToken) +
            await db.SettlementEntries.CountAsync(x => x.OwnerAccountId == accountId, cancellationToken) +
            await db.Subscriptions.CountAsync(x => x.OwnerAccountId == accountId, cancellationToken) +
            await db.SubscriptionNotes.CountAsync(x => x.OwnerAccountId == accountId, cancellationToken) +
            await db.NoteGroups.CountAsync(x => x.OwnerAccountId == accountId, cancellationToken) +
            await db.Notes.CountAsync(x => x.OwnerAccountId == accountId, cancellationToken);
        return new GoogleAccountRemovalReport(accountId, account.Email, ownedContacts, pendingContacts, ownedEvents, pendingEvents, ownedTasks, pendingTasks, meridianOnly, focusSegments.Count, pendingFocusSegments, pendingTransfers, pendingOutbox);
    }
}
