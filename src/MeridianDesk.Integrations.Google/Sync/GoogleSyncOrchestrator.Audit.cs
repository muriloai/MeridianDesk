using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MeridianDesk.Core.Alerts;
using MeridianDesk.Core.Common;
using MeridianDesk.Core.People;
using MeridianDesk.Core.Ports;
using MeridianDesk.Core.Resources;
using MeridianDesk.Core.Schedule;
using MeridianDesk.Core.Sync;
using MeridianDesk.Core.Vault;
using MeridianDesk.Infrastructure.Persistence;
using MeridianDesk.Infrastructure.Sync;
using MeridianDesk.Infrastructure.Vault;
using Microsoft.EntityFrameworkCore;

namespace MeridianDesk.Integrations.Google;

public sealed partial class GoogleSyncOrchestrator
{
    public Task<SyncAuditOverview> BuildProviderAuditOverviewAsync(CancellationToken cancellationToken = default) =>
        BuildAuditOverviewAsync(cancellationToken);

    public Task<Result> SetContactExcludeFromSyncAsync(
        Guid personId,
        bool exclude,
        CancellationToken cancellationToken = default) =>
        SetContactExcludeFromGoogleAsync(personId, exclude, cancellationToken);

    // =========================================================================
    // AUDITORIA 3-WAY (BASE vs LOCAL vs NUVEM) & RESOLUÇÃO DE CONFLITOS
    // =========================================================================

    public Task<SyncAuditOverview> BuildAuditOverviewAsync(CancellationToken cancellationToken = default) =>
        BuildAuditOverviewCoreAsync(null, cancellationToken);

    public Task<SyncAuditOverview> BuildAuditOverviewAsync(Guid accountId, CancellationToken cancellationToken = default) =>
        BuildAuditOverviewCoreAsync(accountId, cancellationToken);

