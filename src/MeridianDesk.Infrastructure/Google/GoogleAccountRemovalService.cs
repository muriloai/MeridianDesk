using MeridianDesk.Core.Sync;
using MeridianDesk.Core.Focus;
using MeridianDesk.Infrastructure.Focus;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Infrastructure.Google;

public sealed record GoogleAccountRemovalReport(
    Guid AccountId,
    string Email,
    bool ContactsSyncEnabled,
    bool CalendarSyncEnabled,
    bool TasksSyncEnabled,
    bool PrivateBackupEnabled,
    bool DriveAppDataScopeGranted,
    int OwnedContacts,
    int PendingContacts,
    int OwnedEvents,
    int PendingEvents,
    int OwnedTasks,
    int PendingTasks,
    int MeridianOnlyRecords,
    int PendingPrivateRecords,
    int FocusTimeSegments,
    int PendingFocusTimeSegments,
    int PendingTransfers,
    int PendingOutboxItems,
    int PendingRecordDeletions)
{
    public int PendingCount => PendingContacts + PendingEvents + PendingTasks + PendingFocusTimeSegments + PendingPrivateRecords + PendingTransfers + PendingOutboxItems + PendingRecordDeletions;
}

public sealed record GoogleAccountRemovalResult(bool Removed, bool NeedsDiscardConfirmation, GoogleAccountRemovalReport? Report, string? Message);