    private async Task<SyncAuditOverview> BuildAuditOverviewCoreAsync(Guid? accountId, CancellationToken cancellationToken)
    {
        using var db = vaultSession.CreateDbContext();
        var accounts = await db.ConnectedAccounts
            .AsNoTracking()
            .Where(a => a.Provider == AccountProviderKind.Google)
            .Where(a => !accountId.HasValue || a.Id == accountId.Value)
            .OrderBy(a => a.Email)
            .ToListAsync(cancellationToken);

        var accountsById = accounts.ToDictionary(a => a.Id);
        var deletionOperations = await db.GoogleRecordDeletionOperations.AsNoTracking()
            .Where(item => accountsById.Keys.Contains(item.ConnectedAccountId) &&
                           item.State != GoogleRecordDeletionState.Completed && item.State != GoogleRecordDeletionState.Cancelled)
            .ToListAsync(cancellationToken);
        deletionOperations = deletionOperations.OrderBy(item => item.UpdatedAtUtc).ToList();
        var deletingContactIds = deletionOperations.Where(item => item.RecordKind == TransferRecordKind.Contact).Select(item => item.RecordId).ToHashSet();
        var deletingEventIds = deletionOperations.Where(item => item.RecordKind == TransferRecordKind.Event).Select(item => item.RecordId).ToHashSet();
        var deletingTaskIds = deletionOperations.Where(item => item.RecordKind == TransferRecordKind.Task).Select(item => item.RecordId).ToHashSet();
        var contactsAccounts = accounts.Where(a => a.EnableContactsSync && HasScopeOrEmpty(a.GrantedScopes, "contacts")).ToList();

        var calendarAccounts = accounts.Where(a => a.EnableCalendarSync && HasScopeOrEmpty(a.GrantedScopes, "calendar")).ToList();
        var taskAccounts = accounts.Where(a => a.EnableTasksSync && HasScopeOrEmpty(a.GrantedScopes, "tasks")).ToList();

        var entries = new List<SyncAuditEntry>();

        // --- 1. CONTATOS ---
        int contactCreates = 0, contactUpdates = 0, contactDeletes = 0, contactConflicts = 0, contactSynced = 0;
        foreach (var contactsAccount in contactsAccounts)
        {
            var accIdStr = contactsAccount.Id.ToString();
            var people = await db.People
                .Include(p => p.Phones)
                .Include(p => p.Emails)
                .Include(p => p.Addresses)
                .Include(p => p.Provenances)
                .AsNoTracking()
                .Where(p => p.OwnerAccountId == contactsAccount.Id)
                .OrderBy(p => p.FullName)
                .ToListAsync(cancellationToken);
            people = people.Where(person => !deletingContactIds.Contains(person.Id)).ToList();

            foreach (var p in people)
            {
                var prov = p.Provenances.FirstOrDefault(pr =>
                    pr.SourceKind == ContactSourceKind.GooglePeople &&
                    pr.ExternalAccountId == accIdStr);

                if (prov is null)
                {
                    if (p.ExcludeFromGoogleSync)
                        continue;

                    var localSnap = ContactAuditSnapshot.FromPerson(p);
                    var diffs = ContactAuditSnapshot.ComputeDiffs(null, localSnap, null);
                    contactCreates++;
                    entries.Add(new SyncAuditEntry(
                        p.Id,
                        contactsAccount.Id,
                        contactsAccount.Email,
                        SyncAuditDomainKind.Contact,
                        "Contatos",
                        p.FullName,
                        Strings.Format(Strings.Audit_NewLocalContactSubtitle, diffs.Count),
                        SyncAuditItemState.PendingCreate,
                        Strings.Audit_StateNewLocalPush,
                        Strings.Format(Strings.Audit_NewLocalContactReason, contactsAccount.Email),
                        p.UpdatedAtUtc,
                        null,
                        diffs,
                        CanRevertToGoogleBase: false,
                        CanKeepLocalOnly: true));
                }
                else if (prov.SyncState == SyncState.NeedsAttention)
                {
                    var baseSnap = ContactAuditSnapshot.TryDeserialize(prov.BaseSnapshotJson);
                    var localSnap = ContactAuditSnapshot.FromPerson(p);
                    var remoteSnap = ContactAuditSnapshot.TryDeserialize(prov.RemoteConflictSnapshotJson);
                    var diffs = ContactAuditSnapshot.ComputeDiffs(baseSnap, localSnap, remoteSnap);
                    var conflictFields = diffs.Where(d => d.IsConflictingPoint).Select(d => d.FieldName).ToList();
                    var subtitle = conflictFields.Count > 0
                        ? Strings.Format(Strings.Audit_ConflictInFields, string.Join(", ", conflictFields))
                        : prov.ConflictSummary ?? Strings.Audit_ChangedLocalAndCloud;

                    contactConflicts++;
                    entries.Add(new SyncAuditEntry(
                        p.Id,
                        contactsAccount.Id,
                        contactsAccount.Email,
                        SyncAuditDomainKind.Contact,
                        "Contatos",
                        p.FullName,
                        subtitle,
                        SyncAuditItemState.Conflict,
                        Strings.Audit_StateBlockingConflict,
                        Strings.Audit_ContactConflictReason,
                        p.UpdatedAtUtc,
                        prov.LastSyncedAtUtc,
                        diffs,
                        CanRevertToGoogleBase: false,
                        CanKeepLocalOnly: false));
                }
                else if (prov.SyncState == SyncState.Pending)
                {
                    var baseSnap = ContactAuditSnapshot.TryDeserialize(prov.BaseSnapshotJson);
                    var localSnap = ContactAuditSnapshot.FromPerson(p);
                    var diffs = ContactAuditSnapshot.ComputeDiffs(baseSnap, localSnap, null);
                    var changedNames = diffs.Select(d => d.FieldName).ToList();
                    var subtitle = changedNames.Count > 0
                        ? Strings.Format(Strings.Audit_ChangedFields, string.Join(", ", changedNames))
                        : Strings.Audit_MarkedForGoogleUpdate;

                    contactUpdates++;
                    entries.Add(new SyncAuditEntry(
                        p.Id,
                        contactsAccount.Id,
                        contactsAccount.Email,
                        SyncAuditDomainKind.Contact,
                        "Contatos",
                        p.FullName,
                        subtitle,
                        SyncAuditItemState.PendingUpdate,
                        Strings.Audit_StateChangedLocalPush,
                        baseSnap is not null
                            ? Strings.Format(Strings.Audit_ContactModifiedReason, contactsAccount.Email)
                            : Strings.Format(Strings.Audit_ContactModifiedSubtitle, contactsAccount.Email),
                        p.UpdatedAtUtc,
                        prov.LastSyncedAtUtc,
                        diffs,
                        CanRevertToGoogleBase: baseSnap is not null,
                        CanKeepLocalOnly: false));
                }
                else
                {
                    contactSynced++;
                    entries.Add(new SyncAuditEntry(
                        p.Id,
                        contactsAccount.Id,
                        contactsAccount.Email,
                        SyncAuditDomainKind.Contact,
                        "Contatos",
                        p.FullName,
                        Strings.Format(Strings.Audit_SyncedLastSync, prov.LastSyncedAtUtc.ToLocalTime()),
                        SyncAuditItemState.Synced,
                        Strings.Conv_SyncStateSynced,
                        Strings.Format(Strings.Audit_ContactSyncedReason, contactsAccount.Email),
                        p.UpdatedAtUtc,
                        prov.LastSyncedAtUtc,
                        [],
                        CanRevertToGoogleBase: false,
                        CanKeepLocalOnly: false));
                }
            }
        }

        // --- 2. AGENDA (EVENTOS) ---
        int eventCreates = 0, eventUpdates = 0, eventDeletes = 0, eventConflicts = 0, eventSynced = 0;
        if (calendarAccounts.Count > 0)
        {
            var calAccountIds = calendarAccounts.Select(a => a.Id).ToHashSet();
            var calendars = await db.CalendarSources.AsNoTracking()
                .Where(c => c.ConnectedAccountId.HasValue && calAccountIds.Contains(c.ConnectedAccountId.Value))
                .ToListAsync(cancellationToken);
            var calById = calendars.ToDictionary(c => c.Id);
            var events = (await db.ScheduleEvents.AsNoTracking()
                .Where(e => !e.IsCancelled && e.OwnerAccountId.HasValue && calAccountIds.Contains(e.OwnerAccountId.Value))
                .ToListAsync(cancellationToken))
                .Where(ev => !deletingEventIds.Contains(ev.Id))
                .OrderBy(e => e.StartAtUtc)
                .ToList();

            foreach (var ev in events)
            {
                if (ev.OwnerAccountId is not Guid eventOwnerId)
                    continue;
                ConnectedAccount? ownerAcc = null;
                accountsById.TryGetValue(eventOwnerId, out ownerAcc);
                if (ev.CalendarSourceId.HasValue && calById.TryGetValue(ev.CalendarSourceId.Value, out var calSrc))
                {
                    if (calSrc.IsReadOnly || calSrc.ConnectedAccountId != eventOwnerId)
                        continue;
                }
                else
                    continue;

                if (ownerAcc is null)
                    continue;

                if (string.IsNullOrWhiteSpace(ev.ExternalEventId))
                {
                    var localSnap = EventAuditSnapshot.FromEntity(ev);
                    var diffs = EventAuditSnapshot.ComputeDiffs(null, localSnap, null);
                    eventCreates++;
                    entries.Add(new SyncAuditEntry(
                        ev.Id,
                        ownerAcc.Id,
                        ownerAcc.Email,
                        SyncAuditDomainKind.Event,
                        "Agenda",
                        ev.Title,
                        Strings.Format(Strings.Audit_NewLocalEventSubtitle, localSnap.FormatScheduleWindow()),
                        SyncAuditItemState.PendingCreate,
                        Strings.Audit_StateNewLocalPush,
                        Strings.Format(Strings.Audit_NewLocalEventReason, ownerAcc.Email),
                        ev.UpdatedAtUtc,
                        null,
                        diffs,
                        CanRevertToGoogleBase: false,
                        CanKeepLocalOnly: false));
                }
                else if (ev.SyncState == SyncState.NeedsAttention)
                {
                    var baseSnap = EventAuditSnapshot.TryDeserialize(ev.BaseSnapshotJson);
                    var localSnap = EventAuditSnapshot.FromEntity(ev);
                    var remoteSnap = EventAuditSnapshot.TryDeserialize(ev.RemoteConflictSnapshotJson);
                    var diffs = EventAuditSnapshot.ComputeDiffs(baseSnap, localSnap, remoteSnap);
                    var conflictFields = diffs.Where(d => d.IsConflictingPoint).Select(d => d.FieldName).ToList();
                    eventConflicts++;
                    entries.Add(new SyncAuditEntry(
                        ev.Id,
                        ownerAcc.Id,
                        ownerAcc.Email,
                        SyncAuditDomainKind.Event,
                        "Agenda",
                        ev.Title,
                        conflictFields.Count > 0 ? Strings.Format(Strings.Audit_ConflictInFields, string.Join(", ", conflictFields)) : (ev.ConflictSummary ?? Strings.Audit_CalendarConflict),
                        SyncAuditItemState.Conflict,
                        Strings.Audit_StateBlockingConflict,
                        Strings.Audit_EventConflictReason,
                        ev.UpdatedAtUtc,
                        null,
                        diffs,
                        CanRevertToGoogleBase: false,
                        CanKeepLocalOnly: false));
                }
                else if (ev.SyncState == SyncState.Pending)
                {
                    var baseSnap = EventAuditSnapshot.TryDeserialize(ev.BaseSnapshotJson);
                    var localSnap = EventAuditSnapshot.FromEntity(ev);
                    var diffs = EventAuditSnapshot.ComputeDiffs(baseSnap, localSnap, null);
                    var changed = diffs.Select(d => d.FieldName).ToList();
                    eventUpdates++;
                    entries.Add(new SyncAuditEntry(
                        ev.Id,
                        ownerAcc.Id,
                        ownerAcc.Email,
                        SyncAuditDomainKind.Event,
                        "Agenda",
                        ev.Title,
                        changed.Count > 0 ? Strings.Format(Strings.Audit_ChangedFields, string.Join(", ", changed)) : Strings.Audit_ModifiedLocallyMasc,
                        SyncAuditItemState.PendingUpdate,
                        Strings.Audit_StateChangedLocalPush,
                        Strings.Format(Strings.Audit_EventModifiedReason, ownerAcc.Email),
                        ev.UpdatedAtUtc,
                        null,
                        diffs,
                        CanRevertToGoogleBase: baseSnap is not null,
                        CanKeepLocalOnly: false));
                }
                else
                {
                    eventSynced++;
                    entries.Add(new SyncAuditEntry(
                        ev.Id,
                        ownerAcc.Id,
                        ownerAcc.Email,
                        SyncAuditDomainKind.Event,
                        "Agenda",
                        ev.Title,
                        Strings.Format(Strings.Audit_UpToDatePrefix, EventAuditSnapshot.FromEntity(ev).FormatScheduleWindow()),
                        SyncAuditItemState.Synced,
                        Strings.Conv_SyncStateSynced,
                        Strings.Format(Strings.Audit_SyncedWithGoogleCalendar, ownerAcc.Email),
                        ev.UpdatedAtUtc,
                        null,
                        [],
                        CanRevertToGoogleBase: false,
                        CanKeepLocalOnly: false));
                }
            }

            var pendingEventDeletes = await db.SyncOutboxItems.AsNoTracking()
                .Where(o => calAccountIds.Contains(o.ConnectedAccountId) &&
                            o.OperationKind == OutboxOperationKind.DeleteEvent &&
                            o.Status == OutboxStatus.Pending)
                .ToListAsync(cancellationToken);

            foreach (var del in pendingEventDeletes)
            {
                if (!accountsById.TryGetValue(del.ConnectedAccountId, out var acc))
                    continue;
                eventDeletes++;
                var label = TryExtractTitleFromDeleteJson(del.PayloadJson) ?? Strings.Audit_EventDeletedLocally;
                entries.Add(new SyncAuditEntry(
                    del.Id,
                    acc.Id,
                    acc.Email,
                    SyncAuditDomainKind.Event,
                    Strings.Schedule_TabCalendar,
                    label,
                    Strings.Audit_PendingRemovalCalendar,
                    SyncAuditItemState.PendingDelete,
                    Strings.Audit_StatePendingDeletion,
                    Strings.Format(Strings.Audit_EventPendingDeletionReason, acc.Email),
                    del.UpdatedAtUtc,
                    null,
                    [new SyncFieldDiff(Strings.Audit_FieldRecord, Strings.Audit_ExistsInGoogle, Strings.Audit_DeletedLocally, null, true, false, false)],
                    CanRevertToGoogleBase: false,
                    CanKeepLocalOnly: false));
            }
        }

        // --- 3. TAREFAS ---
        int taskCreates = 0, taskUpdates = 0, taskDeletes = 0, taskConflicts = 0, taskSynced = 0;
        if (taskAccounts.Count > 0)
        {
            var taskAccountIds = taskAccounts.Select(a => a.Id).ToHashSet();
            var lists = await db.TaskListSources.AsNoTracking()
                .Where(l => l.ConnectedAccountId.HasValue && taskAccountIds.Contains(l.ConnectedAccountId.Value))
                .ToListAsync(cancellationToken);
            var listById = lists.ToDictionary(l => l.Id);
            var tasks = await db.TodoTasks.AsNoTracking()
                .Where(t => t.OwnerAccountId.HasValue && taskAccountIds.Contains(t.OwnerAccountId.Value))
                .OrderBy(t => t.IsCompleted)
                .ThenBy(t => t.Title)
                .ToListAsync(cancellationToken);
            var visibleTasks = tasks.Where(task => !deletingTaskIds.Contains(task.Id)).ToList();

            foreach (var task in visibleTasks)
            {
                if (task.OwnerAccountId is not Guid taskOwnerId)
                    continue;
                ConnectedAccount? ownerAcc = null;
                accountsById.TryGetValue(taskOwnerId, out ownerAcc);
                if (task.TaskListSourceId.HasValue && listById.TryGetValue(task.TaskListSourceId.Value, out var tList))
                {
                    if (tList.ConnectedAccountId != taskOwnerId)
                        continue;
                }
                else
                    continue;

                if (ownerAcc is null)
                    continue;

                if (string.IsNullOrWhiteSpace(task.ExternalTaskId))
                {
                    var localSnap = TaskAuditSnapshot.FromEntity(task);
                    var diffs = TaskAuditSnapshot.ComputeDiffs(null, localSnap, null);
                    taskCreates++;
                    entries.Add(new SyncAuditEntry(
                        task.Id,
                        ownerAcc.Id,
                        ownerAcc.Email,
                        SyncAuditDomainKind.Task,
                        "Tarefas",
                        task.Title,
                        Strings.Format(Strings.Audit_NewLocalTaskSubtitle, task.ListName),
                        SyncAuditItemState.PendingCreate,
                        Strings.Audit_StateNewLocalPush,
                        Strings.Format(Strings.Audit_NewLocalTaskReason, ownerAcc.Email),
                        task.UpdatedAtUtc,
                        null,
                        diffs,
                        CanRevertToGoogleBase: false,
                        CanKeepLocalOnly: false));
                }
                else if (task.SyncState == SyncState.NeedsAttention)
                {
                    var baseSnap = TaskAuditSnapshot.TryDeserialize(task.BaseSnapshotJson);
                    var localSnap = TaskAuditSnapshot.FromEntity(task);
                    var remoteSnap = TaskAuditSnapshot.TryDeserialize(task.RemoteConflictSnapshotJson);
                    var diffs = TaskAuditSnapshot.ComputeDiffs(baseSnap, localSnap, remoteSnap);
                    var conflictFields = diffs.Where(d => d.IsConflictingPoint).Select(d => d.FieldName).ToList();
                    taskConflicts++;
                    entries.Add(new SyncAuditEntry(
                        task.Id,
                        ownerAcc.Id,
                        ownerAcc.Email,
                        SyncAuditDomainKind.Task,
                        "Tarefas",
                        task.Title,
                        conflictFields.Count > 0 ? Strings.Format(Strings.Audit_ConflictInFields, string.Join(", ", conflictFields)) : (task.ConflictSummary ?? Strings.Audit_TaskConflict),
                        SyncAuditItemState.Conflict,
                        Strings.Audit_StateBlockingConflict,
                        Strings.Audit_TaskConflictReason,
                        task.UpdatedAtUtc,
                        null,
                        diffs,
                        CanRevertToGoogleBase: false,
                        CanKeepLocalOnly: false));
                }
                else if (task.SyncState == SyncState.Pending)
                {
                    var baseSnap = TaskAuditSnapshot.TryDeserialize(task.BaseSnapshotJson);
                    var localSnap = TaskAuditSnapshot.FromEntity(task);
                    var diffs = TaskAuditSnapshot.ComputeDiffs(baseSnap, localSnap, null);
                    var changed = diffs.Select(d => d.FieldName).ToList();
                    taskUpdates++;
                    entries.Add(new SyncAuditEntry(
                        task.Id,
                        ownerAcc.Id,
                        ownerAcc.Email,
                        SyncAuditDomainKind.Task,
                        "Tarefas",
                        task.Title,
                        changed.Count > 0 ? Strings.Format(Strings.Audit_ChangedFields, string.Join(", ", changed)) : Strings.Audit_ModifiedLocallyFem,
                        SyncAuditItemState.PendingUpdate,
                        Strings.Audit_StateChangedLocalPush,
                        Strings.Format(Strings.Audit_TaskModifiedReason, ownerAcc.Email),
                        task.UpdatedAtUtc,
                        null,
                        diffs,
                        CanRevertToGoogleBase: baseSnap is not null,
                        CanKeepLocalOnly: false));
                }
                else
                {
                    taskSynced++;
                    entries.Add(new SyncAuditEntry(
                        task.Id,
                        ownerAcc.Id,
                        ownerAcc.Email,
                        SyncAuditDomainKind.Task,
                        "Tarefas",
                        task.Title,
                        Strings.Format(Strings.Audit_UpToDatePrefix, task.IsCompleted ? Strings.Core_Completed : Strings.Core_Pending),
                        SyncAuditItemState.Synced,
                        Strings.Conv_SyncStateSynced,
                        Strings.Format(Strings.Audit_SyncedWithGoogleTasks, ownerAcc.Email),
                        task.UpdatedAtUtc,
                        null,
                        [],
                        CanRevertToGoogleBase: false,
                        CanKeepLocalOnly: false));
                }
            }

            var pendingTaskDeletes = await db.SyncOutboxItems.AsNoTracking()
                .Where(o => taskAccountIds.Contains(o.ConnectedAccountId) &&
                            o.OperationKind == OutboxOperationKind.DeleteTask &&
                            o.Status == OutboxStatus.Pending)
                .ToListAsync(cancellationToken);

            foreach (var del in pendingTaskDeletes)
            {
                if (!accountsById.TryGetValue(del.ConnectedAccountId, out var acc))
                    continue;
                taskDeletes++;
                var label = TryExtractTitleFromDeleteJson(del.PayloadJson) ?? Strings.Audit_TaskDeletedLocally;
                entries.Add(new SyncAuditEntry(
                    del.Id,
                    acc.Id,
                    acc.Email,
                    SyncAuditDomainKind.Task,
                    Strings.Schedule_TabTasks,
                    label,
                    Strings.Audit_PendingRemovalTasks,
                    SyncAuditItemState.PendingDelete,
                    Strings.Audit_StatePendingDeletion,
                    Strings.Format(Strings.Audit_TaskPendingDeletionReason, acc.Email),
                    del.UpdatedAtUtc,
                    null,
                    [new SyncFieldDiff(Strings.Audit_FieldRecord, Strings.Audit_ExistsInGoogle, Strings.Audit_DeletedLocally, null, true, false, false)],
                    CanRevertToGoogleBase: false,
                    CanKeepLocalOnly: false));
            }
        }

        foreach (var deletion in deletionOperations)
        {
            if (!accountsById.TryGetValue(deletion.ConnectedAccountId, out var ownerAccount))
                continue;
            var title = GetDeletionOperationTitle(deletion);
            var isConflict = deletion.State is GoogleRecordDeletionState.NeedsRestoreConfirmation or GoogleRecordDeletionState.BlockedByTransfer;
            var entryState = isConflict ? SyncAuditItemState.Conflict : SyncAuditItemState.PendingDelete;
            var domain = deletion.RecordKind switch
            {
                TransferRecordKind.Contact => SyncAuditDomainKind.Contact,
                TransferRecordKind.Event => SyncAuditDomainKind.Event,
                _ => SyncAuditDomainKind.Task
            };
            var diffs = string.IsNullOrWhiteSpace(deletion.ExpectedRemoteSnapshotJson)
                ? []
                : ComputeDeletionDifferences(deletion, deletion.LocalSnapshotJson, deletion.ExpectedRemoteSnapshotJson);
            var reason = deletion.LastError ?? (deletion.State switch
            {
                GoogleRecordDeletionState.NeedsRestoreConfirmation => Strings.Audit_DeletionDivergesReason,
                GoogleRecordDeletionState.NeedsFinalConfirmation => Strings.Audit_DeletionReadyReason,
                GoogleRecordDeletionState.RemoteResultUnknown => Strings.Audit_DeletionUncertainReason,
                _ => Strings.Audit_DeletionPendingReason
            });
            entries.Add(new SyncAuditEntry(
                deletion.RecordId, ownerAccount.Id, ownerAccount.Email, domain,
                domain switch { SyncAuditDomainKind.Contact => Strings.Nav_Contacts, SyncAuditDomainKind.Event => Strings.Schedule_TabCalendar, _ => Strings.Schedule_TabTasks },
                title, Strings.Audit_DeletionNeedsReview, entryState,
                isConflict ? Strings.Audit_ReviewBeforeDeleting : Strings.Audit_StatePendingDeletion, reason,
                deletion.UpdatedAtUtc, null, diffs, false, false, deletion.Id,
                deletion.State != GoogleRecordDeletionState.RemoteResultUnknown));
            switch (domain)
            {
                case SyncAuditDomainKind.Contact:
                    contactDeletes++;
                    if (isConflict)
                        contactConflicts++;
                    break;
                case SyncAuditDomainKind.Event:
                    eventDeletes++;
                    if (isConflict)
                        eventConflicts++;
                    break;
                case SyncAuditDomainKind.Task:
                    taskDeletes++;
                    if (isConflict)
                        taskConflicts++;
                    break;
            }
        }

        var moduleRows = new List<SyncModulePublicSummary>
        {
            new(
                SyncAuditDomainKind.Contact,
                "Contatos",
                contactsAccounts.Count > 0 ? string.Join(", ", contactsAccounts.Select(a => a.Email)) : "Desativado",
                contactCreates,
                contactUpdates,
                contactDeletes,
                contactCreates + contactUpdates + contactDeletes,
                contactConflicts,
                contactSynced,
                contactsAccounts.Count > 0),
            new(
                SyncAuditDomainKind.Event,
                "Agenda",
                calendarAccounts.Count > 0 ? string.Join(", ", calendarAccounts.Select(a => a.Email)) : "Desativado",
                eventCreates,
                eventUpdates,
                eventDeletes,
                eventCreates + eventUpdates + eventDeletes,
                eventConflicts,
                eventSynced,
                calendarAccounts.Count > 0),
            new(
                SyncAuditDomainKind.Task,
                "Tarefas",
                taskAccounts.Count > 0 ? string.Join(", ", taskAccounts.Select(a => a.Email)) : "Desativado",
                taskCreates,
                taskUpdates,
                taskDeletes,
                taskCreates + taskUpdates + taskDeletes,
                taskConflicts,
                taskSynced,
                taskAccounts.Count > 0)
        };

        var totalReady = moduleRows.Sum(r => r.TotalReadyToPush);
        var totalConflicts = moduleRows.Sum(r => r.ConflictCount);
        var totalSynced = moduleRows.Sum(r => r.SyncedCount);

        var latestSync = accounts
            .Where(a => a.LastSyncAtUtc.HasValue)
            .OrderByDescending(a => a.LastSyncAtUtc)
            .FirstOrDefault();

        var lastSyncSummary = accounts.Count == 0
            ? Strings.Audit_NoGoogleConnectedOffline
            : latestSync is not null
                ? Strings.Format(Strings.Audit_LastOperationSummary, latestSync.LastSyncAtUtc!.Value.ToLocalTime(), latestSync.Email)
                : Strings.Audit_ConnectedAwaitingManualSync;

        var orderedEntries = entries
            .OrderBy(e => e.State switch
            {
                SyncAuditItemState.Conflict => 0,
                SyncAuditItemState.PendingUpdate => 1,
                SyncAuditItemState.PendingCreate => 2,
                SyncAuditItemState.PendingDelete => 3,
                _ => 4
            })
            .ThenBy(e => e.Domain)
            .ThenBy(e => e.Title)
            .ToList();

        return new SyncAuditOverview(
            totalReady,
            totalConflicts,
            totalSynced,
            accounts.Count > 0,
            IsSyncBlocked: totalConflicts > 0,
            BlockReason: totalConflicts > 0
                ? Strings.Format(Strings.Audit_SyncBlockedByConflictsSummary, totalConflicts)
                : null,
            lastSyncSummary,
            moduleRows,
            orderedEntries);
    }

    public async Task<Result> ResolveConflictKeepLocalAsync(
        SyncAuditDomainKind domain,
        Guid entityId,
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        await using var accountOperation = await _operationCoordinator
            .AcquireAsync([accountId], cancellationToken);
        await using var recordMutation = await _recordMutationCoordinator
            .AcquireAsync(ToTransferKind(domain), entityId, cancellationToken);
        var now = timeProvider.GetUtcNow();
        using var db = vaultSession.CreateDbContext();

        switch (domain)
        {
            case SyncAuditDomainKind.Contact:
                {
                    var accIdStr = accountId.ToString();
                    var prov = await db.PersonProvenances.FirstOrDefaultAsync(
                        p => p.PersonId == entityId && p.SourceKind == ContactSourceKind.GooglePeople && p.ExternalAccountId == accIdStr,
                        cancellationToken);
                    if (prov is null)
                        return Result.Fail(Strings.Audit_ContactLinkNotFound);

                    if (!string.IsNullOrWhiteSpace(prov.RemoteConflictETag))
                    {
                        prov.RemoteETag = prov.RemoteConflictETag;
                    }
                    if (!string.IsNullOrWhiteSpace(prov.RemoteConflictSnapshotJson))
                    {
                        prov.BaseSnapshotJson = prov.RemoteConflictSnapshotJson;
                    }
                    prov.RemoteConflictETag = null;
                    prov.RemoteConflictSnapshotJson = null;
                    prov.ConflictSummary = null;
                    prov.SyncState = SyncState.Pending;
                    break;
                }
            case SyncAuditDomainKind.Event:
                {
                    var ev = await db.ScheduleEvents.FirstOrDefaultAsync(e => e.Id == entityId, cancellationToken);
                    if (ev is null)
                        return Result.Fail(Strings.Audit_EventNotFound);

                    if (!string.IsNullOrWhiteSpace(ev.RemoteConflictETag))
                        ev.RemoteETag = ev.RemoteConflictETag;
                    if (!string.IsNullOrWhiteSpace(ev.RemoteConflictSnapshotJson))
                        ev.BaseSnapshotJson = ev.RemoteConflictSnapshotJson;
                    ev.RemoteConflictETag = null;
                    ev.RemoteConflictSnapshotJson = null;
                    ev.ConflictSummary = null;
                    ev.SyncState = SyncState.Pending;
                    ev.UpdatedAtUtc = now;
                    break;
                }
            case SyncAuditDomainKind.Task:
                {
                    var task = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == entityId, cancellationToken);
                    if (task is null)
                        return Result.Fail(Strings.Audit_TaskNotFound);

                    if (!string.IsNullOrWhiteSpace(task.RemoteConflictETag))
                        task.RemoteETag = task.RemoteConflictETag;
                    if (!string.IsNullOrWhiteSpace(task.RemoteConflictSnapshotJson))
                        task.BaseSnapshotJson = task.RemoteConflictSnapshotJson;
                    task.RemoteConflictETag = null;
                    task.RemoteConflictSnapshotJson = null;
                    task.ConflictSummary = null;
                    task.SyncState = SyncState.Pending;
                    task.UpdatedAtUtc = now;
                    break;
                }
        }