/// <summary>
/// Removes only this account's local cache and credentials. This service deliberately has no Google
/// API dependency: removal never revokes tokens or deletes anything from Google.
/// </summary>
public sealed class GoogleAccountRemovalService(
    IVaultSession vaultSession,
    IFocusOwnerRemovalGuard focusRemovalGuard,
    GooglePrivateVaultSyncService? privateVaultSync = null,
    GoogleAccountOperationCoordinator? operationCoordinator = null)
{
    public async Task<GoogleAccountRemovalReport?> PreviewAsync(Guid accountId, CancellationToken cancellationToken = default)
    {
        using var db = vaultSession.CreateDbContext();
        return await BuildReportAsync(db, accountId, cancellationToken);
    }

    public async Task<GoogleAccountRemovalResult> RemoveLocallyAsync(
        Guid accountId,
        bool discardPending,
        CancellationToken cancellationToken = default,
        GoogleAccountRemovalReport? approvedReport = null)
    {
        await using var accountOperation = await (operationCoordinator ?? new GoogleAccountOperationCoordinator())
            .AcquireAsync([accountId], cancellationToken);
        GoogleAccountRemovalReport? report;
        using (var previewDb = vaultSession.CreateDbContext())
        {
            report = await BuildReportAsync(previewDb, accountId, cancellationToken);
        }
        if (report is null)
        {
            return new GoogleAccountRemovalResult(false, false, null, "Conta Google não encontrada.");
        }
        if (approvedReport is not null && report != approvedReport)
        {
            return new GoogleAccountRemovalResult(false, true, report,
                "O estado ou as pendências da conta mudaram desde a revisão. Confira o impacto atualizado antes de remover.");
        }
        if (report.PendingCount > 0 && !discardPending)
        {
            return new GoogleAccountRemovalResult(
                false,
                true,
                report,
                $"Há {report.PendingCount} alteração(ões) local(is) sem confirmação na nuvem. Revise ou confirme o descarte para remover esta conta do cofre.");
        }

        await using var focusLease = await focusRemovalGuard.QuiesceOwnerAsync(accountId, cancellationToken);
        using var db = vaultSession.CreateDbContext();
        report = await BuildReportAsync(db, accountId, cancellationToken);
        if (report is null) return new GoogleAccountRemovalResult(false, false, null, "Conta Google não encontrada.");
        if (approvedReport is not null && report != approvedReport)
        {
            return new GoogleAccountRemovalResult(false, true, report,
                "O estado ou as pendências da conta mudaram antes da confirmação final. Confira o impacto atualizado antes de remover.");
        }
        if (report.PendingCount > 0 && !discardPending)
        {
            return new GoogleAccountRemovalResult(false, true, report, "Surgiram pendências durante a remoção. Revise o relatório antes de confirmar o descarte.");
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
        var deletedOwnerPersonIds = people.Select(p => p.Id).ToHashSet();
        var otherGoogleSources = await db.PersonProvenances
            .Where(p => deletedOwnerPersonIds.Contains(p.PersonId) && p.SourceKind == MeridianDesk.Core.People.ContactSourceKind.GooglePeople && p.ExternalAccountId != accountIdText)
            .Select(p => p.ExternalAccountId)
            .Distinct()
            .ToListAsync(cancellationToken);
        // A person explicitly owned by this account is removed with that account. Other account
        // provenances on the same merged person are preserved as import markers; those records can
        // be pulled again from their owners after removal.
        db.People.RemoveRange(people);
        db.PersonProvenances.RemoveRange(accountProvenances.Where(p => !people.Any(person => person.Id == p.PersonId)));
        var otherAccountIds = otherGoogleSources.Select(value => Guid.TryParse(value, out var id) ? id : Guid.Empty).Where(id => id != Guid.Empty).ToHashSet();
        if (otherAccountIds.Count > 0)
        {
            foreach (var other in await db.ConnectedAccounts.Where(a => otherAccountIds.Contains(a.Id)).ToListAsync(cancellationToken))
            {
                // Reimport from the intact Google source after the merged local contact is removed.
                other.PeopleSyncToken = null;
            }
        }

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
        await focusRemovalGuard.ClearOwnerFromDockStateAsync(db, accountId, cancellationToken);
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
        db.GoogleRecordDeletionOperations.RemoveRange(await db.GoogleRecordDeletionOperations
            .Where(x => x.ConnectedAccountId == accountId).ToListAsync(cancellationToken));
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
        if (settings?.DefaultOwnerAccountId == accountId)
        {
            settings.DefaultOwnerAccountId = settings.AllowLocalContext
                ? null
                : await db.ConnectedAccounts.AsNoTracking()
                    .Where(candidate => candidate.Id != accountId)
                    .OrderBy(candidate => candidate.Email)
                    .Select(candidate => (Guid?)candidate.Id)
                    .FirstOrDefaultAsync(cancellationToken);
        }
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        focusLease.MarkCommitted();
        return new GoogleAccountRemovalResult(true, false, report, "Conta e dados locais removidos. Nenhuma alteração foi feita na conta Google.");
    }

    private async Task<GoogleAccountRemovalReport?> BuildReportAsync(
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
        var ownedContactsWithoutRemote = await db.People.CountAsync(p => p.OwnerAccountId == accountId &&
            !db.PersonProvenances.Any(prov => prov.PersonId == p.Id && prov.SourceKind == MeridianDesk.Core.People.ContactSourceKind.GooglePeople && prov.ExternalAccountId == accountIdText), cancellationToken);
        pendingContacts += ownedContactsWithoutRemote;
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
        var pendingRecordDeletions = await db.GoogleRecordDeletionOperations.CountAsync(o => o.ConnectedAccountId == accountId &&
            o.State != GoogleRecordDeletionState.Completed && o.State != GoogleRecordDeletionState.Cancelled, cancellationToken);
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
        var pendingPrivateRecords = privateVaultSync is null
            ? meridianOnly
            : (await privateVaultSync.GetLocalPendingKeysAsync(db, accountId, cancellationToken)).Count;
        return new GoogleAccountRemovalReport(
            accountId,
            account.Email,
            account.EnableContactsSync,
            account.EnableCalendarSync,
            account.EnableTasksSync,
            account.EnableMeridianDataBackup,
            account.GrantedScopes.Contains("drive.appdata", StringComparison.OrdinalIgnoreCase),
            ownedContacts,
            pendingContacts,
            ownedEvents,
            pendingEvents,
            ownedTasks,
            pendingTasks,
            meridianOnly,
            pendingPrivateRecords,
            focusSegments.Count,
            pendingFocusSegments,
            pendingTransfers,
            pendingOutbox,
            pendingRecordDeletions);
    }
}