        await db.SaveChangesAsync(cancellationToken);
        return Result.Ok();
    }

    public async Task<Result> ResolveConflictUseRemoteAsync(
        SyncAuditDomainKind domain,
        Guid entityId,
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        await using var accountOperation = await _operationCoordinator
            .AcquireAsync([accountId], cancellationToken);
        await using var recordMutation = await _recordMutationCoordinator
            .AcquireAsync(ToTransferKind(domain), entityId, cancellationToken);
        var now = timeProvider.GetUtcNow();
        using var db = vaultSession.CreateDbContext();

        switch (domain)
        {
            case SyncAuditDomainKind.Contact:
                {
                    var accIdStr = accountId.ToString();
                    var person = await db.People
                        .Include(p => p.Phones)
                        .Include(p => p.Emails)
                        .Include(p => p.Addresses)
                        .Include(p => p.Provenances)
                        .FirstOrDefaultAsync(p => p.Id == entityId, cancellationToken);
                    var prov = person?.Provenances.FirstOrDefault(
                        p => p.SourceKind == ContactSourceKind.GooglePeople && p.ExternalAccountId == accIdStr);
                    if (person is null || prov is null)
                        return Result.Fail(Strings.Audit_ContactNotFound);

                    var remoteSnap = ContactAuditSnapshot.TryDeserialize(prov.RemoteConflictSnapshotJson);
                    if (remoteSnap is null)
                        return Result.Fail(Strings.Audit_RemoteConflictSnapshotUnavailableRefresh);

                    ApplyContactSnapshotToPerson(person, remoteSnap, now);
                    if (!string.IsNullOrWhiteSpace(prov.RemoteConflictETag))
                        prov.RemoteETag = prov.RemoteConflictETag;
                    prov.BaseSnapshotJson = remoteSnap.Serialize();
                    prov.RemoteConflictETag = null;
                    prov.RemoteConflictSnapshotJson = null;
                    prov.ConflictSummary = null;
                    prov.SyncState = SyncState.Synced;
                    prov.LastSyncedAtUtc = now;

                    await CompletePendingOutboxForEntityAsync(db, accountId, entityId, now, cancellationToken);
                    break;
                }
            case SyncAuditDomainKind.Event:
                {
                    var ev = await db.ScheduleEvents.FirstOrDefaultAsync(e => e.Id == entityId, cancellationToken);
                    if (ev is null)
                        return Result.Fail(Strings.Audit_EventNotFound);

                    var remoteSnap = EventAuditSnapshot.TryDeserialize(ev.RemoteConflictSnapshotJson);
                    if (remoteSnap is null)
                        return Result.Fail(Strings.Audit_RemoteConflictSnapshotUnavailable);

                    ApplyEventSnapshot(ev, remoteSnap, now);
                    if (!string.IsNullOrWhiteSpace(ev.RemoteConflictETag))
                        ev.RemoteETag = ev.RemoteConflictETag;
                    ev.BaseSnapshotJson = remoteSnap.Serialize();
                    ev.RemoteConflictETag = null;
                    ev.RemoteConflictSnapshotJson = null;
                    ev.ConflictSummary = null;
                    ev.SyncState = SyncState.Synced;

                    await CompletePendingOutboxForEntityAsync(db, accountId, entityId, now, cancellationToken);
                    break;
                }
            case SyncAuditDomainKind.Task:
                {
                    var task = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == entityId, cancellationToken);
                    if (task is null)
                        return Result.Fail(Strings.Audit_TaskNotFound);

                    var remoteSnap = TaskAuditSnapshot.TryDeserialize(task.RemoteConflictSnapshotJson);
                    if (remoteSnap is null)
                        return Result.Fail(Strings.Audit_RemoteConflictSnapshotUnavailable);

                    ApplyTaskSnapshot(task, remoteSnap, now);
                    if (!string.IsNullOrWhiteSpace(task.RemoteConflictETag))
                        task.RemoteETag = task.RemoteConflictETag;
                    task.BaseSnapshotJson = remoteSnap.Serialize();
                    task.RemoteConflictETag = null;
                    task.RemoteConflictSnapshotJson = null;
                    task.ConflictSummary = null;
                    task.SyncState = SyncState.Synced;

                    await CompletePendingOutboxForEntityAsync(db, accountId, entityId, now, cancellationToken);
                    break;
                }
        }

        await db.SaveChangesAsync(cancellationToken);
        return Result.Ok();
    }

    public async Task<Result> ResolveConflictMergeAsync(
        SyncAuditDomainKind domain,
        Guid entityId,
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        await using var accountOperation = await _operationCoordinator
            .AcquireAsync([accountId], cancellationToken);
        await using var recordMutation = await _recordMutationCoordinator
            .AcquireAsync(ToTransferKind(domain), entityId, cancellationToken);
        var now = timeProvider.GetUtcNow();
        using var db = vaultSession.CreateDbContext();

        switch (domain)
        {
            case SyncAuditDomainKind.Contact:
                {
                    var accIdStr = accountId.ToString();
                    var person = await db.People
                        .Include(p => p.Phones)
                        .Include(p => p.Emails)
                        .Include(p => p.Addresses)
                        .Include(p => p.Provenances)
                        .FirstOrDefaultAsync(p => p.Id == entityId, cancellationToken);
                    var prov = person?.Provenances.FirstOrDefault(
                        p => p.SourceKind == ContactSourceKind.GooglePeople && p.ExternalAccountId == accIdStr);
                    if (person is null || prov is null)
                        return Result.Fail(Strings.Audit_ContactNotFound);

                    var remoteSnap = ContactAuditSnapshot.TryDeserialize(prov.RemoteConflictSnapshotJson);
                    if (remoteSnap is null)
                        return Result.Fail(Strings.Audit_RemoteSnapshotUnavailable);

                    if (string.IsNullOrWhiteSpace(person.Nickname) && !string.IsNullOrWhiteSpace(remoteSnap.Nickname))
                    {
                        person.Nickname = remoteSnap.Nickname;
                    }
                    if (!person.BirthdayDay.HasValue && remoteSnap.BirthdayDay.HasValue && remoteSnap.BirthdayMonth.HasValue)
                    {
                        person.BirthdayDay = remoteSnap.BirthdayDay;
                        person.BirthdayMonth = remoteSnap.BirthdayMonth;
                        person.BirthdayYear = remoteSnap.BirthdayYear;
                    }

                    // Union phones by normalized digits
                    var existingDigits = person.Phones
                        .Select(p => PhoneNormalizer.ExtractDigits(p.NormalizedE164 ?? p.RawNumber))
                        .Where(d => d.Length > 0)
                        .ToHashSet(StringComparer.Ordinal);

                    foreach (var rp in remoteSnap.Phones)
                    {
                        var (norm, fix) = PhoneNormalizer.Normalize(rp.Value);
                        var digits = PhoneNormalizer.ExtractDigits(norm ?? rp.Value);
                        if (digits.Length > 0 && existingDigits.Add(digits))
                        {
                            person.Phones.Add(new PersonPhone
                            {
                                PersonId = person.Id,
                                RawNumber = rp.Value,
                                NormalizedE164 = norm,
                                Label = rp.Label,
                                IsWhatsApp = PhoneNormalizer.IsMobileLabel(rp.Label),
                                NeedsRegionCorrection = fix
                            });
                        }
                    }

                    // Union emails
                    var existingEmails = person.Emails
                        .Select(e => e.NormalizedEmail)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    foreach (var re in remoteSnap.Emails)
                    {
                        var normEmail = PhoneNormalizer.NormalizeEmail(re.Value);
                        if (!string.IsNullOrWhiteSpace(normEmail) && existingEmails.Add(normEmail))
                        {
                            person.Emails.Add(new PersonEmail
                            {
                                PersonId = person.Id,
                                Email = re.Value.Trim(),
                                NormalizedEmail = normEmail,
                                Label = re.Label
                            });
                        }
                    }

                    // Union addresses
                    foreach (var ra in remoteSnap.Addresses)
                    {
                        if (!person.Addresses.Any(a => string.Equals(a.AddressText.Trim(), ra.Value.Trim(), StringComparison.OrdinalIgnoreCase)))
                        {
                            person.Addresses.Add(new PersonAddress
                            {
                                PersonId = person.Id,
                                AddressText = ra.Value.Trim(),
                                Label = ra.Label
                            });
                        }
                    }

                    // Merge notes if different
                    if (!string.IsNullOrWhiteSpace(remoteSnap.Notes))
                    {
                        if (string.IsNullOrWhiteSpace(person.Notes))
                        {
                            person.Notes = remoteSnap.Notes;
                        }
                        else if (!person.Notes.Contains(remoteSnap.Notes, StringComparison.OrdinalIgnoreCase))
                        {
                            person.Notes = $"{person.Notes.Trim()}\n\n{Strings.Audit_CloudNoteTag}: {remoteSnap.Notes.Trim()}";
                        }
                    }

                    person.UpdatedAtUtc = now;
                    if (!string.IsNullOrWhiteSpace(prov.RemoteConflictETag))
                        prov.RemoteETag = prov.RemoteConflictETag;
                    prov.BaseSnapshotJson = remoteSnap.Serialize();
                    prov.RemoteConflictETag = null;
                    prov.RemoteConflictSnapshotJson = null;
                    prov.ConflictSummary = null;
                    prov.SyncState = SyncState.Pending;
                    break;
                }
            case SyncAuditDomainKind.Event:
                {
                    var ev = await db.ScheduleEvents.FirstOrDefaultAsync(e => e.Id == entityId, cancellationToken);
                    if (ev is null)
                        return Result.Fail(Strings.Audit_EventNotFound);
                    var remoteSnap = EventAuditSnapshot.TryDeserialize(ev.RemoteConflictSnapshotJson);
                    if (remoteSnap is null)
                        return Result.Fail(Strings.Audit_RemoteSnapshotUnavailable);

                    if (string.IsNullOrWhiteSpace(ev.Location) && !string.IsNullOrWhiteSpace(remoteSnap.Location))
                    {
                        ev.Location = remoteSnap.Location;
                    }
                    if (!string.IsNullOrWhiteSpace(remoteSnap.Description))
                    {
                        ev.Description = string.IsNullOrWhiteSpace(ev.Description)
                            ? remoteSnap.Description
                            : ev.Description.Contains(remoteSnap.Description, StringComparison.OrdinalIgnoreCase)
                                ? ev.Description
                                : $"{ev.Description.Trim()}\n\n{Strings.Audit_CloudNoteTag}: {remoteSnap.Description.Trim()}";
                    }
                    if (!string.IsNullOrWhiteSpace(ev.RemoteConflictETag))
                        ev.RemoteETag = ev.RemoteConflictETag;
                    ev.BaseSnapshotJson = remoteSnap.Serialize();
                    ev.RemoteConflictETag = null;
                    ev.RemoteConflictSnapshotJson = null;
                    ev.ConflictSummary = null;
                    ev.SyncState = SyncState.Pending;
                    ev.UpdatedAtUtc = now;
                    break;
                }
            case SyncAuditDomainKind.Task:
                {
                    var task = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == entityId, cancellationToken);
                    if (task is null)
                        return Result.Fail(Strings.Audit_TaskNotFound);
                    var remoteSnap = TaskAuditSnapshot.TryDeserialize(task.RemoteConflictSnapshotJson);
                    if (remoteSnap is null)
                        return Result.Fail(Strings.Audit_RemoteSnapshotUnavailable);

                    if (!task.DueDate.HasValue && remoteSnap.DueDate.HasValue)
                    {
                        task.DueDate = remoteSnap.DueDate;
                    }
                    if (!string.IsNullOrWhiteSpace(remoteSnap.Notes))
                    {
                        task.Notes = string.IsNullOrWhiteSpace(task.Notes)
                            ? remoteSnap.Notes
                            : task.Notes.Contains(remoteSnap.Notes, StringComparison.OrdinalIgnoreCase)
                                ? task.Notes
                                : $"{task.Notes.Trim()}\n\n{Strings.Audit_CloudNoteTag}: {remoteSnap.Notes.Trim()}";
                    }
                    if (!string.IsNullOrWhiteSpace(task.RemoteConflictETag))
                        task.RemoteETag = task.RemoteConflictETag;
                    task.BaseSnapshotJson = remoteSnap.Serialize();
                    task.RemoteConflictETag = null;
                    task.RemoteConflictSnapshotJson = null;
                    task.ConflictSummary = null;
                    task.SyncState = SyncState.Pending;
                    task.UpdatedAtUtc = now;
                    break;
                }
        }

        await db.SaveChangesAsync(cancellationToken);
        return Result.Ok();
    }

    public async Task<Result> RevertLocalChangesToBaseAsync(
        SyncAuditDomainKind domain,
        Guid entityId,
        Guid accountId,
        CancellationToken cancellationToken = default)
    {
        await using var accountOperation = await _operationCoordinator
            .AcquireAsync([accountId], cancellationToken);
        await using var recordMutation = await _recordMutationCoordinator
            .AcquireAsync(ToTransferKind(domain), entityId, cancellationToken);
        var now = timeProvider.GetUtcNow();
        using var db = vaultSession.CreateDbContext();

        switch (domain)
        {
            case SyncAuditDomainKind.Contact:
                {
                    var accIdStr = accountId.ToString();
                    var person = await db.People
                        .Include(p => p.Phones)
                        .Include(p => p.Emails)
                        .Include(p => p.Addresses)
                        .Include(p => p.Provenances)
                        .FirstOrDefaultAsync(p => p.Id == entityId, cancellationToken);
                    var prov = person?.Provenances.FirstOrDefault(
                        p => p.SourceKind == ContactSourceKind.GooglePeople && p.ExternalAccountId == accIdStr);
                    if (person is null || prov is null)
                        return Result.Fail(Strings.Audit_ContactNotFound);

                    var baseSnap = ContactAuditSnapshot.TryDeserialize(prov.BaseSnapshotJson);
                    if (baseSnap is null)
                        return Result.Fail(Strings.Audit_OriginalGoogleSnapshotMissing);

                    ApplyContactSnapshotToPerson(person, baseSnap, now);
                    prov.SyncState = SyncState.Synced;
                    prov.ConflictSummary = null;
                    await CompletePendingOutboxForEntityAsync(db, accountId, entityId, now, cancellationToken);
                    break;
                }
            case SyncAuditDomainKind.Event:
                {
                    var ev = await db.ScheduleEvents.FirstOrDefaultAsync(e => e.Id == entityId, cancellationToken);
                    if (ev is null)
                        return Result.Fail(Strings.Audit_EventNotFound);
                    var baseSnap = EventAuditSnapshot.TryDeserialize(ev.BaseSnapshotJson);
                    if (baseSnap is null)
                        return Result.Fail(Strings.Audit_OriginalSnapshotMissing);

                    ApplyEventSnapshot(ev, baseSnap, now);
                    ev.SyncState = SyncState.Synced;
                    ev.ConflictSummary = null;
                    await CompletePendingOutboxForEntityAsync(db, accountId, entityId, now, cancellationToken);
                    break;
                }
            case SyncAuditDomainKind.Task:
                {
                    var task = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == entityId, cancellationToken);
                    if (task is null)
                        return Result.Fail(Strings.Audit_TaskNotFound);
                    var baseSnap = TaskAuditSnapshot.TryDeserialize(task.BaseSnapshotJson);
                    if (baseSnap is null)
                        return Result.Fail(Strings.Audit_OriginalSnapshotMissing);

                    ApplyTaskSnapshot(task, baseSnap, now);
                    task.SyncState = SyncState.Synced;
                    task.ConflictSummary = null;
                    await CompletePendingOutboxForEntityAsync(db, accountId, entityId, now, cancellationToken);
                    break;
                }
        }

        await db.SaveChangesAsync(cancellationToken);
        return Result.Ok();
    }

    public async Task<Result> SetContactExcludeFromGoogleAsync(
        Guid personId,
        bool exclude,
        CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            HashSet<Guid> expectedAccounts;
            using (var lookupDb = vaultSession.CreateDbContext())
            {
                var owner = await lookupDb.People.AsNoTracking().Where(p => p.Id == personId)
                    .Select(p => p.OwnerAccountId).FirstOrDefaultAsync(cancellationToken);
                var transferAccounts = await lookupDb.RecordTransferOperations.AsNoTracking()
                    .Where(op => op.RecordKind == TransferRecordKind.Contact && op.RecordId == personId &&
                                 op.State != TransferOperationState.Completed && op.State != TransferOperationState.Cancelled)
                    .Select(op => new { op.SourceAccountId, op.DestinationAccountId })
                    .ToListAsync(cancellationToken);
                expectedAccounts = transferAccounts.SelectMany(op => new[] { op.SourceAccountId, op.DestinationAccountId })
                    .Where(id => id.HasValue).Select(id => id!.Value).ToHashSet();
                if (owner is Guid ownerId)
                    expectedAccounts.Add(ownerId);
            }
            await using var accountOperation = await _operationCoordinator.AcquireAsync(expectedAccounts, cancellationToken);
            await using var recordMutation = await _recordMutationCoordinator.AcquireAsync(TransferRecordKind.Contact, personId, cancellationToken);
            using var db = vaultSession.CreateDbContext();
            var currentTransferAccounts = await db.RecordTransferOperations.AsNoTracking()
                .Where(op => op.RecordKind == TransferRecordKind.Contact && op.RecordId == personId &&
                             op.State != TransferOperationState.Completed && op.State != TransferOperationState.Cancelled)
                .Select(op => new { op.SourceAccountId, op.DestinationAccountId })
                .ToListAsync(cancellationToken);
            var currentAccounts = currentTransferAccounts.SelectMany(op => new[] { op.SourceAccountId, op.DestinationAccountId })
                .Where(id => id.HasValue).Select(id => id!.Value).ToHashSet();
            var person = await db.People.FirstOrDefaultAsync(p => p.Id == personId, cancellationToken);
            if (person?.OwnerAccountId is Guid currentOwner)
                currentAccounts.Add(currentOwner);
            if (!currentAccounts.IsSubsetOf(expectedAccounts))
                continue;
            if (person is null)
                return Result.Fail(Strings.Audit_ContactNotFound);
            person.ExcludeFromGoogleSync = exclude;
            await db.SaveChangesAsync(cancellationToken);
            return Result.Ok();
        }
        return Result.Fail(Strings.Audit_ContactOwnerChangedRetry);
    }

    public async Task<Result> PushSingleAuditEntryAsync(
        SyncAuditEntry entry,
        CancellationToken cancellationToken = default)
    {
        await using var accountOperation = await _operationCoordinator
            .AcquireAsync([entry.ConnectedAccountId], cancellationToken);
        if (entry.IsConflict)
        {
            return Result.Fail(Strings.Audit_RecordHasPendingConflict);
        }

        // First fetch latest from cloud to ensure no unseen remote change occurred
        var preflight = await SyncSingleAccountInternalAsync(entry.ConnectedAccountId, pullOnly: true, pushUnlinkedLocals: false, entry.Domain, cancellationToken);
        if (preflight.ErrorMessage is not null)
        {
            return Result.Fail(preflight.ErrorMessage);
        }
        if (preflight.BlockedByConflicts || preflight.ConflictsFlagged > 0)
        {
            return Result.Fail(Strings.Audit_SyncBlockedNewerCloudConflict);
        }

        var now = timeProvider.GetUtcNow();

        if (entry.State == SyncAuditItemState.PendingDelete)
        {
            using var deleteDb = vaultSession.CreateDbContext();
            var deleteAccount = await deleteDb.ConnectedAccounts.FirstOrDefaultAsync(a => a.Id == entry.ConnectedAccountId, cancellationToken);
            if (deleteAccount is null)
                return Result.Fail(Strings.PrivateVault_GoogleAccountNotFound);
            var deleteToken = await EnsureValidAccessTokenAsync(deleteAccount, cancellationToken);
            var ob = await deleteDb.SyncOutboxItems.FirstOrDefaultAsync(o => o.Id == entry.EntityId, cancellationToken);
            if (ob is not null && ob.Status == OutboxStatus.Pending)
            {
                await ProcessOutboxItemAsync(deleteDb, deleteAccount, deleteToken, ob, now, cancellationToken);
                await deleteDb.SaveChangesAsync(cancellationToken);
            }
            return Result.Ok();
        }

        await using var recordMutation = await _recordMutationCoordinator
            .AcquireAsync(ToTransferKind(entry.Domain), entry.EntityId, cancellationToken);
        using var db = vaultSession.CreateDbContext();
        var account = await db.ConnectedAccounts.FirstOrDefaultAsync(a => a.Id == entry.ConnectedAccountId, cancellationToken);
        if (account is null)
            return Result.Fail(Strings.PrivateVault_GoogleAccountNotFound);

        var accessToken = await EnsureValidAccessTokenAsync(account, cancellationToken);

        switch (entry.Domain)
        {
            case SyncAuditDomainKind.Contact:
                {
                    var person = await db.People
                        .Include(p => p.Phones)
                        .Include(p => p.Emails)
                        .Include(p => p.Addresses)
                        .Include(p => p.Provenances)
                        .FirstOrDefaultAsync(p => p.Id == entry.EntityId, cancellationToken);
                    if (person is null)
                        return Result.Fail(Strings.Audit_ContactNotFound);
                    var prov = person.Provenances.FirstOrDefault(
                        p => p.SourceKind == ContactSourceKind.GooglePeople && p.ExternalAccountId == account.Id.ToString());
                    await PushSinglePersonAsync(db, account, accessToken, person, prov, now, cancellationToken);
                    break;
                }
            case SyncAuditDomainKind.Event:
                {
                    var ev = await db.ScheduleEvents.FirstOrDefaultAsync(e => e.Id == entry.EntityId, cancellationToken);
                    if (ev is null)
                        return Result.Fail(Strings.Audit_EventNotFound);
                    await PushSingleEventAsync(db, account, accessToken, ev, now, cancellationToken);
                    break;
                }
            case SyncAuditDomainKind.Task:
                {
                    var task = await db.TodoTasks.FirstOrDefaultAsync(t => t.Id == entry.EntityId, cancellationToken);
                    if (task is null)
                        return Result.Fail(Strings.Audit_TaskNotFound);
                    await PushSingleTaskAsync(db, account, accessToken, task, now, cancellationToken);
                    break;
                }
        }

        account.LastSyncAtUtc = now;
        account.LastSyncOutcome = SyncOutcomeKind.Success;
        account.LastSyncSummary = Strings.Format(Strings.Audit_ItemSyncedAt, entry.Title, now.ToLocalTime());
        await db.SaveChangesAsync(cancellationToken);
        return Result.Ok();
    }

    // =========================================================================
    // INTERNAL HELPERS
    // =========================================================================

    private static TransferRecordKind ToTransferKind(SyncAuditDomainKind domain) => domain switch
    {
        SyncAuditDomainKind.Contact => TransferRecordKind.Contact,
        SyncAuditDomainKind.Event => TransferRecordKind.Event,
        SyncAuditDomainKind.Task => TransferRecordKind.Task,
        _ => TransferRecordKind.Contact
    };

    private static TransferRecordKind ToTransferKind(OutboxOperationKind operationKind) => operationKind switch
    {
        OutboxOperationKind.UpsertContact => TransferRecordKind.Contact,
        OutboxOperationKind.UpsertEvent or OutboxOperationKind.DeleteEvent => TransferRecordKind.Event,
        OutboxOperationKind.UpsertTask or OutboxOperationKind.DeleteTask => TransferRecordKind.Task,
        _ => TransferRecordKind.Contact
    };
}
